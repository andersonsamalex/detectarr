namespace Jellyfin.Plugin.Detectarr.Timeline;

/// <summary>Picks the parts of a video that single frames cannot settle.</summary>
public static class CloserLook
{
    /// <summary>Scores from here on are worth a second look. Measured on films: about 20 pictures an hour reach this.</summary>
    internal const float SuspicionLevel = 0.3f;

    /// <summary>A trigger that reaches this level twice in a row was there in between, or gone only briefly.</summary>
    internal const float CertaintyLevel = 0.8f;

    /// <param name="scores">Scores so far, as [trigger][sample]. Samples that were not looked at repeat the one before.</param>
    /// <param name="seen">The samples that were looked at, ascending, starting with 0.</param>
    /// <param name="reported">Ranges of samples to look at in any case.</param>
    /// <returns>Ranges of samples; the end is exclusive. They neither overlap nor touch.</returns>
    public static IReadOnlyList<(int Start, int End)> Find(float[][] scores, IReadOnlyList<int> seen, IReadOnlyList<(int Start, int End)> reported)
    {
        var count = scores.Length == 0 ? 0 : scores[0].Length;
        var ranges = new List<(int Start, int End)>();
        for (var k = 0; k < seen.Count; k++)
        {
            var start = seen[k];
            var end = k + 1 < seen.Count ? seen[k + 1] : count;
            var isSettled = end - start == 1 // nothing in between
                || (scores.All(s => IsSettled(s[start], end < count ? s[end] : 0)) && !reported.Any(r => r.Start < end && start < r.End));
            if (isSettled)
            {
                continue;
            }

            if (ranges.Count > 0 && ranges[^1].End >= start)
            {
                ranges[^1] = (ranges[^1].Start, end);
            }
            else
            {
                ranges.Add((start, end));
            }
        }

        return ranges;

        // Neither end is suspicious, or both are certain. Otherwise it came or went in between.
        static bool IsSettled(float before, float after)
            => Math.Max(before, after) < SuspicionLevel || Math.Min(before, after) >= CertaintyLevel;
    }
}
