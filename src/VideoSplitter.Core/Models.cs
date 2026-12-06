namespace VideoSplitter.Core;

/// <summary>Progress update: a status line plus a 0..1 fraction (null = indeterminate).</summary>
public readonly record struct ProgressInfo(string Status, double? Fraction);

/// <summary>Per-clip status update raised while exporting.</summary>
public readonly record struct ClipStatus(int Number, string Status, ClipMethod Method);

public sealed record VideoInfo(
    string Path,
    string FormatName,
    double Duration,
    double StartTime,
    int VideoStreamIndex,
    string VideoCodec,
    int Width,
    int Height,
    string? PixelFormat,
    double FrameRate,
    long TimeBaseNum,
    long TimeBaseDen,
    bool HasAudio);

/// <summary>A scene-change candidate: the time of the first frame of the new shot and its scene score (0..1).</summary>
public readonly record struct SceneCandidate(double Time, double Score);

/// <summary>Every video frame's presentation time (normalized so the file starts at 0) and whether it is a keyframe.</summary>
public sealed class FrameIndex
{
    public FrameIndex(double[] times, bool[] isKeyframe, double frameDuration)
    {
        Times = times;
        IsKeyframe = isKeyframe;
        FrameDuration = frameDuration;
        KeyframeCount = isKeyframe.Count(k => k);
    }

    public double[] Times { get; }
    public bool[] IsKeyframe { get; }
    public double FrameDuration { get; }
    public int KeyframeCount { get; }
    public int Count => Times.Length;
    public double EndTime => Times[^1] + FrameDuration;

    /// <summary>Index of the frame whose time is closest to <paramref name="t"/>.</summary>
    public int NearestIndex(double t)
    {
        int i = Array.BinarySearch(Times, t);
        if (i >= 0) return i;
        i = ~i;
        if (i == 0) return 0;
        if (i >= Times.Length) return Times.Length - 1;
        return t - Times[i - 1] <= Times[i] - t ? i - 1 : i;
    }
}

/// <summary>A stretch of (near) pure black: from the first black frame to the first non-black frame.</summary>
public readonly record struct BlackInterval(double Start, double End);

public sealed record VideoAnalysis(
    VideoInfo Video,
    FrameIndex Frames,
    IReadOnlyList<SceneCandidate> Candidates,
    IReadOnlyList<BlackInterval> BlackIntervals);

public sealed record SplitOptions(double Threshold, double MinClipSeconds, bool ForceReencode, bool SkipBlackClips = true);

public enum ClipMethod
{
    /// <summary>Stream copy: bit-exact, no quality loss, original container.</summary>
    Lossless,
    /// <summary>Frame-accurate re-encode to high-quality H.264/AAC MP4.</summary>
    ReEncode,
}

public sealed class Clip
{
    /// <summary>1-based clip number.</summary>
    public required int Number { get; init; }
    public required int StartFrame { get; init; }
    /// <summary>Exclusive end frame index.</summary>
    public required int EndFrame { get; init; }
    public required double Start { get; init; }
    public required double End { get; init; }
    public required bool StartsOnKeyframe { get; init; }
    public required bool EndsOnKeyframe { get; init; }
    public required bool IsLast { get; init; }
    /// <summary>The clip is (almost) entirely black.</summary>
    public required bool IsBlack { get; init; }
    /// <summary>Not exported (a black gap, when black clips are skipped).</summary>
    public required bool Skipped { get; init; }
    /// <summary>Number used in the output file name: consecutive over exported clips only. 0 when skipped.</summary>
    public required int OutputNumber { get; init; }
    public ClipMethod Method { get; set; }

    public double Duration => End - Start;
    public int FrameCount => EndFrame - StartFrame;
}

public sealed class VideoSplitterException(string message) : Exception(message);
