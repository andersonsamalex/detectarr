using System.Buffers.Binary;
using Jellyfin.Plugin.Detectarr.Subtitles;

namespace Jellyfin.Plugin.Detectarr.Tests;

public class PgsTests
{
    private static float Area(IReadOnlyList<(float X, float Y)> outline)
        => outline.Zip(outline.Skip(1).Append(outline[0]), (a, b) => ((a.X * b.Y) - (b.X * a.Y)) / 2).Sum();

    private static byte[] Segment(double time, byte type, params byte[] data)
    {
        var result = new byte[13 + data.Length];
        result[0] = (byte)'P';
        result[1] = (byte)'G';
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(2), (uint)(time * 90000));
        result[10] = type;
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(11), (ushort)data.Length);
        data.CopyTo(result, 13);
        return result;
    }

    /// <summary>A white 4x2 block at 100,1000 on a 1920x1080 canvas, shown from 1 to 3 seconds.</summary>
    private static MemoryStream Sample() => new(
    [
        .. Segment(1, 0x16, 0x07, 0x80, 0x04, 0x38, 0x10, 0, 0, 0x80, 0, 0, 1, 0, 0, 0, 0, 0, 100, 0x03, 0xe8),
        .. Segment(1, 0x14, 0, 0, 1, 235, 128, 128, 255),
        .. Segment(1, 0x15, 0, 0, 0, 0xc0, 0, 0, 12, 0, 4, 0, 2, 0, 0x84, 1, 0, 0, 1, 1, 1, 1, 0, 0),
        .. Segment(1, 0x80),
        .. Segment(2, 0x16, 0x07, 0x80, 0x04, 0x38, 0x10, 0, 1, 0, 0x80, 0, 1, 0, 0, 0, 0, 0, 100, 0x03, 0xe8), // a fade
        .. Segment(2, 0x80),
        .. Segment(3, 0x16, 0x07, 0x80, 0x04, 0x38, 0x10, 0, 2, 0, 0, 0, 0),
        .. Segment(3, 0x80)
    ]);

    [Fact]
    public void ReadsPicturesAndTimes()
    {
        var screen = Assert.Single(PgsReader.Read(Sample()));
        Assert.Equal((1, 3, 1920), (screen.Start, screen.End, screen.CanvasWidth));
        var picture = Assert.Single(screen.Pictures);
        Assert.Equal((100, 1000, 4, 2), (picture.X, picture.Y, picture.Width, picture.Height));
        Assert.All(picture.Pixels, p => Assert.Equal(1, p));
    }

    [Fact]
    public void CutOffFileKeepsWhatWasComplete()
    {
        var sample = Sample().ToArray();
        Assert.Single(PgsReader.Read(new MemoryStream(sample[..^5])));
    }

    [Fact]
    public void MovesSubtitlesFromTheBlackBarIntoThePicture()
    {
        var script = PgsConverter.Convert(Sample(), 1920 / 800d);
        Assert.Contains("PlayResY: 800", script, StringComparison.Ordinal);
        Assert.Contains("Dialogue: 0,0:00:01.00,0:00:03.00,", script, StringComparison.Ordinal);

        // 3% above the lower edge instead of at 1000 - 140. The outline starts half a pixel outside.
        Assert.Contains(@"\pos(100,774)", script, StringComparison.Ordinal);
        Assert.Contains(@"\1c&HFFFFFF&", script, StringComparison.Ordinal);
    }

    [Fact]
    public void NoSubtitlesIsAnError() => Assert.Throws<InvalidDataException>(() => PgsConverter.Convert(new MemoryStream(), 1.78));

    [Fact]
    public void HolesRunInTheOppositeDirection()
    {
        // A ring: 7x7 with a hole of 3x3.
        var ring = Enumerable.Range(0, 49).Select(i => i / 7 is >= 2 and <= 4 && i % 7 is >= 2 and <= 4 ? 0f : 1f).ToArray();
        var areas = ShapeTracer.Trace(ring, 7, 7, 0.1f).Select(Area).OrderBy(Math.Abs).ToList();
        Assert.Equal(2, areas.Count);
        Assert.True(areas[0] * areas[1] < 0);
        Assert.InRange(Math.Abs(areas[0]), 8, 12);
        Assert.InRange(Math.Abs(areas[1]), 46, 50);
    }

    [Fact]
    public void DiagonalNeighboursBecomeSeparateClosedShapes()
        => Assert.Equal(2, ShapeTracer.Trace([1, 0, 0, 1], 2, 2, 0).Count);
}
