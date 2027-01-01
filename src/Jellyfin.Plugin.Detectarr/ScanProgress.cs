namespace Jellyfin.Plugin.Detectarr;

/// <summary>What one pass over a video or a part of it has found so far.</summary>
/// <param name="IsComplete">Whether the pass reached its end.</param>
/// <param name="AspectRatio">The shape of the picture.</param>
/// <param name="Scores">Scores as [trigger][sample].</param>
/// <param name="Changes">The samples at which the picture changed, ascending, starting with 0.</param>
public sealed record PassResult(bool IsComplete, double AspectRatio, float[][] Scores, int[] Changes)
{
    public int SampleCount => Scores.Length == 0 ? 0 : Scores[0].Length;

    /// <summary>
    /// Cuts an unfinished pass back to the last change of picture, where it can be continued: from there on
    /// decoding gives the same frames as without the interruption, even if only key frames are decoded.
    /// </summary>
    public PassResult CutToLastChange()
    {
        var changes = Changes.Where(c => c < SampleCount).ToArray();
        var end = changes.Length == 0 ? 0 : changes[^1];
        return this with { Scores = Scores.Select(s => s[..end]).ToArray(), Changes = changes.Where(c => c < end).ToArray() };
    }
}

/// <summary>An unfinished scan on disk.</summary>
public sealed record CachedProgress(string Source, Dictionary<string, PassResult> Passes);

/// <summary>
/// Remembers the passes of an unfinished scan. A scan always makes the same passes in the same order, so
/// repeating it with the remembered ones brings it back to where it was.
/// </summary>
public sealed class ScanProgress(Dictionary<string, PassResult> passes, Func<Dictionary<string, PassResult>, Task> save)
{
    private static readonly TimeSpan _interval = TimeSpan.FromMinutes(1);

    private DateTime _nextSave = DateTime.UtcNow + _interval;

    public PassResult? Find(string pass) => passes.GetValueOrDefault(pass);

    /// <summary>Whether it is time to save again, so that a crash costs a minute at most.</summary>
    public bool IsDue => DateTime.UtcNow >= _nextSave;

    public async Task SetAsync(string pass, PassResult result)
    {
        passes[pass] = result;
        if (IsDue)
        {
            await SaveAsync().ConfigureAwait(false);
        }
    }

    public async Task SaveAsync()
    {
        if (passes.Count > 0)
        {
            await save(passes).ConfigureAwait(false);
        }

        _nextSave = DateTime.UtcNow + _interval;
    }
}
