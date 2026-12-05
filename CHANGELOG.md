# Changelog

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
