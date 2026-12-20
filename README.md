# BlazorDirectUpload

Upload large files (up to tens of GB) from a Blazor app **straight from the browser to S3-compatible
object storage** (AWS S3, Cloudflare R2, MinIO-style servers, Backblaze B2, Wasabi) using presigned
multipart URLs. The bytes never pass through your .NET server and never enter WebAssembly memory.

- Works in Blazor **WebAssembly, Server and Auto** render modes
- Parallel part uploads with retry and exponential backoff
- Expired presigned URLs (HTTP 403) are refreshed transparently
- A part that keeps failing fails the whole upload **loudly** and cleans up the multipart upload
- Cancel aborts the multipart upload on the server; each upload has its own handle and state
- **Pause and resume**, and (opt-in) **resume after a page reload**: pick the same file again and only
  the missing parts are sent
- Live **speed and time remaining** on every progress update
- **Pauses by itself while the browser is offline** and continues when the connection is back,
  instead of burning its retries
- Optional **drop zone** (`<DirectUploadDropZone>`): drag and drop or click to choose, unstyled
- Optional **part checksums** (`PartChecksums`): storage verifies a CRC32 of every part, and a resumed
  upload sends again the parts whose content changed since the first attempt
- Targets **.NET 8 and .NET 10** (net8.0 and net10.0 builds in both packages)
- The full end-to-end suite passes against Cloudflare R2 as well as a local S3-compatible server
- Stateless, tamper-proof server: an HMAC-signed upload token binds key, upload id, user and size
- No UI opinion: a bare `<input type="file">` or an unstyled drop zone you style yourself

| Package | Use in |
|---|---|
| `DirectUpload.Server` | ASP.NET Core host: maps the `start` / `part-urls` / `parts` / `complete` / `abort` endpoints |
| `DirectUpload.Blazor` | Blazor components (server and WebAssembly project): JS module, `DirectUploader`, `<DirectUploadInput>`, `<DirectUploadDropZone>` |

## How it works

```
Browser (JS module)                    Your server (DirectUpload.Server)        Object storage
───────────────────                    ─────────────────────────────────        ──────────────
POST /uploads/start {name,type,size} ─▶ policy picks key, CreateMultipartUpload ─▶
                                     ◀─ {token, key, partSize, partCount}
POST /uploads/part-urls {token,[1..50]}▶ presign UploadPart URLs (no storage call)
                                     ◀─ [{partNumber, url}]
PUT part 1..n (4 in parallel) ─────────────────────────────────────────────────▶ stores part
                                     ◀───────────────────────────────────────── ETag
POST /uploads/complete {token,parts} ─▶ CompleteMultipartUpload, verify size ──▶
                                     ◀─ {key, size, eTag}
```

The `File` stays in JavaScript (`Blob.slice` per part). .NET only receives progress numbers and the
final result, throttled to 4 callbacks per second so Blazor Server's SignalR connection stays quiet.

## Quickstart

### 1. Server (the ASP.NET Core host)

```bash
dotnet add package DirectUpload.Server
```

```csharp
using Amazon.S3;

// Any IAmazonS3 works. Example for Cloudflare R2:
builder.Services.AddSingleton<IAmazonS3>(_ => new AmazonS3Client(
    builder.Configuration["R2:AccessKey"], builder.Configuration["R2:SecretKey"],
    new AmazonS3Config
    {
        ServiceURL = "https://<account-id>.r2.cloudflarestorage.com",
        ForcePathStyle = true,
        AuthenticationRegion = "auto",
        RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
        ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
    }));

builder.Services.AddDirectUpload(o =>
{
    o.BucketName = "my-bucket";
    o.SigningKey = builder.Configuration["DirectUpload:SigningKey"]!; // >= 32 bytes, keep secret
    o.MaxFileSize = 20L * 1024 * 1024 * 1024;                         // 20 GiB
});
builder.Services.AddDirectUploadClient(); // for prerendering and Server interactivity

// ...
app.MapDirectUpload("/uploads").RequireAuthorization();
```

### 2. Blazor (in the WebAssembly client project too, for WASM/Auto)

```bash
dotnet add package DirectUpload.Blazor
```

```csharp
builder.Services.AddDirectUploadClient();
```

