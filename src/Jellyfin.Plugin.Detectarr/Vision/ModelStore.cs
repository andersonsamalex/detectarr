using System.Security.Cryptography;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Net;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Detectarr.Vision;

public sealed record ModelFiles(string Visual, string Textual);

/// <param name="Id">Identifies the model in cached scores. Change it together with the hashes.</param>
/// <param name="BaseUrl">The start of the address of both files.</param>
/// <param name="VisualHash">SHA-256 of the image half.</param>
/// <param name="TextualHash">SHA-256 of the text half.</param>
public sealed record ModelSource(string Id, string BaseUrl, string VisualHash, string TextualHash);

/// <summary>Downloads the CLIP models on first use.</summary>
public sealed class ModelStore(IApplicationPaths paths, IHttpClientFactory httpClientFactory, ILogger<ModelStore> logger)
{
    /// <summary>Looks at everything.</summary>
    public static readonly ModelSource Detector = new(
        "clip-vit-b-32",
        "https://clip-as-service.s3.us-east-2.amazonaws.com/models/onnx/ViT-B-32/",
        "78e896b2c7301d01eda84e280d7c7297299aa6f8bacc0f5f8fe5bd60d42d8aae",
        "55c85d8cbb096023781c1d13c557eb95d26034c111bd001b7360fdb7399eec68");

    /// <summary>Many times slower and far more accurate. Made by model/prepare.py.</summary>
    public static readonly ModelSource Checker = new(
        "clip-vit-l-14-int8",
        "https://github.com/andersonsamalex/detectarr/releases/download/model-1/vit-l-14-int8-",
        "ee342b604884d5a7a98b058878ebc6d1b290c0b9ea235baad063ca55321e3cd3",
        "ab11de4349320fc6e7aa073ec28c33231d167c993a281044352678b0f9c1698a");

    public string Folder => Path.Combine(paths.DataPath, "detectarr", "models");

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
