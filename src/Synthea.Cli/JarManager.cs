// JarManager.cs  — handles lazy download / caching of the latest Synthea JAR
// namespace: Synthea.Cli

using System.Net.Http.Headers;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Synthea.Cli;

// Per-invocation overrides resolved from CLI > env > config > default.
// Bundled into one record so EnsureJarAsync stays single-purpose and
// callers don't need to thread four parameters everywhere. (A-5, A-36, A-40)
//
// Token applies as a per-request Authorization header so it works with any
// HttpClient including stub-handler test clients. Proxy is NOT here — it
// must be configured on the HttpClient handler at construction time
// (see HttpClientFactory), because HttpClient does not expose its handler
// for runtime mutation. Program wires HTTPS_PROXY / HTTP_PROXY env vars
// into the default client there.
internal sealed record JarOverrides(
    string? JarPath = null,
    string? GitHubToken = null,
    bool InsistChecksum = false);

internal interface IJarSource
{
    // Absolute path to the directory where this source caches JARs. Used by
    // CacheCommand for `synthea cache list/clear` without requiring callers
    // to know how the path was resolved.
    string CachePath { get; }
    FileInfo? TryFindCachedJar();
    Task<FileInfo> EnsureJarAsync(
        bool forceRefresh = false,
        IProgress<(long downloaded, long total)>? prog = null,
        CancellationToken token = default,
        JarOverrides? overrides = null);
}

internal sealed class JarManager : IJarSource
{
    private const string Repo = "synthetichealth/synthea";
    private const string JarHint = "with-dependencies.jar";   // asset name suffix

    // Pinned Synthea release + its known-good SHA-256. The binary downloads and
    // verifies exactly this release (the Docker image bakes the same one), so the
    // default `dotnet tool` path runs a reproducible, integrity-checked engine
    // instead of GitHub's MUTABLE /releases/latest rolling build. To run a
    // different engine, pass --jar with your own JAR.
    internal const string PinnedSyntheaVersion = "v4.0.0";
    internal const string PinnedSyntheaSha256 =
        "ed43c20ad40ba5c3bc724503a5af032715fe3c491620b766148e7c2361e6ecc1";
    private static string PinnedJarUrl =>
        $"https://github.com/{Repo}/releases/download/{PinnedSyntheaVersion}/synthea-with-dependencies.jar";
    private static string PinnedJarFileName => $"synthea-{PinnedSyntheaVersion}-{JarHint}";

