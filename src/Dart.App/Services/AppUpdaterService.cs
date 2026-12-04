using Dart.Core.Models;
using Dart.Core.Runtime;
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
public sealed class AppUpdaterService(UpdateService coreUpdates)
{
    private static readonly string LatestReleaseWebFeedUrl =
        $"https://github.com/{AppConstants.GitHubRepo}/releases/latest/download/";

    private static IUpdateSource CreateSource(bool directWeb, IFileDownloader? downloader) => directWeb
        ? new SimpleWebSource(LatestReleaseWebFeedUrl, downloader: downloader)
        : new GithubSource(AppConstants.HomepageUrl, accessToken: null, prerelease: false, downloader: downloader);

    public async Task<AppUpdateCheckResult> CheckForUpdatesAsync(int proxyPort, CancellationToken ct = default)
    {
        var downloader = new ProxyAwareVelopackDownloader(proxyPort);
        var webMgr = new UpdateManager(CreateSource(directWeb: true, downloader));
        string? failureReason = null;

        if (webMgr.IsInstalled)
        {
            Exception? webError = null;
            Exception? apiError = null;

            // 1. Prefer static GitHub /releases/latest/download/ feed (302 -> objects.githubusercontent.com):
            //    immune to unauthenticated api.github.com 60 req/hr rate limits on shared proxy IPs.
            try
            {
                ct.ThrowIfCancellationRequested();
                return BuildVelopackResult(webMgr, await webMgr.CheckForUpdatesAsync().ConfigureAwait(false), usedDirectWebSource: true);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { webError = ex; }

            // 2. Fallback to GitHub Releases API source in case latest/download redirect fails.
            try
            {
                ct.ThrowIfCancellationRequested();
                var apiMgr = new UpdateManager(CreateSource(directWeb: false, downloader));
                return BuildVelopackResult(apiMgr, await apiMgr.CheckForUpdatesAsync().ConfigureAwait(false), usedDirectWebSource: false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { apiError = ex; }

            // 3. Both Velopack feeds failed: preserve IsInstalledApp = true and surface the diagnostic reason
            //    instead of misleadingly labeling an installed Velopack build as a portable build.
            failureReason = $"web-feed: {webError?.Message ?? "failed"}; github-api: {apiError?.Message ?? "failed"}";
        }

        var fallback = await coreUpdates.CheckAppUpdateAsync(proxyPort, ct).ConfigureAwait(false);
        return new AppUpdateCheckResult
        {
            HasUpdate = fallback.HasUpdate,
            IsInstalledApp = webMgr.IsInstalled,
            IsSeamlessVelopack = false,
            VelopackFailureReason = failureReason,
            LatestVersion = fallback.LatestVersion,
            ReleasePageUrl = fallback.ReleasePageUrl ?? $"https://github.com/{AppConstants.GitHubRepo}/releases/latest",
            FallbackInfo = fallback
        };
    }

    private static AppUpdateCheckResult BuildVelopackResult(UpdateManager mgr, UpdateInfo? updateInfo, bool usedDirectWebSource)
    {
        var latest = updateInfo?.TargetFullRelease.Version.ToString();
        return new AppUpdateCheckResult
        {
            HasUpdate = updateInfo != null,
            IsInstalledApp = true,
            IsSeamlessVelopack = true,
            IsDeltaUpdate = updateInfo?.DeltasToTarget is { Length: > 0 },
            UsedDirectWebSource = usedDirectWebSource,
            LatestVersion = latest ?? mgr.CurrentVersion?.ToString() ?? AppConstants.AppVersion,
            ReleasePageUrl = latest != null
                ? $"https://github.com/{AppConstants.GitHubRepo}/releases/tag/v{latest}"
                : $"https://github.com/{AppConstants.GitHubRepo}/releases/latest",
            VelopackUpdate = updateInfo,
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
        var primaryMgr = new UpdateManager(CreateSource(checkResult.UsedDirectWebSource, downloader));

        try
        {
            await primaryMgr.DownloadUpdatesAsync(
                checkResult.VelopackUpdate,
                progress: pct => progress?.Report(Math.Clamp(pct, 0, 100)),
                cancelToken: ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            var alternateMgr = new UpdateManager(CreateSource(!checkResult.UsedDirectWebSource, downloader));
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

        var mgr = checkResult.VelopackManager ?? new UpdateManager(CreateSource(directWeb: true, null));
        mgr.WaitExitThenApplyUpdates(checkResult.VelopackUpdate.TargetFullRelease, silent: true, restart: true);
    }
}

/// <summary>
/// Velopack <see cref="IFileDownloader"/> that routes through Dart's active local proxy when running
/// and transparently falls back to direct connections, matching <see cref="UpdateService"/>.
/// </summary>
internal sealed class ProxyAwareVelopackDownloader(int proxyPort) : IFileDownloader
{
    private readonly int _proxyPort = proxyPort > 0 ? proxyPort : 0;

    private static TimeSpan ResolveTimeout(double timeoutMinutes) =>
        TimeSpan.FromMinutes(double.IsFinite(timeoutMinutes) && timeoutMinutes > 0 ? Math.Clamp(timeoutMinutes, 0.5, 60) : 30);

    public async Task<string> DownloadString(string url, IDictionary<string, string>? headers = null, double timeout = 30)
    {
        using var cts = new CancellationTokenSource(ResolveTimeout(timeout));
        return await UpdateService.DownloadStringAsync(url, _proxyPort, cts.Token, headers).ConfigureAwait(false);
    }

    public async Task<byte[]> DownloadBytes(string url, IDictionary<string, string>? headers = null, double timeout = 30)
    {
        using var cts = new CancellationTokenSource(ResolveTimeout(timeout));
        return await UpdateService.DownloadBytesAsync(url, _proxyPort, cts.Token, headers).ConfigureAwait(false);
    }

    public async Task DownloadFile(
        string url,
        string targetFile,
        Action<int> progress,
        IDictionary<string, string>? headers = null,
        double timeout = 30,
        CancellationToken cancelToken = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancelToken);
        cts.CancelAfter(ResolveTimeout(timeout));
        var reporter = new InlinePercentProgress(progress);
        await UpdateService.DownloadFileAsync(url, targetFile, _proxyPort, reporter, cts.Token, headers).ConfigureAwait(false);
        reporter.Complete();
    }

    private sealed class InlinePercentProgress(Action<int>? onPercent) : IProgress<double>
    {
        private int _lastReported = -1;

        public void Report(double value)
        {
            var pct = (int)Math.Clamp(Math.Round(value * 100), 0, 100);
            if (pct != _lastReported)
            {
                _lastReported = pct;
                onPercent?.Invoke(pct);
            }
        }

        public void Complete()
        {
            if (_lastReported < 100)
            {
                _lastReported = 100;
                onPercent?.Invoke(100);
            }
        }
    }
}
