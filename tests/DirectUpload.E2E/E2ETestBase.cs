using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace DirectUpload.E2E;

/// <summary>Per-test browser context, page and network bookkeeping shared by the E2E test classes.</summary>
public abstract class E2ETestBase(SampleAppFixture app) : IAsyncLifetime
{
    protected SampleAppFixture App { get; } = app;

    protected const long MiB = 1024 * 1024;
    protected readonly string _dir = Directory.CreateTempSubdirectory("directupload-e2e-").FullName;
    protected IBrowserContext _context = null!;
    protected IPage _page = null!;
    protected readonly ConcurrentQueue<string> _apiCalls = new();
    protected readonly ConcurrentDictionary<string, string> _keysByFile = new();
    protected readonly ConcurrentQueue<int> _partPuts = new();   // part numbers of every storage PUT the page sent
    protected readonly ConcurrentQueue<int> _partsStored = new(); // part numbers storage answered 200 for

    public async Task InitializeAsync()
    {
        _context = await App.Browser.NewContextAsync();
        _page = await _context.NewPageAsync();
        _page.Request += (_, r) =>
        {
            if (r.Method == "PUT" && StorageParts.IsMatch(r.Url)) _partPuts.Enqueue(PartNumber(r));
        };
        _page.Response += (_, r) =>
        {
            if (r.Request.Method == "PUT" && StorageParts.IsMatch(r.Url) && r.Status == 200) _partsStored.Enqueue(PartNumber(r.Request));
        };
        _page.Request += (_, r) =>
        {
            if (r.Url.Contains("/uploads/")) _apiCalls.Enqueue($"{r.Url[(r.Url.IndexOf("/uploads/") + 9)..]} {r.PostData}");
        };
        _page.Response += async (_, r) =>
        {
            if (!r.Url.EndsWith("/uploads/start") || !r.Ok) return;
            var request = JsonDocument.Parse(r.Request.PostData!).RootElement;
            var body = JsonDocument.Parse(await r.TextAsync()).RootElement;
            _keysByFile[request.GetProperty("fileName").GetString()!] = body.GetProperty("key").GetString()!;
        };
    }

    public async Task DisposeAsync()
    {
        await _context.DisposeAsync();
        Directory.Delete(_dir, recursive: true);
    }

    /// <summary>A DataTransfer in the page holding files whose bytes follow <see cref="PatternBytes"/>.</summary>
    protected Task<IJSHandle> DataTransferAsync(params (string Name, int Size)[] files) =>
        _page.EvaluateHandleAsync("""
            files => {
              const transfer = new DataTransfer();
              for (const [name, size] of files) {
                const bytes = new Uint8Array(size);
                for (let i = 0; i < size; i++) bytes[i] = (i * 31 + 7) & 255;
                transfer.items.add(new File([bytes], name));
              }
              return transfer;
            }
            """, files.Select(f => new object[] { f.Name, f.Size }).ToArray());

    protected static byte[] PatternBytes(int size)
    {
        var bytes = new byte[size];
        for (var i = 0; i < size; i++) bytes[i] = (byte)((i * 31 + 7) & 255);
        return bytes;
    }

    protected static readonly Regex StorageParts = new($@"/{Regex.Escape(SampleAppFixture.Bucket)}/.*[?&]partNumber=\d+");
    protected static readonly Dictionary<string, string> Cors = new() { ["Access-Control-Allow-Origin"] = "*" };

    protected static int PartNumber(IRequest request) =>
        int.Parse(Regex.Match(request.Url, @"[?&]partNumber=(\d+)").Groups[1].Value);

    protected Task SlowDownStorageAsync() => _page.RouteAsync(StorageParts, async route =>
    {
        await Task.Delay(1500);
        try
        {
            await route.ContinueAsync();
        }
        catch (PlaywrightException)
        {
            // The browser aborted the request (cancel) while we were holding it.
        }
    });