    // F-004: bounded retry + a per-attempt idle read deadline, so a stalled
    // mid-download connection fails (and retries) instead of hanging the run.
    private const int MaxDownloadAttempts = 3;
    private static readonly TimeSpan DownloadIdleTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);

    private static readonly ProductInfoHeaderValue UserAgent =
        new("synthea-cli", Program.GetCliVersion());

    private static HttpClient CreateDefaultClient() => new()
    {
        DefaultRequestHeaders =
        {
            UserAgent = { UserAgent }
        }
    };

    private readonly HttpClient _http;
    private readonly string? _cacheRootOverride;
    private readonly ILogger<JarManager> _logger;
    private readonly string _expectedSha256;

    public JarManager()
        : this(http: null, cacheRootOverride: null, logger: null)
    {
    }

    // syntheaSha256: the expected hash to verify the download against. Defaults to
    // the pinned release's hash; injectable so tests can verify a stub JAR.
    public JarManager(HttpClient? http = null, string? cacheRootOverride = null, ILogger<JarManager>? logger = null,
                      string? syntheaSha256 = null)
    {
        _http = http ?? CreateDefaultClient();
        _cacheRootOverride = cacheRootOverride;
        _logger = logger ?? NullLogger<JarManager>.Instance;
        _expectedSha256 = syntheaSha256 ?? PinnedSyntheaSha256;
    }

    public string CachePath => ResolveCacheDir();

    /// <summary>
    /// Returns the cached JAR that a run would use, or null if it is not cached
    /// yet. No network call and no integrity check: this is for reporting only
    /// (`doctor`, `modules`, `--version`, `--dry-run`). Other JARs in the folder,
    /// such as one from an older CLI version, are ignored because a run ignores them.
    /// </summary>
    public FileInfo? TryFindCachedJar()
    {
        var pinned = new FileInfo(Path.Combine(ResolveCacheDir(), PinnedJarFileName));
        return pinned.Exists ? pinned : null;
    }

    /// <summary>
    /// Ensures the Synthea JAR is present in the local cache.
    /// Returns the full FileInfo.
    /// </summary>
    public async Task<FileInfo> EnsureJarAsync(
        bool forceRefresh = false,
        IProgress<(long downloaded, long total)>? prog = null,
        CancellationToken token = default,
        JarOverrides? overrides = null)
    {
        overrides ??= new JarOverrides();

        // --- (A-5) --jar / SYNTHEA_CLI_JAR_PATH: skip download entirely ---
        if (!string.IsNullOrEmpty(overrides.JarPath))
        {
            if (!File.Exists(overrides.JarPath))
                throw new FileNotFoundException(
                    $"Synthea JAR override path does not exist: {overrides.JarPath}",
                    overrides.JarPath);
            _logger.LogInformation("Using user-supplied Synthea JAR at {Path}", overrides.JarPath);
            return new FileInfo(overrides.JarPath);
        }

        var cacheDir = ResolveCacheDir();
        Directory.CreateDirectory(cacheDir);

        // Re-use the cached pinned JAR unless forced to refresh. Its hash is checked
        // on every run, not only at download: the file sits in a user-writable
        // folder, so it can be damaged or swapped afterwards. A file that fails is
        // never returned: it is moved aside and a verified download takes its
        // place, or this method throws. (F-009)
        var jarFile = new FileInfo(Path.Combine(cacheDir, PinnedJarFileName));
        while (jarFile.Exists && !forceRefresh)
        {
            var checkedVersion = jarFile.LastWriteTimeUtc;
            if (await PassesCheckAsync(jarFile.FullName, token))
            {
                _logger.LogDebug("Using cached Synthea JAR at {Path}", jarFile.FullName);
                return jarFile;
            }
            if (TrySetAside(jarFile.FullName, checkedVersion))
                break;
            jarFile.Refresh();   // another run replaced it meanwhile: check the new file
        }

        // Download the pinned release to a temp file, verify its SHA-256 against
        // the expected (baked-in) value, then atomically promote it into the
        // cache. A tampered or corrupt download fails verification and is never
        // moved into the cache or run. The temp file is in the cache folder because
        // a move is only atomic on the same disk; /tmp is often a different one, and
        // then a second run could see a half-copied JAR.
        var tmpFile = Path.Combine(cacheDir, $"{Path.GetRandomFileName()}.part");
        try
        {
            _logger.LogInformation("Downloading Synthea {Version} from {Url}", PinnedSyntheaVersion, PinnedJarUrl);
            await DownloadWithRetryAsync(PinnedJarUrl, tmpFile, prog, overrides.GitHubToken, token);

            var actual = await HashFileAsync(tmpFile, token);
            if (!IsExpectedHash(actual))
                throw new InvalidOperationException(
                    $"Synthea JAR integrity check failed: expected SHA-256 {_expectedSha256}, got {actual}. " +
                    "The download may be corrupt or tampered — refusing to run it.");

            try
            {
                File.Move(tmpFile, jarFile.FullName, overwrite: true);
                _logger.LogInformation("Cached verified Synthea JAR at {Path}", jarFile.FullName);
            }
            catch (Exception ex) when (IsFileError(ex))
            {
                // Two runs at once: the other one saved the same JAR first and its
                // Java has the file open, so Windows refuses to replace it. That
                // copy is fine to use if it passes the check.
                if (!await PassesCheckAsync(jarFile.FullName, token))
                    throw new IOException($"Could not save the Synthea JAR to {jarFile.FullName}: {ex.Message}", ex);
            }
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new IOException($"Could not save the Synthea JAR in {cacheDir}: {ex.Message}", ex);
        }
        finally
        {
            // Cleanup is best-effort: the temp file may already be gone (the
            // Move above succeeded) or locked by AV. Narrow catch so anything
            // unexpected (OOM, etc.) still propagates.
            try { File.Delete(tmpFile); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        jarFile.Refresh();
        return jarFile;
    }

    private string ResolveCacheDir()
    {
        var cacheRoot = _cacheRootOverride ??
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(cacheRoot, "Synthea.Cli");
    }

    // Bounded retry around a single download attempt. Genuine user cancellation
    // propagates immediately; transient network/IO/idle-timeout failures retry up
    // to MaxDownloadAttempts, then surface as a clear InvalidOperationException.
    private async Task DownloadWithRetryAsync(string url, string dest,
        IProgress<(long, long)>? prog, string? gitHubToken, CancellationToken token)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await DownloadAsync(_http, url, dest, prog, gitHubToken, DownloadIdleTimeout, token);
                return;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;   // genuine user cancellation — not a transient failure
            }
            catch (Exception ex) when (attempt < MaxDownloadAttempts && IsTransient(ex))
            {
                _logger.LogWarning("Download attempt {Attempt}/{Max} failed ({Reason}); retrying…",
                    attempt, MaxDownloadAttempts, ex.Message);
                await Task.Delay(RetryDelay, token);
            }
            catch (Exception ex) when (IsTransient(ex))
            {
                throw new InvalidOperationException(
                    $"Failed to download the Synthea JAR after {MaxDownloadAttempts} attempts: {ex.Message}", ex);
            }
        }
    }

    private static bool IsTransient(Exception ex)
        => ex is HttpRequestException or IOException or OperationCanceledException;

    private static async Task DownloadAsync(
        HttpClient http, string url, string dest,
        IProgress<(long, long)>? prog,
        string? gitHubToken,
        TimeSpan idleTimeout,
        CancellationToken token)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrEmpty(gitHubToken))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", gitHubToken);
        // HttpResponseMessage implements IDisposable (not IAsyncDisposable) → plain using
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, token);
        resp.EnsureSuccessStatusCode();

        var total = resp.Content.Headers.ContentLength ?? -1L;

        using var src = await resp.Content.ReadAsStreamAsync(token);
        await using var dst = File.Create(dest);                    // FileStream *is* IAsyncDisposable

        // Idle read deadline: cancels if no bytes arrive within idleTimeout, so a
        // stalled connection fails (and is retried) instead of hanging forever.
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        var buffer = new byte[81920];
        long readSoFar = 0;
        while (true)
        {
            idle.CancelAfter(idleTimeout);                // deadline applies only to the network read…
            var read = await src.ReadAsync(buffer, idle.Token);
            idle.CancelAfter(Timeout.InfiniteTimeSpan);   // …not the disk write/report below
            if (read <= 0) break;
            await dst.WriteAsync(buffer.AsMemory(0, read), token);
            readSoFar += read;
            prog?.Report((readSoFar, total));
        }
    }

    // Runs before the download, so a file that can't be moved is reported at once
    // and not after 200 MB. The file is kept rather than deleted: it may be an
    // engine somebody put there on purpose. `synthea cache clear` removes it.
    // Returns false, and moves nothing, if the file is no longer the one that was
    // checked: another run has repaired the cache in the meantime.
    internal bool TrySetAside(string jarPath, DateTime checkedVersionUtc)
    {
        var rejected = jarPath + ".rejected";
        try
        {
            if (File.Exists(jarPath) && File.GetLastWriteTimeUtc(jarPath) != checkedVersionUtc)
                return false;
            File.Move(jarPath, rejected, overwrite: true);
        }
        catch (FileNotFoundException)
        {
            return true;   // another run already moved it
        }
        catch (Exception ex) when (IsFileError(ex))
        {
            throw new IOException(
                $"The cached Synthea JAR failed its integrity check and could not be moved aside: {jarPath} ({ex.Message}) " +
                "Close any other synthea run or delete that file, then try again.", ex);
        }
        _logger.LogWarning(
            "The cached Synthea JAR failed its integrity check (damaged, changed or unreadable). " +
            "Moved it to {Rejected}; downloading a fresh copy", rejected);
        return true;
    }

    private static bool IsFileError(Exception ex)
        => ex is IOException or UnauthorizedAccessException;

    // A file that can't be read has not passed.
    private async Task<bool> PassesCheckAsync(string path, CancellationToken token)
    {
        try
        {
            return IsExpectedHash(await HashFileAsync(path, token));
        }
        catch (Exception ex) when (IsFileError(ex))
        {
            return false;
        }
    }

    private bool IsExpectedHash(string sha256)
        => _expectedSha256.Equals(sha256, StringComparison.OrdinalIgnoreCase);

    // FileShare.Delete lets another run move or replace the file while this one
    // reads it. Without it, parallel runs block each other on Windows.
    internal static FileStream OpenForCheck(string path)
        => new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);

    private static async Task<string> HashFileAsync(string path, CancellationToken token)
    {
        await using var fs = OpenForCheck(path);
        var hash = await SHA256.HashDataAsync(fs, token);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
