using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Playwright;

// Each collection starts its own sample app. With user-secrets storage they all need the one origin
// (http://localhost:5212) the bucket CORS rule allows, so they cannot run side by side; running serially
// also keeps the timing-sensitive tests stable.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace DirectUpload.E2E;

/// <summary>
/// Runs the sample app against the S3-compatible server from docker-compose.yml and a Chromium browser.
/// Prerequisites: <c>docker compose up -d</c> and <c>pwsh bin/Debug/net10.0/playwright.ps1 install chromium</c>.
/// With <c>DIRECTUPLOAD_E2E_STORAGE=user-secrets</c> it uses the storage configured in the sample's user
/// secrets instead (e.g. Cloudflare R2) and serves the sample on <c>http://localhost:5212</c>, the origin the
/// bucket CORS rule must allow.
/// </summary>
public class SampleAppFixture : IAsyncLifetime
{
    public const int PartSizeMiB = 5;
    private const string LocalStorageUrl = "http://localhost:9000";
    private const string ExternalBaseUrl = "http://localhost:5212";

    /// <summary>Storage settings from the sample's user secrets, or null for the local docker-compose storage.</summary>
    private static readonly IReadOnlyDictionary<string, string>? External = LoadExternalStorage();

    /// <summary>True when running against storage from the sample's user secrets (see the class summary).</summary>
    public static bool UsesExternalStorage => External is not null;

    public static string Bucket => External?["Storage:Bucket"] ?? "directupload-e2e";

    // The sample is started with --no-build, so it must use the configuration the tests were built with.
#if DEBUG
    private const string Configuration = "Debug";
#else
    private const string Configuration = "Release";
#endif

    private readonly bool _partChecksums;
    private Process? _app;
    private IPlaywright? _playwright;
    private readonly StringBuilder _appLog = new();

    public SampleAppFixture()
        : this(partChecksums: false)
    {
    }

    /// <param name="partChecksums">Starts the sample with <c>DirectUpload:PartChecksums</c> on.</param>
    protected SampleAppFixture(bool partChecksums) => _partChecksums = partChecksums;

    public string BaseUrl { get; private set; } = "";
    public IBrowser Browser { get; private set; } = null!;
    public IAmazonS3 S3 { get; } = new AmazonS3Client(
        new BasicAWSCredentials(External?["Storage:AccessKey"] ?? "directupload", External?["Storage:SecretKey"] ?? "directupload-secret"),
        new AmazonS3Config
        {
            ServiceURL = External?["Storage:ServiceUrl"] ?? LocalStorageUrl,
            ForcePathStyle = true,
            AuthenticationRegion = External?.GetValueOrDefault("Storage:Region") ?? "us-east-1",
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
        });

    public string AppLog { get { lock (_appLog) return _appLog.ToString(); } }

    public async Task InitializeAsync()
    {
        if (!UsesExternalStorage)
        {
            using var http = new HttpClient();
            try
            {
                (await http.GetAsync($"{LocalStorageUrl}/health")).EnsureSuccessStatusCode();
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"S3-compatible storage is not reachable at {LocalStorageUrl}. Run `docker compose up -d` first.", ex);
            }
        }

        BaseUrl = UsesExternalStorage ? ExternalBaseUrl : $"http://127.0.0.1:{FreePort()}";
        var project = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../samples/SampleApp/SampleApp"));
        var start = new ProcessStartInfo("dotnet", $"run --no-build --no-launch-profile -c {Configuration} --project \"{project}\" --urls {BaseUrl}")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
        if (!UsesExternalStorage)
        {
            // Pin every storage setting: environment variables beat user secrets, so a developer who points
            // the sample at real storage (e.g. R2 via `dotnet user-secrets`) still runs the tests locally.
            start.Environment["Storage__ServiceUrl"] = LocalStorageUrl;
            start.Environment["Storage__AccessKey"] = "directupload";
            start.Environment["Storage__SecretKey"] = "directupload-secret";
            start.Environment["Storage__Region"] = "us-east-1";
            start.Environment["Storage__ForcePathStyle"] = "true";
            start.Environment["Storage__EnsureBucket"] = "true";
            start.Environment["Storage__Bucket"] = Bucket;
        }
        start.Environment["DirectUpload__PartSizeMiB"] = PartSizeMiB.ToString();
        if (_partChecksums)
            start.Environment["DirectUpload__PartChecksums"] = "true";
        _app = Process.Start(start)!;
        _app.OutputDataReceived += (_, e) => { lock (_appLog) _appLog.AppendLine(e.Data); };
        _app.ErrorDataReceived += (_, e) => { lock (_appLog) _appLog.AppendLine(e.Data); };
        _app.BeginOutputReadLine();
        _app.BeginErrorReadLine();

