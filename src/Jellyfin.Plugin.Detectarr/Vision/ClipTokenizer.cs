using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Detectarr.Vision;

/// <summary>The byte-pair tokenizer CLIP was trained with.</summary>
public sealed partial class ClipTokenizer
{
    public const int ContextLength = 77;

    private const int MergeCount = 49152 - 256 - 2;

    private readonly Dictionary<string, int> _ids = new(StringComparer.Ordinal);
    private readonly Dictionary<(string, string), int> _ranks = [];
    private readonly char[] _byteToChar = new char[256];
    private readonly int _startToken;
    private readonly int _endToken;

    public ClipTokenizer()
    {
        // Printable bytes map to themselves, the rest to code points from 256 on.
        var printable = Enumerable.Range('!', '~' - '!' + 1)
            .Concat(Enumerable.Range(0xA1, 0xAC - 0xA1 + 1))
            .Concat(Enumerable.Range(0xAE, 0xFF - 0xAE + 1))
            .ToList();
        var ordered = printable.Select(b => (char)b).ToList();
        foreach (var b in printable)
        {
            _byteToChar[b] = (char)b;
        }

        var next = 256;
        for (var b = 0; b < 256; b++)
        {
            if (!printable.Contains(b))
            {
                _byteToChar[b] = (char)next++;
                ordered.Add(_byteToChar[b]);
            }
        }

        foreach (var suffix in new[] { string.Empty, "</w>" })
        {
            foreach (var c in ordered)
            {
                _ids.Add(c + suffix, _ids.Count);
            }
        }

        using var resource = typeof(ClipTokenizer).Assembly.GetManifestResourceStream("clip-vocab.gz")
            ?? throw new InvalidOperationException("The CLIP vocabulary is missing from the plugin.");
        using var reader = new StreamReader(new GZipStream(resource, CompressionMode.Decompress), Encoding.UTF8);
        reader.ReadLine(); // version header
        for (var rank = 0; rank < MergeCount; rank++)
        {
            var pair = reader.ReadLine()!.Split(' ');
            _ranks.Add((pair[0], pair[1]), rank);
            _ids.Add(pair[0] + pair[1], _ids.Count);
        }

        _startToken = _ids.Count;
        _endToken = _ids.Count + 1;
    }

    /// <summary>Returns the padded token ids of one text.</summary>
    public long[] Encode(string text)
    {
        var tokens = new List<long> { _startToken };
        var clean = Whitespace().Replace(WebUtility.HtmlDecode(text), " ").Trim().ToLowerInvariant();
        clean = CurlySingleQuotes().Replace(CurlyDoubleQuotes().Replace(clean, "\""), "'");
        foreach (Match word in Words().Matches(clean))
        {
            var symbols = Encoding.UTF8.GetBytes(word.Value).Select(b => _byteToChar[b].ToString()).ToList();
            symbols[^1] += "</w>";
            Merge(symbols);
            tokens.AddRange(symbols.Select(s => (long)_ids[s]));
        }

        if (tokens.Count > ContextLength - 1)
        {
            tokens.RemoveRange(ContextLength - 1, tokens.Count - ContextLength + 1);
        }

        tokens.Add(_endToken);
        var padded = new long[ContextLength];
        tokens.CopyTo(padded);
        return padded;
    }

    private void Merge(List<string> symbols)
    {
        while (symbols.Count > 1)
        {
            var best = -1;
            var bestRank = int.MaxValue;
            for (var i = 0; i < symbols.Count - 1; i++)
            {
                if (_ranks.TryGetValue((symbols[i], symbols[i + 1]), out var rank) && rank < bestRank)
                {
                    (best, bestRank) = (i, rank);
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

    [GeneratedRegex("[\u201C-\u201F]")]
    private static partial Regex CurlyDoubleQuotes();

    [GeneratedRegex("[\u2018-\u201B]")]
    private static partial Regex CurlySingleQuotes();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"'s|'t|'re|'ve|'m|'ll|'d|\p{L}+|\p{N}|[^\s\p{L}\p{N}]+", RegexOptions.IgnoreCase)]
    private static partial Regex Words();
}
