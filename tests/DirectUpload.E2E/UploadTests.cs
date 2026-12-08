using System.Security.Cryptography;
using Microsoft.Playwright;

namespace DirectUpload.E2E;

[Collection(SampleAppCollection.Name)]
public sealed partial class UploadTests(SampleAppFixture app) : E2ETestBase(app)
{
    [Theory]
    [InlineData("", null)]                    // Auto (Server first, WebAssembly once downloaded)
    [InlineData("server", "Server")]
    [InlineData("wasm", "WebAssembly")]
    public async Task Happy_path_uploads_12_MiB_as_three_parts_in_every_render_mode(string path, string? expectedRenderer)
    {
        var file = CreateFile("twelve.bin", 12 * MiB);
        await OpenAsync(path, expectedRenderer);

        await _page.GetByTestId("file-input").SetInputFilesAsync(file);

        var upload = Upload("twelve.bin");
        await Expect(upload).ToHaveAttributeAsync("data-status", "Completed", new() { Timeout = 60_000 });
        await Expect(upload.GetByTestId("percent")).ToHaveTextAsync("100%");
        var key = await upload.GetByTestId("result-key").InnerTextAsync();

        // 12 MiB with 5 MiB parts: 3 parts, the last one 2 MiB.
        Assert.Single(_apiCalls, c => c.StartsWith("complete"));
        Assert.Contains("\"partNumber\":3", _apiCalls.Single(c => c.StartsWith("complete")));
        Assert.DoesNotContain("\"partNumber\":4", _apiCalls.Single(c => c.StartsWith("complete")));

        using var stored = await App.S3.GetObjectAsync(SampleAppFixture.Bucket, key);
        Assert.Equal(12 * MiB, stored.ContentLength);
        Assert.Equal(Sha256(File.OpenRead(file)), Sha256(stored.ResponseStream));
    }

    [Fact]
    public async Task Zero_byte_file_uploads()
    {
        var file = CreateFile("empty.txt", 0);
        await OpenAsync("server", "Server");

        await _page.GetByTestId("file-input").SetInputFilesAsync(file);

        var upload = Upload("empty.txt");
        await Expect(upload).ToHaveAttributeAsync("data-status", "Completed", new() { Timeout = 30_000 });
        var key = await upload.GetByTestId("result-key").InnerTextAsync();
        Assert.True(await App.ObjectExistsAsync(key));
    }

    [Fact]
    public async Task Cancel_stops_the_upload_and_aborts_the_multipart_upload()
    {
        var file = CreateFile("cancel-me.bin", 30 * MiB);
        await SlowDownStorageAsync();
        await OpenAsync("server", "Server");

        await _page.GetByTestId("file-input").SetInputFilesAsync(file);
        var upload = Upload("cancel-me.bin");
        await Expect(upload).ToHaveAttributeAsync("data-status", "Running");
        await WaitForKeyAsync("cancel-me.bin");
        await upload.GetByTestId("cancel").ClickAsync();

        await Expect(upload).ToHaveAttributeAsync("data-status", "Cancelled", new() { Timeout = 30_000 });
        var key = _keysByFile["cancel-me.bin"];
        Assert.Contains(_apiCalls, c => c.StartsWith("abort"));
        Assert.DoesNotContain(_apiCalls, c => c.StartsWith("complete"));
        Assert.Empty(await App.PendingUploadsAsync(key));
        Assert.False(await App.ObjectExistsAsync(key));
    }

