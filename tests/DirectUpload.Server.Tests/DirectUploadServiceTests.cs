using System.Security.Claims;
using Amazon.S3;
using Amazon.S3.Model;
using DirectUpload.Contracts;
using DirectUpload.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace DirectUpload.Server.Tests;

public class DirectUploadServiceTests
{
    private const long MiB = PartSizing.MiB;
    private readonly IAmazonS3 _s3 = Substitute.For<IAmazonS3>();
    private readonly IUploadLifecycleHandler _lifecycle = Substitute.For<IUploadLifecycleHandler>();
    private readonly DirectUploadOptions _options = new()
    {
        BucketName = "bucket",
        SigningKey = "a-signing-key-that-is-at-least-32-bytes-long",
        PartSize = 5 * MiB,
        MaxFileSize = 100 * MiB,
    };
    private readonly ManualTime _time = new(DateTimeOffset.Parse("2026-10-17T12:00:00Z"));

    public DirectUploadServiceTests()
    {
        _s3.Config.Returns(new AmazonS3Config { ServiceURL = "http://localhost:9000", ForcePathStyle = true });
        _s3.InitiateMultipartUploadAsync(Arg.Any<InitiateMultipartUploadRequest>(), Arg.Any<CancellationToken>())
            .Returns(new InitiateMultipartUploadResponse { UploadId = "upload-1" });
        _s3.GetPreSignedURLAsync(Arg.Any<GetPreSignedUrlRequest>())
            .Returns(ci => $"http://localhost:9000/bucket/key?partNumber={ci.Arg<GetPreSignedUrlRequest>().PartNumber}");
        _s3.CompleteMultipartUploadAsync(Arg.Any<CompleteMultipartUploadRequest>(), Arg.Any<CancellationToken>())
            .Returns(new CompleteMultipartUploadResponse { ETag = "\"abc-3\"" });
    }

    private DirectUploadService CreateService() => new(
        _s3, Options.Create(_options), new DefaultUploadKeyPolicy(Options.Create(_options)), _lifecycle,
        new UploadTokenSigner(_options.SigningKey, _time), _time, NullLogger<DirectUploadService>.Instance);