```razor
@using DirectUpload.Blazor

<DirectUploadInput AutoStart="true" accept="video/*" OnUploadStarted="Track" />

@if (_upload is not null)
{
    <progress max="1" value="@_upload.Progress.Fraction"></progress>
    <span>@((_upload.Progress.BytesPerSecond / 1_048_576).ToString("0.0")) MiB/s,
          @(_upload.Progress.EstimatedTimeRemaining?.ToString(@"h\:mm\:ss") ?? "--") left</span>
    <button @onclick="_upload.PauseAsync">Pause</button>
    <button @onclick="_upload.ResumeAsync">Resume</button>
    <button @onclick="_upload.CancelAsync">Cancel</button>
    <p>@_message</p>
}

@code {
    private UploadHandle? _upload;
    private string? _message;

    private async Task Track(UploadHandle upload)
    {
        _upload = upload;
        upload.ProgressChanged += _ => InvokeAsync(StateHasChanged);
        upload.StatusChanged += _ => InvokeAsync(StateHasChanged);   // Running / Paused / finished
        try
        {
            var result = await upload.Completion;  // UploadResult(Key, Size, ETag)
            _message = $"Stored as {result.Key}";
        }
        catch (DirectUploadException ex) { _message = ex.Message; }      // failed, cleaned up
        catch (OperationCanceledException) { _message = "Cancelled"; }    // cancelled, cleaned up
    }
}
```

Prefer code over the component? Inject `DirectUploader` and call
`StartAsync(elementReference, fileIndex, options)` on any `<input type="file">`.

### Drop zone

`<DirectUploadDropZone>` takes the same parameters as `<DirectUploadInput>` and wraps a visually
hidden file input in a `<label>`, so files can be dropped on it or chosen with a click (or the
keyboard). It ships no styles: style the zone through its attributes, `[data-dragover]` while files
are dragged over it and `:focus-within` for keyboard focus.

```razor
<DirectUploadDropZone class="dropzone" AutoStart="true" OnUploadStarted="Track"
                      InputAttributes="_inputAttributes" OnFilesRejected="ShowRejected">
    Drop images here or click to choose
</DirectUploadDropZone>

@code {
    private readonly Dictionary<string, object> _inputAttributes = new() { ["accept"] = "image/*", ["multiple"] = true };

    private void ShowRejected(IReadOnlyList<SelectedFile> files) =>
        _message = $"Not uploaded: {string.Join(", ", files.Select(f => f.Name))}";
}
```

Dropped files are checked against the input's `accept` and `multiple`, the way the file picker would;
folders and files that do not fit are passed to `OnFilesRejected`. That check is a convenience, not
security: the server's key policy (`AllowedContentTypes`, `IUploadKeyPolicy`) decides what is stored.

Do **not** use Blazor's `InputFile` (or suite upload components) for this: they marshal bytes into .NET.

### Pause, resume and resume after a reload

`PauseAsync()` stops sending bytes; parts already stored stay in storage, parts in flight are sent
again on `ResumeAsync()`. The status is `UploadStatus.Paused` meanwhile, and `CancelAsync()` still
works.

When the browser goes offline while parts are being sent, uploads pause by themselves
(`PauseWhileOffline`, on by default) and continue when it is back online, so a flaky connection does not use up `MaxAttempts`. The handle then
shows `UploadStatus.Paused` with `PauseReason == UploadPauseReason.Offline`; `PauseAsync()` turns that
into an ordinary pause that stays until `ResumeAsync()`. This follows the browser's online/offline
signal: a network that is up but cannot reach storage still counts attempts, and the single `start`
and `complete` requests fail when offline. On Blazor Server the circuit is offline too, so the page
shows the pause only once it reconnects; the upload itself pauses and continues in the browser
regardless, and its final result is delivered once the circuit is back.

A reload, a closed tab or a crashed browser normally loses the upload. Turn on `Resumable` and the
upload continues where it stopped when the user picks **the same file** again (same name, size and
last-modified time); the browser cannot reopen a file by itself.

```csharp
builder.Services.AddDirectUploadClient(o =>
{
    o.Resumable = true;
    o.ResumeScope = "user-42";   // optional: keep users (or target folders) apart on a shared browser
});
```

