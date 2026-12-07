// DirectUpload: browser -> S3-compatible storage via presigned multipart URLs.
//
// The File object never leaves JavaScript: .NET only sees file metadata,
// progress numbers and the final result. Every upload has its own state
// (keyed by id), so cancelling, pausing or failing one upload never touches another.
//
// Resume after a page reload (opt-in, config.resumable): the upload token is kept in
// localStorage (one key per upload) together with a fingerprint of the file. When the same file is picked again, the
// server lists the parts already in storage ("parts") and only the missing ones are sent.
//
// Offline (config.pauseWhileOffline, default on): when the browser reports it went offline, or a
// transfer fails while it is offline, the upload pauses itself instead of spending its retries,
// and continues when the browser is back online. A pause by the app is never lifted automatically.
//
// Callbacks into .NET are never awaited by the upload itself: on Blazor Server a call made while the
// circuit is disconnected is lost and never settles (see notify and deliver).
//
// Part checksums (server option PartChecksums; "start" answers checksumAlgorithm "crc32"): every part's
// CRC32 is computed here before its URL is requested, signed into that URL by the server and sent as
// x-amz-checksum-crc32, so storage refuses bytes that differ from what was read. The checksums are kept
// in the resume record; a resumed upload re-reads the parts already in storage and sends again those
// whose checksum changed (the file was modified since the first attempt).

const uploads = new Map();
const STORE_PREFIX = "directUpload:resume:v1:";
const LOCK_PREFIX = "directUpload:";
const SPEED_WINDOW_MS = 5000;
const HEARTBEAT_MS = 1000;
const RESEND_STATE_MS = 5000; // progress (with the pause state) is repeated this often even when unchanged
const FINAL_CALLBACK_RETRY_MS = 5000;
const FINAL_CALLBACK_GIVE_UP_MS = 5 * 60_000;
const KEPT_SELECTIONS = 8;

export function getFiles(input) {
  return Array.from(input?.files ?? [], describe);
}

// A selection is a snapshot of input.files, taken by the input's own "change" listener the moment the
// files change. .NET's change handler runs later (on Blazor Server a round trip later), possibly after
// the next drop already replaced input.files; it takes the snapshots in order, one per change event.
// Starting from a snapshot also keeps a loop that starts every file correct while new files arrive.
const selections = new WeakMap(); // input -> Map(token -> File[])
const unclaimed = new WeakMap(); // input -> File[][] (snapshots not yet taken by selectFiles)
let lastSelection = 0;

export function trackSelections(input) {
  if (!input || unclaimed.has(input)) return;
  unclaimed.set(input, []);
  input.addEventListener("change", () => {
    const queue = unclaimed.get(input);
    queue.push(Array.from(input.files ?? []));
    while (queue.length > KEPT_SELECTIONS) queue.shift();
  });
}

export function selectFiles(input) {
  const files = unclaimed.get(input)?.shift() ?? Array.from(input?.files ?? []);
  const token = ++lastSelection;
  let kept = selections.get(input);
  if (!kept) selections.set(input, (kept = new Map()));
  kept.set(token, files);
  while (kept.size > KEPT_SELECTIONS) kept.delete(kept.keys().next().value);
  return { token, files: files.map(describe) };
}

function describe(file) {
  return { name: file.name, size: file.size, contentType: file.type || "" };
}

// ---- drop zone --------------------------------------------------------------------------

const dropZones = new WeakSet();

/**
 * Makes `zone` accept dropped files for `input`: the dropped files that pass the input's `accept` and
 * `multiple` become the input's files and a "change" event follows, exactly as if they were picked.
 * Files that do not pass (and folders) are reported to `dotnetRef.NotifyFilesRejected`. While files are
 * dragged over the zone it carries a `data-dragover` attribute; nothing else is styled.
 */
