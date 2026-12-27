using Dart.Core.Models;
using Dart.Core.Runtime;
using Dart.Core.Services;
using Dart.Core.Storage;
using Dart.Core.SystemIntegration;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using Velopack;
using Velopack.Locators;
using Velopack.Sources;
using static System.Math;

namespace Dart.App.Services;

public sealed class AppUpdateCheckResult {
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

public sealed class AppUpdaterService(UpdateService coreUpdates) {
    private static readonly string ReleaseBase = $"https://github.com/{AppConstants.GitHubRepo}/releases/";

    private static UpdateOptions? ResolveChannelOptions() =>
        string.Equals(VelopackLocator.Current?.Channel, "win", StringComparison.OrdinalIgnoreCase)
            ? new UpdateOptions { ExplicitChannel = "win-x64" }
            : null;

    private static UpdateManager CreateMgr(bool directWeb, IFileDownloader? dl) => new(directWeb
        ? new SimpleWebSource($"{ReleaseBase}latest/download/", downloader: dl)
        : new GithubSource(AppConstants.HomepageUrl, accessToken: null, prerelease: false, downloader: dl),
        ResolveChannelOptions());

    private static UpdateInfo RequireSeamless(AppUpdateCheckResult r) =>
        r is { IsSeamlessVelopack: true, VelopackUpdate: { } upd }
            ? upd
            : throw new InvalidOperationException("Seamless Velopack update is not available for this build.");

    public async Task<AppUpdateCheckResult> CheckForUpdatesAsync(int proxyPort, CancellationToken ct = default) {
        var dl = new ProxyAwareVelopackDownloader(proxyPort);
        var webMgr = CreateMgr(true, dl);
        string? fail = null;
        if (webMgr.IsInstalled) {
            string?[] errs = [null, null];
            for (var i = 0; i < 2; i++) {
                try {
                    ct.ThrowIfCancellationRequested();
                    var mgr = i == 0 ? webMgr : CreateMgr(false, dl);
                    var info = await mgr.CheckForUpdatesAsync().ConfigureAwait(false);
                    var ver = info?.TargetFullRelease.Version.ToString();
                    return new() {
                        HasUpdate = info != null,
                        IsInstalledApp = true,
                        IsSeamlessVelopack = true,
                        IsDeltaUpdate = info?.DeltasToTarget is { Length: > 0 },
                        UsedDirectWebSource = i == 0,
                        LatestVersion = ver ?? mgr.CurrentVersion?.ToString() ?? AppConstants.AppVersion,
                        ReleasePageUrl = $"{ReleaseBase}{(ver != null ? $"tag/v{ver}" : "latest")}",
                        VelopackUpdate = info,
                        VelopackManager = mgr,
                    };
                } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                    throw;
                } catch (Exception ex) {
                    errs[i] = ex.Message;
                }
            }
            fail = $"web-feed: {errs[0] ?? "failed"}; github-api: {errs[1] ?? "failed"}";
        }
        var preferNoCore = VelopackLocator.Current?.Channel?.EndsWith("-nocore", StringComparison.OrdinalIgnoreCase) == true;
        var fb = await coreUpdates.CheckAppUpdateAsync(proxyPort, ct, preferNoCore).ConfigureAwait(false);
        return new() {
            HasUpdate = fb.HasUpdate,
            IsInstalledApp = webMgr.IsInstalled,
            VelopackFailureReason = fail,
            LatestVersion = fb.LatestVersion,
            FallbackInfo = fb,
            ReleasePageUrl = fb.ReleasePageUrl ?? $"{ReleaseBase}latest",
        };
    }

    public async Task DownloadVelopackUpdateAsync(
        AppUpdateCheckResult checkResult, int proxyPort, IProgress<int>? progress = null, CancellationToken ct = default) {
        var upd = RequireSeamless(checkResult);
        var dl = new ProxyAwareVelopackDownloader(proxyPort);
        Action<int> report = pct => progress?.Report(Clamp(pct, 0, 100));
        try {
            await CreateMgr(checkResult.UsedDirectWebSource, dl)
                .DownloadUpdatesAsync(upd, report, ct)
                .ConfigureAwait(false);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            throw;
        } catch {
            var alt = CreateMgr(!checkResult.UsedDirectWebSource, dl);
            var refreshed = await alt.CheckForUpdatesAsync().ConfigureAwait(false)
                ?? throw new InvalidOperationException("No update package found on fallback update feed.");
            await alt.DownloadUpdatesAsync(refreshed, report, ct).ConfigureAwait(false);
            (checkResult.VelopackUpdate, checkResult.VelopackManager) = (refreshed, alt);
        }
    }

    public void ScheduleSilentApplyAndRestart(AppUpdateCheckResult checkResult) =>
        (checkResult.VelopackManager ?? CreateMgr(true, null))
            .WaitExitThenApplyUpdates(RequireSeamless(checkResult).TargetFullRelease, silent: true, restart: true);
}

internal sealed class ProxyAwareVelopackDownloader(int proxyPort) : IFileDownloader {
    private readonly int _port = Max(0, proxyPort);

