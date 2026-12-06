using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace VideoSplitter.Core;

/// <summary>
/// Reads a video's stream info, its complete frame/keyframe index and all scene-change candidates.
/// Candidates are stored with their scores, so the cut threshold can be changed afterwards without re-scanning.
/// </summary>
public sealed partial class VideoAnalyzer(FFmpegTools tools)
{
    /// <summary>Lowest scene score recorded. The UI threshold cannot go below this.</summary>
    public const double CandidateFloor = 0.10;

    public async Task<VideoAnalysis> AnalyzeAsync(
        string path,
        IProgress<ProgressInfo>? progress = null,
        IProgress<string>? log = null,
        CancellationToken ct = default)
    {
        progress?.Report(new("Reading video information…", null));
        var info = await ProbeAsync(path, ct).ConfigureAwait(false);
        log?.Report($"{Path.GetFileName(path)}: {info.VideoCodec} {info.Width}x{info.Height} @ {info.FrameRate:0.###} fps, " +
                    $"{TimeFormat.Format(info.Duration)}, container '{info.FormatName}'{(info.HasAudio ? ", with audio" : ", no audio")}");

        progress?.Report(new("Indexing frames and keyframes…", null));
        var frames = await ReadFrameIndexAsync(info, ct).ConfigureAwait(false);
        log?.Report($"Indexed {frames.Count:N0} frames, {frames.KeyframeCount:N0} keyframes.");

        var (candidates, black) = await DetectScenesAsync(info, frames, progress, ct).ConfigureAwait(false);
        log?.Report($"Found {candidates.Count:N0} scene-change candidates (score ≥ {CandidateFloor:0.00}).");
        foreach (var b in black)
            log?.Report($"Black from {TimeFormat.Format(b.Start)} to {TimeFormat.Format(b.End)}.");

        return new VideoAnalysis(info, frames, candidates, black);
    }

    // ---------------------------------------------------------------- probe

    private async Task<VideoInfo> ProbeAsync(string path, CancellationToken ct)
    {
        var json = new StringBuilder();
        var result = await ProcessRunner.RunAsync(
            tools.FFprobePath,
            ["-v", "error", "-print_format", "json", "-show_format", "-show_streams", path],
            line => json.AppendLine(line), null, ct).ConfigureAwait(false);

        if (result.ExitCode != 0)
            throw new VideoSplitterException($"Could not read the video file.{Environment.NewLine}{result.ErrorTail}");

        using var doc = JsonDocument.Parse(json.ToString());
        var root = doc.RootElement;
        var format = root.GetProperty("format");

        JsonElement? video = null;
        bool hasAudio = false;
        if (root.TryGetProperty("streams", out var streams))
        {
            foreach (var s in streams.EnumerateArray())
            {
                var type = Str(s, "codec_type");
                if (type == "audio") hasAudio = true;
                if (type != "video" || video != null) continue;
                // Skip embedded cover art / thumbnails.
                if (s.TryGetProperty("disposition", out var disp) && Int(disp, "attached_pic") == 1) continue;
                video = s;
            }
        }

        if (video is not { } v)
            throw new VideoSplitterException("The file does not contain a video stream.");

        double fps = Rational(Str(v, "avg_frame_rate"));
        if (!(fps > 0 && fps < 1000)) fps = Rational(Str(v, "r_frame_rate"));
        if (!(fps > 0 && fps < 1000)) fps = double.NaN;

        var (tbNum, tbDen) = RationalParts(Str(v, "time_base"));

        double duration = Dbl(format, "duration");
        if (double.IsNaN(duration)) duration = Dbl(v, "duration");
        if (double.IsNaN(duration)) duration = 0;

        double start = Dbl(format, "start_time");
        if (double.IsNaN(start)) start = 0;

        return new VideoInfo(
            Path: path,
            FormatName: Str(format, "format_name") ?? "unknown",
            Duration: duration,
            StartTime: start,
            VideoStreamIndex: Int(v, "index"),
            VideoCodec: Str(v, "codec_name") ?? "unknown",
            Width: Int(v, "width"),
            Height: Int(v, "height"),
            PixelFormat: Str(v, "pix_fmt"),
            FrameRate: fps,
            TimeBaseNum: tbNum,
            TimeBaseDen: tbDen,
            HasAudio: hasAudio);
    }

    // ---------------------------------------------------------------- frame index