export function attachDropZone(zone, input, dotnetRef) {
  if (!zone || !input || dropZones.has(zone)) return;
  dropZones.add(zone);
  let depth = 0; // dragenter/dragleave also fire when moving between child elements
  const carriesFiles = (e) => Array.from(e.dataTransfer?.types ?? []).includes("Files");
  const reset = () => {
    depth = 0;
    zone.removeAttribute("data-dragover");
  };

  zone.addEventListener("dragenter", (e) => {
    if (!carriesFiles(e)) return;
    e.preventDefault();
    depth++;
    if (!input.disabled) zone.setAttribute("data-dragover", "");
  });
  zone.addEventListener("dragover", (e) => {
    if (!carriesFiles(e)) return;
    e.preventDefault(); // required for the drop event to fire
    e.dataTransfer.dropEffect = input.disabled ? "none" : "copy";
  });
  zone.addEventListener("dragleave", (e) => {
    if (!carriesFiles(e)) return;
    if (--depth <= 0) reset();
  });
  zone.addEventListener("drop", (e) => {
    if (!carriesFiles(e)) return;
    e.preventDefault(); // otherwise the browser opens the file
    reset();
    if (input.disabled) return;

    const dropped = droppedFiles(e.dataTransfer);
    const accepted = [];
    const rejected = [];
    for (const { file, isDirectory } of dropped) {
      const fits = !isDirectory && matchesAccept(file, input.accept) && (input.multiple || accepted.length === 0);
      (fits ? accepted : rejected).push(file);
    }
    if (rejected.length > 0) {
      dotnetRef?.invokeMethodAsync("NotifyFilesRejected", rejected.map(describe)).catch((err) =>
        console.warn("DirectUpload: NotifyFilesRejected callback failed", err)
      );
    }
    if (accepted.length === 0) return;

    const transfer = new DataTransfer();
    for (const file of accepted) transfer.items.add(file);
    input.files = transfer.files;
    input.dispatchEvent(new Event("input", { bubbles: true }));
    input.dispatchEvent(new Event("change", { bubbles: true }));
  });
}

function droppedFiles(dataTransfer) {
  const files = Array.from(dataTransfer?.files ?? []);
  // dataTransfer.files lists a dropped folder as a File that cannot be read; the items say what it is.
  const entries = Array.from(dataTransfer?.items ?? [])
    .filter((item) => item.kind === "file")
    .map((item) => item.webkitGetAsEntry?.() ?? null);
  const aligned = entries.length === files.length;
  return files.map((file, i) => ({
    file,
    // Without matching items, fall back to what a folder looks like: no type and a block-sized "size".
    isDirectory: aligned ? !!entries[i]?.isDirectory : file.type === "" && file.size % 4096 === 0,
  }));
}

/**
 * The rules of the `accept` attribute: ".ext", "type/*" or an exact media type. Invalid tokens are
 * ignored, and without a valid token everything is accepted, as the file picker does.
 */
function matchesAccept(file, accept) {
  const tokens = (accept ?? "")
    .split(",")
    .map((t) => t.trim().toLowerCase())
    .filter((t) => t.startsWith(".") || t.includes("/"));
  if (tokens.length === 0) return true;
  const name = file.name.toLowerCase();
  const type = (file.type || "").toLowerCase();
  return tokens.some((t) =>
    t.startsWith(".") ? name.endsWith(t) : t.endsWith("/*") ? type.startsWith(t.slice(0, -1)) : type === t
  );
}

export function start(id, input, fileIndex, config, dotnetRef, selection) {
  const files = selection ? selections.get(input)?.get(selection) : input?.files;
  if (!files) throw new Error("The selected files are no longer available; pick them again.");
  const file = files[fileIndex];
  if (!file) throw new Error(`No file selected at index ${fileIndex}.`);
  if (uploads.has(id)) throw new Error(`Upload ${id} is already running.`);

  const state = {
    id,
    file,
    config,
    dotnetRef,
    endpoint: endpointUrl(config.endpoint),
    controller: new AbortController(),
    xhrs: new Set(),
    cancelled: false,
    fatal: null,
    paused: false,
    pauseReason: null, // "user" | "offline" while paused
    resumeWaiter: null,
    phase: "starting", // starting | transfer | completing
    token: null,
    plan: null, // { partSize, partCount }
    checksum: null, // "crc32" when the server wants part checksums
    done: new Map(), // partNumber -> { eTag, size, checksum }
    record: null, // resume record, when resumable
    releaseLock: null,
  };
  uploads.set(id, state);
  watchNetwork();

  run(state).finally(() => {
    uploads.delete(id);
    state.releaseLock?.();
  });
  return { name: file.name, size: file.size, contentType: file.type || "" };
}

export function cancel(id) {
  const state = uploads.get(id);
  if (!state) return false;
  state.cancelled = true;
  stopTransfers(state);
  state.resumeWaiter?.reject(stopped());
  return true;
}

/**
 * Stops sending bytes but keeps the multipart upload and every finished part. Pausing an upload that
 * paused itself while offline makes it the app's pause: it then stays paused when the network returns.
 */
export function pause(id) {
  const state = uploads.get(id);
  if (!state) return false;
  if (state.paused && state.pauseReason === "offline" && !state.cancelled && !state.fatal) {
    state.pauseReason = "user";
    return true;
  }
  return holdUpload(state, "user");
}

export function resume(id) {
  const state = uploads.get(id);
  return !!state && continueUpload(state);
}

