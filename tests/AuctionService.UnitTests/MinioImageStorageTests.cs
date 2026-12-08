using Amazon.S3;
using Amazon.S3.Model;
using AuctionService.Application.Configuration;
using AuctionService.Application.Services;
using AuctionService.Infrastructure.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using SkiaSharp;
using Xunit;

namespace AuctionService.UnitTests;

/// <summary>
/// Unit tests for <see cref="MinioImageStorage.CreatePresignedUpload"/> (Phase 1 Task 18.3).
/// Only the presign path is exercised — it never touches the network, so a plain
/// <see cref="HttpClient"/> (used only by the read paths — thumbnail download and HEAD size
/// checks) is safe to construct directly without any stubbing.
/// </summary>
public class MinioImageStorageTests
{
    private static MinioImageStorage BuildSut(IAmazonS3 s3, HttpClient? http = null) => new(
        s3,
        http ?? new HttpClient(),
        Options.Create(new ImagesOptions
        {
            PublicBaseUrl = "http://localhost:9000",
            Bucket = "auction-images",
            MaxSizeMB = 5,
            MaxPerAuction = 10
        }),
        Options.Create(new MinioOptions
        {
            ServiceUrl = "http://localhost:9000",
            AccessKey = "k",
            SecretKey = "s",
            Region = "us-east-1"
        }),
        NullLogger<MinioImageStorage>.Instance);

    [Fact]
    public void CreatePresignedUpload_ReturnsGuidKeyAndFutureExpiryAndObjectUrl()
    {
        var s3 = Substitute.For<IAmazonS3>();
        s3.GetPreSignedURL(Arg.Any<GetPreSignedUrlRequest>()).Returns("http://minio/presigned");
        var sut = BuildSut(s3);

        var result = sut.CreatePresignedUpload("image/jpeg", 1_000);

        Assert.True(Guid.TryParse(result.Key, out _));
        Assert.True(result.ExpiresAt > DateTime.UtcNow);
        Assert.Equal("http://localhost:9000/auction-images/" + result.Key, result.ObjectUrl);
    }

    // Regression test for the critical fix: GetPreSignedURL always renders an https:// URL
    // regardless of the configured ServiceUrl scheme, so the Protocol must be set explicitly
    // from MinioOptions.ServiceUrl or a plain-HTTP dev MinIO PUT can't connect.
    [Fact]
    public void CreatePresignedUpload_WhenServiceUrlIsHttp_SetsRequestProtocolToHttp()
    {
        var s3 = Substitute.For<IAmazonS3>();
        s3.GetPreSignedURL(Arg.Any<GetPreSignedUrlRequest>()).Returns("https://minio/presigned");
        GetPreSignedUrlRequest? captured = null;
        s3.When(x => x.GetPreSignedURL(Arg.Any<GetPreSignedUrlRequest>()))
            .Do(callInfo => captured = callInfo.Arg<GetPreSignedUrlRequest>());
        var sut = BuildSut(s3);

        sut.CreatePresignedUpload("image/jpeg", 1_000);

        Assert.NotNull(captured);
        Assert.Equal(Amazon.S3.Protocol.HTTP, captured!.Protocol);
    }

    // ── CreateThumbnailAsync ─────────────────────────────────────────────────

