using System.Security.Claims;

namespace CdnVault.Samples;

/// <summary>
/// Standalone sanitized example showing how Program.cs and Minimal API endpoints
/// wire together all 5 stages from the case study:
///   Guard (default private + block-list) -> CDN (<100MB POST / >100MB presigned)
///   -> Proxy Stream (default) -> Signed URL (fixed 10m UTC) -> Audit (--storage-audit).
///
/// Replace IAssetStore / IAuditLogger / ICdnClient with your own implementations.
/// </summary>
public interface IAssetStore
{
    Task<MediaAssetSample?> FindPendingAsync(string id, CancellationToken ct);
    Task<MediaAssetSample?> FindActiveAsync(string id, CancellationToken ct);
    Task SavePendingAsync(MediaAssetSample asset, CancellationToken ct);
    Task MarkActiveAsync(string id, CancellationToken ct);
    Task SoftDeleteAsync(string id, CancellationToken ct);
    bool CanAccess(ClaimsPrincipal user, MediaAssetSample asset);
}

public interface IAuditLogger
{
    Task RecordAsync(string action, string assetId, string? actorId, CancellationToken ct);
}

public interface ICdnClient
{
    Task<(string CdnId, string AccessKey)> UploadDirectAsync(
        Stream fileStream, string fileName, string contentType, bool isPublic, CancellationToken ct);

    Task<(string CdnId, string AccessKey, string PresignedPutUrl)> CreateUploadTicketAsync(
        bool isPublic, CancellationToken ct);

    Task DeleteAsync(string cdnId, string accessKey, CancellationToken ct);
}

public static class ProgramStartupSample
{
    private const long MaxDirectUploadBytes = 100L * 1024 * 1024; // 100 MB

