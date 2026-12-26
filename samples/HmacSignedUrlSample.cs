using System.Security.Cryptography;
using System.Text;

namespace CdnVault.Samples;

/// <summary>
/// Standalone sanitized example showing how to issue fixed 10-minute UTC
/// HMAC-SHA256 signed URLs for private CDN assets without exposing CdnAccessKey.
/// </summary>
public static class HmacSignedUrlSample
{
    public const int DefaultSignedUrlTtlSeconds = 600; // 10 minutes (fixed server-side)

    public static string BuildPrivateSignedUrl(
        string cdnBaseUrl,
        string cdnId,
        string cdnAccessKey,
        bool isPublic,
        int ttlSeconds = DefaultSignedUrlTtlSeconds)
    {
        if (isPublic)
        {
            // Public assets do not use access keys or signatures.
            return $"{cdnBaseUrl.TrimEnd('/')}/media/{Uri.EscapeDataString(cdnId)}";
        }

        if (string.IsNullOrWhiteSpace(cdnAccessKey))
        {
            throw new InvalidOperationException("Private asset is missing its backend-only access key.");
        }

        var expiresUnix = DateTimeOffset.UtcNow
            .AddSeconds(ttlSeconds)
            .ToUnixTimeSeconds();

        // Canonical payload verified by the Edge CDN (returns 403 if tampered or expired).
        var payload = $"id={cdnId}&expires={expiresUnix}";
        var signature = ComputeHmacSha256Hex(payload, cdnAccessKey);

        return $"{cdnBaseUrl.TrimEnd('/')}/media/{Uri.EscapeDataString(cdnId)}?expires={expiresUnix}&sig={signature}";
    }

    public static string ComputeHmacSha256Hex(string payload, string secretKey)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secretKey));
        var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexStringLower(hash);
    }
}