function holdUpload(state, reason) {
  if (state.cancelled || state.fatal || state.paused || state.phase === "completing") return false;
  state.paused = true;
  state.pauseReason = reason;
  if (state.phase === "transfer") stopTransfers(state);
  return true;
}

function continueUpload(state) {
  if (!state.paused || state.cancelled) return false;
  state.paused = false;
  state.pauseReason = null;
  // Only pause aborts during the transfer phase; a pause before it left the controller (and any
  // start/parts fetch tied to it) alive, and replacing it would make that fetch uncancellable.
  if (state.controller.signal.aborted) state.controller = new AbortController();
  const waiter = state.resumeWaiter;
  state.resumeWaiter = null;
  waiter?.resolve();
  return true;
}

// ---- offline ----------------------------------------------------------------------------

let watchingNetwork = false;

function watchNetwork() {
  if (watchingNetwork) return;
  watchingNetwork = true;
  window.addEventListener("offline", () => {
    for (const state of uploads.values()) pauseForOffline(state);
  });
  window.addEventListener("online", () => {
    for (const state of uploads.values()) {
      if (state.paused && state.pauseReason === "offline") continueUpload(state);
    }
  });
}

/**
 * Pauses the upload because the network is gone. Only during the transfer phase: start, parts and
 * complete are single requests that fail plainly when offline. .NET learns the pause state from the
 * progress callback, which also repairs it after a lost callback.
 */
function pauseForOffline(state) {
  return state.phase === "transfer" && !!state.config.pauseWhileOffline && holdUpload(state, "offline");
}

/**
 * A request of the transfer phase failed at the network level. While the browser says it is offline
 * that is no reason to spend retries: pause (if not paused already) and let "online" continue.
 */
function offlineDuringTransfer(state) {
  if (state.phase !== "transfer" || !state.config?.pauseWhileOffline || navigator.onLine !== false) return false;
  pauseForOffline(state);
  return !!state.paused;
}

/** Interrupted resumable uploads for this endpoint and scope that no tab is working on. */
export async function listResumable(endpoint, scope) {
  const href = endpointUrl(endpoint).href;
  const held = await heldLocks();
  for (const s of uploads.values()) if (s.record) held.add(LOCK_PREFIX + s.record.id); // also without Web Locks
  return store
    .list()
    .filter((r) => r.endpoint === href && r.scope === (scope ?? "") && !held.has(LOCK_PREFIX + r.id))
    .map((r) => ({
      id: r.id,
      fileName: r.fileName,
      size: r.size,
      bytesUploaded: r.uploadedBytes ?? 0,
      startedAt: r.createdAt,
      expiresAt: r.expiresAt * 1000,
    }));
}

/** Aborts an interrupted upload on the server and forgets it. */
export async function discardResumable(id, config) {
  const record = store.get(id);
  if (!record) return false;
  const release = await tryLock(LOCK_PREFIX + id);
  if (!release) throw new Error("This upload is running and cannot be discarded; cancel it instead.");
  try {
    const ctx = { endpoint: new URL(record.endpoint), config, controller: new AbortController() };
    try {
      await api(ctx, "abort", { token: record.token });
    } catch (err) {
      // An expired or invalid token (400) or a vanished upload (404) leaves nothing to clean up but
      // the record. Anything else (401, 403, 5xx, offline) keeps it so it can be retried.
      if (!isGone(err)) throw err;
    }
    store.remove(id);
    return true;
  } finally {
    release();
  }
}

async function run(state) {
  let result;
  try {
    result = await upload(state);
  } catch (err) {
    stopTransfers(state);
    const abortError = state.token ? await abortOnServer(state) : null;
    forget(state);
    if (state.cancelled) {
      deliver(state, "OnCancelled", abortError);
    } else {
      const message = state.fatal?.message ?? err?.message ?? String(err);
      deliver(state, "OnFailed", message, abortError);
    }
    return;
  }
  forget(state);
  deliver(state, "OnCompleted", result);
}

