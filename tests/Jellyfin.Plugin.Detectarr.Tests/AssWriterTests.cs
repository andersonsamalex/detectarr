using System.Globalization;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Detectarr.Subtitles;
using Jellyfin.Plugin.Detectarr.Timeline;

namespace Jellyfin.Plugin.Detectarr.Tests;

public class AssWriterTests
{
    private const string Yellow = "&H0096D2&";
    private const string Red = "&H2020C0&";

    private const string Dialogue = """
        [Script Info]
        ; from a fansub
        PlayResX: 640
        PlayResY: 360

        [V4+ Styles]
        Format: Name, Alignment, Fontsize, Fontname
        Style: Main,2,20,Gandhi Sans

        [Events]
        Format: Start, End, Layer, Style, Text
        Dialogue: 0:00:01.00,0:00:02.00,0,Main,Hello, you

        [Fonts]
        fontname: x.ttf
        """;

    private sealed record Line(string Start, string End, string Style, string Colour, double X, double Y, string Text);

    private static string Script(params Appearance[][] triggers) => AssWriter.AddIndicators(AssWriter.EmptyScript(16 / 9d), triggers, 3);

    private static List<Line> Parse(string script)
        => script.Split('\n').Where(l => l.StartsWith("Dialogue:", StringComparison.Ordinal)).Select(l =>
        {
            var parts = l.Split(',', 10);
            var position = Regex.Match(parts[9], @"\\pos\(([\d.]+),([\d.]+)\)");
            return new Line(
                parts[1],
                parts[2],
                parts[3],
                Regex.Match(parts[9], @"\\1c(&H\w+&)").Groups[1].Value,
                double.Parse(position.Groups[1].Value, CultureInfo.InvariantCulture),
                double.Parse(position.Groups[2].Value, CultureInfo.InvariantCulture),
                Regex.Replace(parts[9], @"\{.*?\}", string.Empty));
        }).ToList();

    private static List<(string, string, string)> Boxes(string script)
        => Parse(script).Where(l => l.Style == "DetectarrBox").Select(l => (l.Start, l.End, l.Colour)).ToList();

    private static List<(string, string, string)> Counts(string script)
        => Parse(script).Where(l => l.Style == "DetectarrCount").Select(l => (l.Start, l.End, l.Text)).ToList();

    [Fact]
    public void CountsDownToTheStartThenToTheEnd()
    {
        var script = Script([new Appearance(10, 12.5)]);

        Assert.Equal([("0:00:07.00", "0:00:10.00", Yellow), ("0:00:10.00", "0:00:12.50", Red)], Boxes(script));
        Assert.Equal(
            [
                ("0:00:07.00", "0:00:08.00", "3"),
                ("0:00:08.00", "0:00:09.00", "2"),
                ("0:00:09.00", "0:00:10.00", "1"),
                ("0:00:10.00", "0:00:10.50", "3"),
                ("0:00:10.50", "0:00:11.50", "2"),
                ("0:00:11.50", "0:00:12.50", "1")
            ],
            Counts(script));
    }

    [Fact]
    public void WarningIsCutAtTheStartOfTheVideo()
    {
        Assert.Equal(("0:00:00.00", "0:00:00.50", "2"), Counts(Script([new Appearance(1.5, 2)]))[0]);
        Assert.Equal([("0:00:00.00", "0:00:02.00", Red)], Boxes(Script([new Appearance(0, 2)])));
    }

    [Fact]
    public void WarningWaitsForThePreviousAppearanceToEnd()
        => Assert.Equal(("0:00:08.00", "0:00:10.00", Yellow), Boxes(Script([new Appearance(5, 8), new Appearance(10, 12)]))[2]);

    [Fact]
    public void SimultaneousTriggersGetTheirOwnRowsAndFreeRowsAreReused()
    {
        var rows = Parse(Script([new Appearance(10, 20)], [new Appearance(15, 30), new Appearance(60, 61)]))
            .Where(l => l.Style == "DetectarrBox").Select(l => l.Y).ToList();
        Assert.Equal([60, 60, 118, 118, 60, 60], rows);
    }

    [Fact]
    public void LongCountsShowMinutes()
    {
        var counts = Counts(Script([new Appearance(0, 125)]));
        Assert.Equal("2:05", counts[0].Item3);
        Assert.Contains(counts, c => c.Item3 == "99");
    }

    [Fact]
    public void MergesIntoExistingScriptUsingItsColumnsAndResolution()
    {
        var script = AssWriter.AddIndicators("\uFEFF" + Dialogue.ReplaceLineEndings("\r\n"), [[new Appearance(0, 1)]], 3);
        var lines = script.Split('\n');

        Assert.Equal("[Script Info]", lines[0]);
        Assert.Equal(AssWriter.Marker, lines[1]);
        Assert.DoesNotContain('\r', script);

        // Everything that was there is still there, in order.
        Assert.Equal(Dialogue.ReplaceLineEndings("\n").Split('\n'), lines.Where(l => l.Length == 0 || (!l.Contains("Detectarr", StringComparison.Ordinal))).SkipLast(1));
        Assert.Contains("Style: DetectarrCount,5,13.33,Arial", lines);

        // 36 + 32 of 1080 from the right and 36 + 24 from the top, at a third of the size.
        Assert.Contains(@"Dialogue: 0:00:00.00,0:00:01.00,1001,DetectarrCount,{\an5\pos(617.33,20)}1", lines);
    }

    [Fact]
    public void RejectsWhatIsNotAnAssScript()
        => Assert.Throws<FormatException>(() => AssWriter.AddIndicators("1\n00:00:01,000 --> 00:00:02,000\nHello", [[new Appearance(0, 1)]], 3));
}
