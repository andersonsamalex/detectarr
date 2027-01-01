using System.Security.Cryptography;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Net;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Detectarr.Vision;

public sealed record ModelFiles(string Visual, string Textual);

/// <param name="Id">Identifies the model in cached scores. Change it together with the hashes.</param>
/// <param name="Views">The pictures it looks at.</param>
/// <param name="BaseUrl">The start of the address of both files.</param>
/// <param name="VisualHash">SHA-256 of the image half.</param>
/// <param name="TextualHash">SHA-256 of the text half.</param>
public sealed record ModelSource(string Id, ViewFormat Views, string BaseUrl, string VisualHash, string TextualHash);

/// <summary>Downloads the models on first use. Both are made by model/prepare.py.</summary>
public sealed class ModelStore(IApplicationPaths paths, IHttpClientFactory httpClientFactory, ILogger<ModelStore> logger)
{
    private const string Releases = "https://github.com/andersonsamalex/detectarr/releases/download/model-1/";

    /// <summary>Looks at everything.</summary>
    public static readonly ModelSource Detector = new(
        "siglip2-b-32-256-int8",
        new ViewFormat(256, [0.5f, 0.5f, 0.5f], [0.5f, 0.5f, 0.5f]),
        Releases + "siglip2-b-32-256-int8-",
        "333bda7622c2afc96d7e34063c9090a77544bfc607a2a2c3f2edcf86f70bbb5a",
        "e94ed2f0c94e3ca45c3c83f49ab249cf2dbd23cc57fe27aa4d84e62de6df8725");

    /// <summary>Many times slower and better at telling look-alikes apart.</summary>
    public static readonly ModelSource Checker = new(
        "clip-vit-l-14-int8",
        new ViewFormat(224, [0.48145466f, 0.4578275f, 0.40821073f], [0.26862954f, 0.26130258f, 0.27577711f]),
        Releases + "vit-l-14-int8-",
        "ee342b604884d5a7a98b058878ebc6d1b290c0b9ea235baad063ca55321e3cd3",
        "ab11de4349320fc6e7aa073ec28c33231d167c993a281044352678b0f9c1698a");

    public string Folder => Path.Combine(paths.DataPath, "detectarr", "models");

    /// <summary>Frees the space taken by the model of versions up to 0.5.</summary>
    public void DeleteOld()
    {
        var old = new DirectoryInfo(Path.Combine(Folder, "clip-vit-b-32"));
        if (old.Exists)
        {
            old.Delete(true);
        }
    }

    public async Task<ModelFiles> GetAsync(ModelSource model, CancellationToken cancellationToken)
    {
        var folder = Path.Combine(Folder, model.Id);
        Directory.CreateDirectory(folder);
        return new ModelFiles(
            await EnsureAsync(folder, "visual.onnx", model.BaseUrl, model.VisualHash, cancellationToken).ConfigureAwait(false),
            await EnsureAsync(folder, "textual.onnx", model.BaseUrl, model.TextualHash, cancellationToken).ConfigureAwait(false));
    }

    private async Task<string> EnsureAsync(string folder, string name, string baseUrl, string expectedHash, CancellationToken cancellationToken)
    {
        var path = Path.Combine(folder, name);
        if (File.Exists(path))
        {
            return path;
        }

        // Only a complete, verified file ever gets the final name.
        var partial = path + ".partial";
        logger.LogInformation("Detectarr: Downloading {Url}", baseUrl + name);
        try
        {
            var client = httpClientFactory.CreateClient(NamedClient.Default);
            client.Timeout = Timeout.InfiniteTimeSpan;
            using (var response = await client.GetAsync(baseUrl + name, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                await using var target = File.Create(partial);
                await response.Content.CopyToAsync(target, cancellationToken).ConfigureAwait(false);
            }

            await using (var stream = File.OpenRead(partial))
            {
                var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
                if (hash != expectedHash)
                {
                    throw new InvalidDataException($"The downloaded {name} is damaged (SHA-256 {hash}).");
                }
            }

            File.Move(partial, path, true);
            return path;
        }
        finally
        {
            File.Delete(partial);
        }
    }
}