    [Fact]
    public async Task Expired_url_403_is_refreshed_transparently()
    {
        var file = CreateFile("refresh.bin", 12 * MiB);
        var rejected = 0;
        await _page.RouteAsync(StorageParts, async route =>
        {
            if (PartNumber(route.Request) == 2 && Interlocked.Exchange(ref rejected, 1) == 0)
                await route.FulfillAsync(new() { Status = 403, Body = "<Error><Code>AccessDenied</Code><Message>Request has expired</Message></Error>", Headers = Cors });
            else
                await route.ContinueAsync();
        });
        await OpenAsync("wasm", "WebAssembly");

        await _page.GetByTestId("file-input").SetInputFilesAsync(file);

        var upload = Upload("refresh.bin");
        await Expect(upload).ToHaveAttributeAsync("data-status", "Completed", new() { Timeout = 60_000 });
        Assert.Equal(1, rejected);
        Assert.Contains(_apiCalls, c => c.StartsWith("part-urls") && c.Contains("\"partNumbers\":[2]"));
        using var stored = await App.S3.GetObjectAsync(SampleAppFixture.Bucket, await upload.GetByTestId("result-key").InnerTextAsync());
        Assert.Equal(Sha256(File.OpenRead(file)), Sha256(stored.ResponseStream));
    }

    [Fact]
    public async Task Permanently_failing_part_fails_the_upload_loudly_and_aborts()
    {
        var file = CreateFile("doomed.bin", 12 * MiB);
        await _page.RouteAsync(StorageParts, async route =>
        {
            if (PartNumber(route.Request) == 2)
                await route.FulfillAsync(new() { Status = 403, Body = "<Error><Code>AccessDenied</Code></Error>", Headers = Cors });
            else
                await route.ContinueAsync();
        });
        await OpenAsync("server", "Server");

        await _page.GetByTestId("file-input").SetInputFilesAsync(file);

        var upload = Upload("doomed.bin");
        await Expect(upload).ToHaveAttributeAsync("data-status", "Failed", new() { Timeout = 60_000 });
        await Expect(upload.GetByTestId("error")).ToContainTextAsync("Part 2 failed after 5 attempts");
        var key = _keysByFile["doomed.bin"];
        Assert.Contains(_apiCalls, c => c.StartsWith("abort"));
        Assert.DoesNotContain(_apiCalls, c => c.StartsWith("complete"));
        Assert.Empty(await App.PendingUploadsAsync(key));
        Assert.False(await App.ObjectExistsAsync(key));
    }

    [Fact]
    public async Task Missing_etag_header_fails_with_a_cors_hint()
    {
        var file = CreateFile("no-etag.bin", 1 * MiB);
        await _page.RouteAsync(StorageParts, route =>
            route.FulfillAsync(new() { Status = 200, Headers = new Dictionary<string, string> { ["Access-Control-Allow-Origin"] = "*" } }));
        await OpenAsync("server", "Server");

        await _page.GetByTestId("file-input").SetInputFilesAsync(file);

        var upload = Upload("no-etag.bin");
        await Expect(upload).ToHaveAttributeAsync("data-status", "Failed", new() { Timeout = 30_000 });
        await Expect(upload.GetByTestId("error")).ToContainTextAsync("ExposeHeaders");
        Assert.Empty(await App.PendingUploadsAsync(_keysByFile["no-etag.bin"]));
    }

    [Theory]
    [InlineData("server", "Server")]
    [InlineData("wasm", "WebAssembly")]
    public async Task Two_concurrent_uploads_cancelling_one_leaves_the_other_intact(string path, string expectedRenderer)
    {
        var first = CreateFile("first.bin", 20 * MiB);
        var second = CreateFile("second.bin", 20 * MiB);
        await SlowDownStorageAsync();
        await OpenAsync(path, expectedRenderer);

        await _page.GetByTestId("file-input").SetInputFilesAsync([first, second]);
        await WaitForKeyAsync("first.bin");
        await WaitForKeyAsync("second.bin");
        await Upload("first.bin").GetByTestId("cancel").ClickAsync();

        await Expect(Upload("first.bin")).ToHaveAttributeAsync("data-status", "Cancelled", new() { Timeout = 30_000 });
        await Expect(Upload("second.bin")).ToHaveAttributeAsync("data-status", "Completed", new() { Timeout = 90_000 });
        Assert.Empty(await App.PendingUploadsAsync(_keysByFile["first.bin"]));
        Assert.False(await App.ObjectExistsAsync(_keysByFile["first.bin"]));
        using var stored = await App.S3.GetObjectAsync(SampleAppFixture.Bucket, _keysByFile["second.bin"]);
        Assert.Equal(Sha256(File.OpenRead(second)), Sha256(stored.ResponseStream));
    }