async function upload(state) {
  const { file } = state;
  if (!(state.config.resumable && (await tryResume(state)))) await startNew(state);
  throwIfStopped(state);

  const { partCount } = state.plan;
  const urls = new UrlCache(state, partCount);
  const loaded = new Map(); // partNumber -> bytes sent so far (in-flight parts)
  const progress = new ProgressReporter(state, file.size, () => {
    let bytes = 0;
    for (const p of state.done.values()) bytes += p.size;
    for (const v of loaded.values()) bytes += v;
    return bytes;
  });

  state.phase = "transfer";
  try {
    progress.flush(); // a resumed upload starts at the bytes already in storage
    for (;;) {
      if (state.paused) {
        progress.pause();
        progress.flush(); // tells .NET why it is paused; not awaited, see notify()
        await waitForResume(state);
        progress.resume();
      }
      try {
        await transferParts(state, urls, loaded, progress);
      } catch (err) {
        loaded.clear();
        // Only cancel, a fatal part error and pause abort transfers. Neither of the first two
        // happened, so this was a pause, possibly already resumed while the workers unwound.
        if (!state.cancelled && !state.fatal) {
          if (!state.paused && state.controller.signal.aborted) {
            // Cannot happen (resume always leaves a live controller); never spin on it.
            throw new Error("Upload stopped unexpectedly.");
          }
          continue;
        }
        throw err;
      }
      if (!state.paused) break;
    }
  } finally {
    progress.stop();
  }

  throwIfStopped(state);
  state.phase = "completing";
  if (state.done.size !== partCount) {
    // Belt and braces: never complete with a missing part.
    throw new Error(`Only ${state.done.size} of ${partCount} parts were uploaded.`);
  }
  progress.flush(); // not awaited: see notify()

  const parts = [...state.done].map(([partNumber, p]) =>
    state.checksum ? { partNumber, eTag: p.eTag, checksum: p.checksum } : { partNumber, eTag: p.eTag });
  parts.sort((a, b) => a.partNumber - b.partNumber);
  return await api(state, "complete", { token: state.token, parts });
}

async function startNew(state) {
  const { file, config } = state;
  const started = await api(state, "start", {
    fileName: file.name,
    contentType: file.type || "",
    size: file.size,
  });
  state.token = started.token;
  state.plan = { partSize: started.partSize, partCount: started.partCount };
  state.checksum = checksumAlgorithm(started.checksumAlgorithm);

  if (config.resumable) {
    const record = {
      id: state.id,
      fingerprint: fingerprint(state),
      endpoint: state.endpoint.href,
      scope: config.resumeScope ?? "",
      token: started.token,
      key: started.key,
      partSize: started.partSize,
      partCount: started.partCount,
      checksumAlgorithm: state.checksum,
      checksums: [], // index partNumber - 1, when checksumAlgorithm is set
      expiresAt: started.expiresAt,
      fileName: file.name,
      size: file.size,
      createdAt: Date.now(),
      uploadedBytes: 0,
    };
    state.releaseLock = await tryLock(LOCK_PREFIX + record.id);
    state.record = record;
    store.put(record);
  }
}

async function tryResume(state) {
  const fp = fingerprint(state);
  const soon = Date.now() + 60_000; // a token about to expire is not worth resuming
  for (const record of store.list().filter((r) => r.fingerprint === fp)) {
    if (record.expiresAt * 1000 <= soon) {
      store.remove(record.id);
      continue;
    }
    const release = await tryLock(LOCK_PREFIX + record.id);
    if (!release) continue; // another tab (or upload in this page) is on it

    let listed;
    try {
      listed = await api(state, "parts", { token: record.token });
    } catch (err) {
      release();
      if (err?.name === "AbortError") {
        // Cancelled while checking: the user gave this upload up, so let run() abort and forget it.
        if (state.cancelled) {
          state.token = record.token;
          state.record = record;
        }
        throw err;
      }
      if (err.status === 403) continue; // someone else's upload on a shared browser: leave it alone
      if (isGone(err)) {
        store.remove(record.id); // expired, invalid or gone from storage
        continue;
      }
      throw err; // 401, 429, 5xx, offline: keep the record and fail as a fresh start would
    }

    let checksum;
    try {
      checksum = checksumAlgorithm(record.checksumAlgorithm);
    } catch (err) {
      release();
      throw err;
    }
    state.token = record.token;
    state.plan = { partSize: record.partSize, partCount: record.partCount };
    state.checksum = checksum;
    state.record = record;
    state.releaseLock = release;
    for (const p of listed.parts) {
      if (state.checksum) {
        // Same name, size and date is not the same content: keep a stored part only when the file
        // still has the bytes it was uploaded from. Anything else is sent again, which overwrites it.
        // A local read, before any progress is reported; cancel is honoured after every part.
        const stored = record.checksums?.[p.partNumber - 1];
        const unchanged = !!stored && (await crc32Of(partBlob(state, p.partNumber))) === stored;
        throwIfStopped(state);
        if (!unchanged) continue;
        state.done.set(p.partNumber, { eTag: p.eTag, size: p.size, checksum: stored });
      } else {
        state.done.set(p.partNumber, { eTag: p.eTag, size: p.size });
      }
    }
    saveProgress(state);
    return true;
  }
  return false;
}

