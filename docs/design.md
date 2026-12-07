# Design — BlazorDirectUpload

## Goal

Upload files of tens of GB from Blazor (WebAssembly, Server, Auto) directly to S3-compatible storage
via presigned multipart URLs. Bytes never touch the .NET server or WASM memory. Cancel cleans up,
expired URLs refresh transparently, and a permanently failing part fails the upload loudly.

## Components

```
DirectUpload.Server   (net8.0, net10.0)  DirectUploadService  ── IAmazonS3 (app-registered)
                                 UploadTokenSigner (HMAC-SHA256)
                                 PartSizing
                                 IUploadKeyPolicy / IUploadLifecycleHandler (extension points)
                                 MapDirectUpload: POST start | part-urls | parts | complete | abort
DirectUpload.Blazor   (net8.0, net10.0)  wwwroot/directUpload.js  (slicing, XHR PUT, retry, abort,
                                 pause/resume, resume records, progress + speed)
                                 DirectUploader → UploadHandle (Progress, Completion, Pause/Resume/CancelAsync)
                                 <DirectUploadInput>
src/Shared/Contracts.cs          wire DTOs, compiled into the server as internal types
```

## Verified APIs (AWSSDK.S3 4.0.104.4, ASP.NET Core 8 / Blazor)

All compiled against and exercised end-to-end, by the full Playwright suite, against RustFS (local, CI)
and Cloudflare R2 (2026-12-05, v0.2: including `ListParts` resume, abort, a 0-byte object and a 1 GiB
upload; run with `DIRECTUPLOAD_E2E_STORAGE=user-secrets`):

| Call | Notes |
|---|---|
| `InitiateMultipartUploadAsync(InitiateMultipartUploadRequest)` | `UploadId` from response |
| `GetPreSignedURLAsync(GetPreSignedUrlRequest { Verb = PUT, UploadId, PartNumber, Expires, Protocol })` | `Protocol` defaults to HTTPS; set HTTP for an `http://` ServiceURL |
| `CompleteMultipartUploadAsync(... PartETags = List<PartETag>)` | `PartETag.PartNumber` is `int?` in v4 |
| `GetObjectMetadataAsync(bucket, key)` | size verification after completion |
| `AbortMultipartUploadAsync(AbortMultipartUploadRequest)` | `NoSuchUpload` treated as already aborted |
| `ListPartsAsync(ListPartsRequest { MaxParts, PartNumberMarker })` | v0.2 resume; `PartNumberMarker` is a string, `NextPartNumberMarker` / `IsTruncated` / `Size` are nullable; `Parts` may be null |
| `InitiateMultipartUploadRequest { ChecksumAlgorithm = CRC32 }` | v0.4 part checksums; R2 ignores it (no algorithm in the response) |
| `GetPreSignedUrlRequest.Headers["x-amz-checksum-crc32"]` | v0.4; ends up in `X-Amz-SignedHeaders`, so the browser must send exactly that value |
| `PartETag { ChecksumCRC32 }` on complete | v0.4; RustFS checks it (`InvalidPart` on mismatch), R2 accepts and ignores it |
| `PutCORSConfigurationAsync` | v4 name for PutBucketCors (sample bootstrap) |
| `IJSRuntime.InvokeAsync<IJSObjectReference>("import", ...)` | JS isolation module from `_content/DirectUpload.Blazor/` |
| `ElementReference` passed to JS | arrives as the DOM element; `input.files[i]` read in JS |
| `DotNetObjectReference<UploadHandle>` + `[JSInvokable]` | progress / completed / failed / cancelled callbacks |

## Key decisions

1. **JS calls the upload endpoints itself** (fetch, `credentials: "same-origin"`), rather than .NET
   via `HttpClient`. Identical in all render modes; on Blazor Server the C# code runs on the server
   and would otherwise need its own base address and auth forwarding. 403 refresh needs no .NET
   round trip. Bearer-token apps pass headers through `DirectUploadClientOptions.Headers`.
2. **Completion is a callback, not an awaited JS promise.** Blazor Server's JS interop call timeout
   (1 minute by default) would cancel a long `InvokeAsync`. `start` returns at once; JS reports
   `OnCompleted` / `OnFailed` / `OnCancelled`, which drive a `TaskCompletionSource`.
