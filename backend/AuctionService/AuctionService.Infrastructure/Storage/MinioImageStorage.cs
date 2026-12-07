using System.Net;
using AuctionService.Application.Configuration;
using AuctionService.Application.Services;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SkiaSharp;

namespace AuctionService.Infrastructure.Storage;

/// <summary>
/// <see cref="IImageStorage"/> implementation backed by MinIO (or any S3-compatible provider
/// in production) via <c>AWSSDK.S3</c> for writes/presigning and a plain <see cref="HttpClient"/>
/// for reads. Reads (thumbnail download, HEAD size checks) deliberately bypass the S3 SDK and go
/// through the bucket's anonymous read policy over plain HTTP — the Auction Service's dedicated
/// MinIO key only has <c>PutObject</c>/<c>DeleteObject</c> rights on <c>auction-images/*</c>
/// (see <c>docker/minio/auction-svc-policy.json</c> and <c>Docs/Requirements.md</c> §3.1/§8.4).
/// </summary>
public class MinioImageStorage(
    IAmazonS3 s3,
    HttpClient http,
    IOptions<ImagesOptions> imagesOptions,
    IOptions<MinioOptions> minioOptions,
    ILogger<MinioImageStorage> logger) : IImageStorage
{
    // Thumbnails fit inside ThumbnailMaxWidth x ThumbnailMaxHeight, preserving aspect ratio and
    // never upscaling. The height cap (3:1) keeps very tall/narrow sources (e.g. 1x16384) from
    // producing a huge output bitmap that only the width bound would allow.
    private const int ThumbnailMaxWidth = 400;
    private const int ThumbnailMaxHeight = 1200;
    private const string ThumbnailContentType = "image/webp";

    // Restricts decoding to the same content types accepted at upload time (§3.1) — the
    // codec's sniffed format is checked against this set before any pixels are decoded.
    private static readonly HashSet<SKEncodedImageFormat> SupportedFormats =
    [
        SKEncodedImageFormat.Jpeg,
        SKEncodedImageFormat.Png,
        SKEncodedImageFormat.Webp
    ];

    // Matches the previous ImageSharp default WebP encoder (lossy, quality 75).
    private const int ThumbnailWebpQuality = 75;

    // Decompression-bomb guard. The upload limit caps bytes, not pixels: a tiny, highly
    // compressed PNG can declare e.g. 30000x30000 and expand to GBs once decoded. The header's
    // dimensions are checked before any pixels are decoded. 40 MP (~160 MB as RGBA) covers
    // full-resolution photos from current cameras and phones (a 24 MP DSLR is ~6000x4000).
    private const int MaxSourceDimension = 16_384;
    private const long MaxSourcePixels = 40_000_000;

    /// <summary>
    /// Largest size with the source's aspect ratio that fits inside maxWidth x maxHeight,
    /// never larger than the source itself (no upscaling). Each side is at least 1px.
    /// </summary>
    private static (int Width, int Height) FitWithin(int width, int height, int maxWidth, int maxHeight)
    {
        var scale = Math.Min(1.0, Math.Min((double)maxWidth / width, (double)maxHeight / height));
        return (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }

    public PresignedUpload CreatePresignedUpload(string contentType, long sizeBytes)
    {
        var key = Guid.NewGuid().ToString();
        var expires = DateTime.UtcNow.AddMinutes(5);

        var request = new GetPreSignedUrlRequest
        {
            BucketName = imagesOptions.Value.Bucket,
            Key = key,
            Verb = HttpVerb.PUT,
            Expires = expires,
            ContentType = contentType
        };

        // Signs Content-Length into the presigned URL so a client that uploads a
        // different-sized file than declared has the PUT rejected by the object store
        // (defense in depth alongside the declared-size check — see §3.1).
        request.Headers.ContentLength = sizeBytes;

        // GetPreSignedURL always renders an https:// URL regardless of the configured
        // ServiceUrl scheme. Dev MinIO speaks plain HTTP, so the scheme must be set
        // explicitly from MinioOptions.ServiceUrl or the client's PUT can't connect.
        request.Protocol = minioOptions.Value.ServiceUrl.StartsWith("https", StringComparison.OrdinalIgnoreCase)
            ? Amazon.S3.Protocol.HTTPS
            : Amazon.S3.Protocol.HTTP;

        var uploadUrl = s3.GetPreSignedURL(request);

        logger.LogInformation(
            "Issued presigned upload URL for object key {Key} against {ServiceUrl}, expiring {ExpiresAt}",
            key, minioOptions.Value.ServiceUrl, expires);

        return new PresignedUpload(key, uploadUrl, BuildObjectUrl(key), expires);
    }

    public async Task<ThumbnailResult> CreateThumbnailAsync(string key, CancellationToken cancellationToken = default)
    {
        var sourceUrl = BuildObjectUrl(key);
        using var response = await http.GetAsync(sourceUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

        // Only "the object isn't there" is SourceNotFound (404 to the client). 403 counts too:
        // S3-compatible stores answer 403 AccessDenied instead of 404 for a missing key when
        // anonymous users have GetObject but not ListBucket — a valid production bucket policy.
        // Anything else (5xx, gateway/transient errors) is a real failure: throw, so the global
        // handler returns 500 instead of misreporting an outage as a missing image.
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
        {
            logger.LogWarning("Thumbnail source object {Key} not found (status {StatusCode})",
                key, response.StatusCode);
            return ThumbnailResult.SourceNotFound();
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"Fetching thumbnail source object failed with status {(int)response.StatusCode}.",
                inner: null, statusCode: response.StatusCode);
        }

        await using var thumbnailStream = new MemoryStream();

        try
        {
            await using var sourceStream = await response.Content.ReadAsStreamAsync(cancellationToken);
            await using var sourceBuffer = new MemoryStream();
            await sourceStream.CopyToAsync(sourceBuffer, cancellationToken);
            sourceBuffer.Position = 0;

            using var codec = SKCodec.Create(sourceBuffer, out var codecResult);
            if (codec is null || !SupportedFormats.Contains(codec.EncodedFormat))
            {
                // Malformed or unsupported source object — reject gracefully rather than 500.
                // The caller (AuctionImageAppService) maps InvalidImage to ThumbnailOutcome.InvalidImage (HTTP 422).
                logger.LogWarning(
                    "Thumbnail source object {Key} could not be decoded as a supported image format (codec result {CodecResult}, format {EncodedFormat})",
                    key, codecResult, codec?.EncodedFormat);
                return ThumbnailResult.InvalidImage();
            }

            var (sourceWidth, sourceHeight) = (codec.Info.Width, codec.Info.Height);
            if (sourceWidth <= 0 || sourceHeight <= 0
                || sourceWidth > MaxSourceDimension || sourceHeight > MaxSourceDimension
                || (long)sourceWidth * sourceHeight > MaxSourcePixels)
            {
                logger.LogWarning(
                    "Thumbnail source object {Key} rejected: dimensions {Width}x{Height} exceed the decode limit",
                    key, sourceWidth, sourceHeight);
                return ThumbnailResult.InvalidImage();
            }

            using var source = SKBitmap.Decode(codec);
            if (source is null || source.Width <= 0 || source.Height <= 0)
            {
                logger.LogWarning("Thumbnail source object {Key} could not be decoded as a supported image format", key);
                return ThumbnailResult.InvalidImage();
            }

            var (width, height) = FitWithin(source.Width, source.Height, ThumbnailMaxWidth, ThumbnailMaxHeight);
            var targetInfo = source.Info.WithSize(width, height);
            using var resized = source.Resize(targetInfo,
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
            if (resized is null)
            {
                logger.LogWarning("Thumbnail source object {Key} could not be resized", key);
                return ThumbnailResult.InvalidImage();
            }

            var options = new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossy, ThumbnailWebpQuality);
            using var pixmap = resized.PeekPixels();
            using var encoded = pixmap.Encode(options);
            if (encoded is null)
            {
                logger.LogWarning("Thumbnail for source object {Key} could not be encoded as WebP", key);
                return ThumbnailResult.InvalidImage();
            }

            encoded.SaveTo(thumbnailStream);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException)
        {
            logger.LogWarning(ex,
                "Thumbnail source object {Key} could not be decoded as a supported image format", key);
            return ThumbnailResult.InvalidImage();
        }

        thumbnailStream.Position = 0;

        var thumbnailKey = $"thumbs/{key}.webp";

        await s3.PutObjectAsync(new PutObjectRequest
        {
            BucketName = imagesOptions.Value.Bucket,
            Key = thumbnailKey,
            InputStream = thumbnailStream,
            ContentType = ThumbnailContentType,
            AutoCloseStream = false
        }, cancellationToken);

        logger.LogInformation("Generated thumbnail {ThumbnailKey} from source object {Key}", thumbnailKey, key);

        return ThumbnailResult.Created(BuildObjectUrl(thumbnailKey));
    }

    public async Task<long?> TryGetObjectSizeAsync(string key, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Head, BuildObjectUrl(key));
        using var response = await http.SendAsync(request, cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning("HEAD check for object {Key} failed with status {StatusCode}",
                key, response.StatusCode);
            return null;
        }

        return response.Content.Headers.ContentLength;
    }

    public async Task DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        await s3.DeleteObjectAsync(imagesOptions.Value.Bucket, key, cancellationToken);

        logger.LogInformation("Deleted object {Key} from bucket {Bucket}", key, imagesOptions.Value.Bucket);
    }

    public string BuildObjectUrl(string key) =>
        $"{imagesOptions.Value.PublicBaseUrl.TrimEnd('/')}/{imagesOptions.Value.Bucket}/{key}";
}
