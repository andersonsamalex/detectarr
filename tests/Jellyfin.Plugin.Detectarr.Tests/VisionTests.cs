using Jellyfin.Plugin.Detectarr.Configuration;
using Jellyfin.Plugin.Detectarr.Vision;

namespace Jellyfin.Plugin.Detectarr.Tests;

public class VisionTests
{
    private static readonly ClipTokenizer _tokenizer = new();
    private static readonly SiglipTokenizer _siglipTokenizer = new();
    private static readonly ViewFormat _format = ModelStore.Checker.Views;

    // Expected ids come from OpenAI's reference implementation.
    [Theory]
    [InlineData("a photo of a spider", 320, 1125, 539, 320, 7622)]
    [InlineData("  A hypodermic\tneedle, isn't it?", 320, 10252, 839, 3816, 19886, 267, 2923, 713, 585, 286)]
    [InlineData("Caf\u00E9 \u21165  \u201Czo\u00EB\u201D \U0001F577\uFE0F tarantulas!!", 15304, 8604, 500, 276, 257, 4397, 40520, 257, 7692, 115, 1001, 32370, 764, 2552, 748)]
    public void TokenizesLikeTheReference(string text, params int[] expected)
    {
        var tokens = _tokenizer.Encode(text);
        Assert.Equal(ClipTokenizer.ContextLength, tokens.Length);
        Assert.Equal([49406, .. expected.Select(i => (long)i), 49407], tokens.Take(expected.Length + 2));
        Assert.All(tokens.Skip(expected.Length + 2), t => Assert.Equal(0, t));
    }

    // Expected ids come from the SentencePiece library.
    [Theory]
    [InlineData("a photo of a spider", 235250, 2686, 576, 476, 25221)]
    [InlineData("  A hypodermic\tneedle, isn't it?", 235250, 21919, 866, 2324, 28767, 235269, 5616, 235303, 235251, 665, 235336)]
    [InlineData("Caf\u00E9 \u2116 zo\u00EB \U0001F577\uFE0F tarantulas!!", 81453, 22168, 8981, 235979, 235248, 244939, 235969, 5833, 741, 14885, 2024)]
    [InlineData("Ein Foto von einer Schlange", 27477, 3775, 2232, 6796, 2887, 40381)]
    [InlineData("\u86C7\u306E\u5199\u771F", 238521, 84500)]
    public void TokenizesForSiglipLikeTheReference(string text, params int[] expected)
    {
        var tokens = _siglipTokenizer.Encode(text);
        Assert.Equal(SiglipTokenizer.ContextLength, tokens.Length);
        Assert.Equal([.. expected.Select(i => (long)i), 1], tokens.Take(expected.Length + 1));
        Assert.All(tokens.Skip(expected.Length + 1), t => Assert.Equal(0, t));
    }

    [Fact]
    public void SiglipCutsOffLongTexts()
    {
        var tokens = _siglipTokenizer.Encode(string.Join(' ', Enumerable.Repeat("spider", 100)));
        Assert.Equal(SiglipTokenizer.ContextLength, tokens.Length);
        Assert.Equal(1, tokens[^1]);
    }

    [Fact]
    public void LookAlikesLowerTheScoreOnlyWhereTheyFit()
    {
        // Similarities of 0.1 to the trigger, and of 0.11 and 0 to the look-alikes.
        float[] image = [0.1f, 0.11f, 0];
        var alone = TriggerDetector.Score(image, [[1, 0, 0]], []);
        Assert.InRange(alone, 0.48f, 0.51f);
        Assert.InRange(TriggerDetector.Score(image, [[1, 0, 0]], [[0, 1, 0]]), 0.2f, alone - 0.1f);
        Assert.Equal(alone, TriggerDetector.Score(image, [[1, 0, 0]], [[0, 0, 1]]), 3);
    }

    [Fact]
    public void CutsOffLongTexts()
    {
        var tokens = _tokenizer.Encode(string.Join(' ', Enumerable.Repeat("spider", 100)));
        Assert.Equal(ClipTokenizer.ContextLength, tokens.Length);
        Assert.Equal(49407, tokens[^1]);
    }

    [Theory]
    [InlineData(398, 224, DetailLevel.Standard, 3)]
    [InlineData(224, 398, DetailLevel.Standard, 3)]
    [InlineData(224, 224, DetailLevel.Standard, 1)]
    [InlineData(796, 448, DetailLevel.Fine, 11)]
    public void ViewsCoverTheWholeFrame(int width, int height, DetailLevel detail, int expectedViews)
    {
        var views = FrameTiler.Layout(width, height, _format, detail);
        Assert.Equal(expectedViews, views.Count);
        Assert.All(views, v =>
        {
            Assert.InRange(v.X, 0, width - (v.Stride * _format.Size));
            Assert.InRange(v.Y, 0, height - (v.Stride * _format.Size));
        });
        for (var y = 0; y < height; y += 7)
        {
            for (var x = 0; x < width; x += 7)
            {
                Assert.Contains(views, v => x >= v.X && y >= v.Y && x < v.X + (v.Stride * 224) && y < v.Y + (v.Stride * 224));
            }
        }
    }

    [Fact]
    public void ExtractNormalisesAndAverages()
    {
        // 448x448, red channel alternating 0 and 200 by column: averages to 100.
        var rgb = new byte[448 * 448 * 3];
        for (var i = 0; i < 448 * 448; i++)
        {
            rgb[i * 3] = (byte)(i % 2 * 200);
        }

        var view = new float[_format.Length];
        FrameTiler.Extract(rgb, 448, (0, 0, 2), _format, view);
        Assert.All(view.Take(224 * 224), v => Assert.Equal(((100 / 255f) - 0.48145466f) / 0.26862954f, v, 4));
        Assert.Equal(-0.40821073f / 0.27577711f, view[^1], 4);
    }
}
