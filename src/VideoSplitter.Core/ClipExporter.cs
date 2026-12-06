using System.Globalization;
using System.Text;

namespace VideoSplitter.Core;

/// <summary>
/// Writes the clips to disk.
/// Lossless clips are produced in a single stream-copy pass (segment muxer split exactly at keyframes);
/// the rest are re-encoded frame-accurately to H.264/AAC MP4.
/// </summary>
public sealed class ClipExporter(FFmpegTools tools)
{
    /// <summary>x264 constant-rate factor. 16 is visually transparent for most material.</summary>
    public int Crf { get; init; } = 16;
    public string Preset { get; init; } = "slow";
    public string AudioBitrate { get; init; } = "320k";

    // A stream copy is mostly disk I/O; weight it lightly for the overall progress bar.
    private const double CopyWorkFactor = 0.1;

    private static readonly HashSet<string> MovFamily = new(StringComparer.OrdinalIgnoreCase) { ".mp4", ".mov", ".m4v" };

    /// <summary>Output file for a clip. Numbering is consecutive over exported clips (skipped black gaps leave no hole).</summary>
    public static string GetOutputPath(VideoAnalysis analysis, Clip clip, IReadOnlyList<Clip> clips, string outputFolder)
    {
        string baseName = Path.GetFileNameWithoutExtension(analysis.Video.Path);
        int exportedCount = clips.Count(c => !c.Skipped);
        int digits = Math.Max(3, exportedCount.ToString(CultureInfo.InvariantCulture).Length);
        string number = clip.OutputNumber.ToString(CultureInfo.InvariantCulture).PadLeft(digits, '0');
        string ext = clip.Method == ClipMethod.Lossless ? CopyExtension(analysis) : ".mp4";
        return Path.Combine(outputFolder, $"{baseName}_{number}{ext}");
    }

    /// <summary>Lossless clips keep the source container (it is known to support the source codecs).</summary>
    private static string CopyExtension(VideoAnalysis analysis)
    {
        var ext = Path.GetExtension(analysis.Video.Path);
        return string.IsNullOrEmpty(ext) ? ".mkv" : ext.ToLowerInvariant();
    }

    public async Task ExportAsync(
        VideoAnalysis analysis,
        IReadOnlyList<Clip> clips,
        string outputFolder,
        IProgress<ProgressInfo>? progress = null,
        IProgress<ClipStatus>? clipStatus = null,
        IProgress<string>? log = null,
        CancellationToken ct = default)
    {
        if (clips.Count == 0) return;
        Directory.CreateDirectory(outputFolder);

        double losslessWork = clips.Where(c => !c.Skipped && c.Method == ClipMethod.Lossless).Sum(c => c.Duration) * CopyWorkFactor;
        double totalWork() => Math.Max(1e-6, losslessWork + clips.Where(c => !c.Skipped && c.Method == ClipMethod.ReEncode).Sum(c => c.Duration));
        double done = 0;

        foreach (var c in clips)
            clipStatus?.Report(new(c.Number, c.Skipped ? "Skipped (black)" : "Queued", c.Method));

        // ---- Pass 1: lossless stream copy
        if (clips.Any(c => !c.Skipped && c.Method == ClipMethod.Lossless))
        {
            var copyProgress = new RelayProgress<double>(f =>
                progress?.Report(new($"Copying lossless clips… {f:P0}", Math.Clamp(f * losslessWork / totalWork(), 0, 1))));
            await CopyLosslessClipsAsync(analysis, clips, outputFolder, copyProgress, clipStatus, log, ct).ConfigureAwait(false);
            done += losslessWork;
        }

        // ---- Pass 2: re-encode (includes any clip that fell back from lossless)
        var reencode = clips.Where(c => !c.Skipped && c.Method == ClipMethod.ReEncode).ToList();
        if (reencode.Count > 0)
            await EnsureEncodersAsync(ct).ConfigureAwait(false);

        for (int i = 0; i < reencode.Count; i++)
        {
            var clip = reencode[i];
            string label = $"Re-encoding clip {clip.Number} ({i + 1} of {reencode.Count})";
            clipStatus?.Report(new(clip.Number, "Encoding…", clip.Method));
            double baseDone = done;
            var clipProgress = new RelayProgress<double>(f =>
            {
                progress?.Report(new($"{label}… {f:P0}", Math.Clamp((baseDone + f * clip.Duration) / totalWork(), 0, 1)));
                clipStatus?.Report(new(clip.Number, $"Encoding… {f:P0}", clip.Method));
            });

            var outPath = GetOutputPath(analysis, clip, clips, outputFolder);
            await ReencodeClipAsync(analysis, clip, outPath, clipProgress, ct).ConfigureAwait(false);
            log?.Report($"Clip {clip.Number}: re-encoded → {Path.GetFileName(outPath)}");
            clipStatus?.Report(new(clip.Number, "Done (re-encoded)", clip.Method));
            done += clip.Duration;
        }

        progress?.Report(new("Finished", 1));
    }