    private sealed class StubHandler(byte[] body, System.Net.HttpStatusCode status = System.Net.HttpStatusCode.OK) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new ByteArrayContent(body)
            });
    }

    private static byte[] EncodeBitmap(int width, int height, SKEncodedImageFormat format)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(SKColors.Red);
        using var image = SKImage.FromBitmap(bitmap);
        return image.Encode(format, 90).ToArray();
    }

    [Theory]
    [InlineData(800, 600, 400, 300)]    // landscape: width-bound
    [InlineData(10, 2_000, 6, 1_200)]   // tall/narrow: height-bound, not stretched to 400 wide
    [InlineData(200, 150, 200, 150)]    // smaller than the box: never upscaled
    [InlineData(1, 16_000, 1, 1_200)]   // extreme aspect: stays tiny, each side >= 1px
    public async Task CreateThumbnailAsync_WhenSourceIsPng_UploadsWebpThumbnailFittedWithinBox(
        int sourceWidth, int sourceHeight, int expectedWidth, int expectedHeight)
    {
        var s3 = Substitute.For<IAmazonS3>();
        byte[]? uploaded = null;
        s3.PutObjectAsync(Arg.Any<PutObjectRequest>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var req = callInfo.Arg<PutObjectRequest>();
                using var ms = new MemoryStream();
                req.InputStream.CopyTo(ms);
                uploaded = ms.ToArray();
                Assert.Equal("image/webp", req.ContentType);
                return Task.FromResult(new PutObjectResponse());
            });
        var http = new HttpClient(new StubHandler(EncodeBitmap(sourceWidth, sourceHeight, SKEncodedImageFormat.Png)));
        var sut = BuildSut(s3, http);
        var key = Guid.NewGuid().ToString();

        var result = await sut.CreateThumbnailAsync(key, TestContext.Current.CancellationToken);

        Assert.Equal(ThumbnailStatus.Created, result.Status);
        Assert.Equal($"http://localhost:9000/auction-images/thumbs/{key}.webp", result.Url);
        Assert.NotNull(uploaded);
        using var codec = SKCodec.Create(new MemoryStream(uploaded!));
        Assert.Equal(SKEncodedImageFormat.Webp, codec.EncodedFormat);
        Assert.Equal(expectedWidth, codec.Info.Width);
        Assert.Equal(expectedHeight, codec.Info.Height);
    }

    [Theory]
    [InlineData(System.Net.HttpStatusCode.NotFound)]
    [InlineData(System.Net.HttpStatusCode.Forbidden)] // S3 answer for a missing key without ListBucket
    public async Task CreateThumbnailAsync_WhenSourceObjectIsMissing_ReturnsSourceNotFoundWithoutUpload(
        System.Net.HttpStatusCode status)
    {
        var s3 = Substitute.For<IAmazonS3>();
        var sut = BuildSut(s3, new HttpClient(new StubHandler([], status)));

        var result = await sut.CreateThumbnailAsync(Guid.NewGuid().ToString(), TestContext.Current.CancellationToken);

        Assert.Equal(ThumbnailStatus.SourceNotFound, result.Status);
        Assert.Null(result.Url);
        await s3.DidNotReceive().PutObjectAsync(Arg.Any<PutObjectRequest>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(System.Net.HttpStatusCode.InternalServerError)]
    [InlineData(System.Net.HttpStatusCode.BadGateway)]
    [InlineData(System.Net.HttpStatusCode.ServiceUnavailable)]
    [InlineData(System.Net.HttpStatusCode.Unauthorized)]
    public async Task CreateThumbnailAsync_WhenSourceFetchFailsOtherwise_ThrowsInsteadOfReportingNotFound(
        System.Net.HttpStatusCode status)
    {
        var s3 = Substitute.For<IAmazonS3>();
        var sut = BuildSut(s3, new HttpClient(new StubHandler([], status)));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            sut.CreateThumbnailAsync(Guid.NewGuid().ToString(), TestContext.Current.CancellationToken));

        Assert.Equal(status, ex.StatusCode);
        await s3.DidNotReceive().PutObjectAsync(Arg.Any<PutObjectRequest>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(SKEncodedImageFormat.Gif)]
    [InlineData(SKEncodedImageFormat.Bmp)]
    public async Task CreateThumbnailAsync_WhenSourceFormatIsUnsupported_ReturnsInvalidImageWithoutUpload(
        SKEncodedImageFormat format)
    {
        var s3 = Substitute.For<IAmazonS3>();
        var bytes = format == SKEncodedImageFormat.Bmp ? EncodeBmp(50, 50) : MinimalGif;
        var sut = BuildSut(s3, new HttpClient(new StubHandler(bytes)));

        var result = await sut.CreateThumbnailAsync(Guid.NewGuid().ToString(), TestContext.Current.CancellationToken);

        Assert.Equal(ThumbnailStatus.InvalidImage, result.Status);
        Assert.Null(result.Url);
        await s3.DidNotReceive().PutObjectAsync(Arg.Any<PutObjectRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CreateThumbnailAsync_WhenSourceIsGarbage_ReturnsInvalidImage()
    {
        var s3 = Substitute.For<IAmazonS3>();
        var sut = BuildSut(s3, new HttpClient(new StubHandler([1, 2, 3, 4, 5])));

        var result = await sut.CreateThumbnailAsync(Guid.NewGuid().ToString(), TestContext.Current.CancellationToken);

        Assert.Equal(ThumbnailStatus.InvalidImage, result.Status);
        Assert.Null(result.Url);
    }

    [Theory]
    [InlineData(30_000, 30_000)] // 900 MP — over both limits
    [InlineData(20_000, 10)]     // tiny pixel count, but one side over the max dimension
    [InlineData(8_000, 8_000)]   // both sides fine, 64 MP over the pixel limit
    public async Task CreateThumbnailAsync_WhenDeclaredDimensionsExceedLimit_ReturnsInvalidImageWithoutDecoding(
        int width, int height)
    {
        var bytes = WithPngDimensions(EncodeBitmap(1, 1, SKEncodedImageFormat.Png), width, height);
        // Sanity: the codec reads the forged header, so the rejection below is the dimension
        // guard and not a generic decode failure.
        using (var codec = SKCodec.Create(new MemoryStream(bytes)))
        {
            Assert.NotNull(codec);
            Assert.Equal(width, codec.Info.Width);
            Assert.Equal(height, codec.Info.Height);
        }

        var s3 = Substitute.For<IAmazonS3>();
        var sut = BuildSut(s3, new HttpClient(new StubHandler(bytes)));

        var result = await sut.CreateThumbnailAsync(Guid.NewGuid().ToString(), TestContext.Current.CancellationToken);

        Assert.Equal(ThumbnailStatus.InvalidImage, result.Status);
        Assert.Null(result.Url);
        await s3.DidNotReceive().PutObjectAsync(Arg.Any<PutObjectRequest>(), Arg.Any<CancellationToken>());
    }

    // Rewrites a PNG's IHDR width/height (big-endian at offsets 16/20) and its CRC, producing a
    // small file whose header declares huge dimensions — a decompression-bomb stand-in.
    private static byte[] WithPngDimensions(byte[] png, int width, int height)
    {
        var bytes = (byte[])png.Clone();
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(16), width);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(20), height);
        // CRC-32 over chunk type + data: bytes 12..28 ("IHDR" + 13 data bytes).
        uint crc = 0xFFFFFFFF;
        foreach (var b in bytes.AsSpan(12, 17))
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
        }
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(29), ~crc);
        return bytes;
    }

    // SkiaSharp cannot encode GIF: a valid 1x1 GIF89a.
    private static readonly byte[] MinimalGif = Convert.FromBase64String(
        "R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7");

    // SkiaSharp cannot encode BMP, so build a minimal 24-bit uncompressed BMP by hand.
    private static byte[] EncodeBmp(int width, int height)
    {
        var rowSize = (width * 3 + 3) / 4 * 4;
        var dataSize = rowSize * height;
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write((byte)'B'); w.Write((byte)'M');
        w.Write(54 + dataSize); w.Write(0); w.Write(54);
        w.Write(40); w.Write(width); w.Write(height);
        w.Write((short)1); w.Write((short)24); w.Write(0); w.Write(dataSize);
        w.Write(2835); w.Write(2835); w.Write(0); w.Write(0);
        w.Write(new byte[dataSize]);
        return ms.ToArray();
    }
}
