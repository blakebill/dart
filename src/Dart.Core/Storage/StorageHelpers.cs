using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Serialization;
using static Dart.Core.Models.Rt;
using J = Dart.Core.Serialization.DartJsonContext;
using SC = System.StringComparer;

namespace Dart.Core.Storage;

public static class FileUtils {
    private const StringComparison Ord = StringComparison.Ordinal;
    private const StringComparison Ci = StringComparison.OrdinalIgnoreCase;
    private static readonly SearchValues<char> HexChars = SearchValues.Create("0123456789abcdefABCDEF");
    private delegate void AtomicWriter<in T>(FileStream fs, T state) where T : allows ref struct;

    public static string UniqueSibling(string filePath, string suffix = "tmp") =>
        $"{filePath}.{suffix}-{Environment.ProcessId}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4))}";

    public static void CopyFileAtomic(string sourcePath, string targetPath, string suffix = "bak") {
        var tmp = UniqueSibling(targetPath, suffix);
        try { File.Copy(sourcePath, tmp, true); ReplaceFile(tmp, targetPath); } finally { TryDelete(tmp); }
    }

    public static bool IsPathUnderDirectory(string candidatePath, string parentDir) {
        if (Blank(candidatePath) || Blank(parentDir)) return false;
        try {
            var cand = Path.GetFullPath(candidatePath);
            var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parentDir));
            var prefix = parent.EndsWith(Path.DirectorySeparatorChar) ? parent : parent + Path.DirectorySeparatorChar;
            return cand.StartsWith(prefix, Ci);
        } catch { return false; }
    }

    public static bool IsExactHex(ReadOnlySpan<char> value, int expectedLength) =>
        value.Length == expectedLength && !value.ContainsAnyExcept(HexChars);

    public static void ReplaceFile(string sourcePath, string targetPath) {
        if (Path.GetDirectoryName(targetPath) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
        for (int attempt = 1, delay = 30; ; attempt++, delay *= 2) {
            try {
                File.Move(sourcePath, targetPath, overwrite: true);
                return;
            } catch (Exception ex) when (attempt < 5 && ex is IOException or UnauthorizedAccessException) {
                Thread.Sleep(delay);
            }
        }
    }

    public static Task ReplaceFileAsync(string sourcePath, string targetPath, CancellationToken ct = default) =>
        ReplaceFileCoreAsync(sourcePath, targetPath, static (src, dst) => File.Move(src, dst, overwrite: true), ct);

    internal static async Task ReplaceFileCoreAsync(
        string sourcePath, string targetPath, Action<string, string> moveAction, CancellationToken ct = default) {
        if (Path.GetDirectoryName(targetPath) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
        for (int attempt = 1, delay = 30; ; attempt++, delay *= 2) {
            ct.ThrowIfCancellationRequested();
            try {
                moveAction(sourcePath, targetPath);
                return;
            } catch (Exception ex) when (attempt < 5 && ex is IOException or UnauthorizedAccessException) {
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }
    }

    public static void WriteTextAtomic(string targetPath, string content, bool flushToDisk = true) =>
        WriteAtomicCore(targetPath, 65536, content, static (fs, text) => WriteUtf8Streamed(fs, text), flushToDisk);

    public static void WriteStreamAtomic(string targetPath, Action<Stream> writeAction, bool flushToDisk = true) =>
        WriteAtomicCore(targetPath, 65536, writeAction, static (fs, w) => w(fs), flushToDisk);

    public static void WriteBytesAtomic(string targetPath, ReadOnlySpan<byte> data, bool flushToDisk = true) =>
        WriteAtomicCore(targetPath, 4096, data, static (fs, b) => fs.Write(b), flushToDisk);

    public static Task WriteTextAtomicAsync(
        string targetPath, string content, bool flushToDisk = true, CancellationToken ct = default) =>
        WriteAtomicCoreAsync(targetPath, 65536, content, static (fs, text, token) => WriteUtf8StreamedAsync(fs, text, token), flushToDisk, ct);

    public static Task WriteStreamAtomicAsync(
        string targetPath, Func<Stream, CancellationToken, Task> writeAction, bool flushToDisk = true, CancellationToken ct = default) =>
        WriteAtomicCoreAsync(targetPath, 65536, writeAction, static (fs, w, token) => w(fs, token), flushToDisk, ct);

    public static Task WriteBytesAtomicAsync(
        string targetPath, ReadOnlyMemory<byte> data, bool flushToDisk = true, CancellationToken ct = default) =>
        WriteAtomicCoreAsync(targetPath, 4096, data, static (fs, b, token) => fs.WriteAsync(b, token).AsTask(), flushToDisk, ct);

    private static void WriteUtf8Streamed(Stream stream, string content) {
        if (content.Length == 0) return;
        var buf = ArrayPool<byte>.Shared.Rent(65536);
        try {
            var encoder = Utf8NoBom.GetEncoder();
            var chars = content.AsSpan();
            while (!chars.IsEmpty) {
                encoder.Convert(chars, buf, flush: false, out var charsUsed, out var bytesUsed, out _);
                if (bytesUsed > 0) stream.Write(buf, 0, bytesUsed);
                chars = chars[charsUsed..];
            }
            encoder.Convert(ReadOnlySpan<char>.Empty, buf, flush: true, out _, out var finalBytes, out _);
            if (finalBytes > 0) stream.Write(buf, 0, finalBytes);
        } finally {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    private static async Task WriteUtf8StreamedAsync(Stream stream, string content, CancellationToken ct) {
        if (content.Length == 0) return;
        var buf = ArrayPool<byte>.Shared.Rent(65536);
        try {
            var encoder = Utf8NoBom.GetEncoder();
            var offset = 0;
            while (offset < content.Length) {
                encoder.Convert(content.AsSpan(offset), buf, flush: false, out var charsUsed, out var bytesUsed, out _);
                offset += charsUsed;
                if (bytesUsed > 0) await stream.WriteAsync(buf.AsMemory(0, bytesUsed), ct).ConfigureAwait(false);
            }
            encoder.Convert(ReadOnlySpan<char>.Empty, buf, flush: true, out _, out var finalBytes, out _);
            if (finalBytes > 0) await stream.WriteAsync(buf.AsMemory(0, finalBytes), ct).ConfigureAwait(false);
        } finally {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    private static void WriteAtomicCore<T>(string path, int buf, T state, AtomicWriter<T> write, bool flushToDisk) where T : allows ref struct {
        if (Path.GetDirectoryName(path) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
        var temp = UniqueSibling(path);
        try {
            using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, buf)) {
                write(fs, state);
                fs.Flush(flushToDisk);
            }
            ReplaceFile(temp, path);
        } finally {
            TryDelete(temp);
        }
    }

    private static async Task WriteAtomicCoreAsync<T>(
        string path, int buf, T state, Func<FileStream, T, CancellationToken, Task> writeAsync,
        bool flushToDisk, CancellationToken ct) {
        ct.ThrowIfCancellationRequested();
        if (Path.GetDirectoryName(path) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
        var temp = UniqueSibling(path);
        try {
            await using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, buf, FileOptions.Asynchronous)) {
                await writeAsync(fs, state, ct).ConfigureAwait(false);
                await fs.FlushAsync(ct).ConfigureAwait(false);
                if (flushToDisk) fs.Flush(true);
            }
            await ReplaceFileAsync(temp, path, ct).ConfigureAwait(false);
        } finally {
            TryDelete(temp);
        }
    }

    public static bool HasReparsePointInPath(string path, string? stopAtRoot = null) {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try {
            static string Norm(string p) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p));
            var cur = Norm(path);
            var stop = string.IsNullOrWhiteSpace(stopAtRoot) ? null : Norm(stopAtRoot);
            while (!string.IsNullOrEmpty(cur)) {
                if ((File.Exists(cur) || Directory.Exists(cur))
                    && (File.GetAttributes(cur) & FileAttributes.ReparsePoint) != 0)
                    return true;
                if ((stop != null && string.Equals(cur, stop, Ci))
                    || Path.GetDirectoryName(cur) is not { Length: > 0 } p)
                    break;
                var parent = Path.TrimEndingDirectorySeparator(p);
                if (string.Equals(parent, cur, Ci)) break;
                cur = parent;
            }
            return false;
        } catch {
            return true;
        }
    }

    public static void TryDelete(string? path) {
        if (string.IsNullOrEmpty(path)) return;
        try {
            if (File.Exists(path)) File.Delete(path);
        } catch { }
    }

    public static string Sha256Hex(string input) => Sha256Hex(Utf8NoBom.GetBytes(input));
    public static string Sha256Hex(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    public static string Sha256File(string filePath) {
        using var fs = File.OpenRead(filePath);
        return Convert.ToHexStringLower(SHA256.HashData(fs));
    }

    public static string? NormalizeSha256(string? raw) {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.AsSpan().Trim();
        if (s.StartsWith("sha256:", Ci)) s = s[7..].Trim();
        return s.Length == 64 && !s.ContainsAnyExcept(HexChars) ? s.ToString().ToLowerInvariant() : null;
    }

    public static async Task VerifyFileSha256Async(string filePath, string expectedHex, string label, CancellationToken ct = default) {
        var exp = NormalizeSha256(expectedHex)
            ?? throw new InvalidOperationException($"Missing valid SHA-256 digest for {label}.");
        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
        var actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false));
        if (!string.Equals(actual, exp, Ci))
            throw new InvalidOperationException($"SHA-256 mismatch for {label}: expected {exp}, got {actual}.");
    }

    public static bool IsValidPeExecutable(string filePath, long minBytes = 1024 * 1024) {
        try {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length < minBytes) return false;
            using var fs = File.OpenRead(filePath);
            Span<byte> h = stackalloc byte[64];
            Span<byte> sig = stackalloc byte[4];
            if (fs.ReadAtLeast(h, 64, false) < 64 || h[0] != 'M' || h[1] != 'Z') return false;
            var peOff = BinaryPrimitives.ReadInt32LittleEndian(h[0x3C..0x40]);
            if (peOff < 64 || peOff > info.Length - 4) return false;
            fs.Position = peOff;
            return fs.ReadAtLeast(sig, 4, false) == 4 && sig.SequenceEqual("PE\0\0"u8);
        } catch {
            return false;
        }
    }

    public static bool IsValidFletchGeoFile(string filePath) => TryReadFletchGeoHeader(filePath, out _, out _, out _);

    public static bool TryReadFletchGeoHeader(string filePath, out int geositeCount, out int geoipCount, out long buildUnixSec) =>
        TryReadFletchGeoHeader(filePath, out geositeCount, out geoipCount, out buildUnixSec, out _);

    public static bool TryReadFletchGeoHeader(
        string filePath, out int geositeCount, out int geoipCount, out long buildUnixSec, out bool hasAsn) {
        geositeCount = 0;
        geoipCount = 0;
        buildUnixSec = 0;
        hasAsn = false;
        try {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length < 64) return false;
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> h = stackalloc byte[64];
            if (fs.ReadAtLeast(h, 64, false) < 64 || !h[..3].SequenceEqual("FGD"u8) || h[3] is not (0x01 or 0x02))
                return false;
            var flags = BinaryPrimitives.ReadUInt32LittleEndian(h[4..]);
            var gs = BinaryPrimitives.ReadUInt32LittleEndian(h[8..]);
            var gi = BinaryPrimitives.ReadUInt32LittleEndian(h[12..]);
            var gsOff = BinaryPrimitives.ReadUInt64LittleEndian(h[16..]);
            var giOff = BinaryPrimitives.ReadUInt64LittleEndian(h[24..]);
            var decl = BinaryPrimitives.ReadUInt64LittleEndian(h[32..]);
            var ts = BinaryPrimitives.ReadUInt64LittleEndian(h[40..]);
            var asnOff = BinaryPrimitives.ReadUInt64LittleEndian(h[52..]);
            var asnLen = BinaryPrimitives.ReadUInt32LittleEndian(h[60..]);
            if (decl != (ulong)info.Length
                || gsOff > decl || (ulong)gs * 32UL > decl - gsOff
                || giOff > decl || (ulong)gi * 32UL > decl - giOff)
                return false;
            geositeCount = (int)Math.Min(gs, int.MaxValue);
            geoipCount = (int)Math.Min(gi, int.MaxValue);
            buildUnixSec = (long)Math.Min(ts, (ulong)long.MaxValue);
            hasAsn = h[3] >= 0x02 && (flags & 1U) != 0 && asnOff >= 64UL && asnLen >= 32U && asnOff <= decl && asnLen <= decl - asnOff;
            return true;
        } catch {
            return false;
        }
    }

    public static bool TryNormalizeSafeOpenTarget(string? pathOrUrl, out string safeTarget) {
        safeTarget = "";
        if (string.IsNullOrWhiteSpace(pathOrUrl)) return false;
        var t = pathOrUrl.Trim();
        if (t.StartsWith("file:", Ci) || t.StartsWith(@"\\", Ord) || t.StartsWith("//", Ord)) return false;
        if (Path.IsPathFullyQualified(t) && Directory.Exists(t)) {
            safeTarget = Path.GetFullPath(t);
            return true;
        }
        if (!Uri.TryCreate(t, UriKind.Absolute, out var u) || u.Scheme is not ("https" or "http")) return false;
        safeTarget = u.AbsoluteUri;
        return true;
    }

    public static string ResolveAppDataDirectory(string? customDir = null) {
        var dir = !string.IsNullOrWhiteSpace(customDir)
            ? Path.GetFullPath(customDir)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Dart");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string ResolveInstallRoot(string? baseDirectory) {
        var rawBase = string.IsNullOrWhiteSpace(baseDirectory)
            ? AppContext.BaseDirectory
            : baseDirectory.Trim().Trim('"');
        var appBase = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawBase));
        if (Path.GetDirectoryName(appBase) is { Length: > 0 } parentDir
            && File.Exists(Path.Combine(parentDir, "Update.exe")))
            return Path.TrimEndingDirectorySeparator(parentDir);
        return appBase;
    }

    public static bool IsPathInsideInstallRoot(string? candidatePath, string? baseDirectory = null) {
        if (string.IsNullOrWhiteSpace(candidatePath)) return false;
        var trimmed = candidatePath.Trim().Trim('"');
        if (trimmed.Length == 0 || trimmed.Contains("://", Ord) || trimmed.StartsWith("mailto:", Ci)) return false;
        try {
            var installRoot = ResolveInstallRoot(baseDirectory);
            var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
            var rootPrefix = installRoot.EndsWith(Path.DirectorySeparatorChar)
                ? installRoot
                : installRoot + Path.DirectorySeparatorChar;
            return string.Equals(normalized, installRoot, Ci)
                || normalized.StartsWith(rootPrefix, Ci);
        } catch {
            return false;
        }
    }

    public static string ResolveSafeExternalWorkingDirectory(string? targetPathOrUrl = null, string? baseDirectory = null) {
        if (!string.IsNullOrWhiteSpace(targetPathOrUrl)) {
            var trimmed = targetPathOrUrl.Trim().Trim('"');
            var isUri = trimmed.StartsWith("http://", Ci)
                || trimmed.StartsWith("https://", Ci)
                || trimmed.StartsWith("mailto:", Ci);
            if (trimmed.Length > 0 && !isUri && Path.IsPathFullyQualified(trimmed)) {
                try {
                    var full = Path.GetFullPath(trimmed);
                    var dir = Directory.Exists(full) ? full : Path.GetDirectoryName(full);
                    if (!string.IsNullOrEmpty(dir)
                        && Directory.Exists(dir)
                        && !IsPathInsideInstallRoot(dir, baseDirectory))
                        return Path.TrimEndingDirectorySeparator(dir);
                } catch { }
            }
        }
        var sysDir = Environment.SystemDirectory;
        if (!string.IsNullOrEmpty(sysDir)
            && Directory.Exists(sysDir)
            && !IsPathInsideInstallRoot(sysDir, baseDirectory))
            return Path.TrimEndingDirectorySeparator(sysDir);
        return Path.TrimEndingDirectorySeparator(Path.GetTempPath());
    }

    public static void UnpinProcessWorkingDirectoryFromInstallRoot(string? baseDirectory = null) {
        try {
            if (IsPathInsideInstallRoot(Environment.CurrentDirectory, baseDirectory))
                Environment.CurrentDirectory = ResolveSafeExternalWorkingDirectory(null, baseDirectory);
        } catch { }
    }
}

