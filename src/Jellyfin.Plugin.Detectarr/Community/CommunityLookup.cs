using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Detectarr.Community;

/// <summary>Finds what the community knows about videos, for the duration of one run. Problems never stop a scan.</summary>
public sealed class CommunityLookup(CommunityClient client, ItemCache cache, ILogger logger)
{
    // The terms of the API allow keeping data for 30 days. Refreshing early leaves time to get over an outage.
    private static readonly TimeSpan _refreshAfter = TimeSpan.FromDays(14);
    private static readonly TimeSpan _discardAfter = TimeSpan.FromDays(30);

    private readonly Dictionary<Guid, CommunityData?> _known = [];
    private bool _isRefused;

    public async Task<CommunityData?> FindAsync(Video video, CancellationToken cancellationToken)
    {
        var title = GetTitle(video);
        if (_known.TryGetValue(title.Id, out var known))
        {
            return known;
        }

        var data = await cache.LoadAsync<CommunityData>(title.Id, cancellationToken).ConfigureAwait(false);
        var age = DateTime.UtcNow - data?.Fetched;
        if (age > _discardAfter)
        {
            data = null;
            cache.Delete<CommunityData>(title.Id);
        }

        var tmdbId = title.GetProviderId(MetadataProvider.Tmdb);
        var imdbId = title.GetProviderId(MetadataProvider.Imdb);
        if ((data is null || age > _refreshAfter) && (tmdbId ?? imdbId) is not null)
        {
            var fresh = await TryAsync(() => client.GetVotesAsync(title is Series, tmdbId, imdbId, cancellationToken), title, cancellationToken).ConfigureAwait(false);
            if (fresh is not null)
            {
                data = fresh;
                await cache.SaveAsync(title.Id, data, cancellationToken).ConfigureAwait(false);
            }
        }

        _known[title.Id] = data;
        return data;
    }

    /// <summary>Returns the parts of the video, in seconds, in which one of the topics was reported.</summary>
    public async Task<IReadOnlyList<(double Start, double End)>> FindPartsAsync(
        Video video, CommunityData data, IReadOnlyCollection<int> topicIds, double runtime, CancellationToken cancellationToken)
    {
        var title = GetTitle(video);
        foreach (var topicId in topicIds)
        {
            if (data.TitleId is { } titleId && !data.Moments.ContainsKey(topicId) && data.Votes.GetValueOrDefault(topicId)?.Any(v => v.Yes > 0) == true)
            {
                var moments = await TryAsync(() => client.GetMomentsAsync(titleId, topicId, cancellationToken), title, cancellationToken).ConfigureAwait(false);
                if (moments is not null)
                {
                    data.Moments[topicId] = moments;
                    await cache.SaveAsync(title.Id, data, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        var episode = video as Episode;
        return data.PartsToCheck(topicIds, episode?.ParentIndexNumber, episode?.IndexNumber, runtime).ToList();
    }

    /// <summary>The site lists shows, not episodes.</summary>
    private static BaseItem GetTitle(Video video) => (video as Episode)?.Series ?? (BaseItem)video;

    private async Task<T?> TryAsync<T>(Func<Task<T>> request, BaseItem title, CancellationToken cancellationToken)
        where T : class
    {
        if (_isRefused)
        {
            return null;
        }

        try
        {
            return await request().ConfigureAwait(false);
        }
        catch (CommunityRefusedException ex)
        {
            _isRefused = true;
            logger.LogError("Detectarr: DoesTheDogDie.com refused a request, {Problem}. Videos it was not asked about yet are scanned without it", ex.Message);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Detectarr: Could not ask DoesTheDogDie.com about {Title}", title.Name);
        }

        return null;
    }
}