        using (var http = new HttpClient())
        {
            var deadline = DateTime.UtcNow.AddSeconds(90);
            while (true)
            {
                if (_app.HasExited)
                    throw new InvalidOperationException($"Sample app exited with {_app.ExitCode}:\n{AppLog}");
                try
                {
                    if ((await http.GetAsync(BaseUrl)).IsSuccessStatusCode) break;
                }
                catch (HttpRequestException)
                {
                }
                if (DateTime.UtcNow > deadline)
                    throw new TimeoutException($"Sample app did not start:\n{AppLog}");
                await Task.Delay(500);
            }
        }

        _playwright = await Playwright.CreateAsync();
        Browser = await _playwright.Chromium.LaunchAsync(new() { Headless = Environment.GetEnvironmentVariable("HEADED") != "1" });
    }

    public async Task<IReadOnlyList<MultipartUpload>> PendingUploadsAsync(string key)
    {
        var response = await S3.ListMultipartUploadsAsync(new ListMultipartUploadsRequest { BucketName = Bucket, Prefix = key });
        return response.MultipartUploads ?? [];
    }

    public async Task<bool> ObjectExistsAsync(string key)
    {
        try
        {
            await S3.GetObjectMetadataAsync(Bucket, key);
            return true;
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    public async Task DisposeAsync()
    {
        if (Browser is not null) await Browser.DisposeAsync();
        _playwright?.Dispose();
        if (_app is { HasExited: false })
        {
            _app.Kill(entireProcessTree: true);
            await _app.WaitForExitAsync();
        }
        S3.Dispose();
    }

    private static IReadOnlyDictionary<string, string>? LoadExternalStorage()
    {
        if (Environment.GetEnvironmentVariable("DIRECTUPLOAD_E2E_STORAGE") != "user-secrets")
            return null;

        var project = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../samples/SampleApp/SampleApp/SampleApp.csproj"));
        var id = Regex.Match(File.ReadAllText(project), "<UserSecretsId>([^<]+)</UserSecretsId>").Groups[1].Value;
        var root = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Microsoft", "UserSecrets")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".microsoft", "usersecrets");
        var path = Path.Combine(root, id, "secrets.json");
        if (id.Length == 0 || !File.Exists(path))
            throw new InvalidOperationException($"DIRECTUPLOAD_E2E_STORAGE=user-secrets, but the sample has no user secrets at {path}.");

        var settings = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(path))!
            .ToDictionary(p => p.Key, p => p.Value.ToString(), StringComparer.OrdinalIgnoreCase);
        foreach (var key in new[] { "Storage:ServiceUrl", "Storage:AccessKey", "Storage:SecretKey", "Storage:Bucket" })
            if (!settings.ContainsKey(key))
                throw new InvalidOperationException($"The sample's user secrets lack {key}.");
        return settings;
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}

[CollectionDefinition(Name)]
public sealed class SampleAppCollection : ICollectionFixture<SampleAppFixture>
{
    public const string Name = "sample app";
}

/// <summary>The sample app with <c>DirectUploadOptions.PartChecksums</c> on.</summary>
public sealed class ChecksumSampleAppFixture() : SampleAppFixture(partChecksums: true);

[CollectionDefinition(Name)]
public sealed class ChecksumSampleAppCollection : ICollectionFixture<ChecksumSampleAppFixture>
{
    public const string Name = "sample app with part checksums";
}