async function transferParts(state, urls, loaded, progress) {
  const { partCount } = state.plan;
  const queue = [];
  for (let n = 1; n <= partCount; n++) if (!state.done.has(n)) queue.push(n);
  if (queue.length === 0) return;

  const worker = async () => {
    while (queue.length > 0) {
      throwIfStopped(state);
      const partNumber = queue.shift();
      const blob = partBlob(state, partNumber);
      const checksum = state.checksum ? await crc32Of(blob) : null;
      const eTag = await uploadPart(state, urls, partNumber, blob, checksum, (n) => {
        loaded.set(partNumber, n);
        progress.tick();
      });
      loaded.delete(partNumber);
      state.done.set(partNumber, { eTag, size: blob.size, checksum });
      saveProgress(state);
      progress.tick();
    }
  };

  // allSettled-then-throw: when one part fails fatally (or the upload is paused) the
  // siblings are stopped (stopTransfers) and we wait for them to unwind.
  const count = Math.max(1, Math.min(state.config.concurrency, queue.length));
  const workers = Array.from({ length: count }, () => worker().catch((e) => { fail(state, e); throw e; }));
  const outcomes = await Promise.allSettled(workers);
  const rejected = outcomes.find((o) => o.status === "rejected");
  if (rejected) throw state.fatal ?? rejected.reason;
}

function partBlob(state, partNumber) {
  const { partSize } = state.plan;
  const begin = (partNumber - 1) * partSize;
  return state.file.slice(begin, Math.min(begin + partSize, state.file.size));
}

async function uploadPart(state, urls, partNumber, blob, checksum, onProgress) {
  const maxAttempts = state.config.maxAttempts;
  let lastError = null;

  for (let attempt = 1; attempt <= maxAttempts; attempt++) {
    throwIfStopped(state);
    const url = await urls.get(partNumber, checksum);
    let response;
    try {
      response = await put(state, url, blob, checksum, onProgress);
    } catch (err) {
      if (err?.name === "AbortError") throw err;
      if (offlineDuringTransfer(state)) throw stopped(); // sent again, with fresh attempts, once online
      lastError = err; // network error: retry with backoff
    }

    if (response) {
      if (response.status >= 200 && response.status < 300) {
        const eTag = response.eTag;
        if (!eTag) {
          throw new Error(
            `Part ${partNumber} was stored but the ETag response header is not readable. ` +
              `The bucket CORS policy must expose the ETag header (ExposeHeaders: ["ETag"]).`
          );
        }
        return eTag.replaceAll('"', "");
      }
      const code = /<Code>([^<]*)<\/Code>/.exec(response.body ?? "")?.[1] ?? "";
      lastError = new Error(`Part ${partNumber}: storage returned HTTP ${response.status}${code ? ` (${code})` : ""}.`);
      if (response.status === 403) {
        // Most likely an expired presigned URL: get a fresh one and retry right away.
        urls.invalidate(partNumber);
        continue;
      }
      if (checksum && response.status === 400 && (code === "BadDigest" || code === "")) {
        // The bytes that arrived do not match the checksum. Corruption on the way is worth another
        // attempt; a file that changed since it was read keeps failing, which is the point. (An
        // unreadable error body counts as BadDigest; any other 400 code is permanent.)
        lastError = new Error(
          `Part ${partNumber}: storage rejected it because its checksum does not match (HTTP 400). ` +
            `The data was corrupted on the way, or the file changed while it was being uploaded.`
        );
      } else if (response.status !== 408 && response.status !== 429 && response.status < 500) {
        throw lastError; // permanent client error: retrying will not help
      }
    }
    onProgress(0);
    if (attempt < maxAttempts) await delay(state, Math.min(500 * 2 ** (attempt - 1), 8000));
  }

  // Never fall through silently: an exhausted part fails the whole upload.
  throw new Error(`Part ${partNumber} failed after ${maxAttempts} attempts: ${lastError?.message ?? "unknown error"}`);
}

function put(state, url, blob, checksum, onProgress) {
  return new Promise((resolve, reject) => {
    const xhr = new XMLHttpRequest();
    state.xhrs.add(xhr);
    const done = () => state.xhrs.delete(xhr);
    xhr.open("PUT", url);
    if (checksum) xhr.setRequestHeader("x-amz-checksum-crc32", checksum); // signed into the URL
    xhr.upload.onprogress = (e) => onProgress(e.loaded);
    xhr.onload = () => {
      done();
      const ok = xhr.status >= 200 && xhr.status < 300;
      resolve({ status: xhr.status, eTag: xhr.getResponseHeader("ETag"), body: ok ? "" : xhr.responseText });
    };
    xhr.onerror = () => { done(); reject(new Error("Network error while uploading a part (check bucket CORS and connectivity).")); };
    xhr.onabort = () => { done(); reject(stopped()); };
    xhr.send(blob);
  });
}

