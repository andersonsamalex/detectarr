using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Jellyfin.Plugin.Detectarr.Community;

public sealed record Topic(int Id, string Name, string? MinimalName);

/// <summary>Talks to the API of DoesTheDogDie.com, described at https://www.doesthedogdie.com/api/3.0.</summary>
public sealed class CommunityClient(HttpClient http, string apiKey, TimeSpan pause)
{
    /// <summary>Keeps below the 30 requests a minute of the free tier.</summary>
    public static readonly TimeSpan FreeTierPause = TimeSpan.FromSeconds(2.1);

    private DateTime _next = DateTime.MinValue;

    /// <summary>Gets the number of requests left this month, as of the last answer.</summary>
    public int? RemainingRequests { get; private set; }

    public async Task<IReadOnlyList<Topic>> GetTopicsAsync(CancellationToken cancellationToken)
        => await GetAsync<Topic[]>("topics", cancellationToken).ConfigureAwait(false);

    /// <summary>Returns the votes for a film or show. Ids are the only safe way to tell remakes apart.</summary>
    public async Task<CommunityData> GetVotesAsync(bool isShow, string? tmdbId, string? imdbId, CancellationToken cancellationToken)
    {
        int? id = null;
        foreach (var (name, value) in new[] { ("tmdb", tmdbId), ("imdb", imdbId) })
        {
            if (id is null && !string.IsNullOrEmpty(value))
            {
                // TMDB numbers films and shows separately, so a number can return one of each.
                var titles = await GetAsync<Title[]>($"items?{name}={Uri.EscapeDataString(value)}", cancellationToken).ConfigureAwait(false);
                id = titles.FirstOrDefault(t => t.ItemTypeName == (isShow ? "TV Show" : "Movie"))?.Id;
            }
        }

        var details = id is null ? null : await GetAsync<Details>($"items/{id}", cancellationToken).ConfigureAwait(false);
        var votes = (details?.TopicItemStats ?? []).GroupBy(s => s.TopicId).ToDictionary(g => g.Key, g => g.Select(s => new Votes(s.YesSum, s.NoSum)).ToArray());
        return new CommunityData(DateTime.UtcNow, id, votes, []);
    }

    public async Task<ReportedMoment[]> GetMomentsAsync(int titleId, int topicId, CancellationToken cancellationToken)
    {
        var ratings = await GetAsync<Rating[]>($"items/{titleId}/ratings?topicId={topicId}", cancellationToken).ConfigureAwait(false);
        return ratings.Where(r => r.Yes > 0).SelectMany(r =>
        {
            var start = Seconds(r.Position1, r.Position2, r.Position3);
            var times = start > 0
                ? [(Start: start, End: Seconds(r.SafePosition1, r.SafePosition2, r.SafePosition3))]
                : CommunityData.FindTimes(r.TriggerDescription).Select(t => (Start: t, End: t));
            return times.Select(t => new ReportedMoment(r.Index1 ?? -1, r.Index2 ?? -1, t.Start, t.End));
        }).ToArray();

        // Parts that were not filled in are -1 or null.
        static double Seconds(int? hours, int? minutes, int? seconds)
            => (Math.Max(0, hours ?? 0) * 3600) + (Math.Max(0, minutes ?? 0) * 60) + Math.Max(0, seconds ?? 0);
    }

    private async Task<T> GetAsync<T>(string path, CancellationToken cancellationToken)
    {
        var wait = _next - DateTime.UtcNow;
        if (wait > TimeSpan.Zero)
        {
            await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
        }

        _next = DateTime.UtcNow + pause;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://www.doesthedogdie.com/api/v3/" + path);
            request.Headers.TryAddWithoutValidation("X-API-KEY", apiKey);
            using var response = await http.SendAsync(request, timeout.Token).ConfigureAwait(false);
            if (response.Headers.TryGetValues("X-RateLimit-Remaining-Month", out var remaining) && int.TryParse(remaining.First(), out var number))
            {
                RemainingRequests = number;
            }

            if (!response.IsSuccessStatusCode)
            {
                var message = await DescribeAsync(response, timeout.Token).ConfigureAwait(false);
                throw response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests
                    ? new CommunityRefusedException(message)
                    : new HttpRequestException(message, null, response.StatusCode);
            }

            return await response.Content.ReadFromJsonAsync<T>(timeout.Token).ConfigureAwait(false)
                ?? throw new InvalidDataException("DoesTheDogDie.com sent an empty answer.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("no answer within 30 seconds");
        }
    }

    /// <summary>Returns for example "error 401 (invalid_api_key): the key was not accepted".</summary>
    private static async Task<string> DescribeAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        string? code = null;
        try
        {
            code = (await response.Content.ReadFromJsonAsync<Problem>(cancellationToken).ConfigureAwait(false))?.Error;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            // Not from the API itself but, for example, from a proxy.
        }

        var meaning = (int)response.StatusCode switch
        {
            401 => "the key was not accepted",
            403 => "access was denied",
            429 => code == "monthly_limit_exceeded" ? "the requests for this month are used up" : "too many requests, try again in a minute",
            >= 500 => "the site has a problem, try again later",
            _ => "unexpected answer"
        };
        return $"error {(int)response.StatusCode}{(code is null ? string.Empty : $" ({code})")}: {meaning}";
    }

    private sealed record Problem(string? Error);

    private sealed record Title(int Id, string? ItemTypeName);

    private sealed record Details(Stat[]? TopicItemStats);

    private sealed record Stat(int TopicId, int YesSum, int NoSum);

    private sealed record Rating(
        int Yes,
        string? TriggerDescription,
        int? Index1,
        int? Index2,
        int? Position1,
        int? Position2,
        int? Position3,
        int? SafePosition1,
        int? SafePosition2,
        int? SafePosition3);
}

/// <summary>The service will refuse further requests as well.</summary>
public sealed class CommunityRefusedException(string message) : Exception(message);
