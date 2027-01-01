using System.Globalization;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Detectarr.Community;

public sealed record Votes(int Yes, int No);

/// <summary>A moment somebody reported, in seconds. Season and Episode are -1 if not given.</summary>
public sealed record ReportedMoment(int Season, int Episode, double Start, double End);

/// <summary>What DoesTheDogDie.com knows about a film or show.</summary>
/// <param name="Fetched">When this was fetched (UTC).</param>
/// <param name="TitleId">The id of the title there, or null if it is not listed.</param>
/// <param name="Votes">Votes by topic. Shows can have several per topic, which do not say what part they are about.</param>
/// <param name="Moments">Reported moments by topic, for the topics that were asked for.</param>
public sealed partial record CommunityData(DateTime Fetched, int? TitleId, Dictionary<int, Votes[]> Votes, Dictionary<int, ReportedMoment[]> Moments)
{
    // Reports are imprecise, and other cuts of a film shift them.
    private const double Before = 30;
    private const double After = 60;

    /// <summary>Whether the community is sure that the topic does not occur: enough "no" votes, and at most one "yes" for every 20 of them.</summary>
    public bool RulesOut(int topicId, int minimumNoVotes)
        => Votes.TryGetValue(topicId, out var votes)
            && votes.Any(v => v.No >= minimumNoVotes)
            && votes.All(v => v.Yes * 20 <= v.No);

    /// <summary>Returns the parts of a video, in seconds, in which the topics were reported.</summary>
    public IEnumerable<(double Start, double End)> PartsToCheck(IEnumerable<int> topicIds, int? season, int? episode, double runtime)
        => topicIds
            .SelectMany(id => Moments.GetValueOrDefault(id) ?? [])
            .Where(m => m.Season == (season ?? -1) && m.Episode == (episode ?? -1))
            .Where(m => runtime <= 0 || m.Start < runtime)
            .Select(m => (Math.Max(0, m.Start - Before), Math.Max(m.Start, m.End) + After));

    /// <summary>Finds times in a comment. "1:15" can be an hour and a quarter or 75 seconds, so it gives both.</summary>
    public static IEnumerable<double> FindTimes(string? comment)
    {
        foreach (Match match in TimePattern().Matches(comment ?? string.Empty))
        {
            var first = Number(match.Groups[1]);
            var second = Number(match.Groups[2]);
            if (match.Groups[3].Success)
            {
                yield return (first * 3600) + (second * 60) + Number(match.Groups[3]);
                continue;
            }

            yield return (first * 60) + second;
            if (first is > 0 and < 10)
            {
                yield return (first * 3600) + (second * 60);
            }
        }

        static double Number(Group group) => double.Parse(group.ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture);
    }

    [GeneratedRegex(@"(?<![\d:])([0-9]{1,3}):([0-5][0-9])(?::([0-5][0-9]))?(?![\d:])")]
    private static partial Regex TimePattern();
}