    [Theory]
    [InlineData("server", "Server")]
    [InlineData("wasm", "WebAssembly")]
    public async Task Pause_holds_the_upload_and_resume_sends_only_unfinished_parts(string path, string expectedRenderer)
    {
        var file = CreateFile("pausable.bin", 40 * MiB); // 8 parts
        await SlowDownStorageAsync();
        await OpenAsync(path, expectedRenderer);

        await _page.GetByTestId("file-input").SetInputFilesAsync(file);
        var upload = Upload("pausable.bin");
        await Expect(upload.GetByTestId("speed")).ToContainTextAsync("/s", new() { Timeout = 30_000 });
        await WaitUntilAsync(() => _partsStored.Count >= 2, "two parts stored");
        var storedBeforePause = _partsStored.ToHashSet();
        await Task.Delay(500); // let the page process those responses
        await upload.GetByTestId("pause").ClickAsync();

        await Expect(upload).ToHaveAttributeAsync("data-status", "Paused");
        await Expect(upload.GetByTestId("speed")).ToHaveCountAsync(0);
        var putsAtPause = _partPuts.Count;
        await Task.Delay(2500);
        Assert.Equal(putsAtPause, _partPuts.Count); // nothing is sent while paused

        await upload.GetByTestId("resume").ClickAsync();
        await Expect(upload).ToHaveAttributeAsync("data-status", "Completed", new() { Timeout = 90_000 });

        Assert.Empty(_partPuts.Skip(putsAtPause).Intersect(storedBeforePause));
        Assert.Single(_apiCalls, c => c.StartsWith("start"));
        using var stored = await App.S3.GetObjectAsync(SampleAppFixture.Bucket, await upload.GetByTestId("result-key").InnerTextAsync());
        Assert.Equal(Sha256(File.OpenRead(file)), Sha256(stored.ResponseStream));
    }

    [Theory]
    [InlineData("server", "Server")]
    [InlineData("wasm", "WebAssembly")]
    public async Task Resuming_right_after_pausing_completes(string path, string expectedRenderer)
    {
        var file = CreateFile("quick-resume.bin", 30 * MiB);
        await SlowDownStorageAsync();
        await OpenAsync(path, expectedRenderer);

        await _page.GetByTestId("file-input").SetInputFilesAsync(file);
        var upload = Upload("quick-resume.bin");
        await WaitUntilAsync(() => _partPuts.Count >= 2, "parts in flight");
        // Resume while the paused workers are still unwinding.
        await upload.GetByTestId("pause").ClickAsync();
        await upload.GetByTestId("resume").ClickAsync();

        await Expect(upload).ToHaveAttributeAsync("data-status", "Completed", new() { Timeout = 60_000 });
        using var stored = await App.S3.GetObjectAsync(SampleAppFixture.Bucket, await upload.GetByTestId("result-key").InnerTextAsync());
        Assert.Equal(Sha256(File.OpenRead(file)), Sha256(stored.ResponseStream));
    }

    [Fact]
    public async Task Cancel_while_paused_aborts_and_forgets_the_upload()
    {
        var file = CreateFile("paused-cancel.bin", 30 * MiB);
        await SlowDownStorageAsync();
        await OpenAsync("wasm", "WebAssembly");

        await _page.GetByTestId("file-input").SetInputFilesAsync(file);
        var upload = Upload("paused-cancel.bin");
        await WaitForKeyAsync("paused-cancel.bin");
        await upload.GetByTestId("pause").ClickAsync();
        await Expect(upload).ToHaveAttributeAsync("data-status", "Paused");
        await upload.GetByTestId("cancel").ClickAsync();

        await Expect(upload).ToHaveAttributeAsync("data-status", "Cancelled", new() { Timeout = 30_000 });
        var key = _keysByFile["paused-cancel.bin"];
        Assert.Contains(_apiCalls, c => c.StartsWith("abort"));
        Assert.Empty(await App.PendingUploadsAsync(key));
        Assert.Equal(0, await ResumeRecordCountAsync());
    }