    /// <summary>
    /// Starts uploading <paramref name="file"/>, lets only <paramref name="storedParts"/> reach storage, then reloads
    /// the page mid-upload, as a user closing the tab would. Storage is back to normal afterwards.
    /// </summary>
    protected async Task InterruptAfterPartsAsync(string path, string expectedRenderer, string file, int[] storedParts)
    {
        using var release = new CancellationTokenSource();
        await _page.RouteAsync(StorageParts, async route =>
        {
            if (!storedParts.Contains(PartNumber(route.Request)))
            {
                try { await Task.Delay(Timeout.Infinite, release.Token); } catch (OperationCanceledException) { }
                try { await route.AbortAsync(); } catch (PlaywrightException) { }
                return;
            }
            try { await route.ContinueAsync(); } catch (PlaywrightException) { }
        });
        await OpenAsync(path, expectedRenderer);

        await _page.GetByTestId("file-input").SetInputFilesAsync(file);
        await WaitUntilAsync(() => storedParts.All(_partsStored.Contains), $"parts {string.Join(", ", storedParts)} stored");
        await Task.Delay(500); // let the page record them

        // Leave and reopen the page, as a reload would. Wait only for the commit: the old document's
        // part requests are still held by the route above until it is gone.
        await _page.GotoAsync($"{App.BaseUrl}/{path}", new() { WaitUntil = WaitUntilState.Commit });
        await _page.UnrouteAllAsync(new() { Behavior = UnrouteBehavior.IgnoreErrors });
        release.Cancel();
        await WaitUntilInteractiveAsync(expectedRenderer);
    }

    protected Task<int> ResumeRecordCountAsync() =>
        _page.EvaluateAsync<int>("Object.keys(localStorage).filter(k => k.startsWith('directUpload:resume:')).length");

    protected static async Task WaitUntilAsync(Func<bool> condition, string what, int timeoutSeconds = 30)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Timed out waiting for: {what}.");
            await Task.Delay(100);
        }
    }

    protected async Task OpenAsync(string path, string? expectedRenderer)
    {
        await _page.GotoAsync($"{App.BaseUrl}/{path}");
        await WaitUntilInteractiveAsync(expectedRenderer);
    }

    protected async Task WaitUntilInteractiveAsync(string? expectedRenderer)
    {
        await Expect(_page.Locator("[data-testid=file-input]:not([disabled])")).ToBeVisibleAsync(new() { Timeout = 60_000 });
        if (expectedRenderer is not null)
            await Expect(_page.GetByTestId("render-mode")).ToContainTextAsync(expectedRenderer);
    }

    /// <summary>
    /// The drop zone's listeners are attached in an interop call after the render that enables the input,
    /// so a drop right after <see cref="OpenAsync"/> can still go unseen. Probe with a dragenter until the
    /// zone reacts, then leave again.
    /// </summary>
    protected async Task WaitUntilDropZoneAttachedAsync()
    {
        await _page.WaitForFunctionAsync("""
            () => {
              const zone = document.querySelector("[data-testid=dropzone]");
              const transfer = new DataTransfer();
              transfer.items.add(new File([""], "probe"));
              zone.dispatchEvent(new DragEvent("dragenter", { dataTransfer: transfer, bubbles: true, cancelable: true }));
              const attached = zone.hasAttribute("data-dragover");
              zone.dispatchEvent(new DragEvent("dragleave", { dataTransfer: transfer, bubbles: true }));
              return attached;
            }
            """, null, new() { Timeout = 30_000 });
        await Expect(_page.GetByTestId("dropzone")).Not.ToHaveAttributeAsync("data-dragover", "");
    }

    protected async Task WaitForKeyAsync(string fileName)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!_keysByFile.ContainsKey(fileName))
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Upload of {fileName} never started.");
            await Task.Delay(100);
        }
    }

    protected ILocator Upload(string fileName) => _page.Locator($"[data-testid=upload][data-file='{fileName}']");

    protected string CreateFile(string name, long size)
    {
        var path = Path.Combine(_dir, name);
        using var stream = File.Create(path);
        var buffer = new byte[Math.Min(size, 4 * MiB)];
        for (long written = 0; written < size; written += buffer.Length)
        {
            Random.Shared.NextBytes(buffer);
            stream.Write(buffer, 0, (int)Math.Min(buffer.Length, size - written));
        }
        return path;
    }

    protected static string Sha256(Stream stream)
    {
        using (stream) return Convert.ToHexString(SHA256.HashData(stream));
    }

    protected static ILocatorAssertions Expect(ILocator locator) => Assertions.Expect(locator);
}
