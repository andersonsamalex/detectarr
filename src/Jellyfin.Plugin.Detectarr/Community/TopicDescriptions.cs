namespace Jellyfin.Plugin.Detectarr.Community;

/// <summary>A topic on the settings page, with suggestions for a trigger.</summary>
/// <param name="Id">The id on DoesTheDogDie.com.</param>
/// <param name="Name">The name there.</param>
/// <param name="Descriptions">What to look for, or empty if pictures cannot show it reliably.</param>
/// <param name="LookAlikes">Harmless things that get mistaken for it.</param>
public sealed record TopicChoice(int Id, string Name, string Descriptions, string LookAlikes);

/// <summary>Turns the short name of a topic ("rats or mice") into descriptions that the detector understands.</summary>
public static class TopicDescriptions
{
    // Things that a single frame can show. Most topics are about events, sounds or ideas, where descriptions only cause false alarms.
    private static readonly HashSet<int> _visible =
    [
        165, 174, 176, 188, 190, 192, 213, 214, 221, 279, 295, 297, 332, 337, 356, 372, 373, 380, 386, 394, 397, 408, 409, 419, 432, 454, 456, 463, 464
    ];

    // Found by testing with photos.
    private static readonly Dictionary<int, string> _lookAlikes = new()
    {
        [165] = "a crab\na tick\nan empty spider web",
        [190] = "a pen\na nail\na stethoscope\na lock\na crossword puzzle",
        [214] = "a lizard\na worm\na rope"
    };

    public static TopicChoice Suggest(Topic topic)
        => _visible.Contains(topic.Id)
            ? new TopicChoice(topic.Id, topic.Name, Describe(topic.MinimalName ?? string.Empty), _lookAlikes.GetValueOrDefault(topic.Id, string.Empty))
            : new TopicChoice(topic.Id, topic.Name, string.Empty, string.Empty);

    /// <summary>Few and plain descriptions work best: adding the site's keywords multiplied the false alarms in tests.</summary>
    internal static string Describe(string minimalName)
        => string.Join('\n', minimalName
            .Split([" or ", "/"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(WithArticle)
            .SelectMany(thing => new[] { "a photo of " + thing, "a close-up of " + thing }));

    private static string WithArticle(string words)
    {
        var singular = words switch
        {
            "mice" => "mouse",
            "zombies" => "zombie",
            _ when words.EndsWith("ies", StringComparison.Ordinal) => words[..^3] + "y",
            _ when words.EndsWith("ches", StringComparison.Ordinal) || words.EndsWith("shes", StringComparison.Ordinal) => words[..^2],
            _ when words.EndsWith('s') && !words.EndsWith("ss", StringComparison.Ordinal) => words[..^1],
            _ => words
        };
        return singular == words
            ? words // "blood", "smoke"
            : ("aeiouAEIOU".Contains(singular[0], StringComparison.Ordinal) ? "an " : "a ") + singular;
    }
}