    private async Task<FrameIndex> ReadFrameIndexAsync(VideoInfo info, CancellationToken ct)
    {
        // Reading packets (not decoding) is fast and gives every frame's timestamp and keyframe flag.
        var packets = new List<(double Time, bool Key)>(capacity: 4096);
        var result = await ProcessRunner.RunAsync(
            tools.FFprobePath,
            ["-v", "error", "-select_streams", info.VideoStreamIndex.ToString(CultureInfo.InvariantCulture),
             "-show_entries", "packet=pts_time,dts_time,flags", "-of", "compact=p=0", info.Path],
            line =>
            {
                double pts = double.NaN, dts = double.NaN;
                bool key = false, discard = false;
                foreach (var part in line.Split('|'))
                {
                    int eq = part.IndexOf('=');
                    if (eq < 0) continue;
                    var value = part.AsSpan(eq + 1);
                    switch (part.AsSpan(0, eq))
                    {
                        case "pts_time": pts = ParseDouble(value); break;
                        case "dts_time": dts = ParseDouble(value); break;
                        case "flags":
                            key = value.Contains('K');
                            discard = value.Contains('D');
                            break;
                    }
                }
                double t = double.IsNaN(pts) ? dts : pts;
                if (!double.IsNaN(t) && !discard) packets.Add((t, key));
            },
            null, ct).ConfigureAwait(false);

        if (result.ExitCode != 0)
            throw new VideoSplitterException($"Could not index the video frames.{Environment.NewLine}{result.ErrorTail}");
        if (packets.Count == 0)
            throw new VideoSplitterException("No video frames were found in the file.");

        // Packets arrive in decode order; sort into presentation order and drop duplicate timestamps.
        packets.Sort((a, b) => a.Time.CompareTo(b.Time));
        var times = new List<double>(packets.Count);
        var keys = new List<bool>(packets.Count);
        foreach (var (time, key) in packets)
        {
            double t = time - info.StartTime; // same timeline ffmpeg uses for -ss and filters
            if (times.Count > 0 && Math.Abs(t - times[^1]) < 1e-7)
            {
                keys[^1] |= key;
                continue;
            }
            times.Add(t);
            keys.Add(key);
        }

        return new FrameIndex(times.ToArray(), keys.ToArray(), EstimateFrameDuration(times, info.FrameRate));
    }

    private static double EstimateFrameDuration(List<double> times, double fps)
    {
        if (times.Count > 2)
        {
            var diffs = new double[times.Count - 1];
            for (int i = 1; i < times.Count; i++) diffs[i - 1] = times[i] - times[i - 1];
            Array.Sort(diffs);
            double median = diffs[diffs.Length / 2];
            if (median > 0) return median;
        }
        return fps > 0 ? 1.0 / fps : 1.0 / 30;
    }

    // ---------------------------------------------------------------- scene detection

    [GeneratedRegex(@"frame:\s*\d+\s+pts:\s*(-?\d+|NOPTS)\s+pts_time:\s*(\S+)")]
    private static partial Regex MetadataFrameRegex();

    [GeneratedRegex(@"lavfi\.scene_score=\s*([0-9.eE+\-]+)")]
    private static partial Regex SceneScoreRegex();

    [GeneratedRegex(@"black_start:\s*(-?[0-9.eE+\-]+)\s+black_end:\s*(-?[0-9.eE+\-]+)")]
    private static partial Regex BlackDetectRegex();

