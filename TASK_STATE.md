# TASK_STATE — BlazorDirectUpload

v0.1.0 is public on GitHub (sjoerdlemmen/BlazorDirectUpload) and nuget.org (Trusted Publishing via
release.yml on a `v*` tag). v0.2.0 is released (tag v0.2.0, nuget.org).

## v0.2 plan / status
- [x] Libraries multi-target net8.0 + net10.0 (unit tests run on both); sample packages bumped past
      GHSA-g27p-qf6j-c96c (10.0.13 -> 10.0.15)
- [x] Server: `POST {prefix}/parts` (ListParts, paged, filtered to the signed plan), `expiresAt` on start
- [x] Client: pause/resume within a session, resume after reload (opt-in `Resumable`, `ResumeScope`,
      localStorage records + Web Locks), `GetResumableUploadsAsync` / `DiscardResumableUploadAsync`
- [x] Speed + ETA in `UploadProgress`
- [x] Sample: pause/resume buttons, speed/ETA, interrupted-uploads list with discard
- [x] E2E for pause, quick pause+resume, cancel while paused, resume after reload, discard (18 green, 2 full runs)
- [x] Independent review: fail() re-abort race, record removal on 401/429, per-record localStorage keys,
      versioned module path, cancel during resume check: all fixed
- [x] README, design.md, roadmap.md, CHANGELOG.md, version 0.2.0
- [x] Commit + push (7209ad5), CI green
- [x] Tag v0.2.0 pushed; Release workflow green; both packages 0.2.0 listed on nuget.org (2026-12-05)
- [x] Actions bumped to checkout@v7, setup-dotnet@v6, upload-artifact@v7 (Node.js 20 deprecation)
- [x] R2 verification (2026-12-05): full E2E suite (18 tests) + 1 GiB upload green against Cloudflare R2
      (bucket directupload-test, credentials in the sample's user secrets, run with
      DIRECTUPLOAD_E2E_STORAGE=user-secrets); test objects deleted afterwards
- [x] E2E fixture pins local storage via env vars, so R2 user secrets never leak into local/CI runs
- [x] Project CLAUDE.md (ground rules, layout, build/test, pitfalls); sample comment lists /parts

## v0.3 plan / status
- [x] Pause while offline (`PauseWhileOffline`, `UploadHandle.PauseReason`; pause state rides on `OnProgress`)
- [x] `<DirectUploadDropZone>` (drop or click, accept/multiple check, `OnFilesRejected`, `data-dragover`)
- [x] Fix: resume landing before `waitForResume` hung the upload; pause branch no longer awaits .NET
- [x] Review fixes: .NET callbacks never awaited (Blazor Server drops calls while reconnecting), final
      callback re-sent until answered, pause state repeated via OnProgress, selection snapshots per change
      event (two quick drops), offline pause only in the transfer phase, accept/folder nits
- [x] Sample uses the drop zone, shows offline pauses; E2E for offline (Server + WASM), user pause while
      offline, drop (Server + WASM), accept rejection, offline during last parts, two quick drops;
      full suite green twice (26 + 1 skipped)
- [x] README, design.md, roadmap.md, CHANGELOG (0.3.0, 2026-12-05), version 0.3.0
- [x] Committed (4bc4b19); release commit + annotated tag v0.3.0 prepared locally after go-ahead
- [ ] Sjoerd pushes main, then the tag; check the Release workflow (first run with the v7/v6 actions) and nuget.org

## Decisions
- MinIO official images are gone (Docker Hub + quay.io refuse anonymous pulls, MinIO CE retired). Using RustFS
  (S3-compatible, MinIO-style) in docker-compose. Code is provider-agnostic.
- JS calls the upload endpoints itself (fetch, same-origin cookies) instead of routing through .NET. Works the
  same in WASM/Server/Auto, no HttpClient/auth forwarding on Blazor Server, 403 refresh needs no .NET round trip.
- Part URLs are fetched lazily in batches (default 50), not all at start: keeps 10,000-part uploads cheap and
  URLs fresh.
- XHR instead of fetch for part PUTs: byte-level upload progress (fetch has none).
- Completion is a .NET callback, not an awaited JS promise: Blazor Server's JS interop call timeout (1 min)
  would kill long uploads.
- complete HEADs the object and deletes it if the size differs from the signed size.
- 0-byte files: one empty part. Verified against RustFS.
- Default part size 16 MiB.
- v0.2: resume is opt-in because a resumed upload keeps its original key (policy/OnStartedAsync do not run
  again). The user re-picks the file (no File in IndexedDB: Chromium copies the bytes). Server is the source of
  truth for stored parts (ListParts), not the browser. Failures still abort (not resumable).
- v0.2: targets net8.0 + net10.0, not net9.0 (EOL, uses the net8 build).
- `UploadStatus.Paused` is appended at the end of the enum so existing values keep their numbers.

## Blockers
- git push is blocked for Claude by the auto-mode classifier; Sjoerd pushes.
