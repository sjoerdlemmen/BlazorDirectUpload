using Microsoft.JSInterop;

namespace DirectUpload.Blazor;

/// <summary>
/// One running upload. Await <see cref="Completion"/> for the result, subscribe to
/// <see cref="ProgressChanged"/> for progress, call <see cref="PauseAsync"/> / <see cref="ResumeAsync"/>
/// to hold and continue it, and <see cref="CancelAsync"/> to stop and clean up.
/// </summary>
/// <remarks>
/// <see cref="ProgressChanged"/> and <see cref="StatusChanged"/> may be raised outside the
/// renderer's synchronization context; components should use <c>InvokeAsync(StateHasChanged)</c>.
/// </remarks>
public sealed class UploadHandle : IDisposable
{
    private readonly TaskCompletionSource<UploadResult> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Func<string, string, Task<bool>> _invoke;
    private DotNetObjectReference<UploadHandle>? _reference;

    /// <param name="id">Upload id shared with JavaScript.</param>
    /// <param name="invoke">Calls a module export (<c>cancel</c>, <c>pause</c>, <c>resume</c>) with the id.</param>
    internal UploadHandle(string id, Func<string, string, Task<bool>> invoke)
    {
        Id = id;
        _invoke = invoke;
    }

    /// <summary>Unique id of this upload.</summary>
    public string Id { get; }

    /// <summary>The file being uploaded.</summary>
    public SelectedFile File { get; internal set; } = new("", 0, "");

    /// <summary>Latest reported progress.</summary>
    public UploadProgress Progress { get; private set; }

    /// <summary>Current state.</summary>
    public UploadStatus Status { get; private set; } = UploadStatus.Running;

    /// <summary>Failure message when <see cref="Status"/> is <see cref="UploadStatus.Failed"/>.</summary>
    public string? Error { get; private set; }

    /// <summary>
    /// Completes with the stored object, faults with <see cref="DirectUploadException"/>, or is
    /// cancelled (<see cref="TaskCanceledException"/>) after <see cref="CancelAsync"/>.
    /// </summary>
    public Task<UploadResult> Completion => _completion.Task;

    /// <summary>Raised (throttled) while bytes are sent.</summary>
    public event Action<UploadProgress>? ProgressChanged;

    /// <summary>Raised on every status change: pause, resume, and once when the upload completes, fails or is cancelled.</summary>
    public event Action<UploadStatus>? StatusChanged;

    /// <summary>Whether the upload is still going (running or paused).</summary>
    public bool IsActive => Status is UploadStatus.Running or UploadStatus.Paused;

    /// <summary>Stops all transfers and aborts the multipart upload on the server. No-op when already finished.</summary>
    public Task CancelAsync() => IsActive ? _invoke("cancel", Id) : Task.CompletedTask;

    /// <summary>
    /// Stops sending bytes. Parts already stored are kept; parts in flight are sent again on resume.
    /// Returns false when the upload is not running or is already being completed.
    /// </summary>
    public async Task<bool> PauseAsync()
    {
        if (Status != UploadStatus.Running || !await _invoke("pause", Id) || Status != UploadStatus.Running)
            return false;
        Progress = Progress with { BytesPerSecond = 0 };
        SetStatus(UploadStatus.Paused);
        return true;
    }

    /// <summary>Continues a paused upload. Returns false when it is not paused.</summary>
    public async Task<bool> ResumeAsync()
    {
        if (Status != UploadStatus.Paused || !await _invoke("resume", Id) || Status != UploadStatus.Paused)
            return false;
        SetStatus(UploadStatus.Running);
        return true;
    }

    internal DotNetObjectReference<UploadHandle> Reference => _reference ??= DotNetObjectReference.Create(this);

    /// <summary>Called from JavaScript.</summary>
    [JSInvokable]
    public void OnProgress(long bytesUploaded, long totalBytes, double bytesPerSecond)
    {
        if (!IsActive) return;
        Progress = new UploadProgress(bytesUploaded, totalBytes)
        {
            BytesPerSecond = Status == UploadStatus.Paused ? 0 : bytesPerSecond,
        };
        ProgressChanged?.Invoke(Progress);
    }

    /// <summary>Called from JavaScript.</summary>
    [JSInvokable]
    public void OnCompleted(UploadResult result)
    {
        if (!IsActive) return;
        Progress = new UploadProgress(File.Size, File.Size);
        ProgressChanged?.Invoke(Progress);
        Finish(UploadStatus.Completed, () => _completion.TrySetResult(result));
    }

    /// <summary>Called from JavaScript.</summary>
    [JSInvokable]
    public void OnFailed(string message, string? cleanupError)
    {
        if (!IsActive) return;
        Error = message;
        Finish(UploadStatus.Failed, () => _completion.TrySetException(new DirectUploadException(message, cleanupError)));
    }

    /// <summary>Called from JavaScript.</summary>
    [JSInvokable]
    public void OnCancelled(string? cleanupError)
    {
        if (!IsActive) return;
        Error = cleanupError;
        Finish(UploadStatus.Cancelled, () => _completion.TrySetCanceled());
    }

    private void Finish(UploadStatus status, Action complete)
    {
        SetStatus(status);
        complete();
        Dispose();
    }

    private void SetStatus(UploadStatus status)
    {
        Status = status;
        StatusChanged?.Invoke(status);
    }

    /// <summary>Releases the JS callback reference. Does not cancel the upload; use <see cref="CancelAsync"/>.</summary>
    public void Dispose()
    {
        _reference?.Dispose();
        _reference = null;
    }
}
