using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Runtime;
using Dart.Core.Serialization;
using J = Dart.Core.Serialization.DartJsonContext;
using SC = System.StringComparer;
using static Dart.Core.Runtime.Rt;

namespace Dart.Core.Storage;

public static class FileUtils {
    private const StringComparison Ord = StringComparison.Ordinal, Ci = StringComparison.OrdinalIgnoreCase;
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly SearchValues<char> HexChars = SearchValues.Create("0123456789abcdefABCDEF");
    private delegate void AtomicWriter<in T>(FileStream fs, T state) where T : allows ref struct;

    public static string UniqueSibling(string filePath, string suffix = "tmp") =>
        $"{filePath}.{suffix}-{Environment.ProcessId}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4))}";
    public static void ReplaceFile(string sourcePath, string targetPath) {
        if (Path.GetDirectoryName(targetPath) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
        for (int attempt = 1, delay = 30; ; attempt++, delay *= 2)
            try { File.Move(sourcePath, targetPath, overwrite: true); return; }
            catch (Exception ex) when (attempt < 5 && ex is IOException or UnauthorizedAccessException) { Thread.Sleep(delay); }
    }
    public static void WriteTextAtomic(string targetPath, string content) => WriteBytesAtomic(targetPath, Utf8NoBom.GetBytes(content));
    public static void WriteStreamAtomic(string targetPath, Action<Stream> writeAction) =>
        WriteAtomicCore(targetPath, 65536, writeAction, static (fs, w) => w(fs));
    public static void WriteBytesAtomic(string targetPath, ReadOnlySpan<byte> data) =>
        WriteAtomicCore(targetPath, 4096, data, static (fs, b) => fs.Write(b));
    private static void WriteAtomicCore<T>(string path, int buf, T state, AtomicWriter<T> write) where T : allows ref struct {
        if (Path.GetDirectoryName(path) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
        var temp = UniqueSibling(path);
        try {
            using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, buf))
            { write(fs, state); fs.Flush(true); }
            ReplaceFile(temp, path);
        } finally { TryDelete(temp); }
    }

    public static bool HasReparsePointInPath(string path, string? stopAtRoot = null) {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try {
            static string Norm(string p) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p));
            var cur = Norm(path); var stop = string.IsNullOrWhiteSpace(stopAtRoot) ? null : Norm(stopAtRoot);
            while (!string.IsNullOrEmpty(cur)) {
                if ((File.Exists(cur) || Directory.Exists(cur)) && (File.GetAttributes(cur) & FileAttributes.ReparsePoint) != 0)
                    return true;
                if ((stop != null && string.Equals(cur, stop, Ci)) || Path.GetDirectoryName(cur) is not { Length: > 0 } p) break;
                var parent = Path.TrimEndingDirectorySeparator(p); if (string.Equals(parent, cur, Ci)) break; cur = parent;
            }
            return false;
        } catch { return true; }
    }

    public static void TryDelete(string? path)
        { if (!string.IsNullOrEmpty(path)) try { if (File.Exists(path)) File.Delete(path); } catch { } }
    public static string Sha256Hex(string input) => Sha256Hex(Utf8NoBom.GetBytes(input));
    public static string Sha256Hex(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    public static string Sha256File(string filePath) { using var fs = File.OpenRead(filePath); return Convert.ToHexStringLower(SHA256.HashData(fs)); }
    public static string? NormalizeSha256(string? raw) {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.AsSpan().Trim(); if (s.StartsWith("sha256:", Ci)) s = s[7..].Trim();
        return s.Length == 64 && !s.ContainsAnyExcept(HexChars) ? s.ToString().ToLowerInvariant() : null;
    }

    public static async Task VerifyFileSha256Async(string filePath, string expectedHex, string label, CancellationToken ct = default) {
        var exp = NormalizeSha256(expectedHex) ?? throw new InvalidOperationException($"Missing valid SHA-256 digest for {label}.");
        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
        var actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false));
        if (!string.Equals(actual, exp, Ci))
            throw new InvalidOperationException($"SHA-256 mismatch for {label}: expected {exp}, got {actual}.");
    }

    public static bool IsValidPeExecutable(string filePath, long minBytes = 1024 * 1024) {
        try {
            var info = new FileInfo(filePath); if (!info.Exists || info.Length < minBytes) return false;
            using var fs = File.OpenRead(filePath); Span<byte> h = stackalloc byte[64], sig = stackalloc byte[4];
            if (fs.ReadAtLeast(h, 64, false) < 64 || h[0] != 'M' || h[1] != 'Z') return false;
            var peOff = BinaryPrimitives.ReadInt32LittleEndian(h[0x3C..0x40]); if (peOff < 64 || peOff > info.Length - 4) return false;
            fs.Position = peOff; return fs.ReadAtLeast(sig, 4, false) == 4 && sig.SequenceEqual("PE\0\0"u8);
        } catch { return false; }
    }
    public static bool IsValidFletchGeoFile(string filePath) => TryReadFletchGeoHeader(filePath, out _, out _, out _);
    public static bool TryReadFletchGeoHeader(string filePath, out int geositeCount, out int geoipCount, out long buildUnixSec) =>
        TryReadFletchGeoHeader(filePath, out geositeCount, out geoipCount, out buildUnixSec, out _);

    public static bool TryReadFletchGeoHeader(
        string filePath, out int geositeCount, out int geoipCount, out long buildUnixSec, out bool hasAsn) {
        geositeCount = geoipCount = 0; buildUnixSec = 0; hasAsn = false;
        try {
            var info = new FileInfo(filePath); if (!info.Exists || info.Length < 64) return false;
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> h = stackalloc byte[64];
            if (fs.ReadAtLeast(h, 64, false) < 64 || !h[..3].SequenceEqual("FGD"u8) || h[3] is not (0x01 or 0x02)) return false;
            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(h[4..]), gs = BinaryPrimitives.ReadUInt32LittleEndian(h[8..]),
                gi = BinaryPrimitives.ReadUInt32LittleEndian(h[12..]), asnLen = BinaryPrimitives.ReadUInt32LittleEndian(h[60..]);
            ulong gsOff = BinaryPrimitives.ReadUInt64LittleEndian(h[16..]), giOff = BinaryPrimitives.ReadUInt64LittleEndian(h[24..]),
                decl = BinaryPrimitives.ReadUInt64LittleEndian(h[32..]), ts = BinaryPrimitives.ReadUInt64LittleEndian(h[40..]),
                asnOff = BinaryPrimitives.ReadUInt64LittleEndian(h[52..]);
            if (decl != (ulong)info.Length || gsOff > decl || (ulong)gs * 32UL > decl - gsOff ||
                giOff > decl || (ulong)gi * 32UL > decl - giOff) return false;
            geositeCount = (int)Math.Min(gs, int.MaxValue); geoipCount = (int)Math.Min(gi, int.MaxValue);
            buildUnixSec = (long)Math.Min(ts, (ulong)long.MaxValue);
            hasAsn = h[3] >= 0x02 && (flags & 1U) != 0 && asnOff >= 64UL && asnLen >= 32U && asnOff <= decl && asnLen <= decl - asnOff;
            return true;
        } catch { return false; }
    }

    public static bool TryNormalizeSafeOpenTarget(string? pathOrUrl, out string safeTarget) {
        safeTarget = ""; if (string.IsNullOrWhiteSpace(pathOrUrl)) return false; var t = pathOrUrl.Trim();
        if (t.StartsWith("file:", Ci) || t.StartsWith(@"\\", Ord) || t.StartsWith("//", Ord)) return false;
        if (Path.IsPathFullyQualified(t) && Directory.Exists(t)) { safeTarget = Path.GetFullPath(t); return true; }
        if (!Uri.TryCreate(t, UriKind.Absolute, out var u) || u.Scheme is not ("https" or "http")) return false;
        safeTarget = u.AbsoluteUri; return true;
    }
    public static string ResolveAppDataDirectory(string? customDir = null) {
        var t = !string.IsNullOrWhiteSpace(customDir) ? Path.GetFullPath(customDir)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Dart");
        Directory.CreateDirectory(t); return t;
    }
}

public sealed class PreparedBackupRestore {
    internal PreparedBackupRestore(string token, string filePath, string digest, BackupDocument document) =>
        (Token, FilePath, Digest, Document) = (token, filePath, digest, document);
    public string Token { get; } public string FilePath { get; } public string Digest { get; }
    public BackupDocument Document { get; } internal bool Committed;
}

public sealed class BackupService(AppStore store, ProfileHistoryStore history) {
    public const long MaxBackupBytes = 64L * 1024 * 1024;
    private sealed record StagedSelection(string Token, string FilePath, string Digest, DateTimeOffset ExpiresAt);
    private readonly Lock _gate = new(); private StagedSelection? _selection;
    private static void Require(bool ok, string msg) { if (!ok) throw new InvalidDataException(msg); }

