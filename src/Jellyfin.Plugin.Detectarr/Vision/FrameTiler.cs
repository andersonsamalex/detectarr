using Jellyfin.Plugin.Detectarr.Configuration;

namespace Jellyfin.Plugin.Detectarr.Vision;

/// <summary>Cuts a frame into the square views that the model looks at.</summary>
public static class FrameTiler
{
    public const int ViewSize = 224;
    public const int ViewLength = 3 * ViewSize * ViewSize;

    private static readonly float[] _mean = [0.48145466f, 0.4578275f, 0.40821073f];
    private static readonly float[] _std = [0.26862954f, 0.26130258f, 0.27577711f];

    /// <summary>The length of the shorter side that frames have to be decoded at.</summary>
    public static int ShortSide(DetailLevel detail) => detail == DetailLevel.Fine ? 2 * ViewSize : ViewSize;

    /// <summary>Top-left corners and pixel strides of all views of a frame.</summary>
    public static IReadOnlyList<(int X, int Y, int Stride)> Layout(int width, int height, DetailLevel detail)
    {
        var views = new List<(int, int, int)>();
        var zoom = ShortSide(detail) / ViewSize;

        // One more view than needed to cover the frame, so that nothing central sits on a seam.
        AddGrid(zoom, 1);
        if (zoom > 1)
        {
            AddGrid(1, 0);
        }

        return views;

        void AddGrid(int stride, int extra)
        {
            foreach (var y in Offsets(height, stride * ViewSize, extra))
            {
                foreach (var x in Offsets(width, stride * ViewSize, extra))
                {
                    views.Add((x, y, stride));
                }
            }
        }
    }

    /// <summary>Writes one view as normalised CHW floats, averaging stride x stride pixels.</summary>
    public static void Extract(ReadOnlySpan<byte> rgb, int width, (int X, int Y, int Stride) view, Span<float> destination)
    {
        var (left, top, stride) = view;
        for (var channel = 0; channel < 3; channel++)
        {
            var scale = 1f / (255f * stride * stride * _std[channel]);
            var offset = _mean[channel] / _std[channel];
            var plane = destination.Slice(channel * ViewSize * ViewSize, ViewSize * ViewSize);
            for (var y = 0; y < ViewSize; y++)
            {
                for (var x = 0; x < ViewSize; x++)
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

                    plane[(y * ViewSize) + x] = (sum * scale) - offset;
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
