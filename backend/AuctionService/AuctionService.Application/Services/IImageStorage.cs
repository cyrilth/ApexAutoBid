namespace AuctionService.Application.Services;

/// <summary>
/// Result of a presigned-upload request: the server-generated key, the short-lived
/// signed PUT URL the client uploads directly to, the final public object URL, and
/// the URL's expiry timestamp (UTC).
/// </summary>
public record PresignedUpload(string Key, string UploadUrl, string ObjectUrl, DateTime ExpiresAt);

/// <summary>Outcome category of a thumbnail-generation attempt.</summary>
public enum ThumbnailStatus
{
    /// <summary>Thumbnail generated and uploaded; <see cref="ThumbnailResult.Url"/> is set.</summary>
    Created,

    /// <summary>The source object does not exist in the bucket.</summary>
    SourceNotFound,

    /// <summary>The source object exists but is not a usable image (corrupt, unsupported format, or over the decode limits).</summary>
    InvalidImage
}

/// <summary>Result of <see cref="IImageStorage.CreateThumbnailAsync"/>; <see cref="Url"/> is non-null only when <see cref="Status"/> is <see cref="ThumbnailStatus.Created"/>.</summary>
public record ThumbnailResult(ThumbnailStatus Status, string? Url = null)
{
    // Enforced at construction: Created always carries a non-blank URL, and no other status
    // carries one. Prefer the factory methods below.
    public string? Url { get; init; } = Status == ThumbnailStatus.Created
        ? (string.IsNullOrWhiteSpace(Url)
            ? throw new ArgumentException("A Created thumbnail result requires a URL.", nameof(Url))
            : Url)
        : (Url is null
            ? null
            : throw new ArgumentException($"A {Status} thumbnail result must not carry a URL.", nameof(Url)));

    public static ThumbnailResult Created(string url) => new(ThumbnailStatus.Created, url);
    public static ThumbnailResult SourceNotFound() => new(ThumbnailStatus.SourceNotFound);
    public static ThumbnailResult InvalidImage() => new(ThumbnailStatus.InvalidImage);
}

/// <summary>
/// Abstraction over the S3-compatible object store (MinIO in dev/self-hosted; any
/// S3-compatible provider in production — see <c>Docs/Requirements.md</c> §8.4). Kept in
/// the Application layer so the image app service and controllers depend only on this
/// interface, never on <c>AWSSDK.S3</c> or any other Infrastructure-layer package.
/// </summary>
public interface IImageStorage
{
    /// <summary>
    /// Generates a server-side GUID key and a 5-minute presigned PUT URL (Content-Type and
    /// Content-Length signed), plus the final public object URL.
    /// </summary>
    PresignedUpload CreatePresignedUpload(string contentType, long sizeBytes);

    /// <summary>
    /// Downloads the original object (anonymous read), resizes it to a WebP thumbnail
    /// fitting within 400x1200 (never upscaled), uploads it to <c>thumbs/{key}.webp</c>, and returns its public URL.
    /// Returns <see cref="ThumbnailStatus.SourceNotFound"/> if the source object is missing and
    /// <see cref="ThumbnailStatus.InvalidImage"/> if it exists but cannot be used as an image.
    /// </summary>
    Task<ThumbnailResult> CreateThumbnailAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>
    /// HEADs the public object URL and returns its <c>Content-Length</c>, or <see langword="null"/>
    /// if the object is missing or the length is unknown.
    /// </summary>
    Task<long?> TryGetObjectSizeAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes an object from the bucket. Reserved for object-lifecycle cleanup (e.g. removing an
    /// auction's images when the auction is deleted — a later enhancement); deliberately NOT called
    /// to remove client-referenced objects that fail create/update size validation, since the
    /// caller's ownership of a referenced key can't be proven (see <c>Docs/Requirements.md</c> §3.1).
    /// </summary>
    Task DeleteAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>Builds the public URL for an object key: <c>{PublicBaseUrl}/{Bucket}/{key}</c>.</summary>
    string BuildObjectUrl(string key);
}
