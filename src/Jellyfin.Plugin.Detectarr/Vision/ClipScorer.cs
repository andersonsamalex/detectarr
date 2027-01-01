using System.Numerics.Tensors;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;

namespace Jellyfin.Plugin.Detectarr.Vision;

/// <summary>What to look for, and which harmless things to tell it apart from.</summary>
public sealed record TriggerPrompts(string Key, IReadOnlyList<string> Prompts, IReadOnlyList<string> LookAlikes);

/// <summary>Scores images against text descriptions with CLIP.</summary>
public sealed class ClipScorer : IDisposable
{
    private const int EmbeddingSize = 512;

    // CLIP's trained temperature.
    private const float LogitScale = 100;

    // What ordinary frames show. A trigger has to describe the image better than all of these.
    private static readonly string[] _background =
    [
        "a photo", "a photo of a person", "a photo of people talking", "a close-up of a face", "a photo of an animal",
        "a photo of a dog", "a photo of a bird", "a photo of an insect", "a photo of food", "a photo of a vehicle",
        "a photo of a building", "a photo of a room", "a photo of a landscape", "a photo of the sea", "a photo of plants",
        "a photo of an object on a table", "a photo of a tool", "a dark scene", "a blank screen", "text on a screen"
    ];

    private readonly VisualModel _visual;
    private readonly List<(float[][] Triggers, float[][] Others)> _triggers;

    public ClipScorer(ModelFiles files, IReadOnlyList<TriggerPrompts> triggers, ModelHost host, ILogger logger)
    {
        NativeRuntime.Register();
        // The text half is only needed once, so it does not stay in memory.
        using (var options = new SessionOptions { IntraOpNumThreads = host.Threads, EnableCpuMemArena = false })
        using (var textual = new InferenceSession(files.Textual, options))
        {
            var tokenizer = new ClipTokenizer();
            var background = _background.Select(Embed).ToArray();
            _triggers = triggers
                .Select(t => (t.Prompts.Select(Embed).ToArray(), background.Concat(t.LookAlikes.Select(Embed)).ToArray()))
                .ToList();

            float[] Embed(string text) => Run(textual, tokenizer.Encode(text), [1, ClipTokenizer.ContextLength])[0];
        }

        _visual = new VisualModel(files.Visual, host, logger);
    }

    /// <summary>Returns the score (0-1) of every trigger for every view, as [view][trigger].</summary>
    public float[][] Score(float[] views, int count)
        => _visual.Embed(views, count)
            .Select(image => _triggers.Select(t => Score(image, t.Triggers, t.Others)).ToArray())
            .ToArray();

    public void Dispose() => _visual.Dispose();

    /// <summary>The softmax share of the trigger descriptions among all descriptions.</summary>
    private static float Score(float[] image, float[][] triggers, float[][] others)
    {
        var logits = triggers.Concat(others).Select(text => LogitScale * TensorPrimitives.Dot<float>(image, text)).ToArray();
        TensorPrimitives.SoftMax<float>(logits, logits);
        return TensorPrimitives.Sum<float>(logits.AsSpan(0, triggers.Length));
    }

    internal static float[][] Run<T>(InferenceSession session, T[] input, long[] shape)
        where T : unmanaged
    {
        var length = (int)shape.Aggregate(1L, (a, b) => a * b);
        using var tensor = OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance, input.AsMemory(0, length), shape);
        using var runOptions = new RunOptions();
        using var results = session.Run(runOptions, ["input"], [tensor], ["output"]);
        var output = results[0].GetTensorDataAsSpan<float>();
        var embeddings = new float[shape[0]][];
        for (var i = 0; i < embeddings.Length; i++)
        {
            var embedding = output.Slice(i * EmbeddingSize, EmbeddingSize).ToArray();
            var norm = TensorPrimitives.Norm<float>(embedding);
            if (!float.IsFinite(norm) || norm == 0)
            {
                throw new InvalidDataException("The model returned invalid numbers.");
            }

            TensorPrimitives.Divide(embedding, norm, embedding);
            embeddings[i] = embedding;
        }

        return embeddings;
    }
}
