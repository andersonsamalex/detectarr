namespace Jellyfin.Plugin.Detectarr.Vision;

/// <summary>Recognises frames that show the same picture as an earlier one, so that they need no detection.</summary>
public static class FrameComparer
{
    private const int BlockSize = 16;

    // Difference in average brightness (0-255) that a single block needs to count as a change.
    private const int Tolerance = 5;

    /// <summary>Compares block by block, so that something small entering a still shot is noticed while film grain is not.</summary>
    public static bool IsSamePicture(Frame a, Frame b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        if (a.Width != b.Width || a.Height != b.Height)
        {
            return false;
        }

        if (a.Rgb.AsSpan().SequenceEqual(b.Rgb))
        {
            return true;
        }

        for (var top = 0; top < a.Height; top += BlockSize)
        {
            for (var left = 0; left < a.Width; left += BlockSize)
            {
                var bottom = Math.Min(a.Height, top + BlockSize);
                var width = Math.Min(a.Width - left, BlockSize);
                int red = 0, green = 0, blue = 0;
                for (var y = top; y < bottom; y++)
                {
                    var row = ((y * a.Width) + left) * 3;
                    for (var i = row; i < row + (width * 3); i += 3)
                    {
                        red += a.Rgb[i] - b.Rgb[i];
                        green += a.Rgb[i + 1] - b.Rgb[i + 1];
                        blue += a.Rgb[i + 2] - b.Rgb[i + 2];
                    }
                }

                if (Math.Max(Math.Abs(red), Math.Max(Math.Abs(green), Math.Abs(blue))) > Tolerance * width * (bottom - top))
                {
                    return false;
                }
            }
        }

        return true;
    }
}
