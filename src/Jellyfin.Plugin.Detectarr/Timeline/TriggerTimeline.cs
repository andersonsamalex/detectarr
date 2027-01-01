namespace Jellyfin.Plugin.Detectarr.Timeline;

/// <summary>One continuous appearance, in seconds, after brief off-screen gaps have been bridged.</summary>
public readonly record struct Appearance(double Start, double End);

/// <param name="Threshold">The score that counts as a hit.</param>
/// <param name="MergeGapSeconds">The longest absence that still counts as the same appearance.</param>
/// <param name="MinimumHits">How many hits in a row an appearance has to contain.</param>
public sealed record TimelineOptions(double Threshold, double MergeGapSeconds, int MinimumHits);

/// <summary>Turns noisy per-sample scores into appearances.</summary>
public static class TriggerTimeline
{
    /// <summary>Weak scores prove little, so an appearance with a high threshold must not last on them.</summary>
    private const double LowestRelease = 0.48;

    /// <summary>Once a trigger is on screen, it stays "present" until its score drops below this level.</summary>
    internal static double Release(double threshold) => Math.Min(threshold, Math.Max(threshold * 0.6, LowestRelease));

    /// <param name="scores">Score of each sample; sample i was taken at i * interval.</param>
    /// <param name="interval">Seconds between samples.</param>
    /// <param name="duration">Length of the video in seconds.</param>
    /// <param name="options">Detection settings.</param>
    public static IReadOnlyList<Appearance> Build(IReadOnlyList<float> scores, double interval, double duration, TimelineOptions options)
    {
        var result = new List<Appearance>();
        double start = 0, end = 0;
        var inARow = 0;
        var hits = 0; // the most in a row
        var hasHits = false;
        var active = false;

        for (var i = 0; i < scores.Count; i++)
        {
            var hit = scores[i] >= options.Threshold;
            inARow = hit ? inARow + 1 : 0;
            if (!hit && !(active && scores[i] >= Release(options.Threshold)))
            {
                active = false;
                continue;
            }

            // The trigger can have entered just after the previous sample and left just before
            // the next one, so pad by one interval on both sides: early is better than late.
            var from = Math.Max(0, (i - 1) * interval);
            var to = Math.Min(duration, (i + 1) * interval);

            if (hasHits && from - end > options.MergeGapSeconds)
            {
                Flush();
            }

            if (!hasHits)
            {
                start = from;
                hasHits = true;
            }

            end = to;
            hits = Math.Max(hits, inARow);
            active = true;
        }

        Flush();
        return result;

        void Flush()
        {
            // Random errors do not repeat in the next frame.
            if (hasHits && hits >= options.MinimumHits && end > start)
            {
                result.Add(new Appearance(start, end));
            }

            hits = 0;
            hasHits = false;
        }
    }
}
