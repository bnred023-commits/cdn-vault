using System.Text.Json.Serialization;

namespace CdnVault.Samples;

/// <summary>
/// Standalone sanitized example showing:
/// 1) Keeping CdnId and CdnAccessKey out of API JSON responses with [JsonIgnore].
/// 2) Blocking dangerous extensions/MIME types before uploading to CDN.
/// 3) Streaming private files with ResponseHeadersRead + RegisterForDispose.
/// </summary>
public sealed class MediaAssetSample
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N"); // internal pointer: cdn:{Id}

    [JsonIgnore]
    public string CdnId { get; set; } = string.Empty;

    [JsonIgnore]
    public string CdnAccessKey { get; set; } = string.Empty;

    public bool IsPublic { get; set; } = false; // default private
    public string MimeType { get; set; } = "application/octet-stream";
}

public static class UploadAndProxySample
{
    private static readonly HashSet<string> BlockedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".bat", ".sh", ".php", ".js", ".html", ".htm", ".svg"
    };

    private static readonly HashSet<string> BlockedMimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "text/html", "image/svg+xml", "application/javascript", "text/javascript"
    };

    public static void ValidateSafeUpload(string fileName, string contentType)
    {
        var ext = Path.GetExtension(fileName);
        if (BlockedExtensions.Contains(ext) || BlockedMimeTypes.Contains(contentType))
        {
            throw new InvalidOperationException($"Blocked potentially unsafe file type: {ext} ({contentType}).");
        }
    }

    public static async Task<IResult> StreamPrivateAssetAsync(
        HttpClient httpClient,
        HttpContext httpContext,
        string cdnBaseUrl,
        MediaAssetSample asset,
        CancellationToken ct)
    {
        // Short 60-second internal link: never returned to the browser.
        var internalUrl = HmacSignedUrlSample.BuildPrivateSignedUrl(
            cdnBaseUrl,
            asset.CdnId,
            asset.CdnAccessKey,
            asset.IsPublic,
            ttlSeconds: 60);

        // ResponseHeadersRead avoids buffering the entire file into API RAM.
        var response = await httpClient.GetAsync(
            internalUrl,
            HttpCompletionOption.ResponseHeadersRead,
            ct);

        if (!response.IsSuccessStatusCode)
        {
            response.Dispose();
            return Results.StatusCode(StatusCodes.Status502BadGateway);
        }

        // Ensure the upstream HttpResponseMessage is disposed once streaming completes.
        httpContext.Response.RegisterForDispose(response);

        var stream = await response.Content.ReadAsStreamAsync(ct);
        return Results.Stream(stream, asset.MimeType);
    }
}
