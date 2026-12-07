using System.Collections.Concurrent;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Playwright;

namespace DirectUpload.E2E;

/// <summary>The sample app with <c>DirectUploadOptions.PartChecksums</c> on.</summary>
[Collection(ChecksumSampleAppCollection.Name)]
public sealed class ChecksumUploadTests(ChecksumSampleAppFixture app) : E2ETestBase(app)
{
    private readonly ConcurrentDictionary<int, string> _checksumHeaders = new(); // part number -> x-amz-checksum-crc32 sent

    [Theory]
    [InlineData("server", "Server")]
    [InlineData("wasm", "WebAssembly")]
    public async Task Every_part_carries_its_crc32_and_storage_keeps_a_composite_checksum(string path, string expectedRenderer)
    {
        var file = CreateFile("checked.bin", 12 * MiB); // 3 parts
        RecordChecksumHeaders();
        await OpenAsync(path, expectedRenderer);

        await _page.GetByTestId("file-input").SetInputFilesAsync(file);

        var upload = Upload("checked.bin");
        await Expect(upload).ToHaveAttributeAsync("data-status", "Completed", new() { Timeout = 60_000 });
        var bytes = await File.ReadAllBytesAsync(file);
        for (var n = 1; n <= 3; n++)
            Assert.Equal(Crc32(PartOf(bytes, n)), _checksumHeaders[n]);

        // One URL per request, each with the checksum it is signed for; complete sends them back.
        var urlCalls = _apiCalls.Where(c => c.StartsWith("part-urls")).ToList();
        Assert.Equal(3, urlCalls.Count);
        Assert.All(urlCalls, c => Assert.Matches("\"partNumbers\":\\[\\d\\],\"checksums\":\\[\"[A-Za-z0-9+/]{6}==\"\\]", c));
        Assert.Contains($"\"checksum\":\"{Crc32(PartOf(bytes, 3))}\"", _apiCalls.Single(c => c.StartsWith("complete")));

        var key = await upload.GetByTestId("result-key").InnerTextAsync();
        var meta = await App.S3.GetObjectMetadataAsync(new GetObjectMetadataRequest
        {
            BucketName = SampleAppFixture.Bucket,
            Key = key,
            ChecksumMode = ChecksumMode.ENABLED,
        });
        Assert.EndsWith("-3", meta.ChecksumCRC32);
        using var stored = await App.S3.GetObjectAsync(SampleAppFixture.Bucket, key);
        Assert.Equal(Sha256(File.OpenRead(file)), Sha256(stored.ResponseStream));
    }

    [Fact]
    public async Task A_part_corrupted_on_the_way_is_refused_by_storage_and_sent_again()
    {
        var file = CreateFile("corrupted.bin", 12 * MiB);
        var corrupted = 0;
        var refusals = new ConcurrentQueue<int>();
        _page.Response += (_, r) =>
        {
            if (r.Request.Method == "PUT" && StorageParts.IsMatch(r.Url) && r.Status == 400) refusals.Enqueue(PartNumber(r.Request));
        };
        await _page.RouteAsync(StorageParts, async route =>
        {
            // Real storage does the check: the first PUT of part 2 arrives with other bytes of the same length.
            if (PartNumber(route.Request) == 2 && Interlocked.Exchange(ref corrupted, 1) == 0)
                await route.ContinueAsync(new() { PostData = new byte[5 * MiB] });
            else
                await route.ContinueAsync();
        });
        await OpenAsync("wasm", "WebAssembly");

        await _page.GetByTestId("file-input").SetInputFilesAsync(file);

        var upload = Upload("corrupted.bin");
        await Expect(upload).ToHaveAttributeAsync("data-status", "Completed", new() { Timeout = 60_000 });
        Assert.Equal([2], refusals);
        Assert.Equal(2, _partPuts.Count(n => n == 2));
        using var stored = await App.S3.GetObjectAsync(SampleAppFixture.Bucket, await upload.GetByTestId("result-key").InnerTextAsync());
        Assert.Equal(Sha256(File.OpenRead(file)), Sha256(stored.ResponseStream));
    }

    [Fact]
    public async Task Another_400_from_storage_fails_at_once_with_its_error_code()
    {
        var file = CreateFile("unsupported.bin", 12 * MiB);
        await _page.RouteAsync(StorageParts, async route =>
        {
            if (PartNumber(route.Request) == 2)
                await route.FulfillAsync(new() { Status = 400, Body = "<Error><Code>InvalidRequest</Code></Error>", Headers = Cors });
            else
                await route.ContinueAsync();
        });
        await OpenAsync("server", "Server");

        await _page.GetByTestId("file-input").SetInputFilesAsync(file);

        var upload = Upload("unsupported.bin");
        await Expect(upload).ToHaveAttributeAsync("data-status", "Failed", new() { Timeout = 30_000 });
        await Expect(upload.GetByTestId("error")).ToContainTextAsync("HTTP 400 (InvalidRequest)");
        Assert.Equal(1, _partPuts.Count(n => n == 2)); // not retried
        Assert.Contains(_apiCalls, c => c.StartsWith("abort"));
    }

