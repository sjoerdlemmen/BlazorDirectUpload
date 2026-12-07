// Wire contract between the browser (DirectUpload.Blazor's directUpload.js) and DirectUpload.Server.
// Compiled into the server only, as internal types; directUpload.js builds and reads this JSON by
// hand, so change both in the same commit and run the E2E tests. JSON uses
// JsonSerializerDefaults.Web (camelCase, case-insensitive).
namespace DirectUpload.Contracts;

internal sealed class StartUploadRequest
{
    public string FileName { get; set; } = "";
    public string? ContentType { get; set; }
    public long Size { get; set; }
}

internal sealed class StartUploadResponse
{
    public string Token { get; set; } = "";
    public string Key { get; set; } = "";
    public long PartSize { get; set; }
    public int PartCount { get; set; }
    /// <summary>Token expiry in Unix seconds, so the client can drop stale resume records without parsing the token.</summary>
    public long ExpiresAt { get; set; }
    /// <summary>"crc32" when every part must carry a checksum (part-urls and complete), otherwise null.</summary>
    public string? ChecksumAlgorithm { get; set; }
}

internal sealed class UploadedPartsRequest
{
    public string Token { get; set; } = "";
}

internal sealed class UploadedPart
{
    public int PartNumber { get; set; }
    public string ETag { get; set; } = "";
    public long Size { get; set; }
}

internal sealed class UploadedPartsResponse
{
    public UploadedPart[] Parts { get; set; } = [];
}

internal sealed class PartUrlsRequest
{
    public string Token { get; set; } = "";
    public int[] PartNumbers { get; set; } = [];
    /// <summary>Base64 CRC32 per entry of <see cref="PartNumbers"/>; required when the upload uses checksums.</summary>
    public string[]? Checksums { get; set; }
}

internal sealed class PartUrl
{
    public int PartNumber { get; set; }
    public string Url { get; set; } = "";
}

internal sealed class PartUrlsResponse
{
    public PartUrl[] Urls { get; set; } = [];
}

internal sealed class CompletedPart
{
    public int PartNumber { get; set; }
    public string ETag { get; set; } = "";
    /// <summary>Base64 CRC32 of the part; required when the upload uses checksums.</summary>
    public string? Checksum { get; set; }
}

internal sealed class CompleteUploadRequest
{
    public string Token { get; set; } = "";
    public CompletedPart[] Parts { get; set; } = [];
}

internal sealed class CompleteUploadResponse
{
    public string Key { get; set; } = "";
    public long Size { get; set; }
    public string ETag { get; set; } = "";
}

internal sealed class AbortUploadRequest
{
    public string Token { get; set; } = "";
}