    [Theory]
    [InlineData("server", "Server")]
    [InlineData("wasm", "WebAssembly")]
    public async Task Upload_interrupted_by_a_reload_resumes_when_the_same_file_is_picked_again(string path, string expectedRenderer)
    {
        var file = CreateFile("resume.bin", 30 * MiB); // 6 parts
        await InterruptAfterPartsAsync(path, expectedRenderer, file, storedParts: [1, 2]);
        var key = _keysByFile["resume.bin"];

        await Expect(_page.GetByTestId("resumable")).ToHaveAttributeAsync("data-file", "resume.bin");
        var callsBefore = _apiCalls.Count;
        var putsBefore = _partPuts.Count;
        await _page.GetByTestId("file-input").SetInputFilesAsync(file);

        var upload = Upload("resume.bin");
        await Expect(upload).ToHaveAttributeAsync("data-status", "Completed", new() { Timeout = 60_000 });
        Assert.Equal(key, await upload.GetByTestId("result-key").InnerTextAsync());

        var calls = _apiCalls.Skip(callsBefore).ToList();
        Assert.Contains(calls, c => c.StartsWith("parts "));
        Assert.DoesNotContain(calls, c => c.StartsWith("start"));
        var puts = _partPuts.Skip(putsBefore).ToHashSet();
        Assert.DoesNotContain(1, puts);
        Assert.DoesNotContain(2, puts);
        Assert.Superset(new HashSet<int> { 3, 4, 5, 6 }, puts);

        using var stored = await App.S3.GetObjectAsync(SampleAppFixture.Bucket, key);
        Assert.Equal(Sha256(File.OpenRead(file)), Sha256(stored.ResponseStream));
        await Expect(_page.GetByTestId("resumable")).ToHaveCountAsync(0);
        Assert.Equal(0, await ResumeRecordCountAsync());
    }

    [Fact]
    public async Task Interrupted_upload_can_be_discarded()
    {
        var file = CreateFile("discard.bin", 12 * MiB); // 3 parts
        await InterruptAfterPartsAsync("server", "Server", file, storedParts: [1]);
        var key = _keysByFile["discard.bin"];
        Assert.NotEmpty(await App.PendingUploadsAsync(key));

        await _page.GetByTestId("resumable").GetByTestId("discard").ClickAsync();

        await Expect(_page.GetByTestId("resumable")).ToHaveCountAsync(0);
        Assert.Contains(_apiCalls, c => c.StartsWith("abort"));
        Assert.Empty(await App.PendingUploadsAsync(key));
        Assert.Equal(0, await ResumeRecordCountAsync());
    }