class UrlCache {
  constructor(state, partCount) {
    this.state = state;
    this.partCount = partCount;
    this.pending = new Map(); // partNumber -> Promise<url>
    this.signed = new Map(); // partNumber -> the checksum its URL was signed for
    this.batch = Math.max(state.config.urlBatchSize, state.config.concurrency);
  }

  get(partNumber, checksum) {
    // A URL is signed for one checksum: when the part reads differently now, it needs a new one.
    if (checksum && this.signed.get(partNumber) !== checksum) this.pending.delete(partNumber);
    if (!this.pending.has(partNumber)) {
      if (checksum) this.signed.set(partNumber, checksum);
      const numbers = [];
      const body = { token: this.state.token, partNumbers: numbers };
      if (checksum) {
        // The checksum is signed into the URL, so a URL can only be had once its part has been read.
        numbers.push(partNumber);
        body.checksums = [checksum];
      } else {
        for (let n = partNumber; n <= this.partCount && numbers.length < this.batch; n++) {
          if (!this.pending.has(n) && !this.state.done.has(n)) numbers.push(n);
        }
      }
      const request = api(this.state, "part-urls", body)
        .then((r) => new Map(r.urls.map((u) => [u.partNumber, u.url])));
      for (const n of numbers) {
        const p = request.then((m) => {
          const url = m.get(n);
          if (!url) throw new Error(`Server returned no URL for part ${n}.`);
          return url;
        });
        p.catch(() => this.pending.delete(n)); // allow a retry after a failed (or paused) fetch
        this.pending.set(n, p);
      }
    }
    return this.pending.get(partNumber);
  }

  invalidate(partNumber) {
    this.pending.delete(partNumber);
  }
}

class ProgressReporter {
  constructor(state, total, read) {
    this.state = state;
    this.total = total;
    this.read = read;
    this.last = -1;
    this.lastRate = -1;
    this.lastReason = undefined;
    this.lastSent = 0;
    this.timer = null;
    this.interval = state.config.progressIntervalMs;
    this.samples = [];
    this.paused = false;
    // A heartbeat keeps the speed honest when bytes stop flowing (stall, offline).
    this.heartbeat = setInterval(() => this.tick(), Math.max(HEARTBEAT_MS, this.interval));
  }

  tick() {
    // Throttled: at most one .NET callback per interval (matters for Blazor Server/SignalR).
    if (this.timer) return;
    this.timer = setTimeout(() => {
      this.timer = null;
      this.flush();
    }, this.interval);
  }

  flush() {
    const value = Math.min(this.read(), this.total);
    const rate = this.paused ? 0 : this.rate(value);
    const reason = this.state.paused ? this.state.pauseReason : null;
    const now = performance.now();
    // Repeated now and then even when nothing changed, so a callback lost while a Blazor Server
    // circuit reconnected cannot leave .NET with a stale pause state.
    if (value === this.last && rate === this.lastRate && reason === this.lastReason && now - this.lastSent < RESEND_STATE_MS) return;
    this.last = value;
    this.lastRate = rate;
    this.lastReason = reason;
    this.lastSent = now;
    notify(this.state, "OnProgress", value, this.total, rate, reason);
  }

  /** Bytes per second over the last few seconds; 0 until there is a second of data. */
  rate(value) {
    const now = performance.now();
    this.samples.push([now, value]);
    while (this.samples.length > 2 && now - this.samples[1][0] >= SPEED_WINDOW_MS) this.samples.shift();
    const [t0, v0] = this.samples[0];
    const seconds = (now - t0) / 1000;
    return seconds >= 1 ? Math.max(0, Math.round((value - v0) / seconds)) : 0;
  }

  pause() {
    this.paused = true;
    this.samples = [];
  }

  resume() {
    this.paused = false;
    this.samples = [];
  }

  stop() {
    clearTimeout(this.timer);
    clearInterval(this.heartbeat);
    this.timer = null;
  }
}

