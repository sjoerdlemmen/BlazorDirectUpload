# TASK_STATE — BlazorDirectUpload

v0.1.0 is public on GitHub (sjoerdlemmen/BlazorDirectUpload) and nuget.org (Trusted Publishing via
release.yml on a `v*` tag). v0.4.0 is released (tag v0.4.0, nuget.org); v0.4.1 is prepared.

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
- [x] Pushed; CI and Release (first run on the v7/v6 actions) green, both packages 0.3.0 on nuget.org

## v0.4 plan / status
- [x] Spike (2026-12-07): presigned part PUT with a signed checksum header against RustFS and R2.
      R2: SHA-256 part checksums 501 NotImplemented; CRC32 and Content-MD5 verified; ListParts returns no
      checksums on either. Chosen: CRC32, initiate with ChecksumAlgorithm CRC32, checksums on complete
- [x] Server: `PartChecksums` option, token `ck`, `checksumAlgorithm` on start, `checksums` on part-urls
      (signed `x-amz-checksum-crc32`), `checksum` per part on complete; 15 unit tests (67 on net8 + net10)
- [x] JS: streamed CRC32 (slicing-by-8, checked against zlib), per-part URL requests, header on PUT,
      400 retried in checksum mode, checksums in the resume record, resume re-checks stored parts
- [x] E2E: second sample instance with PartChecksums (ChecksumSampleAppFixture, E2ETestBase; collections
      run serially), 7 checksum tests (happy path Server + WASM, corrupted part refused by real storage
      and resent, other 400 fatal with its code, quick pause+resume, resume with an edited file);
      mutations (no resume check, no 400 retry) caught; full suite 33 + 1 skipped; checksum tests 7/7
      against R2 (test objects deleted afterwards)
- [x] Review fixes: only BadDigest (or unreadable body) retried, error code in part errors, cancel
      honoured during resume re-check, lock released on unknown algorithm, URL re-signed when a part's
      checksum changes, all checksums validated before presigning; docs: Blazor 0.4+ needed, resume
      re-read cost, file-change wording
- [x] README, design.md, roadmap.md, CHANGELOG (Unreleased)
- [x] Hands-on (2026-12-08, R2): 1 GiB with checksums 24 s vs 20 s without (5 MiB parts, opt-in
      `Large_file_uploads_with_checksums`); sample in the browser with PartChecksums on: 40 MiB, 3
      part-urls calls, CRC32 header per PUT, object `...-3` CRC32 and content verified; R2 cleaned up
- [x] Version 0.4.0, CHANGELOG 0.4.0 (2026-12-08); release commit + annotated tag v0.4.0 prepared locally
- [x] Pushed; Release workflow green, both packages 0.4.0 on nuget.org (2026-12-08)
- [x] CI on the release commit failed once: `Two_quick_drops_upload_every_file_once` dropped before the
      drop zone's listeners were attached (they are attached in an interop call after the render that
      enables the input). Drop tests now wait via `WaitUntilDropZoneAttachedAsync`; test-only fix.

## After v0.4 (Reddit feedback, 2026-12-20)
- [x] README security model: browser-supplied content type, HTML/SVG served from the app's origin
      (`image/*` includes SVG); separate domain, allowlist, key-policy override, attachment + nosniff
- [x] Components.Web minimum 8.0.0 / 10.0.16 (was 8.0.34 / 10.0.15). Not 10.0.0: Components.Forms pulls
      Microsoft.Extensions.Validation [10.0.0, 10.0.16) = GHSA-rqwp-67g9-2w53 (high, 2026-12-10), NU1903 is
      an error under TreatWarningsAsErrors. Sample bumped to 10.0.16 for the same advisory (10.0.15 was hit too)
- [x] Wildcard `AllowedContentTypes` was a prefix match, so `video/*` accepted `video/mp4, text/html`
      (browsers may take the last type; not verified against a browser). `StartAsync` now rejects (400)
      anything but one concrete media type (`IsSingleMediaType`: no comma, `MediaTypeHeaderValue.TryParse`,
      no `*`), before the key policy; 15 unit tests (83 on net8.0)
- [x] `DebugType embedded` + `ContinuousIntegrationBuild` on GitHub Actions; checked: PDB and Source Link
      in the DLL, `/_/` paths in a CI-style build
- [x] Version 0.4.1, CHANGELOG 0.4.1 (2026-12-20); release commit + annotated tag v0.4.1 prepared locally
- [ ] Sjoerd pushes main, then the tag; check the Release workflow and nuget.org
- [x] Verified on SDK 10.0.405 (after the .NET 10 SDK was repaired): solution builds with 0 warnings,
      unit tests 83/83 on net8.0 and net10.0, E2E 33 passed + 2 opt-in skipped against RustFS. Audit check:
      a net10.0 project on Components.Web 10.0.0 or 10.0.15 fails restore with NU1903 (Validation), 10.0.16 is clean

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