    [Theory]
    [InlineData("server", "Server")]
    [InlineData("wasm", "WebAssembly")]
    public async Task Going_offline_pauses_the_upload_and_it_continues_when_back_online(string path, string expectedRenderer)
    {
        var file = CreateFile("offline.bin", 40 * MiB); // 8 parts
        await SlowDownStorageAsync();
        await OpenAsync(path, expectedRenderer);

        await _page.GetByTestId("file-input").SetInputFilesAsync(file);
        var upload = Upload("offline.bin");
        await WaitUntilAsync(() => _partsStored.Count >= 2, "two parts stored");
        await _context.SetOfflineAsync(true);

        if (expectedRenderer == "WebAssembly")
        {
            await Expect(upload).ToHaveAttributeAsync("data-status", "Paused");
            await Expect(upload).ToHaveAttributeAsync("data-pause-reason", "Offline");
            await Expect(upload.GetByTestId("offline")).ToBeVisibleAsync();
        }
        // On Blazor Server the circuit is offline as well, so the page cannot show the pause; the
        // upload in the browser pauses all the same.
        await Task.Delay(1000); // let the in-flight parts unwind
        var putsWhileOffline = _partPuts.Count;
        await Task.Delay(3000);
        Assert.Equal(putsWhileOffline, _partPuts.Count); // no retries are spent while offline

        await _context.SetOfflineAsync(false);
        await Expect(upload).ToHaveAttributeAsync("data-status", "Completed", new() { Timeout = 90_000 });
        Assert.Single(_apiCalls, c => c.StartsWith("start"));
        using var stored = await App.S3.GetObjectAsync(SampleAppFixture.Bucket, await upload.GetByTestId("result-key").InnerTextAsync());
        Assert.Equal(Sha256(File.OpenRead(file)), Sha256(stored.ResponseStream));
    }

    [Fact]
    public async Task Going_offline_during_the_last_parts_on_blazor_server_still_completes()
    {
        var file = CreateFile("offline-last.bin", 12 * MiB); // 3 parts, all in flight at once
        await SlowDownStorageAsync();
        await OpenAsync("server", "Server");

        await _page.GetByTestId("file-input").SetInputFilesAsync(file);
        var upload = Upload("offline-last.bin");
        await WaitUntilAsync(() => _partPuts.Count >= 3, "all parts in flight");
        await _context.SetOfflineAsync(true);
        await Task.Delay(1500);
        await _context.SetOfflineAsync(false); // back before the circuit has reconnected

        await Expect(upload).ToHaveAttributeAsync("data-status", "Completed", new() { Timeout = 90_000 });
        using var stored = await App.S3.GetObjectAsync(SampleAppFixture.Bucket, await upload.GetByTestId("result-key").InnerTextAsync());
        Assert.Equal(Sha256(File.OpenRead(file)), Sha256(stored.ResponseStream));
    }

    [Fact]
    public async Task Pausing_an_offline_upload_keeps_it_paused_when_back_online()
    {
        var file = CreateFile("offline-hold.bin", 30 * MiB);
        await SlowDownStorageAsync();
        await OpenAsync("wasm", "WebAssembly");

        await _page.GetByTestId("file-input").SetInputFilesAsync(file);
        var upload = Upload("offline-hold.bin");
        await WaitUntilAsync(() => _partPuts.Count >= 2, "parts in flight");
        await _context.SetOfflineAsync(true);
        await Expect(upload).ToHaveAttributeAsync("data-pause-reason", "Offline");

        await upload.GetByTestId("pause").ClickAsync();
        await Expect(upload).ToHaveAttributeAsync("data-pause-reason", "User");
        await _context.SetOfflineAsync(false);
        var putsAtOnline = _partPuts.Count;
        await Task.Delay(2500);
        await Expect(upload).ToHaveAttributeAsync("data-status", "Paused");
        Assert.Equal(putsAtOnline, _partPuts.Count);

        await upload.GetByTestId("resume").ClickAsync();
        await Expect(upload).ToHaveAttributeAsync("data-status", "Completed", new() { Timeout = 60_000 });
    }

