namespace Jellyfin.Plugin.Detectarr.Subtitles;

/// <summary>Turns a greyscale image into outlines, like the glyphs of a font.</summary>
public static class ShapeTracer
{
    /// <summary>The level at which an outline is drawn, between 0 (outside) and 1 (inside).</summary>
    private const float Level = 0.5f;

    /// <summary>
    /// Returns closed outlines. Holes run in the opposite direction, so that filling with the nonzero rule leaves them empty.
    /// Coordinates are pixel centres; anti-aliasing places the outline between them.
    /// </summary>
    /// <param name="values">The image, row by row.</param>
    /// <param name="width">The width of the image.</param>
    /// <param name="height">The height of the image.</param>
    /// <param name="tolerance">How far, in pixels, the result may be from the exact outline, to save points.</param>
    public static IReadOnlyList<IReadOnlyList<(float X, float Y)>> Trace(float[] values, int width, int height, float tolerance)
    {
        // Marching squares: each cell between four pixels has up to two pieces of outline, which link its sides.
        // Sides are numbered by their first pixel, including a border around the image: two per pixel.
        var stride = width + 2;
        var next = new Dictionary<int, int>();
        for (var y = -1; y < height; y++)
        {
            for (var x = -1; x < width; x++)
            {
                var corners = (IsInside(x, y) ? 8 : 0) | (IsInside(x + 1, y) ? 4 : 0) | (IsInside(x + 1, y + 1) ? 2 : 0) | (IsInside(x, y + 1) ? 1 : 0);
                if (corners is 0 or 15)
                {
                    continue;
                }

                int top = Side(x, y, 0), left = Side(x, y, 1), bottom = Side(x, y + 1, 0), right = Side(x + 1, y, 1);
                switch (corners)
                {
                    case 8: next[left] = top; break;
                    case 4: next[top] = right; break;
                    case 2: next[right] = bottom; break;
                    case 1: next[bottom] = left; break;
                    case 7: next[top] = left; break;
                    case 11: next[right] = top; break;
                    case 13: next[bottom] = right; break;
                    case 14: next[left] = bottom; break;
                    case 12: next[left] = right; break;
                    case 6: next[top] = bottom; break;
                    case 3: next[right] = left; break;
                    case 9: next[bottom] = top; break;
                    case 5: next[top] = right; next[bottom] = left; break;
                    case 10: next[left] = top; next[right] = bottom; break;
                }
            }
        }

        var result = new List<IReadOnlyList<(float X, float Y)>>();
        while (next.Count > 0)
        {
            var outline = new List<(float X, float Y)>();
            for (var side = next.Keys.First(); next.Remove(side, out var following); side = following)
            {
                outline.Add(Cross(side));
            }

            var simplified = Simplify(outline, tolerance);
            if (simplified.Count >= 3)
            {
                result.Add(simplified);
            }
        }

        return result;

        float Value(int x, int y) => x < 0 || y < 0 || x >= width || y >= height ? 0 : values[(y * width) + x];

        bool IsInside(int x, int y) => Value(x, y) >= Level;

        int Side(int x, int y, int isVertical) => ((((y + 1) * stride) + x + 1) * 2) + isVertical;

        // Where the values on a side cross the level.
        (float X, float Y) Cross(int side)
        {
            int x = (side / 2 % stride) - 1, y = (side / 2 / stride) - 1;
            var isVertical = side % 2 == 1;
            float from = Value(x, y), to = isVertical ? Value(x, y + 1) : Value(x + 1, y);
            var share = (Level - from) / (to - from);
            return isVertical ? (x, y + share) : (x + share, y);
        }
    }

    /// <summary>Douglas-Peucker: drops points that are close to the line between the points that stay.</summary>
    private static List<(float X, float Y)> Simplify(List<(float X, float Y)> outline, float tolerance)
    {
        // Two far points split the closed outline into two lines.
        var opposite = 0;
        var farthest = 0f;
        for (var i = 1; i < outline.Count; i++)
        {
            var (dx, dy) = (outline[i].X - outline[0].X, outline[i].Y - outline[0].Y);
            if ((dx * dx) + (dy * dy) > farthest)
            {
                farthest = (dx * dx) + (dy * dy);
                opposite = i;
            }
        }

        var keep = new bool[outline.Count + 1];
        keep[0] = keep[opposite] = true;
        var ranges = new Stack<(int From, int To)>([(0, opposite), (opposite, outline.Count)]);
        while (ranges.TryPop(out var range))
        {
            var (a, b) = (outline[range.From], outline[range.To % outline.Count]);
            var (dx, dy) = (b.X - a.X, b.Y - a.Y);
            var length = MathF.Max(1e-6f, MathF.Sqrt((dx * dx) + (dy * dy)));
            var worst = tolerance;
            var split = -1;
            for (var i = range.From + 1; i < range.To; i++)
            {
                var distance = MathF.Abs((dx * (outline[i].Y - a.Y)) - (dy * (outline[i].X - a.X))) / length;
                if (distance > worst)
                {
                    worst = distance;
                    split = i;
                }
            }

            if (split >= 0)
            {
                keep[split] = true;
                ranges.Push((range.From, split));
                ranges.Push((split, range.To));
            }
        }

        return outline.Where((_, i) => keep[i]).ToList();
    }
}
