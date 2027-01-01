using System.Security.Cryptography;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Net;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Detectarr.Vision;

public sealed record ModelFiles(string Visual, string Textual);

/// <summary>Downloads the CLIP model on first use.</summary>
public sealed class ModelStore(IApplicationPaths paths, IHttpClientFactory httpClientFactory, ILogger<ModelStore> logger)
{
    /// <summary>Identifies the model in cached scores. Change it together with the hashes.</summary>
    public const string ModelId = "clip-vit-b-32";

    private const string BaseUrl = "https://clip-as-service.s3.us-east-2.amazonaws.com/models/onnx/ViT-B-32/";
    private const string VisualHash = "78e896b2c7301d01eda84e280d7c7297299aa6f8bacc0f5f8fe5bd60d42d8aae";
    private const string TextualHash = "55c85d8cbb096023781c1d13c557eb95d26034c111bd001b7360fdb7399eec68";

    public string Folder => Path.Combine(paths.DataPath, "detectarr", "models");

    public async Task<ModelFiles> GetAsync(CancellationToken cancellationToken)
    {
        var folder = Path.Combine(Folder, ModelId);
        Directory.CreateDirectory(folder);
        return new ModelFiles(
            await EnsureAsync(folder, "visual.onnx", VisualHash, cancellationToken).ConfigureAwait(false),
            await EnsureAsync(folder, "textual.onnx", TextualHash, cancellationToken).ConfigureAwait(false));
    }

    private async Task<string> EnsureAsync(string folder, string name, string expectedHash, CancellationToken cancellationToken)
    {
        var path = Path.Combine(folder, name);
        if (File.Exists(path))
        {
            return path;
        }

        // Only a complete, verified file ever gets the final name.
        var partial = path + ".partial";
        logger.LogInformation("Detectarr: Downloading {Url}", BaseUrl + name);
        try
        {
            var client = httpClientFactory.CreateClient(NamedClient.Default);
            client.Timeout = Timeout.InfiniteTimeSpan;
            using (var response = await client.GetAsync(BaseUrl + name, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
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
