namespace Jellyfin.Plugin.Detectarr.Timeline;

/// <summary>One continuous appearance, in seconds, after brief off-screen gaps have been bridged.</summary>
public readonly record struct Appearance(double Start, double End);

public sealed record TimelineOptions(double Threshold, double MergeGapSeconds, int MinimumHits);

/// <summary>Turns noisy per-sample scores into appearances.</summary>
public static class TriggerTimeline
{
    /// <summary>Once a trigger is on screen, it stays "present" until its score drops below this share of the threshold.</summary>
    internal const double ReleaseRatio = 0.6;

    /// <param name="scores">Score of each sample; sample i was taken at i * interval.</param>
    /// <param name="interval">Seconds between samples.</param>
    /// <param name="duration">Length of the video in seconds.</param>
    /// <param name="options">Detection settings.</param>
    public static IReadOnlyList<Appearance> Build(IReadOnlyList<float> scores, double interval, double duration, TimelineOptions options)
    {
        var result = new List<Appearance>();
        double start = 0, end = 0;
        var hits = 0;
        var active = false;

        for (var i = 0; i < scores.Count; i++)
        {
            var hit = scores[i] >= options.Threshold;
            if (!hit && !(active && scores[i] >= options.Threshold * ReleaseRatio))
            {
                active = false;
                continue;
            }

            // The trigger can have entered just after the previous sample and left just before
            // the next one, so pad by one interval on both sides: early is better than late.
            var from = Math.Max(0, (i - 1) * interval);
            var to = Math.Min(duration, (i + 1) * interval);

            // Bridge gaps before counting hits, so that two glimpses a few seconds apart confirm each other.
            if (hits > 0 && from - end > options.MergeGapSeconds)
            {
                Flush();
            }

            if (hits == 0)
            {
                start = from;
            }

            end = to;
            hits += hit ? 1 : 0;
            active = true;
        }

        Flush();
        return result;

        void Flush()
        {
            if (hits > 0 && hits >= options.MinimumHits && end > start)
            {
                result.Add(new Appearance(start, end));
            }

            hits = 0;
        }
    }
}
