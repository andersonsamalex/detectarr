using System.Globalization;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Detectarr.Configuration;
using Jellyfin.Plugin.Detectarr.Subtitles;
using Jellyfin.Plugin.Detectarr.Timeline;

namespace Jellyfin.Plugin.Detectarr.Tests;

public class AssWriterTests
{
    private const string Yellow = "&H00FFFF&";
    private const string Red = "&H0000FF&";

    private static readonly AssOptions _options = new(3, IndicatorPosition.TopLeft, false, 16 / 9d);

    private sealed record Line(string Start, string End, string Style, string Colour, int Y, string Text);

    private static List<Line> Write(AssOptions options, params TriggerTrack[] tracks)
        => AssWriter.Write(tracks, options).Split('\n').Where(l => l.StartsWith("Dialogue:", StringComparison.Ordinal)).Select(l =>
        {
            var parts = l.Split(',', 10);
            return new Line(
                parts[1],
                parts[2],
                parts[3],
                Regex.Match(parts[9], @"\\1c(&H\w+&)").Groups[1].Value,
                int.Parse(Regex.Match(parts[9], @"\\pos\(\d+,(\d+)\)").Groups[1].Value, CultureInfo.InvariantCulture),
                Regex.Replace(parts[9], @"\{.*?\}", string.Empty));
        }).ToList();

    private static List<(string, string, string)> Counts(IEnumerable<Line> lines)
        => lines.Where(l => l.Style == "Count").Select(l => (l.Start, l.End, l.Text)).ToList();

    [Fact]
    public void CountsDownToTheStartThenToTheEnd()
    {
        var lines = Write(_options, new TriggerTrack("Spider", [new Appearance(10, 12.5)]));

        Assert.Equal(
            [
                ("0:00:07.00", "0:00:08.00", "3"),
                ("0:00:08.00", "0:00:09.00", "2"),
                ("0:00:09.00", "0:00:10.00", "1"),
                ("0:00:10.00", "0:00:10.50", "3"),
                ("0:00:10.50", "0:00:11.50", "2"),
                ("0:00:11.50", "0:00:12.50", "1")
            ],
            Counts(lines));
        Assert.Equal(
            [("0:00:07.00", "0:00:10.00", Yellow), ("0:00:10.00", "0:00:12.50", Red)],
            lines.Where(l => l.Style == "Icon").Select(l => (l.Start, l.End, l.Colour)));
    }

    [Fact]
    public void WarningIsCutAtTheStartOfTheVideo()
    {
        Assert.Equal(("0:00:00.00", "0:00:00.50", "2"), Counts(Write(_options, new TriggerTrack("a", [new Appearance(1.5, 2)])))[0]);
        Assert.DoesNotContain(Write(_options, new TriggerTrack("a", [new Appearance(0, 2)])), l => l.Colour == Yellow);
    }

    [Fact]
    public void WarningWaitsForThePreviousAppearanceToEnd()
    {
        var icons = Write(_options, new TriggerTrack("a", [new Appearance(5, 8), new Appearance(10, 12)])).Where(l => l.Style == "Icon");
        Assert.Equal(("0:00:08.00", "0:00:10.00", Yellow), icons.Select(l => (l.Start, l.End, l.Colour)).ElementAt(2));
    }

    [Fact]
    public void SimultaneousTriggersGetTheirOwnRowsAndFreeRowsAreReused()
    {
        var icons = Write(
            _options,
            new TriggerTrack("a", [new Appearance(10, 20)]),
            new TriggerTrack("b", [new Appearance(15, 30), new Appearance(60, 61)])).Where(l => l.Style == "Icon").ToList();
        Assert.Equal([48, 48, 144, 144, 48, 48], icons.Select(l => l.Y));
    }

    [Fact]
    public void LongCountsShowMinutes()
        => Assert.Contains(Counts(Write(_options, new TriggerTrack("a", [new Appearance(0, 75)]))), c => c.Item3 == "1:15");

    [Fact]
    public void TriggerNameCannotInjectMarkup()
        => Assert.Equal("1  xp1y", Counts(Write(_options with { ShowTriggerName = true }, new TriggerTrack("{x\\p1}\ny", [new Appearance(0, 1)])))[0].Item3);
}
