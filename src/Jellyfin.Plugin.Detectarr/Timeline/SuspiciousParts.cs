namespace Jellyfin.Plugin.Detectarr.Timeline;

/// <summary>An uninterrupted stretch of samples in which a trigger seems to be on screen.</summary>
public readonly record struct SuspiciousPart(int From, int To);

/// <summary>Finds what needs a second opinion, and applies it.</summary>
public static class SuspiciousParts
{
    /// <summary>Returns the stretches that would cause a warning.</summary>
    public static IReadOnlyList<SuspiciousPart> Find(IReadOnlyList<float> scores, double interval, IReadOnlyList<Appearance> appearances, double threshold)
    {
        var result = new List<SuspiciousPart>();
        for (var i = 0; i < scores.Count; i++)
        {
            if (scores[i] < threshold * TriggerTimeline.ReleaseRatio)
            {
                continue;
            }

            var from = i;
            var isHit = false;
            for (; i < scores.Count && scores[i] >= threshold * TriggerTimeline.ReleaseRatio; i++)
            {
                isHit |= scores[i] >= threshold;
            }

            if (isHit && appearances.Any(a => a.Start < i * interval && a.End > from * interval))
            {
                result.Add(new SuspiciousPart(from, i));
            }
        }

        return result;
    }

    /// <summary>Returns the samples that show the trigger best, at most <paramref name="count"/> and at least a second apart.</summary>
    public static IReadOnlyList<int> PickSamples(IReadOnlyList<float> scores, double interval, SuspiciousPart part, double threshold, int count)
    {
        var picked = new List<int>();
        foreach (var i in Enumerable.Range(part.From, part.To - part.From).Where(i => scores[i] >= threshold).OrderByDescending(i => scores[i]))
        {
            if (picked.Count < count && picked.TrueForAll(p => Math.Abs(p - i) * interval >= 1))
            {
                picked.Add(i);
            }
        }

        return picked;
    }

    /// <summary>Returns the scores with everything outside the given parts set to zero.</summary>
    public static float[] Keep(IReadOnlyList<float> scores, IEnumerable<SuspiciousPart> parts)
    {
        var result = new float[scores.Count];
        foreach (var part in parts)
        {
            for (var i = part.From; i < part.To; i++)
            {
                result[i] = scores[i];
            }
        }

        return result;
    }
}
