using System.Buffers;
using System.Net;
using Dart.Core.Models;
using Dart.Core.Runtime;
using Dart.Core.Storage;
using Velopack;
using Velopack.Sources;

namespace Dart.App.Services;

public sealed class AppUpdateCheckResult
{
    public bool HasUpdate { get; init; }
    public bool IsInstalledApp { get; init; }
    public bool IsSeamlessVelopack { get; init; }
    public bool IsDeltaUpdate { get; init; }
    public bool UsedDirectWebSource { get; init; }
    public string? VelopackFailureReason { get; init; }
    public string CurrentVersion { get; init; } = AppConstants.AppVersion;
    public string? LatestVersion { get; init; }
    public string ReleasePageUrl { get; init; } = $"https://github.com/{AppConstants.GitHubRepo}/releases/latest";
    public UpdateInfo? VelopackUpdate { get; internal set; }
    public UpdateManager? VelopackManager { get; internal set; }
    public UpdateCheckInfo? FallbackInfo { get; init; }
}

/// <summary>
/// Manages seamless wizard-free Velopack updates (with automatic delta patching and local-proxy fallback)
/// for installed builds, while gracefully falling back to GitHub Release checks for portable/dev builds.
/// Prefers GitHub's direct <c>/releases/latest/download/</c> static web feed to avoid <c>api.github.com</c>
/// 60 req/hr IP rate limits on shared proxy exit nodes, with automatic fallback to <see cref="GithubSource"/>.
/// </summary>
public sealed class AppUpdaterService
{
    private static readonly string LatestReleaseWebFeedUrl =
        $"https://github.com/{AppConstants.GitHubRepo}/releases/latest/download/";

    private readonly UpdateService _coreUpdates;

    public AppUpdaterService(UpdateService coreUpdates)
    {
        _coreUpdates = coreUpdates;
    }

    private static SimpleWebSource CreateDirectWebSource(IFileDownloader? downloader) =>
        new(LatestReleaseWebFeedUrl, downloader: downloader);

    private static GithubSource CreateGithubSource(IFileDownloader? downloader) =>
        new(AppConstants.HomepageUrl, accessToken: null, prerelease: false, downloader: downloader);

    public static bool IsVelopackInstalled
    {
        get
        {
            try
            {
                var mgr = new UpdateManager(CreateDirectWebSource(null));
                return mgr.IsInstalled;
            }
            catch
            {
                return false;
            }
        }
    }

