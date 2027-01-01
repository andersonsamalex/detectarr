using System.Text.Json;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.Detectarr;

/// <summary>Everything the slow part of a scan produced, so that changed thresholds or timings need no rescan.</summary>
public sealed record CachedScan(string Source, double SamplesPerSecond, double AspectRatio, Dictionary<string, float[]> Scores);

/// <summary>Scores of the more accurate model: one dictionary per trigger, from sample to score.</summary>
public sealed record CachedChecks(string Source, Dictionary<string, Dictionary<int, float>> Scores);

/// <summary>Stores results on disk, one file per library item and type of result.</summary>
public sealed class ItemCache(IApplicationPaths paths)
{
    private string Root => Path.Combine(paths.DataPath, "detectarr", "cache");

    public async Task<T?> LoadAsync<T>(Guid itemId, CancellationToken cancellationToken)
        where T : class
    {
        try
        {
            await using var stream = File.OpenRead(GetPath<T>(itemId));
            return await JsonSerializer.DeserializeAsync<T>(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return null; // missing or damaged: create it again
        }
    }

    public async Task SaveAsync<T>(Guid itemId, T value, CancellationToken cancellationToken)
        where T : class
    {
        var path = GetPath<T>(itemId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using (var stream = File.Create(path + ".partial"))
        {
            await JsonSerializer.SerializeAsync(stream, value, cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        File.Move(path + ".partial", path, true);
    }

    public void Delete<T>(Guid itemId)
        where T : class
    {
        var path = GetPath<T>(itemId);
        if (File.Exists(path)) // File.Delete fails if the folder does not exist
        {
            File.Delete(path);
        }
    }

    public void DeleteAll<T>()
        where T : class
    {
        var folder = Path.GetDirectoryName(GetPath<T>(Guid.Empty))!;
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, true);
        }
    }

    /// <summary>Deletes results of items that are no longer in the library.</summary>
    public void Prune(ILibraryManager libraryManager)
    {
        if (!Directory.Exists(Root))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
        {
            if (!Guid.TryParse(Path.GetFileNameWithoutExtension(file), out var id) || libraryManager.GetItemById(id) is null)
            {
                File.Delete(file);
            }
        }
    }

    private string GetPath<T>(Guid itemId) => Path.Combine(Root, typeof(T).Name, itemId.ToString("N") + ".json");
}
