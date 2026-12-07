using System.Diagnostics;
using AuctionService.Application.Configuration;
using AuctionService.Application.DTOs;
using Microsoft.Extensions.Options;

namespace AuctionService.Application.Services;

/// <summary>
/// Application-service implementation backing the presigned-upload and thumbnail-generation
/// endpoints (Phase 1 Task 18). Delegates the actual object-storage interaction to
/// <see cref="IImageStorage"/> and owns only the request-validation rules described in
/// <c>Docs/Requirements.md</c> §3.1.
/// </summary>
public class AuctionImageAppService(
    IImageStorage storage,
    IOptions<ImagesOptions> imagesOptions) : IAuctionImageService
{
    // Whitelist of accepted content types for uploaded auction images (§3.1).
    private static readonly HashSet<string> AllowedContentTypes =
        new(StringComparer.OrdinalIgnoreCase) { "image/jpeg", "image/png", "image/webp" };

    public Task<(UploadUrlOutcome Outcome, UploadUrlResponse? Response)> CreateUploadUrlAsync(
        UploadUrlRequest request)
    {
        if (!AllowedContentTypes.Contains(request.ContentType))
        {
            return Task.FromResult<(UploadUrlOutcome, UploadUrlResponse?)>(
                (UploadUrlOutcome.InvalidContentType, null));
        }

        var maxBytes = (long)imagesOptions.Value.MaxSizeMB * 1024 * 1024;
        if (request.SizeBytes <= 0 || request.SizeBytes > maxBytes)
        {
            return Task.FromResult<(UploadUrlOutcome, UploadUrlResponse?)>(
                (UploadUrlOutcome.InvalidSize, null));
        }

        var presigned = storage.CreatePresignedUpload(request.ContentType, request.SizeBytes);

        var response = new UploadUrlResponse
        {
            Key = presigned.Key,
            UploadUrl = presigned.UploadUrl,
            ObjectUrl = presigned.ObjectUrl,
            ExpiresAt = presigned.ExpiresAt
        };

        return Task.FromResult<(UploadUrlOutcome, UploadUrlResponse?)>((UploadUrlOutcome.Success, response));
    }

    public async Task<(ThumbnailOutcome Outcome, ThumbnailResponse? Response)> CreateThumbnailAsync(
        string key,
        CancellationToken ct = default)
    {
        // SSRF guard: only a bare GUID (the exact format upload-url issues) is accepted.
        // Anything else — a URL, a path, a key with a prefix like "thumbs/" — is rejected
        // before the storage layer ever attempts to fetch it. Forward the canonical
        // Guid.ToString() form (not the raw input) so a wrapped/whitespace-padded GUID
        // variant that still parses can't diverge from the real object key.
        if (!Guid.TryParse(key, out var parsed))
            return (ThumbnailOutcome.InvalidKey, null);

        var result = await storage.CreateThumbnailAsync(parsed.ToString(), ct);

        return result.Status switch
        {
            ThumbnailStatus.Created =>
                // ThumbnailResult enforces a URL for Created at construction; this guard also
                // covers a `with` copy that cleared it.
                (ThumbnailOutcome.Success, new ThumbnailResponse
                {
                    ThumbnailUrl = string.IsNullOrWhiteSpace(result.Url)
                        ? throw new InvalidOperationException("Storage reported a created thumbnail without a URL.")
                        : result.Url
                }),
            ThumbnailStatus.SourceNotFound => (ThumbnailOutcome.SourceNotFound, null),
            ThumbnailStatus.InvalidImage => (ThumbnailOutcome.InvalidImage, null),
            // Fail loudly (global handler → 500) rather than silently mapping a status added
            // later (e.g. "storage unavailable") to a client-visible 4xx.
            _ => throw new UnreachableException($"Unhandled thumbnail status '{result.Status}'.")
        };
    }
}
