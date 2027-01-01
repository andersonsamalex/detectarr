using System.Buffers.Binary;

namespace Jellyfin.Plugin.Detectarr.Subtitles;

/// <summary>One picture of a subtitle, with a palette of 256 entries.</summary>
public sealed record PgsPicture(int X, int Y, int Width, int Height, byte[] Pixels, PgsColour[] Palette);

/// <summary>A colour of a Blu-ray subtitle; the luma is 16 for black and 235 for white.</summary>
public readonly record struct PgsColour(byte Luma, byte Cr, byte Cb, byte Alpha);

/// <summary>What is on screen from Start to End, in seconds, on a canvas of the given size.</summary>
public sealed record PgsScreen(double Start, double End, int CanvasWidth, int CanvasHeight, IReadOnlyList<PgsPicture> Pictures);

/// <summary>Reads the picture-based subtitles of Blu-rays (.sup files).</summary>
public static class PgsReader
{
    private const byte PaletteSegment = 0x14;
    private const byte ObjectSegment = 0x15;
    private const byte CompositionSegment = 0x16;
    private const byte EndSegment = 0x80;

    /// <summary>How long a subtitle stays if the file ends without clearing it.</summary>
    private const double LastDuration = 5;

    /// <summary>Yields the screens in order. Stops at the first damaged segment.</summary>
    public static IEnumerable<PgsScreen> Read(Stream stream)
    {
        var palettes = new Dictionary<int, PgsColour[]>();
        var objects = new Dictionary<int, PgsObject>();
        Composition? composition = null;
        PgsScreen? shown = null;
        var header = new byte[13];
        while (stream.ReadAtLeast(header, header.Length, false) == header.Length && header[0] == 'P' && header[1] == 'G')
        {
            var time = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(2)) / 90000d;
            var data = new byte[BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(11))];
            if (stream.ReadAtLeast(data, data.Length, false) < data.Length)
            {
                break;
            }

            switch (header[10])
            {
                case CompositionSegment when data.Length >= 11:
                    composition = Composition.Parse(data, time);
                    if (composition.IsNewEpoch)
                    {
                        palettes.Clear();
                        objects.Clear();
                    }

                    break;
                case PaletteSegment when data.Length >= 2:
                    ReadPalette(data, palettes);
                    break;
                case ObjectSegment when data.Length >= 4:
                    ReadObject(data, objects);
                    break;
                case EndSegment when composition is not null:
                    // Only the palette changes during a fade. The traced shapes stay the same.
                    if (!(composition.IsPaletteUpdate && shown is not null))
                    {
                        if (shown is not null && composition.Time > shown.Start)
                        {
                            yield return shown with { End = composition.Time };
                        }

                        shown = Compose(composition, palettes, objects);
                    }

                    composition = null;
                    break;
            }
        }

        if (shown is not null)
        {
            yield return shown with { End = shown.Start + LastDuration };
        }
    }

    private static PgsScreen? Compose(Composition composition, Dictionary<int, PgsColour[]> palettes, Dictionary<int, PgsObject> objects)
    {
        if (!palettes.TryGetValue(composition.PaletteId, out var palette))
        {
            return null;
        }

        var pictures = new List<PgsPicture>();
        foreach (var part in composition.Parts)
        {
            if (objects.TryGetValue(part.ObjectId, out var image) && image.Width > 0 && image.Height > 0)
            {
                pictures.Add(new PgsPicture(part.X, part.Y, image.Width, image.Height, image.Decode(), palette));
            }
        }

        return pictures.Count == 0 ? null : new PgsScreen(composition.Time, composition.Time, composition.Width, composition.Height, pictures);
    }

    private static void ReadPalette(byte[] data, Dictionary<int, PgsColour[]> palettes)
    {
        // Later segments change single entries. A copy, because pictures may still use the old one.
        var palette = palettes.TryGetValue(data[0], out var earlier) ? earlier.ToArray() : new PgsColour[256];
        for (var i = 2; i + 5 <= data.Length; i += 5)
        {
            palette[data[i]] = new PgsColour(data[i + 1], data[i + 2], data[i + 3], data[i + 4]);
        }

        palettes[data[0]] = palette;
    }

    private static void ReadObject(byte[] data, Dictionary<int, PgsObject> objects)
    {
        var id = BinaryPrimitives.ReadUInt16BigEndian(data);
        var isFirst = (data[3] & 0x80) != 0;
        if (isFirst && data.Length >= 11)
        {
            var image = new PgsObject(BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(7)), BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(9)));
            image.Code.AddRange(data.AsSpan(11));
            objects[id] = image;
        }
        else if (!isFirst && objects.TryGetValue(id, out var image))
        {
            image.Code.AddRange(data.AsSpan(4));
        }
    }

    private sealed record Part(int ObjectId, int X, int Y);

    private sealed record Composition(double Time, int Width, int Height, bool IsNewEpoch, bool IsPaletteUpdate, int PaletteId, IReadOnlyList<Part> Parts)
    {
        public static Composition Parse(byte[] data, double time)
        {
            var parts = new List<Part>();
            for (int i = 11, n = 0; n < data[10] && i + 8 <= data.Length; n++)
            {
                parts.Add(new Part(Read(i), Read(i + 4), Read(i + 6)));
                i += (data[i + 3] & 0x80) != 0 ? 16 : 8; // followed by a crop rectangle, which discs hardly use
            }

            return new Composition(time, Read(0), Read(2), data[7] == 0x80, data[8] == 0x80, data[9], parts);

            int Read(int offset) => BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset));
        }
    }

    private sealed record PgsObject(int Width, int Height)
    {
        public List<byte> Code { get; } = [];

        /// <summary>Undoes the run-length encoding.</summary>
        public byte[] Decode()
        {
            var pixels = new byte[Width * Height];
            int x = 0, y = 0;
            for (var i = 0; i < Code.Count && y < Height;)
            {
                var colour = Code[i++];
                var length = 1;
                if (colour == 0)
                {
                    if (i >= Code.Count)
                    {
                        break;
                    }

                    var flags = Code[i++];
                    if (flags == 0)
                    {
                        x = 0;
                        y++;
                        continue;
                    }

                    length = flags & 0x3f;
                    if ((flags & 0x40) != 0 && i < Code.Count)
                    {
                        length = (length << 8) | Code[i++];
                    }

                    if ((flags & 0x80) != 0 && i < Code.Count)
                    {
                        colour = Code[i++];
                    }
                }

                length = Math.Min(length, Width - x);
                pixels.AsSpan((y * Width) + x, length).Fill(colour);
                x += length;
            }

            return pixels;
        }
    }
}
