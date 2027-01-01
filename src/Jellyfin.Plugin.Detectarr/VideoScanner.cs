using System.Threading.Channels;
using Jellyfin.Plugin.Detectarr.Configuration;
using Jellyfin.Plugin.Detectarr.Timeline;
using Jellyfin.Plugin.Detectarr.Vision;

namespace Jellyfin.Plugin.Detectarr;

public sealed record ScanRequest(string FfmpegPath, string VideoPath, double Runtime, double SamplesPerSecond, ScanSpeed Speed, DetailLevel Detail, int Threads);

/// <summary>Every nth sample from Start up to, but not including, End.</summary>
public sealed record SampleRange(int Start, int End, int Every);

/// <summary>Scores of one video: one list per trigger, one value per sampled frame.</summary>
public sealed record ScanResult(double AspectRatio, int SampleCount, float[][] Scores);

/// <summary>Runs the detector over sampled frames of a video.</summary>
public sealed class VideoScanner
{
    // Small, because memory use grows with it and speed does not.
    private const int MaxViewsPerBatch = 9;

    /// <summary>The longest time between key frames, in seconds, that is taken on trust.</summary>
    private const double LongestBlindSpot = 4;

    /// <summary>How often longer times between key frames are sampled, in seconds.</summary>
    private const double BlindSpotSampling = 2.5;

    /// <summary>A day, in seconds: reads to the end if the runtime is unknown.</summary>
    private const double LongestTail = 86400;

    /// <param name="scorer">The detector.</param>
    /// <param name="triggerCount">How many triggers the detector looks for.</param>
    /// <param name="request">What to scan and how.</param>
    /// <param name="onProgress">Receives the number of samples of the video that are done.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task<ScanResult> ScanAsync(
        ClipScorer scorer,
        int triggerCount,
        ScanRequest request,
        Action<int> onProgress,
        CancellationToken cancellationToken)
    {
        if (request.Speed == ScanSpeed.Thorough)
        {
            return (await ScanRangeAsync(scorer, triggerCount, request, null, onProgress, cancellationToken).ConfigureAwait(false)).Result;
        }

        var (coarse, keyFrames) = await ScanRangeAsync(scorer, triggerCount, request, null, onProgress, cancellationToken, FrameSkipping.KeyFramesOnly).ConfigureAwait(false);
        if (coarse.SampleCount == 0)
        {
            return coarse;
        }

        // The samples that were really looked at; the others repeat the one before.
        var seen = new SortedSet<int>(keyFrames);

        // Key frames say nothing about what follows the last one, not even how long the video goes on.
        var last = keyFrames[^1];
        var end = (int)Math.Ceiling((request.Runtime > 0 ? request.Runtime : LongestTail) * request.SamplesPerSecond);
        var tail = end > last ? await LookAsync(last, end, 1).ConfigureAwait(false) : null;
        var scores = tail is null || tail.SampleCount == 0
            ? coarse.Scores
            : coarse.Scores.Zip(tail.Scores, (head, rest) => head[..last].Concat(rest).ToArray()).ToArray();
        seen.UnionWith(Enumerable.Range(last, scores[0].Length - last));

        // Some encoders place key frames far apart, and things can come and go between them.
        var stride = Math.Max(1, (int)(BlindSpotSampling * request.SamplesPerSecond));
        foreach (var (from, to) in keyFrames.Zip(keyFrames.Skip(1)).Where(gap => gap.Second - gap.First > LongestBlindSpot * request.SamplesPerSecond))
        {
            Replace(await LookAsync(from, to, stride).ConfigureAwait(false), from, to);
            for (var i = from; i < to; i += stride)
            {
                seen.Add(i);
            }
        }

        foreach (var (from, to) in CloserLook.Find(scores, seen.ToList()))
        {
            Replace(await LookAsync(from, to, 1).ConfigureAwait(false), from, to);
        }

        return new ScanResult(coarse.AspectRatio, scores[0].Length, scores);

        async Task<ScanResult> LookAsync(int from, int to, int every)
        {
            var (part, _) = await ScanRangeAsync(
                scorer, triggerCount, request, new SampleRange(from, to, every), _ => { }, cancellationToken, every > 1 ? FrameSkipping.Unreferenced : FrameSkipping.None).ConfigureAwait(false);
            return every == 1
                ? part
                : part with
                {
                    SampleCount = part.SampleCount * every,
                    Scores = part.Scores.Select(s => s.SelectMany(score => Enumerable.Repeat(score, every)).ToArray()).ToArray()
                };
        }

        void Replace(ScanResult part, int from, int to)
        {
            // The parts can be a frame too long or too short because of rounding.
            var length = Math.Min(part.SampleCount, to - from);
            for (var t = 0; t < triggerCount; t++)
            {
                part.Scores[t].AsSpan(0, length).CopyTo(scores[t].AsSpan(from));
            }
        }
    }

    /// <summary>Scans all of the video or a range of samples. Also returns the samples at which the picture changed in any way.</summary>
    private static async Task<(ScanResult Result, IReadOnlyList<int> Changes)> ScanRangeAsync(
        ClipScorer scorer,
        int triggerCount,
        ScanRequest request,
        SampleRange? range,
        Action<int> onProgress,
        CancellationToken cancellationToken,
        FrameSkipping skipping = FrameSkipping.None)
    {
        // Decode ahead while the model is busy. The small bound keeps memory flat.
        var frames = Channel.CreateBounded<Frame>(16);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var decoding = Task.Run(() => DecodeAsync(frames.Writer, stop.Token), CancellationToken.None);

        var scores = Enumerable.Range(0, triggerCount).Select(_ => new List<float>()).ToArray();
        var changes = new List<int>();
        var aspectRatio = 16 / 9d;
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
            var index = 0;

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
                }

                if (size != (frame.Width, frame.Height))
                {
                    // Some files change resolution half-way.
                    size = (frame.Width, frame.Height);
                    layout = FrameTiler.Layout(size.Width, size.Height, request.Detail);
                    framesPerBatch = Math.Max(1, MaxViewsPerBatch / layout.Count);
                    input = new float[framesPerBatch * layout.Count * FrameTiler.ViewLength];
                    if (lastScored is null)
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
                    FrameTiler.Extract(batch[i / layout.Count].Frame.Rgb, size.Width, layout[i % layout.Count], input.AsSpan(i * FrameTiler.ViewLength, FrameTiler.ViewLength)));

                // A trigger is in the frame if any view shows it.
                var results = scorer.Score(input, batch.Count * layout.Count).Chunk(layout.Count);
                foreach (var (views, samples) in results.Zip(batch.Select(b => b.Samples)))
                {
                    for (var t = 0; t < triggerCount; t++)
                    {
                        scores[t].AddRange(Enumerable.Repeat(views.Max(view => view[t]), samples));
                    }
                }

                batch.Clear();
                onProgress(scores[0].Count);
            }
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await decoding.ConfigureAwait(false);
        }

        return (new ScanResult(aspectRatio, scores[0].Count, scores.Select(s => s.ToArray()).ToArray()), changes);

        async Task DecodeAsync(ChannelWriter<Frame> writer, CancellationToken token)
        {
            Exception? failure = null;
            try
            {
                await foreach (var frame in FrameReader.ReadAsync(request, range, skipping, token).ConfigureAwait(false))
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
