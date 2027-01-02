using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace Jellyfin.Plugin.Detectarr.Vision;

public enum FrameSkipping
{
    None,

    /// <summary>Skips frames that no other frame is based on. Somewhat faster; the frame before is repeated.</summary>
    Unreferenced,

    /// <summary>Decodes key frames only, which is many times faster. Each is repeated until the next one.</summary>
    KeyFramesOnly
}

public sealed record Frame(int Width, int Height, byte[] Rgb);

/// <summary>Decodes a video to evenly spaced small frames with ffmpeg.</summary>
public static class FrameReader
{
    /// <summary>Yields the samples of the video or range in order.</summary>
    /// <param name="request">What to read and how.</param>
    /// <param name="range">The samples to read.</param>
    /// <param name="skipping">Which frames need not be decoded.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public static async IAsyncEnumerable<Frame> ReadAsync(
        ScanRequest request,
        SampleRange range,
        FrameSkipping skipping,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var shortSide = FrameTiler.ShortSide(request.Views, request.Detail);

        // Scaling by the display aspect ratio undoes anamorphic pixels.
        // round=up takes what is on screen at the sample time, not the nearest frame after it.
        // start_time=0 keeps sample times aligned when the video stream starts late.
        var filter = string.Create(
            CultureInfo.InvariantCulture,
            $"fps={request.SamplesPerSecond / range.Every}:start_time=0:round=up,scale=w='if(gte(dar,1),2*trunc({shortSide}*dar/2),{shortSide})':h='if(gte(dar,1),{shortSide},2*trunc({shortSide}/dar/2))':flags=bicubic,setsar=1,format=rgb24");

        var info = new ProcessStartInfo(request.FfmpegPath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        string[] start = range.Start == 0
            ? []
            : skipping == FrameSkipping.KeyFramesOnly

                // Start with the key frame that is on screen at that time, not with the one after it.
                ? ["-noaccurate_seek", "-ss", Seconds(range.Start)]
                : ["-ss", Seconds(range.Start)];
        string[] length = range.End is { } end ? ["-t", Seconds(end - range.Start)] : [];

        // Stops decoding at the last picture that is needed, not at the end of the range.
        string[] count = range.End is { } stop ? ["-frames:v", ((stop - range.Start + range.Every - 1) / range.Every).ToString(CultureInfo.InvariantCulture)] : [];
        string[] skipped = skipping switch
        {
            FrameSkipping.KeyFramesOnly => ["-skip_frame", "nokey"],
            FrameSkipping.Unreferenced => ["-skip_frame", "noref"],
            _ => []
        };
        string[] arguments =
        [
            "-v", "error", "-nostdin", "-filter_threads", "1", "-threads", request.Threads.ToString(CultureInfo.InvariantCulture),
            .. skipped, .. start, .. length,
            "-i", "file:" + request.VideoPath,
            "-map", "0:V:0", "-an", "-sn", "-dn", "-vf", filter, .. count,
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

        string Seconds(int samples) => (samples / request.SamplesPerSecond).ToString("0.######", CultureInfo.InvariantCulture);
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
