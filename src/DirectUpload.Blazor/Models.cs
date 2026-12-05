namespace DirectUpload.Blazor;

/// <summary>A file selected in a file input. Only metadata; the bytes stay in the browser.</summary>
public sealed record SelectedFile(string Name, long Size, string ContentType);

/// <summary>Bytes sent so far.</summary>
public readonly record struct UploadProgress(long BytesUploaded, long TotalBytes)
{
    /// <summary>Progress between 0 and 1 (1 for an empty file).</summary>
    public double Fraction => TotalBytes == 0 ? 1 : (double)BytesUploaded / TotalBytes;

    /// <summary>
    /// Transfer speed over the last few seconds, in bytes per second. 0 until there is a second of
    /// data, while paused, and when nothing is moving. Parts skipped on resume do not count.
    /// </summary>
    public double BytesPerSecond { get; init; }

    /// <summary>Estimated time left at the current speed; null while the speed is unknown or 0.</summary>
    public TimeSpan? EstimatedTimeRemaining =>
        BytesPerSecond > 0 ? TimeSpan.FromSeconds(Math.Max(0, TotalBytes - BytesUploaded) / BytesPerSecond) : null;
}

/// <summary>The stored object.</summary>
public sealed record UploadResult(string Key, long Size, string ETag);

/// <summary>Lifecycle state of an <see cref="UploadHandle"/>.</summary>
public enum UploadStatus
{
    /// <summary>Uploading.</summary>
    Running,
    /// <summary>Stored successfully.</summary>
    Completed,
    /// <summary>Failed; the multipart upload was aborted.</summary>
    Failed,
    /// <summary>Cancelled by the app; the multipart upload was aborted.</summary>
    Cancelled,
    /// <summary>
    /// Paused, by the app or because the browser is offline (see <see cref="UploadHandle.PauseReason"/>):
    /// finished parts stay in storage. Call <see cref="UploadHandle.ResumeAsync"/> to continue.
    /// </summary>
    Paused,
}

/// <summary>Why an upload is <see cref="UploadStatus.Paused"/>.</summary>
public enum UploadPauseReason
{
    /// <summary>The app called <see cref="UploadHandle.PauseAsync"/>; only <see cref="UploadHandle.ResumeAsync"/> continues it.</summary>
    User,
    /// <summary>
    /// The browser went offline (<see cref="DirectUploadClientOptions.PauseWhileOffline"/>). The upload
    /// continues by itself when the browser is back online.
    /// </summary>
    Offline,
}

/// <summary>
/// An upload that was interrupted (page reload, closed tab, crash) and can be continued by picking the
/// same file again with <see cref="DirectUploadClientOptions.Resumable"/> on.
/// </summary>
/// <param name="Id">Id to pass to <see cref="DirectUploader.DiscardResumableUploadAsync"/>.</param>
/// <param name="FileName">Name of the file; the user must pick this same file to resume.</param>
/// <param name="Size">Size of the file in bytes.</param>
/// <param name="BytesUploaded">Bytes this browser saw stored before the interruption (storage is checked again on resume).</param>
/// <param name="StartedAt">When the upload was started.</param>
/// <param name="ExpiresAt">When the upload token expires; after that the upload cannot be resumed.</param>
public sealed record ResumableUpload(string Id, string FileName, long Size, long BytesUploaded, DateTimeOffset StartedAt, DateTimeOffset ExpiresAt);

/// <summary>An upload failed. The message says why (part failure, CORS, server rejection).</summary>
public sealed class DirectUploadException(string message, string? cleanupError = null)
    : Exception(cleanupError is null ? message : $"{message} (cleanup also failed: {cleanupError})")
{
    /// <summary>
    /// Set when aborting the multipart upload on the server failed too. The incomplete upload is then
    /// left to the bucket lifecycle rule.
    /// </summary>
    public string? CleanupError { get; } = cleanupError;
}