    [Theory]
    [InlineData("server", "Server")]
    [InlineData("wasm", "WebAssembly")]
    public async Task Dropped_file_uploads(string path, string expectedRenderer)
    {
        const int size = 7 * (int)MiB; // 2 parts
        await OpenAsync(path, expectedRenderer);
        var zone = _page.GetByTestId("dropzone");
        var files = await DataTransferAsync(("dropped.bin", size));

        await zone.DispatchEventAsync("dragenter", new Dictionary<string, object> { ["dataTransfer"] = files });
        await Expect(zone).ToHaveAttributeAsync("data-dragover", "");
        await zone.DispatchEventAsync("drop", new Dictionary<string, object> { ["dataTransfer"] = files });
        await Expect(zone).Not.ToHaveAttributeAsync("data-dragover", "");

        var upload = Upload("dropped.bin");
        await Expect(upload).ToHaveAttributeAsync("data-status", "Completed", new() { Timeout = 60_000 });
        using var stored = await App.S3.GetObjectAsync(SampleAppFixture.Bucket, await upload.GetByTestId("result-key").InnerTextAsync());
        Assert.Equal(size, stored.ContentLength);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(PatternBytes(size))), Sha256(stored.ResponseStream));
    }

    [Fact]
    public async Task Dropped_files_that_do_not_match_accept_are_rejected()
    {
        await OpenAsync("server", "Server");
        await WaitUntilDropZoneAttachedAsync();
        // The sample accepts everything; narrow it in the page (the drop zone reads accept at drop time).
        await _page.GetByTestId("file-input").EvaluateAsync("input => input.accept = '.png,image/*'");
        var files = await DataTransferAsync(("photo.png", 1024), ("notes.txt", 10));

        await _page.GetByTestId("dropzone").DispatchEventAsync("drop", new Dictionary<string, object> { ["dataTransfer"] = files });

        await Expect(_page.GetByTestId("start-error")).ToHaveTextAsync("Not uploaded: notes.txt.");
        await Expect(Upload("photo.png")).ToHaveAttributeAsync("data-status", "Completed", new() { Timeout = 30_000 });
        await Expect(Upload("notes.txt")).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task Two_quick_drops_upload_every_file_once()
    {
        await OpenAsync("server", "Server");
        await WaitUntilDropZoneAttachedAsync();

        // The second drop replaces the input's files before .NET (a round trip away) handles the first.
        await _page.EvaluateAsync("""
            () => {
              const zone = document.querySelector("[data-testid=dropzone]");
              const drop = (...names) => {
                const transfer = new DataTransfer();
                for (const name of names) transfer.items.add(new File([new Uint8Array(1024)], name));
                zone.dispatchEvent(new DragEvent("drop", { dataTransfer: transfer, bubbles: true, cancelable: true }));
              };
              drop("a1.bin", "a2.bin", "a3.bin");
              drop("b1.bin");
            }
            """);

        foreach (var name in new[] { "a1.bin", "a2.bin", "a3.bin", "b1.bin" })
            await Expect(Upload(name)).ToHaveAttributeAsync("data-status", "Completed", new() { Timeout = 30_000 });
        await Expect(_page.GetByTestId("upload")).ToHaveCountAsync(4);
        Assert.Equal(4, _apiCalls.Count(c => c.StartsWith("start")));
    }

    /// <summary>Opt-in: set DIRECTUPLOAD_LARGE_FILE_GB (e.g. 3) to upload a file of that size.</summary>
    [SkippableLargeFileFact]
    public async Task Large_file_uploads()
    {
        var gib = long.Parse(Environment.GetEnvironmentVariable("DIRECTUPLOAD_LARGE_FILE_GB")!);
        var file = CreateFile("large.bin", gib * 1024 * MiB);
        await OpenAsync("server", "Server");

        await _page.GetByTestId("file-input").SetInputFilesAsync(file);

        var upload = Upload("large.bin");
        await Expect(upload).ToHaveAttributeAsync("data-status", "Completed", new() { Timeout = 60 * 60_000 });
        var meta = await App.S3.GetObjectMetadataAsync(SampleAppFixture.Bucket, await upload.GetByTestId("result-key").InnerTextAsync());
        Assert.Equal(gib * 1024 * MiB, meta.ContentLength);
    }
}

public sealed class SkippableLargeFileFactAttribute : FactAttribute
{
    public SkippableLargeFileFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DIRECTUPLOAD_LARGE_FILE_GB")))
            Skip = "Set DIRECTUPLOAD_LARGE_FILE_GB to run the large-file upload.";
        Timeout = 0;
    }
}
