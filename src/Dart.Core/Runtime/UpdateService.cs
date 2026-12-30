using System.Buffers;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Security;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Dart.Core.Models;
using Dart.Core.Storage;
using static System.IO.Path;
using static Dart.Core.Models.AppConstants;
using static Dart.Core.Models.Rt;
using Fu = Dart.Core.Storage.FileUtils;
using Jc = Dart.Core.Serialization.DartJsonContext;

namespace Dart.Core.Runtime;

internal sealed record StagedAssetUpdateHost(
    IMutationServiceHost Host,
    RuntimeService Runtime,
    TransactionJournal Transactions,
    RecoveryCoordinator Recovery,
    ConfigApplyTracker ApplyTracker,
    ClashApiClient Api,
    Func<CancellationToken, bool?, Task> StartCoreUnlockedAsync,
    Func<int> GetRunningProxyPort,
    Func<bool> IsDeepSleep,
    Func<string, string> RedactMessage);

public sealed class UpdateService(AppStore store, CoreManager coreManager) {
    private sealed class CallbackProgress<T>(Action<T> onReport) : IProgress<T> {
        public void Report(T v) => onReport(v);
    }
    private sealed record StagedAssetUpdateSpec<T>(
        string OperationType, string ResourceId, string[] ProtectedFiles,
        Func<(string? PrevValue, string? PrevRevision)> CapturePrevious,
        Func<Func<Task>, Func<Task>, Func<string?, string?, Task>, Func<CancellationToken>, Task<T>> StageAndCommitAsync,
        Func<bool> RestorePrevious, Func<bool> IsCurrentAssetValid, Action CleanupPrevious,
        Func<T, string> FormatSupersededReason, Func<T, string?> FormatSuccessLogDetail,
        Action<T, bool>? OnSucceededAfterComplete, string BackupMissingError, string RollbackRestoredLog,
        Func<string, string> FormatRecoveryErrorEn, Func<string, string> FormatRecoveryErrorZh);

    internal static string? LoopbackTestPinnedCertSha256 { get; set; }
    private static readonly HttpClient DirectMeta = CreateClient(0, false), DirectDl = CreateClient(0, true);
    private static readonly Lock ProxyLock = new();
    private static (int Port, HttpClient Meta, HttpClient Dl)? _proxyClients;

    private long _lastCoreCheckTick = -1;
    private int _coreCheckInFlight;
    private bool _lastCoreCheckProxy, _lastCoreCheckOk, _coreCheckDelayed;
    private volatile string? _detectedCoreUpdate;

    internal static string GetFletchArch(Architecture arch) => arch == Architecture.Arm64 ? "arm64" : "amd64";
    internal static (string Primary, string? Legacy) GetAppInstallerAssetNames(
        Architecture arch, string cleanVersion, bool preferNoCore = false) {
        var a = arch == Architecture.Arm64 ? "arm64" : "x64";
        return preferNoCore
            ? ($"Dart-Setup-win-{a}-nocore.exe", $"Dart-Setup-win-{a}.exe")
            : ($"Dart-Setup-win-{a}.exe", $"Dart-win-{a}-Setup.exe");
    }
    internal static string[] GetAppInstallerCandidates(
        Architecture arch, string cleanVersion, bool preferNoCore = false) {
        var a = arch == Architecture.Arm64 ? "arm64" : "x64";
        return preferNoCore
            ? arch == Architecture.Arm64
                ? [$"Dart-Setup-win-{a}-nocore.exe", $"Dart-Setup-win-{a}.exe", $"Dart-win-{a}-nocore-Setup.exe", $"Dart-win-{a}-Setup.exe"]
                : [$"Dart-Setup-win-{a}-nocore.exe", $"Dart-Setup-win-{a}.exe", $"Dart-win-{a}-nocore-Setup.exe", $"Dart-win-{a}-Setup.exe", "Dart-win-Setup.exe", $"Dart.Setup.{cleanVersion}.exe"]
            : arch == Architecture.Arm64
                ? [$"Dart-Setup-win-{a}.exe", $"Dart-win-{a}-Setup.exe"]
                : [$"Dart-Setup-win-{a}.exe", $"Dart-win-{a}-Setup.exe", "Dart-win-Setup.exe", $"Dart.Setup.{cleanVersion}.exe"];
    }
    private static string FletchArch => GetFletchArch(RuntimeInformation.OSArchitecture);
    private static string? NewerTag(string? latest, string? current) =>
        HasText(latest) && HasText(current) && AppConstants.CompareVersionTags(latest, current) > 0
            ? latest.Trim().TrimStart('v', 'V') : null;

