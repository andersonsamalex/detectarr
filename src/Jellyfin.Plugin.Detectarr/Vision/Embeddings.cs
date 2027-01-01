using System.Numerics.Tensors;
using Microsoft.ML.OnnxRuntime;

namespace Jellyfin.Plugin.Detectarr.Vision;

/// <summary>Runs one half of a model. Images and texts that belong together get similar embeddings.</summary>
internal static class Embeddings
{
    /// <summary>Lends out the text half of a model. It is only needed once, so it does not stay in memory.</summary>
    public static T OfTexts<T>(string modelPath, int threads, Func<string, long[]> encode, Func<Func<string, float[]>, T> use)
    {
        using var options = new SessionOptions { IntraOpNumThreads = threads, EnableCpuMemArena = false };
        using var textual = new InferenceSession(modelPath, options);
        return use(text =>
        {
            var tokens = encode(text);
            return Run(textual, tokens, [1, tokens.Length])[0];
        });
    }

    /// <summary>Returns one normalised embedding for each entry of the batch.</summary>
    public static float[][] Run<T>(InferenceSession session, T[] input, long[] shape)
        where T : unmanaged
    {
        var length = (int)shape.Aggregate(1L, (a, b) => a * b);
        using var tensor = OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance, input.AsMemory(0, length), shape);
        using var runOptions = new RunOptions();
        using var results = session.Run(runOptions, ["input"], [tensor], ["output"]);
        var output = results[0].GetTensorDataAsSpan<float>();
        var embeddings = new float[shape[0]][];
        var size = output.Length / embeddings.Length;
        for (var i = 0; i < embeddings.Length; i++)
        {
            var embedding = output.Slice(i * size, size).ToArray();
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
