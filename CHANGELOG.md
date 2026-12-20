# Changelog

## 0.4.1 (2026-12-20)

### Fixed
- **Security:** a wildcard in `AllowedContentTypes` was a prefix match, so `video/*` accepted
  `video/mp4, text/html`, which a browser may serve as HTML. `start` now refuses (400) a content type
  that is not one concrete media type: commas, wildcards and malformed values are rejected before any
  `IUploadKeyPolicy` runs, so custom policies are covered too.

### Changed
- DirectUpload.Blazor on net8.0 depends on `Microsoft.AspNetCore.Components.Web` 8.0.0 instead of
  8.0.34, so installing it no longer forces apps onto a newer patch. On net10.0 the minimum moves
  from 10.0.15 to 10.0.16: below that, Components.Web brings in a `Microsoft.Extensions.Validation`
  with a high-severity advisory (GHSA-rqwp-67g9-2w53).
- Both packages embed their PDB with Source Link, so you can step into the library while debugging.
- README, security model: the stored content type is the one the browser sends. Served from your
  own origin, an uploaded HTML or SVG file runs as your site; the README lists how to prevent that.

## 0.4.0 (2026-12-08)

### Added
- **Part checksums** (`DirectUploadOptions.PartChecksums`, off by default): the browser computes a
  CRC32 of every part, the server signs it into the part's presigned URL, and storage refuses a part
  whose bytes do not match. A part corrupted on the way is retried; a file that changed during the
  upload fails it instead of storing mixed content. A resumed upload re-reads the parts already in
  storage and sends again those that changed since the first attempt. Needs storage that supports
  `x-amz-checksum-crc32` on part uploads (AWS S3, Cloudflare R2, MinIO-style servers).

### Changed
- A failed part reports the storage error code when the response has one, e.g.
  `storage returned HTTP 400 (InvalidRequest)`.

### Upgrading
- `PartChecksums` needs DirectUpload.Blazor 0.4 or later in the browser; update both packages together.

## 0.3.0 (2026-12-05)

### Added
- **Pause while offline** (`DirectUploadClientOptions.PauseWhileOffline`, default on): when the browser
  goes offline an upload pauses instead of spending its retry attempts, and continues when the browser
  is back online. `UploadHandle.PauseReason` (`UploadPauseReason.User` / `Offline`) says why an upload
  is paused.
- **`<DirectUploadDropZone>`**: drop files on it or click to choose. Unstyled; `data-dragover` while
  files are dragged over it. Dropped files are checked against `accept` and `multiple`; the rest goes to
  `OnFilesRejected`.

### Fixed
- A resume that arrived just before the upload started waiting for it (for example while the pause was
  still being reported to .NET over a slow Blazor Server circuit) left the upload paused for good.
- Blazor Server: a callback into .NET made while the circuit was reconnecting was lost without an error.
  The upload no longer waits on those callbacks, the pause state is repeated with the progress, and the
  final result is sent again until .NET receives it, so `Completion` no longer hangs after a reconnect.
- Files picked or dropped while an `AutoStart` loop was still starting the previous selection no longer
  shift that loop (the new files uploaded twice, the old ones skipped).

### Changed
- `PauseAsync()` also works on an upload paused because the browser is offline; it then stays paused
  until `ResumeAsync()`.

### Upgrading
- With `PauseWhileOffline` on, an upload that would have failed after its retries while the browser was
  offline now shows `UploadStatus.Paused` until the connection is back. Set it to false for the old
  behaviour. A pause UI keyed on `Status == Paused` now also shows for offline pauses; check
  `PauseReason` to tell them apart.

## 0.2.0 (2026-12-05)

### Added
- **Pause and resume**: `UploadHandle.PauseAsync()` / `ResumeAsync()` and `UploadStatus.Paused`.
  Finished parts are kept; parts in flight are sent again.
- **Resume after a page reload** (opt-in `DirectUploadClientOptions.Resumable`, optional
  `ResumeScope`): picking the same file again continues the interrupted upload and sends only the
  missing parts. `DirectUploader.GetResumableUploadsAsync()` lists interrupted uploads,
  `DiscardResumableUploadAsync(id)` gives one up.
- Server endpoint `POST {prefix}/parts`: lists the stored parts of an upload (S3 `ListParts`).
- `UploadProgress.BytesPerSecond` and `EstimatedTimeRemaining`.
- `UploadHandle.IsActive` (running or paused).
- Both packages now ship net8.0 and net10.0 builds.
- The E2E suite can run against real storage from the sample's user secrets
  (`DIRECTUPLOAD_E2E_STORAGE=user-secrets`); it passes against Cloudflare R2.

### Changed
- `UploadHandle.StatusChanged` is raised on pause and resume too, not only when the upload ends.
- `CancelAsync()` also works while paused.
- The `start` response carries `expiresAt` (Unix seconds of the token expiry).

### Upgrading
- `Resumable` needs `DirectUpload.Server` 0.2 (the `parts` endpoint and `expiresAt`). Without it, a
  0.2 client works against a 0.1 server. Updating both together is simplest.
- Code that treated "status changed" as "upload finished" should check `UploadHandle.IsActive` or
  `Completion` instead.

## 0.1.0 (2026-10-17)

First release: presigned multipart uploads from Blazor WebAssembly, Server and Auto straight to
S3-compatible storage, with retry, 403 URL refresh, cancel and abort, and an HMAC-signed upload token.