public sealed class PreparedBackupRestore {
    internal PreparedBackupRestore(string token, string filePath, string digest, BackupDocument document) =>
        (Token, FilePath, Digest, Document) = (token, filePath, digest, document);

    public string Token { get; }
    public string FilePath { get; }
    public string Digest { get; }
    public BackupDocument Document { get; }
    internal bool Committed;
}

public sealed class BackupService(AppStore store, ProfileHistoryStore history, TimeProvider? timeProvider = null) {
    public const long MaxBackupBytes = 64L * 1024 * 1024;
    private sealed record StagedSelection(string Token, string FilePath, string Digest, DateTimeOffset ExpiresAt);

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private StagedSelection? _selection;

    private static void Require(bool ok, string msg) {
        if (!ok) throw new InvalidDataException(msg);
    }

    private StagedSelection RequireValidSelectionLocked(string token, string? expectedDigest = null) {
        if (_selection == null
            || !string.Equals(_selection.Token, token, StringComparison.Ordinal)
            || (expectedDigest != null && !string.Equals(_selection.Digest, expectedDigest, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Backup selection token is invalid.");
        if (_clock.GetUtcNow() > _selection.ExpiresAt) {
            _selection = null;
            throw new InvalidOperationException("Backup selection expired. Please select the backup file again.");
        }
        return _selection;
    }

    public string ExportBackup(string destinationPath) {
        var doc = ValidateBackupDocument(new BackupDocument {
            Kind = "dart-network-control-backup",
            SchemaVersion = 1,
            AppVersion = AppConstants.AppVersion,
            CreatedAt = _clock.GetUtcNow().ToString("O"),
            Data = store.ExportSnapshot(),
        });
        FileUtils.WriteStreamAtomic(destinationPath, fs => {
            using var bw = new BoundedWriteStream(fs, MaxBackupBytes);
            JsonSerializer.Serialize(bw, doc, J.Default.BackupDocument);
        });
        return destinationPath;
    }

    public BackupSummary SelectBackupFile(string filePath) {
        var (doc, digest) = LoadAndValidateBackup(filePath);
        var token = Guid.NewGuid().ToString("N");
        lock (_gate) _selection = new(token, filePath, digest, _clock.GetUtcNow().AddMinutes(10));
        var customCount = doc.Data.CustomNodes?.Count ?? 0;
        return new() {
            Token = token,
            FileName = Path.GetFileName(filePath),
            FilePath = filePath,
            AppVersion = doc.AppVersion,
            CreatedAt = doc.CreatedAt,
            Configs = doc.Data.Subscriptions.Count,
            CustomNodes = customCount,
            Nodes = doc.Data.Subscriptions.Sum(static s => s.Nodes.Count) + customCount,
            Providers = doc.Data.Subscriptions.Sum(static s => s.ClashProxyProviders.Count),
            RemoteRules = doc.Data.CustomRuleSets.Count,
            LocalRules = doc.Data.LocalRules.Count,
        };
    }

    public PreparedBackupRestore PrepareRestore(string token) {
        StagedSelection sel;
        lock (_gate) sel = RequireValidSelectionLocked(token);
        var (doc, digest) = LoadAndValidateBackup(sel.FilePath);
        if (!string.Equals(digest, sel.Digest, StringComparison.OrdinalIgnoreCase)) {
            lock (_gate) {
                if (_selection == sel) _selection = null;
            }
            throw new InvalidOperationException("Backup file changed on disk after selection. Aborting restore.");
        }
        return new(sel.Token, sel.FilePath, digest, doc);
    }

    public void CommitPreparedRestore(PreparedBackupRestore prepared) {
        ArgumentNullException.ThrowIfNull(prepared);
        lock (_gate) {
            if (prepared.Committed)
                throw new InvalidOperationException("Prepared backup restore has already been committed.");
            _ = RequireValidSelectionLocked(prepared.Token, prepared.Digest);
            _selection = null;
            prepared.Committed = true;
        }
        var nextIds = prepared.Document.Data.Subscriptions.Select(static s => s.Id).ToHashSet(SC.Ordinal);
        foreach (var id in nextIds) {
            if (store.GetSubscription(id, includeRaw: true) is { } ex) history.Save(ex);
        }
        store.ReplaceSnapshot(prepared.Document.Data);
    }

    public void RestoreSelectedBackup(string token) => CommitPreparedRestore(PrepareRestore(token));

    public static (BackupDocument Document, string Digest) LoadAndValidateBackup(string filePath) {
        var info = new FileInfo(filePath);
        if (!info.Exists) throw new FileNotFoundException("Backup file does not exist.", filePath);
        Require(info.Length <= MaxBackupBytes, "Backup file exceeds maximum 64 MB size.");
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
        Require(fs.Length <= MaxBackupBytes, "Backup file exceeds maximum 64 MB size.");
        var digest = Convert.ToHexStringLower(SHA256.HashData(fs));
        fs.Position = 0;
        var doc = ValidateBackupDocument(JsonSerializer.Deserialize(fs, J.Default.BackupDocument));
        return (doc, digest);
    }

    private static BackupDocument ValidateBackupDocument(BackupDocument? doc) {
        if (doc == null) throw new InvalidDataException("Invalid backup JSON document.");
        Require(
            string.Equals(doc.Kind, "dart-network-control-backup", StringComparison.Ordinal) && doc.SchemaVersion == 1,
            "Unsupported backup document kind or schemaVersion.");
        var data = doc.Data ?? throw new InvalidDataException("Backup document is missing data section.");
        ValidateList(data.Subscriptions, "subscription", AppStore.MaxSubscriptions, static s => s.Id);
        ValidateList(data.CustomRuleSets, "custom rule-set", AppStore.MaxCustomRuleSets, static c => c.Id);
        ValidateList(data.LocalRules, "local rule", AppStore.MaxLocalRules, static r => r.Id);
        data.CustomNodes = ValidateList(data.CustomNodes, "custom node", AppStore.MaxCustomNodes, static c => c.Id, false);
        int totalNodes = 0, totalProvs = 0;
        foreach (var sub in data.Subscriptions) {
            (sub.Nodes, sub.PolicyGroups, sub.ClashRules) = (sub.Nodes ?? [], sub.PolicyGroups ?? [], sub.ClashRules ?? []);
            (sub.ClashRuleProviders, sub.ClashProxyProviders, sub.ClashHosts) = (
                sub.ClashRuleProviders ?? new(SC.Ordinal),
                sub.ClashProxyProviders ?? new(SC.Ordinal),
                sub.ClashHosts ?? new(SC.Ordinal));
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
        var isLegacyPre321 = string.IsNullOrWhiteSpace(doc.AppVersion)
            || (AppConstants.ParseTag(AppConstants.NormalizeVersionString(doc.AppVersion)) is { } v
                && (v.Maj, v.Min, v.Pat).CompareTo((3, 2, 1)) < 0);
        data.ActiveSub = AppStore.ResolveRestoredActiveSubId(data, legacyMissingActiveSubFallback: isLegacyPre321);
        return doc;
    }

    private sealed class BoundedWriteStream(Stream inner, long maxBytes) : Stream {
        private long _written;

        private void AddBytes(int count) {
            if (count <= 0) return;
            if (_written > maxBytes - count) throw new InvalidDataException("Backup file exceeds maximum 64 MB size.");
            _written += count;
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _written;
        public override long Position { get => _written; set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) {
            AddBytes(count);
            inner.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer) {
            AddBytes(buffer.Length);
            inner.Write(buffer);
        }

        public override void WriteByte(byte value) {
            AddBytes(1);
            inner.WriteByte(value);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) {
            AddBytes(count);
            return inner.WriteAsync(buffer, offset, count, ct);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) {
            AddBytes(buffer.Length);
            return inner.WriteAsync(buffer, ct);
        }
    }

    private static List<T> ValidateList<T>(
        List<T>? list, string label, int max, Func<T, string> idSel, bool req = true) where T : class {
        if (list == null) return req ? throw new InvalidDataException("Backup document is missing required collections.") : [];
        Require(!list.Any(static x => x == null), $"Backup contains null {label} entries.");
        Require(list.Count <= max, $"Backup exceeds maximum {label} count ({max}).");
        var seen = new HashSet<string>(SC.Ordinal);
        foreach (var item in list) {
            Require(
                idSel(item) is var id && !string.IsNullOrWhiteSpace(id) && id.Length <= AppStore.MaxIdLength && seen.Add(id),
                $"Backup contains missing, oversized, or duplicate {label} ID.");
        }
        return list;
    }
}

public sealed partial class TransactionJournal(string rootDirectory) {
    public const int CurrentVersion = 1;
    public const string JournalFileName = "pending-transactions.json";
    private readonly SemaphoreSlim _gate = new(1, 1);
    private PendingTransactionJournal? _cachedDoc;
    private bool _cachedFileExists;
    private long _cachedCreationUtcTicks;
    private long _cachedLastWriteUtcTicks;
    private long _cachedLength;
    private int _cacheInvalidated;
    private long _diskReadCount;
    private Func<Exception>? _simulatedReadFaultForTest;

    internal Func<Exception>? SimulatedReadFaultForTest {
        get => _simulatedReadFaultForTest;
        set {
            _simulatedReadFaultForTest = value;
            if (value != null) Volatile.Write(ref _cacheInvalidated, 1);
        }
    }
    internal Func<Exception>? SimulatedWriteFaultForTest { get; set; }
    internal long DiskReadCountForTest => Volatile.Read(ref _diskReadCount);
    public string RootDirectory { get; } = Path.GetFullPath(rootDirectory);
    public string JournalPath => Path.Combine(RootDirectory, JournalFileName);

    [GeneratedRegex(@"(?:[a-zA-Z][a-zA-Z0-9+.-]*)?://[^\s""'<>)\]]*", RegexOptions.CultureInvariant)]
    private static partial Regex ReasonUrlRegex();

    [GeneratedRegex(
        @"(?:(?:password|passwd|secret|token|api_?key|authorization)[""']?\s*[:=]\s*[""']?(?:bearer\s+)?|\bbearer\s+)[^\s&;,'""<>)\]]*[""']?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReasonSecretRegex();

    private static PendingTransactionRecord? FindRecord(PendingTransactionJournal doc, string transactionId) =>
        doc.Records.FirstOrDefault(r => string.Equals(r.TransactionId, transactionId, StringComparison.Ordinal));

    private static PendingTransactionJournal CloneDoc(PendingTransactionJournal doc) => new() {
        Version = CurrentVersion,
        Records = [.. doc.Records.Select(static r => r.Clone())],
    };

    private static PendingTransactionRecord CreateRecord(
        string operationType, string? resourceId, string? previousValue, string? targetValue, string phase,
        IEnumerable<string>? protectedFiles, string? transactionId, string? previousRevision, string? targetRevision,
        bool requiresActiveProfile, string? failureReason) {
        var op = SanitizeToken(operationType, "");
        if (op.Length == 0) throw new ArgumentException("Transaction operationType is required.", nameof(operationType));
        var txId = SanitizeToken(transactionId, Guid.NewGuid().ToString("N"));
        return new() {
            TransactionId = txId,
            OperationType = op,
            ResourceId = SanitizeValue(resourceId),
            PreviousValue = SanitizeValue(previousValue),
            TargetValue = SanitizeValue(targetValue),
            Phase = SanitizeToken(phase, "started"),
            PreviousRevision = SanitizeValue(previousRevision),
            TargetRevision = SanitizeValue(targetRevision),
            FailureReason = SanitizeReason(failureReason),
            RequiresActiveProfile = requiresActiveProfile,
            ProtectedFiles = SanitizeFiles(protectedFiles),
            CreatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            RetryCount = 0,
        };
    }

    private static void ApplyPhaseUpdate(
        PendingTransactionRecord rec, string phase, IEnumerable<string>? protectedFiles, string? targetValue,
        string? targetRevision, string? failureReason) {
        rec.Phase = SanitizeToken(phase, rec.Phase);
        if (protectedFiles != null) rec.ProtectedFiles = SanitizeFiles(protectedFiles);
        if (targetValue != null) rec.TargetValue = SanitizeValue(targetValue);
        if (targetRevision != null) rec.TargetRevision = SanitizeValue(targetRevision);
        if (failureReason != null) rec.FailureReason = SanitizeReason(failureReason) ?? rec.FailureReason;
    }

    private static bool MatchesExpected(
        PendingTransactionRecord? rec, string expectedPhase, string? expectedTargetValue, string? expectedTargetRevision) =>
        rec != null
        && string.Equals(rec.Phase, expectedPhase, StringComparison.OrdinalIgnoreCase)
        && string.Equals(rec.TargetValue ?? "", expectedTargetValue ?? "", StringComparison.Ordinal)
        && string.Equals(rec.TargetRevision ?? "", expectedTargetRevision ?? "", StringComparison.Ordinal);

    private void InvalidateCacheLocked() {
        _cachedDoc = null;
        _cachedFileExists = false;
        _cachedCreationUtcTicks = 0;
        _cachedLastWriteUtcTicks = 0;
        _cachedLength = 0;
    }

    private bool TryGetCachedDocLocked(
        out PendingTransactionJournal doc, out bool exists, out long createdTicks, out long writeTicks, out long length) {
        if (Interlocked.Exchange(ref _cacheInvalidated, 0) != 0) InvalidateCacheLocked();
        var info = new FileInfo(JournalPath);
        exists = info.Exists;
        createdTicks = exists ? info.CreationTimeUtc.Ticks : 0L;
        writeTicks = exists ? info.LastWriteTimeUtc.Ticks : 0L;
        length = exists ? info.Length : 0L;
        if (_cachedDoc != null
            && _cachedFileExists == exists
            && (!exists || (_cachedCreationUtcTicks == createdTicks && _cachedLastWriteUtcTicks == writeTicks && _cachedLength == length))) {
            doc = CloneDoc(_cachedDoc);
            return true;
        }
        doc = null!;
        return false;
    }

    private void StoreCacheLocked(PendingTransactionJournal doc, bool exists, long createdTicks, long writeTicks, long length) {
        _cachedDoc = CloneDoc(doc);
        _cachedFileExists = exists;
        _cachedCreationUtcTicks = createdTicks;
        _cachedLastWriteUtcTicks = writeTicks;
        _cachedLength = length;
    }

    private void UpdateCacheAfterWriteLocked(PendingTransactionJournal doc) {
        var info = new FileInfo(JournalPath);
        if (info.Exists) StoreCacheLocked(doc, true, info.CreationTimeUtc.Ticks, info.LastWriteTimeUtc.Ticks, info.Length);
        else InvalidateCacheLocked();
    }

    private static PendingTransactionJournal NormalizeParsed(PendingTransactionJournal parsed) {
        parsed.Version = CurrentVersion;
        parsed.Records = [.. (parsed.Records ?? []).Where(static r => r != null && !string.IsNullOrWhiteSpace(r.TransactionId))];
        foreach (var r in parsed.Records) r.ProtectedFiles ??= [];
        return parsed;
    }

    public PendingTransactionRecord Begin(
        string operationType, string? resourceId = null, string? previousValue = null,
        string? targetValue = null, string phase = "started",
        IEnumerable<string>? protectedFiles = null, string? transactionId = null,
        string? previousRevision = null, string? targetRevision = null,
        bool requiresActiveProfile = false, string? failureReason = null) {
        var rec = CreateRecord(operationType, resourceId, previousValue, targetValue, phase,
            protectedFiles, transactionId, previousRevision, targetRevision, requiresActiveProfile, failureReason);
        _gate.Wait();
        try {
            var doc = ReadDocLocked();
            doc.Records.RemoveAll(r => string.Equals(r.TransactionId, rec.TransactionId, StringComparison.Ordinal));
            doc.Records.Add(rec);
            WriteDocLocked(doc);
        } finally {
            _gate.Release();
        }
        return rec.Clone();
    }

    public async Task<PendingTransactionRecord> BeginAsync(
        string operationType, string? resourceId = null, string? previousValue = null,
        string? targetValue = null, string phase = "started",
        IEnumerable<string>? protectedFiles = null, string? transactionId = null,
        string? previousRevision = null, string? targetRevision = null,
        bool requiresActiveProfile = false, string? failureReason = null, CancellationToken ct = default) {
        var rec = CreateRecord(operationType, resourceId, previousValue, targetValue, phase,
            protectedFiles, transactionId, previousRevision, targetRevision, requiresActiveProfile, failureReason);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try {
            var doc = await ReadDocLockedAsync(ct).ConfigureAwait(false);
            doc.Records.RemoveAll(r => string.Equals(r.TransactionId, rec.TransactionId, StringComparison.Ordinal));
            doc.Records.Add(rec);
            await WriteDocLockedAsync(doc, ct).ConfigureAwait(false);
        } finally {
            _gate.Release();
        }
        return rec.Clone();
    }

    public bool UpdatePhase(
        string transactionId, string phase, IEnumerable<string>? protectedFiles = null, string? targetValue = null,
        string? targetRevision = null, string? failureReason = null) {
        if (string.IsNullOrWhiteSpace(transactionId)) return false;
        _gate.Wait();
        try {
            var doc = ReadDocLocked();
            if (FindRecord(doc, transactionId) is not { } rec) return false;
            ApplyPhaseUpdate(rec, phase, protectedFiles, targetValue, targetRevision, failureReason);
            WriteDocLocked(doc);
            return true;
        } finally {
            _gate.Release();
        }
    }

    public async Task<bool> UpdatePhaseAsync(
        string transactionId, string phase, IEnumerable<string>? protectedFiles = null, string? targetValue = null,
        string? targetRevision = null, string? failureReason = null, CancellationToken ct = default) {
        if (string.IsNullOrWhiteSpace(transactionId)) return false;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try {
            var doc = await ReadDocLockedAsync(ct).ConfigureAwait(false);
            if (FindRecord(doc, transactionId) is not { } rec) return false;
            ApplyPhaseUpdate(rec, phase, protectedFiles, targetValue, targetRevision, failureReason);
            await WriteDocLockedAsync(doc, ct).ConfigureAwait(false);
            return true;
        } finally {
            _gate.Release();
        }
    }

    public bool MarkRecoveryRequired(string transactionId, string? failureReason) {
        if (string.IsNullOrWhiteSpace(transactionId)) return false;
        _gate.Wait();
        try {
            var doc = ReadDocLocked();
            if (FindRecord(doc, transactionId) is not { } rec) return false;
            rec.Phase = "RecoveryRequired";
            rec.FailureReason = SanitizeReason(failureReason) ?? rec.FailureReason;
            WriteDocLocked(doc);
            return true;
        } finally {
            _gate.Release();
        }
    }

    public async Task<bool> MarkRecoveryRequiredAsync(string transactionId, string? failureReason, CancellationToken ct = default) {
        if (string.IsNullOrWhiteSpace(transactionId)) return false;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try {
            var doc = await ReadDocLockedAsync(ct).ConfigureAwait(false);
            if (FindRecord(doc, transactionId) is not { } rec) return false;
            rec.Phase = "RecoveryRequired";
            rec.FailureReason = SanitizeReason(failureReason) ?? rec.FailureReason;
            await WriteDocLockedAsync(doc, ct).ConfigureAwait(false);
            return true;
        } finally {
            _gate.Release();
        }
    }

    public bool Complete(string transactionId) {
        if (string.IsNullOrWhiteSpace(transactionId)) return false;
        _gate.Wait();
        try {
            var doc = ReadDocLocked();
            if (doc.Records.RemoveAll(r => string.Equals(r.TransactionId, transactionId, StringComparison.Ordinal)) == 0)
                return false;
            WriteDocLocked(doc);
            return true;
        } finally {
            _gate.Release();
        }
    }

    public async Task<bool> CompleteAsync(string transactionId, CancellationToken ct = default) {
        if (string.IsNullOrWhiteSpace(transactionId)) return false;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try {
            var doc = await ReadDocLockedAsync(ct).ConfigureAwait(false);
            if (doc.Records.RemoveAll(r => string.Equals(r.TransactionId, transactionId, StringComparison.Ordinal)) == 0)
                return false;
            await WriteDocLockedAsync(doc, ct).ConfigureAwait(false);
            return true;
        } finally {
            _gate.Release();
        }
    }

    public bool TryCompleteVerified(
        string transactionId, string expectedPhase, string? expectedTargetValue, string? expectedTargetRevision,
        out bool notFoundOrChanged, out string? ioError) {
        notFoundOrChanged = false;
        ioError = null;
        if (string.IsNullOrWhiteSpace(transactionId)) {
            notFoundOrChanged = true;
            return false;
        }
        _gate.Wait();
        try {
            if (!TryReadDocStrictLocked(out var doc, out ioError)) return false;
            var rec = FindRecord(doc, transactionId);
            if (!MatchesExpected(rec, expectedPhase, expectedTargetValue, expectedTargetRevision)) {
                notFoundOrChanged = true;
                return false;
            }
            doc.Records.Remove(rec!);
            try {
                WriteDocLocked(doc);
                return true;
            } catch (Exception ex) {
                ioError = SanitizeReason(ex.Message) ?? "Failed to write transaction journal.";
                return false;
            }
        } finally {
            _gate.Release();
        }
    }

    public async Task<(bool Completed, bool NotFoundOrChanged, string? IoError)> TryCompleteVerifiedAsync(
        string transactionId, string expectedPhase, string? expectedTargetValue, string? expectedTargetRevision,
        CancellationToken ct = default) {
        if (string.IsNullOrWhiteSpace(transactionId)) return (false, true, null);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try {
            var (ok, doc, readError) = await TryReadDocStrictLockedAsync(ct).ConfigureAwait(false);
            if (!ok) return (false, false, readError);
            var rec = FindRecord(doc, transactionId);
            if (!MatchesExpected(rec, expectedPhase, expectedTargetValue, expectedTargetRevision))
                return (false, true, null);
            doc.Records.Remove(rec!);
            try {
                await WriteDocLockedAsync(doc, ct).ConfigureAwait(false);
                return (true, false, null);
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                throw;
            } catch (Exception ex) {
                return (false, false, SanitizeReason(ex.Message) ?? "Failed to write transaction journal.");
            }
        } finally {
            _gate.Release();
        }
    }

    public List<PendingTransactionRecord> ListPending() {
        _gate.Wait();
        try {
            return [.. ReadDocLocked().Records.Select(static r => r.Clone())];
        } finally {
            _gate.Release();
        }
    }

    public bool TryListPending(out List<PendingTransactionRecord> records, out string? error) {
        _gate.Wait();
        try {
            if (!TryReadDocStrictLocked(out var doc, out error)) {
                records = [];
                return false;
            }
            records = [.. doc.Records.Select(static r => r.Clone())];
            return true;
        } finally {
            _gate.Release();
        }
    }

    public bool TryIncrementRetry(string transactionId, int maxRetries = 2) {
        if (string.IsNullOrWhiteSpace(transactionId) || maxRetries <= 0) return false;
        _gate.Wait();
        try {
            var doc = ReadDocLocked();
            if (FindRecord(doc, transactionId) is not { } rec || rec.RetryCount >= maxRetries) return false;
            rec.RetryCount++;
            WriteDocLocked(doc);
            return true;
        } finally {
            _gate.Release();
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
                foreach (var f in rec.ProtectedFiles) {
                    if (SanitizeFileName(f) is { Length: > 0 } safe) files.Add(safe);
                }
            }
            return true;
        } catch {
            files.Clear();
            return false;
        }
    }

    private bool TryReadDocStrictLocked(out PendingTransactionJournal doc, out string? error) {
        if (SimulatedReadFaultForTest is { } rf) {
            InvalidateCacheLocked();
            var ex = rf();
            doc = new() { Version = CurrentVersion };
            error = SanitizeReason(ex?.Message) ?? "Simulated transaction journal read fault.";
            return false;
        }
        if (TryGetCachedDocLocked(out doc, out var exists, out var createdTicks, out var writeTicks, out var length)) {
            error = null;
            return true;
        }
        if (!exists) {
            doc = new() { Version = CurrentVersion };
            StoreCacheLocked(doc, false, 0L, 0L, 0L);
            error = null;
            return true;
        }
        try {
            Interlocked.Increment(ref _diskReadCount);
            using var fs = new FileStream(JournalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var parsed = JsonSerializer.Deserialize(fs, J.Default.PendingTransactionJournal);
            if (parsed == null) {
                InvalidateCacheLocked();
                doc = new() { Version = CurrentVersion };
                error = "Transaction journal document was empty or null.";
                return false;
            }
            doc = NormalizeParsed(parsed);
            StoreCacheLocked(doc, true, createdTicks, writeTicks, length);
            error = null;
            return true;
        } catch (Exception ex) {
            InvalidateCacheLocked();
            doc = new() { Version = CurrentVersion };
            error = SanitizeReason(ex.Message) ?? "Failed to read transaction journal.";
            return false;
        }
    }

    private async Task<(bool Ok, PendingTransactionJournal Doc, string? Error)> TryReadDocStrictLockedAsync(CancellationToken ct) {
        if (SimulatedReadFaultForTest is { } rf) {
            InvalidateCacheLocked();
            var ex = rf();
            return (false, new() { Version = CurrentVersion }, SanitizeReason(ex?.Message) ?? "Simulated transaction journal read fault.");
        }
        if (TryGetCachedDocLocked(out var cached, out var exists, out var createdTicks, out var writeTicks, out var length))
            return (true, cached, null);
        if (!exists) {
            PendingTransactionJournal empty = new() { Version = CurrentVersion };
            StoreCacheLocked(empty, false, 0L, 0L, 0L);
            return (true, empty, null);
        }
        try {
            Interlocked.Increment(ref _diskReadCount);
            await using var fs = new FileStream(
                JournalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous);
            var parsed = await JsonSerializer.DeserializeAsync(fs, J.Default.PendingTransactionJournal, ct).ConfigureAwait(false);
            if (parsed == null) {
                InvalidateCacheLocked();
                return (false, new() { Version = CurrentVersion }, "Transaction journal document was empty or null.");
            }
            var doc = NormalizeParsed(parsed);
            StoreCacheLocked(doc, true, createdTicks, writeTicks, length);
            return (true, doc, null);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            throw;
        } catch (Exception ex) {
            InvalidateCacheLocked();
            return (false, new() { Version = CurrentVersion }, SanitizeReason(ex.Message) ?? "Failed to read transaction journal.");
        }
    }

    private PendingTransactionJournal ReadDocLocked() =>
        TryReadDocStrictLocked(out var doc, out _) ? doc : new() { Version = CurrentVersion };

    private async Task<PendingTransactionJournal> ReadDocLockedAsync(CancellationToken ct) {
        var (ok, doc, _) = await TryReadDocStrictLockedAsync(ct).ConfigureAwait(false);
        return ok ? doc : new() { Version = CurrentVersion };
    }

    private void WriteDocLocked(PendingTransactionJournal doc) {
        if (SimulatedWriteFaultForTest is { } wf) {
            InvalidateCacheLocked();
            throw wf();
        }
        doc.Version = CurrentVersion;
        try {
            FileUtils.WriteTextAtomic(JournalPath, JsonSerializer.Serialize(doc, J.Default.PendingTransactionJournal), flushToDisk: true);
            UpdateCacheAfterWriteLocked(doc);
        } catch {
            InvalidateCacheLocked();
            throw;
        }
    }

    private async Task WriteDocLockedAsync(PendingTransactionJournal doc, CancellationToken ct) {
        if (SimulatedWriteFaultForTest is { } wf) {
            InvalidateCacheLocked();
            throw wf();
        }
        doc.Version = CurrentVersion;
        try {
            await FileUtils.WriteTextAtomicAsync(
                JournalPath, JsonSerializer.Serialize(doc, J.Default.PendingTransactionJournal),
                flushToDisk: true, ct).ConfigureAwait(false);
            UpdateCacheAfterWriteLocked(doc);
        } catch {
            InvalidateCacheLocked();
            throw;
        }
    }

    private static bool ContainsSensitiveOrMultiline(string s) =>
        s.IndexOfAny(['\r', '\n', '\0']) >= 0
        || s.Contains("://", StringComparison.Ordinal)
        || s.Contains("password=", StringComparison.OrdinalIgnoreCase)
        || s.Contains("passwd=", StringComparison.OrdinalIgnoreCase)
        || s.Contains("secret=", StringComparison.OrdinalIgnoreCase)
        || s.Contains("token=", StringComparison.OrdinalIgnoreCase)
        || s.Contains("apikey=", StringComparison.OrdinalIgnoreCase)
        || s.Contains("api_key=", StringComparison.OrdinalIgnoreCase)
        || s.Contains("authorization", StringComparison.OrdinalIgnoreCase)
        || s.Contains("bearer ", StringComparison.OrdinalIgnoreCase);

    public static string? SanitizeReason(string? raw) {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var sb = new StringBuilder(raw.Length);
        var prevSpace = false;
        foreach (var ch in raw) {
            var c = ch is '\r' or '\n' or '\0' or '\t' ? ' ' : ch;
            if (c == ' ') {
                if (!prevSpace && sb.Length > 0) sb.Append(' ');
                prevSpace = true;
            } else {
                sb.Append(c);
                prevSpace = false;
            }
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

    private static string SanitizeToken(string? raw, string fallback) =>
        SanitizeValue(raw) is { Length: > 0 } s ? s : fallback;

    private static string? SanitizeFileName(string? raw) {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var t = raw.Trim();
        if (ContainsSensitiveOrMultiline(t)) return null;
        var leaf = Path.GetFileName(t);
        return !string.IsNullOrWhiteSpace(leaf) && leaf is not ("." or "..") && leaf.Length <= 256 ? leaf : null;
    }

    private static List<string> SanitizeFiles(IEnumerable<string>? files) {
        if (files == null) return [];
        List<string> list = [];
        HashSet<string> seen = new(SC.OrdinalIgnoreCase);
        foreach (var f in files) {
            if (list.Count >= 512) break;
            if (SanitizeFileName(f) is { Length: > 0 } safe && seen.Add(safe)) list.Add(safe);
        }
        return list;
    }
}

public sealed class ProfileHistoryStore {
    public const int HistoryVersion = 1;
    public const int MaxUncompressedBytes = 96 * 1024 * 1024;
    public const long MaxTotalBytes = 64L * 1024 * 1024;
    public const long MaxAgeMs = 30L * 24 * 60 * 60 * 1000;
    public const long MaxSingleFileBytes = 40L * 1024 * 1024;
    private const string EntryExtension = ".json.gz";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _index = new(SC.OrdinalIgnoreCase);
    private readonly TimeProvider _timeProvider;
    internal Action<string>? DuringCompressForTest { get; set; }
    public string DirectoryPath { get; }

    public ProfileHistoryStore(string rootDirectory) : this(rootDirectory, null) { }

    internal ProfileHistoryStore(string rootDirectory, TimeProvider? timeProvider) {
        _timeProvider = timeProvider ?? TimeProvider.System;
        Directory.CreateDirectory(DirectoryPath = Path.Combine(rootDirectory, "profile-history"));
        PopulateIndexLocked();
    }

    internal void RunUnderGateForTest(Action action) {
        _gate.Wait();
        try {
            action();
        } finally {
            _gate.Release();
        }
    }

    private static string EntryKey(string id) {
        if (id.Length <= 128) {
            Span<byte> utf8 = stackalloc byte[Encoding.UTF8.GetMaxByteCount(id.Length)];
            var len = Encoding.UTF8.GetBytes(id, utf8);
            Span<byte> hash = stackalloc byte[32];
            SHA256.HashData(utf8[..len], hash);
            return Convert.ToHexStringLower(hash[..16]);
        }
        return FileUtils.Sha256Hex(id)[..32];
    }

    private string EntryPathFromKey(string key) => Path.Combine(DirectoryPath, $"{key}{EntryExtension}");

    private static bool TryExtractEntryKey(string fileName, out string key) {
        if (fileName.Length == 32 + EntryExtension.Length
            && fileName.EndsWith(EntryExtension, StringComparison.OrdinalIgnoreCase)) {
            var stem = fileName.AsSpan(0, 32);
            if (FileUtils.IsExactHex(stem, 32)) {
                key = stem.ToString();
                return true;
            }
        }
        key = "";
        return false;
    }

    private void PopulateIndexLocked() {
        if (!Directory.Exists(DirectoryPath)) return;
        var now = _timeProvider.GetUtcNow();
        foreach (var file in Directory.EnumerateFiles(DirectoryPath, $"*{EntryExtension}")) {
            try {
                var info = new FileInfo(file);
                if (!info.Exists || !TryExtractEntryKey(info.Name, out var key)) continue;
                var lastWriteUtc = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero);
                if ((now - lastWriteUtc).TotalMilliseconds <= MaxAgeMs && info.Length <= MaxSingleFileBytes)
                    _index[key] = lastWriteUtc;
            } catch (IOException) {
            }
        }
    }

    private bool IsValidFile(string path, out DateTimeOffset lastWriteUtc) {
        if (!File.Exists(path)) {
            lastWriteUtc = default;
            return false;
        }
        var info = new FileInfo(path);
        lastWriteUtc = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero);
        if ((_timeProvider.GetUtcNow() - lastWriteUtc).TotalMilliseconds <= MaxAgeMs && info.Length <= MaxSingleFileBytes)
            return true;
        FileUtils.TryDelete(path);
        lastWriteUtc = default;
        return false;
    }

    public bool Has(string? profileId) =>
        !string.IsNullOrWhiteSpace(profileId)
        && _index.TryGetValue(EntryKey(profileId), out var savedUtc)
        && (_timeProvider.GetUtcNow() - savedUtc).TotalMilliseconds <= MaxAgeMs;

    public void Remove(string? profileId) {
        if (string.IsNullOrWhiteSpace(profileId)) return;
        var key = EntryKey(profileId);
        _gate.Wait();
        try {
            FileUtils.TryDelete(EntryPathFromKey(key));
            _index.TryRemove(key, out _);
        } finally {
            _gate.Release();
        }
    }

    public void Prune() {
        _gate.Wait();
        try {
            PruneLocked();
        } finally {
            _gate.Release();
        }
    }

    private bool TryPrepareEnvelopeBytes(HydratedSubscription previousProfile, DateTimeOffset now, out byte[] json) {
        json = JsonSerializer.SerializeToUtf8Bytes(new ProfileHistoryEnvelope {
            Version = HistoryVersion,
            SavedAt = now.ToUnixTimeMilliseconds(),
            Profile = previousProfile,
        }, J.Compact.ProfileHistoryEnvelope);
        if (json.Length > MaxUncompressedBytes) return false;
        DuringCompressForTest?.Invoke(previousProfile.Id);
        Directory.CreateDirectory(DirectoryPath);
        return true;
    }

    private (DateTimeOffset Now, string Key, string Path, string TempPath) PrepareSaveTargets(string profileId) {
        var now = _timeProvider.GetUtcNow();
        var key = EntryKey(profileId);
        var path = EntryPathFromKey(key);
        return (now, key, path, FileUtils.UniqueSibling(path));
    }

    private void ApplyCustomTimestamp(string path, DateTimeOffset now) {
        if (_timeProvider != TimeProvider.System) File.SetLastWriteTimeUtc(path, now.UtcDateTime);
    }

    private void CommitReplacedEntryLocked(string key, string path, DateTimeOffset now) {
        ApplyCustomTimestamp(path, now);
        _index[key] = now;
        PruneLocked();
    }

    private bool WriteCompressedTemp(string tempPath, HydratedSubscription previousProfile, DateTimeOffset now) {
        if (!TryPrepareEnvelopeBytes(previousProfile, now, out var json)) return false;
        long compressedLen;
        using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536)) {
            using (var gz = new GZipStream(fs, CompressionLevel.Fastest, leaveOpen: true)) gz.Write(json);
            fs.Flush(false);
            compressedLen = fs.Length;
        }
        return compressedLen <= MaxSingleFileBytes;
    }

    private async Task<bool> WriteCompressedTempAsync(
        string tempPath, HydratedSubscription previousProfile, DateTimeOffset now, CancellationToken ct) {
        ct.ThrowIfCancellationRequested();
        if (!TryPrepareEnvelopeBytes(previousProfile, now, out var json)) return false;
        long compressedLen;
        await using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous)) {
            await using (var gz = new GZipStream(fs, CompressionLevel.Fastest, leaveOpen: true)) {
                await gz.WriteAsync(json, ct).ConfigureAwait(false);
                await gz.FlushAsync(ct).ConfigureAwait(false);
            }
            await fs.FlushAsync(ct).ConfigureAwait(false);
            compressedLen = fs.Length;
        }
        return compressedLen <= MaxSingleFileBytes;
    }

    public void Save(HydratedSubscription previousProfile) {
        if (string.IsNullOrWhiteSpace(previousProfile.Id)) return;
        var (now, key, path, temp) = PrepareSaveTargets(previousProfile.Id);
        try {
            if (!WriteCompressedTemp(temp, previousProfile, now)) return;
            ApplyCustomTimestamp(temp, now);
            _gate.Wait();
            try {
                FileUtils.ReplaceFile(temp, path);
                CommitReplacedEntryLocked(key, path, now);
            } finally {
                _gate.Release();
            }
        } finally {
            FileUtils.TryDelete(temp);
        }
    }

    public async Task SaveAsync(HydratedSubscription previousProfile, CancellationToken ct = default) {
        if (string.IsNullOrWhiteSpace(previousProfile.Id)) return;
        ct.ThrowIfCancellationRequested();
        var (now, key, path, temp) = PrepareSaveTargets(previousProfile.Id);
        try {
            if (!await WriteCompressedTempAsync(temp, previousProfile, now, ct).ConfigureAwait(false)) return;
            ApplyCustomTimestamp(temp, now);
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try {
                await FileUtils.ReplaceFileAsync(temp, path, ct).ConfigureAwait(false);
                CommitReplacedEntryLocked(key, path, now);
            } finally {
                _gate.Release();
            }
        } finally {
            FileUtils.TryDelete(temp);
        }
    }

    public HydratedSubscription? Load(string? profileId) {
        if (string.IsNullOrWhiteSpace(profileId)) return null;
        var key = EntryKey(profileId);
        _gate.Wait();
        try {
            var path = EntryPathFromKey(key);
            if (!IsValidFile(path, out var lastWriteUtc)) {
                _index.TryRemove(key, out _);
                return null;
            }
            try {
                using var fs = File.OpenRead(path);
                using var gz = new GZipStream(fs, CompressionMode.Decompress);
                using var outMs = new MemoryStream();
                var buf = ArrayPool<byte>.Shared.Rent(65536);
                try {
                    for (int total = 0, read; (read = gz.Read(buf, 0, 65536)) > 0; outMs.Write(buf, 0, read)) {
                        if ((total += read) > MaxUncompressedBytes)
                            throw new InvalidDataException("History exceeds limit.");
                    }
                } finally {
                    ArrayPool<byte>.Shared.Return(buf);
                }
                var env = JsonSerializer.Deserialize(outMs.GetBuffer().AsSpan(0, (int)outMs.Length), J.Compact.ProfileHistoryEnvelope);
                if (env?.Profile == null || env.Version != HistoryVersion) {
                    _index.TryRemove(key, out _);
                    return null;
                }
                if (_timeProvider.GetUtcNow().ToUnixTimeMilliseconds() - env.SavedAt <= MaxAgeMs) {
                    _index[key] = lastWriteUtc;
                    return env.Profile;
                }
                FileUtils.TryDelete(path);
                _index.TryRemove(key, out _);
                return null;
            } catch {
                FileUtils.TryDelete(path);
                _index.TryRemove(key, out _);
                return null;
            }
        } finally {
            _gate.Release();
        }
    }

    private void PruneLocked() {
        if (!Directory.Exists(DirectoryPath)) {
            foreach (var k in _index.Keys) _index.TryRemove(k, out _);
            return;
        }
        var now = _timeProvider.GetUtcNow();
        List<(FileInfo Info, DateTimeOffset LastWriteUtc, string? Key)> valid = [];
        foreach (var file in Directory.EnumerateFiles(DirectoryPath)) {
            var info = new FileInfo(file);
            var isGz = info.Name.EndsWith(EntryExtension, StringComparison.OrdinalIgnoreCase);
            var lastWriteUtc = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero);
            var exp = isGz
                ? (now - lastWriteUtc).TotalMilliseconds > MaxAgeMs || info.Length > MaxSingleFileBytes
                : (now - lastWriteUtc).TotalHours > 24;
            if (exp) {
                FileUtils.TryDelete(file);
                if (isGz && TryExtractEntryKey(info.Name, out var expKey))
                    _index.TryRemove(expKey, out _);
            } else if (isGz) {
                valid.Add((info, lastWriteUtc, TryExtractEntryKey(info.Name, out var key) ? key : null));
            }
        }
        valid.Sort(static (a, b) => b.LastWriteUtc.CompareTo(a.LastWriteUtc));
        HashSet<string> surviving = new(SC.OrdinalIgnoreCase);
        long cum = 0;
        foreach (var (info, lastWriteUtc, key) in valid) {
            if ((cum += info.Length) > MaxTotalBytes) {
                FileUtils.TryDelete(info.FullName);
                if (key != null) _index.TryRemove(key, out _);
            } else if (key != null) {
                surviving.Add(key);
                _index[key] = lastWriteUtc;
            }
        }
        foreach (var k in _index.Keys) {
            if (!surviving.Contains(k)) _index.TryRemove(k, out _);
        }
    }
}