    [Theory]
    [InlineData("server", "Server")]
    [InlineData("wasm", "WebAssembly")]
    public async Task Resuming_right_after_pausing_completes(string path, string expectedRenderer)
    {
        // The worker now awaits the part's checksum before its URL and PUT; pause and resume must still hold.
        var file = CreateFile("quick-resume.bin", 30 * MiB);
        await SlowDownStorageAsync();
        await OpenAsync(path, expectedRenderer);

        await _page.GetByTestId("file-input").SetInputFilesAsync(file);
        var upload = Upload("quick-resume.bin");
        await WaitUntilAsync(() => _partPuts.Count >= 2, "parts in flight");
        await upload.GetByTestId("pause").ClickAsync();
        await upload.GetByTestId("resume").ClickAsync();

        await Expect(upload).ToHaveAttributeAsync("data-status", "Completed", new() { Timeout = 60_000 });
        using var stored = await App.S3.GetObjectAsync(SampleAppFixture.Bucket, await upload.GetByTestId("result-key").InnerTextAsync());
        Assert.Equal(Sha256(File.OpenRead(file)), Sha256(stored.ResponseStream));
    }

    [Fact]
    public async Task A_resumed_upload_sends_again_the_parts_that_changed_since_the_first_attempt()
    {
        var file = CreateFile("edited.bin", 30 * MiB); // 6 parts
        await InterruptAfterPartsAsync("server", "Server", file, storedParts: [1, 2]);
        var key = _keysByFile["edited.bin"];

        // Edit part 1 in place: same name, size and last-modified time, so it looks like the same file.
        var modified = File.GetLastWriteTimeUtc(file);
        await using (var stream = new FileStream(file, FileMode.Open, FileAccess.Write))
        {
            stream.Position = 1000;
            stream.Write("edited after the first attempt"u8);
        }
        File.SetLastWriteTimeUtc(file, modified);

        await Expect(_page.GetByTestId("resumable")).ToHaveAttributeAsync("data-file", "edited.bin");
        var callsBefore = _apiCalls.Count;
        var putsBefore = _partPuts.Count;
        await _page.GetByTestId("file-input").SetInputFilesAsync(file);

        var upload = Upload("edited.bin");
        await Expect(upload).ToHaveAttributeAsync("data-status", "Completed", new() { Timeout = 60_000 });
        Assert.Equal(key, await upload.GetByTestId("result-key").InnerTextAsync());
        Assert.DoesNotContain(_apiCalls.Skip(callsBefore), c => c.StartsWith("start"));
        var puts = _partPuts.Skip(putsBefore).ToHashSet();
        Assert.Contains(1, puts);        // changed: sent again
        Assert.DoesNotContain(2, puts);  // unchanged: kept
        Assert.Superset(new HashSet<int> { 3, 4, 5, 6 }, puts);

        using var stored = await App.S3.GetObjectAsync(SampleAppFixture.Bucket, key);
        Assert.Equal(Sha256(File.OpenRead(file)), Sha256(stored.ResponseStream));
    }

    /// <summary>Opt-in, like <see cref="UploadTests.Large_file_uploads"/>: set DIRECTUPLOAD_LARGE_FILE_GB.</summary>
    [SkippableLargeFileFact]
    public async Task Large_file_uploads_with_checksums()
    {
        var gib = long.Parse(Environment.GetEnvironmentVariable("DIRECTUPLOAD_LARGE_FILE_GB")!);
        var file = CreateFile("large-checked.bin", gib * 1024 * MiB);
        await OpenAsync("server", "Server");

        await _page.GetByTestId("file-input").SetInputFilesAsync(file);

        var upload = Upload("large-checked.bin");
        await Expect(upload).ToHaveAttributeAsync("data-status", "Completed", new() { Timeout = 60 * 60_000 });
        var meta = await App.S3.GetObjectMetadataAsync(new GetObjectMetadataRequest
        {
            BucketName = SampleAppFixture.Bucket,
            Key = await upload.GetByTestId("result-key").InnerTextAsync(),
            ChecksumMode = ChecksumMode.ENABLED,
        });
        Assert.Equal(gib * 1024 * MiB, meta.ContentLength);
        var parts = (int)Math.Ceiling(gib * 1024.0 / SampleAppFixture.PartSizeMiB);
        Assert.EndsWith($"-{parts}", meta.ChecksumCRC32);
    }

    private void RecordChecksumHeaders() => _page.Request += (_, r) =>
    {
        if (r.Method == "PUT" && StorageParts.IsMatch(r.Url) && r.Headers.TryGetValue("x-amz-checksum-crc32", out var value))
            _checksumHeaders[PartNumber(r)] = value;
    };

    private static byte[] PartOf(byte[] bytes, int partNumber)
    {
        var size = (int)(SampleAppFixture.PartSizeMiB * MiB);
        var begin = (partNumber - 1) * size;
        return bytes[begin..Math.Min(begin + size, bytes.Length)];
    }

    /// <summary>CRC32 as S3 expects it in <c>x-amz-checksum-crc32</c>: big-endian, base64.</summary>
    private static string Crc32(byte[] data)
    {
        var c = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            c ^= b;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
        }
        c = ~c;
        return Convert.ToBase64String([(byte)(c >> 24), (byte)(c >> 16), (byte)(c >> 8), (byte)c]);
    }
}
