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
    public async Task<string> ReadAsync(Video video, IReadOnlyList<MediaStream> streams, MediaStream subtitle, CancellationToken cancellationToken)
    {
        if (subtitle.IsExternal)
        {
            // Jellyfin detects the character set and converts the format.
            var id = video.Id.ToString("N", CultureInfo.InvariantCulture);
            await using var stream = await subtitleEncoder.GetSubtitles(video, id, subtitle.Index, "ass", 0, 0, true, cancellationToken).ConfigureAwait(false);
            using var reader = new StreamReader(stream);
            return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        }

        // Not through Jellyfin: it caches embedded subtitles by stream index, and publishing our
        // tracks shifts those. The position among the embedded subtitles is stable.
        var position = streams.Where(s => s.Type == MediaStreamType.Subtitle && !s.IsExternal).OrderBy(s => s.Index).ToList().IndexOf(subtitle);
        var file = new FileInfo(video.Path);
        var source = string.Create(CultureInfo.InvariantCulture, $"{file.Length}|{file.LastWriteTimeUtc.Ticks}|{position}");
        var cached = await cache.LoadAsync<CachedDialogue>(video.Id, cancellationToken).ConfigureAwait(false);
        if (cached?.Source == source)
        {
            return cached.Script;
        }

        var script = await ExtractAsync(video.Path, position, subtitle.Codec, cancellationToken).ConfigureAwait(false);
        await cache.SaveAsync(video.Id, new CachedDialogue(source, script), cancellationToken).ConfigureAwait(false);
        return script;
    }

    private async Task<string> ExtractAsync(string videoPath, int position, string codec, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo(mediaEncoder.EncoderPath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        string[] arguments =
        [
            "-v", "error", "-nostdin", "-i", "file:" + videoPath,
            "-map", string.Create(CultureInfo.InvariantCulture, $"0:s:{position}"),
            "-c:s", codec is "ass" or "ssa" ? "copy" : "ass", "-f", "ass", "-"
        ];
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        using var process = Process.Start(info) ?? throw new InvalidOperationException("ffmpeg did not start.");
        try
        {
            var errors = process.StandardError.ReadToEndAsync(cancellationToken);
            var script = await process.StandardOutput.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            return process.ExitCode == 0
                ? script
                : throw new InvalidDataException($"The subtitle could not be extracted: {await errors.ConfigureAwait(false)}");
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