    public string ExportBackup(string destinationPath) {
        var doc = ValidateBackupDocument(new BackupDocument {
            Kind = "dart-network-control-backup", SchemaVersion = 1, AppVersion = AppConstants.AppVersion,
            CreatedAt = DateTimeOffset.UtcNow.ToString("O"), Data = store.ExportSnapshot() });
        FileUtils.WriteStreamAtomic(destinationPath, fs => {
            using var bw = new BoundedWriteStream(fs, MaxBackupBytes);
            JsonSerializer.Serialize(bw, doc, J.Default.BackupDocument);
        });
        return destinationPath;
    }
    public BackupSummary SelectBackupFile(string filePath) {
        var (doc, digest) = LoadAndValidateBackup(filePath); var token = Guid.NewGuid().ToString("N");
        lock (_gate) _selection = new(token, filePath, digest, DateTimeOffset.UtcNow.AddMinutes(10));
        var customCount = doc.Data.CustomNodes?.Count ?? 0;
        return new() { Token = token, FileName = Path.GetFileName(filePath), FilePath = filePath, AppVersion = doc.AppVersion,
            CreatedAt = doc.CreatedAt, Configs = doc.Data.Subscriptions.Count, CustomNodes = customCount,
            Nodes = doc.Data.Subscriptions.Sum(static s => s.Nodes.Count) + customCount,
            Providers = doc.Data.Subscriptions.Sum(static s => s.ClashProxyProviders.Count),
            RemoteRules = doc.Data.CustomRuleSets.Count, LocalRules = doc.Data.LocalRules.Count };
    }
    public PreparedBackupRestore PrepareRestore(string token) {
        StagedSelection sel;
        lock (_gate) {
            if (_selection == null || !string.Equals(_selection.Token, token, StringComparison.Ordinal))
                throw new InvalidOperationException("Backup selection token is invalid.");
            if (DateTimeOffset.UtcNow > _selection.ExpiresAt)
                { _selection = null; throw new InvalidOperationException("Backup selection expired. Please select the backup file again."); }
            sel = _selection;
        }
        var (doc, digest) = LoadAndValidateBackup(sel.FilePath);
        if (!string.Equals(digest, sel.Digest, StringComparison.OrdinalIgnoreCase)) {
            lock (_gate) if (_selection == sel) _selection = null;
            throw new InvalidOperationException("Backup file changed on disk after selection. Aborting restore.");
        }
        return new(sel.Token, sel.FilePath, digest, doc);
    }
    public void CommitPreparedRestore(PreparedBackupRestore prepared) {
        ArgumentNullException.ThrowIfNull(prepared);
        lock (_gate) {
            if (prepared.Committed)
                throw new InvalidOperationException("Prepared backup restore has already been committed.");
            if (_selection == null || !string.Equals(_selection.Token, prepared.Token, StringComparison.Ordinal)
                || !string.Equals(_selection.Digest, prepared.Digest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Backup selection token is invalid.");
            if (DateTimeOffset.UtcNow > _selection.ExpiresAt)
                { _selection = null; throw new InvalidOperationException("Backup selection expired. Please select the backup file again."); }
            _selection = null; prepared.Committed = true;
        }
        var before = store.ExportSnapshot();
        var nextIds = prepared.Document.Data.Subscriptions.Select(static s => s.Id).ToHashSet(SC.Ordinal);
        foreach (var ex in before.Subscriptions) if (nextIds.Contains(ex.Id)) history.Save(ex);
        var mutVerBefore = store.StoreMutationVersion;
        try { store.ReplaceSnapshot(prepared.Document.Data); }
        catch {
            if (store.StoreMutationVersion != mutVerBefore) { try { store.ReplaceSnapshot(before); } catch { } }
            throw;
        }
    }
    public void RestoreSelectedBackup(string token) => CommitPreparedRestore(PrepareRestore(token));

    public static (BackupDocument Document, string Digest) LoadAndValidateBackup(string filePath) {
        var info = new FileInfo(filePath);
        if (!info.Exists) throw new FileNotFoundException("Backup file does not exist.", filePath);
        Require(info.Length <= MaxBackupBytes, "Backup file exceeds maximum 64 MB size.");
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
        Require(fs.Length <= MaxBackupBytes, "Backup file exceeds maximum 64 MB size.");
        var digest = Convert.ToHexStringLower(SHA256.HashData(fs)); fs.Position = 0;
        var doc = ValidateBackupDocument(JsonSerializer.Deserialize(fs, J.Default.BackupDocument));
        return (doc, digest);
    }

    private static BackupDocument ValidateBackupDocument(BackupDocument? doc) {
        if (doc == null) throw new InvalidDataException("Invalid backup JSON document.");
        Require(string.Equals(doc.Kind, "dart-network-control-backup", StringComparison.Ordinal) && doc.SchemaVersion == 1,
            "Unsupported backup document kind or schemaVersion.");
        var data = doc.Data ?? throw new InvalidDataException("Backup document is missing data section.");
        ValidateList(data.Subscriptions, "subscription", AppStore.MaxSubscriptions, static s => s.Id);
        ValidateList(data.CustomRuleSets, "custom rule-set", AppStore.MaxCustomRuleSets, static c => c.Id);
        ValidateList(data.LocalRules, "local rule", AppStore.MaxLocalRules, static r => r.Id);
        data.CustomNodes = ValidateList(data.CustomNodes, "custom node", AppStore.MaxCustomNodes, static c => c.Id, false);
        int totalNodes = 0, totalProvs = 0;
        foreach (var sub in data.Subscriptions) {
            (sub.Nodes, sub.PolicyGroups, sub.ClashRules) = (sub.Nodes ?? [], sub.PolicyGroups ?? [], sub.ClashRules ?? []);
            (sub.ClashRuleProviders, sub.ClashProxyProviders, sub.ClashHosts) =
                (sub.ClashRuleProviders ?? new(SC.Ordinal), sub.ClashProxyProviders ?? new(SC.Ordinal), sub.ClashHosts ?? new(SC.Ordinal));
            sub.FallbackNodes = AppStore.SanitizeFallbackNodes(sub.FallbackNodes);
            Require(!sub.Nodes.Any(static n => n == null), $"Backup subscription '{sub.Name}' contains null proxy nodes.");
            Require((totalNodes += sub.Nodes.Count) <= AppStore.MaxTotalSubscriptionNodes,
                $"Backup exceeds maximum total proxy nodes ({AppStore.MaxTotalSubscriptionNodes:N0}).");
            Require((totalProvs += sub.ClashProxyProviders.Count) <= AppStore.MaxTotalProxyProviders,
                $"Backup exceeds maximum total proxy providers ({AppStore.MaxTotalProxyProviders:N0}).");
            var normProvs = ProxyProviderValidator.NormalizeProxyProviders(sub.ClashProxyProviders);
            Require(normProvs.Count == sub.ClashProxyProviders.Count,
                $"Backup subscription '{sub.Name}' contains malformed proxy providers.");
            sub.ClashProxyProviders = normProvs;
        }
        foreach (var crs in data.CustomRuleSets) crs.Rules ??= [];
        for (var i = 0; i < data.LocalRules.Count; i++) data.LocalRules[i] = LocalRulesEngine.ValidateAndNormalize(data.LocalRules[i]);
        data.CustomNodes = AppStore.SanitizeCustomNodes(data.CustomNodes);
        AppStore.ValidateSettingsCandidate(data.Settings ??= new());
        return doc;
    }

    private sealed class BoundedWriteStream(Stream inner, long maxBytes) : Stream {
        private long _written;
        private void AddBytes(int count) {
            if (count <= 0) return;
            if (_written > maxBytes - count) throw new InvalidDataException("Backup file exceeds maximum 64 MB size.");
            _written += count;
        }
        public override bool CanRead => false; public override bool CanSeek => false; public override bool CanWrite => true;
        public override long Length => _written;
        public override long Position { get => _written; set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) { AddBytes(count); inner.Write(buffer, offset, count); }
        public override void Write(ReadOnlySpan<byte> buffer) { AddBytes(buffer.Length); inner.Write(buffer); }
        public override void WriteByte(byte value) { AddBytes(1); inner.WriteByte(value); }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
            { AddBytes(count); return inner.WriteAsync(buffer, offset, count, ct); }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
            { AddBytes(buffer.Length); return inner.WriteAsync(buffer, ct); }
    }

    private static List<T> ValidateList<T>(
        List<T>? list, string label, int max, Func<T, string> idSel, bool req = true) where T : class {
        if (list == null) return req ? throw new InvalidDataException("Backup document is missing required collections.") : [];
        Require(!list.Any(static x => x == null), $"Backup contains null {label} entries.");
        Require(list.Count <= max, $"Backup exceeds maximum {label} count ({max}).");
        var seen = new HashSet<string>(SC.Ordinal);
        foreach (var item in list)
            Require(idSel(item) is var id && !string.IsNullOrWhiteSpace(id) && id.Length <= AppStore.MaxIdLength && seen.Add(id),
                $"Backup contains missing, oversized, or duplicate {label} ID.");
        return list;
    }
}

/// <summary>
/// Host callbacks for <see cref="BackupRestoreService"/> (configured by DartController or standalone tests).
/// Invoked strictly inside CoreLifecycleLane (acquired once by RestoreSelectedBackupAsync) and outside AppStore._gate;
/// StartCoreUnlockedAsync must run unlocked without re-entering CoreLifecycleLane.
/// Caller CancellationTokens propagate to preparation and post-commit core start, while store commit runs uncancelled
/// and rollback restart uses a bounded recovery CTS. Pre-commit exceptions rethrow without store mutation; post-commit
/// start failures mark RecoveryRequired and return the diagnostic message without duplicate compensation.
/// </summary>
public sealed class BackupRestoreServiceHooks {
    internal IMutationServiceHost? Host { get; init; }
    public Func<bool>? IsEnglish { get; init; }
    public Func<bool>? IsCoreProcessRunning { get; init; }
    public Func<bool>? HasEffectiveActiveProfile { get; init; }
    public Action? CancelSubscriptionRefreshes { get; init; }
    public Action? CancelCrsRefreshes { get; init; }
    public Func<CancellationToken, bool?, Task> StartCoreUnlockedAsync { get; init; } = static (_, _) => Task.CompletedTask;
    public Action? ResetCachesAfterRestore { get; init; }
    public Action<string>? SetSmartMode { get; init; }
    public Action? RefreshRecoverySummarySnapshot { get; init; }
}

public sealed class BackupRestoreService(
    AppStore store, BackupService backups, TransactionJournal transactions,
    RecoveryCoordinator recovery, RuntimeService runtime, ConfigApplyTracker applyTracker,
    BackupRestoreServiceHooks? hooks = null) {
    private readonly AppStore _store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly BackupService _backups = backups ?? throw new ArgumentNullException(nameof(backups));
    private readonly TransactionJournal _transactions = transactions ?? throw new ArgumentNullException(nameof(transactions));
    private readonly RecoveryCoordinator _recovery = recovery ?? throw new ArgumentNullException(nameof(recovery));
    private readonly RuntimeService _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
    private readonly ConfigApplyTracker _applyTracker = applyTracker ?? throw new ArgumentNullException(nameof(applyTracker));
    private readonly BackupRestoreServiceHooks _hooks = hooks ?? new();

    private bool IsEn => _hooks.IsEnglish?.Invoke() ?? _hooks.Host?.IsEnglish ?? true;
    private string Msg(string en, string zh) => IsEn ? en : zh;
    private bool IsCoreProcessRunning => _hooks.IsCoreProcessRunning?.Invoke() ?? _runtime.IsCoreRunning;
    private bool HasEffectiveActiveProfile =>
        _hooks.HasEffectiveActiveProfile?.Invoke() ?? (_store.ActiveSubId != null || _store.HasEnabledCustomNodes());
    private void Log(string msg) => _hooks.Host?.Log(msg);
    private void MarkSavedPendingStartIfStopped() => _hooks.Host?.MarkSavedPendingStartIfStopped();
    private void RefreshRecoverySummarySnapshot() => _hooks.RefreshRecoverySummarySnapshot?.Invoke();
    private void RaiseStateChanged() => _hooks.Host?.RaiseStateChanged();
    private long BeginTxLog(string op, string? resourceId = null) => _hooks.Host?.BeginTxLog(op, resourceId) ?? 0;
    private void EndTxLog(long txId, string op, OperationResultStatus status, long elapsedMs, string? detail = null) =>
        _hooks.Host?.EndTxLog(txId, op, status, elapsedMs, detail);

    public Task<string?> RestoreSelectedBackupAsync(string token, CancellationToken ct = default) => _runtime.RunLifecycleAsync(async opCt => {
        var logTxId = BeginTxLog("RestoreBackup"); var sw = Stopwatch.StartNew(); var txLogged = false;
        try {
            var prepared = await CA(Task.Run(() => _backups.PrepareRestore(token), opCt));
            var (wasRun, wasSys, prevActive) = (_runtime.ActiveOrIntended, _runtime.HasSystemProxy, _store.ActiveSubId);
            _hooks.CancelSubscriptionRefreshes?.Invoke();
            _hooks.CancelCrsRefreshes?.Invoke();
            await CA(_runtime.CancelAuxLanesAsync());
            var expectedTargetActive = prepared.Document.Data.ActiveSub is { Length: > 0 } a
                && prepared.Document.Data.Subscriptions.Any(s => s?.Id == a)
                ? a : prepared.Document.Data.Subscriptions.FirstOrDefault()?.Id;
            var expectedTargetManifest = BackupManifestVerifier.ComputeExpectedForSnapshot(prepared.Document.Data).ToToken();
            var prevManifest = BackupManifestVerifier.ComputeFromStore(_store).ManifestToken;
            var protectedFiles = _store.GetReferencedPayloadFiles();
            var jRec = _transactions.Begin("RestoreBackup", expectedTargetActive, prevActive, expectedTargetActive,
                "ApplyingExternal", protectedFiles: protectedFiles, previousRevision: prevManifest, targetRevision: expectedTargetManifest,
                requiresActiveProfile: expectedTargetActive != null);
            using var txScope = _recovery.TrackInFlight(jRec.TransactionId);
            try {
                if (wasRun) await CA(_runtime.StopUnlockedAsync(false));
                try {
                    await CA(Task.Run(() => _backups.CommitPreparedRestore(prepared), CancellationToken.None));
                    Try(() => _transactions.UpdatePhase(jRec.TransactionId, "CommittedIndex"));
                } catch (Exception commitEx) {
                    Try(() => _transactions.UpdatePhase(jRec.TransactionId, "RollingBack"));
                    Exception? recEx = null;
                    if (wasRun && !IsCoreProcessRunning && !_runtime.ShuttingDown) {
                        using var recCts = CreateRecoveryCts(15_000);
                        try { await CA(_hooks.StartCoreUnlockedAsync(recCts.Token, wasSys)); }
                        catch (Exception ex) { recEx = ex; }
                    }
                    if (recEx != null) {
                        Try(() => _transactions.MarkRecoveryRequired(jRec.TransactionId, recEx.Message));
                        _runtime.RuntimeState = CoreRuntimeState.Faulted;
                        var errMsg = Msg(
                            $"Backup restore failed and restarting the previous core also failed: {recEx.Message}",
                            $"备份恢复失败，且重新启动原内核也失败：{recEx.Message}");
                        _applyTracker.SetState(RuntimeConsistencyState.Unknown, errMsg);
                        txScope.Dispose();
                        RefreshRecoverySummarySnapshot();
                        RaiseStateChanged();
                        EndTxLog(logTxId, "RestoreBackup",
                            OperationResultStatus.FailedWithRecoveryRequired, sw.ElapsedMilliseconds, recEx.Message);
                        txLogged = true;
                        throw new OperationRecoveryException(
                            errMsg, OperationResultStatus.FailedWithRecoveryRequired, commitEx, recEx);
                    }
                    if (wasRun)
                        _applyTracker.MarkRolledBack(Msg("Backup restore failed; previous session restored.", "备份恢复失败，已恢复原运行状态。"));
                    Try(() => _transactions.Complete(jRec.TransactionId));
                    txScope.Dispose();
                    RefreshRecoverySummarySnapshot();
                    RaiseStateChanged();
                    EndTxLog(logTxId, "RestoreBackup",
                        OperationResultStatus.FailedAndRolledBack, sw.ElapsedMilliseconds, commitEx.Message);
                    txLogged = true;
                    throw;
                }
                _hooks.ResetCachesAfterRestore?.Invoke();
                var r = _store.GetSettings();
                _hooks.SetSmartMode?.Invoke(r.SmartMode);
                string? startErr = null;
                if (wasRun) {
                    if (HasEffectiveActiveProfile) {
                        try { await CA(_hooks.StartCoreUnlockedAsync(opCt, !r.EnableTun && r.AutoSetSystemProxy)); }
                        catch (Exception sx) {
                            if (!IsCoreProcessRunning) { _runtime.CoreIntended = false; _runtime.RuntimeState = CoreRuntimeState.Faulted; }
                            startErr = HasText(sx.Message) ? sx.Message : "Core failed to start after backup restore.";
                            _applyTracker.SetState(RuntimeConsistencyState.SavedNotApplied, startErr);
                        }
                    } else {
                        _runtime.CoreIntended = false;
                        if (_store.LastRunning) _store.LastRunning = false;
                        _runtime.RuntimeState = CoreRuntimeState.Stopped;
                        _applyTracker.SetState(RuntimeConsistencyState.Synced, null);
                    }
                } else MarkSavedPendingStartIfStopped();
                if (startErr != null) {
                    Try(() => _transactions.MarkRecoveryRequired(jRec.TransactionId, startErr));
                    txScope.Dispose();
                    RefreshRecoverySummarySnapshot();
                } else {
                    Try(() => _transactions.Complete(jRec.TransactionId));
                    txScope.Dispose();
                    _recovery.CompleteSupersededForExplicitOperation(
                        "RestoreBackup", null, jRec.TransactionId, "Superseded by verified backup restore.", Log);
                    Try(_store.PruneOrphanPayloads);
                    RefreshRecoverySummarySnapshot();
                }
                RaiseStateChanged();
                EndTxLog(logTxId, "RestoreBackup",
                    startErr == null ? OperationResultStatus.Succeeded : OperationResultStatus.FailedWithRecoveryRequired,
                    sw.ElapsedMilliseconds, startErr);
                txLogged = true;
                return startErr;
            } finally { txScope.Dispose(); }
        } catch (OperationRecoveryException) { throw; }
        catch (Exception ex) {
            if (!txLogged) EndTxLog(logTxId, "RestoreBackup",
                ex is OperationCanceledException ? OperationResultStatus.Cancelled : OperationResultStatus.FailedWithoutChange,
                sw.ElapsedMilliseconds, ex.Message);
            throw;
        }
    }, ct);
}

public sealed partial class TransactionJournal(string rootDirectory) {
    public const int CurrentVersion = 1;
    public const string JournalFileName = "pending-transactions.json";
    private readonly Lock _gate = new();
    internal Func<Exception>? SimulatedReadFaultForTest { get; set; }
    internal Func<Exception>? SimulatedWriteFaultForTest { get; set; }
    public string RootDirectory { get; } = Path.GetFullPath(rootDirectory);
    public string JournalPath => Path.Combine(RootDirectory, JournalFileName);

    [GeneratedRegex(@"(?:[a-zA-Z][a-zA-Z0-9+.-]*)?://[^\s""'<>)\]]*", RegexOptions.CultureInvariant)]
    private static partial Regex ReasonUrlRegex();
    [GeneratedRegex(
        @"(?:(?:password|passwd|secret|token|api_?key|authorization)[""']?\s*[:=]\s*[""']?(?:bearer\s+)?|\bbearer\s+)[^\s&;,'""<>)\]]*[""']?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReasonSecretRegex();

    public PendingTransactionRecord Begin(
        string operationType, string? resourceId = null, string? previousValue = null,
        string? targetValue = null, string phase = "started",
        IEnumerable<string>? protectedFiles = null, string? transactionId = null,
        string? previousRevision = null, string? targetRevision = null,
        bool requiresActiveProfile = false, string? failureReason = null) {
        var op = SanitizeToken(operationType, "");
        if (op.Length == 0) throw new ArgumentException("Transaction operationType is required.", nameof(operationType));
        var txId = SanitizeToken(transactionId, Guid.NewGuid().ToString("N"));
        PendingTransactionRecord rec = new() {
            TransactionId = txId, OperationType = op, ResourceId = SanitizeValue(resourceId),
            PreviousValue = SanitizeValue(previousValue), TargetValue = SanitizeValue(targetValue),
            Phase = SanitizeToken(phase, "started"), PreviousRevision = SanitizeValue(previousRevision),
            TargetRevision = SanitizeValue(targetRevision), FailureReason = SanitizeReason(failureReason),
            RequiresActiveProfile = requiresActiveProfile, ProtectedFiles = SanitizeFiles(protectedFiles),
            CreatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), RetryCount = 0
        };
        lock (_gate) {
            var doc = ReadDocLocked();
            doc.Records.RemoveAll(r => string.Equals(r.TransactionId, txId, StringComparison.Ordinal));
            doc.Records.Add(rec);
            WriteDocLocked(doc);
        }
        return rec.Clone();
    }

    public bool UpdatePhase(
        string transactionId, string phase, IEnumerable<string>? protectedFiles = null, string? targetValue = null,
        string? targetRevision = null, string? failureReason = null) {
        if (string.IsNullOrWhiteSpace(transactionId)) return false;
        lock (_gate) {
            var doc = ReadDocLocked();
            if (doc.Records.FirstOrDefault(r => string.Equals(r.TransactionId, transactionId, StringComparison.Ordinal)) is not { } rec)
                return false;
            rec.Phase = SanitizeToken(phase, rec.Phase);
            if (protectedFiles != null) rec.ProtectedFiles = SanitizeFiles(protectedFiles);
            if (targetValue != null) rec.TargetValue = SanitizeValue(targetValue);
            if (targetRevision != null) rec.TargetRevision = SanitizeValue(targetRevision);
            if (failureReason != null) rec.FailureReason = SanitizeReason(failureReason) ?? rec.FailureReason;
            WriteDocLocked(doc);
            return true;
        }
    }

    public bool MarkRecoveryRequired(string transactionId, string? failureReason) {
        if (string.IsNullOrWhiteSpace(transactionId)) return false;
        lock (_gate) {
            var doc = ReadDocLocked();
            if (doc.Records.FirstOrDefault(r => string.Equals(r.TransactionId, transactionId, StringComparison.Ordinal)) is not { } rec)
                return false;
            rec.Phase = "RecoveryRequired";
            rec.FailureReason = SanitizeReason(failureReason) ?? rec.FailureReason;
            WriteDocLocked(doc);
            return true;
        }
    }

    public bool Complete(string transactionId) {
        if (string.IsNullOrWhiteSpace(transactionId)) return false;
        lock (_gate) {
            var doc = ReadDocLocked();
            if (doc.Records.RemoveAll(r => string.Equals(r.TransactionId, transactionId, StringComparison.Ordinal)) == 0) return false;
            WriteDocLocked(doc);
            return true;
        }
    }

    public bool TryCompleteVerified(
        string transactionId, string expectedPhase, string? expectedTargetValue, string? expectedTargetRevision,
        out bool notFoundOrChanged, out string? ioError, string? supersededByTxId = null, string? supersedeReason = null) {
        notFoundOrChanged = false; ioError = null;
        if (string.IsNullOrWhiteSpace(transactionId)) { notFoundOrChanged = true; return false; }
        lock (_gate) {
            if (!TryReadDocStrictLocked(out var doc, out ioError)) return false;
            var rec = doc.Records.FirstOrDefault(r => string.Equals(r.TransactionId, transactionId, StringComparison.Ordinal));
            if (rec == null
                || !string.Equals(rec.Phase, expectedPhase, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(rec.TargetValue ?? "", expectedTargetValue ?? "", StringComparison.Ordinal)
                || !string.Equals(rec.TargetRevision ?? "", expectedTargetRevision ?? "", StringComparison.Ordinal)) {
                notFoundOrChanged = true; return false;
            }
            if (supersededByTxId != null) rec.SupersededByTransactionId = SanitizeValue(supersededByTxId);
            if (supersedeReason != null) rec.SupersedeReason = SanitizeReason(supersedeReason);
            doc.Records.Remove(rec);
            try { WriteDocLocked(doc); return true; }
            catch (Exception ex) { ioError = SanitizeReason(ex.Message) ?? "Failed to write transaction journal."; return false; }
        }
    }

    public List<PendingTransactionRecord> ListPending() {
        lock (_gate) return [.. ReadDocLocked().Records.Select(static r => r.Clone())];
    }

    public bool TryListPending(out List<PendingTransactionRecord> records, out string? error) {
        lock (_gate) {
            if (!TryReadDocStrictLocked(out var doc, out error)) { records = []; return false; }
            records = [.. doc.Records.Select(static r => r.Clone())];
            return true;
        }
    }

    public bool TryIncrementRetry(string transactionId, int maxRetries = 2) {
        if (string.IsNullOrWhiteSpace(transactionId) || maxRetries <= 0) return false;
        lock (_gate) {
            var doc = ReadDocLocked();
            if (doc.Records.FirstOrDefault(r => string.Equals(r.TransactionId, transactionId, StringComparison.Ordinal)) is not { } rec)
                return false;
            if (rec.RetryCount >= maxRetries) return false;
            rec.RetryCount++;
            WriteDocLocked(doc);
            return true;
        }
    }

    public static bool TryGetProtectedPayloadFiles(string rootDirectory, out HashSet<string> files) {
        files = new(SC.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(rootDirectory)) return true;
        var path = Path.Combine(rootDirectory, JournalFileName);
        if (!File.Exists(path)) return true;
        try {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var doc = JsonSerializer.Deserialize(fs, J.Default.PendingTransactionJournal);
            if (doc == null) return false;
            if (doc.Records == null) return true;
            foreach (var rec in doc.Records) {
                if (rec?.ProtectedFiles == null) continue;
                foreach (var f in rec.ProtectedFiles) if (SanitizeFileName(f) is { Length: > 0 } safe) files.Add(safe);
            }
            return true;
        } catch { files.Clear(); return false; }
    }

    public static HashSet<string> GetProtectedPayloadFiles(string rootDirectory) =>
        TryGetProtectedPayloadFiles(rootDirectory, out var files) ? files : new(SC.OrdinalIgnoreCase);

    private bool TryReadDocStrictLocked(out PendingTransactionJournal doc, out string? error) {
        if (SimulatedReadFaultForTest is { } rf) {
            var ex = rf(); doc = new() { Version = CurrentVersion };
            error = SanitizeReason(ex?.Message) ?? "Simulated transaction journal read fault.";
            return false;
        }
        if (!File.Exists(JournalPath)) { doc = new() { Version = CurrentVersion }; error = null; return true; }
        try {
            using var fs = new FileStream(JournalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var parsed = JsonSerializer.Deserialize(fs, J.Default.PendingTransactionJournal);
            if (parsed == null) {
                doc = new() { Version = CurrentVersion }; error = "Transaction journal document was empty or null."; return false;
            }
            parsed.Version = CurrentVersion;
            parsed.Records = [.. (parsed.Records ?? []).Where(static r => r != null && !string.IsNullOrWhiteSpace(r.TransactionId))];
            foreach (var r in parsed.Records) r.ProtectedFiles ??= [];
            doc = parsed; error = null; return true;
        } catch (Exception ex) {
            doc = new() { Version = CurrentVersion };
            error = SanitizeReason(ex.Message) ?? "Failed to read transaction journal.";
            return false;
        }
    }
    private PendingTransactionJournal ReadDocLocked() =>
        TryReadDocStrictLocked(out var doc, out _) ? doc : new() { Version = CurrentVersion };
    private void WriteDocLocked(PendingTransactionJournal doc) {
        if (SimulatedWriteFaultForTest is { } wf) throw wf();
        doc.Version = CurrentVersion;
        FileUtils.WriteTextAtomic(JournalPath, JsonSerializer.Serialize(doc, J.Default.PendingTransactionJournal));
    }
    private static bool ContainsSensitiveOrMultiline(string s) =>
        s.IndexOfAny(['\r', '\n', '\0']) >= 0 || s.Contains("://", StringComparison.Ordinal) ||
        s.Contains("password=", StringComparison.OrdinalIgnoreCase) || s.Contains("passwd=", StringComparison.OrdinalIgnoreCase) ||
        s.Contains("secret=", StringComparison.OrdinalIgnoreCase) || s.Contains("token=", StringComparison.OrdinalIgnoreCase) ||
        s.Contains("apikey=", StringComparison.OrdinalIgnoreCase) || s.Contains("api_key=", StringComparison.OrdinalIgnoreCase) ||
        s.Contains("authorization", StringComparison.OrdinalIgnoreCase) || s.Contains("bearer ", StringComparison.OrdinalIgnoreCase);
    public static string? SanitizeReason(string? raw) {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var sb = new StringBuilder(raw.Length);
        var prevSpace = false;
        foreach (var ch in raw) {
            var c = ch is '\r' or '\n' or '\0' or '\t' ? ' ' : ch;
            if (c == ' ') { if (!prevSpace && sb.Length > 0) sb.Append(' '); prevSpace = true; }
            else { sb.Append(c); prevSpace = false; }
        }
        var s = sb.ToString().Trim();
        if (s.Length == 0) return null;
        if (s.Contains("://", StringComparison.Ordinal)) s = ReasonUrlRegex().Replace(s, "[redacted]");
        s = ReasonSecretRegex().Replace(s, "[redacted]").Trim();
        return s.Length == 0 ? null : s.Length <= 256 ? s : s[..256].TrimEnd();
    }
    private static string? SanitizeValue(string? raw) {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var t = raw.Trim();
        return ContainsSensitiveOrMultiline(t) ? null : t.Length <= 256 ? t : t[..256];
    }
    private static string SanitizeToken(string? raw, string fallback) => SanitizeValue(raw) is { Length: > 0 } s ? s : fallback;
    private static string? SanitizeFileName(string? raw) {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var t = raw.Trim();
        if (ContainsSensitiveOrMultiline(t)) return null;
        var leaf = Path.GetFileName(t);
        return !string.IsNullOrWhiteSpace(leaf) && leaf is not ("." or "..") && leaf.Length <= 256 ? leaf : null;
    }
    private static List<string> SanitizeFiles(IEnumerable<string>? files) {
        if (files == null) return [];
        List<string> list = []; HashSet<string> seen = new(SC.OrdinalIgnoreCase);
        foreach (var f in files) {
            if (list.Count >= 512) break;
            if (SanitizeFileName(f) is { Length: > 0 } safe && seen.Add(safe)) list.Add(safe);
        }
        return list;
    }
}

public sealed class ProfileHistoryStore {
    public const int HistoryVersion = 1, MaxUncompressedBytes = 96 * 1024 * 1024;
    public const long MaxTotalBytes = 64L * 1024 * 1024, MaxAgeMs = 30L * 24 * 60 * 60 * 1000, MaxSingleFileBytes = 40L * 1024 * 1024;
    private readonly Lock _gate = new(); public string DirectoryPath { get; }
    public ProfileHistoryStore(string rootDirectory) =>
        Directory.CreateDirectory(DirectoryPath = Path.Combine(rootDirectory, "profile-history"));
    private string EntryPath(string id) => Path.Combine(DirectoryPath, $"{FileUtils.Sha256Hex(id)[..32]}.json.gz");
    private static bool IsValidFile(string path) {
        if (!File.Exists(path)) return false; var i = new FileInfo(path);
        if ((DateTimeOffset.UtcNow - i.LastWriteTimeUtc).TotalMilliseconds <= MaxAgeMs && i.Length <= MaxSingleFileBytes) return true;
        FileUtils.TryDelete(path); return false;
    }
    public bool Has(string? profileId) => !string.IsNullOrWhiteSpace(profileId) && WithGate(() => IsValidFile(EntryPath(profileId)));
    public void Remove(string? profileId) { if (!string.IsNullOrWhiteSpace(profileId)) lock (_gate) FileUtils.TryDelete(EntryPath(profileId)); }
    private bool WithGate(Func<bool> fn) { lock (_gate) return fn(); }
    public void Prune() { lock (_gate) PruneLocked(); }

    public void Save(HydratedSubscription previousProfile) {
        if (string.IsNullOrWhiteSpace(previousProfile.Id)) return;
        lock (_gate) {
            var json = JsonSerializer.SerializeToUtf8Bytes(new ProfileHistoryEnvelope {
                Version = HistoryVersion, SavedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Profile = previousProfile
            }, J.Compact.ProfileHistoryEnvelope);
            if (json.Length > MaxUncompressedBytes) return;
            using var ms = new MemoryStream();
            using (var gz = new GZipStream(ms, CompressionLevel.Fastest, true)) gz.Write(json);
            if (ms.Length > MaxSingleFileBytes) return;
            FileUtils.WriteBytesAtomic(EntryPath(previousProfile.Id), ms.GetBuffer().AsSpan(0, (int)ms.Length)); PruneLocked();
        }
    }

    public HydratedSubscription? Load(string? profileId) {
        if (string.IsNullOrWhiteSpace(profileId)) return null;
        lock (_gate) {
            var path = EntryPath(profileId); if (!IsValidFile(path)) return null;
            try {
                using var fs = File.OpenRead(path); using var gz = new GZipStream(fs, CompressionMode.Decompress);
                using var outMs = new MemoryStream(); var buf = ArrayPool<byte>.Shared.Rent(65536);
                try {
                    for (int total = 0, read; (read = gz.Read(buf, 0, 65536)) > 0; outMs.Write(buf, 0, read))
                        if ((total += read) > MaxUncompressedBytes) throw new InvalidDataException("History exceeds limit.");
                } finally { ArrayPool<byte>.Shared.Return(buf); }
                var env = JsonSerializer.Deserialize(outMs.GetBuffer().AsSpan(0, (int)outMs.Length), J.Compact.ProfileHistoryEnvelope);
                if (env?.Profile == null || env.Version != HistoryVersion) return null;
                if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - env.SavedAt <= MaxAgeMs) return env.Profile;
                FileUtils.TryDelete(path); return null;
            } catch { FileUtils.TryDelete(path); return null; }
        }
    }

    private void PruneLocked() {
        if (!Directory.Exists(DirectoryPath)) return;
        var now = DateTimeOffset.UtcNow; List<FileInfo> valid = [];
        foreach (var file in Directory.EnumerateFiles(DirectoryPath)) {
            var info = new FileInfo(file); var isGz = info.Name.EndsWith(".json.gz", StringComparison.OrdinalIgnoreCase);
            var exp = isGz ? (now - info.LastWriteTimeUtc).TotalMilliseconds > MaxAgeMs || info.Length > MaxSingleFileBytes
                : (now - info.LastWriteTimeUtc).TotalHours > 24;
            if (exp) FileUtils.TryDelete(file); else if (isGz) valid.Add(info);
        }
        valid.Sort(static (a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
        long cum = 0; foreach (var info in valid) if ((cum += info.Length) > MaxTotalBytes) FileUtils.TryDelete(info.FullName);
    }
}

public static class Fingerprints {
    [ThreadStatic] private static ArrayBufferWriter<byte>? t_buf;
    public static string NodeFingerprint(ProxyNode node) => HashElement(JsonSerializer.SerializeToElement(node, J.Compact.ProxyNode), "name");
    public static string ConfigFingerprint(HydratedSubscription sub) =>
        HashElement(JsonSerializer.SerializeToElement(sub.ToPayload(false), J.Compact.SubscriptionPayload), null);
    internal static string ConfigPayloadFingerprint(SubscriptionPayload payload) {
        SubscriptionPayload norm = new() {
            Nodes = payload.Nodes ?? [], PolicyGroups = payload.PolicyGroups ?? [], ClashRules = payload.ClashRules ?? [],
            ClashRuleProviders = payload.ClashRuleProviders ?? new(SC.Ordinal),
            ClashProxyProviders = payload.ClashProxyProviders ?? new(SC.Ordinal),
            ClashHosts = payload.ClashHosts ?? new(SC.Ordinal), ClashDns = payload.ClashDns,
            DnsChecked = false, DnsSchemaVersion = 0
        };
        return HashElement(JsonSerializer.SerializeToElement(norm, J.Compact.SubscriptionPayload), null);
    }

    public static ProfileUpdateSummary ComputeUpdateSummary(HydratedSubscription current, HydratedSubscription next) {
        var ph = !string.IsNullOrEmpty(current.ConfigHash) ? current.ConfigHash : ConfigFingerprint(current);
        var ch = !string.IsNullOrEmpty(next.ConfigHash) ? next.ConfigHash : ConfigFingerprint(next);
        HashSet<string> before = new(current.Nodes.Select(static n => n.Name), SC.Ordinal), after = new(next.Nodes.Count, SC.Ordinal);
        var added = 0; foreach (var n in next.Nodes) if (after.Add(n.Name) && !before.Contains(n.Name)) added++;
        return new() { Changed = !string.Equals(ph, ch, StringComparison.Ordinal),
            NodesAfter = next.Nodes.Count, NodesAdded = added, NodesRemoved = before.Count(n => !after.Contains(n)) };
    }
    private static string HashElement(JsonElement el, string? skip) {
        var buf = t_buf ??= new ArrayBufferWriter<byte>(4096); buf.ResetWrittenCount();
        try { WriteToken(buf, el, skip); return Convert.ToHexStringLower(SHA256.HashData(buf.WrittenSpan)); }
        finally { if (buf.Capacity > 1024 * 1024) t_buf = null; }
    }
    private static void WritePrefixed(ArrayBufferWriter<byte> buf, byte pre, int val, byte sfx)
        { var sp = buf.GetSpan(16); sp[0] = pre; Utf8Formatter.TryFormat(val, sp[1..], out var w); sp[1 + w] = sfx; buf.Advance(w + 2); }
    private static void WriteStr(ArrayBufferWriter<byte> buf, string s) {
        var len = Encoding.UTF8.GetByteCount(s); WritePrefixed(buf, (byte)'s', len, (byte)':');
        if (len > 0) { Encoding.UTF8.GetBytes(s, buf.GetSpan(len)); buf.Advance(len); }
    }
    private static void WriteDouble(ArrayBufferWriter<byte> buf, double d) {
        Span<char> ch = stackalloc char[48];
        if (!d.TryFormat(ch, out var n, "G17", CultureInfo.InvariantCulture)) { buf.Write("nnull;"u8); return; }
        var dst = buf.GetSpan(n + 2); dst[0] = (byte)'n';
        for (var i = 0; i < n; i++) dst[1 + i] = (byte)ch[i]; dst[1 + n] = (byte)';'; buf.Advance(n + 2);
    }
    private static void WriteToken(ArrayBufferWriter<byte> buf, JsonElement el, string? skip) {
        switch (el.ValueKind) {
            case JsonValueKind.Null or JsonValueKind.Undefined: buf.Write("null;"u8); break;
            case JsonValueKind.True: buf.Write("b1;"u8); break; case JsonValueKind.False: buf.Write("b0;"u8); break;
            case JsonValueKind.Number:
                if (el.TryGetDouble(out var d) && double.IsFinite(d)) WriteDouble(buf, d); else buf.Write("nnull;"u8); break;
            case JsonValueKind.String: WriteStr(buf, el.GetString() ?? ""); break;
            case JsonValueKind.Array: WritePrefixed(buf, (byte)'a', el.GetArrayLength(), (byte)'[');
                foreach (var x in el.EnumerateArray()) WriteToken(buf, x, null); buf.Write("]"u8); break;
            case JsonValueKind.Object:
                var props = el.EnumerateObject().Where(p => p.Value.ValueKind != JsonValueKind.Undefined &&
                    (skip == null || !string.Equals(p.Name, skip, StringComparison.Ordinal)))
                    .OrderBy(static p => p.Name, SC.Ordinal).ToList();
                WritePrefixed(buf, (byte)'o', props.Count, (byte)'{');
                foreach (var p in props)
                    { WriteStr(buf, p.Name); WriteToken(buf, p.Value, skip != null && p.Name is "rawProxy" or "mihomoProxy" ? skip : null); }
                buf.Write("}"u8); break;
        }
    }
}

public static class BackupManifestVerifier {
    public const int SectionDigestHexLength = 20;
    public const int ManifestTokenLength = 141;
    private const int MaxAutoUpdateMins = 365 * 24 * 60;
    private static readonly SearchValues<char> HexChars = SearchValues.Create("0123456789abcdefABCDEF");
    private static readonly SearchValues<char> PayloadStemChars =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_-");
    private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

    public static bool IsExactHex(ReadOnlySpan<char> span, int length) =>
        span.Length == length && !span.ContainsAnyExcept(HexChars);

    public static bool TryParse(string? token, out BackupManifest? manifest) {
        manifest = null;
        if (string.IsNullOrWhiteSpace(token)) return false;
        var s = token.AsSpan().Trim();
        if (s.Length != ManifestTokenLength || !s.StartsWith("bm1:", StringComparison.Ordinal)) return false;
        if (!s.Slice(4, 2).SequenceEqual("s=") || s[26] != ';'
            || !s.Slice(27, 2).SequenceEqual("p=") || s[49] != ';'
            || !s.Slice(50, 2).SequenceEqual("n=") || s[72] != ';'
            || !s.Slice(73, 2).SequenceEqual("l=") || s[95] != ';'
            || !s.Slice(96, 2).SequenceEqual("r=") || s[118] != ';'
            || !s.Slice(119, 2).SequenceEqual("f="))
            return false;
        ReadOnlySpan<char> secS = s.Slice(6, 20), secP = s.Slice(29, 20), secN = s.Slice(52, 20),
            secL = s.Slice(75, 20), secR = s.Slice(98, 20), secF = s.Slice(121, 20);
        if (!IsExactHex(secS, 20) || !IsExactHex(secP, 20) || !IsExactHex(secN, 20)
            || !IsExactHex(secL, 20) || !IsExactHex(secR, 20) || !IsExactHex(secF, 20))
            return false;
        manifest = new(
            secS.ToString().ToLowerInvariant(), secP.ToString().ToLowerInvariant(),
            secN.ToString().ToLowerInvariant(), secL.ToString().ToLowerInvariant(),
            secR.ToString().ToLowerInvariant(), secF.ToString().ToLowerInvariant());
        return true;
    }

    public static List<string> GetMismatchedSections(
        BackupManifest expected, BackupManifest actual, bool payloadFilesHealthy = true) {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(actual);
        List<string> bad = [];
        if (!EqIc(expected.Settings, actual.Settings)) bad.Add("settings");
        if (!EqIc(expected.Subscriptions, actual.Subscriptions)) bad.Add("subscriptions");
        if (!EqIc(expected.CustomNodes, actual.CustomNodes)) bad.Add("customNodes");
        if (!EqIc(expected.LocalRules, actual.LocalRules)) bad.Add("localRules");
        if (!EqIc(expected.CustomRuleSets, actual.CustomRuleSets)) bad.Add("customRuleSets");
        if (!payloadFilesHealthy || !EqIc(expected.Files, actual.Files)) bad.Add("files");
        return bad;
    }

    public static BackupManifest ComputeExpectedForSnapshot(BackupData snapshot) {
        ArgumentNullException.ThrowIfNull(snapshot);
        var subs = (snapshot.Subscriptions ?? []).Where(static s => s != null).ToList();
        var effectiveActiveSub = snapshot.ActiveSub != null && subs.Any(s => Eq(s.Id, snapshot.ActiveSub))
            ? snapshot.ActiveSub : subs.FirstOrDefault()?.Id;
        var orderedSubs = subs.OrderBy(static s => s.Id ?? "", SC.Ordinal).ToList();

        var secS = HashSettings(snapshot.Settings, snapshot.Selected, null);

        List<(HydratedSubscription Sub, string Hash, int Nodes, int Provs)> subInfos = new(orderedSubs.Count);
        foreach (var sub in orderedSubs) {
            var norm = NormalizeSubscriptionPayload(
                sub.Nodes, sub.PolicyGroups, sub.ClashRules,
                sub.ClashRuleProviders, sub.ClashProxyProviders, sub.ClashHosts, sub.ClashDns);
            subInfos.Add((sub, Fingerprints.ConfigPayloadFingerprint(norm), norm.Nodes.Count, norm.ClashProxyProviders.Count));
        }

        var wp = new CanonicalWriter("p");
        wp.Str(effectiveActiveSub);
        wp.Int32(subInfos.Count);
        foreach (var (sub, hash, nCount, pCount) in subInfos)
            WriteSubscriptionMetadata(wp, sub, hash, nCount, pCount);
        var secP = wp.Finish20();

        var secN = HashCustomNodes(snapshot.CustomNodes, allowDropInvalid: true);
        var secL = HashLocalRules(snapshot.LocalRules);

        var crsList = (snapshot.CustomRuleSets ?? []).Where(static c => c != null).ToList();
        List<(HydratedCustomRuleSet Crs, int Count, string RulesSha)> crsInfos = new(crsList.Count);
        foreach (var crs in crsList) {
            var normRules = (crs.Rules ?? []).Where(static r => !string.IsNullOrWhiteSpace(r)).ToList();
            crsInfos.Add((crs, normRules.Count, HashRuleList(normRules)));
        }
        var wr = new CanonicalWriter("r");
        wr.Int32(crsInfos.Count);
        foreach (var (crs, count, rSha) in crsInfos)
            WriteCustomRuleSetEntry(wr, crs.Id, crs.Name, crs.Url, "clash", crs.Target,
                crs.Enabled, "inline", crs.AutoUpdateMinutes, count, rSha);
        var secR = wr.Finish20();

        var wf = new CanonicalWriter("f");
        wf.Int32(subInfos.Count);
        foreach (var (sub, hash, _, _) in subInfos) {
            wf.Str(sub.Id ?? "");
            wf.Str(hash);
            var hasRaw = !string.IsNullOrEmpty(sub.Raw);
            wf.Bool(hasRaw);
            wf.Str(hasRaw ? FileUtils.Sha256Hex(sub.Raw!) : "");
        }
        var orderedCrs = crsInfos.OrderBy(static c => c.Crs.Id ?? "", SC.Ordinal).ToList();
        wf.Int32(orderedCrs.Count);
        foreach (var (crs, count, rSha) in orderedCrs) {
            wf.Str(crs.Id ?? "");
            wf.Int32(count);
            wf.Str(rSha);
        }
        return new(secS, secP, secN, secL, secR, wf.Finish20());
    }

    public static BackupStoreVerificationSnapshot ComputeFromStore(AppStore store) {
        ArgumentNullException.ThrowIfNull(store);
        AppStoreIndex? idx;
        if (!File.Exists(store.ConfigPath))
            return new(null, false, false, "config.json is missing.");
        try {
            using var fs = new FileStream(store.ConfigPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            idx = JsonSerializer.Deserialize(fs, J.Default.AppStoreIndex);
        } catch (Exception ex) {
            return new(null, false, false, $"config.json read error: {ex.Message}");
        }
        if (idx == null)
            return new(null, false, false, "config.json is null or empty.");

        var subs = (idx.Subscriptions ?? []).Where(static s => s != null).ToList();
        var customNodes = (idx.CustomNodes ?? []).Where(static n => n != null).ToList();
        var localRules = (idx.LocalRules ?? []).Where(static r => r != null).ToList();
        var crsList = (idx.CustomRuleSets ?? []).Where(static c => c != null).ToList();

        var secS = HashSettings(idx.Settings, idx.Selected, idx.ManagedNodeOverride);

        var orderedSubs = subs.OrderBy(static s => s.Id ?? "", SC.Ordinal).ToList();
        var wp = new CanonicalWriter("p");
        wp.Str(idx.ActiveSub);
        wp.Int32(orderedSubs.Count);
        foreach (var sub in orderedSubs)
            WriteSubscriptionMetadata(wp, sub, (sub.ConfigHash ?? "").Trim().ToLowerInvariant(), sub.NodeCount, sub.ProviderCount);
        var secP = wp.Finish20();

        var secN = HashCustomNodes(customNodes, allowDropInvalid: false);
        var secL = HashLocalRules(localRules);

        var filesHealthy = true;
        string? filesFailDetail = null;
        void MarkUnhealthy(string detail) { filesHealthy = false; filesFailDetail ??= detail; }

        var wf = new CanonicalWriter("f");
        wf.Int32(orderedSubs.Count);
        foreach (var sub in orderedSubs) {
            var sid = sub.Id ?? "";
            if (!TryReadStrictSubscriptionPayload(store.ProfilesDirectory, sub.DataFile, out var payload, out var dataErr)) {
                MarkUnhealthy($"subscription '{sid}' DataFile: {dataErr}");
                wf.Str(sid); wf.Str($"__bad_data__:{dataErr}"); wf.Bool(false); wf.Str("");
                continue;
            }
            var norm = NormalizeSubscriptionPayload(
                payload!.Nodes, payload.PolicyGroups, payload.ClashRules,
                payload.ClashRuleProviders, payload.ClashProxyProviders, payload.ClashHosts, payload.ClashDns);
            var diskHash = Fingerprints.ConfigPayloadFingerprint(norm);
            var metaOk = norm.Nodes.Count == sub.NodeCount
                && norm.ClashProxyProviders.Count == sub.ProviderCount
                && EqIc(diskHash, (sub.ConfigHash ?? "").Trim());
            if (!metaOk) {
                MarkUnhealthy($"subscription '{sid}' DataFile disagrees with index metadata.");
                wf.Str(sid); wf.Str($"__meta_mismatch__:{diskHash}"); wf.Bool(false); wf.Str("");
                continue;
            }
            var hasRaw = false;
            var rawSha = "";
            if (sub.RawFile != null) {
                if (!TryReadStrictRawFile(store.ProfilesDirectory, sub.RawFile, out rawSha, out var rawErr)) {
                    MarkUnhealthy($"subscription '{sid}' RawFile: {rawErr}");
                    wf.Str(sid); wf.Str(diskHash); wf.Bool(false); wf.Str($"__bad_raw__:{rawErr}");
                    continue;
                }
                hasRaw = true;
            }
            wf.Str(sid); wf.Str(diskHash); wf.Bool(hasRaw); wf.Str(rawSha);
        }

        Dictionary<string, (bool Ok, int Count, string RulesSha, string? Err)> crsDisk = new(crsList.Count, SC.Ordinal);
        var wr = new CanonicalWriter("r");
        wr.Int32(crsList.Count);
        foreach (var crs in crsList) {
            var cid = crs.Id ?? "";
            if (!TryReadStrictCrsPayload(store.RemoteRulesDirectory, crs.PayloadFile, out var cPayload, out var crsErr)) {
                MarkUnhealthy($"customRuleSet '{cid}' PayloadFile: {crsErr}");
                crsDisk[cid] = (false, 0, $"__bad_crs__:{crsErr}", crsErr);
                WriteCustomRuleSetEntry(wr, cid, crs.Name, crs.Url, crs.Format, crs.Target,
                    crs.Enabled, crs.Kind, crs.AutoUpdateMinutes, crs.Count, $"__bad_crs__:{crsErr}");
                continue;
            }
            var rules = (cPayload!.Rules ?? []).Where(static r => !string.IsNullOrWhiteSpace(r)).ToList();
            var rSha = HashRuleList(rules);
            if (rules.Count != crs.Count) {
                MarkUnhealthy($"customRuleSet '{cid}' PayloadFile rule count {rules.Count} != index {crs.Count}.");
                crsDisk[cid] = (false, rules.Count, $"__crs_count_mismatch__:{rSha}", "count mismatch");
            } else {
                crsDisk[cid] = (true, rules.Count, rSha, null);
            }
            WriteCustomRuleSetEntry(wr, cid, crs.Name, crs.Url, crs.Format, crs.Target,
                crs.Enabled, crs.Kind, crs.AutoUpdateMinutes, crs.Count, rSha);
        }
        var secR = wr.Finish20();

        var orderedCrs = crsList.OrderBy(static c => c.Id ?? "", SC.Ordinal).ToList();
        wf.Int32(orderedCrs.Count);
        foreach (var crs in orderedCrs) {
            var cid = crs.Id ?? "";
            var info = crsDisk[cid];
            wf.Str(cid);
            wf.Int32(info.Count);
            wf.Str(info.RulesSha);
        }
        if (!filesHealthy) {
            wf.Str("__files_unhealthy__");
            wf.Str(filesFailDetail ?? "unhealthy");
        }
        var manifest = new BackupManifest(secS, secP, secN, secL, secR, wf.Finish20());
        var isTrulyEmpty = filesHealthy && subs.Count == 0 && customNodes.Count == 0
            && localRules.Count == 0 && crsList.Count == 0;
        return new(manifest, isTrulyEmpty, filesHealthy, filesFailDetail);
    }

    private static bool IsValidPayloadFileName(string? name, string expectedExt) {
        var dot = name?.LastIndexOf('.') ?? -1;
        if (dot is < 1 or > 180) return false;
        return name!.AsSpan(dot + 1).Equals(expectedExt, StringComparison.Ordinal)
            && !name.AsSpan(0, dot).ContainsAnyExcept(PayloadStemChars);
    }

    private static bool TryReadStrictSubscriptionPayload(
        string dir, string? fileName, out SubscriptionPayload? payload, out string? error) {
        payload = null; error = null;
        if (!IsValidPayloadFileName(fileName, "json")) { error = "invalid or missing DataFile name"; return false; }
        var path = Path.Combine(dir, fileName!);
        if (!File.Exists(path)) { error = "DataFile missing on disk"; return false; }
        try {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            payload = JsonSerializer.Deserialize(fs, J.Default.SubscriptionPayload);
            if (payload == null) { error = "DataFile deserialized to null"; return false; }
            return true;
        } catch (Exception ex) { error = ex.Message; return false; }
    }

    private static bool TryReadStrictRawFile(string dir, string? fileName, out string sha256, out string? error) {
        sha256 = ""; error = null;
        if (!IsValidPayloadFileName(fileName, "raw")) { error = "invalid RawFile name"; return false; }
        var path = Path.Combine(dir, fileName!);
        if (!File.Exists(path)) { error = "RawFile missing on disk"; return false; }
        try {
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length == 0) { error = "RawFile is empty"; return false; }
            _ = StrictUtf8.GetString(bytes);
            sha256 = FileUtils.Sha256Hex(bytes);
            return true;
        } catch (Exception ex) { error = ex.Message; return false; }
    }

    private static bool TryReadStrictCrsPayload(
        string dir, string? fileName, out CustomRuleSetPayload? payload, out string? error) {
        payload = null; error = null;
        if (!IsValidPayloadFileName(fileName, "json")) { error = "invalid or missing PayloadFile name"; return false; }
        var path = Path.Combine(dir, fileName!);
        if (!File.Exists(path)) { error = "PayloadFile missing on disk"; return false; }
        try {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            payload = JsonSerializer.Deserialize(fs, J.Default.CustomRuleSetPayload);
            if (payload == null) { error = "PayloadFile deserialized to null"; return false; }
            return true;
        } catch (Exception ex) { error = ex.Message; return false; }
    }

    private static SubscriptionPayload NormalizeSubscriptionPayload(
        List<ProxyNode>? nodes, List<PolicyGroup>? groups, List<string>? rules,
        Dictionary<string, RuleProviderDef>? ruleProvs, Dictionary<string, Dictionary<string, JsonElement>>? proxyProvs,
        Dictionary<string, List<string>>? hosts, ProfileDnsConfig? dns) {
        Dictionary<string, List<string>> cleanHosts = new(SC.Ordinal);
        if (hosts != null)
            foreach (var (k, v) in hosts)
                if (!string.IsNullOrWhiteSpace(k) && v?.Where(static x => !string.IsNullOrWhiteSpace(x))
                    .Select(static x => x.Trim()).ToList() is { Count: > 0 } c)
                    cleanHosts[k.Trim()] = c;
        return new() {
            Nodes = [.. (nodes ?? []).OfType<ProxyNode>()],
            PolicyGroups = [.. (groups ?? []).OfType<PolicyGroup>()],
            ClashRules = [.. (rules ?? []).Where(static r => !string.IsNullOrWhiteSpace(r))],
            ClashRuleProviders = ModelCloneHelpers.CloneDict(ruleProvs, static v => v),
            ClashProxyProviders = ProxyProviderValidator.NormalizeProxyProviders(proxyProvs),
            ClashHosts = cleanHosts,
            ClashDns = dns,
            DnsChecked = false,
            DnsSchemaVersion = 0
        };
    }

    private static string HashSettings(AppSettings? rawSettings, string? selectedNode, ManagedNodeOverride? nodeOverride) {
        var s = (rawSettings ?? new AppSettings()).Clone();
        AppStore.RepairSettings(s);
        var w = new CanonicalWriter("s");
        w.Int32(s.MixedPort); w.Int32(s.ClashApiPort); w.Bool(s.EnableTun);
        w.Bool(s.TunStrictRoute); w.Bool(s.TunAutoRoute); w.Bool(s.TunAutoDetectInterface);
        w.Bool(s.TunDnsHijack); w.Str(s.TunDnsMode); w.Bool(s.TunBypassLan);
        w.Str(s.TunStack); w.Int32(s.TunMtu);
        w.StrList(s.TunBypassCidrs); w.StrList(s.TunBypassProcesses); w.StrList(s.TunBypassDomains);
        w.Str(s.LogLevel); w.Bool(s.AutoSetSystemProxy); w.Bool(s.AutoLaunch); w.Bool(s.SilentStart);
        w.Bool(s.Notifications); w.Bool(s.EnableIpv6); w.Bool(s.BlockQuic);
        w.Bool(s.UseProfileDns); w.Bool(s.EnableDnsOverride);
        w.Str(s.DnsRemote); w.Str(s.DnsLocal); w.Str(s.DnsStrategy);
        w.Str(s.Language); w.Str(s.Theme); w.Str(s.ClashMode);
        w.Bool(s.UseBuiltinRules); w.Str(s.TestUrl); w.Str(s.SmartMode);
        w.StrList(s.SmartRegions); w.StrDict(s.RuleOverrides); w.StrDict(s.RuleGroupSelections);
        w.Str(selectedNode);
        if (nodeOverride != null && (HasText(nodeOverride.Name) || HasText(nodeOverride.ProfileId))) {
            w.Bool(true);
            w.Str(nodeOverride.Name?.Trim() ?? "");
            w.Str(nodeOverride.ProfileId?.Trim() ?? "");
            w.Str(HasText(nodeOverride.Group) ? nodeOverride.Group.Trim() : AppConstants.SmartGroup);
        } else w.Bool(false);
        return w.Finish20();
    }

    private static void WriteSubscriptionMetadata(
        CanonicalWriter w, SubscriptionMetadata sub, string configHash, int nodeCount, int providerCount) {
        w.Str(sub.Id ?? ""); w.Str(sub.Name ?? ""); w.Str(sub.Url ?? "");
        w.Int32(sub.AutoUpdateMinutes); w.Bool(sub.UpdateViaProxy); w.Str(sub.Format ?? "");
        w.Str(configHash); w.Int32(nodeCount); w.Int32(providerCount);
        var fb = AppStore.SanitizeFallbackNodes(sub.FallbackNodes);
        w.Int32(fb?.Count ?? 0);
        if (fb != null) foreach (var f in fb) { w.Str(f.Name); w.Str(f.Fingerprint); }
        if (sub.UserInfo is { } u) {
            w.Bool(true); w.NullableInt64(u.Upload); w.NullableInt64(u.Download);
            w.NullableInt64(u.Total); w.NullableInt64(u.Expire);
        } else w.Bool(false);
    }

    private static string HashCustomNodes(IEnumerable<CustomNodeRecord>? rawNodes, bool allowDropInvalid) {
        var w = new CanonicalWriter("n");
        if (allowDropInvalid) {
            var norm = AppStore.SanitizeCustomNodes(rawNodes);
            w.Int32(norm.Count);
            foreach (var c in norm) {
                w.Str(c.Id); w.Bool(c.Enabled); w.Str(c.Node.Name); w.Str(Fingerprints.NodeFingerprint(c.Node));
            }
            return w.Finish20();
        }
        var items = (rawNodes ?? []).Where(static c => c != null).ToList();
        w.Int32(items.Count);
        foreach (var item in items) {
            try {
                var c = AppStore.ValidateAndNormalizeCustomNode(item);
                w.Str(c.Id); w.Bool(c.Enabled); w.Str(c.Node.Name); w.Str(Fingerprints.NodeFingerprint(c.Node));
            } catch {
                w.Str("__invalid_custom_node__"); w.Str(item.Id); w.Bool(item.Enabled); w.Str(item.Node?.Name);
            }
        }
        return w.Finish20();
    }

    private static string HashLocalRules(IEnumerable<LocalRuleRecord>? rawRules) {
        var items = (rawRules ?? []).Where(static r => r != null).ToList();
        var w = new CanonicalWriter("l");
        w.Int32(items.Count);
        foreach (var item in items) {
            try {
                var r = LocalRulesEngine.ValidateAndNormalize(item);
                w.Str(r.Id); w.Str(r.Name); w.Str(r.Mode); w.Str(r.MatchType); w.Str(r.Target);
                w.Bool(r.Enabled); w.StrList(r.Values); w.StrList(r.Rules);
            } catch {
                w.Str("__invalid_local_rule__"); w.Str(item.Id); w.Str(item.Name); w.Str(item.Mode);
                w.Str(item.MatchType); w.Str(item.Target); w.Bool(item.Enabled);
                w.StrList(item.Values ?? []); w.StrList(item.Rules ?? []);
            }
        }
        return w.Finish20();
    }

    private static void WriteCustomRuleSetEntry(
        CanonicalWriter w, string? id, string? name, string? url, string? format, string? target,
        bool enabled, string? kind, int autoUpdateMinutes, int count, string rulesSha) {
        w.Str(id ?? ""); w.Str(name ?? ""); w.Str(url ?? ""); w.Str(format ?? "");
        w.Str(LocalRulesEngine.NormalizeTarget(target)); w.Bool(enabled); w.Str(kind ?? "");
        w.Int32(Math.Clamp(autoUpdateMinutes, 0, MaxAutoUpdateMins)); w.Int32(count); w.Str(rulesSha);
    }

    private static string HashRuleList(IReadOnlyList<string> rules) {
        var w = new CanonicalWriter("rules");
        w.StrList(rules);
        return w.Finish64();
    }

    private sealed class CanonicalWriter {
        private readonly ArrayBufferWriter<byte> _buf = new(512);
        public CanonicalWriter(string tag) { Str(BackupManifest.FormatVersion); Str(tag); }
        public void Bool(bool v) => _buf.Write(v ? "B1;"u8 : "B0;"u8);
        public void Int32(int v) {
            var sp = _buf.GetSpan(16); sp[0] = (byte)'I';
            Utf8Formatter.TryFormat(v, sp[1..], out var w); sp[1 + w] = (byte)';'; _buf.Advance(w + 2);
        }
        public void Int64(long v) {
            var sp = _buf.GetSpan(24); sp[0] = (byte)'L';
            Utf8Formatter.TryFormat(v, sp[1..], out var w); sp[1 + w] = (byte)';'; _buf.Advance(w + 2);
        }
        public void NullableInt64(long? v) { if (v.HasValue) Int64(v.Value); else _buf.Write("N;"u8); }
        public void Str(string? s) {
            if (s == null) { _buf.Write("N;"u8); return; }
            var len = Encoding.UTF8.GetByteCount(s);
            var sp = _buf.GetSpan(16); sp[0] = (byte)'S';
            Utf8Formatter.TryFormat(len, sp[1..], out var w); sp[1 + w] = (byte)':'; _buf.Advance(w + 2);
            if (len > 0) { Encoding.UTF8.GetBytes(s, _buf.GetSpan(len)); _buf.Advance(len); }
            _buf.Write(";"u8);
        }
        public void StrList(IReadOnlyList<string>? list) {
            if (list == null) { _buf.Write("AN;"u8); return; }
            Int32(list.Count);
            foreach (var item in list) Str(item);
        }
        public void StrDict(IReadOnlyDictionary<string, string>? dict) {
            if (dict == null) { _buf.Write("MN;"u8); return; }
            var keys = dict.Keys.OrderBy(static k => k, SC.Ordinal).ToList();
            Int32(keys.Count);
            foreach (var k in keys) { Str(k); Str(dict[k]); }
        }
        public string Finish64() => Convert.ToHexStringLower(SHA256.HashData(_buf.WrittenSpan));
        public string Finish20() => Finish64()[..SectionDigestHexLength];
    }
}
