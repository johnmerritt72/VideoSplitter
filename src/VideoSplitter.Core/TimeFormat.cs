using System.Globalization;

namespace VideoSplitter.Core;

public static class TimeFormat
{
    /// <summary>h:mm:ss.fff</summary>
    public static string Format(double seconds)
    {
        if (double.IsNaN(seconds) || seconds < 0) seconds = 0;
        return TimeSpan.FromSeconds(seconds).ToString(@"h\:mm\:ss\.fff", CultureInfo.InvariantCulture);
    }

    /// <summary>Seconds formatted for an ffmpeg command line.</summary>
    internal static string Arg(double seconds) =>
        Math.Max(0, seconds).ToString("0.000000", CultureInfo.InvariantCulture);
}