    // ------------------------------------------------------------------ lossless

    private async Task CopyLosslessClipsAsync(
        VideoAnalysis analysis,
        IReadOnlyList<Clip> clips,
        string outputFolder,
        IProgress<double> progress,
        IProgress<ClipStatus>? clipStatus,
        IProgress<string>? log,
        CancellationToken ct)
    {
        var video = analysis.Video;
        double fd = analysis.Frames.FrameDuration;
        string ext = CopyExtension(analysis);

        foreach (var c in clips.Where(c => !c.Skipped && c.Method == ClipMethod.Lossless))
            clipStatus?.Report(new(c.Number, "Copying…", c.Method));

        // Split at every clip start that is a keyframe. Segments whose clip must be re-encoded are discarded.
        var splitClips = clips.Skip(1).Where(c => c.StartsOnKeyframe).ToList();

        var tempDir = Path.Combine(outputFolder, ".videosplitter-tmp-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        var handled = new HashSet<int>();
        try
        {
            string listPath = Path.Combine(tempDir, "segments.csv");
            var args = new List<string>
            {
                "-hide_banner", "-nostdin", "-nostats", "-loglevel", "error", "-progress", "pipe:1", "-y",
                "-i", video.Path,
                "-map", $"0:{video.VideoStreamIndex}", "-map", "0:a?",
                "-c", "copy", "-f", "segment",
            };
            if (splitClips.Count > 0)
            {
                // Split by frame number rather than time: the segmenter's timeline offset varies by container
                // (e.g. MPEG-TS), but frame counts don't. Before a closed-GOP keyframe, the number of packets in
                // decode order equals the keyframe's presentation index.
                args.Add("-segment_frames");
                args.Add(string.Join(",", splitClips.Select(c => c.StartFrame.ToString(CultureInfo.InvariantCulture))));
            }
            else
            {
                args.Add("-segment_time");
                args.Add("100000000"); // one segment for the whole file
            }
            args.AddRange(["-reset_timestamps", "1", "-segment_list", listPath, "-segment_list_type", "csv"]);
            if (MovFamily.Contains(ext))
                args.AddRange(["-segment_format_options", "movflags=+faststart"]);
            // '%' in the folder name would be read as part of the numbering pattern.
            args.Add(Path.Combine(tempDir.Replace("%", "%%"), "seg_%05d" + ext));

            var result = await ProcessRunner.RunAsync(tools.FFmpegPath, args,
                line => ReportOutTime(line, video.Duration, progress), null, ct).ConfigureAwait(false);

            if (result.ExitCode != 0)
            {
                log?.Report($"Lossless copy failed; affected clips will be re-encoded instead.{Environment.NewLine}{result.ErrorTail}");
            }
            else if (ReadSegmentList(listPath) is var segments && !SegmentsMatch(segments, splitClips, fd))
            {
                log?.Report("Lossless copy produced unexpected segment boundaries; affected clips will be re-encoded instead.");
            }
            else
            {
                foreach (var seg in segments)
                {
                    // Segment 0 is the first clip; segment k is the k-th clip that starts on a keyframe.
                    Clip clip = seg.Index == 0 ? clips[0] : splitClips[seg.Index - 1];
                    if (clip.Skipped || clip.Method != ClipMethod.Lossless) continue;

                    var source = Path.Combine(tempDir, seg.FileName);
                    if (!File.Exists(source)) continue;
                    var dest = GetOutputPath(analysis, clip, clips, outputFolder);
                    File.Move(source, dest, overwrite: true);
                    handled.Add(clip.Number);
                    log?.Report($"Clip {clip.Number}: copied losslessly → {Path.GetFileName(dest)}");
                    clipStatus?.Report(new(clip.Number, "Done (lossless)", clip.Method));
                }
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { /* best effort */ }
        }

        foreach (var clip in clips.Where(c => !c.Skipped && c.Method == ClipMethod.Lossless && !handled.Contains(c.Number)))
        {
            clip.Method = ClipMethod.ReEncode;
            log?.Report($"Clip {clip.Number}: could not be copied losslessly; it will be re-encoded.");
            clipStatus?.Report(new(clip.Number, "Queued", clip.Method));
        }
    }

    private sealed record Segment(int Index, string FileName, double Start, double End);

    /// <summary>
    /// The segmenter's reported times can be shifted by a constant (e.g. the B-frame delay in MP4),
    /// so check that there is one segment per split point and that every split sits at the same offset
    /// from the keyframe it was meant to land on.
    /// </summary>
    private static bool SegmentsMatch(List<Segment> segments, List<Clip> splitClips, double frameDuration)
    {
        if (segments.Count != splitClips.Count + 1) return false;
        if (splitClips.Count == 0) return true;
        var offsets = splitClips.Select((c, i) => segments[i + 1].Start - c.Start).ToList();
        return offsets.Max() - offsets.Min() <= frameDuration * 0.5;
    }

    private static List<Segment> ReadSegmentList(string listPath)
    {
        var segments = new List<Segment>();
        if (!File.Exists(listPath)) return segments;
        foreach (var raw in File.ReadAllLines(listPath, Encoding.UTF8))
        {
            // Lines look like: seg_00003.mp4,12.345678,20.020000
            var parts = raw.Split(',');
            if (parts.Length < 3) continue;
            if (!double.TryParse(parts[^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var start)) continue;
            double.TryParse(parts[^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var end);
            var name = string.Join(",", parts[..^2]).Trim('"');
            segments.Add(new Segment(segments.Count, name, start, end));
        }
        return segments;
    }

    // ------------------------------------------------------------------ re-encode

    private async Task ReencodeClipAsync(VideoAnalysis analysis, Clip clip, string outPath, IProgress<double> progress, CancellationToken ct)
    {
        var video = analysis.Video;
        double fd = analysis.Frames.FrameDuration;

        // Seek a quarter frame early so the clip's first frame is never lost to rounding,
        // and stop half a frame before the next clip's first frame.
        double seek = Math.Max(0, clip.Start - fd * 0.25);

        var args = new List<string> { "-hide_banner", "-nostdin", "-nostats", "-loglevel", "error", "-progress", "pipe:1", "-y" };
        if (seek > 0) args.AddRange(["-ss", TimeFormat.Arg(seek)]);
        args.AddRange(["-i", video.Path]);
        if (!clip.IsLast) args.AddRange(["-t", TimeFormat.Arg(clip.End - seek - fd * 0.5)]);
        args.AddRange(["-map", $"0:{video.VideoStreamIndex}", "-map", "0:a?", "-sn", "-dn"]);

        // yuv420p (needed for broad player compatibility) requires even dimensions.
        if (video.Width % 2 != 0 || video.Height % 2 != 0)
            args.AddRange(["-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2"]);

        args.AddRange([
            "-c:v", "libx264", "-preset", Preset, "-crf", Crf.ToString(CultureInfo.InvariantCulture),
            "-pix_fmt", "yuv420p",
            "-c:a", "aac", "-b:a", AudioBitrate,
            "-movflags", "+faststart",
            outPath,
        ]);

        try
        {
            var result = await ProcessRunner.RunAsync(tools.FFmpegPath, args,
                line => ReportOutTime(line, clip.Duration, progress), null, ct).ConfigureAwait(false);
            if (result.ExitCode != 0)
                throw new VideoSplitterException($"Re-encoding clip {clip.Number} failed.{Environment.NewLine}{result.ErrorTail}");
        }
        catch
        {
            try { File.Delete(outPath); } catch { /* best effort */ }
            throw;
        }
    }

    private bool? _hasLibx264;

    private async Task EnsureEncodersAsync(CancellationToken ct)
    {
        if (_hasLibx264 == null)
        {
            bool found = false;
            await ProcessRunner.RunAsync(tools.FFmpegPath, ["-hide_banner", "-encoders"],
                line => { if (line.Contains(" libx264 ", StringComparison.Ordinal)) found = true; }, null, ct).ConfigureAwait(false);
            _hasLibx264 = found;
        }
        if (_hasLibx264 == false)
            throw new VideoSplitterException(
                "This FFmpeg build has no H.264 (libx264) encoder, so clips that can't be copied losslessly can't be exported. " +
                "Install a full FFmpeg build (e.g. winget install Gyan.FFmpeg).");
    }

    /// <summary>Invokes the handler synchronously (unlike Progress&lt;T&gt;, which posts and can reorder updates).</summary>
    private sealed class RelayProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    private static void ReportOutTime(string line, double duration, IProgress<double> progress)
    {
        if (duration > 0 && line.StartsWith("out_time_us=", StringComparison.Ordinal) &&
            long.TryParse(line.AsSpan(12), NumberStyles.Integer, CultureInfo.InvariantCulture, out var us))
            progress.Report(Math.Clamp(us / 1e6 / duration, 0, 1));
    }
}
