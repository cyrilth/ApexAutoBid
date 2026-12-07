using Amazon.S3;
using Amazon.S3.Model;
using AuctionService.Application.Configuration;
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

    private sealed class StubHandler(byte[] body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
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

    [Fact]
    public async Task CreateThumbnailAsync_WhenSourceIsPng_UploadsWebpThumbnailOf400pxWidth()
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
        var http = new HttpClient(new StubHandler(EncodeBitmap(800, 600, SKEncodedImageFormat.Png)));
        var sut = BuildSut(s3, http);
        var key = Guid.NewGuid().ToString();

        var url = await sut.CreateThumbnailAsync(key, TestContext.Current.CancellationToken);

        Assert.Equal($"http://localhost:9000/auction-images/thumbs/{key}.webp", url);
        Assert.NotNull(uploaded);
        using var codec = SKCodec.Create(new MemoryStream(uploaded!));
        Assert.Equal(SKEncodedImageFormat.Webp, codec.EncodedFormat);
        Assert.Equal(400, codec.Info.Width);
        Assert.Equal(300, codec.Info.Height);
    }

    [Theory]
    [InlineData(SKEncodedImageFormat.Gif)]
    [InlineData(SKEncodedImageFormat.Bmp)]
    public async Task CreateThumbnailAsync_WhenSourceFormatIsUnsupported_ReturnsNullWithoutUpload(
        SKEncodedImageFormat format)
    {
        var s3 = Substitute.For<IAmazonS3>();
        var bytes = format == SKEncodedImageFormat.Bmp ? EncodeBmp(50, 50) : MinimalGif;
        var sut = BuildSut(s3, new HttpClient(new StubHandler(bytes)));

        var url = await sut.CreateThumbnailAsync(Guid.NewGuid().ToString(), TestContext.Current.CancellationToken);

        Assert.Null(url);
        await s3.DidNotReceive().PutObjectAsync(Arg.Any<PutObjectRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CreateThumbnailAsync_WhenSourceIsGarbage_ReturnsNull()
    {
        var s3 = Substitute.For<IAmazonS3>();
        var sut = BuildSut(s3, new HttpClient(new StubHandler([1, 2, 3, 4, 5])));

        var url = await sut.CreateThumbnailAsync(Guid.NewGuid().ToString(), TestContext.Current.CancellationToken);

        Assert.Null(url);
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
