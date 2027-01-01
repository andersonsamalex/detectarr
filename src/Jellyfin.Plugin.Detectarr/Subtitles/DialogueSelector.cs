using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.Detectarr.Subtitles;

/// <param name="Needed">Whether the viewer needs subtitles to follow the original version.</param>
/// <param name="PlaysForeignAudio">Whether the audio that plays by default is in another language.</param>
/// <param name="Source">The subtitle with the dialogue, if there is one that can be merged.</param>
public sealed record DialogueChoice(bool Needed, bool PlaysForeignAudio, MediaStream? Source);

/// <summary>Decides whether a video needs dialogue subtitles, and which ones.</summary>
public static class DialogueSelector
{
    /// <param name="streams">All streams of the video.</param>
    /// <param name="originalLanguage">The original language from the metadata, if known.</param>
    /// <param name="viewerLanguage">The normalised language of the viewer.</param>
    /// <param name="normalise">Turns any language code or name into a comparable form, or null if it is unknown.</param>
    public static DialogueChoice Choose(
        IReadOnlyList<MediaStream> streams,
        string? originalLanguage,
        string viewerLanguage,
        Func<string?, string?> normalise)
    {
        var audio = streams.Where(s => s.Type == MediaStreamType.Audio).ToList();
        var played = normalise((audio.Find(s => s.IsDefault) ?? audio.FirstOrDefault())?.Language);
        var original = normalise(originalLanguage) ?? played;

        // The second case is a dubbed film without its original audio.
        var needed = IsForeign(original) || (audio.Count > 0 && audio.All(s => IsForeign(normalise(s.Language))));
        if (!needed)
        {
            return new DialogueChoice(false, false, null);
        }

        var source = streams
            .Where(s => s.Type == MediaStreamType.Subtitle && (s.IsTextSubtitleStream || IsPgs(s)) && !s.IsForced && normalise(s.Language) == viewerLanguage)
            .Where(s => s.Path is null || !SubtitlePublisher.IsOurName(s.Path))
            .OrderBy(s => IsPartial(s.Title))
            .ThenBy(IsPgs) // has to be traced, so text is better
            .ThenBy(s => s.IsHearingImpaired)
            .ThenByDescending(s => s.IsDefault)
            .ThenBy(s => s.Index)
            .FirstOrDefault();
        return new DialogueChoice(true, IsForeign(played ?? original), source);

        bool IsForeign(string? language) => language is not null && language != viewerLanguage;
    }

    /// <summary>Whether the subtitle consists of pictures, as on a Blu-ray.</summary>
    public static bool IsPgs(MediaStream stream)
        => string.Equals(stream.Codec, "PGSSUB", StringComparison.OrdinalIgnoreCase) || string.Equals(stream.Codec, "hdmv_pgs_subtitle", StringComparison.OrdinalIgnoreCase);

    /// <summary>Tracks for dubbed anime translate only signs and songs, and are rarely flagged as forced.</summary>
    private static bool IsPartial(string? title)
        => title is not null
            && new[] { "sign", "song", "commentary", "forced" }.Any(word => title.Contains(word, StringComparison.OrdinalIgnoreCase));
}
