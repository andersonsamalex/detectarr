using System.Globalization;
using System.Text;

namespace Jellyfin.Plugin.Detectarr.Subtitles;

/// <summary>Converts picture-based subtitles to an ASS script with the same look, by tracing the letters as shapes.</summary>
public static class PgsConverter
{
    private const float Tolerance = 0.25f;

    /// <summary>The distance that subtitles keep from the edge of the picture, as a share of its height.</summary>
    private const double EdgeMargin = 0.03;

    /// <param name="sup">The subtitles as a .sup file.</param>
    /// <param name="aspectRatio">The aspect ratio of the video.</param>
    public static string Convert(Stream sup, double aspectRatio)
    {
        var script = new StringBuilder();
        foreach (var screen in PgsReader.Read(sup))
        {
            // The subtitles are made for the whole Blu-ray frame, but black bars are often cut off the video.
            var width = Math.Min(screen.CanvasWidth, screen.CanvasHeight * aspectRatio);
            var height = Math.Min(screen.CanvasHeight, screen.CanvasWidth / aspectRatio);
            if (script.Length == 0)
            {
                script.Append(string.Create(CultureInfo.InvariantCulture, $"""
                    [Script Info]
                    Title: Detectarr
                    ScriptType: v4.00+
                    WrapStyle: 2
                    ScaledBorderAndShadow: yes
                    PlayResX: {Math.Round(width)}
                    PlayResY: {Math.Round(height)}

                    [V4+ Styles]
                    Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding
                    Style: Traced,Arial,40,&H00FFFFFF,&H00FFFFFF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,0,0,7,0,0,0,1

                    [Events]
                    Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text

                    """).ReplaceLineEndings("\n"));
            }

            foreach (var picture in screen.Pictures)
            {
                var left = Place(picture.X, picture.Width, screen.CanvasWidth, width, height * EdgeMargin);
                var top = Place(picture.Y, picture.Height, screen.CanvasHeight, height, height * EdgeMargin);
                if (Draw(picture, left, top) is { } text)
                {
                    script.Append(CultureInfo.InvariantCulture, $"Dialogue: 0,{FormatTime(screen.Start)},{FormatTime(screen.End)},Traced,,0,0,0,,{text}\n");
                }
            }
        }

        return script.Length > 0 ? script.ToString() : throw new InvalidDataException("The subtitle is empty.");
    }

    /// <summary>Moves a position from the whole frame to the visible part, and into it if it was on a black bar.</summary>
    private static double Place(int position, int size, int canvas, double visible, double margin)
    {
        var moved = position - ((canvas - visible) / 2);
        return visible >= canvas ? moved : Math.Max(Math.Min(moved, visible - margin - size), margin);
    }

    /// <summary>The bright pixels are the letters, and the dark ones around them their border.</summary>
    private static string? Draw(PgsPicture picture, double left, double top)
    {
        var brightness = picture.Palette.Select(c => Math.Max(0, c.Luma - 16) / 219f * (c.Alpha / 255f)).ToArray();
        var used = new int[256];
        foreach (var pixel in picture.Pixels)
        {
            used[pixel]++;
        }

        // Relative to the brightest colour, so that coloured and half-transparent letters work too.
        var brightest = Enumerable.Range(0, 256).Where(i => used[i] > 0).Max(i => brightness[i]);
        if (brightest < 0.1f)
        {
            return null;
        }

        var values = picture.Pixels.Select(p => Math.Min(1, brightness[p] / brightest)).ToArray();
        var outlines = ShapeTracer.Trace(values, picture.Width, picture.Height, Tolerance);
        if (outlines.Count == 0)
        {
            return null;
        }

        var letters = Enumerable.Range(0, 256).Where(i => brightness[i] >= brightest * 0.5f).ToList();
        var colour = letters.MaxBy(i => (long)used[i]);
        var dark = Enumerable.Range(0, 256).Where(i => picture.Palette[i].Alpha >= 128 && brightness[i] < brightest * 0.5f).Sum(i => (double)used[i]);
        var perimeter = outlines.Sum(o => o.Zip(o.Skip(1).Append(o[0]), (a, b) => MathF.Sqrt(((a.X - b.X) * (a.X - b.X)) + ((a.Y - b.Y) * (a.Y - b.Y)))).Sum());

        // A dark box behind the text would give a huge border, which a shape cannot imitate anyway.
        var border = Math.Min(dark / perimeter, picture.Height * 0.08);

        // Renderers place a drawing by its bounding box, so that has to start at zero. \p3 divides coordinates by 4.
        float minX = outlines.Min(o => o.Min(p => p.X)), minY = outlines.Min(o => o.Min(p => p.Y));
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $@"{{\pos({left + minX + 0.5:0.##},{top + minY + 0.5:0.##})\bord{border:0.#}\1c{FormatColour(picture.Palette[colour])}\p3}}");
        foreach (var outline in outlines)
        {
            for (var i = 0; i < outline.Count; i++)
            {
                text.Append(i switch { 0 => "m ", 1 => "l ", _ => string.Empty });
                text.Append(CultureInfo.InvariantCulture, $"{MathF.Round((outline[i].X - minX) * 4)} {MathF.Round((outline[i].Y - minY) * 4)} ");
            }
        }

        text.Length--;
        return text.Append(@"{\p0}").ToString();
    }

    /// <summary>BT.709 to the BGR notation of ASS.</summary>
    private static string FormatColour(PgsColour colour)
    {
        double y = 1.164 * (colour.Luma - 16), cr = colour.Cr - 128, cb = colour.Cb - 128;
        return $"&H{Byte(y + (2.112 * cb)):X2}{Byte(y - (0.213 * cb) - (0.533 * cr)):X2}{Byte(y + (1.793 * cr)):X2}&";

        static int Byte(double value) => (int)Math.Clamp(Math.Round(value), 0, 255);
    }

    private static string FormatTime(double seconds)
    {
        var centiseconds = (long)Math.Round(seconds * 100);
        return string.Create(CultureInfo.InvariantCulture, $"{centiseconds / 360000}:{centiseconds / 6000 % 60:00}:{centiseconds / 100 % 60:00}.{centiseconds % 100:00}");
    }
}
