using Jellyfin.Plugin.Detectarr.Subtitles;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Detectarr;

/// <param name="Deleted">How many subtitle files were deleted.</param>
/// <param name="Failed">How many could not be deleted.</param>
public sealed record ResetResult(int Deleted, int Failed);

/// <summary>Lets the settings page delete everything that scans have produced.</summary>
[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("Detectarr")]
public sealed class ResetController(
    ILibraryManager libraryManager,
    ITaskManager taskManager,
    ItemCache cache,
    SubtitlePublisher publisher,
    ILogger<ResetController> logger) : ControllerBase
{
    private static readonly TimeSpan _patience = TimeSpan.FromMinutes(1);

    /// <summary>Stops a running scan, and deletes all results and subtitle tracks. Settings, models and community votes stay.</summary>
    [HttpPost("Reset")]
    public async Task<ActionResult<ResetResult>> Reset()
    {
        // Otherwise the scan would write its results again.
        var deadline = DateTime.UtcNow + _patience;
        foreach (var task in taskManager.ScheduledTasks.Where(t => t.ScheduledTask is ScanTask && t.State != TaskState.Idle))
        {
            if (task.State == TaskState.Running)
            {
                taskManager.Cancel(task);
            }

            while (task.State != TaskState.Idle)
            {
                if (DateTime.UtcNow > deadline)
                {
                    return StatusCode(StatusCodes.Status409Conflict);
                }

                await Task.Delay(200).ConfigureAwait(false);
            }
        }

        cache.DeleteAll<CachedScan>();
        cache.DeleteAll<CachedChecks>();
        cache.DeleteAll<CachedProgress>();

        // In all libraries, also those that are not scanned any more. Goes on if the page is closed.
        var (deleted, failed) = (0, 0);
        foreach (var video in ScanTask.GetVideos(libraryManager))
        {
            try
            {
                var result = await publisher.PublishAsync(video, [], CancellationToken.None).ConfigureAwait(false);
                deleted += result.Deleted;
                failed += result.Failed;
            }
            catch (Exception ex)
            {
                failed++;
                logger.LogWarning(ex, "Detectarr: Could not remove the subtitles of {Path}", video.Path);
            }
        }

        logger.LogInformation("Detectarr: Deleted all detections and {Deleted} subtitle files, {Failed} failed", deleted, failed);
        return new ResetResult(deleted, failed);
    }
}
