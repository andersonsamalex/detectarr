using MediaBrowser.Common.Api;
using MediaBrowser.Common.Net;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Detectarr.Community;

/// <summary>Gives the settings page the list of topics.</summary>
[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("Detectarr")]
public sealed class CommunityController(IHttpClientFactory httpClientFactory) : ControllerBase
{
    [HttpGet("Topics")]
    public async Task<ActionResult<IReadOnlyList<Topic>>> GetTopics(CancellationToken cancellationToken)
    {
        var key = Plugin.Instance!.Configuration.CommunityApiKey.Trim();
        if (key.Length == 0)
        {
            return Ok(Array.Empty<Topic>());
        }

        try
        {
            var client = new CommunityClient(httpClientFactory.CreateClient(NamedClient.Default), key, TimeSpan.Zero);
            var topics = await client.GetTopicsAsync(cancellationToken).ConfigureAwait(false);
            return Ok(topics.OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is CommunityRefusedException or HttpRequestException or TimeoutException)
        {
            return Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway);
        }
    }
}
