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

public sealed class BackupRestoreServiceHooks {
    public Func<bool> IsEnglish { get; init; } = static () => true;
    public Func<bool>? IsCoreProcessRunning { get; init; }
    public Func<bool>? HasEffectiveActiveProfile { get; init; }
    public Action? CancelSubscriptionRefreshes { get; init; }
    public Action? CancelCrsRefreshes { get; init; }
    public Func<CancellationToken, bool?, Task> StartCoreUnlockedAsync { get; init; } = static (_, _) => Task.CompletedTask;
    public Action? ResetCachesAfterRestore { get; init; }
    public Action<string>? SetSmartMode { get; init; }
    public Action? MarkSavedPendingStartIfStopped { get; init; }
    public Action? RefreshRecoverySummarySnapshot { get; init; }
    public Action? RaiseStateChanged { get; init; }
    public Action<string>? Log { get; init; }
    public Func<string, string?, long>? BeginTxLog { get; init; }
    public Action<long, string, OperationResultStatus, long, string?>? EndTxLog { get; init; }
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

    private bool IsEn => _hooks.IsEnglish();
    private string Msg(string en, string zh) => IsEn ? en : zh;
    private bool IsCoreProcessRunning => _hooks.IsCoreProcessRunning?.Invoke() ?? _runtime.IsCoreRunning;
    private bool HasEffectiveActiveProfile =>
        _hooks.HasEffectiveActiveProfile?.Invoke() ?? (_store.ActiveSubId != null || _store.HasEnabledCustomNodes());
    private void Log(string msg) => _hooks.Log?.Invoke(msg);
    private void MarkSavedPendingStartIfStopped() => _hooks.MarkSavedPendingStartIfStopped?.Invoke();
    private void RefreshRecoverySummarySnapshot() => _hooks.RefreshRecoverySummarySnapshot?.Invoke();
    private void RaiseStateChanged() => _hooks.RaiseStateChanged?.Invoke();
    private long BeginTxLog(string op, string? resourceId = null) => _hooks.BeginTxLog?.Invoke(op, resourceId) ?? 0;
    private void EndTxLog(long txId, string op, OperationResultStatus status, long elapsedMs, string? detail = null) =>
        _hooks.EndTxLog?.Invoke(txId, op, status, elapsedMs, detail);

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
            var expectedTargetSub = expectedTargetActive != null
                ? prepared.Document.Data.Subscriptions.FirstOrDefault(s => s?.Id == expectedTargetActive) : null;
            var expectedTargetHash = expectedTargetSub != null ? Fingerprints.ConfigFingerprint(expectedTargetSub) : "empty-store";
            var prevHash = prevActive != null ? _store.GetSubscriptionMetadata(prevActive)?.ConfigHash : null;
            var protectedFiles = _store.GetReferencedPayloadFiles();
            var jRec = _transactions.Begin("RestoreBackup", expectedTargetActive, prevActive, expectedTargetActive,
                "ApplyingExternal", protectedFiles: protectedFiles, previousRevision: prevHash, targetRevision: expectedTargetHash,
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
