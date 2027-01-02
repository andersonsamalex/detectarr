using Jellyfin.Plugin.Detectarr.Timeline;
using Jellyfin.Plugin.Detectarr.Vision;

namespace Jellyfin.Plugin.Detectarr.Tests;

public class QuickScanTests
{
    private static float[] Scores(int count, int from = 0, int to = 0)
        => Enumerable.Range(0, count).Select(i => i >= from && i < to ? 0.9f : 0.1f).ToArray();

    private static Frame Picture(Action<byte[]>? change = null)
    {
        var rgb = Enumerable.Repeat((byte)100, 64 * 48 * 3).ToArray();
        change?.Invoke(rgb);
        return new Frame(64, 48, rgb);
    }

    [Fact]
    public void LooksAtReportedPartsEvenIfNothingIsSuspicious()
        => Assert.Equal([(10, 30)], CloserLook.Find([Scores(40)], [0, 10, 20, 30], [(15, 21), (400, 500)]));

    [Fact]
    public void QuietVideoNeedsNoCloserLook()
        => Assert.Empty(CloserLook.Find([Scores(40)], [0, 10, 20, 30], []));

    [Fact]
    public void LooksFromTheSampleBeforeToTheOneAfter()
        => Assert.Equal([(10, 30)], CloserLook.Find([Scores(40), Scores(40, 20, 30)], [0, 10, 20, 30], []));

    [Fact]
    public void JoinsNeighbouringRanges()
        => Assert.Equal([(0, 40)], CloserLook.Find([Scores(50, 10, 20), Scores(50, 30, 40)], [0, 10, 20, 30, 40], []));

    [Fact]
    public void OnlyTheEdgesOfALongAppearanceNeedIt()
        => Assert.Equal([(0, 10), (30, 40)], CloserLook.Find([Scores(50, 10, 40)], [0, 10, 20, 30, 40], []));

    [Fact]
    public void HandlesTheEnds()
        => Assert.Equal([(0, 10), (20, 40)], CloserLook.Find([Scores(40, 0, 10), Scores(40, 30, 40)], [0, 10, 20, 30], []));

    [Fact]
    public void SkipsWhatWasAlreadySeenSampleBySample()
        => Assert.Equal([(0, 10)], CloserLook.Find([Scores(13, 10, 12)], [0, 10, 11, 12], []));

    private static float[] Sparse(int count, params (int Sample, float Score)[] seen)
    {
        var scores = new float[count];
        foreach (var (sample, score) in seen)
        {
            scores.AsSpan(sample).Fill(score);
        }

        return scores;
    }

    [Fact]
    public void NeighbouringSuspiciousPicturesAreOneMoment()
        => Assert.Equal([new Moment(10, 30, 20)], CloserLook.FindMoments(Sparse(40, (10, 0.3f), (20, 0.5f), (30, 0)), [0, 10, 20, 30], 0.25, 20));

    [Fact]
    public void OnePictureDoesNotSpeakForALongTime()
        => Assert.Equal([new Moment(0, 20, 10), new Moment(20, 40, 20)], CloserLook.FindMoments(Sparse(40, (0, 0.3f), (10, 0.9f), (20, 0.6f), (30, 0.4f)), [0, 10, 20, 30], 0.25, 15));

    [Fact]
    public void WeakMomentsAreNotWorthACheck()
        => Assert.Empty(CloserLook.FindMoments(Sparse(40, (10, 0.22f), (20, 0)), [0, 10, 20, 30], 0.25, 20));

    [Fact]
    public void MomentsSeenSampleBySampleNeedNoCloserLook()
        => Assert.Empty(CloserLook.FindMoments(Sparse(6, (2, 0.5f), (4, 0)), [0, 1, 2, 3, 4, 5], 0.25, 20));

    [Fact]
    public void AMomentCanReachTheEnd()
        => Assert.Equal([new Moment(30, 40, 30)], CloserLook.FindMoments(Sparse(40, (30, 0.5f)), [0, 10, 20, 30], 0.25, 20));

    [Fact]
    public void GrainIsTheSamePicture()
    {
        var random = new Random(1);
        Assert.True(FrameComparer.IsSamePicture(Picture(), Picture(p =>
        {
            for (var i = 0; i < p.Length; i++)
            {
                p[i] = (byte)(p[i] + random.Next(-15, 16));
            }
        })));
    }

    [Fact]
    public void SomethingSmallIsAChange()
        => Assert.False(FrameComparer.IsSamePicture(Picture(), Picture(p =>
        {
            // 6x6 dark pixels
            for (var y = 20; y < 26; y++)
            {
                Array.Clear(p, ((y * 64) + 36) * 3, 18);
            }
        })));
}