    public async Task<AppUpdateCheckResult> CheckForUpdatesAsync(int proxyPort, CancellationToken ct = default)
    {
        var downloader = new ProxyAwareVelopackDownloader(proxyPort);
        var webMgr = new UpdateManager(CreateDirectWebSource(downloader));

        if (webMgr.IsInstalled)
        {
            Exception? webError = null;
            Exception? apiError = null;

            // 1. Prefer static GitHub /releases/latest/download/ feed (302 -> objects.githubusercontent.com):
            //    immune to unauthenticated api.github.com 60 req/hr rate limits on shared proxy IPs.
            try
            {
                ct.ThrowIfCancellationRequested();
                var updateInfo = await webMgr.CheckForUpdatesAsync().ConfigureAwait(false);
                return BuildVelopackResult(webMgr, updateInfo, usedDirectWebSource: true);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                webError = ex;
            }

            // 2. Fallback to GitHub Releases API source in case latest/download redirect fails.
            try
            {
                ct.ThrowIfCancellationRequested();
                var apiMgr = new UpdateManager(CreateGithubSource(downloader));
                var updateInfo = await apiMgr.CheckForUpdatesAsync().ConfigureAwait(false);
                return BuildVelopackResult(apiMgr, updateInfo, usedDirectWebSource: false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                apiError = ex;
            }

            // 3. Both Velopack feeds failed: preserve IsInstalledApp = true and surface the diagnostic reason
            //    instead of misleadingly labeling an installed Velopack build as a portable build.
            var failureReason = $"web-feed: {webError?.Message ?? "failed"}; github-api: {apiError?.Message ?? "failed"}";
            var fallback = await _coreUpdates.CheckAppUpdateAsync(proxyPort, ct).ConfigureAwait(false);
            return new AppUpdateCheckResult
            {
                HasUpdate = fallback.HasUpdate,
                IsInstalledApp = true,
                IsSeamlessVelopack = false,
                VelopackFailureReason = failureReason,
                CurrentVersion = fallback.CurrentVersion,
                LatestVersion = fallback.LatestVersion,
                ReleasePageUrl = fallback.ReleasePageUrl ?? $"https://github.com/{AppConstants.GitHubRepo}/releases/latest",
                FallbackInfo = fallback
            };
        }

        var portableInfo = await _coreUpdates.CheckAppUpdateAsync(proxyPort, ct).ConfigureAwait(false);
        return new AppUpdateCheckResult
        {
            HasUpdate = portableInfo.HasUpdate,
            IsInstalledApp = false,
            IsSeamlessVelopack = false,
            CurrentVersion = portableInfo.CurrentVersion,
            LatestVersion = portableInfo.LatestVersion,
            ReleasePageUrl = portableInfo.ReleasePageUrl ?? $"https://github.com/{AppConstants.GitHubRepo}/releases/latest",
            FallbackInfo = portableInfo
        };
    }

    private static AppUpdateCheckResult BuildVelopackResult(UpdateManager mgr, UpdateInfo? updateInfo, bool usedDirectWebSource)
    {
        var currentVer = mgr.CurrentVersion?.ToString() ?? AppConstants.AppVersion;
        if (updateInfo != null)
        {
            var latest = updateInfo.TargetFullRelease.Version.ToString();
            return new AppUpdateCheckResult
            {
                HasUpdate = true,
                IsInstalledApp = true,
                IsSeamlessVelopack = true,
                IsDeltaUpdate = updateInfo.DeltasToTarget is { Length: > 0 },
                UsedDirectWebSource = usedDirectWebSource,
                CurrentVersion = currentVer,
                LatestVersion = latest,
                ReleasePageUrl = $"https://github.com/{AppConstants.GitHubRepo}/releases/tag/v{latest}",
                VelopackUpdate = updateInfo,
                VelopackManager = mgr
            };
        }

        return new AppUpdateCheckResult
        {
            HasUpdate = false,
            IsInstalledApp = true,
            IsSeamlessVelopack = true,
            UsedDirectWebSource = usedDirectWebSource,
            CurrentVersion = currentVer,
            LatestVersion = currentVer,
            VelopackManager = mgr
        };
    }

    public async Task DownloadVelopackUpdateAsync(
        AppUpdateCheckResult checkResult,
        int proxyPort,
        IProgress<int>? progress = null,
        CancellationToken ct = default)
    {
        if (!checkResult.IsSeamlessVelopack || checkResult.VelopackUpdate == null)
            throw new InvalidOperationException("Seamless Velopack update is not available for this build.");

        // Bind a fresh downloader to the current proxy port in case the core started/stopped since check,
        // matching the source type that succeeded during check and falling back to the alternate source if needed.
        var downloader = new ProxyAwareVelopackDownloader(proxyPort);
        var primarySource = checkResult.UsedDirectWebSource
            ? (IUpdateSource)CreateDirectWebSource(downloader)
            : CreateGithubSource(downloader);
        var primaryMgr = new UpdateManager(primarySource);

        try
        {
            await primaryMgr.DownloadUpdatesAsync(
                checkResult.VelopackUpdate,
                progress: pct => progress?.Report(Math.Clamp(pct, 0, 100)),
                cancelToken: ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            var alternateSource = checkResult.UsedDirectWebSource
                ? (IUpdateSource)CreateGithubSource(downloader)
                : CreateDirectWebSource(downloader);
            var alternateMgr = new UpdateManager(alternateSource);
            // Re-query UpdateInfo from the alternate source so asset subtype matches (avoids InvalidCastException in GitBase<T>).
            var refreshedUpdate = await alternateMgr.CheckForUpdatesAsync().ConfigureAwait(false)
                ?? throw new InvalidOperationException("No update package found on fallback update feed.");
            await alternateMgr.DownloadUpdatesAsync(
                refreshedUpdate,
                progress: pct => progress?.Report(Math.Clamp(pct, 0, 100)),
                cancelToken: ct).ConfigureAwait(false);
            checkResult.VelopackUpdate = refreshedUpdate;
            checkResult.VelopackManager = alternateMgr;
        }
    }

    public void ScheduleSilentApplyAndRestart(AppUpdateCheckResult checkResult)
    {
        if (!checkResult.IsSeamlessVelopack || checkResult.VelopackUpdate == null)
            throw new InvalidOperationException("Seamless Velopack update is not available for this build.");

        var mgr = checkResult.VelopackManager ?? new UpdateManager(CreateDirectWebSource(null));
        mgr.WaitExitThenApplyUpdates(
            checkResult.VelopackUpdate.TargetFullRelease,
            silent: true,
            restart: true);
    }
}

/// <summary>
/// Velopack <see cref="IFileDownloader"/> that routes through Dart's active local proxy when running
/// and transparently falls back to direct connections, matching <see cref="UpdateService"/>.
/// </summary>
internal sealed class ProxyAwareVelopackDownloader : IFileDownloader
{
    private readonly int _proxyPort;

    public ProxyAwareVelopackDownloader(int proxyPort)
    {
        _proxyPort = proxyPort > 0 ? proxyPort : 0;
    }

    public async Task<string> DownloadString(string url, IDictionary<string, string>? headers = null, double timeout = 30)
    {
        if (_proxyPort > 0)
        {
            try { return await DownloadStringCoreAsync(url, headers, timeout, _proxyPort).ConfigureAwait(false); }
            catch { }
        }
        return await DownloadStringCoreAsync(url, headers, timeout, 0).ConfigureAwait(false);
    }

    public async Task<byte[]> DownloadBytes(string url, IDictionary<string, string>? headers = null, double timeout = 30)
    {
        if (_proxyPort > 0)
        {
            try { return await DownloadBytesCoreAsync(url, headers, timeout, _proxyPort).ConfigureAwait(false); }
            catch { }
        }
        return await DownloadBytesCoreAsync(url, headers, timeout, 0).ConfigureAwait(false);
    }

    public async Task DownloadFile(
        string url,
        string targetFile,
        Action<int> progress,
        IDictionary<string, string>? headers = null,
        double timeout = 30,
        CancellationToken cancelToken = default)
    {
        if (_proxyPort > 0)
        {
            try
            {
                await DownloadFileCoreAsync(url, targetFile, progress, headers, timeout, _proxyPort, cancelToken).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (cancelToken.IsCancellationRequested)
            {
                throw;
            }
            catch { }
        }

        await DownloadFileCoreAsync(url, targetFile, progress, headers, timeout, 0, cancelToken).ConfigureAwait(false);
    }

    private static HttpClient CreateClient(int proxyPort, double timeoutMinutes, DecompressionMethods decompression)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = decompression,
            UseProxy = proxyPort > 0,
            Proxy = proxyPort > 0 ? new WebProxy($"http://127.0.0.1:{proxyPort}") : null,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            AllowAutoRedirect = true
        };
        var minutes = double.IsFinite(timeoutMinutes) && timeoutMinutes > 0 ? Math.Min(timeoutMinutes, 60) : 30;
        var client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromMinutes(minutes)
        };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "dart");
        return client;
    }

    private static HttpRequestMessage CreateRequest(string url, IDictionary<string, string>? headers)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (headers != null)
        {
            foreach (var (k, v) in headers)
            {
                if (!string.IsNullOrWhiteSpace(k) && v != null)
                    req.Headers.TryAddWithoutValidation(k, v);
            }
        }
        return req;
    }

    private static async Task<string> DownloadStringCoreAsync(string url, IDictionary<string, string>? headers, double timeout, int proxyPort)
    {
        var idleTimeout = TimeSpan.FromSeconds(proxyPort > 0 ? 15 : 30);
        using var client = CreateClient(proxyPort, Math.Min(timeout, 2), DecompressionMethods.All);
        using var req = CreateRequest(url, headers);
        using var cts = new CancellationTokenSource(idleTimeout);
        using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
    }

    private static async Task<byte[]> DownloadBytesCoreAsync(string url, IDictionary<string, string>? headers, double timeout, int proxyPort)
    {
        var idleTimeout = TimeSpan.FromSeconds(proxyPort > 0 ? 15 : 30);
        using var client = CreateClient(proxyPort, Math.Min(timeout, 5), DecompressionMethods.All);
        using var req = CreateRequest(url, headers);
        using var cts = new CancellationTokenSource(idleTimeout);
        using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
    }

    private static async Task DownloadFileCoreAsync(
        string url,
        string targetFile,
        Action<int>? progress,
        IDictionary<string, string>? headers,
        double timeout,
        int proxyPort,
        CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(targetFile);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var partPath = FileUtils.UniqueSibling(targetFile, "vpkpart");
        var idleTimeout = TimeSpan.FromSeconds(proxyPort > 0 ? 15 : 30);
        try
        {
            using var client = CreateClient(proxyPort, timeout, DecompressionMethods.None);
            using var req = CreateRequest(url, headers);
            using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            headerCts.CancelAfter(idleTimeout);
            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, headerCts.Token).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            var totalBytes = resp.Content.Headers.ContentLength ?? -1L;
            var lastReported = -1;

            await using (var netStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var fileStream = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                var buffer = ArrayPool<byte>.Shared.Rent(65536);
                try
                {
                    long received = 0;
                    while (true)
                    {
                        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        readCts.CancelAfter(idleTimeout);
                        var read = await netStream.ReadAsync(buffer.AsMemory(0, 65536), readCts.Token).ConfigureAwait(false);
                        if (read <= 0) break;
                        received += read;
                        if (received > 512L * 1024 * 1024)
                            throw new InvalidDataException("Update package exceeds 512 MB safety limit.");
                        await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        if (totalBytes > 0)
                        {
                            var pct = (int)Math.Clamp(received * 100L / totalBytes, 0, 100);
                            if (pct != lastReported)
                            {
                                lastReported = pct;
                                progress?.Invoke(pct);
                            }
                        }
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }

            FileUtils.ReplaceFile(partPath, targetFile);
            if (lastReported < 100)
                progress?.Invoke(100);
        }
        finally
        {
            FileUtils.TryDelete(partPath);
        }
    }
}
