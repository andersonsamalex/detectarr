using MediaBrowser.Common.Api;
using MediaBrowser.Common.Net;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Detectarr.Community;

public sealed record ConnectionRequest(string? ApiKey);

/// <summary>The result of trying an API key.</summary>
/// <param name="IsConnected">Whether the site accepted the key.</param>
/// <param name="Message">What to tell the user otherwise, with the error code.</param>
/// <param name="RemainingRequests">How many requests are left this month, if known.</param>
/// <param name="Topics">The topics that triggers can be linked to.</param>
public sealed record ConnectionResult(bool IsConnected, string Message, int? RemainingRequests, IReadOnlyList<TopicChoice> Topics);

/// <summary>Lets the settings page try an API key, saved or not, and get the list of topics.</summary>
[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("Detectarr")]
public sealed class CommunityController(IHttpClientFactory httpClientFactory) : ControllerBase
{
    [HttpPost("Connect")]
    public async Task<ActionResult<ConnectionResult>> Connect([FromBody] ConnectionRequest request, CancellationToken cancellationToken)
    {
        var key = request.ApiKey?.Trim() ?? string.Empty;
        if (key.Length == 0)
        {
            return Failure("no key entered");
        }

        try
        {
            var client = new CommunityClient(httpClientFactory.CreateClient(NamedClient.Default), key, TimeSpan.Zero);
            var topics = await client.GetTopicsAsync(cancellationToken).ConfigureAwait(false);
            return new ConnectionResult(
                true,
                string.Empty,
                client.RemainingRequests,
                topics.OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase).Select(TopicDescriptions.Suggest).ToList());
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            return Failure(ex.Message);
        }
    }

    private static ConnectionResult Failure(string message) => new(false, message, null, []);
}
