namespace VideoSplitter.Core;

/// <summary>Locates ffmpeg.exe and ffprobe.exe.</summary>
public sealed class FFmpegTools
{
    private FFmpegTools(string ffmpegPath, string ffprobePath)
    {
        FFmpegPath = ffmpegPath;
        FFprobePath = ffprobePath;
    }

    public string FFmpegPath { get; }
    public string FFprobePath { get; }

    public const string InstallHint =
        "Install FFmpeg (for example: winget install Gyan.FFmpeg) or copy ffmpeg.exe and ffprobe.exe " +
        "into the same folder as VideoSplitter.exe, then try again.";

    /// <summary>
    /// Search order: the application folder (and its ffmpeg\ and ffmpeg\bin\ subfolders), then every folder on PATH.
    /// </summary>
    public static FFmpegTools? Locate()
    {
        foreach (var dir in CandidateDirectories())
        {
            try
            {
                var ffmpeg = Path.Combine(dir, "ffmpeg.exe");
                var ffprobe = Path.Combine(dir, "ffprobe.exe");
                if (File.Exists(ffmpeg) && File.Exists(ffprobe))
                    return new FFmpegTools(ffmpeg, ffprobe);
            }
            catch (ArgumentException)
            {
                // Malformed PATH entry; skip it.
            }
        }
        return null;
    }

    private static IEnumerable<string> CandidateDirectories()
    {
        var baseDir = AppContext.BaseDirectory;
        yield return baseDir;
        yield return Path.Combine(baseDir, "ffmpeg");
        yield return Path.Combine(baseDir, "ffmpeg", "bin");

        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var entry in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            yield return Environment.ExpandEnvironmentVariables(entry.Trim('"'));
    }
}
