using System.IO.Compression;
using System.Text;

namespace Jellyfin.Plugin.Detectarr.Vision;

/// <summary>The byte-pair tokenizer SigLIP 2 was trained with, which is the one of Gemma.</summary>
public sealed class SiglipTokenizer
{
    public const int ContextLength = 64;

    private const int EndToken = 1;

    // The ids start with special tokens and the 256 bytes. The resource lists the pieces from FirstPiece on, most frequent first.
    private const int FirstByte = 217;
    private const int FirstPiece = 473;

    private readonly Dictionary<string, int> _ids = new(StringComparer.Ordinal);

    public SiglipTokenizer()
    {
        using var resource = typeof(SiglipTokenizer).Assembly.GetManifestResourceStream("siglip-vocab.gz")
            ?? throw new InvalidOperationException("The SigLIP vocabulary is missing from the plugin.");
        using var reader = new StreamReader(new GZipStream(resource, CompressionMode.Decompress), Encoding.UTF8);
        foreach (var piece in reader.ReadToEnd().Split('\n'))
        {
            _ids.Add(piece, FirstPiece + _ids.Count);
        }
    }

    /// <summary>Returns the padded token ids of one text.</summary>
    public long[] Encode(string text)
    {
        var words = text.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var symbols = new List<string>();
        foreach (var rune in string.Join('\u2581', words).EnumerateRunes())
        {
            symbols.Add(rune.ToString());
        }

        Merge(symbols);
        var tokens = symbols
            .SelectMany(s => _ids.TryGetValue(s, out var id) ? [(long)id] : Encoding.UTF8.GetBytes(s).Select(b => (long)FirstByte + b))
            .Take(ContextLength - 1)
            .Append(EndToken)
            .ToArray();
        Array.Resize(ref tokens, ContextLength);
        return tokens;
    }

    /// <summary>Joins the neighbours that form the most frequent piece until none do.</summary>
    private void Merge(List<string> symbols)
    {
        while (true)
        {
            var best = -1;
            var bestId = int.MaxValue;
            for (var i = 0; i < symbols.Count - 1; i++)
            {
                if (_ids.TryGetValue(symbols[i] + symbols[i + 1], out var id) && id < bestId)
                {
                    (best, bestId) = (i, id);
                }
            }

            if (best < 0)
            {
                return;
            }

            symbols[best] += symbols[best + 1];
            symbols.RemoveAt(best + 1);
        }
    }
}
