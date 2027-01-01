using Jellyfin.Plugin.Detectarr.Timeline;

namespace Jellyfin.Plugin.Detectarr.Tests;

public class TriggerTimelineTests
{
    private static readonly TimelineOptions _options = new(0.8, 5, 2);

    /// <summary>One sample per second: '#' present, '~' between release and entry level, '.' absent.</summary>
    private static IReadOnlyList<Appearance> Build(string samples, TimelineOptions? options = null)
        => TriggerTimeline.Build(
            samples.Select(c => c switch { '#' => 0.9f, '~' => 0.6f, _ => 0.1f }).ToArray(), 1, samples.Length, options ?? _options);

    [Fact]
    public void NothingFound() => Assert.Empty(Build("......"));

    [Fact]
    public void PadsOneSampleOnBothSides() => Assert.Equal([new Appearance(2, 6)], Build("...###...."));

    [Fact]
    public void ClampsToVideo() => Assert.Equal([new Appearance(0, 3)], Build("###"));

    [Fact]
    public void BridgesBriefAbsence() => Assert.Equal([new Appearance(1, 11)], Build("..##....###......"));

    [Fact]
    public void GapOfExactlyTheLimitIsBridgedAndLongerIsNot()
    {
        // Last hit at 3 ends at 4; the next appearance starts one sample before its first hit.
        Assert.Single(Build("..##......##.."));
        Assert.Equal([new Appearance(1, 4), new Appearance(10, 13)], Build("..##.......##.."));
    }

    [Fact]
    public void IgnoresIsolatedHit() => Assert.Empty(Build("....#....."));

    [Fact]
    public void GlimpsesApartDoNotConfirmEachOther() => Assert.Empty(Build("..#.#...#..."));

    [Fact]
    public void GlimpsesExtendAConfirmedAppearance() => Assert.Equal([new Appearance(1, 9)], Build("..#..##.#..."));

    [Fact]
    public void WeakScoresExtendButNeverStart()
    {
        Assert.Empty(Build("..~~~~.."));
        Assert.Equal([new Appearance(3, 8)], Build("..~~##~~...."));
        Assert.Equal([new Appearance(1, 4)], Build("..##.~~~~~~~"));
    }

    [Fact]
    public void SingleHitCountsWhenConfigured()
        => Assert.Equal([new Appearance(3, 5)], Build("....#.....", _options with { MinimumHits = 1 }));
}