async function api(ctx, action, body) {
  const idempotent = action === "part-urls" || action === "parts";
  const attempts = idempotent ? ctx.config.maxAttempts : 1;
  for (let attempt = 1; ; attempt++) {
    let response;
    try {
      response = await fetch(new URL(action, ctx.endpoint), {
        method: "POST",
        credentials: "same-origin",
        headers: { "Content-Type": "application/json", ...(ctx.config.headers ?? {}) },
        body: JSON.stringify(body),
        // abort runs as cleanup after cancel, so it must not be tied to the cancelled signal.
        signal: action === "abort" ? undefined : ctx.controller.signal,
      });
    } catch (err) {
      if (err?.name === "AbortError") throw err;
      if (offlineDuringTransfer(ctx)) throw stopped(); // part-urls while offline: wait for the network
      if (attempt >= attempts) throw err;
      await delay(ctx, 500 * 2 ** (attempt - 1));
      continue;
    }
    if (response.ok) return await response.json();
    if (response.status >= 500 && attempt < attempts) {
      await delay(ctx, 500 * 2 ** (attempt - 1));
      continue;
    }
    let detail = "";
    try {
      const problem = await response.json();
      detail = problem.detail ?? problem.title ?? "";
    } catch {
      /* not JSON */
    }
    const error = new Error(`Upload ${action} failed: HTTP ${response.status}${detail ? ` - ${detail}` : ""}`);
    error.status = response.status;
    throw error;
  }
}

async function abortOnServer(state) {
  try {
    await api(state, "abort", { token: state.token });
    return null;
  } catch (err) {
    return err?.message ?? String(err);
  }
}

function waitForResume(state) {
  return new Promise((resolve, reject) => {
    if (state.cancelled) return reject(stopped());
    if (!state.paused) return resolve(); // resumed before we got here
    state.resumeWaiter = { resolve, reject };
  });
}

function fail(state, err) {
  // An AbortError means whoever stopped the transfers (cancel, pause, an earlier fatal error) already
  // did so. Stopping again here could hit the fresh controller of an upload resumed meanwhile.
  if (state.fatal || state.cancelled || err?.name === "AbortError") return;
  state.fatal = err;
  stopTransfers(state);
}

/** The server says the upload cannot be continued: token expired or invalid (400), upload gone (404). */
function isGone(err) {
  return err?.status === 400 || err?.status === 404;
}

function stopTransfers(state) {
  state.controller.abort();
  for (const xhr of [...state.xhrs]) xhr.abort();
}

function throwIfStopped(state) {
  if (state.cancelled || state.fatal || state.controller.signal.aborted) {
    throw state.fatal ?? stopped();
  }
}

function stopped() {
  return new DOMException("Upload stopped.", "AbortError");
}

function delay(ctx, ms) {
  return new Promise((resolve, reject) => {
    const signal = ctx.controller.signal;
    if (signal.aborted) return reject(stopped());
    const timer = setTimeout(resolve, ms);
    signal.addEventListener("abort", () => { clearTimeout(timer); reject(stopped()); }, { once: true });
  });
}

/**
 * Fire and forget: never await this in the upload's control flow. On Blazor Server a call made while
 * the circuit is disconnected (offline, reconnecting) is dropped and its promise never settles.
 */
async function notify(state, method, ...args) {
  try {
    await state.dotnetRef.invokeMethodAsync(method, ...args);
  } catch (err) {
    // The component or circuit may be gone; the upload itself is unaffected.
    console.warn(`DirectUpload: ${method} callback failed`, err);
  }
}

/**
 * The final callback (completed, failed, cancelled): sent again until .NET answers, because a call
 * dropped while a Blazor Server circuit reconnects would leave UploadHandle.Completion waiting forever.
 * The .NET side ignores repeats.
 */
async function deliver(state, method, ...args) {
  const giveUpAt = Date.now() + FINAL_CALLBACK_GIVE_UP_MS;
  for (;;) {
    const answered = state.dotnetRef.invokeMethodAsync(method, ...args).then(
      () => true,
      (err) => {
        // An answer all the same (the handle is gone, the runtime is disposed): repeating cannot help.
        console.warn(`DirectUpload: ${method} callback failed`, err);
        return true;
      }
    );
    const timedOut = new Promise((resolve) => setTimeout(() => resolve(false), FINAL_CALLBACK_RETRY_MS));
    if ((await Promise.race([answered, timedOut])) || Date.now() >= giveUpAt) return;
    await new Promise((resolve) => setTimeout(resolve, 1000));
  }
}

// ---- resume bookkeeping ---------------------------------------------------------------

function endpointUrl(endpoint) {
  return new URL(endpoint.replace(/\/?$/, "/"), document.baseURI);
}

function fingerprint(state) {
  const { file, config } = state;
  return [state.endpoint.href, config.resumeScope ?? "", file.name, file.size, file.lastModified].join("|");
}

function saveProgress(state) {
  if (!state.record) return;
  let bytes = 0;
  for (const p of state.done.values()) bytes += p.size;
  state.record.uploadedBytes = bytes;
  if (state.checksum) {
    const sums = [];
    for (const [n, p] of state.done) sums[n - 1] = p.checksum;
    state.record.checksums = Array.from(sums, (c) => c ?? null);
  }
  store.put(state.record);
}

// ---- CRC32 (part checksums) -------------------------------------------------------------

