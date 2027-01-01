using Jellyfin.Plugin.Detectarr.Timeline;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Globalization;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Detectarr.Subtitles;

/// <summary>Creates the tracks of a video: the indicators alone and, for foreign-language videos, the indicators with the dialogue.</summary>
public sealed class TrackBuilder(DialogueReader dialogueReader, ILocalizationManager localization, ILogger<TrackBuilder> logger)
{
    public async Task<IReadOnlyList<SubtitleTrack>> BuildAsync(
        Video video,
        IReadOnlyList<IReadOnlyList<Appearance>> triggers,
        double aspectRatio,
        ScanSettings settings,
        CancellationToken cancellationToken)
    {
        if (triggers.All(t => t.Count == 0))
        {
            return [];
        }

        var viewerLanguage = Normalise(settings.SubtitleLanguage) ?? "eng";
        var streams = video.GetMediaStreams();
        var choice = DialogueSelector.Choose(streams, video.GetInheritedOriginalLanguage(), viewerLanguage, Normalise);
        var merged = await MergeAsync().ConfigureAwait(false);

        var plain = AssWriter.AddIndicators(AssWriter.EmptyScript(aspectRatio), triggers, settings.WarningSeconds);
        var mergedIsDefault = merged is not null && choice.PlaysForeignAudio;
        var tracks = new List<SubtitleTrack> { new(plain, null, settings.MarkAsDefault && !mergedIsDefault) };
        if (merged is not null)
        {
            tracks.Add(new SubtitleTrack(merged, viewerLanguage, settings.MarkAsDefault && mergedIsDefault));
        }

        return tracks;

        async Task<string?> MergeAsync()
        {
            if (!choice.Needed)
            {
                return null;
            }

            if (choice.Source is null)
            {
                logger.LogInformation("Detectarr: {Path} has no {Language} subtitles that can be merged with the indicators", video.Path, viewerLanguage);
                return null;
            }

            try
            {
                var dialogue = await dialogueReader.ReadAsync(video, streams, choice.Source, aspectRatio, cancellationToken).ConfigureAwait(false);
                return AssWriter.AddIndicators(dialogue, triggers, settings.WarningSeconds);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The indicators alone are still better than nothing.
                logger.LogWarning(ex, "Detectarr: Could not merge the subtitles of {Path} with the indicators", video.Path);
                return null;
            }
        }
    }

    /// <summary>Metadata uses "ja", files "jpn" and users "Japanese". Returns null for unknown languages.</summary>
    private string? Normalise(string? language)
        => string.IsNullOrWhiteSpace(language) ? null : localization.FindLanguageInfo(language)?.ThreeLetterISOLanguageName;
}