    private static async Task<T> RunAsync<T>(double timeout, Func<CancellationToken, Task<T>> op, CancellationToken ct = default) {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromMinutes(double.IsFinite(timeout) && timeout > 0 ? Clamp(timeout, 0.5, 60) : 30));
        return await op(cts.Token).ConfigureAwait(false);
    }

    public Task<string> DownloadString(string url, IDictionary<string, string>? headers = null, double timeout = 30) =>
        RunAsync(timeout, ct => UpdateService.DownloadStringAsync(url, _port, ct, headers));

    public Task<byte[]> DownloadBytes(string url, IDictionary<string, string>? headers = null, double timeout = 30) =>
        RunAsync(timeout, ct => UpdateService.DownloadBytesAsync(url, _port, ct, headers));

    public Task DownloadFile(
        string url, string targetFile, Action<int> progress,
        IDictionary<string, string>? headers = null, double timeout = 30, CancellationToken cancelToken = default) =>
        RunAsync(timeout, async ct => {
            var reporter = new InlinePercentProgress(progress);
            await UpdateService.DownloadFileAsync(url, targetFile, _port, reporter, ct, headers).ConfigureAwait(false);
            reporter.Report(1.0);
            return true;
        }, cancelToken);

    private sealed class InlinePercentProgress(Action<int>? onPct) : IProgress<double> {
        private int _last = -1;

        public void Report(double v) {
            var p = (int)Clamp(Round(v * 100), 0, 100);
            if (p != _last) onPct?.Invoke(_last = p);
        }
    }
}

public static class AppNotificationService {
    private static readonly Lock Gate = new();
    private static bool _registered;
    private static Action<string?>? _onActivateTab;
    private static string? _pendingTab;

    public static void InitializeEarly(bool isCustomDataDir) {
        if (isCustomDataDir || AdminService.IsAdministrator()) return;
        AppNotificationManager? mgr = null;
        try {
            if (!AppNotificationManager.IsSupported()) return;
            mgr = AppNotificationManager.Default;
            mgr.NotificationInvoked += OnInvoked;
            mgr.Register();
            _registered = true;
        } catch {
            _registered = false;
            if (mgr != null) VelopackLifecycle.TryIgnore(() => mgr.NotificationInvoked -= OnInvoked);
        }
    }

    public static void SetActivationHandler(Action<string?> onActivateTab) {
        string? pending;
        lock (Gate) (_onActivateTab, pending, _pendingTab) = (onActivateTab, _pendingTab, null);
        if (pending != null) onActivateTab(pending);
    }

    public static bool TryShowNotification(string title, string message, string targetTab = "dashboard") {
        if (!_registered) return false;
        try {
            AppNotificationManager.Default.Show(new AppNotificationBuilder()
                .AddArgument("action", "open")
                .AddArgument("tab", targetTab)
                .AddText(title)
                .AddText(message)
                .BuildNotification());
            return true;
        } catch {
            return false;
        }
    }

    public static void Unregister() {
        if (!_registered) return;
        VelopackLifecycle.TryIgnore(() => {
            var m = AppNotificationManager.Default;
            m.NotificationInvoked -= OnInvoked;
            m.Unregister();
        });
        _registered = false;
    }

    private static void OnInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args) {
        string? tab = null;
        VelopackLifecycle.TryIgnore(() => args.Arguments?.TryGetValue("tab", out tab));
        var resolved = string.IsNullOrWhiteSpace(tab) ? AppConstants.ShortName : tab;
        Action<string?>? handler;
        lock (Gate) {
            if ((handler = _onActivateTab) == null) _pendingTab = resolved;
        }
        handler?.Invoke(resolved);
    }
}

public static class VelopackLifecycle {
    internal static void TryIgnore(Action action) {
        try {
            action();
        } catch { }
    }

    private static T? TryGet<T>(Func<T?> fn) {
        try {
            return fn();
        } catch {
            return default;
        }
    }

    private static void RunPhase(string name, string ver, Func<string> body) {
        FileUtils.UnpinProcessWorkingDirectoryFromInstallRoot();
        Log($"{name} started for v{ver}.");
        Log($"{name} completed{body()}.");
    }

    public static void OnAfterInstall(string version) => RunPhase("OnAfterInstallFastCallback", version, () =>
        $" (legacy migrated={LegacyInstallMigrationService.CleanupLegacyInstallations(ResolveRootDir(), Log).UninstalledCount})");

    public static void OnAfterUpdate(string version) {
        FileUtils.UnpinProcessWorkingDirectoryFromInstallRoot();
        Log($"Updated to v{version}.");
        TryIgnore(() => FileUtils.WriteTextAtomic(
            Path.Combine(FileUtils.ResolveAppDataDirectory(), ReleaseNotesCatalog.PendingUpdateMarkerFileName),
            version?.Trim() ?? ""));
    }

    public static void OnBeforeUninstall(string version) => RunPhase("OnBeforeUninstallFastCallback", version, () => {
        LegacyInstallMigrationService.CleanupSystemArtifactsOnUninstall(Log);
        return "";
    });

    public static void OnFirstRun(string version) => Log($"First run of Velopack install v{version}.");

    private static string? ResolveRootDir() =>
        TryGet(() => VelopackLocator.IsCurrentSet ? VelopackLocator.Current.RootAppDir?.Trim() : null) is { Length: > 0 } root
            ? root
            : TryGet(() => AppContext.BaseDirectory.TrimEnd('\\') is var dir
                && Path.GetDirectoryName(dir) is { Length: > 0 } parent
                && File.Exists(Path.Combine(parent, "Update.exe"))
                    ? parent
                    : dir);

    internal static void Log(string message) => TryIgnore(() => {
        var path = Path.Combine(FileUtils.ResolveAppDataDirectory(), "velopack-lifecycle.log");
        if (new FileInfo(path) is { Exists: true, Length: > 256 * 1024 })
            FileUtils.ReplaceFile(path, path + ".old");
        File.AppendAllText(path, $"[{DateTimeOffset.Now:O}] {message}\n");
    });
}