- The upload token is kept in `localStorage` until the upload completes, fails, is cancelled or the
  token expires (`TokenLifetime`, default 24 hours). On resume the server lists the parts already in
  storage (`POST {prefix}/parts`, S3 `ListParts`); only those matching the signed plan are skipped.
- A resumed upload goes to the **object key chosen when it was first started**; the key policy and
  `OnStartedAsync` do not run again. If the same file can go to different places in your app, set
  `ResumeScope` per place.
- Show what can be continued with `DirectUploader.GetResumableUploadsAsync()` and give one up with
  `DiscardResumableUploadAsync(id)` (aborts it on the server). Uploads running in another tab are not
  listed; Web Locks keep two tabs from resuming the same upload.
- A **failed** upload is aborted as before and cannot be resumed.
- Without `PartChecksums`, resume trusts that a file with the same name, size and last-modified time
  has the same content. With it, the parts already in storage are read again and checked (below).

### Part checksums

```csharp
builder.Services.AddDirectUpload(o =>
{
    // ...
    o.PartChecksums = true;
});
```

The browser computes a CRC32 of every part before it is sent. The server signs it into that part's
presigned URL and the browser sends it as `x-amz-checksum-crc32`, so storage refuses a part whose bytes
do not match (`400 BadDigest`), for example because they were corrupted on the way; such a part is
retried. A file that changes while it is being uploaded fails the upload (storage refuses the part, or
the browser already refuses to read the changed file) instead of storing a mix of old and new content.
The finished object carries a composite CRC32 (`HeadObject` with `ChecksumMode = ENABLED`; verified on
R2 and RustFS).

- With `Resumable`, the checksums are kept in the resume record. A resumed upload first reads the
  parts that are already in storage again (locally; no progress is reported meanwhile), and sends again
  those whose checksum no longer matches the file.
- Part URLs are requested one part at a time, once its checksum is known (`UrlBatchSize` does not
  apply). Reading a part for its checksum is fast (several hundred MB/s) and streams, so no part is
  held in memory.
- The storage must support `x-amz-checksum-crc32` on part uploads. Verified with Cloudflare R2 and
  RustFS (MinIO-style); AWS S3 documents it. Cloudflare R2 does **not** support SHA-256 part checksums,
  which is why this is CRC32. The bucket CORS rule must allow the header; `AllowedHeaders: ["*"]` (as
  below) does.
- Off by default. Switching it on applies to uploads started afterwards. The browser must run
  DirectUpload.Blazor 0.4 or later; an older client gets a 400 on its first `part-urls` request.

## Bucket CORS

Browsers PUT directly to the bucket, so the bucket needs a CORS rule that allows `PUT` from your
origin **and exposes the `ETag` header**. Without `ExposeHeaders: ["ETag"]` the browser cannot read
part ETags and the upload fails with a message pointing here.

**AWS S3** (`aws s3api put-bucket-cors --bucket my-bucket --cors-configuration file://cors.json`):

```json
{
  "CORSRules": [
    {
      "AllowedOrigins": ["https://app.example.com", "https://localhost:7171"],
      "AllowedMethods": ["PUT"],
      "AllowedHeaders": ["*"],
      "ExposeHeaders": ["ETag"],
      "MaxAgeSeconds": 3600
    }
  ]
}
```

**Cloudflare R2** (dashboard → bucket → Settings → CORS policy):

```json
[
  {
    "AllowedOrigins": ["https://app.example.com", "https://localhost:7171"],
    "AllowedMethods": ["PUT"],
    "AllowedHeaders": ["*"],
    "ExposeHeaders": ["ETag"],
    "MaxAgeSeconds": 3600
  }
]
```

**MinIO-style / other S3-compatible servers:** apply the AWS rule above with `PutBucketCors`
(AWSSDK: `PutCORSConfigurationAsync`). The sample app does this on startup in Development.

Remember the exact origins you develop on (scheme, host **and** port).

## Bucket lifecycle: abort incomplete uploads

An upload that is never completed or aborted (closed tab, crashed browser, lost network) leaves its
parts in the bucket, where they are billed but invisible in normal listings. Add a lifecycle rule:

