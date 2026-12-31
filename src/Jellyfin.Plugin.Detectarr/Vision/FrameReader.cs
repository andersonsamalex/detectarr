using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace Jellyfin.Plugin.Detectarr.Vision;

public sealed record Frame(int Width, int Height, byte[] Rgb);

/// <summary>Decodes a video to evenly spaced small frames with ffmpeg.</summary>
public static class FrameReader
{
    /// <summary>Yields frame i of the video at i / samplesPerSecond seconds.</summary>
    public static async IAsyncEnumerable<Frame> ReadAsync(
        string ffmpegPath,
        string videoPath,
        double samplesPerSecond,
        int shortSide,
        int threads,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // Scaling by the display aspect ratio undoes anamorphic pixels.
        // start_time=0 keeps sample times aligned when the video stream starts late.
        var filter = string.Create(
            CultureInfo.InvariantCulture,
            $"fps={samplesPerSecond}:start_time=0,scale=w='if(gte(dar,1),2*trunc({shortSide}*dar/2),{shortSide})':h='if(gte(dar,1),{shortSide},2*trunc({shortSide}/dar/2))':flags=bicubic,setsar=1,format=rgb24");

        var info = new ProcessStartInfo(ffmpegPath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        string[] arguments =
        [
            "-v", "error", "-nostdin", "-threads", threads.ToString(CultureInfo.InvariantCulture),
            "-i", "file:" + videoPath,
            "-map", "0:V:0", "-an", "-sn", "-dn", "-vf", filter,
            "-c:v", "ppm", "-f", "image2pipe", "-"
        ];
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        using var process = Process.Start(info) ?? throw new InvalidOperationException("ffmpeg did not start.");
        try
        {
            var errors = DrainAsync(process.StandardError);
            var output = new BufferedStream(process.StandardOutput.BaseStream, 1 << 20);
            while (await ReadHeaderAsync(output, cancellationToken).ConfigureAwait(false) is { } size)
            {
                var pixels = new byte[size.Width * size.Height * 3];
                await output.ReadExactlyAsync(pixels, cancellationToken).ConfigureAwait(false);
                yield return new Frame(size.Width, size.Height, pixels);
            }

            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                throw new InvalidDataException($"ffmpeg exited with code {process.ExitCode}: {await errors.ConfigureAwait(false)}");
            }
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(true);
            }
        }
    }

    /// <summary>Reads "P6 width height 255" and returns null at the end of the stream.</summary>
    private static async Task<(int Width, int Height)?> ReadHeaderAsync(Stream stream, CancellationToken cancellationToken)
    {
        var fields = new string[4];
        var one = new byte[1];
        for (var i = 0; i < fields.Length; i++)
        {
            fields[i] = string.Empty;
            while (true)
            {
                if (await stream.ReadAsync(one, cancellationToken).ConfigureAwait(false) == 0)
                {
                    return i == 0 && fields[0].Length == 0 ? null : throw new EndOfStreamException("ffmpeg output was cut off.");
                }

                if (char.IsWhiteSpace((char)one[0]))
                {
                    break;
                }

                fields[i] += (char)one[0];
            }
        }

        return fields[0] == "P6" && fields[3] == "255"
            ? (int.Parse(fields[1], CultureInfo.InvariantCulture), int.Parse(fields[2], CultureInfo.InvariantCulture))
            : throw new InvalidDataException("Unexpected ffmpeg output.");
    }

    /// <summary>Keeps the pipe empty, but only the last few messages: damaged files can produce thousands.</summary>
    private static async Task<string> DrainAsync(StreamReader reader)
    {
        var lines = new Queue<string>();
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            lines.Enqueue(line);
            if (lines.Count > 5)
            {
                lines.Dequeue();
            }
        }

        return string.Join(" | ", lines);
    }
}
