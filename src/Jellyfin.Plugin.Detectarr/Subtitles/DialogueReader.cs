using System.Diagnostics;
using System.Globalization;
using System.Text;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.Detectarr.Subtitles;

/// <summary>An extracted embedded subtitle. Extraction has to read the whole video, so it is done only once.</summary>
public sealed record CachedDialogue(string Source, string Script);

/// <summary>Reads a subtitle of a video as an ASS script.</summary>
public sealed class DialogueReader(IMediaEncoder mediaEncoder, ISubtitleEncoder subtitleEncoder, ItemCache cache)
{
    /// <param name="video">The video.</param>
    /// <param name="streams">All of its streams.</param>
    /// <param name="subtitle">The stream to read.</param>
    /// <param name="aspectRatio">The aspect ratio of the video, to place picture-based subtitles.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task<string> ReadAsync(Video video, IReadOnlyList<MediaStream> streams, MediaStream subtitle, double aspectRatio, CancellationToken cancellationToken)
    {
        var isPgs = DialogueSelector.IsPgs(subtitle);
        if (subtitle.IsExternal && !isPgs)
        {
            // Jellyfin detects the character set and converts the format.
            var id = video.Id.ToString("N", CultureInfo.InvariantCulture);
            await using var stream = await subtitleEncoder.GetSubtitles(video, id, subtitle.Index, "ass", 0, 0, true, cancellationToken).ConfigureAwait(false);
            using var reader = new StreamReader(stream);
            return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        }

        // Not through Jellyfin: it caches embedded subtitles by stream index, and publishing our
        // tracks shifts those. The position among the embedded subtitles is stable.
        var position = subtitle.IsExternal
            ? 0
            : streams.Where(s => s.Type == MediaStreamType.Subtitle && !s.IsExternal).OrderBy(s => s.Index).ToList().IndexOf(subtitle);
        var file = new FileInfo(subtitle.IsExternal ? subtitle.Path : video.Path);
        var source = string.Create(CultureInfo.InvariantCulture, $"{file.Length}|{file.LastWriteTimeUtc.Ticks}|{position}{(isPgs ? "|traced" : string.Empty)}");
        var cached = await cache.LoadAsync<CachedDialogue>(video.Id, cancellationToken).ConfigureAwait(false);
        if (cached?.Source == source)
        {
            return cached.Script;
        }

        string script;
        if (isPgs && subtitle.IsExternal)
        {
            // Not through ffmpeg, which would move the first subtitle to the start.
            await using var sup = file.OpenRead();
            await using var buffered = new BufferedStream(sup, 1 << 16);
            script = PgsConverter.Convert(buffered, aspectRatio);
        }
        else if (isPgs)
        {
            using var sup = new MemoryStream();
            await ExtractAsync(file.FullName, position, "copy", "sup", (output, token) => output.CopyToAsync(sup, token), cancellationToken).ConfigureAwait(false);
            sup.Position = 0;
            script = PgsConverter.Convert(sup, aspectRatio);
        }
        else
        {
            script = string.Empty;
            await ExtractAsync(
                file.FullName,
                position,
                subtitle.Codec is "ass" or "ssa" ? "copy" : "ass",
                "ass",
                async (output, token) =>
                {
                    using var reader = new StreamReader(output, Encoding.UTF8);
                    script = await reader.ReadToEndAsync(token).ConfigureAwait(false);
                },
                cancellationToken).ConfigureAwait(false);
        }

        await cache.SaveAsync(video.Id, new CachedDialogue(source, script), cancellationToken).ConfigureAwait(false);
        return script;
    }

    private async Task ExtractAsync(string path, int position, string codec, string format, Func<Stream, CancellationToken, Task> read, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo(mediaEncoder.EncoderPath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        string[] arguments =
        [
            "-v", "error", "-nostdin", "-i", "file:" + path,
            "-map", string.Create(CultureInfo.InvariantCulture, $"0:s:{position}"),
            "-c:s", codec, "-f", format, "-"
        ];
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        using var process = Process.Start(info) ?? throw new InvalidOperationException("ffmpeg did not start.");
        try
        {
            var errors = process.StandardError.ReadToEndAsync(cancellationToken);
            await read(process.StandardOutput.BaseStream, cancellationToken).ConfigureAwait(false);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                throw new InvalidDataException($"The subtitle could not be extracted: {await errors.ConfigureAwait(false)}");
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
}