    internal static HttpClient GetHttpClient(int proxyPort, bool isDownload) {
        if (proxyPort <= 0) return isDownload ? DirectDl : DirectMeta;
        lock (ProxyLock) {
            if (_proxyClients is not { } cur || cur.Port != proxyPort)
                _proxyClients = cur = (proxyPort, CreateClient(proxyPort, false), CreateClient(proxyPort, true));
            return isDownload ? cur.Dl : cur.Meta;
        }
    }
    private static HttpClient CreateClient(int port, bool dl) {
        var h = new SocketsHttpHandler {
            AutomaticDecompression = dl ? DecompressionMethods.None : DecompressionMethods.All, UseProxy = port > 0,
            Proxy = port > 0 ? new WebProxy($"http://127.0.0.1:{port}") : null,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2), ConnectTimeout = TimeSpan.FromSeconds(dl ? 15 : 12)
        };
        if (port <= 0) h.SslOptions.RemoteCertificateValidationCallback = static (s, cert, _, err) => err == SslPolicyErrors.None
            || (LoopbackTestPinnedCertSha256 is { } pin && cert != null
                && (s is SslStream { TargetHostName: "127.0.0.1" or "localhost" or "::1" }
                    || s is HttpRequestMessage { RequestUri.IsLoopback: true })
                && EqIc(cert.GetCertHashString(HashAlgorithmName.SHA256), pin));
        var c = new HttpClient(h) { Timeout = TimeSpan.FromSeconds(dl ? 300 : 20) };
        c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "dart");
        return c;
    }
    private static UpdateCheckInfo MakeInfo(
        bool hasUp, string cur, string latest, string? url, string? sha, long? sz, string? html, string repo) => new() {
            HasUpdate = hasUp, CurrentVersion = cur, LatestVersion = latest, DownloadUrl = url, Sha256 = sha,
            AssetSize = sz, ReleasePageUrl = html ?? $"https://github.com/{repo}/releases/latest"
        };

    public async Task<UpdateCheckInfo> CheckAppUpdateAsync(int proxyPort, CancellationToken ct = default, bool preferNoCore = false) {
        var (tag, rel) = await CA(ResolveLatestReleaseAsync(GitHubRepo, proxyPort, ct));
        var clean = tag.TrimStart('v');
        var arch = RuntimeInformation.OSArchitecture;
        var candidates = GetAppInstallerCandidates(arch, clean, preferNoCore);
        string? url = null, sha = null;
        long? size = null;
        if (rel?.Assets != null) {
            GitHubAssetDto? exe = null;
            foreach (var nm in candidates)
                if ((exe = rel.Assets.FirstOrDefault(a => EqIc(a.Name, nm))) != null) break;
            if (exe != null) (url, size) = (exe.BrowserDownloadUrl, exe.Size);
            sha = await CA(ResolveShaAsync(rel.Assets, exe, exe?.Name ?? candidates[0], proxyPort, ct,
                candidates.Length > 1 ? candidates[1] : null));
        } else await CA(TryAsync(async () => {
            var bUrl = $"https://github.com/{GitHubRepo}/releases/download/v{clean}";
            var sums = await CA(DownloadStringAsync($"{bUrl}/SHA256SUMS.txt", proxyPort, ct));
            foreach (var nm in candidates)
                if (ExtractChecksum(sums, nm) is { } s) { (sha, url) = (s, $"{bUrl}/{nm}"); break; }
        }));
        return MakeInfo(AppConstants.CompareVersionTags(clean, AppVersion) > 0, AppVersion, clean, url, sha, size, rel?.HtmlUrl, GitHubRepo);
    }
    public async Task<string> DownloadVerifiedAppInstallerAsync(
        UpdateCheckInfo info, int proxyPort, IProgress<double>? progress = null, CancellationToken ct = default) {
        if (string.IsNullOrEmpty(info.DownloadUrl) || string.IsNullOrEmpty(info.LatestVersion) || string.IsNullOrEmpty(info.Sha256))
            throw new InvalidOperationException(string.IsNullOrEmpty(info.DownloadUrl) || string.IsNullOrEmpty(info.LatestVersion)
                ? "No installer download URL available." : "Release installer has no trusted SHA-256 digest.");
        var archTag = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64";
        var dest = Combine(GetTempPath(), $"Dart-Setup-win-{archTag}-{info.LatestVersion}.exe");
        var part = Fu.UniqueSibling(dest, "part");
        try {
            await CA(DownloadFileAsync(info.DownloadUrl, part, proxyPort, progress, ct));
            if (info.AssetSize is > 0 && new FileInfo(part).Length != info.AssetSize.Value)
                throw new InvalidDataException("Downloaded installer size does not match release metadata.");
            if (!Fu.IsValidPeExecutable(part)) throw new InvalidDataException("Downloaded installer failed PE executable validation.");
            await CA(Fu.VerifyFileSha256Async(part, info.Sha256, GetFileName(dest), ct));
            Fu.ReplaceFile(part, dest);
            return dest;
        } catch { Fu.TryDelete(part); throw; }
    }
    public async Task<UpdateCheckInfo> CheckFletchCoreUpdateAsync(
        string? currentVersion, int proxyPort, CancellationToken ct = default, string? overrideReleaseApiUrl = null) {
        var (tag, rel) = await CA(ResolveLatestReleaseAsync(FletchCoreRepo, proxyPort, ct, overrideReleaseApiUrl));
        var (latest, cur) = (NormalizeVersionString(tag) ?? tag.TrimStart('v', 'V'), NormalizeVersionString(currentVersion) ?? "");
        var (arch, canonical) = (FletchArch, $"fletch-windows-{FletchArch}-v{latest}.zip");
        var a = rel?.Assets != null ? FindFletchZip(rel.Assets, arch, canonical) : null;
        var sha = a != null ? await CA(ResolveShaAsync(rel!.Assets!, a, canonical, proxyPort, ct)) : null;
        return MakeInfo(Blank(cur) || AppConstants.CompareVersionTags(latest, cur) > 0,
            cur, latest, a?.BrowserDownloadUrl, sha, a?.Size, rel?.HtmlUrl, FletchCoreRepo);
    }

    internal Func<Func<Task>?, CancellationToken, Task>? UpdateGeoDataTestHook { get; set; }
    internal Func<Func<Task>?, CancellationToken, Task<string>>? DownloadFletchCoreTestHook { get; set; }

    public async Task<string> DownloadFletchCoreAsync(
        int proxyPort, IProgress<double>? progress = null, CancellationToken ct = default,
        Func<Task>? beforeCommitAsync = null, string? overrideReleaseApiUrl = null) {
        if (DownloadFletchCoreTestHook is { } testHook) return await CA(testHook(beforeCommitAsync, ct));
        var (tag, rel) = await CA(ResolveLatestReleaseAsync(FletchCoreRepo, proxyPort, ct, overrideReleaseApiUrl));
        var (arch, ver) = (FletchArch, NormalizeVersionString(tag) ?? tag.TrimStart('v', 'V'));
        var canonical = $"fletch-windows-{arch}-v{ver}.zip";
        var (asset, hash) = await CA(RequireAssetAsync(FletchCoreRepo, tag, rel, a => FindFletchZip(a, arch, canonical),
            tag[0] is 'v' or 'V' ? [tag] : [$"v{ver}", tag], canonical, proxyPort, ct));
        return await CA(WithStageDirAsync(".fletch", async dir => {
            var zip = Combine(dir, asset.Name!);
            await CA(DownloadVerifiedAsync(asset.BrowserDownloadUrl!, hash, zip, asset.Name!, proxyPort, progress, ct));
            ZipFile.ExtractToDirectory(zip, dir, true);
            var exe = Directory.EnumerateFiles(dir, "*.exe", SearchOption.AllDirectories)
                .OrderBy(static p => EqIc(GetFileName(p), FletchBinaryName) ? 0 : 1)
                .FirstOrDefault(static p => GetFileName(p).StartsWith("fletch", IC))
                ?? throw new FileNotFoundException($"{FletchBinaryName} was not found inside the downloaded archive.");
            if (!Fu.IsValidPeExecutable(exe, 512 * 1024))
                throw new InvalidDataException($"Extracted {FletchBinaryName} is not a valid Windows executable.");
            var (code, vOut, _) = await CA(CoreManager.RunCapturedProcessAsync(exe, ["--version"], 5000, ct));
            if (code != 0 || Blank(vOut) || !vOut.Contains("Fletch", IC))
                throw new InvalidOperationException($"Downloaded {FletchBinaryName} failed version self-check.");
            if (beforeCommitAsync != null) await CA(beforeCommitAsync());
            Directory.CreateDirectory(coreManager.FletchDirectory);
            var targetBin = Combine(coreManager.FletchDirectory, FletchBinaryName);
            var backedUp = false;
            if (File.Exists(targetBin) && Fu.IsValidPeExecutable(targetBin, 512 * 1024)) {
                Fu.CopyFileAtomic(targetBin, coreManager.FletchPreviousBinaryPath);
                if (File.Exists(coreManager.FletchVersionMarkerPath))
                    Try(() => Fu.CopyFileAtomic(coreManager.FletchVersionMarkerPath, coreManager.FletchPreviousVersionMarkerPath));
                else Fu.TryDelete(coreManager.FletchPreviousVersionMarkerPath);
                backedUp = true;
            }
            try {
                Fu.ReplaceFile(exe, targetBin);
                Fu.WriteTextAtomic(coreManager.FletchVersionMarkerPath, ver);
                coreManager.InvalidateBinaryCache();
                return ver;
            } catch {
                if (backedUp && File.Exists(coreManager.FletchPreviousBinaryPath)) Try(() => {
                    Fu.ReplaceFile(coreManager.FletchPreviousBinaryPath, targetBin);
                    if (File.Exists(coreManager.FletchPreviousVersionMarkerPath))
                        Fu.ReplaceFile(coreManager.FletchPreviousVersionMarkerPath, coreManager.FletchVersionMarkerPath);
                    coreManager.InvalidateBinaryCache();
                });
                throw;
            }
        }));
    }
    public bool BackupCurrentGeoDataForRollback() {
        var cur = coreManager.FletchGeoDataPath;
        if (!File.Exists(cur) || !Fu.IsValidFletchGeoFile(cur)) return false;
        Directory.CreateDirectory(coreManager.CoreDataDirectory);
        Fu.CopyFileAtomic(cur, coreManager.FletchPreviousGeoDataPath);
        return true;
    }
    public async Task UpdateGeoDataAsync(
        int proxyPort, IProgress<double>? progress, Func<Task>? beforeCommitAsync, CancellationToken ct = default) {
        if (UpdateGeoDataTestHook is { } testHook) { await CA(testHook(beforeCommitAsync, ct)); return; }
        store.SetGeoTimestamps(attemptedAt: NowMs());
        var (tag, rel) = await CA(ResolveLatestReleaseAsync(FletchGeoDataRepo, proxyPort, ct));
        var (zst, digest) = await CA(RequireAssetAsync(FletchGeoDataRepo, tag, rel,
            static a => a.FirstOrDefault(static x => Eq(x.Name, FletchGeoDataArchiveName)),
            tag[0] is 'v' or 'V' ? [tag, tag.TrimStart('v', 'V')] : [tag, $"v{tag}"], FletchGeoDataArchiveName, proxyPort, ct));
        await CA(WithStageDirAsync(".fgeo", async dir => {
            var (stagedZst, stagedFgd) = (Combine(dir, FletchGeoDataArchiveName), Combine(dir, FletchGeoDataFileName));
            await CA(DownloadVerifiedAsync(zst.BrowserDownloadUrl!, digest, stagedZst, FletchGeoDataArchiveName, proxyPort,
                progress == null ? null : new Progress<double>(p => progress.Report(p * 0.90)), ct));
            await CA(coreManager.UnpackFletchGeoDataOfflineAsync(stagedZst, stagedFgd, ct));
            if (!Fu.IsValidFletchGeoFile(stagedFgd)) throw new InvalidDataException("Unpacked fletch.fgd failed binary header check.");
            progress?.Report(0.95);
            if (beforeCommitAsync != null) await CA(beforeCommitAsync());
            Directory.CreateDirectory(coreManager.CoreDataDirectory);
            if (coreManager.IsRunning) Fu.ReplaceFile(stagedFgd, Combine(coreManager.CoreDataDirectory, "fletch.fgd.stage"));
            else {
                var backedUp = BackupCurrentGeoDataForRollback();
                try { Fu.ReplaceFile(stagedFgd, coreManager.FletchGeoDataPath); } catch {
                    if (backedUp && File.Exists(coreManager.FletchPreviousGeoDataPath))
                        Try(() => Fu.ReplaceFile(coreManager.FletchPreviousGeoDataPath, coreManager.FletchGeoDataPath));
                    throw;
                }
            }
            if (!coreManager.IsRunning || beforeCommitAsync == null) CommitFletchGeoDataTimestamp();
            progress?.Report(1.0);
            return 0;
        }));
    }

    private async Task<T> ExecuteStagedAssetUpdateAsync<T>(
        StagedAssetUpdateSpec<T> spec, StagedAssetUpdateHost host, CancellationToken ct, bool cancelInFlight = true) {
        var (logTxId, sw) = (host.Host.BeginTxLog(spec.OperationType, spec.ResourceId), Stopwatch.StartNew());
        using var deferredScope = host.Runtime.EnterDeferredLifecycleScope();
        RuntimeService.LifecycleGuard? guard = null;
        IDisposable? txScope = null;
        PendingTransactionRecord? jRec = null;
        bool stopped = false, committed = false, hadPrevious = false, wasSys = host.Runtime.HasSystemProxy;
        CancellationToken OpCt() => guard?.Token ?? ct;

        async Task AcquireAsync() {
            guard ??= await CA(host.Runtime.AcquireCancellableLifecycleGuardAsync(
                deferredScope, cancelInFlight, ct: ct))
                ?? throw new OperationCanceledException(ct);
            guard.Token.ThrowIfCancellationRequested();
            if (jRec == null) {
                var (prevVal, prevRev) = spec.CapturePrevious();
                hadPrevious = HasText(prevRev);
                jRec = await CA(host.Transactions.BeginAsync(spec.OperationType, spec.ResourceId, prevVal, "updating", "ApplyingExternal",
                    spec.ProtectedFiles, previousRevision: prevRev, ct: guard.Token));
                txScope = host.Recovery.TrackInFlight(jRec.TransactionId);
            }
        }
        async Task StopForCommitAsync() {
            await CA(AcquireAsync());
            if (stopped) return;
            wasSys = host.Runtime.HasSystemProxy;
            await CA(host.Runtime.StopUnlockedAsync(false));
            stopped = true;
        }
        async Task MarkCommittedAsync(string? targetVal, string? targetRev) {
            if (jRec != null && (HasText(targetVal) || HasText(targetRev)))
                await CA(TryAsync(() => host.Transactions.UpdatePhaseAsync(jRec.TransactionId, "CommittedIndex",
                    targetValue: targetVal, targetRevision: targetRev)));
        }

        try {
            var result = await CA(spec.StageAndCommitAsync(AcquireAsync, StopForCommitAsync, MarkCommittedAsync, OpCt));
            committed = true;
            if (stopped && !host.Runtime.ShuttingDown) await CA(host.StartCoreUnlockedAsync(OpCt(), wasSys));
            spec.CleanupPrevious();
            if (jRec != null) await CA(TryAsync(() => host.Transactions.CompleteAsync(jRec.TransactionId)));
            txScope?.Dispose();
            txScope = null;
            if (jRec != null) host.Recovery.CompleteSupersededForExplicitOperation(
                spec.OperationType, spec.ResourceId, jRec.TransactionId, spec.FormatSupersededReason(result), host.Host.Log);
            host.Host.RefreshRecoverySummary();
            spec.OnSucceededAfterComplete?.Invoke(result, stopped);
            host.Host.RaiseStateChanged();
            host.Host.EndTxLog(logTxId, spec.OperationType, OperationResultStatus.Succeeded, sw.ElapsedMilliseconds,
                spec.FormatSuccessLogDetail(result));
            return result;
        } catch (Exception primaryEx) {
            var superseded = primaryEx is OperationCanceledException
                && guard is { IsSlotCancelled: true }
                && !ct.IsCancellationRequested
                && !host.Runtime.ShuttingDown;
            if (stopped && !host.Runtime.ShuttingDown && !superseded) {
                if (jRec != null) await CA(TryAsync(() => host.Transactions.UpdatePhaseAsync(jRec.TransactionId, "RollingBack")));
                var restored = Try(spec.RestorePrevious, false);
                Exception? recEx = null;
                if (restored || (!committed && spec.IsCurrentAssetValid())) {
                    using var recCts = CreateRecoveryCts(15_000);
                    try { await CA(host.StartCoreUnlockedAsync(recCts.Token, wasSys)); } catch (Exception ex) { recEx = ex; }
                } else recEx = new InvalidOperationException(spec.BackupMissingError);
                if (recEx != null) {
                    if (jRec != null) await CA(TryAsync(() => host.Transactions.MarkRecoveryRequiredAsync(jRec.TransactionId, recEx.Message)));
                    host.Runtime.RuntimeState = CoreRuntimeState.Faulted;
                    var errMsg = host.Host.IsEnglish
                        ? spec.FormatRecoveryErrorEn(recEx.Message) : spec.FormatRecoveryErrorZh(recEx.Message);
                    host.ApplyTracker.SetState(
                        jRec != null ? RuntimeConsistencyState.Unknown : RuntimeConsistencyState.RecoveryRequired, errMsg);
                    txScope?.Dispose();
                    txScope = null;
                    host.Host.RefreshRecoverySummary();
                    host.Host.RaiseStateChanged();
                    host.Host.EndTxLog(logTxId, spec.OperationType, OperationResultStatus.FailedWithRecoveryRequired,
                        sw.ElapsedMilliseconds, recEx.Message);
                    throw new OperationRecoveryException(errMsg, OperationResultStatus.FailedWithRecoveryRequired, primaryEx, recEx);
                }
                host.ApplyTracker.MarkRolledBack(null);
                host.Host.Log(spec.RollbackRestoredLog);
                if (jRec != null) await CA(TryAsync(() => host.Transactions.CompleteAsync(jRec.TransactionId)));
                txScope?.Dispose();
                txScope = null;
                host.Host.RefreshRecoverySummary();
                host.Host.RaiseStateChanged();
                host.Host.EndTxLog(logTxId, spec.OperationType,
                    primaryEx is OperationCanceledException ? OperationResultStatus.Cancelled
                        : OperationResultStatus.FailedAndRolledBack, sw.ElapsedMilliseconds, primaryEx.Message);
                throw;
            }
            if (jRec != null) {
                if (hadPrevious && !spec.IsCurrentAssetValid() && !(Try(spec.RestorePrevious, false) && spec.IsCurrentAssetValid()))
                    await CA(TryAsync(() => host.Transactions.MarkRecoveryRequiredAsync(jRec.TransactionId, primaryEx.Message)));
                else await CA(TryAsync(() => host.Transactions.CompleteAsync(jRec.TransactionId)));
            }
            txScope?.Dispose();
            txScope = null;
            host.Host.RefreshRecoverySummary();
            host.Host.RaiseStateChanged();
            host.Host.EndTxLog(logTxId, spec.OperationType,
                superseded ? OperationResultStatus.Superseded
                    : primaryEx is OperationCanceledException ? OperationResultStatus.Cancelled
                    : OperationResultStatus.FailedWithoutChange, sw.ElapsedMilliseconds, primaryEx.Message);
            throw;
        } finally {
            txScope?.Dispose();
            guard?.Dispose();
        }
    }

    internal Task UpdateGeoDataSafelyAsync(
        StagedAssetUpdateHost host, IProgress<double>? progress = null, CancellationToken ct = default,
        bool cancelInFlight = true) =>
        ExecuteStagedAssetUpdateAsync(new StagedAssetUpdateSpec<int>(
            OperationType: "UpdateGeoData",
            ResourceId: FletchGeoDataFileName,
            ProtectedFiles: [FletchGeoDataFileName, FletchGeoDataFileName + ".prev"],
            CapturePrevious: () => {
                var sha = Fu.IsValidFletchGeoFile(coreManager.FletchGeoDataPath)
                    ? Try(() => Fu.Sha256File(coreManager.FletchGeoDataPath)) : null;
                return (sha, sha);
            },
            StageAndCommitAsync: async (acquireAsync, stopForCommitAsync, markCommitted, getOpToken) => {
                var hot = false;
                await CA(UpdateGeoDataAsync(host.GetRunningProxyPort(), progress, async () => {
                    await CA(acquireAsync());
                    BackupCurrentGeoDataForRollback();
                    if (coreManager.IsRunning) hot = true;
                    else if (host.Runtime.ActiveOrIntended) await CA(stopForCommitAsync());
                }, ct));
                var staged = Combine(coreManager.CoreDataDirectory, "fletch.fgd.stage");
                var newGeoSha = File.Exists(staged) && Fu.IsValidFletchGeoFile(staged)
                    ? Try(() => Fu.Sha256File(staged))
                    : Fu.IsValidFletchGeoFile(coreManager.FletchGeoDataPath)
                        ? Try(() => Fu.Sha256File(coreManager.FletchGeoDataPath)) : null;
                if (HasText(newGeoSha)) await CA(markCommitted(newGeoSha, newGeoSha));
                void CommitStaged() {
                    if (!File.Exists(staged)) return;
                    BackupCurrentGeoDataForRollback();
                    Fu.ReplaceFile(staged, coreManager.FletchGeoDataPath);
                    CommitFletchGeoDataTimestamp();
                }
                if (File.Exists(staged)) {
                    if (hot && coreManager.IsRunning) {
                        try {
                            var opCt = getOpToken();
                            await CA(coreManager.SyncElevatedGeoDataAsync(opCt));
                            var r = await CA(host.Api.ReloadFletchGeoDataAsync(opCt));
                            BackupCurrentGeoDataForRollback();
                            if (File.Exists(staged)) {
                                try { Fu.ReplaceFile(staged, coreManager.FletchGeoDataPath); } catch { Fu.TryDelete(staged); }
                            }
                            CommitFletchGeoDataTimestamp();
                            var asn = r.HasAsn ? $" / {r.AsnRanges} ASN" : "";
                            host.Host.Log($"Hot-reloaded {FletchGeoDataFileName} from {FletchGeoDataRepo}: "
                                + $"{r.GeositeCategories} GeoSite / {r.GeoipCategories} GeoIP{asn} ({r.FileSize} B).");
                        } catch (OperationCanceledException) { throw; } catch (Exception ex) {
                            host.Host.Log($"Hot .fgd reload via /fletch/geodata/reload failed ({host.RedactMessage(ex.Message)}); "
                                + "stopping core to commit.");
                            await CA(stopForCommitAsync());
                            CommitStaged();
                        }
                    } else CommitStaged();
                }
                return 0;
            },
            RestorePrevious: () => coreManager.RestorePreviousGeoData(force: true),
            IsCurrentAssetValid: () => Fu.IsValidFletchGeoFile(coreManager.FletchGeoDataPath),
            CleanupPrevious: () => Fu.TryDelete(coreManager.FletchPreviousGeoDataPath),
            FormatSupersededReason: static _ => "Superseded by verified GeoData update.",
            FormatSuccessLogDetail: static _ => null,
            OnSucceededAfterComplete: (_, stopped) => {
                if (!stopped && !host.Runtime.ActiveOrIntended) host.Host.MarkSavedPendingStartIfStopped();
            },
            BackupMissingError: "Previous fletch.fgd backup unavailable.",
            RollbackRestoredLog: "Restored previous fletch.fgd after restart failure.",
            FormatRecoveryErrorEn: static m => $"GeoData update failed and restoring the previous GeoData also failed: {m}",
            FormatRecoveryErrorZh: static m => $"GeoData 更新失败，且回滚恢复旧 GeoData 也失败：{m}"), host, ct, cancelInFlight);

    internal Task<string> UpdateFletchCoreSafelyAsync(
        StagedAssetUpdateHost host, IProgress<double>? progress = null, CancellationToken ct = default,
        string? overrideReleaseApiUrl = null) =>
        ExecuteStagedAssetUpdateAsync(new StagedAssetUpdateSpec<string>(
            OperationType: "UpdateCoreBinary",
            ResourceId: FletchBinaryName,
            ProtectedFiles: [FletchBinaryName, FletchBinaryName + ".prev"],
            CapturePrevious: () => {
                var (prevVer, prevBin) = (coreManager.GetCachedVersion(), coreManager.ResolveBinaryPath());
                var prevSha = prevBin != null && Fu.IsValidPeExecutable(prevBin, 512 * 1024)
                    ? Try(() => Fu.Sha256File(prevBin)) : null;
                return (prevVer, prevSha ?? prevVer);
            },
            StageAndCommitAsync: async (acquireAsync, stopForCommitAsync, markCommitted, getOpToken) => {
                var ver = await CA(DownloadFletchCoreAsync(host.GetRunningProxyPort(), progress, ct, async () => {
                    await CA(acquireAsync());
                    if (host.Runtime.ActiveOrIntended) await CA(stopForCommitAsync());
                }, overrideReleaseApiUrl));
                var newBin = coreManager.ResolveBinaryPath(true);
                var newSha = newBin != null && Fu.IsValidPeExecutable(newBin, 512 * 1024)
                    ? Try(() => Fu.Sha256File(newBin)) : null;
                await CA(markCommitted(ver, newSha ?? ver));
                var opCt = getOpToken();
                await CA(coreManager.GetCoreVersionAsync(opCt));
                opCt.ThrowIfCancellationRequested();
                return ver;
            },
            RestorePrevious: () => coreManager.RestorePreviousCoreBinary(force: true),
            IsCurrentAssetValid: () => coreManager.ResolveBinaryPath(true) is { } p && Fu.IsValidPeExecutable(p, 512 * 1024),
            CleanupPrevious: () => {
                Fu.TryDelete(coreManager.FletchPreviousBinaryPath);
                Fu.TryDelete(coreManager.FletchPreviousVersionMarkerPath);
            },
            FormatSupersededReason: static ver => $"Superseded by verified core update to v{ver}.",
            FormatSuccessLogDetail: static ver => $"v{ver}",
            OnSucceededAfterComplete: (ver, _) => host.Host.Log($"[gui] Updated Fletch core to v{ver}."),
            BackupMissingError: "Previous Fletch binary backup unavailable.",
            RollbackRestoredLog: "Restored previous Fletch binary after new core failed to start.",
            FormatRecoveryErrorEn: static m => $"Core update failed and rolling back to the previous core also failed: {m}",
            FormatRecoveryErrorZh: static m => $"内核更新失败，且回滚至旧版内核也失败：{m}"), host, ct);

    internal string? GetAvailableCoreUpdateVersion(string? currentVersion) =>
        NewerTag(_detectedCoreUpdate, currentVersion) != null ? _detectedCoreUpdate : null;
    internal void RecordDetectedCoreUpdate(string? latestVersion, string? currentVersion, Action? onChanged = null) {
        if (NewerTag(latestVersion, currentVersion) is var next && !Eq(_detectedCoreUpdate, next)) {
            _detectedCoreUpdate = next;
            onChanged?.Invoke();
        }
    }
    internal async Task CheckCoreUpdateSilentlyAsync(
        StagedAssetUpdateHost host, bool skipInitialDelay = false, string? overrideReleaseApiUrl = null,
        CancellationToken ct = default) {
        if (host.Runtime.ShuttingDown || (host.IsDeepSleep() && overrideReleaseApiUrl == null)) return;
        var (initProxy, now) = (host.GetRunningProxyPort() > 0, Environment.TickCount64);
        if (overrideReleaseApiUrl == null && _lastCoreCheckTick >= 0
            && ((_lastCoreCheckOk && now - _lastCoreCheckTick < 30 * 60 * 1000L)
                || (!_lastCoreCheckOk && _lastCoreCheckProxy == initProxy && now - _lastCoreCheckTick < 5 * 60 * 1000L))) return;
        if (Interlocked.CompareExchange(ref _coreCheckInFlight, 1, 0) != 0) return;
        var usedProxy = initProxy;
        try {
            if (!skipInitialDelay && !_coreCheckDelayed) { _coreCheckDelayed = true; await CA(Task.Delay(1500, ct)); }
            if (host.Runtime.ShuttingDown || (host.IsDeepSleep() && overrideReleaseApiUrl == null)) return;
            var port = host.GetRunningProxyPort();
            usedProxy = port > 0;
            if (coreManager.ResolveBinaryPath() == null) {
                RecordDetectedCoreUpdate(null, null, host.Host.RaiseStateChanged);
                return;
            }
            var curVer = coreManager.GetCachedVersion() ?? await CA(coreManager.GetCoreVersionAsync(ct));
            if (Blank(curVer)) return;
            using var tc = TimeoutCts(12_000, ct);
            var info = await CA(CheckFletchCoreUpdateAsync(curVer, port, tc.Token, overrideReleaseApiUrl));
            (_lastCoreCheckProxy, _lastCoreCheckOk, _lastCoreCheckTick) = (usedProxy, true, Environment.TickCount64);
            RecordDetectedCoreUpdate(info.HasUpdate ? info.LatestVersion : null, curVer, host.Host.RaiseStateChanged);
        } catch { (_lastCoreCheckProxy, _lastCoreCheckOk, _lastCoreCheckTick) = (usedProxy, false, Environment.TickCount64); } finally { Interlocked.Exchange(ref _coreCheckInFlight, 0); }
    }
    internal async Task<(string Version, bool Restarted)> InstallFletchCoreAsync(
        StagedAssetUpdateHost host, Action<double, string>? onProgress = null, CancellationToken ct = default) {
        string Msg(string en, string zh) => host.Host.IsEnglish ? en : zh;
        var (wasRunning, needsGeo) = (host.Runtime.ActiveOrIntended, !Fu.IsValidFletchGeoFile(coreManager.FletchGeoDataPath));
        var w = needsGeo ? 0.65 : 1.0;
        Action<double, string>? rep = onProgress == null ? null
            : SynchronizationContext.Current is { } sc
                ? (p, s) => sc.Post(_ => onProgress(p, s), null) : onProgress;
        CallbackProgress<double>? Prog(Func<double, double> map, string en, string zh) =>
            rep == null ? null : new(p => rep(map(p), Msg(en, zh)));
        rep?.Invoke(0, Msg("Downloading Fletch Core and verifying SHA-256...", "正在下载 Fletch 内核并校验 SHA-256..."));
        var ver = await CA(UpdateFletchCoreSafelyAsync(
            host, Prog(p => p * w, "Downloading Fletch Core...", "正在下载 Fletch 内核..."), ct));
        if (needsGeo) {
            rep?.Invoke(w, Msg("Downloading Fletch fast rule index (fletch.fgd)...", "正在下载 Fletch 快速规则索引 (fletch.fgd)..."));
            var gp = Prog(p => w + p * (1.0 - w), "Downloading Fletch rule index...", "正在下载 Fletch 规则索引...");
            try { await CA(UpdateGeoDataSafelyAsync(host, gp, ct)); } catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; } catch (Exception ex) { host.Host.Log($"[gui] Optional Fletch rule index fetch skipped: {ex.Message}"); }
        }
        rep?.Invoke(1.0, Msg("Fletch Core ready.", "Fletch 内核已就绪。"));
        host.Host.RaiseStateChanged();
        return (ver, wasRunning && coreManager.IsRunning);
    }

    public void CommitFletchGeoDataTimestamp() {
        var ts = NowMs();
        store.SetGeoTimestamps(updatedAt: ts, attemptedAt: ts);
    }
    private async Task<T> WithStageDirAsync<T>(string prefix, Func<string, Task<T>> action) {
        var dir = Combine(coreManager.RuntimeDirectory, $"{prefix}-{Environment.ProcessId}-{Guid.NewGuid():N}"[..24]);
        Directory.CreateDirectory(dir);
        try { return await CA(action(dir)); } finally { Try(() => Directory.Delete(dir, true)); }
    }
    private static async Task<(GitHubAssetDto Asset, string Sha256)> RequireAssetAsync(
        string repo, string tag, GitHubReleaseDto? rel, Func<List<GitHubAssetDto>, GitHubAssetDto?> find,
        string[] tagCands, string canonical, int proxyPort, CancellationToken ct) {
        if (rel?.Assets != null) {
            var asset = find(rel.Assets) ?? throw new InvalidOperationException($"{repo} release {tag} is missing {canonical}.");
            var sha = await CA(ResolveShaAsync(rel.Assets, asset, canonical, proxyPort, ct))
                ?? throw new InvalidOperationException($"Release asset {asset.Name} has no trusted SHA-256 digest.");
            return (asset, sha);
        }
        Exception? lastErr = null;
        foreach (var cand in tagCands) {
            var bUrl = $"https://github.com/{repo}/releases/download/{cand}";
            foreach (var f in (ReadOnlySpan<string>)["SHA256SUMS.txt", "SHA256SUMS"]) try {
                    if (ExtractChecksum(await CA(DownloadStringAsync($"{bUrl}/{f}", proxyPort, ct)), canonical) is { } sha)
                        return (new() { Name = canonical, BrowserDownloadUrl = $"{bUrl}/{canonical}" }, sha);
                } catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; } catch (Exception ex) { lastErr = ex; }
        }
        throw lastErr ?? new InvalidOperationException($"Release asset {canonical} in {repo} has no trusted SHA-256 digest.");
    }
    private static async Task<string?> ResolveShaAsync(
        List<GitHubAssetDto> list, GitHubAssetDto? asset, string fbName, int proxyPort, CancellationToken ct, string? alt = null) {
        if (Fu.NormalizeSha256(asset?.Digest) is { } d) return d;
        if (list.FirstOrDefault(static a => EqIc(a.Name, "SHA256SUMS.txt") || EqIc(a.Name, "SHA256SUMS"))?.BrowserDownloadUrl is not { } u)
            return null;
        try {
            var txt = await CA(DownloadStringAsync(u, proxyPort, ct));
            return ExtractChecksum(txt, asset?.Name ?? fbName) ?? (alt != null ? ExtractChecksum(txt, alt) : null);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; } catch { return null; }
    }
    private static GitHubAssetDto? FindFletchZip(List<GitHubAssetDto> assets, string arch, string canonical) =>
        assets.Where(a => a.Name != null && a.BrowserDownloadUrl != null && a.Name.Contains("fletch", IC)
            && a.Name.Contains("windows", IC) && a.Name.Contains(arch, IC) && a.Name.EndsWith(".zip", IC))
            .OrderBy(a => EqIc(a.Name, canonical) ? 0 : 1).FirstOrDefault();
    private static async Task DownloadVerifiedAsync(
        string url, string sha, string dest, string label, int port, IProgress<double>? p, CancellationToken ct) {
        try {
            await CA(DownloadFileAsync(url, dest, port, p, ct));
            await CA(Fu.VerifyFileSha256Async(dest, sha, label, ct));
        } catch { Fu.TryDelete(dest); throw; }
    }
    public static List<string> ExtractJsDelivrVersions(string json) {
        if (Blank(json)) return [];
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("versions", out var arr)
            && arr.ValueKind == JsonValueKind.Array ? [.. arr.EnumerateArray().Select(static it =>
                it.ValueKind == JsonValueKind.String ? it.GetString() : it.ValueKind == JsonValueKind.Object
                    && it.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null)
                .Where(static s => HasText(s)).Select(static s => s!)] : [];
    }
    private static async Task<(string Tag, GitHubReleaseDto? Release)> ResolveLatestReleaseAsync(
        string repo, int proxyPort, CancellationToken ct, string? overrideUrl = null) {
        async Task<GitHubReleaseDto?> GetRel(string u) =>
            JsonSerializer.Deserialize(await CA(DownloadStringAsync(u, proxyPort, ct)), Jc.Default.GitHubReleaseDto);
        if (HasText(overrideUrl)) return await CA(GetRel(overrideUrl)) is { } r
            ? (r.TagName ?? throw new InvalidOperationException("Release metadata has no tag_name."), r)
            : throw new InvalidOperationException("Could not parse release metadata.");
        try {
            if (await CA(GetRel($"https://api.github.com/repos/{repo}/releases/latest")) is { TagName.Length: > 0 } rel2)
                return (rel2.TagName, rel2);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; } catch { }
        var jsd = await CA(DownloadStringAsync($"https://data.jsdelivr.com/v1/packages/gh/{repo}", proxyPort, ct));
        return (ExtractJsDelivrVersions(jsd).Where(static v => ParseTag(v) != null)
            .OrderByDescending(static v => v, Comparer<string>.Create(CompareVersionTags)).FirstOrDefault()
            ?? throw new InvalidOperationException($"Unable to resolve latest version for {repo}."), null);
    }
    private static string? ExtractChecksum(string sums, string fileName) => sums
        .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
        .Select(static l => l.Trim().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
        .Where(p => p.Length >= 2 && EqIc(p[^1].TrimStart('*'), fileName))
        .Select(static p => Fu.NormalizeSha256(p[0])).FirstOrDefault(static h => h != null);
    public static async Task<T> ExecuteWithProxyFallbackAsync<T>(
        string url, int proxyPort, Func<int, Task<T>> action, CancellationToken ct) {
        if (proxyPort > 0 && !(Uri.TryCreate(url, UriKind.Absolute, out var u) && u.IsLoopback))
            try { return await CA(action(proxyPort)); } catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; } catch { }
        return await CA(action(0));
    }
    private static Task<T> FetchAsync<T>(
        string url, int proxyPort, bool isDl, int timeoutSec, IDictionary<string, string>? hdrs,
        string? defAccept, string? timeoutLbl, Func<HttpResponseMessage, CancellationToken, Task<T>> handle, CancellationToken ct) =>
        ExecuteWithProxyFallbackAsync(url, proxyPort, async port => {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (hdrs != null) foreach (var (k, v) in hdrs) req.Headers.TryAddWithoutValidation(k, v);
            if (defAccept != null && hdrs?.ContainsKey("Accept") != true) req.Headers.TryAddWithoutValidation("Accept", defAccept);
            using var cts = TimeoutCts(timeoutSec * 1000, ct);
            try {
                using var resp = await CA(GetHttpClient(port, isDl).SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token));
                resp.EnsureSuccessStatusCode();
                return await CA(handle(resp, cts.Token));
            } catch (OperationCanceledException) when (timeoutLbl != null && !ct.IsCancellationRequested) {
                throw new TimeoutException($"Timed out downloading {timeoutLbl} from {url}.");
            }
        }, ct);
    public static Task<string> DownloadStringAsync(
        string url, int proxyPort, CancellationToken ct, IDictionary<string, string>? headers = null) =>
        FetchAsync(url, proxyPort, false, 25, headers, "application/vnd.github+json, */*", "metadata",
            static (r, t) => r.Content.ReadAsStringAsync(t), ct);
    public static Task<byte[]> DownloadBytesAsync(
        string url, int proxyPort, CancellationToken ct, IDictionary<string, string>? headers = null) =>
        FetchAsync(url, proxyPort, true, 120, headers, null, null, static (r, t) => r.Content.ReadAsByteArrayAsync(t), ct);
    public static Task DownloadFileAsync(
        string url, string destinationPath, int proxyPort, IProgress<double>? progress,
        CancellationToken ct, IDictionary<string, string>? headers = null) =>
        FetchAsync(url, proxyPort, true, 300, headers, null, "file", async (resp, tok) => {
            if (GetDirectoryName(destinationPath) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
            var (part, total) = (Fu.UniqueSibling(destinationPath, "part"), resp.Content.Headers.ContentLength ?? -1L);
            var buf = ArrayPool<byte>.Shared.Rent(65536);
            try {
                await using (var net = await CA(resp.Content.ReadAsStreamAsync(tok)))
                await using (var fs = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true))
                    for (long rec = 0; ;) {
                        using var cc = TimeoutCts(30_000, tok);
                        var read = await CA(net.ReadAsync(buf.AsMemory(0, 65536), cc.Token));
                        if (read <= 0) break;
                        if ((rec += read) > 512L * 1024 * 1024) throw new InvalidDataException("Download exceeds 512 MB limit.");
                        await CA(fs.WriteAsync(buf.AsMemory(0, read), tok));
                        if (total > 0) progress?.Report(Math.Clamp((double)rec / total, 0, 1));
                    }
                Fu.ReplaceFile(part, destinationPath);
                return 0;
            } finally { ArrayPool<byte>.Shared.Return(buf); Fu.TryDelete(part); }
        }, ct);
}