**AWS S3** (`aws s3api put-bucket-lifecycle-configuration --bucket my-bucket --lifecycle-configuration file://lifecycle.json`):

```json
{
  "Rules": [
    {
      "ID": "abort-incomplete-multipart-uploads",
      "Status": "Enabled",
      "Filter": {},
      "AbortIncompleteMultipartUpload": { "DaysAfterInitiation": 3 }
    }
  ]
}
```

**Cloudflare R2:** bucket → Settings → Object lifecycle rules → add a rule that aborts incomplete
multipart uploads after N days (check whether your bucket already has the default 7-day rule).

**Other servers:** use their equivalent of `AbortIncompleteMultipartUpload`.

## Security model

- **The client never chooses the object key.** `IUploadKeyPolicy` decides it (default:
  `{KeyPrefix}{guid}/{sanitized-file-name}`) and can reject uploads by type, size or user.
- **Stateless but tamper-proof.** `start` returns a token containing key, upload id, user id, file
  name, content type, size, part plan and expiry, signed with HMAC-SHA256 (`SigningKey`). Follow-up
  calls send only the token; a modified token, an expired token or a token used by another user is
  rejected.
- **Size is enforced.** `MaxFileSize` is checked at start; at completion the object size is compared
  with the signed size and the object is deleted on mismatch.
- **Resume tokens live in the browser.** With `Resumable` on, the token sits in `localStorage` for
  its lifetime. It is still bound to the user who started the upload, so another user on the same
  browser cannot continue it; script running on your origin can read it, as it can read the page.
- **Presigned URLs are narrow.** Each URL permits one `PUT` of one part of one upload, for
  `UrlExpiry` (default 1 hour). URLs are requested in batches as the upload progresses; with
  `PartChecksums` one at a time, each also bound to the CRC32 of its part's content.
- **The content type comes from the browser.** It is stored as the object's `Content-Type`, and
  storage sends it back when the object is downloaded. `start` refuses anything but one concrete
  media type (no lists such as `video/mp4, text/html`, no wildcards), before any key policy runs;
  beyond that, every type is accepted by default. If uploads
  are served from your app's own origin (a CDN path or proxy on your domain), an uploaded `text/html`
  page runs as your site: it can call your API with the user's cookies and read `localStorage`,
  resume tokens included. The same goes for `image/svg+xml`, `application/xhtml+xml` and XML types,
  which can carry script. Serve uploads from a separate domain, ideally a different registrable
  domain (`example-usercontent.com`, not a subdomain of your site). Where you cannot, restrict
  `AllowedContentTypes` (note that `image/*` includes `image/svg+xml`; the option is applied by the
  default key policy only, so a custom `IUploadKeyPolicy` must check types itself) or store a safe
  type from your key policy (`UploadKeyDecision.Allow(key, "application/octet-stream")`), and serve
  downloads with `Content-Disposition: attachment` and `X-Content-Type-Options: nosniff`.
- **Authorization is yours.** Chain `.RequireAuthorization(...)` on `MapDirectUpload`. Endpoints take
  JSON bodies only, so cross-site form posts cannot reach them; cookies are sent `same-origin`.
  Bearer-token apps pass headers via `DirectUploadClientOptions.Headers`.
- `SigningKey` must be at least 32 bytes. Rotating it invalidates uploads in flight.

## Extension points

```csharp
public sealed class PerUserKeys : IUploadKeyPolicy
{
    public ValueTask<UploadKeyDecision> DecideAsync(UploadRequestContext ctx, CancellationToken ct) =>
        ValueTask.FromResult(ctx.UserId == ""
            ? UploadKeyDecision.Reject("Sign in to upload.")
            : UploadKeyDecision.Allow($"users/{ctx.UserId}/{Guid.NewGuid():N}/{DefaultUploadKeyPolicy.SanitizeFileName(ctx.FileName)}"));
}

public sealed class SaveToDatabase(MyDbContext db) : IUploadLifecycleHandler
{
    public async Task OnCompletedAsync(UploadCompletedContext ctx, CancellationToken ct)
    {
        db.Files.Add(new StoredFile { Key = ctx.Key, Size = ctx.Size, Owner = ctx.UserId });
        await db.SaveChangesAsync(ct);
    }
}

builder.Services.AddSingleton<IUploadKeyPolicy, PerUserKeys>();
builder.Services.AddScoped<IUploadLifecycleHandler, SaveToDatabase>();
builder.Services.AddDirectUpload(o => { /* ... */ });
```

