using System.Diagnostics;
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
    /// <summary>How many pictures of a suspicious part the more accurate model looks at before giving it up.</summary>
    private const int SamplesPerCheck = 3;

    /// <summary>Below this score of the more accurate model, one picture is enough to rule out a short appearance.</summary>
    private const double CertainlyNot = 0.02;

    /// <summary>The longest appearance, in seconds, that one picture can rule out.</summary>
    private const double LongestMoment = 10;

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

        var videos = GetVideos(libraryManager)
            .Where(v => settings.LibraryIds.Count == 0 || libraryManager.GetCollectionFolders(v).Any(f => settings.LibraryIds.Contains(f.Id)))
            .ToList();
        logger.LogInformation(
            "Detectarr: Checking {Count} videos for {Triggers} triggers, {Use} votes from DoesTheDogDie.com",
            videos.Count,
            settings.Triggers.Count,
            community is null ? "without" : "with");
        if (settings.Triggers.Count == 0)
        {
            logger.LogWarning("Detectarr: There are no triggers to look for. Add some in the settings of the plugin");
        }

        TriggerDetector? detector = null;
        DoubleChecker? checker = null;
        var device = settings.Device;
        var canCheck = settings.DoubleCheck;
        var scanned = 0;
        var failed = 0;
        var ruledOut = 0;
        try
        {
            for (var i = 0; i < videos.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var index = i;
                var position = $"[{i + 1}/{videos.Count}]";
                try
                {
                    await ProcessAsync(videos[i], position, fraction => progress.Report(100 * (index + fraction) / videos.Count)).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    logger.LogInformation("Detectarr: {Position} Stopped. The next run continues from here", position);
                    throw;
                }
                catch (Exception ex) when (ex is not (OperationCanceledException or ModelUnavailableException))
                {
                    failed++;
                    logger.LogError(ex, "Detectarr: {Position} Could not scan {Path}", position, videos[i].Path);
                }

                progress.Report(100d * (i + 1) / videos.Count);
            }
        }
        finally
        {
            detector?.Dispose();
            checker?.Dispose();
        }

        logger.LogInformation(
            "Detectarr: Checked {Count} videos: {Scanned} scanned now, {RuledOut} ruled out on DoesTheDogDie.com, {Failed} failed",
            videos.Count,
            scanned,
            ruledOut,
            failed);

        async Task ProcessAsync(Video video, string position, Action<double> onProgress)
        {
            var file = new FileInfo(video.Path);
            var thoroughSource = string.Create(
                CultureInfo.InvariantCulture,
                $"{ModelStore.Detector.Id}|{file.Length}|{file.LastWriteTimeUtc.Ticks}|{settings.SamplesPerSecond}|{settings.Detail}");
            var source = settings.Speed == ScanSpeed.Thorough ? thoroughSource : thoroughSource + "|quick" + settings.CheckInterval.ToString(CultureInfo.InvariantCulture);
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
                logger.LogInformation("Detectarr: {Position} Skipping {Path}, ruled out on DoesTheDogDie.com", position, video.Path);
            }

            var clock = Stopwatch.StartNew();
            var isScanned = false;
            var isChecked = false;
            var ruledOutEarly = 0;
            CachedChecks? checks = null;
            if (triggers.Any(t => scan?.Scores.ContainsKey(t.Prompts.Key) != true))
            {
                checker?.Rest(); // Small servers do not have the memory for both models at once.
                detector ??= await CreateDetectorAsync(settings, device, cancellationToken).ConfigureAwait(false);
                device = detector.IsOnGraphicsCard ? device : ComputeDevice.Cpu; // No need to test the graphics card again.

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

                logger.LogInformation(
                    "Detectarr: {Position} {Action} {Path} for {Wanted} of {Triggers} triggers",
                    position,
                    isResumed ? "Continuing with" : "Scanning",
                    video.Path,
                    triggers.Count,
                    settings.Triggers.Count);
                if (parts.Count > 0)
                {
                    logger.LogInformation("Detectarr: {Position} Will take a closer look at {Count} moments reported on DoesTheDogDie.com", position, parts.Count);
                }

                var expected = Math.Max(1, runtime * settings.SamplesPerSecond);
                var nextReport = TimeSpan.FromMinutes(1);
                ScanResult result;
                try
                {
                    result = await scanner.ScanAsync(
                        detector,
                        wanted,
                        new ScanRequest(mediaEncoder.EncoderPath, video.Path, runtime, settings.SamplesPerSecond, settings.Speed, settings.Detail, settings.Threads)
                        {
                            PartsToCheck = parts,
                            CheckInterval = settings.CheckInterval,

                            // On a graphics card the closer look is quicker than a check.
                            Screen = canCheck && !detector.IsOnGraphicsCard ? ScreenAsync : null
                        },
                        progress,
                        Report,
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
                        "Detectarr: {Position} Only {Scanned:F0} of {Runtime:F0} seconds of {Path} could be decoded; there will be no warnings after that",
                        position,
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
                scanned++;
                isScanned = true;

                void Report(ScanStage stage, double fraction)
                {
                    if (stage == ScanStage.FirstPass)
                    {
                        onProgress(fraction);
                    }

                    if (clock.Elapsed >= nextReport)
                    {
                        nextReport = clock.Elapsed + TimeSpan.FromMinutes(1);
                        logger.LogInformation(
                            "Detectarr: {Position} {Percent:F0}% of {Stage} after {Minutes:F0} min: {File}",
                            position,
                            Math.Floor(fraction * 100),
                            stage switch { ScanStage.FirstPass => "the first pass", ScanStage.Gaps => "the gaps", _ => "the closer look" },
                            clock.Elapsed.TotalMinutes,
                            Path.GetFileName(video.Path));
                    }
                }
            }

            var appearances = scan is null ? [] : FindAppearances(scan, triggers, settings, runtime);
            var suspected = appearances.Sum(a => a.Count);
            if (suspected > 0 && canCheck)
            {
                appearances = await ConfirmAsync(scan!, appearances).ConfigureAwait(false);
            }

            if (isScanned || isChecked)
            {
                logger.LogInformation(
                    "Detectarr: {Position} Finished {File} in {Minutes:F1} min, warnings: {Count}, false alarms removed: {Removed}",
                    position,
                    Path.GetFileName(video.Path),
                    clock.Elapsed.TotalMinutes,
                    appearances.Sum(a => a.Count),
                    ruledOutEarly + Math.Max(0, suspected - appearances.Sum(a => a.Count)));
            }

            var tracks = scan is null
                ? [] // nothing to look for
                : await trackBuilder.BuildAsync(video, appearances, scan.AspectRatio, settings, cancellationToken).ConfigureAwait(false);
            await publisher.PublishAsync(video, tracks, cancellationToken).ConfigureAwait(false);

            // Shows one picture of each suspicious moment to the more accurate model. A closer look at what that rules out would be wasted.
            async Task<float[][]> ScreenAsync(float[][] scores, IReadOnlyList<int> seen)
            {
                checks = await LoadChecksAsync(source).ConfigureAwait(false);
                var result = scores.Select(s => s.ToArray()).ToArray();
                var count = 0;
                for (var t = 0; t < triggers.Count; t++)
                {
                    foreach (var moment in CloserLook.FindMoments(scores[t], seen, triggers[t].Threshold, (int)(LongestMoment * settings.SamplesPerSecond)))
                    {
                        if (await CheckAsync(triggers[t].Prompts.Key, moment.Best).ConfigureAwait(false) is not { } score)
                        {
                            ruledOutEarly = 0;
                            return scores;
                        }

                        count++;
                        if (IsCertainlyNot(score))
                        {
                            ruledOutEarly++;
                            Array.Clear(result[t], moment.Start, moment.End - moment.Start);
                        }
                    }
                }

                if (count > 0)
                {
                    logger.LogInformation("Detectarr: {Position} Ruled out {RuledOut} of {Count} suspicious moments before the closer look", position, ruledOutEarly, count);
                }

                checker?.Rest();
                return result;
            }

            // Keeps only what the more accurate model confirms.
            async Task<List<IReadOnlyList<Appearance>>> ConfirmAsync(CachedScan found, List<IReadOnlyList<Appearance>> suspicions)
            {
                checks = await LoadChecksAsync(found.Source).ConfigureAwait(false);
                var interval = 1 / found.SamplesPerSecond;
                var result = new List<IReadOnlyList<Appearance>>();
                for (var t = 0; t < triggers.Count; t++)
                {
                    var (key, threshold) = (triggers[t].Prompts.Key, triggers[t].Threshold);
                    var scores = found.Scores[key];
                    var confirmed = new List<SuspiciousPart>();
                    foreach (var part in SuspiciousParts.Find(scores, interval, suspicions[t], threshold))
                    {
                        // What is already known, then the best pictures, so that a real appearance is usually settled by the first one.
                        var known = checks.Scores.GetValueOrDefault(key) ?? [];
                        if (known.Any(k => k.Key >= part.From && k.Key < part.To && k.Value >= settings.ConfirmationThreshold))
                        {
                            confirmed.Add(part);
                            continue;
                        }

                        foreach (var sample in SuspiciousParts.PickSamples(scores, interval, part, threshold, SamplesPerCheck))
                        {
                            if (await CheckAsync(key, sample).ConfigureAwait(false) is not { } score)
                            {
                                return suspicions;
                            }

                            if (score >= settings.ConfirmationThreshold)
                            {
                                confirmed.Add(part);
                                break;
                            }

                            if (IsCertainlyNot(score) && (part.To - part.From) * interval <= LongestMoment)
                            {
                                break;
                            }
                        }
                    }

                    // One confirmed picture is enough.
                    var duration = runtime > 0 ? runtime : scores.Length * interval;
                    result.Add(TriggerTimeline.Build(SuspiciousParts.Keep(scores, confirmed), interval, duration, new TimelineOptions(threshold, settings.MergeGapSeconds, 1)));
                }

                return result;
            }

            bool IsCertainlyNot(float score) => score < Math.Min(CertainlyNot, settings.ConfirmationThreshold);

            async Task<CachedChecks> LoadChecksAsync(string scanSource)
            {
                var checkSource = scanSource + "|" + ModelStore.Checker.Id;
                if (checks?.Source == checkSource)
                {
                    return checks;
                }

                var saved = await cache.LoadAsync<CachedChecks>(video.Id, cancellationToken).ConfigureAwait(false);
                return saved?.Source == checkSource ? saved : new CachedChecks(checkSource, []);
            }

            // Returns what the more accurate model thinks of a picture, or null if that model is not available.
            async Task<float?> CheckAsync(string key, int sample)
            {
                if (!checks!.Scores.TryGetValue(key, out var known))
                {
                    checks.Scores[key] = known = [];
                }

                if (known.TryGetValue(sample, out var score))
                {
                    return score;
                }

                if (!isChecked)
                {
                    isChecked = true;
                    logger.LogInformation("Detectarr: {Position} Double-checking {File}", position, Path.GetFileName(video.Path));
                }

                detector?.Rest();
                checker ??= await CreateCheckerAsync(settings, cancellationToken).ConfigureAwait(false);
                if (checker is null)
                {
                    canCheck = false;
                    return null;
                }

                var request = new ScanRequest(mediaEncoder.EncoderPath, video.Path, runtime, settings.SamplesPerSecond, settings.Speed, settings.Detail, settings.Threads) { Views = ModelStore.Checker.Views };
                var (views, count) = await VideoScanner.ReadViewsAsync(request, sample, cancellationToken).ConfigureAwait(false);
                score = count == 0 ? 1 : checker.Score(key, views, count); // Rather warn than stay silent about a damaged part.
                known[sample] = score = MathF.Round(score, 3);
                await cache.SaveAsync(video.Id, checks, CancellationToken.None).ConfigureAwait(false);
                return score;
            }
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

    private async Task<TriggerDetector> CreateDetectorAsync(ScanSettings settings, ComputeDevice device, CancellationToken cancellationToken)
    {
        try
        {
            var files = await modelStore.GetAsync(ModelStore.Detector, cancellationToken).ConfigureAwait(false);
            var detector = new TriggerDetector(files, settings.Triggers.Select(t => t.Prompts).ToList(), CreateHost(settings, device), logger);
            modelStore.DeleteOld();
            return detector;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Would fail the same way for every video, so end the task instead.
            throw new ModelUnavailableException("The detection model could not be loaded.", ex);
        }
    }

    /// <summary>Returns null if the model is not available. Warnings with false alarms are better than none.</summary>
    private async Task<DoubleChecker?> CreateCheckerAsync(ScanSettings settings, CancellationToken cancellationToken)
    {
        try
        {
            var files = await modelStore.GetAsync(ModelStore.Checker, cancellationToken).ConfigureAwait(false);
            return new DoubleChecker(files, settings.Triggers.Select(t => t.Prompts).ToList(), CreateHost(settings, ComputeDevice.Cpu), logger);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Detectarr: Cannot double-check, because the more accurate model could not be loaded. The next run tries again");
            return null;
        }
    }

    private ModelHost CreateHost(ScanSettings settings, ComputeDevice device) => new(
        device,
        settings.Threads,
        Path.Combine(Path.GetDirectoryName(mediaEncoder.EncoderPath) ?? string.Empty, "lib"),
        Path.Combine(modelStore.Folder, "testing-graphics-card"));

    /// <summary>Returns every video file in the library.</summary>
    internal static IEnumerable<Video> GetVideos(ILibraryManager libraryManager)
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
            .Where(v => v.IsFileProtocol && v.VideoType == VideoType.VideoFile && !v.IsPlaceHolder && !v.IsShortcut && v.ExtraType is null);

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
    double CheckInterval,
    double ConfirmationThreshold,
    bool DoubleCheck,
    double SamplesPerSecond,
    ScanSpeed Speed,
    DetailLevel Detail,
    string SubtitleLanguage,
    bool MarkAsDefault,
    string CommunityApiKey,
    int MinimumNoVotes,
    ComputeDevice Device,
    int Threads)
{
    public static ScanSettings From(PluginConfiguration configuration) => new(
        configuration.Triggers
            .Where(t => t.Enabled)
            .Select(t => new ActiveTrigger(Math.Clamp(t.MinimumScore, 0.05, 1), CreatePrompts(t), t.TopicId))
            .Where(t => t.Prompts.Prompts.Count > 0)
            .ToList(),
        configuration.LibraryIds.Select(id => Guid.TryParse(id, out var guid) ? guid : Guid.Empty).ToHashSet(),
        Math.Clamp(configuration.WarningSeconds, 0, 600),
        Math.Clamp(configuration.MergeGapSeconds, 0, 600),
        Math.Clamp(configuration.MinimumHits, 1, 100),
        Math.Clamp(configuration.CheckInterval, 1, 60),
        Math.Clamp(configuration.ConfirmationThreshold, 0.01, 1),
        configuration.DoubleCheck,
        Math.Clamp(configuration.SamplesPerSecond, 0.2, 10),
        configuration.Speed,
        configuration.Detail,
        configuration.SubtitleLanguage,
        configuration.MarkAsDefault,
        configuration.CommunityApiKey.Trim(),
        Math.Max(1, configuration.MinimumNoVotes),
        configuration.Device,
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
