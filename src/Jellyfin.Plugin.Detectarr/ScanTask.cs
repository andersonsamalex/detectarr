using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Detectarr.Community;
using Jellyfin.Plugin.Detectarr.Configuration;
using Jellyfin.Plugin.Detectarr.Subtitles;
using Jellyfin.Plugin.Detectarr.Timeline;
using Jellyfin.Plugin.Detectarr.Vision;
using MediaBrowser.Common.Net;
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
    ItemCache cache,
    TrackBuilder trackBuilder,
    SubtitlePublisher publisher,
    IHttpClientFactory httpClientFactory,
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

        CommunityLookup? community = null;
        if (settings.CommunityApiKey.Length > 0)
        {
            var client = new CommunityClient(httpClientFactory.CreateClient(NamedClient.Default), settings.CommunityApiKey, CommunityClient.FreeTierPause);
            community = new CommunityLookup(client, cache, logger);
        }
        else
        {
            cache.DeleteAll<CommunityData>(); // The terms of the API do not allow keeping it after the end of its use.
        }

        var videos = GetVideos(settings);
        ClipScorer? scorer = null;
        var failed = 0;
        var ruledOut = 0;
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

        logger.LogInformation("Checked {Count} videos, {RuledOut} needed no scan thanks to DoesTheDogDie.com, {Failed} failed", videos.Count, ruledOut, failed);

        async Task ProcessAsync(Video video, Action<double> onProgress)
        {
            var file = new FileInfo(video.Path);
            var thoroughSource = string.Create(
                CultureInfo.InvariantCulture,
                $"{ModelStore.ModelId}|{file.Length}|{file.LastWriteTimeUtc.Ticks}|{settings.SamplesPerSecond}|{settings.Detail}");
            var source = settings.Speed == ScanSpeed.Thorough ? thoroughSource : thoroughSource + "|quick";
            var runtime = TimeSpan.FromTicks(video.RunTimeTicks ?? 0).TotalSeconds;

            var scan = await cache.LoadAsync<CachedScan>(video.Id, cancellationToken).ConfigureAwait(false);
            if (scan?.Source != source && scan?.Source != thoroughSource)
            {
                scan = null; // The file or the scan settings changed. A thorough scan also serves for a quick one.
            }

            // Leave out what the community is sure about. That also prevents false alarms.
            var known = community is null ? null : await community.FindAsync(video, cancellationToken).ConfigureAwait(false);
            var wanted = Enumerable.Range(0, settings.Triggers.Count)
                .Where(t => known?.RulesOut(settings.Triggers[t].TopicId, settings.MinimumNoVotes) != true)
                .ToList();
            var triggers = wanted.Select(t => settings.Triggers[t]).ToList();
            if (triggers.Count == 0 && settings.Triggers.Count > 0)
            {
                ruledOut++;
            }

            if (triggers.Any(t => scan?.Scores.ContainsKey(t.Prompts.Key) != true))
            {
                scorer ??= await CreateScorerAsync(settings, cancellationToken).ConfigureAwait(false);

                // Progress is only valid for the same triggers in the same order.
                var progressSource = source + "|" + string.Join('|', triggers.Select(t => t.Prompts.Key));
                var earlier = await cache.LoadAsync<CachedProgress>(video.Id, cancellationToken).ConfigureAwait(false);
                var isResumed = earlier?.Source == progressSource;
                var progress = new ScanProgress(
                    isResumed ? earlier!.Passes : [],
                    passes => cache.SaveAsync(video.Id, new CachedProgress(progressSource, passes), CancellationToken.None));

                var parts = known is null || settings.Speed == ScanSpeed.Thorough
                    ? []
                    : await community!.FindPartsAsync(video, known, triggers.Select(t => t.TopicId).Distinct().ToList(), runtime, cancellationToken).ConfigureAwait(false);

                logger.LogInformation(isResumed ? "Scanning {Path}, continuing where it was interrupted" : "Scanning {Path}", video.Path);
                if (parts.Count > 0)
                {
                    logger.LogInformation("Takes a closer look at {Count} moments reported on DoesTheDogDie.com", parts.Count);
                }

                var expected = Math.Max(1, runtime * settings.SamplesPerSecond);
                ScanResult result;
                try
                {
                    result = await scanner.ScanAsync(
                        scorer,
                        wanted,
                        new ScanRequest(mediaEncoder.EncoderPath, video.Path, runtime, settings.SamplesPerSecond, settings.Speed, settings.Detail, settings.Threads) { PartsToCheck = parts },
                        progress,
                        done => onProgress(Math.Min(1, done / expected)),
                        cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    await progress.SaveAsync().ConfigureAwait(false);
                    throw;
                }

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

                // Keep the scores of triggers that are not wanted at the moment.
                var scores = scan?.Scores ?? [];
                for (var t = 0; t < triggers.Count; t++)
                {
                    scores[triggers[t].Prompts.Key] = result.Scores[t].Select(s => MathF.Round(s, 3)).ToArray();
                }

                scan = new CachedScan(source, settings.SamplesPerSecond, result.AspectRatio, scores);
                await cache.SaveAsync(video.Id, scan, cancellationToken).ConfigureAwait(false);
                cache.Delete<CachedProgress>(video.Id);
            }

            var tracks = scan is null
                ? [] // nothing to look for
                : await trackBuilder.BuildAsync(video, FindAppearances(scan, triggers, settings, runtime), scan.AspectRatio, settings, cancellationToken).ConfigureAwait(false);
            await publisher.PublishAsync(video, tracks, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Returns the appearances of every trigger.</summary>
    private static List<IReadOnlyList<Appearance>> FindAppearances(CachedScan scan, IReadOnlyList<ActiveTrigger> triggers, ScanSettings settings, double runtime)
    {
        var interval = 1 / scan.SamplesPerSecond;
        return triggers
            .Select(trigger =>
            {
                var scores = scan.Scores[trigger.Prompts.Key];
                var duration = runtime > 0 ? runtime : scores.Length * interval;
                return TriggerTimeline.Build(scores, interval, duration, new TimelineOptions(trigger.Threshold, settings.MergeGapSeconds, settings.MinimumHits));
            })
            .ToList();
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

public sealed record ActiveTrigger(double Threshold, TriggerPrompts Prompts, int TopicId);

/// <summary>The configuration with everything out of range corrected.</summary>
public sealed record ScanSettings(
    IReadOnlyList<ActiveTrigger> Triggers,
    IReadOnlySet<Guid> LibraryIds,
    double WarningSeconds,
    double MergeGapSeconds,
    int MinimumHits,
    double SamplesPerSecond,
    ScanSpeed Speed,
    DetailLevel Detail,
    string SubtitleLanguage,
    bool MarkAsDefault,
    string CommunityApiKey,
    int MinimumNoVotes,
    int Threads)
{
    public static ScanSettings From(PluginConfiguration configuration) => new(
        configuration.Triggers
            .Where(t => t.Enabled)
            .Select(t => new ActiveTrigger(Math.Clamp(t.Threshold, 0.05, 1), CreatePrompts(t), t.TopicId))
            .Where(t => t.Prompts.Prompts.Count > 0)
            .ToList(),
        configuration.LibraryIds.Select(id => Guid.TryParse(id, out var guid) ? guid : Guid.Empty).ToHashSet(),
        Math.Clamp(configuration.WarningSeconds, 0, 600),
        Math.Clamp(configuration.MergeGapSeconds, 0, 600),
        Math.Clamp(configuration.MinimumHits, 1, 100),
        Math.Clamp(configuration.SamplesPerSecond, 0.2, 10),
        configuration.Speed,
        configuration.Detail,
        configuration.SubtitleLanguage,
        configuration.MarkAsDefault,
        configuration.CommunityApiKey.Trim(),
        Math.Max(1, configuration.MinimumNoVotes),
        configuration.Threads > 0 ? Math.Min(configuration.Threads, Environment.ProcessorCount) : (Environment.ProcessorCount + 1) / 2);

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