`OnStartedAsync` and `OnAbortedAsync` are available too; all hooks are optional.

## Options

| Server (`DirectUploadOptions`) | Default | |
|---|---|---|
| `BucketName` | (required) | |
| `SigningKey` | (required) | at least 32 bytes |
| `PartSize` | 16 MiB | raised to the 5 MiB S3 minimum, and grown automatically so a file never needs more than 10,000 parts |
| `MaxFileSize` | 50 GiB | hard ceiling 5 TiB (S3 limit) |
| `UrlExpiry` | 1 hour | per presigned part URL; expired URLs are refreshed |
| `TokenLifetime` | 24 hours | longest an upload may take |
| `KeyPrefix` | `uploads/` | default key policy |
| `AllowedContentTypes` | any | default key policy; supports `video/*`; see [Security model](#security-model) |
| `UserIdResolver` | NameIdentifier claim → identity name → `""` | the id tokens are bound to |
| `PartChecksums` | false | storage verifies a CRC32 of every part; resume re-checks stored parts (see [Part checksums](#part-checksums)) |

| Client (`DirectUploadClientOptions`) | Default | |
|---|---|---|
| `Endpoint` | `uploads` | relative to the document base URI |
| `Concurrency` | 4 | parallel part uploads |
| `MaxAttempts` | 5 | per part; then the upload fails and is aborted |
| `ProgressIntervalMs` | 250 | progress callbacks into .NET at most 4×/s |
| `UrlBatchSize` | 50 | part URLs per `part-urls` request (one per request with `PartChecksums`) |
| `Headers` | none | extra headers for the endpoint calls (not sent to storage) |
| `Resumable` | false | continue an interrupted upload when the same file is picked again |
| `ResumeScope` | none | separates resumable uploads, e.g. per user or target folder |
| `PauseWhileOffline` | true | pause while the browser is offline instead of spending retries; continue when it is back |

## Running the sample and the tests

```bash
docker compose up -d                       # S3-compatible storage on :9000 (RustFS, see below)
dotnet run --project samples/SampleApp/SampleApp
# open http://localhost:5212  (Auto), /server, /wasm

dotnet test tests/DirectUpload.Server.Tests
pwsh tests/DirectUpload.E2E/bin/Debug/net10.0/playwright.ps1 install chromium
dotnet test tests/DirectUpload.E2E        # Playwright: render modes, cancel, pause, offline, drop zone, resume after reload, 403 refresh, failures
DIRECTUPLOAD_LARGE_FILE_GB=3 dotnet test tests/DirectUpload.E2E --filter Large_file
```

To run the same E2E suite against real storage (verified with Cloudflare R2), put its settings in the
sample's user secrets (`Storage:ServiceUrl` without a bucket path, `Storage:AccessKey`, `Storage:SecretKey`,
`Storage:Bucket`, `Storage:Region`, `Storage:EnsureBucket=false`), allow `PUT` from `http://localhost:5212`
with `ExposeHeaders: ["ETag"]` in the bucket CORS rule, and run with `DIRECTUPLOAD_E2E_STORAGE=user-secrets`.
Completed test objects stay under `sample/` in that bucket.

The official MinIO community images are no longer published, so `docker-compose.yml` uses
[RustFS](https://github.com/rustfs/rustfs), an S3-compatible server with the same API. The library
itself is provider-agnostic.

## Releasing

Pushing a tag `vX.Y.Z` runs `.github/workflows/release.yml`: full build and tests, then
`dotnet pack` with the tag as version and a push to nuget.org via
[Trusted Publishing](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing) (no stored API key).

## Limitations

See [docs/roadmap.md](docs/roadmap.md): no Azure Blob Storage, no thumbnails or ready-made UI themes.
Without `PartChecksums`, a resumed upload trusts that a file with the same name, size and
last-modified time has the same content (the final size check still applies).

Changes per version: [CHANGELOG.md](CHANGELOG.md).

## License

MIT, see [LICENSE](LICENSE).
