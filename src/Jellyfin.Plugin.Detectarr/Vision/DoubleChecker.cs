using System.Numerics.Tensors;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Detectarr.Vision;

/// <summary>Scores images with CLIP ViT-L/14, which is more accurate but slow, for the few that the detector finds suspicious.</summary>
public sealed class DoubleChecker : IDisposable
{
    private const int EmbeddingSize = 768;

    // CLIP's trained temperature.
    private const float LogitScale = 100;

    /// <summary>
    /// How many of the everyday objects to leave out because they are too close to the trigger, or are the trigger.
    /// By rank, because how similar unrelated texts are differs from trigger to trigger.
    /// </summary>
    private const int TooSimilar = 40;

    // What ordinary frames show. A trigger has to describe the image better than all of these.
    private static readonly string[] _background =
    [
        "a photo", "a photo of a person", "a photo of people talking", "a close-up of a face", "a photo of an animal",
        "a photo of a dog", "a photo of a bird", "a photo of an insect", "a photo of food", "a photo of a vehicle",
        "a photo of a building", "a photo of a room", "a photo of a landscape", "a photo of the sea", "a photo of plants",
        "a photo of an object on a table", "a photo of a tool", "a dark scene", "a blank screen", "text on a screen"
    ];

    private readonly VisualModel _visual;
    private readonly Dictionary<string, (float[][] Trigger, float[][] Others)> _triggers;

    public DoubleChecker(ModelFiles files, IReadOnlyList<TriggerPrompts> triggers, ModelHost host, ILogger logger)
    {
        NativeRuntime.Register();
        var objects = ReadObjects();
        _triggers = Embeddings.OfTexts(files.Textual, host.Threads, new ClipTokenizer().Encode, embed =>
        {
            var background = _background.Select(embed).ToArray();
            return triggers.DistinctBy(t => t.Key).ToDictionary(t => t.Key, t =>
            {
                var prompts = t.Prompts.Select(embed).ToArray();
                var unrelated = objects.OrderByDescending(o => prompts.Max(p => TensorPrimitives.Dot<float>(o, p))).Skip(TooSimilar);
                return (prompts, background.Concat(t.LookAlikes.Select(embed)).Concat(unrelated).ToArray());
            });
        });

        // The compressed weights only run on the processor.
        _visual = new VisualModel(files.Visual, ModelStore.Checker.Views, host with { Device = Configuration.ComputeDevice.Cpu }, logger);
    }

    /// <summary>Returns the highest score of a trigger in any of the views.</summary>
    public float Score(string triggerKey, float[] views, int count)
    {
        var (trigger, others) = _triggers[triggerKey];
        return _visual.Embed(views, count).Max(image => Score(image, trigger, others));
    }

    /// <summary>Frees memory for the other model until this one is needed again.</summary>
    public void Rest() => _visual.Rest();

    public void Dispose() => _visual.Dispose();

    /// <summary>The softmax share of the trigger descriptions among all descriptions.</summary>
    private static float Score(float[] image, float[][] triggers, float[][] others)
    {
        var logits = triggers.Concat(others).Select(text => LogitScale * TensorPrimitives.Dot<float>(image, text)).ToArray();
        TensorPrimitives.SoftMax<float>(logits, logits);
        return TensorPrimitives.Sum<float>(logits.AsSpan(0, triggers.Length));
    }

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
