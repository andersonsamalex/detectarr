using System.Numerics.Tensors;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Detectarr.Vision;

/// <summary>What to look for, and which harmless things to tell it apart from.</summary>
public sealed record TriggerPrompts(string Key, IReadOnlyList<string> Prompts, IReadOnlyList<string> LookAlikes);

/// <summary>Scores images against text descriptions with SigLIP 2. Fast enough to look at a whole video.</summary>
public sealed class TriggerDetector : IDisposable
{
    // Learned by the model in training: turns a similarity into the log-odds that the text describes the image.
    private const float LogitScale = 111.83257f;
    private const float LogitBias = -16.766877f;

    // The model is so careful that one in a thousand is already suspicious. Stretched so that this becomes 0.3, and one in
    // ten 0.88, which spreads what matters over the range from 0 to 1.
    private const float Stretch = 0.6f;
    private const float Shift = 5.5f;

    private readonly VisualModel _visual;
    private readonly List<(float[][] Trigger, float[][] LookAlikes)> _triggers;

    public TriggerDetector(ModelFiles files, IReadOnlyList<TriggerPrompts> triggers, ModelHost host, ILogger logger)
    {
        NativeRuntime.Register();
        var tokenizer = new SiglipTokenizer();
        _triggers = Embeddings.OfTexts(files.Textual, host.Threads, tokenizer.Encode, embed => triggers
            .Select(t => (t.Prompts.Select(embed).ToArray(), t.LookAlikes.Select(embed).ToArray()))
            .ToList());
        _visual = new VisualModel(files.Visual, ModelStore.Detector.Views, host, logger);
    }

    public bool IsOnGraphicsCard => _visual.IsOnGraphicsCard;

    /// <summary>Returns the score (0-1) of every trigger for every view, as [view][trigger].</summary>
    public float[][] Score(float[] views, int count)
        => _visual.Embed(views, count)
            .Select(image => _triggers.Select(t => Score(image, t.Trigger, t.LookAlikes)).ToArray())
            .ToArray();

    /// <summary>Frees memory for the other model until this one is needed again.</summary>
    public void Rest() => _visual.Rest();

    public void Dispose() => _visual.Dispose();

    /// <summary>The probability of the best description, reduced by the share that the look-alikes have.</summary>
    internal static float Score(float[] image, float[][] trigger, float[][] lookAlikes)
    {
        var logits = trigger.Concat(lookAlikes).Select(text => LogitScale * TensorPrimitives.Dot<float>(image, text)).ToArray();
        var probability = Sigmoid(TensorPrimitives.Max<float>(logits.AsSpan(0, trigger.Length)) + LogitBias);
        TensorPrimitives.SoftMax<float>(logits, logits);
        probability *= TensorPrimitives.Sum<float>(logits.AsSpan(0, trigger.Length));
        return probability <= 0 ? 0 : Sigmoid(Stretch * (MathF.Log(probability / (1 - Math.Min(probability, 0.9999f))) + Shift));
    }

    private static float Sigmoid(float x) => 1 / (1 + MathF.Exp(-x));
}
