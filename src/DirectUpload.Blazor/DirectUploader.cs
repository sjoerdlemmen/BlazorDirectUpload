using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;

namespace DirectUpload.Blazor;

/// <summary>
/// Starts uploads from a file input straight to S3-compatible storage. Register with
/// <c>services.AddDirectUploadClient()</c> in both the server and the WebAssembly project.
/// </summary>
public sealed class DirectUploader(IJSRuntime js, IOptions<DirectUploadClientOptions> defaults) : IAsyncDisposable
{
    // Versioned so a browser never keeps running the module of an older package after an upgrade:
    // the JS <-> .NET callbacks change between versions.
    private static readonly string ModulePath =
        $"./_content/DirectUpload.Blazor/directUpload.js?v={typeof(DirectUploader).Assembly.GetName().Version}";
    private Task<IJSObjectReference>? _module;

    /// <summary>Files currently selected in <paramref name="input"/> (metadata only).</summary>
    public async Task<IReadOnlyList<SelectedFile>> GetSelectedFilesAsync(ElementReference input)
    {
        var module = await GetModuleAsync();
        return await module.InvokeAsync<SelectedFile[]>("getFiles", input);
    }

    /// <summary>
    /// Starts uploading file <paramref name="fileIndex"/> of <paramref name="input"/>. Returns as soon as
    /// the upload is running; the transfer continues in the browser and reports back to the handle.
    /// </summary>
    /// <exception cref="InvalidOperationException">No file is selected at that index.</exception>
    public Task<UploadHandle> StartAsync(ElementReference input, int fileIndex = 0, DirectUploadClientOptions? options = null) =>
        StartAsync(input, fileIndex, options, selection: null);

    /// <summary>
    /// Snapshots the files currently selected in <paramref name="input"/>. Starting from the snapshot
    /// keeps a loop over the files correct when new files are dropped or picked meanwhile.
    /// </summary>
    internal async Task TrackSelectionsAsync(ElementReference input)
    {
        var module = await GetModuleAsync();
        await module.InvokeVoidAsync("trackSelections", input);
    }

    internal async Task<(int Token, IReadOnlyList<SelectedFile> Files)> SelectFilesAsync(ElementReference input)
    {
        var module = await GetModuleAsync();
        var selection = await module.InvokeAsync<Selection>("selectFiles", input);
        return (selection.Token, selection.Files);
    }

    internal async Task<UploadHandle> StartAsync(ElementReference input, int fileIndex, DirectUploadClientOptions? options, int? selection)
    {
        var config = (options ?? defaults.Value).Clone();
        config.Validate();

        var module = await GetModuleAsync();
        var handle = new UploadHandle(Guid.NewGuid().ToString("N"), (method, id) => module.InvokeAsync<bool>(method, id).AsTask());
        try
        {
            handle.File = await module.InvokeAsync<SelectedFile>("start", handle.Id, input, fileIndex, config, handle.Reference, selection);
        }
        catch (JSException ex)
        {
            handle.Dispose();
            throw new InvalidOperationException(ex.Message, ex);
        }
        return handle;
    }

    /// <summary>
    /// Interrupted uploads (page reload, closed tab, crash) that resume when the user picks the same file
    /// again. Only uploads started with <see cref="DirectUploadClientOptions.Resumable"/> on, for the same
    /// endpoint and <see cref="DirectUploadClientOptions.ResumeScope"/>, that no tab is working on.
    /// </summary>
    public async Task<IReadOnlyList<ResumableUpload>> GetResumableUploadsAsync(DirectUploadClientOptions? options = null)
    {
        var config = options ?? defaults.Value;
        var module = await GetModuleAsync();
        var records = await module.InvokeAsync<ResumableRecord[]>("listResumable", config.Endpoint, config.ResumeScope);
        return records
            .Select(r => new ResumableUpload(r.Id, r.FileName, r.Size, r.BytesUploaded,
                DateTimeOffset.FromUnixTimeMilliseconds(r.StartedAt), DateTimeOffset.FromUnixTimeMilliseconds(r.ExpiresAt)))
            .ToArray();
    }

    /// <summary>
    /// Gives up an interrupted upload: aborts the multipart upload on the server (removing the stored parts)
    /// and forgets it in this browser. Returns false when it is unknown.
    /// </summary>
    /// <exception cref="InvalidOperationException">The upload is running in this or another tab, or the server could not be reached.</exception>
    public async Task<bool> DiscardResumableUploadAsync(string id, DirectUploadClientOptions? options = null)
    {
        var config = (options ?? defaults.Value).Clone();
        config.Validate();
        var module = await GetModuleAsync();
        try
        {
            return await module.InvokeAsync<bool>("discardResumable", id, config);
        }
        catch (JSException ex)
        {
            throw new InvalidOperationException(ex.Message, ex);
        }
    }

    /// <summary>Lets <paramref name="zone"/> take dropped files for <paramref name="input"/> (see <see cref="DirectUploadDropZone"/>).</summary>
    internal async Task AttachDropZoneAsync(ElementReference zone, ElementReference input, DotNetObjectReference<DirectUploadDropZone> callbacks)
    {
        var module = await GetModuleAsync();
        await module.InvokeVoidAsync("attachDropZone", zone, input, callbacks);
    }

    private sealed record Selection(int Token, SelectedFile[] Files);

    private sealed record ResumableRecord(string Id, string FileName, long Size, long BytesUploaded, long StartedAt, long ExpiresAt);

    private Task<IJSObjectReference> GetModuleAsync() =>
        _module ??= js.InvokeAsync<IJSObjectReference>("import", ModulePath).AsTask();

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_module is { IsCompletedSuccessfully: true })
        {
            try
            {
                await (await _module).DisposeAsync();
            }
            catch (JSDisconnectedException)
            {
                // Circuit already gone (Blazor Server).
            }
        }
    }
}
