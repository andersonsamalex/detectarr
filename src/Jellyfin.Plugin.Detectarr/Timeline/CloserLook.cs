namespace Jellyfin.Plugin.Detectarr.Timeline;

/// <summary>Neighbouring suspicious pictures of a sparse scan.</summary>
/// <param name="Start">The first sample.</param>
/// <param name="End">The next sample that was looked at, or the end of the video.</param>
/// <param name="Best">The sample with the highest score.</param>
public readonly record struct Moment(int Start, int End, int Best);

/// <summary>Picks the parts of a video that single frames cannot settle.</summary>
public static class CloserLook
{
    /// <summary>Scores from here on are worth a second look. A little below the default threshold.</summary>
    internal const float SuspicionLevel = 0.2f;

    /// <summary>A trigger that reaches this level twice in a row was there in between, or gone only briefly.</summary>
    internal const float CertaintyLevel = 0.8f;

    /// <summary>Returns the moments that would need a closer look and might cause a warning.</summary>
    /// <param name="scores">Scores so far of one trigger. Samples that were not looked at repeat the one before.</param>
    /// <param name="seen">The samples that were looked at, ascending.</param>
    /// <param name="threshold">The score that counts as a hit.</param>
    /// <param name="longest">The most samples a moment can span, because one picture cannot speak for more.</param>
    public static IReadOnlyList<Moment> FindMoments(float[] scores, IReadOnlyList<int> seen, double threshold, int longest)
    {
        var result = new List<Moment>();
        for (var k = 0; k < seen.Count; k++)
        {
            if (scores[seen[k]] < SuspicionLevel)
            {
                continue;
            }

            var first = k;
            var best = seen[k];
            while (k + 1 < seen.Count && scores[seen[k + 1]] >= SuspicionLevel && seen[k + 1] - seen[first] <= longest)
            {
                k++;
                best = scores[seen[k]] > scores[best] ? seen[k] : best;
            }

            var end = k + 1 < seen.Count ? seen[k + 1] : scores.Length;
            var before = first > 0 ? seen[first - 1] : seen[first];
            var isSparse = end - before > k - first + (first > 0 ? 2 : 1);
            if (isSparse && scores[best] >= threshold)
            {
                result.Add(new Moment(seen[first], end, best));
            }
        }

        return result;
    }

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