    /// <summary>
    /// Example Program.cs hook: run read-only storage verification and exit immediately
    /// without binding the web server port (works locally and inside a Docker console).
    /// </summary>
    public static async Task<bool> TryRunMaintenanceFlagsAsync(string[] args, IConfiguration config)
    {
        if (!args.Contains("--storage-audit", StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        var connStr = config.GetConnectionString("Default")
            ?? throw new InvalidOperationException("Database connection string is not configured.");

        await StorageAuditSample.RunAsync(connStr);
        return true; // Caller returns immediately without app.Run()
    }

    public static void MapCdnVaultEndpoints(this WebApplication app, string cdnBaseUrl)
    {
        var group = app.MapGroup("/api/files");

        // Stage 02 + 03: Direct upload (< 100 MB) -> POST through API to Edge CDN.
        group.MapPost("/upload", async (
            HttpRequest request,
            ClaimsPrincipal user,
            IAssetStore store,
            ICdnClient cdn,
            IAuditLogger audit,
            CancellationToken ct) =>
        {
            var form = await request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            if (file is null || file.Length == 0)
            {
                return Results.BadRequest(new { error = "A non-empty file is required." });
            }

            if (file.Length > MaxDirectUploadBytes)
            {
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            }

            // Default private unless explicitly requested as public (e.g. logo / news cover).
            var isPublic = bool.TryParse(form["isPublic"], out var flag) && flag;
            UploadAndProxySample.ValidateSafeUpload(file.FileName, file.ContentType);

            await using var stream = file.OpenReadStream();
            var (cdnId, accessKey) = await cdn.UploadDirectAsync(
                stream, file.FileName, file.ContentType, isPublic, ct);

            var asset = new MediaAssetSample
            {
                CdnId = cdnId,           // backend-only ([JsonIgnore])
                CdnAccessKey = accessKey,// backend-only ([JsonIgnore])
                IsPublic = isPublic,
                MimeType = file.ContentType
            };

            await store.SavePendingAsync(asset, ct);
            await store.MarkActiveAsync(asset.Id, ct);
            await audit.RecordAsync("CDN_MEDIA_UPLOAD", asset.Id, user.Identity?.Name, ct);

            // Return ONLY the internal pointer id (never CdnId or CdnAccessKey).
            return Results.Ok(new { id = asset.Id, pointer = $"cdn:{asset.Id}", isPublic });
        }).RequireAuthorization();

        // Stage 03 (Large > 100 MB, Step A): Issue presigned PUT URL so the browser uploads straight to CDN.
        group.MapPost("/upload-ticket", async (
            UploadTicketRequest body,
            ClaimsPrincipal user,
            IAssetStore store,
            ICdnClient cdn,
            IAuditLogger audit,
            CancellationToken ct) =>
        {
            UploadAndProxySample.ValidateSafeUpload(body.FileName, body.ContentType);

            var isPublic = body.IsPublic ?? false; // default private
            var (cdnId, accessKey, presignedUrl) = await cdn.CreateUploadTicketAsync(isPublic, ct);

            var asset = new MediaAssetSample
            {
                CdnId = cdnId,
                CdnAccessKey = accessKey,
                IsPublic = isPublic,
                MimeType = body.ContentType
            };

            await store.SavePendingAsync(asset, ct);
            await audit.RecordAsync("CDN_MEDIA_TICKET", asset.Id, user.Identity?.Name, ct);

            return Results.Ok(new { id = asset.Id, presignedUrl });
        }).RequireAuthorization();

        // Stage 03 (Large > 100 MB, Step B): Confirm upload completed after browser PUT.
        group.MapPost("/{id}/complete", async (
            string id,
            ClaimsPrincipal user,
            IAssetStore store,
            CancellationToken ct) =>
        {
            var asset = await store.FindPendingAsync(id, ct);
            if (asset is null)
            {
                return Results.NotFound();
            }

            if (!store.CanAccess(user, asset))
            {
                return Results.Forbid();
            }

            await store.MarkActiveAsync(id, ct);
            return Results.Ok(new { id, pointer = $"cdn:{id}" });
        }).RequireAuthorization();

        // Stage 04 (default: Proxy Stream) & Stage 05 (?mode=url: fixed 10-min Signed URL).
        group.MapGet("/{id}", async (
            string id,
            string? mode,
            ClaimsPrincipal user,
            HttpClient httpClient,
            HttpContext httpContext,
            IAssetStore store,
            IAuditLogger audit,
            CancellationToken ct) =>
        {
            var asset = await store.FindActiveAsync(id, ct);
            if (asset is null)
            {
                return Results.NotFound();
            }

            if (asset.IsPublic)
            {
                var publicUrl = HmacSignedUrlSample.BuildPrivateSignedUrl(
                    cdnBaseUrl, asset.CdnId, string.Empty, isPublic: true);
                return Results.Redirect(publicUrl);
            }

            if (!store.CanAccess(user, asset))
            {
                return Results.Forbid();
            }

            if (string.Equals(mode, "url", StringComparison.OrdinalIgnoreCase))
            {
                // Ignore any external ?ttl=... input: always enforce fixed 10-min UTC TTL server-side.
                var signedUrl = HmacSignedUrlSample.BuildPrivateSignedUrl(
                    cdnBaseUrl,
                    asset.CdnId,
                    asset.CdnAccessKey,
                    isPublic: false,
                    ttlSeconds: HmacSignedUrlSample.DefaultSignedUrlTtlSeconds);

                await audit.RecordAsync("CDN_MEDIA_SIGNED_URL", asset.Id, user.Identity?.Name, ct);
                return Results.Ok(new { url = signedUrl, expiresInSeconds = HmacSignedUrlSample.DefaultSignedUrlTtlSeconds });
            }

            // Default: authenticated HTTP streaming proxy (hides CDN URL, supports instant revocation).
            await audit.RecordAsync("CDN_MEDIA_READ", asset.Id, user.Identity?.Name, ct);
            return await UploadAndProxySample.StreamPrivateAssetAsync(
                httpClient, httpContext, cdnBaseUrl, asset, ct);
        }).RequireAuthorization();

        // Soft-delete in DB and delete on CDN using backend-only accessKey.
        group.MapDelete("/{id}", async (
            string id,
            ClaimsPrincipal user,
            IAssetStore store,
            ICdnClient cdn,
            IAuditLogger audit,
            CancellationToken ct) =>
        {
            var asset = await store.FindActiveAsync(id, ct);
            if (asset is null)
            {
                return Results.NotFound();
            }

            if (!store.CanAccess(user, asset))
            {
                return Results.Forbid();
            }

            await cdn.DeleteAsync(asset.CdnId, asset.CdnAccessKey, ct);
            await store.SoftDeleteAsync(id, ct);
            await audit.RecordAsync("CDN_MEDIA_DELETE", asset.Id, user.Identity?.Name, ct);
            return Results.NoContent();
        }).RequireAuthorization();
    }
}

public sealed record UploadTicketRequest(string FileName, string ContentType, bool? IsPublic);
