using System.Text;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.IO;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Detectarr.Subtitles;

/// <param name="Script">The ASS script.</param>
/// <param name="Language">The language of the dialogue in it, or null if there is none.</param>
/// <param name="IsDefault">Whether to flag the track as default.</param>
public sealed record SubtitleTrack(string Script, string? Language, bool IsDefault);

/// <summary>Stores the generated scripts where Jellyfin looks for external subtitles and refreshes the item.</summary>
public sealed class SubtitlePublisher(
    ILibraryManager libraryManager,
    IProviderManager providerManager,
    IFileSystem fileSystem,
    IPathManager pathManager,
    ILogger<SubtitlePublisher> logger)
{
    private const string Tag = ".Detectarr.";

    /// <summary>Whether a file is named like one of our tracks.</summary>
    public static bool IsOurName(string path) => Path.GetFileName(path).Contains(Tag, StringComparison.Ordinal);

    /// <summary>Makes the given tracks the only ones of ours that the video has.</summary>
    /// <returns>How many older files were deleted, and how many could not be.</returns>
    public async Task<(int Deleted, int Failed)> PublishAsync(Video video, IReadOnlyList<SubtitleTrack> tracks, CancellationToken cancellationToken)
    {
        var baseName = Path.GetFileNameWithoutExtension(video.Path);
        var mediaFolder = video.ContainingFolderPath;
        var internalFolder = video.GetInternalMetadataPath();
        string[] folders = libraryManager.GetLibraryOptions(video).SaveSubtitlesWithMedia
            ? [mediaFolder, internalFolder]
            : [internalFolder];

        var written = new HashSet<string>(StringComparer.Ordinal);
        foreach (var track in tracks)
        {
            written.Add(await WriteToFirstWritableAsync(folders, baseName + GetSuffix(track), track.Script, cancellationToken).ConfigureAwait(false));
        }

        // Remove what earlier runs left under another location, language or flag combination.
        var (deleted, failed) = (0, 0);
        foreach (var folder in new[] { mediaFolder, internalFolder }.Where(Directory.Exists))
        {
            foreach (var path in Directory.EnumerateFiles(folder).ToList())
            {
                if (Path.GetFileName(path).StartsWith(baseName + Tag, StringComparison.Ordinal)
                    && !written.Contains(path)
                    && await IsOursAsync(path, cancellationToken).ConfigureAwait(false))
                {
                    if (TryDelete(path))
                    {
                        deleted++;
                    }
                    else
                    {
                        failed++;
                    }
                }
            }
        }

        if (written.SetEquals(video.SubtitleFiles.Where(IsOurName)))
        {
            return (deleted, failed);
        }

        // Jellyfin's own change detection notices the subtitle files and re-reads the streams.
        await providerManager.RefreshSingleItem(
            video,
            new MetadataRefreshOptions(new DirectoryService(fileSystem)) { MetadataRefreshMode = MetadataRefreshMode.Default },
            cancellationToken).ConfigureAwait(false);

        // External tracks come first, so the embedded ones just got new numbers. Jellyfin caches them by
        // number and would show the wrong ones. It extracts them again when needed.
        if (pathManager.GetSubtitleFolderPath(video.Id.ToString("N")) is { } cached && Directory.Exists(cached))
        {
            Directory.Delete(cached, true);
        }

        return (deleted, failed);
    }

    /// <summary>Jellyfin reads the track title, language and flags from the file name.</summary>
    private static string GetSuffix(SubtitleTrack track)
        => Tag
            + (track.Language is null ? string.Empty : track.Language + ".")
            + (track.IsDefault ? "default." : string.Empty)

            // With dialogue it is a full subtitle. Leaving "forced" to the other track makes every
            // subtitle mode of Jellyfin pick the right one of the two.
            + (track.Language is null ? "forced." : string.Empty)
            + "ass";

    private async Task<string> WriteToFirstWritableAsync(string[] folders, string fileName, string script, CancellationToken cancellationToken)
    {
        for (var i = 0; ; i++)
        {
            var path = Path.Combine(folders[i], fileName);
            try
            {
                if (File.Exists(path))
                {
                    if (!await IsOursAsync(path, cancellationToken).ConfigureAwait(false))
                    {
                        throw new IOException($"{path} exists and was not created by Detectarr");
                    }

                    if (await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false) == script)
                    {
                        return path;
                    }
                }

                Directory.CreateDirectory(folders[i]);
                await File.WriteAllTextAsync(path, script, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
                return path;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && i + 1 < folders.Length)
            {
                logger.LogDebug("Detectarr: Cannot write {Path} ({Reason}); using the metadata folder instead", path, ex.Message);
            }
        }
    }

    private static async Task<bool> IsOursAsync(string path, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(path);
        await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) == AssWriter.Marker;
    }

    private bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Detectarr: Cannot delete outdated subtitle {Path}", path);
            return false;
        }
    }
}
