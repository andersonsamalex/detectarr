using Jellyfin.Plugin.Detectarr.Configuration;

namespace Jellyfin.Plugin.Detectarr.Vision;

/// <summary>The square pictures that a model was trained with.</summary>
/// <param name="Size">Width and height in pixels.</param>
/// <param name="Mean">Subtracted from red, green and blue, each from 0 to 1.</param>
/// <param name="Deviation">What the results are then divided by.</param>
public sealed record ViewFormat(int Size, float[] Mean, float[] Deviation)
{
    /// <summary>Gets the count of numbers in one view.</summary>
    public int Length => 3 * Size * Size;
}

/// <summary>Cuts a frame into the square views that the model looks at.</summary>
public static class FrameTiler
{
    /// <summary>The length of the shorter side that frames have to be decoded at.</summary>
    public static int ShortSide(ViewFormat format, DetailLevel detail) => detail == DetailLevel.Fine ? 2 * format.Size : format.Size;

    /// <summary>Top-left corners and pixel strides of all views of a frame.</summary>
    public static IReadOnlyList<(int X, int Y, int Stride)> Layout(int width, int height, ViewFormat format, DetailLevel detail)
    {
        var views = new List<(int, int, int)>();
        var zoom = ShortSide(format, detail) / format.Size;

        // One more view than needed to cover the frame, so that nothing central sits on a seam.
        AddGrid(zoom, 1);
        if (zoom > 1)
        {
            AddGrid(1, 0);
        }

        return views;

        void AddGrid(int stride, int extra)
        {
            foreach (var y in Offsets(height, stride * format.Size, extra))
            {
                foreach (var x in Offsets(width, stride * format.Size, extra))
                {
                    views.Add((x, y, stride));
                }
            }
        }
    }

    /// <summary>Writes one view as normalised CHW floats, averaging stride x stride pixels.</summary>
    public static void Extract(ReadOnlySpan<byte> rgb, int width, (int X, int Y, int Stride) view, ViewFormat format, Span<float> destination)
    {
        var size = format.Size;
        var (left, top, stride) = view;
        for (var channel = 0; channel < 3; channel++)
        {
            var scale = 1f / (255f * stride * stride * format.Deviation[channel]);
            var offset = format.Mean[channel] / format.Deviation[channel];
            var plane = destination.Slice(channel * size * size, size * size);
            for (var y = 0; y < size; y++)
            {
                for (var x = 0; x < size; x++)
                {
                    var sum = 0;
                    for (var dy = 0; dy < stride; dy++)
                    {
                        var pixel = (((((top + (y * stride) + dy) * width) + left + (x * stride)) * 3) + channel);
                        for (var dx = 0; dx < stride; dx++)
                        {
                            sum += rgb[pixel + (dx * 3)];
                        }
                    }

                    plane[(y * size) + x] = (sum * scale) - offset;
                }
            }
        }
    }

    private static IEnumerable<int> Offsets(int length, int size, int extra)
    {
        var slack = length - size;

        // Ignore overhangs of under 10%; a whole extra view would show nothing new.
        var count = slack * 10 <= size ? 1 : (int)Math.Ceiling(length / (double)size) + extra;
        return count == 1
            ? [slack / 2]
            : Enumerable.Range(0, count).Select(i => (int)Math.Round(slack * (double)i / (count - 1)));
    }
}
