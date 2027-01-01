using Jellyfin.Plugin.Detectarr.Timeline;

namespace Jellyfin.Plugin.Detectarr.Tests;

public class SuspiciousPartsTests
{
    private const double Threshold = 0.8;

    private static float[] Scores(string samples) => samples.Select(c => c switch { '#' => 0.9f, '~' => 0.6f, _ => 0.1f }).ToArray();

    private static IReadOnlyList<SuspiciousPart> Find(string samples)
    {
        var scores = Scores(samples);
        return SuspiciousParts.Find(scores, 1, TriggerTimeline.Build(scores, 1, samples.Length, new TimelineOptions(Threshold, 5, 2)), Threshold);
    }

    [Fact]
    public void FindsEveryStretchOfAnAppearance() => Assert.Equal([new SuspiciousPart(1, 4), new SuspiciousPart(6, 7)], Find(".~##..#.."));

    [Fact]
    public void IgnoresWhatCausesNoWarning() => Assert.Empty(Find("..#.........~~~~....#"));

    [Fact]
    public void ReachesTheEnd() => Assert.Equal([new SuspiciousPart(2, 5)], Find("..###"));

    [Fact]
    public void PicksTheBestSamplesApartFromEachOther()
        => Assert.Equal([3, 1, 5], SuspiciousParts.PickSamples([0.1f, 0.85f, 0.9f, 0.99f, 0.95f, 0.8f, 0.7f], 0.5, new SuspiciousPart(1, 7), Threshold, 3));

    [Fact]
    public void KeepsOnlyConfirmedParts() => Assert.Equal([0, 0, 0.9f, 0], SuspiciousParts.Keep([0.9f, 0.1f, 0.9f, 0.1f], [new SuspiciousPart(2, 3)]));
}
