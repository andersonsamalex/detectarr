using System.Text.Json;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.Detectarr;

/// <summary>Everything the slow part of a scan produced, so that changed thresholds or timings need no rescan.</summary>
public sealed record CachedScan(string Source, double SamplesPerSecond, double AspectRatio, Dictionary<string, float[]> Scores);

/// <summary>Stores scans on disk, one file per library item.</summary>
public sealed class ScoreCache(IApplicationPaths paths)
{
    private string Folder => Path.Combine(paths.DataPath, "detectarr", "scores");

    /// <summary>Returns the stored scan if it was made from the same file with the same settings.</summary>
    public async Task<CachedScan?> LoadAsync(Guid itemId, string source, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = File.OpenRead(GetPath(itemId));
            var scan = await JsonSerializer.DeserializeAsync<CachedScan>(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            return scan?.Source == source ? scan : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return null; // missing or damaged: scan again
        }
    }

    public async Task SaveAsync(Guid itemId, CachedScan scan, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Folder);
        var path = GetPath(itemId);
        await using (var stream = File.Create(path + ".partial"))
        {
            await JsonSerializer.SerializeAsync(stream, scan, cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        File.Move(path + ".partial", path, true);
    }

    /// <summary>Deletes scans of items that are no longer in the library.</summary>
    public void Prune(ILibraryManager libraryManager)
    {
        if (!Directory.Exists(Folder))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(Folder))
        {
            if (!Guid.TryParse(Path.GetFileNameWithoutExtension(file), out var id) || libraryManager.GetItemById(id) is null)
            {
                File.Delete(file);
            }
        }
    }

    private string GetPath(Guid itemId) => Path.Combine(Folder, itemId.ToString("N") + ".json");
}