function checksumAlgorithm(value) {
  if (!value) return null;
  if (value !== "crc32") throw new Error(`The server asks for "${value}" part checksums; this client supports crc32.`);
  return value;
}

// Slicing-by-8 tables: CRC_TABLE[k * 256 + b] is the CRC register after byte b followed by k zero bytes.
const CRC_TABLE = (() => {
  const t = new Uint32Array(8 * 256);
  for (let n = 0; n < 256; n++) {
    let c = n;
    for (let k = 0; k < 8; k++) c = c & 1 ? 0xedb88320 ^ (c >>> 1) : c >>> 1;
    t[n] = c;
  }
  for (let n = 0; n < 256; n++) {
    for (let k = 1; k < 8; k++) t[k * 256 + n] = t[t[(k - 1) * 256 + n] & 0xff] ^ (t[(k - 1) * 256 + n] >>> 8);
  }
  return t;
})();

function crc32Update(crc, bytes) {
  const t = CRC_TABLE;
  const len = bytes.length;
  let c = crc;
  let i = 0;
  for (; i + 8 <= len; i += 8) {
    const x = c ^ (bytes[i] | (bytes[i + 1] << 8) | (bytes[i + 2] << 16) | (bytes[i + 3] << 24));
    c =
      t[1792 + (x & 0xff)] ^ t[1536 + ((x >>> 8) & 0xff)] ^ t[1280 + ((x >>> 16) & 0xff)] ^ t[1024 + (x >>> 24)] ^
      t[768 + bytes[i + 4]] ^ t[512 + bytes[i + 5]] ^ t[256 + bytes[i + 6]] ^ t[bytes[i + 7]];
  }
  for (; i < len; i++) c = t[(c ^ bytes[i]) & 0xff] ^ (c >>> 8);
  return c >>> 0;
}

/** CRC32 of a Blob as storage expects it: the 4 big-endian bytes, base64. Streams, so a part is never held in memory. */
async function crc32Of(blob) {
  let c = 0xffffffff;
  const reader = blob.stream().getReader();
  for (;;) {
    const { done, value } = await reader.read();
    if (done) break;
    c = crc32Update(c, value);
  }
  c = (c ^ 0xffffffff) >>> 0;
  return btoa(String.fromCharCode(c >>> 24, (c >>> 16) & 0xff, (c >>> 8) & 0xff, c & 0xff));
}

/** The upload ended (completed, failed or cancelled): there is nothing left to resume. */
function forget(state) {
  if (state.record) store.remove(state.record.id);
  state.record = null;
}

// One key per record, so tabs that update different uploads never overwrite each other's records.
// Storage disabled, full or corrupt: resume is best effort and simply does not happen.
const store = {
  list() {
    const records = [];
    try {
      const keys = [];
      for (let i = 0; i < localStorage.length; i++) {
        const key = localStorage.key(i);
        if (key?.startsWith(STORE_PREFIX)) keys.push(key);
      }
      const now = Date.now();
      for (const key of keys) {
        const record = parse(localStorage.getItem(key));
        if (record && record.expiresAt * 1000 > now) records.push(record);
        else localStorage.removeItem(key);
      }
    } catch {
      /* storage unavailable */
    }
    return records;
  },
  get(id) {
    try {
      const record = parse(localStorage.getItem(STORE_PREFIX + id));
      return record && record.expiresAt * 1000 > Date.now() ? record : null;
    } catch {
      return null;
    }
  },
  put(record) {
    try {
      localStorage.setItem(STORE_PREFIX + record.id, JSON.stringify(record));
    } catch {
      /* quota or private mode */
    }
  },
  remove(id) {
    try {
      localStorage.removeItem(STORE_PREFIX + id);
    } catch {
      /* storage unavailable */
    }
  },
};

function parse(json) {
  try {
    const value = JSON.parse(json ?? "null");
    return value && typeof value === "object" && typeof value.id === "string" ? value : null;
  } catch {
    return null;
  }
}

/** Holds a Web Lock until the returned release function is called; null when it is taken. */
async function tryLock(name) {
  if (!navigator.locks?.request) return () => {}; // no Web Locks (insecure context): single-tab semantics
  let release;
  const held = new Promise((r) => (release = r));
  const acquired = await new Promise((resolve) => {
    navigator.locks
      .request(name, { ifAvailable: true }, (lock) => {
        resolve(lock !== null);
        return lock ? held : undefined;
      })
      .catch(() => resolve(false));
  });
  return acquired ? release : null;
}

async function heldLocks() {
  try {
    const snapshot = await navigator.locks?.query?.();
    return new Set((snapshot?.held ?? []).map((l) => l.name));
  } catch {
    return new Set();
  }
}