3. **Upload state per id** (`Map<id, state>` in JS): own `AbortController`, own XHR set, own
   cancelled/fatal flags. Cancelling or failing one upload never touches another.
4. **Part URLs are fetched lazily in batches** (default 50) instead of all at start. A 50 GB file at
   10,000 parts would otherwise mean ~6 MB of URLs, many expired before use. With part checksums a URL
   is requested per part, after the part has been read (its checksum is signed into the URL).
5. **XHR for part PUTs**: `fetch` has no upload progress; XHR gives byte-level progress and the
   `ETag` via `getResponseHeader`.
6. **Stateless, tamper-proof token** instead of server state or prefix checks:
   `base64url(json{k,u,sub,n,ct,s,ps,pc,exp[,ck]}) + "." + base64url(HMACSHA256(key, json))`, compared
   with `CryptographicOperations.FixedTimeEquals`. `ck` (v0.4, `"crc32"`) is only written when the
   upload uses part checksums, so other tokens keep the v0.3 shape.
7. **Size enforcement at completion**: part count must equal the signed plan and the object size
   must equal the signed size (object deleted otherwise).
8. **Local storage: RustFS**, because the MinIO community images are no longer pullable. The code
   only speaks the S3 API.

9. **Targets net8.0 and net10.0** (v0.2). .NET 8 still has the widest install base; net10.0 is the
   current LTS and lets a .NET 10 app get a build against Components.Web 10.x. .NET 9 and 11 apps use
   the nearest lower build.

## Pause and resume (v0.2)

**Pause within a session.** `pause(id)` sets `paused` and, during the transfer phase, aborts the
controller and in-flight XHRs. Finished parts stay in `state.done`; aborted parts are not in it and are
sent again. The transfer loop treats a rejection with neither `cancelled` nor `fatal` set as a pause
(this also covers a resume that arrives while the workers are still unwinding), waits on a resume
promise, and runs the remaining parts with a fresh `AbortController`. Cancel while paused rejects that
promise and cleans up as usual. Pausing during `complete` is refused (`pause` returns false).
`fail()` ignores AbortErrors: the abort was done by whoever stopped the transfers, and stopping
again from an unwinding worker could abort the fresh controller of an upload that was already resumed.

**Resume after a reload (opt-in `Resumable`).** The browser cannot reopen a `File` after a reload
(storing it in IndexedDB copies the bytes in Chromium), so the user picks the file again and we match it:

