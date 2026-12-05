# CLAUDE.md

BlazorDirectUpload: presigned S3 multipart uploads from Blazor (WebAssembly, Server, Auto) straight to
S3-compatible storage. Two NuGet packages: `DirectUpload.Server` and `DirectUpload.Blazor`.

## Ground rules

- Private hobby project, public MIT library. No code, knowledge or naming from work projects.
- Keep it generic: no app-specific key prefixes, entities or media types. Consumers plug those in via
  `IUploadKeyPolicy` and `IUploadLifecycleHandler`.
- Code, README, docs and commit messages in English. Discussion with the maintainer in Dutch.
- Ask first before anything outward-facing: tags, NuGet publishing, GitHub repo settings.
- Commit locally; the maintainer pushes (branches and tags) themselves.
- No Claude/Anthropic attribution in commits or PRs.
- Don't build roadmap items (`docs/roadmap.md`) unasked.
- `TASK_STATE.md` is the current state of work: update it when a step is done.
  `KICKOFF.md` is local and gitignored.

## Layout

- `src/DirectUpload.Server`: minimal-API endpoints (`MapDirectUpload`), HMAC upload token, S3 calls.
- `src/DirectUpload.Blazor`: `DirectUploader`, `UploadHandle`, options, and `wwwroot/directUpload.js`
  (the JS does the uploading; .NET drives it via interop).
- `src/Shared/Contracts.cs`: wire contract, compiled into the server only; the JS builds its JSON by hand.
- `samples/SampleApp`: Blazor Web App (Server + WASM client) used by the E2E tests.
- `tests/DirectUpload.Server.Tests` (unit), `tests/DirectUpload.E2E` (Playwright).
- `docs/design.md` holds design decisions; `CHANGELOG.md` the release notes.

## Build and test

```
docker compose up -d --wait                  # local S3-compatible storage (RustFS)
dotnet build BlazorDirectUpload.sln
dotnet test tests/DirectUpload.Server.Tests  # runs on net8.0 and net10.0
dotnet test tests/DirectUpload.E2E           # needs the storage above and Playwright Chromium
```

See the README for Playwright install, the large-file test and running E2E against real storage
(`DIRECTUPLOAD_E2E_STORAGE=user-secrets`).

## Things that bite

- Libraries target `net8.0;net10.0`. Build and test both; C# 14 APIs can bind differently on net8
  (e.g. `array.Reverse()` resolves to `MemoryExtensions.Reverse`; use `Enumerable.Reverse`).
- JS calls .NET by method name (`[JSInvokable]`); renaming a callback on one side breaks it silently.
  Wire JSON fields are matched by hand in `directUpload.js` and `Contracts.cs`.
- Completion is a .NET callback, not an awaited JS promise (Blazor Server's 1-minute interop timeout).
- The sample registers `AddDirectUploadClient` in both the server and the client `Program.cs`; keep
  their options in sync.
- Real storage credentials live only in the sample's user secrets, never in `appsettings*.json` or
  the repo.