    private async Task<(List<SceneCandidate>, List<BlackInterval>)> DetectScenesAsync(
        VideoInfo info, FrameIndex frames, IProgress<ProgressInfo>? progress, CancellationToken ct)
    {
        var candidates = new List<SceneCandidate>();
        var black = new List<BlackInterval>();
        double pendingTime = double.NaN;
        double firstFrameTime = double.NaN;
        string floor = CandidateFloor.ToString("0.###", CultureInfo.InvariantCulture);

        // Downscale before measuring: much faster, and hard cuts are just as obvious at 480px.
        // Frame 0 is always selected so we learn where ffmpeg's timeline puts the first frame: when only the
        // video stream is mapped, ffmpeg may zero the timeline on the video's start rather than the file's.
        // blackdetect sees every frame (it runs before select): a hard cut to or from black is a cut even when
        // the shot is so dark that its scene score is low.
        string filter = $"scale='min(480,iw)':-2:flags=fast_bilinear," +
                        "blackdetect=d=0.2:pix_th=0.10," +
                        $"select='eq(n,0)+gt(scene,{floor})'," +
                        "metadata=print:key=lavfi.scene_score";

        progress?.Report(new("Detecting cuts…", 0));
        var result = await ProcessRunner.RunAsync(
            tools.FFmpegPath,
            ["-hide_banner", "-nostdin", "-nostats", "-loglevel", "info", "-progress", "pipe:1",
             "-i", info.Path,
             "-map", $"0:{info.VideoStreamIndex}", "-an", "-sn", "-dn",
             "-vf", filter, "-f", "null", "-"],
            onStdOut: line =>
            {
                if (info.Duration > 0 && line.StartsWith("out_time_us=", StringComparison.Ordinal) &&
                    long.TryParse(line.AsSpan(12), NumberStyles.Integer, CultureInfo.InvariantCulture, out var us))
                {
                    double frac = Math.Clamp(us / 1e6 / info.Duration, 0, 1);
                    progress?.Report(new($"Detecting cuts… {frac:P0}", frac));
                }
            },
            onStdErr: line =>
            {
                var m = MetadataFrameRegex().Match(line);
                if (m.Success)
                {
                    pendingTime = FrameTime(info, m.Groups[1].Value, m.Groups[2].Value);
                    if (double.IsNaN(firstFrameTime))
                    {
                        firstFrameTime = pendingTime; // frame 0: a reference point, not a cut
                        pendingTime = double.NaN;
                    }
                    return;
                }
                var b = BlackDetectRegex().Match(line);
                if (b.Success)
                {
                    double start = ParseDouble(b.Groups[1].ValueSpan), end = ParseDouble(b.Groups[2].ValueSpan);
                    if (!double.IsNaN(start) && !double.IsNaN(end)) black.Add(new BlackInterval(start, end));
                    return;
                }
                var s = SceneScoreRegex().Match(line);
                if (s.Success && !double.IsNaN(pendingTime))
                {
                    double score = ParseDouble(s.Groups[1].ValueSpan);
                    if (!double.IsNaN(score)) candidates.Add(new SceneCandidate(pendingTime, score));
                    pendingTime = double.NaN;
                }
            },
            ct).ConfigureAwait(false);

        if (result.ExitCode != 0)
            throw new VideoSplitterException($"Scene detection failed.{Environment.NewLine}{result.ErrorTail}");

        // Shift candidates onto the frame index's timeline (the one ffmpeg uses for -ss and when audio is mapped).
        double offset = double.IsNaN(firstFrameTime) ? 0 : frames.Times[0] - firstFrameTime;
        var aligned = candidates.Select(c => c with { Time = c.Time + offset }).ToList();
        aligned.Sort((a, b) => a.Time.CompareTo(b.Time));
        var alignedBlack = black.Select(i => new BlackInterval(i.Start + offset, i.End + offset)).OrderBy(i => i.Start).ToList();
        return (aligned, alignedBlack);
    }

    /// <summary>
    /// Prefer the exact integer pts × stream time base; pts_time is printed with only 6 significant digits,
    /// which is too coarse for long videos. Fall back to pts_time if the time base doesn't agree.
    /// </summary>
    private static double FrameTime(VideoInfo info, string ptsText, string ptsTimeText)
    {
        double ptsTime = ParseDouble(ptsTimeText);
        if (info.TimeBaseDen > 0 && long.TryParse(ptsText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pts))
        {
            double exact = (double)pts * info.TimeBaseNum / info.TimeBaseDen;
            if (double.IsNaN(ptsTime) || Math.Abs(exact - ptsTime) <= Math.Max(1e-3, Math.Abs(ptsTime) * 1e-5))
                return exact;
        }
        return ptsTime;
    }

    // ---------------------------------------------------------------- helpers

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v)
            ? v.ValueKind == JsonValueKind.String ? v.GetString() : v.ToString()
            : null;

    private static double Dbl(JsonElement e, string name) => ParseDouble(Str(e, name));

    private static int Int(JsonElement e, string name) =>
        int.TryParse(Str(e, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : 0;

    private static double ParseDouble(ReadOnlySpan<char> s) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : double.NaN;

    private static double ParseDouble(string? s) => s == null ? double.NaN : ParseDouble(s.AsSpan());

    private static (long Num, long Den) RationalParts(string? s)
    {
        if (string.IsNullOrEmpty(s)) return (0, 0);
        var parts = s.Split('/');
        if (parts.Length == 2 &&
            long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) &&
            long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var d) && d != 0)
            return (n, d);
        return (0, 0);
    }

    private static double Rational(string? s)
    {
        var (n, d) = RationalParts(s);
        return d == 0 ? double.NaN : (double)n / d;
    }
}
