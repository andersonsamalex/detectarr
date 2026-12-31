using System.Text;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Detectarr.Subtitles;

/// <summary>Stores the generated script where Jellyfin looks for external subtitles and refreshes the item.</summary>
public sealed class SubtitlePublisher(
    ILibraryManager libraryManager,
    IProviderManager providerManager,
    IFileSystem fileSystem,
    ILogger<SubtitlePublisher> logger)
{
    // Jellyfin reads the flags and the track title from the file name.
    private const string ForcedSuffix = ".Detectarr.forced.ass";
    private const string DefaultForcedSuffix = ".Detectarr.default.forced.ass";

    /// <param name="video">The video.</param>
    /// <param name="script">The ASS script, or null if the video has no triggers.</param>
    /// <param name="markAsDefault">Whether to flag the track as default as well as forced.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task PublishAsync(Video video, string? script, bool markAsDefault, CancellationToken cancellationToken)
    {
        var baseName = Path.GetFileNameWithoutExtension(video.Path);
        var mediaFolder = video.ContainingFolderPath;
        var internalFolder = video.GetInternalMetadataPath();
        var fileName = baseName + (markAsDefault ? DefaultForcedSuffix : ForcedSuffix);

        string? written = null;
        var changed = false;
        if (script is not null)
        {
            string[] folders = libraryManager.GetLibraryOptions(video).SaveSubtitlesWithMedia
                ? [mediaFolder, internalFolder]
                : [internalFolder];
            (written, changed) = await WriteToFirstWritableAsync(folders, fileName, script, cancellationToken).ConfigureAwait(false);
        }

        // Remove what earlier runs left under another location or flag combination.
        foreach (var folder in new[] { mediaFolder, internalFolder })
        {
            foreach (var suffix in new[] { ForcedSuffix, DefaultForcedSuffix })
            {
                var path = Path.Combine(folder, baseName + suffix);
                if (path != written && await IsOursAsync(path, cancellationToken).ConfigureAwait(false))
                {
                    changed |= TryDelete(path);
                }
            }
        }

        if (changed || (written is not null && !video.SubtitleFiles.Contains(written, StringComparer.Ordinal)))
        {
            // Jellyfin's own change detection notices the subtitle file and re-reads the streams.
            await providerManager.RefreshSingleItem(
                video,
                new MetadataRefreshOptions(new DirectoryService(fileSystem)) { MetadataRefreshMode = MetadataRefreshMode.Default },
                cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<(string Path, bool Changed)> WriteToFirstWritableAsync(string[] folders, string fileName, string script, CancellationToken cancellationToken)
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
                        return (path, false);
                    }
                }

                Directory.CreateDirectory(folders[i]);
                await File.WriteAllTextAsync(path, script, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
                return (path, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && i + 1 < folders.Length)
            {
                logger.LogDebug("Cannot write {Path} ({Reason}); using the metadata folder instead", path, ex.Message);
            }
        }
    }

    private static async Task<bool> IsOursAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return false;
        }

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
            logger.LogWarning(ex, "Cannot delete outdated subtitle {Path}", path);
            return false;
        }
    }
}
