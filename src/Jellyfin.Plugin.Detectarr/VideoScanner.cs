using System.Globalization;
using System.Threading.Channels;
using Jellyfin.Plugin.Detectarr.Configuration;
using Jellyfin.Plugin.Detectarr.Timeline;
using Jellyfin.Plugin.Detectarr.Vision;

namespace Jellyfin.Plugin.Detectarr;

public sealed record ScanRequest(string FfmpegPath, string VideoPath, double Runtime, double SamplesPerSecond, ScanSpeed Speed, DetailLevel Detail, int Threads)
{
    /// <summary>Gets parts of the video, in seconds, that a quick scan must not skip.</summary>
    public IReadOnlyList<(double Start, double End)> PartsToCheck { get; init; } = [];

    /// <summary>Gets the longest time, in seconds, that a quick scan leaves between two pictures.</summary>
    public double CheckInterval { get; init; } = 4;

    /// <summary>
    /// Gets what removes false alarms before the closer look. Receives the scores so far and the samples that were
    /// looked at, and returns the scores without what it ruled out.
    /// </summary>
    public Func<float[][], IReadOnlyList<int>, Task<float[][]>>? Screen { get; init; }

    /// <summary>Gets what the model expects.</summary>
    public ViewFormat Views { get; init; } = ModelStore.Detector.Views;
}

/// <summary>Every nth sample from Start up to, but not including, End, or up to the end of the video.</summary>
public sealed record SampleRange(int Start, int? End, int Every);

/// <summary>Receives how far a stage of the scan is, from 0 to 1. Only the first stage covers the whole video.</summary>
public delegate void ScanProgressHandler(ScanStage stage, double fraction);

public enum ScanStage
{
    FirstPass,

    /// <summary>The time after the last key frame and long times between key frames.</summary>
    Gaps,

    /// <summary>The parts that looked suspicious or were reported.</summary>
    CloserLook
}

/// <summary>Scores of one video: one list per trigger, one value per sampled frame.</summary>
public sealed record ScanResult(double AspectRatio, int SampleCount, float[][] Scores);

/// <summary>Runs the detector over sampled frames of a video.</summary>
public sealed class VideoScanner
{
    // Small, because memory use grows with it and speed does not.
    private const int MaxViewsPerBatch = 9;

    /// <summary>A day, in seconds: reads to the end if the runtime is unknown.</summary>
    private const double LongestTail = 86400;