    private static HttpContext User(string id) => new DefaultHttpContext
    {
        User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, id)], "test")),
    };

    private Task<StartUploadResponse> StartAsync(long size = 12 * MiB, string user = "alice") =>
        CreateService().StartAsync(new StartUploadRequest { FileName = "movie.mp4", ContentType = "video/mp4", Size = size }, User(user), default);

    private static CompletedPart[] Parts(int count) =>
        Enumerable.Range(1, count).Select(n => new CompletedPart { PartNumber = n, ETag = $"etag{n}" }).ToArray();

    [Fact]
    public async Task Start_plans_parts_and_creates_multipart_upload_under_policy_key()
    {
        var started = await StartAsync();

        Assert.Equal(5 * MiB, started.PartSize);
        Assert.Equal(3, started.PartCount);
        Assert.Matches("^uploads/[0-9a-f]{32}/movie.mp4$", started.Key);
        await _s3.Received(1).InitiateMultipartUploadAsync(
            Arg.Is<InitiateMultipartUploadRequest>(r => r.BucketName == "bucket" && r.Key == started.Key && r.ContentType == "video/mp4"),
            Arg.Any<CancellationToken>());
        await _lifecycle.Received(1).OnStartedAsync(Arg.Is<UploadLifecycleContext>(c => c.UserId == "alice" && c.Size == 12 * MiB), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Start_rejects_files_over_the_maximum()
    {
        var ex = await Assert.ThrowsAsync<UploadRequestException>(() => StartAsync(size: 100 * MiB + 1));
        Assert.Equal(413, ex.StatusCode);
        await _s3.DidNotReceiveWithAnyArgs().InitiateMultipartUploadAsync(default(InitiateMultipartUploadRequest)!, default);
    }

    [Fact]
    public async Task Start_rejects_disallowed_content_types()
    {
        _options.AllowedContentTypes.Add("audio/*");

        var ex = await Assert.ThrowsAsync<UploadRequestException>(() => StartAsync());
        Assert.Contains("video/mp4", ex.Message);
    }

    private Task<StartUploadResponse> StartWithTypeAsync(string contentType, IUploadKeyPolicy? policy = null) =>
        new DirectUploadService(
                _s3, Options.Create(_options), policy ?? new DefaultUploadKeyPolicy(Options.Create(_options)), _lifecycle,
                new UploadTokenSigner(_options.SigningKey, _time), _time, NullLogger<DirectUploadService>.Instance)
            .StartAsync(new StartUploadRequest { FileName = "movie.mp4", ContentType = contentType, Size = MiB }, User("alice"), default);

    // A browser reads the last type of a comma-separated Content-Type, so "video/mp4, text/html" would be
    // served as HTML while a prefix check on "video/*" sees video.
    [Theory]
    [InlineData("video/mp4, text/html")]
    [InlineData("video/mp4,text/html")]
    [InlineData("video/mp4; a=\"x,y\"")]
    [InlineData("video/mp4\r\nX-Injected: 1")]
    [InlineData("video/")]
    [InlineData("video")]
    [InlineData("video/mp4 text/html")]
    [InlineData("video/*")]
    [InlineData("*/*")]
    public async Task Start_rejects_a_content_type_that_is_not_one_media_type(string contentType)
    {
        _options.AllowedContentTypes.Add("video/*");

        var ex = await Assert.ThrowsAsync<UploadRequestException>(() => StartWithTypeAsync(contentType));

        Assert.Equal(400, ex.StatusCode);
        await _s3.DidNotReceiveWithAnyArgs().InitiateMultipartUploadAsync(default(InitiateMultipartUploadRequest)!, default);
    }

    [Fact]
    public async Task Start_checks_the_content_type_before_a_custom_policy_sees_it()
    {
        var policy = Substitute.For<IUploadKeyPolicy>();

        await Assert.ThrowsAsync<UploadRequestException>(() => StartWithTypeAsync("image/png, text/html", policy));

        await policy.DidNotReceiveWithAnyArgs().DecideAsync(default!, default);
    }

    [Theory]
    [InlineData("video/mp4")]
    [InlineData("VIDEO/MP4")]
    [InlineData("video/mp4; codecs=avc1")]
    public async Task Start_accepts_a_single_media_type_under_a_wildcard(string contentType)
    {
        _options.AllowedContentTypes.Add("video/*");

        await StartWithTypeAsync(contentType);

        await _s3.Received(1).InitiateMultipartUploadAsync(
            Arg.Is<InitiateMultipartUploadRequest>(r => r.ContentType == contentType), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("videos/mp4")]
    [InlineData("text/html")]
    public async Task Wildcard_matches_the_type_part_only(string contentType)
    {
        _options.AllowedContentTypes.Add("video/*");

        await Assert.ThrowsAsync<UploadRequestException>(() => StartWithTypeAsync(contentType));
    }

    [Fact]
    public async Task Part_urls_are_presigned_for_put_with_upload_id_and_http_for_http_endpoints()
    {
        var started = await StartAsync();

        var response = await CreateService().GetPartUrlsAsync(new PartUrlsRequest { Token = started.Token, PartNumbers = [1, 3] }, User("alice"));

        Assert.Equal([1, 3], response.Urls.Select(u => u.PartNumber));
        await _s3.Received(2).GetPreSignedURLAsync(Arg.Is<GetPreSignedUrlRequest>(r =>
            r.Verb == HttpVerb.PUT && r.UploadId == "upload-1" && r.Key == started.Key && r.Protocol == Protocol.HTTP &&
            r.Expires == _time.GetUtcNow().AddHours(1).UtcDateTime));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    public async Task Part_urls_outside_the_planned_range_are_rejected(int partNumber)
    {
        var started = await StartAsync();

        await Assert.ThrowsAsync<UploadRequestException>(() =>
            CreateService().GetPartUrlsAsync(new PartUrlsRequest { Token = started.Token, PartNumbers = [partNumber] }, User("alice")));
    }

    [Fact]
    public async Task Another_user_cannot_continue_an_upload()
    {
        var started = await StartAsync(user: "alice");

        var ex = await Assert.ThrowsAsync<UploadRequestException>(() =>
            CreateService().AbortAsync(new AbortUploadRequest { Token = started.Token }, User("mallory"), default));
        Assert.Equal(403, ex.StatusCode);
        await _s3.DidNotReceiveWithAnyArgs().AbortMultipartUploadAsync(default(AbortMultipartUploadRequest)!, default);
    }

    [Fact]
    public async Task Complete_sends_sorted_parts_verifies_size_and_returns_result()
    {
        var started = await StartAsync();
        _s3.GetObjectMetadataAsync("bucket", started.Key, Arg.Any<CancellationToken>())
            .Returns(new GetObjectMetadataResponse { ContentLength = 12 * MiB });

        var result = await CreateService().CompleteAsync(
            new CompleteUploadRequest { Token = started.Token, Parts = Enumerable.Reverse(Parts(3)).ToArray() }, User("alice"), default);

        Assert.Equal(started.Key, result.Key);
        Assert.Equal(12 * MiB, result.Size);
        Assert.Equal("abc-3", result.ETag);
        await _s3.Received(1).CompleteMultipartUploadAsync(
            Arg.Is<CompleteMultipartUploadRequest>(r => r.UploadId == "upload-1" && r.PartETags.Select(p => p.PartNumber ?? 0).SequenceEqual(new[] { 1, 2, 3 })),
            Arg.Any<CancellationToken>());
        await _lifecycle.Received(1).OnCompletedAsync(Arg.Is<UploadCompletedContext>(c => c.ETag == "abc-3"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Complete_deletes_the_object_when_its_size_differs_from_the_announced_size()
    {
        var started = await StartAsync();
        _s3.GetObjectMetadataAsync("bucket", started.Key, Arg.Any<CancellationToken>())
            .Returns(new GetObjectMetadataResponse { ContentLength = 13 * MiB });

        await Assert.ThrowsAsync<UploadRequestException>(() => CreateService().CompleteAsync(
            new CompleteUploadRequest { Token = started.Token, Parts = Parts(3) }, User("alice"), default));
        await _s3.Received(1).DeleteObjectAsync("bucket", started.Key, Arg.Any<CancellationToken>());
        await _lifecycle.DidNotReceiveWithAnyArgs().OnCompletedAsync(default!, default);
    }

    [Fact]
    public async Task Complete_with_missing_part_is_rejected_before_calling_storage()
    {
        var started = await StartAsync();

        var ex = await Assert.ThrowsAsync<UploadRequestException>(() => CreateService().CompleteAsync(
            new CompleteUploadRequest { Token = started.Token, Parts = Parts(2) }, User("alice"), default));
        Assert.Contains("Expected 3 parts", ex.Message);
        await _s3.DidNotReceiveWithAnyArgs().CompleteMultipartUploadAsync(default(CompleteMultipartUploadRequest)!, default);
    }

    [Fact]
    public void Missing_etag_points_to_the_cors_documentation()
    {
        var parts = Parts(2);
        parts[1].ETag = "";

        var ex = Assert.Throws<UploadRequestException>(() => DirectUploadService.ValidateParts(parts, 2));
        Assert.Contains("ExposeHeaders", ex.Message);
        Assert.Contains("README", ex.Message);
    }

    [Fact]
    public void Duplicate_part_numbers_are_rejected()
    {
        var parts = Parts(2);
        parts[1].PartNumber = 1;

        Assert.Throws<UploadRequestException>(() => DirectUploadService.ValidateParts(parts, 2));
    }

    [Fact]
    public async Task Storage_rejecting_a_part_becomes_a_client_error()
    {
        var started = await StartAsync();
        _s3.CompleteMultipartUploadAsync(Arg.Any<CompleteMultipartUploadRequest>(), Arg.Any<CancellationToken>())
            .Throws(new AmazonS3Exception("One or more parts could not be found.") { ErrorCode = "InvalidPart" });

        var ex = await Assert.ThrowsAsync<UploadRequestException>(() => CreateService().CompleteAsync(
            new CompleteUploadRequest { Token = started.Token, Parts = Parts(3) }, User("alice"), default));
        Assert.Equal(400, ex.StatusCode);
        Assert.Contains("InvalidPart", ex.Message);
    }

    [Fact]
    public async Task Abort_is_idempotent_when_the_upload_is_already_gone()
    {
        var started = await StartAsync();
        _s3.AbortMultipartUploadAsync(Arg.Any<AbortMultipartUploadRequest>(), Arg.Any<CancellationToken>())
            .Throws(new AmazonS3Exception("gone") { ErrorCode = "NoSuchUpload" });

        await CreateService().AbortAsync(new AbortUploadRequest { Token = started.Token }, User("alice"), default);

        await _lifecycle.Received(1).OnAbortedAsync(Arg.Any<UploadLifecycleContext>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Start_returns_the_token_expiry()
    {
        var started = await StartAsync();

        Assert.Equal(_time.GetUtcNow().Add(_options.TokenLifetime).ToUnixTimeSeconds(), started.ExpiresAt);
    }

    [Fact]
    public async Task List_parts_returns_only_parts_that_match_the_signed_plan()
    {
        var started = await StartAsync(); // 12 MiB: 5 + 5 + 2 MiB
        _s3.ListPartsAsync(Arg.Any<ListPartsRequest>(), Arg.Any<CancellationToken>()).Returns(new ListPartsResponse
        {
            Parts =
            [
                new PartDetail { PartNumber = 3, ETag = "\"e3\"", Size = 2 * MiB },
                new PartDetail { PartNumber = 1, ETag = "\"e1\"", Size = 5 * MiB },
                new PartDetail { PartNumber = 2, ETag = "\"e2\"", Size = 4 * MiB }, // wrong size: upload again
                new PartDetail { PartNumber = 4, ETag = "\"e4\"", Size = 5 * MiB }, // outside the plan
            ],
        });

        var result = await CreateService().ListPartsAsync(new UploadedPartsRequest { Token = started.Token }, User("alice"), default);

        Assert.Equal([1, 3], result.Parts.Select(p => p.PartNumber));
        Assert.Equal(["e1", "e3"], result.Parts.Select(p => p.ETag));
        Assert.Equal([5 * MiB, 2 * MiB], result.Parts.Select(p => p.Size));
        await _s3.Received(1).ListPartsAsync(
            Arg.Is<ListPartsRequest>(r => r.BucketName == "bucket" && r.Key == started.Key && r.UploadId == "upload-1"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task List_parts_follows_pagination()
    {
        var started = await StartAsync(size: 100 * MiB); // 20 parts of 5 MiB
        _s3.ListPartsAsync(Arg.Is<ListPartsRequest>(r => r.PartNumberMarker == null), Arg.Any<CancellationToken>())
            .Returns(new ListPartsResponse { Parts = Detail(1, 10), IsTruncated = true, NextPartNumberMarker = 10 });
        _s3.ListPartsAsync(Arg.Is<ListPartsRequest>(r => r.PartNumberMarker == "10"), Arg.Any<CancellationToken>())
            .Returns(new ListPartsResponse { Parts = Detail(11, 20), IsTruncated = false });

        var result = await CreateService().ListPartsAsync(new UploadedPartsRequest { Token = started.Token }, User("alice"), default);

        Assert.Equal(Enumerable.Range(1, 20), result.Parts.Select(p => p.PartNumber));

        static List<PartDetail> Detail(int from, int to) =>
            Enumerable.Range(from, to - from + 1).Select(n => new PartDetail { PartNumber = n, ETag = $"e{n}", Size = 5 * MiB }).ToList();
    }

    [Fact]
    public async Task List_parts_stops_when_storage_does_not_advance_the_marker()
    {
        var started = await StartAsync();
        _s3.ListPartsAsync(Arg.Any<ListPartsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new ListPartsResponse { Parts = [], IsTruncated = true, NextPartNumberMarker = 0 });

        var result = await CreateService().ListPartsAsync(new UploadedPartsRequest { Token = started.Token }, User("alice"), default);

        Assert.Empty(result.Parts);
        await _s3.Received(1).ListPartsAsync(Arg.Any<ListPartsRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task List_parts_of_a_vanished_upload_is_404()
    {
        var started = await StartAsync();
        _s3.ListPartsAsync(Arg.Any<ListPartsRequest>(), Arg.Any<CancellationToken>())
            .Throws(new AmazonS3Exception("gone") { ErrorCode = "NoSuchUpload" });

        var ex = await Assert.ThrowsAsync<UploadRequestException>(() =>
            CreateService().ListPartsAsync(new UploadedPartsRequest { Token = started.Token }, User("alice"), default));
        Assert.Equal(404, ex.StatusCode);
    }

    [Fact]
    public async Task List_parts_for_another_user_is_forbidden()
    {
        var started = await StartAsync();

        var ex = await Assert.ThrowsAsync<UploadRequestException>(() =>
            CreateService().ListPartsAsync(new UploadedPartsRequest { Token = started.Token }, User("mallory"), default));
        Assert.Equal(403, ex.StatusCode);
        await _s3.DidNotReceiveWithAnyArgs().ListPartsAsync(default(ListPartsRequest)!, default);
    }

    // ---- part checksums (v0.4) ----

    private const string Crc = "y/Q5Jg=="; // CRC32 of "123456789"

    private static string TokenPayload(string token)
    {
        var b64 = token[..token.IndexOf('.')].Replace('-', '+').Replace('_', '/');
        return System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(b64.PadRight(b64.Length + (4 - b64.Length % 4) % 4, '=')));
    }

    [Fact]
    public async Task Without_part_checksums_nothing_changes_on_the_wire_or_in_the_token()
    {
        var started = await StartAsync();

        Assert.Null(started.ChecksumAlgorithm);
        Assert.DoesNotContain("\"ck\"", TokenPayload(started.Token));
        await _s3.Received(1).InitiateMultipartUploadAsync(
            Arg.Is<InitiateMultipartUploadRequest>(r => r.ChecksumAlgorithm == null), Arg.Any<CancellationToken>());

        await CreateService().GetPartUrlsAsync(new PartUrlsRequest { Token = started.Token, PartNumbers = [1], Checksums = [Crc] }, User("alice"));
        await _s3.Received(1).GetPreSignedURLAsync(Arg.Is<GetPreSignedUrlRequest>(r => r.Headers.Count == 0));
    }

    [Fact]
    public async Task With_part_checksums_start_creates_a_crc32_upload_and_tells_the_client()
    {
        _options.PartChecksums = true;

        var started = await StartAsync();

        Assert.Equal("crc32", started.ChecksumAlgorithm);
        Assert.Contains("\"ck\":\"crc32\"", TokenPayload(started.Token));
        await _s3.Received(1).InitiateMultipartUploadAsync(
            Arg.Is<InitiateMultipartUploadRequest>(r => r.ChecksumAlgorithm == ChecksumAlgorithm.CRC32), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Part_urls_sign_each_parts_checksum_as_a_header()
    {
        _options.PartChecksums = true;
        var started = await StartAsync();

        var response = await CreateService().GetPartUrlsAsync(
            new PartUrlsRequest { Token = started.Token, PartNumbers = [2, 3], Checksums = [Crc, "AAAAAA=="] }, User("alice"));

        Assert.Equal([2, 3], response.Urls.Select(u => u.PartNumber));
        await _s3.Received(1).GetPreSignedURLAsync(Arg.Is<GetPreSignedUrlRequest>(r => r.PartNumber == 2 && r.Headers["x-amz-checksum-crc32"] == Crc));
        await _s3.Received(1).GetPreSignedURLAsync(Arg.Is<GetPreSignedUrlRequest>(r => r.PartNumber == 3 && r.Headers["x-amz-checksum-crc32"] == "AAAAAA=="));
    }

    [Fact]
    public async Task Part_urls_keep_the_first_checksum_of_a_repeated_part_number()
    {
        _options.PartChecksums = true;
        var started = await StartAsync();

        var response = await CreateService().GetPartUrlsAsync(
            new PartUrlsRequest { Token = started.Token, PartNumbers = [1, 1], Checksums = [Crc, "AAAAAA=="] }, User("alice"));

        Assert.Single(response.Urls);
        await _s3.Received(1).GetPreSignedURLAsync(Arg.Is<GetPreSignedUrlRequest>(r => r.Headers["x-amz-checksum-crc32"] == Crc));
    }

    public static TheoryData<string[]?> MissingOrInvalidChecksums => new()
    {
        null,
        Array.Empty<string>(),
        new[] { "" },
        new[] { "not base64" },
        new[] { "AAAAAAAA" },     // 6 bytes
        new[] { "AAAA" },         // 3 bytes
        new[] { Crc, Crc },       // more checksums than part numbers
    };

    [Theory]
    [MemberData(nameof(MissingOrInvalidChecksums))]
    public async Task Part_urls_without_a_valid_checksum_per_part_are_rejected_when_the_upload_uses_them(string[]? checksums)
    {
        _options.PartChecksums = true;
        var started = await StartAsync();

        var ex = await Assert.ThrowsAsync<UploadRequestException>(() => CreateService().GetPartUrlsAsync(
            new PartUrlsRequest { Token = started.Token, PartNumbers = [1], Checksums = checksums }, User("alice")));

        Assert.Equal(400, ex.StatusCode);
        Assert.Contains("CRC32", ex.Message);
        await _s3.DidNotReceiveWithAnyArgs().GetPreSignedURLAsync(default!);
    }

    [Fact]
    public async Task Part_urls_validate_every_checksum_before_presigning_any()
    {
        _options.PartChecksums = true;
        var started = await StartAsync();

        var ex = await Assert.ThrowsAsync<UploadRequestException>(() => CreateService().GetPartUrlsAsync(
            new PartUrlsRequest { Token = started.Token, PartNumbers = [1, 2, 1], Checksums = [Crc, Crc, "bad"] }, User("alice")));

        Assert.Contains("Part 1", ex.Message);
        await _s3.DidNotReceiveWithAnyArgs().GetPreSignedURLAsync(default!);
    }

    [Fact]
    public async Task An_upload_keeps_the_checksum_setting_it_was_started_with()
    {
        var started = await StartAsync(); // without checksums
        _options.PartChecksums = true;     // switched on while the upload is in flight

        await CreateService().GetPartUrlsAsync(new PartUrlsRequest { Token = started.Token, PartNumbers = [1] }, User("alice"));

        await _s3.Received(1).GetPreSignedURLAsync(Arg.Is<GetPreSignedUrlRequest>(r => r.Headers.Count == 0));
    }

    [Fact]
    public async Task Complete_passes_the_part_checksums_to_storage()
    {
        _options.PartChecksums = true;
        var started = await StartAsync();
        _s3.GetObjectMetadataAsync("bucket", started.Key, Arg.Any<CancellationToken>())
            .Returns(new GetObjectMetadataResponse { ContentLength = 12 * MiB });
        var parts = Parts(3);
        foreach (var part in parts) part.Checksum = Crc;

        await CreateService().CompleteAsync(new CompleteUploadRequest { Token = started.Token, Parts = parts }, User("alice"), default);

        await _s3.Received(1).CompleteMultipartUploadAsync(
            Arg.Is<CompleteMultipartUploadRequest>(r => r.PartETags.Count == 3 && r.PartETags.All(p => p.ChecksumCRC32 == Crc)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Complete_without_part_checksums_is_rejected_when_the_upload_uses_them()
    {
        _options.PartChecksums = true;
        var started = await StartAsync();
        var parts = Parts(3);
        parts[0].Checksum = Crc;
        parts[1].Checksum = Crc;

        var ex = await Assert.ThrowsAsync<UploadRequestException>(() =>
            CreateService().CompleteAsync(new CompleteUploadRequest { Token = started.Token, Parts = parts }, User("alice"), default));

        Assert.Equal(400, ex.StatusCode);
        Assert.Contains("Part 3", ex.Message);
        await _s3.DidNotReceiveWithAnyArgs().CompleteMultipartUploadAsync(default(CompleteMultipartUploadRequest)!, default);
    }

    [Fact]
    public async Task Storage_rejecting_a_part_checksum_on_complete_becomes_a_client_error()
    {
        _options.PartChecksums = true;
        var started = await StartAsync();
        _s3.CompleteMultipartUploadAsync(Arg.Any<CompleteMultipartUploadRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new AmazonS3Exception("checksum mismatch") { ErrorCode = "BadDigest" });
        var parts = Parts(3);
        foreach (var part in parts) part.Checksum = Crc;

        var ex = await Assert.ThrowsAsync<UploadRequestException>(() =>
            CreateService().CompleteAsync(new CompleteUploadRequest { Token = started.Token, Parts = parts }, User("alice"), default));

        Assert.Equal(400, ex.StatusCode);
        Assert.Contains("BadDigest", ex.Message);
    }
}

public class DefaultUploadKeyPolicyTests
{
    [Theory]
    [InlineData("movie.mp4", "movie.mp4")]
    [InlineData("../../etc/passwd", "passwd")]
    [InlineData(@"C:\Users\me\My Song (final).wav", "My_Song__final_.wav")]
    [InlineData("..", "file")]
    [InlineData("", "file")]
    [InlineData(null, "file")]
    [InlineData("naïve café.txt", "na_ve_caf_.txt")]
    public void File_names_are_sanitized_to_safe_key_segments(string? input, string expected)
    {
        Assert.Equal(expected, DefaultUploadKeyPolicy.SanitizeFileName(input));
    }

    [Fact]
    public void Long_file_names_keep_their_extension()
    {
        var name = DefaultUploadKeyPolicy.SanitizeFileName(new string('a', 300) + ".mp4");

        Assert.Equal(200, name.Length);
        Assert.EndsWith(".mp4", name);
    }
}
