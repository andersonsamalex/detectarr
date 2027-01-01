namespace Jellyfin.Plugin.Detectarr.Tests;

public class PassResultTests
{
    [Fact]
    public void ContinuesFromTheLastChangeThatWasScored()
    {
        // The change at 6 was read but not scored yet.
        var cut = new PassResult(false, 1.5, [[1, 1, 2, 2, 2, 2]], [0, 2, 6]).CutToLastChange();
        Assert.Equal([1f, 1f], cut.Scores[0]);
        Assert.Equal([0], cut.Changes);
    }

    [Fact]
    public void NothingScoredMeansStartingOver()
    {
        var cut = new PassResult(false, 1.5, [[]], [0]).CutToLastChange();
        Assert.Equal(0, cut.SampleCount);
        Assert.Empty(cut.Changes);
    }
}
