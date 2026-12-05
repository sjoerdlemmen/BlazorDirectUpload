namespace DirectUpload.Blazor;

/// <summary>Client-side upload settings. Configure defaults with <c>AddDirectUploadClient</c> or pass per upload.</summary>
public sealed class DirectUploadClientOptions
{
    /// <summary>Base path of the endpoints mapped by <c>MapDirectUpload</c>, relative to the document base URI. Default <c>uploads</c>.</summary>
    public string Endpoint { get; set; } = "uploads";

    /// <summary>Parts uploaded in parallel. Default 4.</summary>
    public int Concurrency { get; set; } = 4;

    /// <summary>Attempts per part (and per part-URL request) before the whole upload fails. Default 5.</summary>
    public int MaxAttempts { get; set; } = 5;

    /// <summary>Minimum interval between progress callbacks into .NET. Default 250 ms (4 per second), which keeps Blazor Server's SignalR traffic low.</summary>
    public int ProgressIntervalMs { get; set; } = 250;

    /// <summary>Number of presigned part URLs requested per round trip. Default 50.</summary>
    public int UrlBatchSize { get; set; } = 50;

    /// <summary>Extra headers sent with calls to the upload endpoints (e.g. <c>Authorization</c> for bearer-token apps). Never sent to storage.</summary>
    public IDictionary<string, string> Headers { get; set; } = new Dictionary<string, string>();

    /// <summary>
    /// Lets an interrupted upload (page reload, closed tab, crash) continue where it stopped when the
    /// user picks the same file again: same name, size and last-modified time, same <see cref="Endpoint"/>
    /// and <see cref="ResumeScope"/>. The upload token is kept in the browser's localStorage until the
    /// upload completes, fails, is cancelled or its token expires. Default false.
    /// </summary>
    /// <remarks>
    /// A resumed upload continues to the object key decided when it was first started; the key policy
    /// and <c>OnStartedAsync</c> do not run again. Use <see cref="ResumeScope"/> when the same file may
    /// legitimately go to different places.
    /// </remarks>
    public bool Resumable { get; set; }

    /// <summary>
    /// Separates resumable uploads, e.g. per signed-in user or per target folder: an upload only resumes,
    /// and is only listed by <see cref="DirectUploader.GetResumableUploadsAsync"/>, within the same scope.
    /// Default empty.
    /// </summary>
    public string? ResumeScope { get; set; }

    /// <summary>
    /// Pauses an upload that is sending parts when the browser reports that it went offline (or a part
    /// fails while it is offline) instead of spending its retry attempts, and continues it when the browser is back online.
    /// The handle shows <see cref="UploadStatus.Paused"/> with <see cref="UploadHandle.PauseReason"/>
    /// <see cref="UploadPauseReason.Offline"/>. Default true.
    /// </summary>
    /// <remarks>
    /// Relies on the browser's online/offline signal. A network that is up but cannot reach storage is
    /// not "offline": those failures still count as attempts. The single <c>start</c> and <c>complete</c>
    /// requests are not paused and fail when offline. On Blazor Server the circuit is offline too, so the
    /// handle may only learn about the pause once the circuit reconnects.
    /// </remarks>
    public bool PauseWhileOffline { get; set; } = true;

    internal DirectUploadClientOptions Clone() => new()
    {
        Endpoint = Endpoint,
        Concurrency = Concurrency,
        MaxAttempts = MaxAttempts,
        ProgressIntervalMs = ProgressIntervalMs,
        UrlBatchSize = UrlBatchSize,
        Resumable = Resumable,
        ResumeScope = ResumeScope,
        PauseWhileOffline = PauseWhileOffline,
        Headers = new Dictionary<string, string>(Headers),
    };

    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(Endpoint)) throw new ArgumentException("Endpoint is required.");
        if (Concurrency < 1) throw new ArgumentException("Concurrency must be at least 1.");
        if (MaxAttempts < 1) throw new ArgumentException("MaxAttempts must be at least 1.");
        if (ProgressIntervalMs < 0) throw new ArgumentException("ProgressIntervalMs cannot be negative.");
        if (UrlBatchSize is < 1 or > 1000) throw new ArgumentException("UrlBatchSize must be between 1 and 1000.");
    }
}
