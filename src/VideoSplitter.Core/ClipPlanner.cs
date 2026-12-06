namespace VideoSplitter.Core;

/// <summary>Turns scene candidates into a clip list and decides, per clip, whether it can be copied losslessly.</summary>
public static class ClipPlanner
{
    /// <summary>A clip counts as black when at least this share of it lies inside black intervals.</summary>
    private const double BlackCoverage = 0.95;

    public static List<Clip> BuildClips(VideoAnalysis analysis, SplitOptions options)
    {
        var frames = analysis.Frames;

        // Snap every candidate above the threshold to the exact frame it belongs to.
        var cutFrames = new SortedSet<int>();
        void AddCut(double time)
        {
            int i = frames.NearestIndex(time);
            if (i > 0) cutFrames.Add(i);
        }
        foreach (var c in analysis.Candidates)
            if (c.Score >= options.Threshold) AddCut(c.Time);

        // Cuts into and out of black always count, whatever their scene score.
        foreach (var b in analysis.BlackIntervals)
        {
            AddCut(b.Start);
            // blackdetect reports a trailing black stretch as ending on the last frame; that's not a cut.
            if (b.End < frames.Times[^1] - frames.FrameDuration * 0.5) AddCut(b.End);
        }

        // Enforce the minimum clip length (keeps the first cut of a too-close pair, e.g. a flash frame).
        double minLen = Math.Max(0, options.MinClipSeconds);
        var cuts = new List<int>();
        double lastStart = frames.Times[0];
        foreach (int i in cutFrames)
        {
            if (frames.Times[i] - lastStart + 1e-9 < minLen) continue;
            cuts.Add(i);
            lastStart = frames.Times[i];
        }
        while (cuts.Count > 0 && frames.EndTime - frames.Times[cuts[^1]] + 1e-9 < minLen)
            cuts.RemoveAt(cuts.Count - 1);

        // Boundaries: first frame, each cut, then "end of video".
        var starts = new List<int>(cuts.Count + 1) { 0 };
        starts.AddRange(cuts);

        var clips = new List<Clip>(starts.Count);
        int outputNumber = 0;
        for (int k = 0; k < starts.Count; k++)
        {
            bool isLast = k == starts.Count - 1;
            int startFrame = starts[k];
            int endFrame = isLast ? frames.Count : starts[k + 1];
            double start = frames.Times[startFrame];
            double end = isLast ? frames.EndTime : frames.Times[endFrame];

            bool startsOnKey = frames.IsKeyframe[startFrame];
            bool endsOnKey = isLast || frames.IsKeyframe[endFrame];
            bool isBlack = BlackShare(analysis.BlackIntervals, start, end) >= BlackCoverage;
            bool skipped = isBlack && options.SkipBlackClips;

            clips.Add(new Clip
            {
                Number = k + 1,
                StartFrame = startFrame,
                EndFrame = endFrame,
                Start = start,
                End = end,
                StartsOnKeyframe = startsOnKey,
                EndsOnKeyframe = endsOnKey,
                IsLast = isLast,
                IsBlack = isBlack,
                Skipped = skipped,
                OutputNumber = skipped ? 0 : ++outputNumber,
                Method = !options.ForceReencode && startsOnKey && endsOnKey ? ClipMethod.Lossless : ClipMethod.ReEncode,
            });
        }
        return clips;
    }

    private static double BlackShare(IReadOnlyList<BlackInterval> black, double start, double end)
    {
        double length = end - start;
        if (length <= 0) return 0;
        double covered = 0;
        foreach (var b in black)
            covered += Math.Max(0, Math.Min(end, b.End) - Math.Max(start, b.Start));
        return covered / length;
    }
}