1. `start` stores a record in `localStorage` (one key per upload, `directUpload:resume:v1:<id>`, so tabs
   never overwrite each other's records): fingerprint
   `endpoint|scope|name|size|lastModified`, token, plan, `expiresAt` (new field on the `start`
   response, so JS keeps treating the token as opaque).
2. A new upload of a file with a matching, unexpired record takes a Web Lock on the record, then calls
   `parts`. The server runs `ListParts` (paged, 1,000 per page) and returns only parts whose number and
   size fit the signed plan; the client skips those. Anything else is re-uploaded (same part number
   overwrites).
3. `parts` 400/404 (token expired or invalid, upload gone) drops the record and starts fresh; 403
   (another user's upload) leaves the record alone and starts fresh; anything else (401, 429, 5xx,
   offline) keeps the record and fails like `start` would. Cancelling during this check aborts the
   upload on the server and drops the record.
4. The record is removed when the upload completes, fails or is cancelled. Failures still abort.

Web Locks (`directUpload:<record id>`) keep two tabs, or two uploads in one page, from driving the same
multipart upload. Without Web Locks (insecure contexts) resume still works, single-tab.

Not verified on resume: that the bytes are the same as before. A changed file with the same name,
size and mtime would produce a mixed object of the right size. Per-part checksums (roadmap) would close this.

## Offline (v0.3)

`pauseWhileOffline` (default on) makes the upload pause itself with `pauseReason = "offline"`:

- on the window `offline` event, for every upload in the transfer phase (`start`, `parts` and
  `complete` are single requests that simply fail when offline);
- when a part PUT or a `part-urls` fetch fails at network level during the transfer phase while
  `navigator.onLine === false`. The failed attempt is not counted: the part starts again, with fresh
  attempts, after the pause.

On `online` only uploads paused for `"offline"` continue. `pause(id)` on an offline-paused upload
changes the reason to `"user"`, so it stays paused.

**The browser owns the pause state.** `OnProgress` carries it as a fourth argument (`null`, `"user"`,
`"offline"`) and .NET adopts it; the reporter repeats the callback every 5 s even when nothing changed.
There are no separate pause/resume callbacks: on Blazor Server a JS-to-.NET call made while the circuit
is disconnected is dropped without settling (`beginInvokeDotNetFromJS` does not handle the rejected
`connection.send`), and going offline is exactly when that happens. A repeated state repairs itself.

**Never await .NET in the upload's control flow.** Progress callbacks are fire and forget. The final
callback (`OnCompleted` / `OnFailed` / `OnCancelled`) is sent again every 5 s until it is answered (for
up to 5 minutes); the handle ignores repeats. `waitForResume` returns at once when the upload is no
longer paused, so a resume that lands before the loop starts waiting is not lost (it used to hang the
upload).

Playwright's offline emulation keeps the Blazor Server WebSocket open, so the E2E cannot reproduce a
dropped circuit; the points above rest on reading `blazor.web.js` (10.0.15).

Not covered: a network that is up but cannot reach storage (`navigator.onLine` stays true); the
`start` and `complete` calls are not retried and fail when offline.

## Drop zone (v0.3)

`<DirectUploadDropZone>` is a `<label>` around a visually hidden `<DirectUploadInput>`. JS
(`attachDropZone`) turns a drop into the same thing as picking files: the accepted files are put on the
input (`input.files = dataTransfer.files`) and a `change` event is dispatched, so the input's existing
flow (`OnFilesSelected`, `AutoStart`, `StartUploadAsync`) runs unchanged. Files are checked against
`accept` (`.ext`, `type/*`, exact type; invalid tokens ignored, as the picker does) and `multiple`;
folders are detected through `DataTransferItem.webkitGetAsEntry()`. Rejected files go to .NET through
`NotifyFilesRejected`. The drag state is a `data-dragover` attribute set in JS, so dragging causes no
.NET round trips.

**Selections are snapshots.** `DirectUploadInput` registers a `change` listener on its input
(`trackSelections`) that copies `input.files` the moment it changes. Its .NET change handler runs later
(on Blazor Server a round trip later), possibly after a second drop replaced the files; it takes the
snapshots in order (`selectFiles`, one per change event) and starts every file from its snapshot
(`start(..., selection)`). Without this, two quick drops uploaded the second set twice and the first
not at all. `DirectUploader.StartAsync` on a plain input still reads `input.files` directly.

## Part checksums (v0.4)

Opt-in on the server (`DirectUploadOptions.PartChecksums`), because the browser follows the server:
`start` answers `checksumAlgorithm: "crc32"` and the token records it (`ck`), so an upload keeps the
setting it was started with even if the option changes while it is in flight.

Flow per part: read the slice, compute its CRC32 (streamed, slicing-by-8, several hundred MB/s), ask
`part-urls` for that one part with `checksums: [crc]`, PUT with `x-amz-checksum-crc32: crc`. The server
puts the header in the presign request, so it is a **signed header**: a missing or different value is a
403 (`SignatureDoesNotMatch`), bytes that do not match the value a 400 (`BadDigest`). `complete` sends
each part's checksum (`PartETag.ChecksumCRC32`). The finished object has a composite CRC32 (`...-N`).

Why CRC32 and not SHA-256: measured 2026-12-07 with presigned part PUTs.

| | RustFS | Cloudflare R2 |
|---|---|---|
| `x-amz-checksum-sha256` | verified | **501 NotImplemented** |
| `x-amz-checksum-crc32` | verified | verified |
| `Content-MD5` | verified | verified |
| `ListParts` returns part checksums | no | no |

CRC32 is also what the AWS SDKs default to, and it can be computed while streaming, unlike
`crypto.subtle` digests, which need the whole part in memory. MD5 would need a JS implementation too
and gains nothing for detecting corruption.

**Resume.** Neither storage returns part checksums from `ListParts`, so the browser keeps them: the
resume record has `checksumAlgorithm` and `checksums[partNumber - 1]`, written with the progress. On
resume each listed part is read again; it is kept only when its CRC32 equals the stored one, otherwise
(file changed, or the part finished after the last save) it is sent again, overwriting it. This costs a
local read of the stored parts, not a transfer.

**Retry.** In checksum mode a 400 `BadDigest` on a part PUT (or a 400 whose error body cannot be read)
is retried with backoff: corruption on the way can be transient. Any other 400 code (e.g. storage that
does not support the header) is fatal at once. The URL and checksum stay the same, so a file that
changed after its part was read keeps failing and the upload fails, rather than storing a mix of old
and new content; Chromium often refuses to read a changed file in the first place (`NotReadableError`).
`UrlCache` remembers which checksum each URL was signed for and asks for a new URL when a part reads
differently.

**Resume cost.** The stored parts are re-read one by one before the transfer starts, without progress
callbacks; cancel is honoured after every part, pause once the transfer phase begins.

## Speed and time remaining (v0.2)

JS computes bytes per second over a sliding 5 s window of progress samples (0 until a second of data,
clamped at 0 when a retried part rewinds in-flight bytes) and sends it as the third `OnProgress`
argument. A 1 s heartbeat keeps the value honest when bytes stop flowing. Bytes skipped on resume are
in the first sample and never count as speed. `UploadProgress.EstimatedTimeRemaining` is derived in .NET.

## Retry and failure semantics (JS)

Per part, up to `MaxAttempts` (default 5):

| Outcome | Action |
|---|---|
| 2xx with ETag | done |
| 2xx without readable ETag | fatal immediately: CORS `ExposeHeaders: ["ETag"]` message |
| 403 | drop cached URL, fetch a fresh one via `part-urls`, retry immediately |
| network error, 408, 429, 5xx | exponential backoff (0.5 s, 1 s, 2 s, ... max 8 s), retry |
| 400 `BadDigest` with part checksums | same backoff, retry with the same checksum |
| other 4xx | fatal immediately |
| attempts exhausted | **throw** (never fall out of the loop silently) |

A fatal part error marks the upload failed, aborts all sibling XHRs (`AbortController` + `xhr.abort()`),
waits for the workers to unwind, calls `abort` on the server and reports `OnFailed`. As a final guard
`complete` is never called unless exactly `partCount` parts have an ETag.

## Part sizing

`PartSizing.Plan(size, preferred)`:
- `partSize = clamp(preferred, 5 MiB, 5 GiB)`
- if `ceil(size / partSize) > 10,000`: `partSize = ceil(ceil(size / 10,000) / 1 MiB) * 1 MiB`
- `partCount = size == 0 ? 1 : ceil(size / partSize)`
- sizes above 5 TiB are rejected

### Trace: 12 MiB file, part size 5 MiB

1. `start {size: 12582912}` → plan `partSize = 5242880`, `partCount = ceil(12/5) = 3`;
   `CreateMultipartUpload` → `uploadId`; token signed with `s=12582912, ps=5242880, pc=3`.
2. JS: 3 workers would be allowed (concurrency 4, capped at 3 parts). URL cache requests
   `part-urls [1,2,3]` once (batch 50, capped at partCount).
3. Slices: part 1 `[0, 5 MiB)`, part 2 `[5 MiB, 10 MiB)`, part 3 `[10 MiB, 12 MiB)` = 2 MiB
   (allowed: only the last part may be < 5 MiB).
4. Each PUT returns an ETag; progress = finished bytes + in-flight `loaded`, reported at most every 250 ms.
5. `complete {parts: [{1,e1},{2,e2},{3,e3}]}` → count 3 == pc → `CompleteMultipartUpload` → HEAD size
   12582912 == s → `{key, size, eTag}`.

### Edge cases

| Case | Plan | Behaviour (verified) |
|---|---|---|
| 0 bytes | 1 part of 0 bytes | one empty PUT, completes (unit + E2E) |
| exactly one part (≤ part size) | 1 part, last = size | unit |
| exact multiple (15 MiB / 5 MiB) | 3 parts, last = 5 MiB | unit |
| > 10,000 × part size (e.g. 100 GiB) | part size grows in whole MiB | unit, up to 5 TiB |
| 3 GiB (5 MiB parts, 615 parts) | | E2E (opt-in large-file test) |

## Render modes

The JS module and the callbacks are the same in every mode; only the .NET side's location differs.
Blazor Server receives at most 4 progress callbacks per second per upload over SignalR. E2E tests run
the happy path in Auto, Server and WebAssembly, and concurrent-cancel in Server and WebAssembly.