    /// <param name="detector">The detector.</param>
    /// <param name="triggers">Which of the triggers of the detector to look for.</param>
    /// <param name="request">What to scan and how.</param>
    /// <param name="progress">Results of an earlier, interrupted scan; receives the results of this one.</param>
    /// <param name="onProgress">Receives the progress.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task<ScanResult> ScanAsync(
        TriggerDetector detector,
        IReadOnlyList<int> triggers,
        ScanRequest request,
        ScanProgress progress,
        ScanProgressHandler onProgress,
        CancellationToken cancellationToken)
    {
        var expected = Math.Max(1, request.Runtime * request.SamplesPerSecond);
        Action<int> onFirstPass = done => onProgress(ScanStage.FirstPass, Math.Min(1, done / expected));
        var all = new SampleRange(0, null, 1);
        if (request.Speed == ScanSpeed.Thorough)
        {
            var pass = await ScanRangeAsync(detector, triggers, request, all, FrameSkipping.None, progress, onFirstPass, cancellationToken).ConfigureAwait(false);
            return new ScanResult(pass.AspectRatio, pass.SampleCount, pass.Scores);
        }

        var coarse = await ScanRangeAsync(detector, triggers, request, all, FrameSkipping.KeyFramesOnly, progress, onFirstPass, cancellationToken).ConfigureAwait(false);
        var keyFrames = coarse.Changes;
        if (coarse.SampleCount == 0)
        {
            return new ScanResult(coarse.AspectRatio, 0, coarse.Scores);
        }

        // The samples that were really looked at; the others repeat the one before.
        var seen = new SortedSet<int>(keyFrames);

        // Key frames say nothing about what follows the last one, not even how long the video goes on.
        var last = keyFrames[^1];
        var end = (int)Math.Ceiling((request.Runtime > 0 ? request.Runtime : LongestTail) * request.SamplesPerSecond);
        var tail = end > last ? await LookAsync(last, end, 1, _ => onProgress(ScanStage.Gaps, 0)).ConfigureAwait(false) : null;
        var scores = tail is null || tail.SampleCount == 0
            ? coarse.Scores.Select(s => s.ToArray()).ToArray() // a copy: the original belongs to the progress
            : coarse.Scores.Zip(tail.Scores, (head, rest) => head[..last].Concat(rest).ToArray()).ToArray();
        seen.UnionWith(Enumerable.Range(last, scores[0].Length - last));

        // Some encoders place key frames far apart, and things can come and go between them.
        // A key frame can be up to a sample older than its place says, so the first picture after it comes a sample earlier.
        var stride = Math.Max(1, (int)(request.CheckInterval * request.SamplesPerSecond));
        var gaps = keyFrames.Zip(keyFrames.Skip(1)).Where(gap => gap.Second - gap.First > stride).Select(gap => (gap.First + Math.Max(1, stride - 1), gap.Second)).ToList();
        await foreach (var (part, from, to) in LookAtAllAsync(gaps, stride, ScanStage.Gaps).ConfigureAwait(false))
        {
            Replace(part, from, to);
            for (var i = from; i < to; i += stride)
            {
                seen.Add(i);
            }
        }

        if (request.Screen is not null)
        {
            scores = await request.Screen(scores, seen.ToList()).ConfigureAwait(false);
        }

        var reported = request.PartsToCheck
            .Select(p => ((int)(p.Start * request.SamplesPerSecond), (int)Math.Ceiling(p.End * request.SamplesPerSecond)))
            .ToList();

        // The first sample of every range was already looked at.
        await foreach (var (part, from, to) in LookAtAllAsync(CloserLook.Find(scores, seen.ToList(), reported).Select(r => (r.Start + 1, r.End)).ToList(), 1, ScanStage.CloserLook).ConfigureAwait(false))
        {
            Replace(part, from, to);
        }

        return new ScanResult(coarse.AspectRatio, scores[0].Length, scores);

        async IAsyncEnumerable<(ScanResult Part, int From, int To)> LookAtAllAsync(IReadOnlyList<(int From, int To)> parts, int every, ScanStage stage)
        {
            var total = (double)parts.Sum(p => p.To - p.From);
            var before = 0;
            foreach (var (from, to) in parts)
            {
                yield return (await LookAsync(from, to, every, done => onProgress(stage, Math.Min(1, (before + (done * every)) / total))).ConfigureAwait(false), from, to);
                before += to - from;
            }
        }

        async Task<ScanResult> LookAsync(int from, int to, int every, Action<int> onPart)
        {
            var skipping = every > 1 ? FrameSkipping.Unreferenced : FrameSkipping.None;
            var part = await ScanRangeAsync(detector, triggers, request, new SampleRange(from, to, every), skipping, progress, onPart, cancellationToken).ConfigureAwait(false);
            return new ScanResult(
                part.AspectRatio,
                part.SampleCount * every,
                part.Scores.Select(s => s.SelectMany(score => Enumerable.Repeat(score, every)).ToArray()).ToArray());
        }

        void Replace(ScanResult part, int from, int to)
        {
            // The parts can be a frame too long or too short because of rounding.
            var length = Math.Min(part.SampleCount, to - from);
            for (var t = 0; t < triggers.Count; t++)
            {
                part.Scores[t].AsSpan(0, length).CopyTo(scores[t].AsSpan(from));
            }
        }
    }

    /// <summary>Returns the normalised views of one sample, or nothing if it cannot be decoded.</summary>
    public static async Task<(float[] Views, int Count)> ReadViewsAsync(ScanRequest request, int sample, CancellationToken cancellationToken)
    {
        await foreach (var frame in FrameReader.ReadAsync(request, new SampleRange(sample, sample + 1, 1), FrameSkipping.None, cancellationToken).ConfigureAwait(false))
        {
            var layout = FrameTiler.Layout(frame.Width, frame.Height, request.Views, request.Detail);
            var views = new float[layout.Count * request.Views.Length];
            for (var i = 0; i < layout.Count; i++)
            {
                FrameTiler.Extract(frame.Rgb, frame.Width, layout[i], request.Views, views.AsSpan(i * request.Views.Length, request.Views.Length));
            }

            return (views, layout.Count);
        }

        return ([], 0);
    }

    /// <summary>Scans a range of samples, or what an interrupted scan left of it.</summary>
    private static async Task<PassResult> ScanRangeAsync(
        TriggerDetector detector,
        IReadOnlyList<int> triggers,
        ScanRequest request,
        SampleRange range,
        FrameSkipping skipping,
        ScanProgress progress,
        Action<int> onProgress,
        CancellationToken cancellationToken)
    {
        var name = string.Create(CultureInfo.InvariantCulture, $"{range.Start}-{range.End}/{range.Every} {skipping}");
        var earlier = progress.Find(name);
        if (earlier?.IsComplete == true)
        {
            return earlier;
        }

        earlier = earlier?.CutToLastChange();
        var done = earlier?.SampleCount ?? 0;
        var remaining = range with { Start = range.Start + (done * range.Every) };

        // Decode ahead while the model is busy. The small bound keeps memory flat.
        var frames = Channel.CreateBounded<Frame>(16);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var decoding = Task.Run(() => DecodeAsync(frames.Writer, stop.Token), CancellationToken.None);

        var scores = Enumerable.Range(0, triggers.Count).Select(t => new List<float>(earlier?.Scores[t] ?? [])).ToArray();
        var changes = new List<int>(earlier?.Changes ?? []);
        var aspectRatio = done > 0 ? earlier!.AspectRatio : 16 / 9d;
        try
        {
            IReadOnlyList<(int X, int Y, int Stride)> layout = [];
            float[] input = [];
            var size = (Width: 0, Height: 0);
            var framesPerBatch = 1;

            // Frames waiting for detection, each with the number of samples that show its picture.
            var batch = new List<(Frame Frame, int Samples)>();
            Frame? lastScored = null;
            Frame? previous = null;
            var index = done;

            await foreach (var frame in frames.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                if (previous is null || !previous.Rgb.AsSpan().SequenceEqual(frame.Rgb))
                {
                    changes.Add(index);
                }

                previous = frame;
                index++;

                if (lastScored is not null && FrameComparer.IsSamePicture(lastScored, frame))
                {
                    if (batch.Count > 0)
                    {
                        batch[^1] = (batch[^1].Frame, batch[^1].Samples + 1);
                    }
                    else
                    {
                        foreach (var s in scores)
                        {
                            s.Add(s[^1]);
                        }
                    }

                    continue;
                }

                // Before the new frame joins, so that repetitions of the last one are already counted.
                if (batch.Count == framesPerBatch || size != (frame.Width, frame.Height))
                {
                    Flush();
                    if (progress.IsDue)
                    {
                        await progress.SetAsync(name, Snapshot(false)).ConfigureAwait(false);
                    }
                }

                if (size != (frame.Width, frame.Height))
                {
                    // Some files change resolution half-way.
                    size = (frame.Width, frame.Height);
                    layout = FrameTiler.Layout(size.Width, size.Height, request.Views, request.Detail);
                    framesPerBatch = Math.Max(1, MaxViewsPerBatch / layout.Count);
                    input = new float[framesPerBatch * layout.Count * request.Views.Length];
                    if (index == 1)
                    {
                        aspectRatio = size.Width / (double)size.Height;
                    }
                }

                batch.Add((frame, 1));
                lastScored = frame;
            }

            Flush();

            void Flush()
            {
                if (batch.Count == 0)
                {
                    return;
                }

                cancellationToken.ThrowIfCancellationRequested();
                Parallel.For(0, batch.Count * layout.Count, new ParallelOptions { MaxDegreeOfParallelism = request.Threads }, i =>
                    FrameTiler.Extract(batch[i / layout.Count].Frame.Rgb, size.Width, layout[i % layout.Count], request.Views, input.AsSpan(i * request.Views.Length, request.Views.Length)));

                // A trigger is in the frame if any view shows it.
                var results = detector.Score(input, batch.Count * layout.Count).Chunk(layout.Count);
                foreach (var (views, samples) in results.Zip(batch.Select(b => b.Samples)))
                {
                    for (var t = 0; t < triggers.Count; t++)
                    {
                        scores[t].AddRange(Enumerable.Repeat(views.Max(view => view[triggers[t]]), samples));
                    }
                }

                batch.Clear();
                onProgress(scores[0].Count);
            }
        }
        catch
        {
            await progress.SetAsync(name, Snapshot(false)).ConfigureAwait(false);
            throw;
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await decoding.ConfigureAwait(false);
        }

        var result = Snapshot(true);
        await progress.SetAsync(name, result).ConfigureAwait(false);
        return result;

        PassResult Snapshot(bool isComplete) => new(isComplete, aspectRatio, scores.Select(s => s.ToArray()).ToArray(), changes.ToArray());

        async Task DecodeAsync(ChannelWriter<Frame> writer, CancellationToken token)
        {
            Exception? failure = null;
            try
            {
                await foreach (var frame in FrameReader.ReadAsync(request, remaining, skipping, token).ConfigureAwait(false))
                {
                    await writer.WriteAsync(frame, token).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                failure = ex; // rethrown to the reader of the channel
            }

            writer.Complete(failure);
        }
    }
}
