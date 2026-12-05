# Roadmap

Deliberately out of scope so far (candidates for a later or Pro layer):

- **Azure Blob Storage**: different model (SAS URL + Put Block / Put Block List); would be a separate
  storage backend behind the same client.
- **Thumbnails, ready-made UI themes**.
- **Per-part checksums** (`x-amz-checksum-*` headers signed into the presigned URL). Would also let a
  resumed upload prove the file did not change since the first attempt.

Smaller ideas:

- Optional server-side `ListParts` check before `complete`.

Done in v0.2: pause/resume within a session, resume after a page reload, speed and ETA in
`UploadProgress`, net8.0 + net10.0 builds.

Done in v0.3: pause while offline, drop zone component.
