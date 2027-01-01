using System.Numerics.Tensors;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Detectarr.Vision;

/// <summary>Scores images with a larger model, for the few that the fast one finds suspicious.</summary>
public sealed class DoubleChecker : IDisposable
{
    /// <summary>The score from which a picture counts as confirmed. It is not comparable to scores of the fast model.</summary>
    public const float Confirmed = 0.3f;

    private const int EmbeddingSize = 768;

    /// <summary>
    /// How many of the everyday objects to leave out because they are too close to the trigger, or are the trigger.
    /// By rank, because how similar unrelated texts are differs from trigger to trigger.
    /// </summary>
    private const int TooSimilar = 40;

    private readonly VisualModel _visual;
    private readonly Dictionary<string, (float[][] Trigger, float[][] Others)> _triggers;

    public DoubleChecker(ModelFiles files, IReadOnlyList<TriggerPrompts> triggers, ModelHost host, ILogger logger)
    {
        NativeRuntime.Register();
        var objects = ReadObjects();
        _triggers = ClipScorer.EncodeTexts(files.Textual, host.Threads, embed =>
        {
            var background = ClipScorer.Background.Select(embed).ToArray();
            return triggers.DistinctBy(t => t.Key).ToDictionary(t => t.Key, t =>
            {
                var prompts = t.Prompts.Select(embed).ToArray();
                var unrelated = objects.OrderByDescending(o => prompts.Max(p => TensorPrimitives.Dot<float>(o, p))).Skip(TooSimilar);
                return (prompts, background.Concat(t.LookAlikes.Select(embed)).Concat(unrelated).ToArray());
            });
        });

        // The compressed weights only run on the processor.
        _visual = new VisualModel(files.Visual, host with { Device = Configuration.ComputeDevice.Cpu }, logger);
    }

    /// <summary>Returns the highest score of a trigger in any of the views.</summary>
    public float Score(string triggerKey, float[] views, int count)
    {
        var (trigger, others) = _triggers[triggerKey];
        return _visual.Embed(views, count).Max(image => ClipScorer.Score(image, trigger, others));
    }

    public void Dispose() => _visual.Dispose();

    /// <summary>The normalised text embeddings of model/objects.txt.</summary>
    private static List<float[]> ReadObjects()
    {
        using var stream = typeof(DoubleChecker).Assembly.GetManifestResourceStream("objects.bin")!;
        using var reader = new BinaryReader(stream);
        var result = new List<float[]>();
        while (stream.Position < stream.Length)
        {
            result.Add(Enumerable.Range(0, EmbeddingSize).Select(_ => (float)reader.ReadHalf()).ToArray());
        }

        return result;
    }
}
