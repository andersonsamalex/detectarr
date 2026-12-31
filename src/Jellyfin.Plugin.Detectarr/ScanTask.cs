using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Detectarr.Configuration;
using Jellyfin.Plugin.Detectarr.Subtitles;
using Jellyfin.Plugin.Detectarr.Timeline;
using Jellyfin.Plugin.Detectarr.Vision;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Detectarr;

/// <summary>Scans new and changed videos and keeps all indicator tracks in line with the settings.</summary>
public sealed class ScanTask(
    ILibraryManager libraryManager,
    IMediaEncoder mediaEncoder,
    ModelStore modelStore,
    VideoScanner scanner,
    ScoreCache cache,
    SubtitlePublisher publisher,
    ILogger<ScanTask> logger) : IScheduledTask
{
    public string Name => "Scan videos for triggers";

    public string Key => "DetectarrScan";

    public string Description => "Looks for the configured triggers and creates the countdown subtitle tracks.";

    public string Category => "Detectarr";

    // The first scan of a library can take days, so starting it is left to the administrator.
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => [];

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var settings = ScanSettings.From(Plugin.Instance!.Configuration);
        cache.Prune(libraryManager);

        var videos = GetVideos(settings);
        ClipScorer? scorer = null;
        var failed = 0;
        try
        {
            for (var i = 0; i < videos.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var index = i;
                try
                {
                    await ProcessAsync(videos[i], fraction => progress.Report(100 * (index + fraction) / videos.Count)).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not (OperationCanceledException or ModelUnavailableException))
                {
                    failed++;
                    logger.LogError(ex, "Could not scan {Path}", videos[i].Path);
                }

                progress.Report(100d * (i + 1) / videos.Count);
            }
        }
        finally
        {
            scorer?.Dispose();
        }

        logger.LogInformation("Checked {Count} videos, {Failed} failed", videos.Count, failed);

        async Task ProcessAsync(Video video, Action<double> onProgress)
        {
            var file = new FileInfo(video.Path);
            var source = string.Create(
                CultureInfo.InvariantCulture,
                $"{ModelStore.ModelId}|{file.Length}|{file.LastWriteTimeUtc.Ticks}|{settings.SamplesPerSecond}|{settings.Detail}");
            var runtime = TimeSpan.FromTicks(video.RunTimeTicks ?? 0).TotalSeconds;

            var scan = await cache.LoadAsync(video.Id, source, cancellationToken).ConfigureAwait(false);
            if (settings.Triggers.Any(t => scan?.Scores.ContainsKey(t.Prompts.Key) != true))
            {
                scorer ??= await CreateScorerAsync(settings, cancellationToken).ConfigureAwait(false);
                logger.LogInformation("Scanning {Path}", video.Path);
                var expected = Math.Max(1, runtime * settings.SamplesPerSecond);
                var result = await scanner.ScanAsync(
                    scorer,
                    settings.Triggers.Count,
                    mediaEncoder.EncoderPath,
                    video.Path,
                    settings.SamplesPerSecond,
                    settings.Detail,
                    settings.Threads,
                    done => onProgress(Math.Min(1, done / expected)),
                    cancellationToken).ConfigureAwait(false);
                if (result.SampleCount == 0)
                {
                    throw new InvalidDataException("No frames could be decoded.");
                }

                // Silence would look like "nothing to warn about", so say when a file could not be read to its end.
                if (result.SampleCount < expected * 0.95)
                {
                    logger.LogWarning(
                        "Only {Scanned:F0} of {Runtime:F0} seconds of {Path} could be decoded; there will be no warnings after that",
                        result.SampleCount / settings.SamplesPerSecond,
                        runtime,
                        video.Path);
                }

                // Keep the scores of triggers that are switched off at the moment.
                var scores = scan?.Scores ?? [];
                for (var t = 0; t < settings.Triggers.Count; t++)
                {
                    scores[settings.Triggers[t].Prompts.Key] = result.Scores[t].Select(s => MathF.Round(s, 3)).ToArray();
                }

                scan = new CachedScan(source, settings.SamplesPerSecond, result.AspectRatio, scores);
                await cache.SaveAsync(video.Id, scan, cancellationToken).ConfigureAwait(false);
            }

            var script = BuildScript(scan, settings, runtime);
            await publisher.PublishAsync(video, script, settings.MarkAsDefault, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Returns null if no trigger appears.</summary>
    internal static string? BuildScript(CachedScan? scan, ScanSettings settings, double runtime)
    {
        if (scan is null)
        {
            return null; // no triggers configured
        }

        var interval = 1 / scan.SamplesPerSecond;
        var tracks = settings.Triggers
            .Select(trigger =>
            {
                var scores = scan.Scores[trigger.Prompts.Key];
                var duration = runtime > 0 ? runtime : scores.Length * interval;
                return new TriggerTrack(
                    trigger.Name,
                    TriggerTimeline.Build(scores, interval, duration, new TimelineOptions(trigger.Threshold, settings.MergeGapSeconds, settings.MinimumHits)));
            })
            .Where(track => track.Appearances.Count > 0)
            .ToList();
        return tracks.Count == 0
            ? null
            : AssWriter.Write(tracks, new AssOptions(settings.WarningSeconds, settings.Position, settings.ShowTriggerName, scan.AspectRatio));
    }

    private async Task<ClipScorer> CreateScorerAsync(ScanSettings settings, CancellationToken cancellationToken)
    {
        try
        {
            var files = await modelStore.GetAsync(cancellationToken).ConfigureAwait(false);
            return new ClipScorer(files, settings.Triggers.Select(t => t.Prompts).ToList(), settings.Threads);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Would fail the same way for every video, so end the task instead.
            throw new ModelUnavailableException("The detection model could not be loaded.", ex);
        }
    }

    private List<Video> GetVideos(ScanSettings settings)
        => libraryManager.GetItemList(new InternalItemsQuery
            {
                MediaTypes = [MediaType.Video],
                SourceTypes = [SourceType.Library],
                IsVirtualItem = false,
                IsFolder = false,
                Recursive = true,
                IncludeOwnedItems = true // alternate versions
            })
            .OfType<Video>()
            .Where(v => v.IsFileProtocol && v.VideoType == VideoType.VideoFile && !v.IsPlaceHolder && !v.IsShortcut && v.ExtraType is null)
            .Where(v => settings.LibraryIds.Count == 0 || libraryManager.GetCollectionFolders(v).Any(f => settings.LibraryIds.Contains(f.Id)))
            .ToList();

    private sealed class ModelUnavailableException(string message, Exception inner) : Exception(message, inner);
}

public sealed record ActiveTrigger(string Name, double Threshold, TriggerPrompts Prompts);

/// <summary>The configuration with everything out of range corrected.</summary>
public sealed record ScanSettings(
    IReadOnlyList<ActiveTrigger> Triggers,
    IReadOnlySet<Guid> LibraryIds,
    double WarningSeconds,
    double MergeGapSeconds,
    int MinimumHits,
    double SamplesPerSecond,
    DetailLevel Detail,
    IndicatorPosition Position,
    bool ShowTriggerName,
    bool MarkAsDefault,
    int Threads)
{
    public static ScanSettings From(PluginConfiguration configuration) => new(
        configuration.Triggers
            .Where(t => t.Enabled)
            .Select(t => new ActiveTrigger(t.Name, Math.Clamp(t.Threshold, 0.05, 1), CreatePrompts(t)))
            .Where(t => t.Prompts.Prompts.Count > 0)
            .ToList(),
        configuration.LibraryIds.Select(id => Guid.TryParse(id, out var guid) ? guid : Guid.Empty).ToHashSet(),
        Math.Clamp(configuration.WarningSeconds, 0, 600),
        Math.Clamp(configuration.MergeGapSeconds, 0, 600),
        Math.Clamp(configuration.MinimumHits, 1, 100),
        Math.Clamp(configuration.SamplesPerSecond, 0.2, 10),
        configuration.Detail,
        configuration.Position,
        configuration.ShowTriggerName,
        configuration.MarkAsDefault,
        configuration.Threads > 0 ? Math.Min(configuration.Threads, Environment.ProcessorCount) : Math.Max(1, Environment.ProcessorCount / 2));

    private static TriggerPrompts CreatePrompts(TriggerDefinition trigger)
    {
        var prompts = Lines(trigger.Prompts);
        var lookAlikes = Lines(trigger.LookAlikes);
        var text = string.Join('\n', prompts) + "\n\n" + string.Join('\n', lookAlikes);
        return new TriggerPrompts(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text))), prompts, lookAlikes);
    }

    private static string[] Lines(string text)
        => text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
