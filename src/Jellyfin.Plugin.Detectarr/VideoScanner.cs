using System.Threading.Channels;
using Jellyfin.Plugin.Detectarr.Configuration;
using Jellyfin.Plugin.Detectarr.Vision;

namespace Jellyfin.Plugin.Detectarr;

/// <summary>Scores of one video: one list per trigger, one value per sampled frame.</summary>
public sealed record ScanResult(double AspectRatio, int SampleCount, float[][] Scores);

/// <summary>Runs the detector over sampled frames of a video.</summary>
public sealed class VideoScanner
{
    private const int MaxViewsPerBatch = 24;

    public async Task<ScanResult> ScanAsync(
        ClipScorer scorer,
        int triggerCount,
        string ffmpegPath,
        string videoPath,
        double samplesPerSecond,
        DetailLevel detail,
        int threads,
        Action<int> onProgress,
        CancellationToken cancellationToken)
    {
        // Decode ahead while the model is busy. The small bound keeps memory flat.
        var frames = Channel.CreateBounded<Frame>(16);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var decoding = Task.Run(() => DecodeAsync(frames.Writer, stop.Token), CancellationToken.None);

        var scores = Enumerable.Range(0, triggerCount).Select(_ => new List<float>()).ToArray();
        var aspectRatio = 16 / 9d;
        try
        {
            IReadOnlyList<(int X, int Y, int Stride)> layout = [];
            float[] input = [];
            var size = (Width: 0, Height: 0);
            var batch = new List<Frame>();
            var framesPerBatch = 1;

            await foreach (var frame in frames.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                if (size != (frame.Width, frame.Height))
                {
                    // Some files change resolution half-way.
                    Flush();
                    size = (frame.Width, frame.Height);
                    layout = FrameTiler.Layout(size.Width, size.Height, detail);
                    framesPerBatch = Math.Max(1, MaxViewsPerBatch / layout.Count);
                    input = new float[framesPerBatch * layout.Count * FrameTiler.ViewLength];
                    if (scores.All(s => s.Count == 0))
                    {
                        aspectRatio = size.Width / (double)size.Height;
                    }
                }

                batch.Add(frame);
                if (batch.Count == framesPerBatch)
                {
                    Flush();
                }
            }

            Flush();

            void Flush()
            {
                if (batch.Count == 0)
                {
                    return;
                }

                cancellationToken.ThrowIfCancellationRequested();
                Parallel.For(0, batch.Count * layout.Count, new ParallelOptions { MaxDegreeOfParallelism = threads }, i =>
                    FrameTiler.Extract(batch[i / layout.Count].Rgb, size.Width, layout[i % layout.Count], input.AsSpan(i * FrameTiler.ViewLength, FrameTiler.ViewLength)));

                // A trigger is in the frame if any view shows it.
                foreach (var views in scorer.Score(input, batch.Count * layout.Count).Chunk(layout.Count))
                {
                    for (var t = 0; t < triggerCount; t++)
                    {
                        scores[t].Add(views.Max(view => view[t]));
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

        return new ScanResult(aspectRatio, scores[0].Count, scores.Select(s => s.ToArray()).ToArray());

        async Task DecodeAsync(ChannelWriter<Frame> writer, CancellationToken token)
        {
            Exception? failure = null;
            try
            {
                await foreach (var frame in FrameReader.ReadAsync(ffmpegPath, videoPath, samplesPerSecond, FrameTiler.ShortSide(detail), threads, token).ConfigureAwait(false))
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
