using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Dart.Core.Converter;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Serialization;
using static Dart.Core.Models.Rt;
using AC = Dart.Core.Models.AppConstants;
using CB = Dart.Core.Converter.CoreConfigBuilder;
using J = Dart.Core.Serialization.DartJsonContext;
using SC = System.StringComparer;

namespace Dart.Core.Storage;

public enum RefreshCommitStatus { Committed, Deleted, Replaced, SourceChanged, ContentSuperseded }
public readonly record struct SubscriptionRefreshTicket(
    string Id, string Url, bool UpdateViaProxy, long StoreEpoch, long ObjectGeneration, long SourceRevision, long ContentRevision);
public readonly record struct CustomRuleSetRefreshTicket(
    string Id, string Url, string Target, long StoreEpoch, long ObjectGeneration, long SourceRevision, long ContentRevision);
public readonly record struct TransactionTimingBreakdown(
    double LockWaitMs, double LockHoldMs, double CloneMs, double SerializeMs, double DiskWriteMs,
    double TotalMs, long AllocatedBytes) {
    public double PersistMs => SerializeMs + DiskWriteMs;
}
public readonly record struct StoreStateStamp(long StoreEpoch, long StoreMutationVersion, long CustomNodesVersion);
public sealed record StoreDesiredInputsSnapshot(
    StoreStateStamp Stamp, long LocalRulesRevision, long SettingsRevision, long SelectionRevision,
    string? ActiveSubId, SubscriptionMetadata? ActiveSubMetadata, bool HasEnabledCustomNodes,
    List<EnabledRuleSetStamp> EnabledRuleSetStamps, AppSettings Settings, string? SelectedNode,
    ManagedNodeOverride? NodeOverride);
public sealed record StoreConfigBuildSnapshot(
    StoreStateStamp Stamp, long LocalRulesRevision, long SettingsRevision, long SelectionRevision,
    string? ActiveSubId, SubscriptionMetadata? ActiveSubMetadata, HydratedSubscription? ActiveSub,
    List<CustomNodeRecord> EnabledCustomNodes, List<LocalRuleRecord> LocalRules,
    List<HydratedCustomRuleSet> EnabledCustomRuleSets, List<EnabledRuleSetStamp> EnabledRuleSetStamps,
    AppSettings Settings, string? SelectedNode, ManagedNodeOverride? NodeOverride,
    double LockWaitMs = 0, double LockHoldMs = 0);
public sealed record StoreActiveProfileSnapshot(
    StoreStateStamp Stamp, string? ActiveSubId, HydratedSubscription? ActiveSub,
    List<CustomNodeRecord> EnabledCustomNodes);

public sealed class AppStore {
    public const int CurrentSchemaVersion = 4;
    public const int MaxIdLength = 256;
    public const int MaxSubscriptions = 500;
    public const int MaxCustomRuleSets = 2000;
    public const int MaxLocalRules = 10_000;
    public const int MaxCustomNodes = 2000;
    public const int MaxTotalSubscriptionNodes = 100_000;
    public const int MaxTotalProxyProviders = 10_000;
    private const int MaxAutoUpdateMins = 365 * 24 * 60;
    private static readonly SearchValues<char> SafeIdChars = SearchValues.Create("abcdefghijklmnopqrstuvwxyz0123456789_-");
    private static readonly SearchValues<char> PayloadStemChars =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_-");
    private sealed record ScalarSettings(string Language, string Theme, int MixedPort, bool EnableTun, string ClashMode, bool UseBuiltinRules);

    private readonly Lock _gate = new();
    private AppStoreIndex _index = new() { SchemaVersion = CurrentSchemaVersion };
    private (string Id, HydratedSubscription Sub)? _cachedProfile;
    private HashSet<string> _backupReferencedFiles = new(SC.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _pinnedSnapshotFiles = new(SC.OrdinalIgnoreCase);
    private readonly HashSet<string> _deferredProfileDeletes = new(SC.OrdinalIgnoreCase);
    private readonly HashSet<string> _deferredRuleDeletes = new(SC.OrdinalIgnoreCase);
    private volatile ScalarSettings _scalars = new("zh", "system", 7890, false, "rule", false);
    private long _customNodesVersion = 1, _storeMutationVersion = 1, _secretMaterialVersion = 1, _storeEpoch = 1;
    private long _remoteRuleSetReadCountForTest, _subscriptionCacheCloneCountForTest;
    private static int _txTimingRefCount;
    internal static bool EnableTransactionTimingForTest {
        get => Volatile.Read(ref _txTimingRefCount) > 0;
        set {
            if (value) { Interlocked.Increment(ref _txTimingRefCount); return; }
            for (int c = Volatile.Read(ref _txTimingRefCount); c > 0; c = Volatile.Read(ref _txTimingRefCount))
                if (Interlocked.CompareExchange(ref _txTimingRefCount, c - 1, c) == c) break;
        }
    }
    [ThreadStatic] internal static TransactionTimingBreakdown LastTransactionTimingForTest;
    [ThreadStatic] private static double t_lastSerializeMs;
    [ThreadStatic] private static double t_lastDiskWriteMs;
    internal Action? BeforePersistIndexHookForTest { get; set; }
    internal Action? BeforeSnapshotLockHookForTest { get; set; }
    internal Action? InsideSnapshotLockHookForTest { get; set; }
    internal Action? AfterSnapshotLockBeforeHydrateHookForTest { get; set; }

    public string CurrentLanguage => _scalars.Language;
    public string CurrentTheme => _scalars.Theme;
    public int CurrentMixedPort => _scalars.MixedPort;
    public bool CurrentEnableTun => _scalars.EnableTun;
    public string CurrentClashMode => _scalars.ClashMode;
    public bool CurrentUseBuiltinRules => _scalars.UseBuiltinRules;
    public bool HadExistingConfigOnLoad { get; private set; }
    public long CustomNodesVersion => Volatile.Read(ref _customNodesVersion);
    public long StoreMutationVersion => Volatile.Read(ref _storeMutationVersion);
    public long SecretMaterialVersion => Volatile.Read(ref _secretMaterialVersion);
    public long StoreEpoch => Volatile.Read(ref _storeEpoch);
    public long SettingsRevision => WithLock(static i => i.SettingsRevision);
    public long SelectionRevision => WithLock(static i => i.SelectionRevision);
    public long LocalRulesRevision => WithLock(static i => i.LocalRulesRevision);
    public bool IsBackupDegraded { get => Volatile.Read(ref field); private set => Volatile.Write(ref field, value); }
    public string RootDirectory { get; }
    internal bool HasCachedProfile => WithLock(_ => _cachedProfile.HasValue);
    internal string? CachedProfileIdForTest => WithLock(_ => _cachedProfile?.Id);
    internal int PinnedSnapshotFileCount => WithLock(_ => _pinnedSnapshotFiles.Count);
    internal long RemoteRuleSetReadCountForTest => Volatile.Read(ref _remoteRuleSetReadCountForTest);
    internal long SubscriptionCacheCloneCountForTest => Volatile.Read(ref _subscriptionCacheCloneCountForTest);
    public string ConfigPath => Path.Combine(RootDirectory, "config.json");
    public string ConfigBackupPath => Path.Combine(RootDirectory, "config.json.bak");
    public string ProfilesDirectory => Path.Combine(RootDirectory, "profiles");
    public string RemoteRulesDirectory => Path.Combine(RootDirectory, "remote-rules");
    public string RecoveryMarkerPath => Path.Combine(RootDirectory, ".payload-recovery-needed");

    public AppStore(string? customDirectory = null) {
        RootDirectory = FileUtils.ResolveAppDataDirectory(customDirectory);
        Directory.CreateDirectory(ProfilesDirectory);
        Directory.CreateDirectory(RemoteRulesDirectory);
        LoadAndRepair();
    }

    private static long NowMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private static bool Eq(string? a, string? b) => string.Equals(a, b, Ord);
    private static bool EqI(string? a, string? b) => string.Equals(a, b, IC);
    private static void Arg(bool bad, string msg) { if (bad) throw new ArgumentException(msg); }
    private static bool IsHttpUrl(string? s) => !string.IsNullOrWhiteSpace(s)
        && Uri.TryCreate(s.Trim(), UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps);
    private void SyncScalarSettingsLocked() => _scalars = new(_index.Settings.Language, _index.Settings.Theme,
        _index.Settings.MixedPort, _index.Settings.EnableTun, _index.Settings.ClashMode, _index.Settings.UseBuiltinRules);
    private T WithLock<T>(Func<AppStoreIndex, T> fn) { lock (_gate) return fn(_index); }

    private T ExecuteTransactLocked<T>(Func<AppStoreIndex, T> fn, bool recordCloneTiming, out double cloneMs) {
        var cloneT0 = recordCloneTiming ? Stopwatch.GetTimestamp() : 0L;
        var prevIdx = CloneIndex(_index);
        cloneMs = recordCloneTiming ? Stopwatch.GetElapsedTime(cloneT0).TotalMilliseconds : 0;
        var prevCache = _cachedProfile;
        var prevCustomVer = Volatile.Read(ref _customNodesVersion);
        var prevMutVer = Volatile.Read(ref _storeMutationVersion);
        var prevSecretVer = Volatile.Read(ref _secretMaterialVersion);
        try {
            return fn(_index);
        } catch {
            if (Volatile.Read(ref _storeMutationVersion) == prevMutVer) {
                (_index, _cachedProfile) = (prevIdx, prevCache);
                Volatile.Write(ref _customNodesVersion, prevCustomVer);
                Volatile.Write(ref _secretMaterialVersion, prevSecretVer);
                SyncScalarSettingsLocked();
            }
            throw;
        }
    }

    private T Transact<T>(Func<AppStoreIndex, T> fn) {
        if (EnableTransactionTimingForTest) return TransactTimed(fn, cloneIndex: true);
        lock (_gate) return ExecuteTransactLocked(fn, false, out _);
    }

    private T TransactFast<T>(Func<AppStoreIndex, T> fn) {
        if (EnableTransactionTimingForTest) return TransactTimed(fn, cloneIndex: false);
        lock (_gate) return fn(_index);
    }

    private void TransactFast(Action<AppStoreIndex> fn) => TransactFast(idx => {
        fn(idx); return 0;
    });

    private T TransactTimed<T>(Func<AppStoreIndex, T> fn, bool cloneIndex) {
        var totalT0 = Stopwatch.GetTimestamp();
        var alloc0 = GC.GetAllocatedBytesForCurrentThread();
        t_lastSerializeMs = 0;
        t_lastDiskWriteMs = 0;
        double lockWaitMs = 0, lockHoldMs = 0, cloneMs = 0;
        try {
            var waitT0 = Stopwatch.GetTimestamp();
            lock (_gate) {
                var lockT0 = Stopwatch.GetTimestamp();
                lockWaitMs = Stopwatch.GetElapsedTime(waitT0, lockT0).TotalMilliseconds;
                try {
                    return cloneIndex ? ExecuteTransactLocked(fn, true, out cloneMs) : fn(_index);
                } finally {
                    lockHoldMs = Stopwatch.GetElapsedTime(lockT0).TotalMilliseconds;
                }
            }
        } finally {
            var totalMs = Stopwatch.GetElapsedTime(totalT0).TotalMilliseconds;
            var allocBytes = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - alloc0);
            LastTransactionTimingForTest = new(
                lockWaitMs, lockHoldMs, cloneMs, t_lastSerializeMs, t_lastDiskWriteMs, totalMs, allocBytes);
        }
    }

    private void Transact(Action<AppStoreIndex> fn) => Transact(idx => {
        fn(idx); return 0;
    });
    private static void TryPostCommit(Action action) => Try(action);

    private void CommitFast<TState>(
        Func<AppStoreIndex, (bool Changed, TState Prev)> mutate, Action<AppStoreIndex, TState> restore,
        bool skipBackupMirror = false, Action<AppStoreIndex>? onCommittedLocked = null) => TransactFast(i => {
            var prevMut = Volatile.Read(ref _storeMutationVersion);
            var (changed, prev) = mutate(i);
            if (!changed) return;
            try {
                CommitIndexLocked(skipBackupMirror: skipBackupMirror);
            } catch {
                if (Volatile.Read(ref _storeMutationVersion) == prevMut) restore(i, prev);
                throw;
            }
            onCommittedLocked?.Invoke(i);
        });

    private static long AllocateObjectGeneration(AppStoreIndex idx) {
        long next = Math.Max(1L, idx.NextObjectGeneration);
        foreach (var s in idx.Subscriptions) if (s.ObjectGeneration >= next) next = s.ObjectGeneration + 1;
        foreach (var c in idx.CustomRuleSets) if (c.ObjectGeneration >= next) next = c.ObjectGeneration + 1;
        idx.NextObjectGeneration = next + 1;
        return next;
    }

    private static HashSet<string> CollectReferencedPayloadFiles(AppStoreIndex? idx) {
        HashSet<string> files = new(SC.OrdinalIgnoreCase);
        if (idx == null) return files;
        if (idx.Subscriptions != null)
            foreach (var s in idx.Subscriptions) {
                if (s == null) continue;
                if (IsValidPayloadFileName(s.DataFile, "json")) files.Add(s.DataFile!);
                if (IsValidPayloadFileName(s.RawFile, "raw")) files.Add(s.RawFile!);
            }
        if (idx.CustomRuleSets != null)
            foreach (var c in idx.CustomRuleSets)
                if (c != null && IsValidPayloadFileName(c.PayloadFile, "json")) files.Add(c.PayloadFile!);
        return files;
    }

    private static AppStoreIndex CloneIndex(AppStoreIndex src) => new() {
        SchemaVersion = src.SchemaVersion, Subscriptions = [.. src.Subscriptions.Select(CloneSubEntry)],
        Settings = src.Settings.Clone(), Selected = src.Selected, ActiveSub = src.ActiveSub,
        CustomRuleSets = [.. src.CustomRuleSets.Select(CloneCrsEntry)],
        LocalRules = [.. src.LocalRules.Select(static r => r.Clone())],
        CustomNodes = [.. src.CustomNodes.Select(static c => c.Clone())],
        LastRunning = src.LastRunning, OwnedSystemProxyServer = src.OwnedSystemProxyServer,
        OwnedSystemProxyRestore = CloneProxySnapshot(src.OwnedSystemProxyRestore),
        PendingUwpLoopbackSids = src.PendingUwpLoopbackSids?.ToList(),
        ManagedNodeOverride = src.ManagedNodeOverride?.Clone(), LastSeenAppVersion = src.LastSeenAppVersion,
        GeoUpdatedAt = src.GeoUpdatedAt, GeoAttemptedAt = src.GeoAttemptedAt,
        NextObjectGeneration = src.NextObjectGeneration, SettingsRevision = src.SettingsRevision,
        SelectionRevision = src.SelectionRevision, LocalRulesRevision = src.LocalRulesRevision
    };

    private static SubscriptionIndexEntry CloneSubEntry(SubscriptionIndexEntry s) {
        SubscriptionIndexEntry c = new() { DataFile = s.DataFile, RawFile = s.RawFile };
        s.CopyMetadataTo(c);
        return c;
    }
    private static CustomRuleSetIndexEntry CloneCrsEntry(CustomRuleSetIndexEntry c) {
        CustomRuleSetIndexEntry d = new() { PayloadFile = c.PayloadFile };
        c.CopyMetadataTo(d);
        return d;
    }
    private static SubscriptionIndexEntry FindSubOrThrow(AppStoreIndex idx, string id) =>
        idx.Subscriptions.FirstOrDefault(s => s.Id == id) ?? throw new KeyNotFoundException($"Profile '{id}' not found.");

    public static string SafeId(string? id) =>
        (string.IsNullOrEmpty(id) ? "item" : id) is var raw && raw.Length <= 128 && !raw.AsSpan().ContainsAnyExcept(SafeIdChars)
            ? raw : FileUtils.Sha256Hex(raw)[..32];

    internal static bool IsValidPayloadFileName(string? name, string? expectedExt = null) {
        var dot = name?.LastIndexOf('.') ?? -1;
        if (dot is < 1 or > 180) return false;
        var ext = name!.AsSpan(dot + 1);
        return (expectedExt != null ? ext.Equals(expectedExt, Ord) : ext.Equals("json", Ord) || ext.Equals("raw", Ord))
            && !name.AsSpan(0, dot).ContainsAnyExcept(PayloadStemChars);
    }

    private void LoadAndRepair() {
        static string? TryRead(string p) { try { return File.Exists(p) ? File.ReadAllText(p) : null; } catch { return null; } }
        static AppStoreIndex? TryParse(string? j) {
            try { return j == null ? null : JsonSerializer.Deserialize(j, J.Default.AppStoreIndex); } catch { return null; }
        }
        lock (_gate) {
            HadExistingConfigOnLoad = File.Exists(ConfigPath) || File.Exists(ConfigBackupPath);
            var rawBak = TryRead(ConfigBackupPath);
            var bakLoaded = TryParse(rawBak);
            _backupReferencedFiles = CollectReferencedPayloadFiles(bakLoaded);
            var rawPrimary = TryRead(ConfigPath);
            var loaded = TryParse(rawPrimary);
            if (loaded == null && bakLoaded != null && rawBak != null) {
                (loaded, rawPrimary) = (bakLoaded, rawBak);
                FileUtils.WriteTextAtomic(ConfigPath, rawBak);
            }
            var hadCorrupt = loaded == null && (rawPrimary != null || File.Exists(ConfigBackupPath));
            if (hadCorrupt) {
                if (File.Exists(ConfigPath))
                    FileUtils.ReplaceFile(ConfigPath, $"{ConfigPath}.corrupt-{Environment.ProcessId}-{Guid.NewGuid().ToString("N")[..8]}");
                FileUtils.WriteTextAtomic(RecoveryMarkerPath, DateTimeOffset.UtcNow.ToString("O"));
            }
            if (loaded == null && Directory.Exists(RootDirectory))
                foreach (var c in Directory.EnumerateFiles(RootDirectory, "config.json.corrupt-*")
                    .Select(static p => new FileInfo(p)).OrderByDescending(static f => f.LastWriteTimeUtc)) {
                    if (TryParse(TryRead(c.FullName)) is not { Subscriptions.Count: > 0 } rec) continue;
                    loaded = rec;
                    FileUtils.TryDelete(c.FullName); break;
                }
            _index = loaded ?? new AppStoreIndex { SchemaVersion = CurrentSchemaVersion };
            var dirty = RepairIndex(_index);
            SyncScalarSettingsLocked();
            if (dirty || !File.Exists(ConfigPath))
                CommitIndexLocked(loaded == null && (hadCorrupt || File.Exists(RecoveryMarkerPath)));
        }
    }

    public void PruneOrphanPayloads() { lock (_gate) PruneOrphanPayloadsLocked(); }
    internal List<string> GetReferencedPayloadFiles() => WithLock<List<string>>(static i => [.. CollectReferencedPayloadFiles(i)]);
    public void TrimMemoryCache() { lock (_gate) _cachedProfile = null; }

    private bool RepairIndex(AppStoreIndex idx) {
        var ch = false;
        string FixId(string? id) {
            if (!string.IsNullOrWhiteSpace(id) && id.Length <= MaxIdLength) return id;
            ch = true; return Guid.NewGuid().ToString();
        }
        string? FixFile(string? f, string ext) {
            if (f == null || IsValidPayloadFileName(f, ext)) return f;
            ch = true; return null;
        }
        long FixRev(long v) {
            if (v > 0) return v;
            ch = true; return 1;
        }
        if (idx.SchemaVersion != CurrentSchemaVersion) (idx.SchemaVersion, ch) = (CurrentSchemaVersion, true);
        (idx.SettingsRevision, idx.SelectionRevision, idx.LocalRulesRevision) =
            (FixRev(idx.SettingsRevision), FixRev(idx.SelectionRevision), FixRev(idx.LocalRulesRevision));
        ch |= RepairSettings(idx.Settings ??= new()) | ((idx.Subscriptions ??= []).RemoveAll(static s => s == null) > 0)
            | ((idx.CustomRuleSets ??= []).RemoveAll(static c => c == null) > 0)
            | ((idx.LocalRules ??= []).RemoveAll(static r => r == null) > 0);
        long maxGen = 0;
        foreach (var s in idx.Subscriptions) {
            (s.Id, s.DataFile, s.RawFile) = (FixId(s.Id), FixFile(s.DataFile, "json"), FixFile(s.RawFile, "raw"));
            (s.ObjectGeneration, s.MetadataRevision, s.SourceRevision, s.ContentRevision) =
                (FixRev(s.ObjectGeneration), FixRev(s.MetadataRevision), FixRev(s.SourceRevision), FixRev(s.ContentRevision));
            if (s.ObjectGeneration > maxGen) maxGen = s.ObjectGeneration;
            if (SanitizeFallbackNodes(s.FallbackNodes) is var fb && !FallbackListsEqual(s.FallbackNodes, fb))
                (s.FallbackNodes, ch) = (fb, true);
        }
        foreach (var c in idx.CustomRuleSets) {
            (c.Id, c.PayloadFile) = (FixId(c.Id), FixFile(c.PayloadFile, "json"));
            (c.ObjectGeneration, c.MetadataRevision, c.SourceRevision, c.ContentRevision) =
                (FixRev(c.ObjectGeneration), FixRev(c.MetadataRevision), FixRev(c.SourceRevision), FixRev(c.ContentRevision));
            if (c.ObjectGeneration > maxGen) maxGen = c.ObjectGeneration;
        }
        if (idx.NextObjectGeneration < maxGen + 1) (idx.NextObjectGeneration, ch) = (maxGen + 1, true);
        if ((idx.CustomNodes ??= []).Count > 0) { idx.CustomNodes = SanitizeCustomNodes(idx.CustomNodes, true, out var nc); ch |= nc; }
        if (idx.OwnedSystemProxyRestore is { } r && (r.Enable == null || r.Server == null || r.Override == null)) {
            (r.Enable, r.Server, r.Override, ch) = (r.Enable ?? new(), r.Server ?? new(), r.Override ?? new(), true);
        }
        if (idx.PendingUwpLoopbackSids != null && idx.PendingUwpLoopbackSids.Where(static s => !string.IsNullOrWhiteSpace(s))
            .Select(static s => s.Trim()).Where(static s => ModelNormalizers.ValidAppContainerSidRegex().IsMatch(s))
            .Distinct(SC.OrdinalIgnoreCase).ToList() is var next && !next.SequenceEqual(idx.PendingUwpLoopbackSids, SC.Ordinal))
            (idx.PendingUwpLoopbackSids, ch) = (next, true);
        var repairedActive = ResolveRestoredActiveSubId(idx.ActiveSub, idx.Subscriptions, static s => s.Id);
        if (!Eq(idx.ActiveSub, repairedActive)) (idx.ActiveSub, ch) = (repairedActive, true);
        return ch;
    }

    internal static List<CustomNodeRecord> SanitizeCustomNodes(IEnumerable<CustomNodeRecord>? raw, bool dedupeIds = false) =>
        SanitizeCustomNodes(raw, dedupeIds, out _);

    private static List<CustomNodeRecord> SanitizeCustomNodes(IEnumerable<CustomNodeRecord>? raw, bool dedupeIds, out bool changed) {
        changed = false;
        if (raw == null) return [];
        List<CustomNodeRecord> list = [];
        var seen = dedupeIds ? new HashSet<string>(SC.Ordinal) : null;
        foreach (var item in raw) {
            try {
                var norm = ValidateAndNormalizeCustomNode(item);
                if (seen != null && !seen.Add(norm.Id)) {
                    norm.Id = Guid.NewGuid().ToString();
                    norm.Node.CustomNodeId = norm.Id;
                    seen.Add(norm.Id);
                    changed = true;
                }
                list.Add(norm);
            } catch {
                changed = true;
            }
        }
        return list;
    }

    public static bool RepairSettings(AppSettings s) {
        var ch = false;
        T Fix<T>(T cur, T def, bool bad) {
            if (!bad) return cur;
            ch = true; return def;
        }
        T Norm<T>(T cur, T norm) => Fix(cur, norm, !EqualityComparer<T>.Default.Equals(cur, norm));
        string FixIn(string cur, string def, params ReadOnlySpan<string> ok) => Fix(cur, def, !ok.Contains(cur));
        static bool BadKey(string? x) => string.IsNullOrEmpty(x) || x.Length > 256 || x.IndexOfAny(['\r', '\n', ',']) >= 0;
        s.MixedPort = Fix(s.MixedPort, 7890, s.MixedPort is < 1 or > 65535);
        s.ClashApiPort = Fix(s.ClashApiPort, 9090, s.ClashApiPort is < 1 or > 65535);
        if (s.MixedPort == s.ClashApiPort) (s.MixedPort, s.ClashApiPort, ch) = (7890, 9090, true);
        s.LogLevel = Norm(s.LogLevel, AC.NormalizeLogLevel(s.LogLevel));
        s.DnsStrategy = FixIn(s.DnsStrategy, "prefer_ipv4", "prefer_ipv4", "prefer_ipv6", "ipv4_only", "ipv6_only");
        s.Language = FixIn(s.Language, "zh", "zh", "en");
        s.Theme = FixIn(s.Theme, "system", "dark", "light", "system");
        s.ClashMode = FixIn(s.ClashMode, "rule", "rule", "global", "direct", "block");
        s.SmartMode = FixIn(s.SmartMode, "balanced", "balanced", "latency", "stable");
        s.TunStack = Norm(s.TunStack, AC.NormalizeTunStack(s.TunStack));
        s.TunMtu = Norm(s.TunMtu, AC.NormalizeTunMtu(s.TunMtu));
        s.TunDnsMode = Norm(s.TunDnsMode, AC.NormalizeTunDnsMode(s.TunDnsMode));
        s.ControlMode = Norm(s.ControlMode, ControlConstants.NormalizeMode(s.ControlMode));
        s.DnsRemote = Fix(s.DnsRemote, AC.DefaultDnsRemote, !IsValidDnsAddress(s.DnsRemote));
        s.DnsLocal = Fix(s.DnsLocal, AC.DefaultDnsLocal, !IsValidDnsAddress(s.DnsLocal));
        s.TestUrl = Fix(s.TestUrl, AC.DefaultTestUrl,
            !IsHttpUrl(s.TestUrl) || EqI(s.TestUrl!.Trim(), "https://www.gstatic.com/generate_204"));
        void PruneMap(Dictionary<string, string> m, Func<string, string?, bool> bad) {
            foreach (var k in m.Keys.ToList()) if (bad(k, m[k])) { m.Remove(k); ch = true; }
        }
        void FixList(List<string>? cur, List<string> norm, Action<List<string>> assign) {
            if (cur != null && cur.SequenceEqual(norm, SC.Ordinal)) return;
            assign(norm); ch = true;
        }
        PruneMap(s.RuleOverrides ??= new(SC.Ordinal), static (_, v) => v is not ("source" or "proxy" or "direct" or "reject"));
        PruneMap(s.RuleGroupSelections ??= new(SC.Ordinal), static (k, v) => BadKey(k) || BadKey(v?.Trim()));
        FixList(s.SmartRegions, NormalizeSmartRegions(s.SmartRegions), v => s.SmartRegions = v);
        FixList(s.TunBypassCidrs, NormalizeTunBypassCidrs(s.TunBypassCidrs), v => s.TunBypassCidrs = v);
        FixList(s.TunBypassProcesses, NormalizeTunBypassProcesses(s.TunBypassProcesses), v => s.TunBypassProcesses = v);
        FixList(s.TunBypassDomains, NormalizeTunBypassDomains(s.TunBypassDomains), v => s.TunBypassDomains = v);
        string? normMain = null;
        if (!string.IsNullOrWhiteSpace(s.MainConfigYaml)) {
            var trimmed = SubscriptionService.NormalizeEditorLineEndings(s.MainConfigYaml).Trim();
            if (trimmed.Length > 0 && trimmed.Length <= CB.MaxMainConfigYamlChars) normMain = trimmed;
        }
        s.MainConfigYaml = Norm(s.MainConfigYaml, normMain);
        return ch;
    }

    public static bool TryNormalizeTunBypassCidr(string? raw, out string canonical) =>
        ModelNormalizers.TryNormalizeTunBypassCidr(raw, out canonical);
    public static List<string> NormalizeTunBypassCidrs(IEnumerable<string>? raw) =>
        ModelNormalizers.NormalizeTunBypassCidrs(raw);
    public static List<string> NormalizeTunBypassProcesses(IEnumerable<string>? raw) =>
        ModelNormalizers.NormalizeTunBypassProcesses(raw);
    public static List<string> NormalizeTunBypassDomains(IEnumerable<string>? raw) =>
        ModelNormalizers.NormalizeTunBypassDomains(raw);
    public static List<string> NormalizeSmartRegions(IEnumerable<string>? regions) =>
        NodeRegionDetector.NormalizeSmartRegions(regions);

    public static void ValidateSettingsCandidate(AppSettings s) {
        Arg(s.MixedPort is < 1 or > 65535, "Mixed proxy port must be between 1 and 65535.");
        Arg(s.ClashApiPort is < 1 or > 65535, "Clash API port must be between 1 and 65535.");
        Arg(s.MixedPort == s.ClashApiPort, "Mixed proxy port and Clash API port cannot be identical.");
        Arg(!IsValidDnsAddress(s.DnsRemote), "Invalid remote DNS server address.");
        Arg(!IsValidDnsAddress(s.DnsLocal), "Invalid local DNS server address.");
        Arg(!IsHttpUrl(s.TestUrl), "Latency test URL must be an http:// or https:// URL.");
        Arg(s.MainConfigYaml is { Length: > CB.MaxMainConfigYamlChars }, "Main configuration YAML exceeds 512 KB size limit.");
        RepairSettings(s);
    }

    public static bool IsValidDnsAddress(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Trim() is var s && !s.Any(char.IsWhiteSpace)
        && (((s.Contains('.') || s.Contains(':')) && IPAddress.TryParse(s, out _)) || (Uri.TryCreate(s, UriKind.Absolute, out var u)
            && !string.IsNullOrWhiteSpace(u.Host) && u.Scheme is "https" or "tls" or "h3" or "http3" or "tcp" or "udp"));

    private void CommitIndexLocked(bool preserveRecovery = false, bool skipBackupMirror = false) {
        var timed = EnableTransactionTimingForTest;
        var serT0 = timed ? Stopwatch.GetTimestamp() : 0L;
        var json = JsonSerializer.Serialize(_index, J.Default.AppStoreIndex);
        if (timed) t_lastSerializeMs += Stopwatch.GetElapsedTime(serT0).TotalMilliseconds;
        BeforePersistIndexHookForTest?.Invoke();
        var diskT0 = timed ? Stopwatch.GetTimestamp() : 0L;
        try {
            FileUtils.WriteTextAtomic(ConfigPath, json);
            Interlocked.Increment(ref _storeMutationVersion);
            if (preserveRecovery || (File.Exists(RecoveryMarkerPath) && _index.Subscriptions.Count == 0)) return;
            if (skipBackupMirror && !IsBackupDegraded && File.Exists(ConfigBackupPath)) return;
            try {
                FileUtils.WriteTextAtomic(ConfigBackupPath, json);
                _backupReferencedFiles = CollectReferencedPayloadFiles(_index);
                IsBackupDegraded = false;
                FileUtils.TryDelete(RecoveryMarkerPath);
            } catch {
                IsBackupDegraded = true;
            }
        } finally {
            if (timed) t_lastDiskWriteMs += Stopwatch.GetElapsedTime(diskT0).TotalMilliseconds;
        }
    }

    private static Dictionary<string, List<string>> SanitizeHosts(Dictionary<string, List<string>>? src) {
        Dictionary<string, List<string>> dst = new(SC.Ordinal);
        if (src != null)
            foreach (var (k, v) in src)
                if (!string.IsNullOrWhiteSpace(k) && v?.Where(static x => !string.IsNullOrWhiteSpace(x))
                    .Select(static x => x.Trim()).ToList() is { Count: > 0 } c)
                    dst[k.Trim()] = c;
        return dst;
    }

    internal static SubscriptionPayload NormalizePayloadFields(SubscriptionPayload? payload) {
        payload ??= new();
        payload.Nodes = [.. (payload.Nodes ?? []).OfType<ProxyNode>()];
        payload.PolicyGroups = [.. (payload.PolicyGroups ?? []).OfType<PolicyGroup>()];
        payload.ClashRules = [.. (payload.ClashRules ?? []).Where(static r => !string.IsNullOrWhiteSpace(r))];
        payload.ClashRuleProviders = ModelCloneHelpers.CloneDict(payload.ClashRuleProviders, static v => v);
        payload.ClashProxyProviders = ProxyProviderValidator.NormalizeProxyProviders(payload.ClashProxyProviders);
        payload.ClashHosts = SanitizeHosts(payload.ClashHosts);
        return payload;
    }

    private bool IsPayloadProtectedLocked(string? fileName, HashSet<string>? journalProtected = null, bool journalReadable = true) {
        if (string.IsNullOrEmpty(fileName)) return false;
        if (_pinnedSnapshotFiles.ContainsKey(fileName) || _backupReferencedFiles.Contains(fileName) || !journalReadable) return true;
        if (journalProtected != null) return journalProtected.Contains(fileName);
        return !TransactionJournal.TryGetProtectedPayloadFiles(RootDirectory, out var jp) || jp.Contains(fileName);
    }

    private void PinSnapshotFileLocked(string? fileName, List<string> pinned) {
        if (!IsValidPayloadFileName(fileName)) return;
        _pinnedSnapshotFiles[fileName!] = _pinnedSnapshotFiles.GetValueOrDefault(fileName!) + 1;
        pinned.Add(fileName!);
    }

    private void UnpinSnapshotFilesLocked(List<string> pinned) {
        List<string>? released = null;
        foreach (var f in pinned) {
            if (!_pinnedSnapshotFiles.TryGetValue(f, out var cnt)) continue;
            if (cnt <= 1) { _pinnedSnapshotFiles.Remove(f); (released ??= []).Add(f); } else _pinnedSnapshotFiles[f] = cnt - 1;
        }
        if (released == null || (_deferredProfileDeletes.Count == 0 && _deferredRuleDeletes.Count == 0)) return;
        var jOk = TransactionJournal.TryGetProtectedPayloadFiles(RootDirectory, out var jp);
        foreach (var f in released) {
            if (_deferredProfileDeletes.Remove(f) && !_index.Subscriptions.Any(s => EqI(s.DataFile, f) || EqI(s.RawFile, f)))
                DeletePayloadLocked(ProfilesDirectory, f, jp, jOk);
            if (_deferredRuleDeletes.Remove(f) && !_index.CustomRuleSets.Any(c => EqI(c.PayloadFile, f)))
                DeletePayloadLocked(RemoteRulesDirectory, f, jp, jOk);
        }
    }

    private void PruneOrphanPayloadsLocked() {
        if (File.Exists(RecoveryMarkerPath)) return;
        if (!TransactionJournal.TryGetProtectedPayloadFiles(RootDirectory, out var journalProtected)) return;
        void Clean(string dir, IEnumerable<string?> active, HashSet<string> deferred) {
            if (!Directory.Exists(dir)) return;
            var keep = active.Concat(_backupReferencedFiles).Concat(journalProtected)
                .Where(static f => !string.IsNullOrEmpty(f))
                .SelectMany(static f => new[] { f!, f + ".bak" }).ToHashSet(SC.OrdinalIgnoreCase);
            foreach (var p in Directory.EnumerateFiles(dir)) {
                var fn = Path.GetFileName(p);
                if (keep.Contains(fn)) continue;
                if (_pinnedSnapshotFiles.ContainsKey(fn)) { deferred.Add(fn); continue; }
                if (fn.EndsWith(".bak", IC) && _pinnedSnapshotFiles.ContainsKey(fn[..^4])) continue;
                FileUtils.TryDelete(p);
            }
        }
        Clean(ProfilesDirectory, _index.Subscriptions.SelectMany(static s => new[] { s.DataFile, s.RawFile }), _deferredProfileDeletes);
        Clean(RemoteRulesDirectory, _index.CustomRuleSets.Select(static c => c.PayloadFile), _deferredRuleDeletes);
    }

    private static bool FileHasDigest(string path, string digest) {
        try { return File.Exists(path) && EqI(FileUtils.Sha256File(path), digest); } catch { return false; }
    }

    private string StagePayloadBytesLocked(string dir, string id, string? cur, byte[] bytes, string ext, bool forceUnique = false) {
        Directory.CreateDirectory(dir);
        var digest = FileUtils.Sha256Hex(bytes);
        if (!forceUnique && IsValidPayloadFileName(cur, ext) && FileHasDigest(Path.Combine(dir, cur!), digest)) return cur!;
        var plain = $"{SafeId(id)}.{ext}";
        var name = !forceUnique && string.IsNullOrEmpty(cur) && !IsPayloadProtectedLocked(plain)
            ? plain : $"{SafeId(id)}-{digest[..24]}.{ext}";
        var target = Path.Combine(dir, name);
        if (!FileHasDigest(target, digest)) FileUtils.WriteBytesAtomic(target, bytes);
        return name;
    }

    private string StageJsonLocked<T>(string dir, string id, string? cur, T val, JsonTypeInfo<T> ti, bool forceUnique = false) =>
        StagePayloadBytesLocked(dir, id, cur, JsonSerializer.SerializeToUtf8Bytes(val, ti), "json", forceUnique);

    private (SubscriptionPayload Payload, string DataFile, string? RawFile) StageSubscriptionPayload(
        HydratedSubscription sub, string? oldData, string? oldRaw,
        bool forceUnique = false, HashSet<string>? preserveFiles = null) {
        var payload = sub.ToPayload(sub.ClashDns != null || sub.ClashHosts.Count > 0 || !EqI(sub.Format, "clash"));
        payload.ClashHosts = SanitizeHosts(sub.ClashHosts);
        payload.ClashDns = sub.ClashDns?.Clone();
        payload.ClashProxyProviders = ProxyProviderValidator.NormalizeProxyProviders(sub.ClashProxyProviders);
        var dataFile = StageJsonLocked(ProfilesDirectory, sub.Id, oldData, payload, J.Compact.SubscriptionPayload, forceUnique);
        try {
            var rawFile = sub.Raw == null ? oldRaw : sub.Raw.Length == 0 ? null
                : StagePayloadBytesLocked(ProfilesDirectory, sub.Id, oldRaw, Encoding.UTF8.GetBytes(sub.Raw), "raw", forceUnique);
            return (payload, dataFile, rawFile);
        } catch {
            if (!forceUnique || (preserveFiles != null && !preserveFiles.Contains(dataFile)))
                CleanupStagedFileLocked(ProfilesDirectory, oldData, dataFile);
            throw;
        }
    }

    private void DeletePayloadLocked(
        string dir, string? fileName, HashSet<string>? journalProtected = null, bool journalReadable = true) {
        if (!IsValidPayloadFileName(fileName)) return;
        if (_pinnedSnapshotFiles.ContainsKey(fileName!)) {
            if (EqI(dir, ProfilesDirectory)) _deferredProfileDeletes.Add(fileName!);
            else if (EqI(dir, RemoteRulesDirectory)) _deferredRuleDeletes.Add(fileName!);
            return;
        }
        if (IsPayloadProtectedLocked(fileName, journalProtected, journalReadable)) return;
        var p = Path.Combine(dir, fileName!);
        FileUtils.TryDelete(p);
        FileUtils.TryDelete(p + ".bak");
    }

    private void CleanupStagedFileLocked(
        string dir, string? oldFile, string? newFile, HashSet<string>? journalProtected = null, bool journalReadable = true) {
        if (!string.IsNullOrEmpty(newFile) && !EqI(newFile, oldFile))
            DeletePayloadLocked(dir, newFile, journalProtected, journalReadable);
    }

    private void CleanupStagedSubscriptionFilesLocked(string? oldData, string? newData, string? oldRaw, string? newRaw) {
        var jOk = TransactionJournal.TryGetProtectedPayloadFiles(RootDirectory, out var jp);
        CleanupStagedFileLocked(ProfilesDirectory, oldData, newData, jp, jOk);
        CleanupStagedFileLocked(ProfilesDirectory, oldRaw, newRaw, jp, jOk);
    }

    private void RetirePayloadFileLocked(
        string dir, string? oldFile, string? newFile, HashSet<string>? journalProtected = null, bool journalReadable = true) {
        if (!IsValidPayloadFileName(oldFile) || EqI(oldFile, newFile) || Path.Combine(dir, oldFile!) is var op && !File.Exists(op))
            return;
        if (IsValidPayloadFileName(newFile)) {
            try { File.Copy(op, Path.Combine(dir, newFile! + ".bak"), true); } catch { return; }
        }
        DeletePayloadLocked(dir, oldFile, journalProtected, journalReadable);
    }

    private void RetireSubscriptionFilesPostCommitLocked(
        string? oldData, string? newData, string? oldRaw, string? newRaw, bool retireRaw) =>
        TryPostCommit(() => {
            var jOk = TransactionJournal.TryGetProtectedPayloadFiles(RootDirectory, out var jp);
            RetirePayloadFileLocked(ProfilesDirectory, oldData, newData, jp, jOk);
            if (retireRaw) RetirePayloadFileLocked(ProfilesDirectory, oldRaw, newRaw, jp, jOk);
        });

    private static T? ReadWithBackup<T>(string dir, string? fileName, string ext, Func<string, T?> reader) where T : class {
        if (!IsValidPayloadFileName(fileName, ext)) return null;
        static T? TryRead(Func<string, T?> fn, string p) { try { return fn(p); } catch { return null; } }
        var primary = Path.Combine(dir, fileName!);
        if (File.Exists(primary) && TryRead(reader, primary) is { } parsed) return parsed;
        if (primary + ".bak" is var bak && File.Exists(bak) && TryRead(reader, bak) is { } bakParsed) {
            try { File.Copy(bak, primary, true); } catch { }
            return bakParsed;
        }
        return null;
    }

    private T? ReadJsonPayload<T>(string dir, string? fileName, JsonTypeInfo<T> ti) where T : class {
        if (EqI(dir, RemoteRulesDirectory)) Interlocked.Increment(ref _remoteRuleSetReadCountForTest);
        return ReadWithBackup(dir, fileName, "json", p => {
            using var fs = File.OpenRead(p); return JsonSerializer.Deserialize(fs, ti);
        });
    }
    private static string? ReadRawPayload(string dir, string? fileName) => ReadWithBackup(dir, fileName, "raw", File.ReadAllText);

    private static RefreshCommitStatus ValidateEntryRefreshStamp(
        long actualGen, long expectedGen, long actualContentRev, long expectedContentRev,
        long? actualSourceRev = null, long? expectedSourceRev = null, bool sourceFieldsMatch = true) {
        if (actualGen != expectedGen) return RefreshCommitStatus.Replaced;
        if ((expectedSourceRev.HasValue && actualSourceRev != expectedSourceRev.Value) || !sourceFieldsMatch)
            return RefreshCommitStatus.SourceChanged;
        return actualContentRev != expectedContentRev ? RefreshCommitStatus.ContentSuperseded : RefreshCommitStatus.Committed;
    }

    // --- Atomic State Stamps & Snapshots ---
    private StoreStateStamp ReadStateStampLocked() =>
        new(Volatile.Read(ref _storeEpoch), Volatile.Read(ref _storeMutationVersion), Volatile.Read(ref _customNodesVersion));
    public StoreStateStamp GetStateVersionStamp() { lock (_gate) return ReadStateStampLocked(); }

    public StoreDesiredInputsSnapshot CaptureDesiredStateInputs() {
        BeforeSnapshotLockHookForTest?.Invoke();
        lock (_gate) {
            InsideSnapshotLockHookForTest?.Invoke();
            var idx = _index;
            var activeId = idx.ActiveSub;
            var activeMeta = !string.IsNullOrWhiteSpace(activeId) && idx.Subscriptions.FirstOrDefault(s => s.Id == activeId) is { } sub
                ? ToMetadataCopy(sub) : null;
            var hasCustom = idx.CustomNodes.Any(static c => c.Enabled);
            List<EnabledRuleSetStamp> stamps = [];
            foreach (var c in idx.CustomRuleSets)
                if (c.Enabled) stamps.Add(new(c.Id, c.ObjectGeneration, c.ContentRevision, c.Target));
            return new(
                ReadStateStampLocked(), idx.LocalRulesRevision, idx.SettingsRevision, idx.SelectionRevision,
                activeId, activeMeta, hasCustom, stamps, idx.Settings.Clone(), idx.Selected, idx.ManagedNodeOverride?.Clone());
        }
    }

    public StoreConfigBuildSnapshot CaptureConfigBuildSnapshot(
        HydratedSubscription? candidateActiveSub = null, AppSettings? candidateSettings = null,
        string? candidateSelectedNode = null, ManagedNodeOverride? candidatePinOverride = null,
        bool useExplicitPin = false, bool clearActiveSub = false) {
        var timed = EnableTransactionTimingForTest;
        double lockWaitMs = 0, lockHoldMs = 0;
        StoreStateStamp stamp = default;
        long localRulesRev = 0, settingsRev = 0, selectionRev = 0;
        string? activeSubId = null, selectedNode = null;
        SubscriptionMetadata? activeSubMeta = null;
        HydratedSubscription? activeSub = candidateActiveSub, hydratedForCache = null;
        SubscriptionIndexEntry? activeSubToHydrate = null;
        List<CustomNodeRecord> enabledCustomNodes;
        List<LocalRuleRecord> localRules;
        List<CustomRuleSetIndexEntry> enabledCrsEntries;
        List<EnabledRuleSetStamp> enabledCrsStamps;
        AppSettings settings;
        ManagedNodeOverride? nodeOverride;
        List<string>? pinnedFiles = null;

        try {
            BeforeSnapshotLockHookForTest?.Invoke();
            var waitT0 = timed ? Stopwatch.GetTimestamp() : 0L;
            lock (_gate) {
                var lockT0 = timed ? Stopwatch.GetTimestamp() : 0L;
                if (timed) lockWaitMs = Stopwatch.GetElapsedTime(waitT0, lockT0).TotalMilliseconds;
                try {
                    InsideSnapshotLockHookForTest?.Invoke();
                    var idx = _index;
                    stamp = ReadStateStampLocked();
                    localRulesRev = idx.LocalRulesRevision;
                    settingsRev = idx.SettingsRevision;
                    selectionRev = idx.SelectionRevision;
                    activeSubId = clearActiveSub ? null : idx.ActiveSub;
                    var activeEntry = !string.IsNullOrWhiteSpace(activeSubId)
                        ? idx.Subscriptions.FirstOrDefault(s => s.Id == activeSubId) : null;
                    activeSubMeta = activeEntry != null ? ToMetadataCopy(activeEntry) : null;
                    if (clearActiveSub) activeSub = null;
                    else if (candidateActiveSub == null && activeEntry != null) {
                        if (_cachedProfile?.Id == activeEntry.Id) activeSub = _cachedProfile.Value.Sub.Clone(false);
                        else {
                            activeSubToHydrate = CloneSubEntry(activeEntry);
                            pinnedFiles ??= [];
                            PinSnapshotFileLocked(activeEntry.DataFile, pinnedFiles);
                            PinSnapshotFileLocked(activeEntry.RawFile, pinnedFiles);
                        }
                    }
                    enabledCustomNodes = [];
                    foreach (var c in idx.CustomNodes) if (c.Enabled) enabledCustomNodes.Add(c.Clone());
                    localRules = new List<LocalRuleRecord>(idx.LocalRules.Count);
                    foreach (var r in idx.LocalRules) localRules.Add(r.Clone());
                    enabledCrsEntries = [];
                    enabledCrsStamps = [];
                    foreach (var c in idx.CustomRuleSets) {
                        if (!c.Enabled) continue;
                        enabledCrsEntries.Add(CloneCrsEntry(c));
                        enabledCrsStamps.Add(new(c.Id, c.ObjectGeneration, c.ContentRevision, c.Target));
                        if (IsValidPayloadFileName(c.PayloadFile, "json")) {
                            pinnedFiles ??= [];
                            PinSnapshotFileLocked(c.PayloadFile, pinnedFiles);
                        }
                    }
                    settings = (candidateSettings ?? idx.Settings).Clone();
                    selectedNode = candidateSelectedNode ?? idx.Selected;
                    nodeOverride = useExplicitPin ? candidatePinOverride?.Clone() : idx.ManagedNodeOverride?.Clone();
                } finally {
                    if (timed) lockHoldMs = Stopwatch.GetElapsedTime(lockT0).TotalMilliseconds;
                }
            }

            AfterSnapshotLockBeforeHydrateHookForTest?.Invoke();

            if (activeSubToHydrate != null) {
                var payload = ReadNormalizedPayload(activeSubToHydrate, null);
                if (NeedsDnsBackfill(payload, activeSubToHydrate) && !string.IsNullOrEmpty(activeSubToHydrate.RawFile)
                    && ReadRawPayload(ProfilesDirectory, activeSubToHydrate.RawFile) is { Length: > 0 } src)
                    MergeHostsAndDnsFromRaw(payload, src);
                activeSub = HydrateEntry(activeSubToHydrate, payload, null);
                hydratedForCache = activeSub;
            }

            var enabledRuleSets = new List<HydratedCustomRuleSet>(enabledCrsEntries.Count);
            foreach (var e in enabledCrsEntries) {
                var rules = ReadJsonPayload(RemoteRulesDirectory, e.PayloadFile, J.Default.CustomRuleSetPayload)?.Rules ?? [];
                enabledRuleSets.Add(HydrateCrsEntry(e, rules));
            }

            return new(
                stamp, localRulesRev, settingsRev, selectionRev, activeSubId, activeSubMeta, activeSub,
                enabledCustomNodes, localRules, enabledRuleSets, enabledCrsStamps,
                settings, selectedNode, nodeOverride, lockWaitMs, lockHoldMs);
        } finally {
            if (pinnedFiles is { Count: > 0 } || hydratedForCache != null) {
                lock (_gate) {
                    if (hydratedForCache != null && activeSubToHydrate != null
                        && _cachedProfile?.Id != activeSubToHydrate.Id
                        && Volatile.Read(ref _storeEpoch) == stamp.StoreEpoch
                        && _index.Subscriptions.FirstOrDefault(s => s.Id == activeSubToHydrate.Id) is { } cur
                        && cur.ObjectGeneration == activeSubToHydrate.ObjectGeneration
                        && cur.MetadataRevision == activeSubToHydrate.MetadataRevision
                        && cur.ContentRevision == activeSubToHydrate.ContentRevision
                        && EqI(cur.DataFile, activeSubToHydrate.DataFile)
                        && EqI(cur.RawFile, activeSubToHydrate.RawFile))
                        _cachedProfile = (activeSubToHydrate.Id, hydratedForCache.Clone(false));
                    if (pinnedFiles is { Count: > 0 }) UnpinSnapshotFilesLocked(pinnedFiles);
                }
            }
        }
    }

    public StoreActiveProfileSnapshot CaptureActiveProfileSnapshot() {
        StoreStateStamp stamp = default;
        string? activeSubId = null;
        HydratedSubscription? activeSub = null, hydratedForCache = null;
        SubscriptionIndexEntry? activeSubToHydrate = null;
        List<CustomNodeRecord> enabledCustomNodes;
        List<string>? pinnedFiles = null;

        try {
            BeforeSnapshotLockHookForTest?.Invoke();
            lock (_gate) {
                InsideSnapshotLockHookForTest?.Invoke();
                var idx = _index;
                stamp = ReadStateStampLocked();
                activeSubId = idx.ActiveSub;
                var activeEntry = !string.IsNullOrWhiteSpace(activeSubId)
                    ? idx.Subscriptions.FirstOrDefault(s => s.Id == activeSubId) : null;
                if (activeEntry != null) {
                    if (_cachedProfile?.Id == activeEntry.Id) {
                        Interlocked.Increment(ref _subscriptionCacheCloneCountForTest);
                        activeSub = _cachedProfile.Value.Sub.Clone(false);
                    } else {
                        activeSubToHydrate = CloneSubEntry(activeEntry);
                        pinnedFiles = new List<string>(2);
                        PinSnapshotFileLocked(activeEntry.DataFile, pinnedFiles);
                        PinSnapshotFileLocked(activeEntry.RawFile, pinnedFiles);
                    }
                }
                enabledCustomNodes = [];
                foreach (var c in idx.CustomNodes) if (c.Enabled) enabledCustomNodes.Add(c.Clone());
            }

            AfterSnapshotLockBeforeHydrateHookForTest?.Invoke();

            if (activeSubToHydrate != null) {
                var payload = ReadNormalizedPayload(activeSubToHydrate, null);
                if (NeedsDnsBackfill(payload, activeSubToHydrate) && !string.IsNullOrEmpty(activeSubToHydrate.RawFile)
                    && ReadRawPayload(ProfilesDirectory, activeSubToHydrate.RawFile) is { Length: > 0 } src)
                    MergeHostsAndDnsFromRaw(payload, src);
                activeSub = HydrateEntry(activeSubToHydrate, payload, null);
                hydratedForCache = activeSub;
            }

            return new(stamp, activeSubId, activeSub, enabledCustomNodes);
        } finally {
            if (pinnedFiles is { Count: > 0 } || hydratedForCache != null) {
                lock (_gate) {
                    if (hydratedForCache != null && activeSubToHydrate != null
                        && _cachedProfile?.Id != activeSubToHydrate.Id
                        && Volatile.Read(ref _storeEpoch) == stamp.StoreEpoch
                        && _index.Subscriptions.FirstOrDefault(s => s.Id == activeSubToHydrate.Id) is { } cur
                        && cur.ObjectGeneration == activeSubToHydrate.ObjectGeneration
                        && cur.MetadataRevision == activeSubToHydrate.MetadataRevision
                        && cur.ContentRevision == activeSubToHydrate.ContentRevision
                        && EqI(cur.DataFile, activeSubToHydrate.DataFile)
                        && EqI(cur.RawFile, activeSubToHydrate.RawFile))
                        _cachedProfile = (activeSubToHydrate.Id, hydratedForCache.Clone(false));
                    if (pinnedFiles is { Count: > 0 }) UnpinSnapshotFilesLocked(pinnedFiles);
                }
            }
        }
    }

    // --- Settings & Session State ---
    public AppSettings GetSettings() => WithLock(static i => i.Settings.Clone());
    public AppSettings UpdateSettings(Action<AppSettings> mutate) {
        AppSettings committed = null!;
        var mainConfigChanged = false;
        CommitFast(
            i => {
                var cand = i.Settings.Clone();
                mutate(cand);
                ValidateSettingsCandidate(cand);
                var prev = (i.Settings, i.SettingsRevision);
                mainConfigChanged = !Eq(prev.Settings.MainConfigYaml, cand.MainConfigYaml);
                (i.Settings, i.SettingsRevision) = (cand, prev.SettingsRevision + 1);
                return (true, prev);
            },
            static (i, prev) => (i.Settings, i.SettingsRevision) = prev,
            onCommittedLocked: i => {
                if (mainConfigChanged) Interlocked.Increment(ref _secretMaterialVersion);
                SyncScalarSettingsLocked();
                committed = i.Settings.Clone();
            });
        return committed;
    }
    public string? ActiveSubId {
        get => WithLock(static i => i.ActiveSub);
        internal set => CommitFast(
            i => {
                var p = (i.ActiveSub, i.SelectionRevision);
                (i.ActiveSub, i.SelectionRevision) = (value, p.SelectionRevision + 1);
                return (true, p);
            },
            static (i, p) => (i.ActiveSub, i.SelectionRevision) = p);
    }
    public string? SelectedNode {
        get => WithLock(static i => i.Selected);
        set => CommitFast(
            i => {
                var p = (i.Selected, i.SelectionRevision);
                (i.Selected, i.SelectionRevision) = (value, p.SelectionRevision + 1);
                return (true, p);
            },
            static (i, p) => (i.Selected, i.SelectionRevision) = p);
    }
    public bool LastRunning {
        get => WithLock(static i => i.LastRunning);
        set => CommitFast(
            i => { var prev = i.LastRunning; if (prev == value) return (false, prev); i.LastRunning = value; return (true, prev); },
            static (i, prev) => i.LastRunning = prev, skipBackupMirror: true);
    }
    public (string? Server, ProxyRegistrySnapshot? Restore) GetSystemProxyOwnership() =>
        WithLock(static i => (i.OwnedSystemProxyServer, CloneProxySnapshot(i.OwnedSystemProxyRestore)));
    public void SetSystemProxyOwnership(string? server, ProxyRegistrySnapshot? restore) => CommitFast(
        i => {
            var p = (i.OwnedSystemProxyServer, i.OwnedSystemProxyRestore);
            (i.OwnedSystemProxyServer, i.OwnedSystemProxyRestore) = (server, CloneProxySnapshot(restore));
            return (true, p);
        },
        static (i, p) => (i.OwnedSystemProxyServer, i.OwnedSystemProxyRestore) = p);
    public List<string>? GetPendingUwpSids() => WithLock(static i => i.PendingUwpLoopbackSids?.ToList());
    public void SetPendingUwpSids(List<string>? sids) => CommitFast(
        i => { var prev = i.PendingUwpLoopbackSids; i.PendingUwpLoopbackSids = sids?.ToList(); return (true, prev); },
        static (i, prev) => i.PendingUwpLoopbackSids = prev);
    public ManagedNodeOverride? GetNodeOverride() => WithLock(static i => i.ManagedNodeOverride?.Clone());
    public void SetNodeOverride(ManagedNodeOverride? value) => CommitFast(
        i => {
            var p = (i.ManagedNodeOverride, i.SelectionRevision);
            (i.ManagedNodeOverride, i.SelectionRevision) = (value?.Clone(), p.SelectionRevision + 1);
            return (true, p);
        },
        static (i, p) => (i.ManagedNodeOverride, i.SelectionRevision) = p);
    public void CommitProfileActivation(string? activeSubId, bool clearIncompatibleOverride = true) => CommitFast(
        i => {
            if (activeSubId != null && i.Subscriptions.All(s => s.Id != activeSubId))
                throw new KeyNotFoundException($"Profile '{activeSubId}' not found.");
            var p = (i.ActiveSub, i.ManagedNodeOverride, i.SelectionRevision);
            i.ActiveSub = activeSubId;
            if (clearIncompatibleOverride && i.ManagedNodeOverride is { } ov
                && (string.IsNullOrEmpty(activeSubId) || string.IsNullOrEmpty(ov.ProfileId) || !Eq(ov.ProfileId, activeSubId)))
                i.ManagedNodeOverride = null;
            i.SelectionRevision = p.SelectionRevision + 1;
            return (true, p);
        },
        static (i, p) => (i.ActiveSub, i.ManagedNodeOverride, i.SelectionRevision) = p);
    public void CommitRoutingSelection(string? selectedNode, ManagedNodeOverride? nodeOverride, bool updateOverride = false) => CommitFast(
        i => {
            var p = (i.Selected, i.ManagedNodeOverride, i.SelectionRevision);
            i.Selected = selectedNode;
            if (updateOverride) i.ManagedNodeOverride = nodeOverride?.Clone();
            i.SelectionRevision = p.SelectionRevision + 1;
            return (true, p);
        },
        static (i, p) => (i.Selected, i.ManagedNodeOverride, i.SelectionRevision) = p);
    public (long UpdatedAt, long AttemptedAt) GetGeoTimestamps() => WithLock(static i => (i.GeoUpdatedAt, i.GeoAttemptedAt));
    public void SetGeoTimestamps(long? updatedAt = null, long? attemptedAt = null) => CommitFast(
        i => {
            var p = (i.GeoUpdatedAt, i.GeoAttemptedAt);
            var (nu, na) = (updatedAt ?? p.GeoUpdatedAt, attemptedAt ?? p.GeoAttemptedAt);
            if (nu == p.GeoUpdatedAt && na == p.GeoAttemptedAt) return (false, p);
            (i.GeoUpdatedAt, i.GeoAttemptedAt) = (nu, na);
            return (true, p);
        },
        static (i, p) => (i.GeoUpdatedAt, i.GeoAttemptedAt) = p, skipBackupMirror: true);
    public string? GetLastSeenAppVersion() => WithLock(static i => i.LastSeenAppVersion);
    public void SetLastSeenAppVersion(string? version) => CommitFast(
        i => {
            var n = AC.NormalizeVersionString(version);
            var prev = i.LastSeenAppVersion;
            if (Eq(prev, n)) return (false, prev);
            i.LastSeenAppVersion = n;
            return (true, prev);
        },
        static (i, prev) => i.LastSeenAppVersion = prev, skipBackupMirror: true);
    private static ProxyRegistrySnapshot? CloneProxySnapshot(ProxyRegistrySnapshot? s) => s == null ? null : new() {
        OwnedServer = s.OwnedServer,
        Enable = new() { Exists = s.Enable?.Exists ?? false, Value = s.Enable?.Value },
        Server = new() { Exists = s.Server?.Exists ?? false, Value = s.Server?.Value },
        Override = new() { Exists = s.Override?.Exists ?? false, Value = s.Override?.Value }
    };

    // --- Subscriptions ---
    private static SubscriptionMetadata ToMetadataCopy(SubscriptionIndexEntry s, bool canRollback = false) {
        var m = new SubscriptionMetadata();
        s.CopyMetadataTo(m);
        m.CanRollback = canRollback;
        return m;
    }

    private static HydratedSubscription HydrateEntry(SubscriptionIndexEntry e, SubscriptionPayload p, string? raw) {
        HydratedSubscription h = new() {
            Nodes = p.Nodes, PolicyGroups = p.PolicyGroups, ClashRules = p.ClashRules,
            ClashRuleProviders = p.ClashRuleProviders, ClashProxyProviders = p.ClashProxyProviders,
            ClashHosts = p.ClashHosts, ClashDns = p.ClashDns, Raw = raw
        };
        e.CopyMetadataTo(h);
        h.NodeCount = p.Nodes.Count;
        h.ProviderCount = p.ClashProxyProviders.Count;
        return h;
    }

    private static bool NeedsDnsBackfill(SubscriptionPayload payload, SubscriptionIndexEntry entry) =>
        (!payload.DnsChecked || payload.DnsSchemaVersion < SubscriptionPayload.CurrentDnsSchemaVersion) && EqI(entry.Format, "clash");

    private static void MergeHostsAndDnsFromRaw(SubscriptionPayload payload, string src) {
        if (!ClashYamlParser.HasTopLevelHostsOrDns(src)
            && ShareLinkParser.TryDecodeCompactBase64(src.TrimStart('\uFEFF'), 12, out var dec, true)
            && ClashYamlParser.HasTopLevelHostsOrDns(dec))
            src = dec;
        var (hosts, dns) = ClashYamlParser.ParseHostsAndDns(src);
        if (hosts.Count > 0) payload.ClashHosts = hosts;
        if (dns != null) payload.ClashDns = dns;
    }

    public List<SubscriptionMetadata> ListSubscriptions(Func<string, bool>? canRollbackPredicate = null) =>
        WithLock(i => i.Subscriptions.Select(s => ToMetadataCopy(s, canRollbackPredicate?.Invoke(s.Id) ?? false)).ToList());

    internal (IReadOnlyList<(string Id, string Name)> Subscriptions, IReadOnlyList<string> CustomRuleSets)
        GetDueAutoUpdateTargets(long nowUnixMs) {
        bool Due(int m, string? u, long up, long a) => m > 0 && !string.IsNullOrEmpty(u) && nowUnixMs - Math.Max(up, a) >= m * 60_000L;
        return WithLock(idx => (
            (IReadOnlyList<(string, string)>)[.. idx.Subscriptions
                .Where(s => Due(s.AutoUpdateMinutes, s.Url, s.UpdatedAt, s.AutoUpdateLastAttemptAt))
                .Select(static s => (s.Id, s.Name))],
            (IReadOnlyList<string>)[.. idx.CustomRuleSets
                .Where(c => Due(c.AutoUpdateMinutes, c.Url, c.UpdatedAt, c.AutoUpdateLastAttemptAt))
                .Select(static c => c.Id)]));
    }

    public SubscriptionMetadata? GetSubscriptionMetadata(string? id) => string.IsNullOrWhiteSpace(id) ? null
        : WithLock(i => i.Subscriptions.FirstOrDefault(x => x.Id == id) is { } s ? ToMetadataCopy(s) : null);

    public List<FallbackNodeEntry> GetSubscriptionFallbackNodes(string? id) => string.IsNullOrWhiteSpace(id) ? []
        : WithLock<List<FallbackNodeEntry>>(i => i.Subscriptions.FirstOrDefault(x => x.Id == id)?.FallbackNodes is { Count: > 0 } fb
            ? [.. fb.Select(static f => f.Clone())] : []);

    public void SetSubscriptionFallbackNodes(string id, IReadOnlyList<FallbackNodeEntry>? entries) => Transact(i => {
        var e = FindSubOrThrow(i, id);
        e.FallbackNodes = SanitizeFallbackNodes(entries);
        e.MetadataRevision++;
        CommitIndexLocked();
        if (_cachedProfile?.Id == id) _cachedProfile = null;
    });

    public (string Name, string Raw)? GetSubscriptionNameAndRaw(string? id) => string.IsNullOrWhiteSpace(id) ? null
        : WithLock(i => i.Subscriptions.FirstOrDefault(s => s.Id == id) is { } e ? (e.Name, e.RawFile) : ((string, string?)?)null)
            is { } f ? (f.Item1, ReadRawPayload(ProfilesDirectory, f.Item2) ?? "") : null;

    public static List<FallbackNodeEntry>? SanitizeFallbackNodes(IEnumerable<FallbackNodeEntry>? raw) {
        if (raw == null) return null;
        List<FallbackNodeEntry> res = [];
        HashSet<string> names = new(SC.Ordinal), fps = new(SC.Ordinal);
        foreach (var item in raw.Where(static x => x != null && !string.IsNullOrWhiteSpace(x.Name))) {
            var name = item.Name.Trim() is var n && n.Length > 512 ? n[..512] : n;
            var fp = string.IsNullOrWhiteSpace(item.Fingerprint) ? null
                : item.Fingerprint.Trim() is var f && f.Length > 128 ? f[..128] : f;
            if (names.Add(name) && (fp == null || fps.Add(fp))) res.Add(new() { Name = name, Fingerprint = fp });
            if (res.Count >= 64) break;
        }
        return res.Count > 0 ? res : null;
    }

    private static bool FallbackListsEqual(List<FallbackNodeEntry>? a, List<FallbackNodeEntry>? b) =>
        (a == null && b == null) || (a != null && b != null && a.Count == b.Count && a.Zip(b).All(static p =>
            p.First != null && p.Second != null && Eq(p.First.Name, p.Second.Name) && Eq(p.First.Fingerprint, p.Second.Fingerprint)));

    private SubscriptionPayload ReadNormalizedPayload(SubscriptionIndexEntry entry, string? preloadedRaw) {
        var payload = ReadJsonPayload(ProfilesDirectory, entry.DataFile, J.Default.SubscriptionPayload);
        if (payload == null && (preloadedRaw ?? ReadRawPayload(ProfilesDirectory, entry.RawFile)) is { Length: > 0 } rawFb) {
            try {
                var p = SubscriptionService.ParseContent(rawFb);
                payload = new() {
                    Nodes = p.Nodes, PolicyGroups = p.PolicyGroups, ClashRules = p.ClashRules, ClashHosts = p.ClashHosts,
                    ClashRuleProviders = p.ClashRuleProviders, ClashProxyProviders = p.ClashProxyProviders, ClashDns = p.ClashDns
                };
            } catch { }
        }
        return NormalizePayloadFields(payload);
    }

    public bool TryGetCachedSubscriptionRuleCount(string? id, out int count) {
        if (string.IsNullOrWhiteSpace(id)) { count = 0; return false; }
        lock (_gate) {
            if (_cachedProfile is { } cached && Eq(cached.Id, id)) {
                count = cached.Sub.ClashRules?.Count ?? 0;
                return true;
            }
        }
        count = 0;
        return false;
    }

    private T ProjectSubscription<T>(string? id, Func<HydratedSubscription, T> project, T notFoundValue) {
        if (string.IsNullOrWhiteSpace(id)) return notFoundValue;
        SubscriptionIndexEntry? snapshotEntry = null;
        long snapshotEpoch = 0;
        List<string>? pinnedFiles = null;
        lock (_gate) {
            if (_index.Subscriptions.FirstOrDefault(s => s.Id == id) is not { } entry) return notFoundValue;
            if (_cachedProfile is { } cached && Eq(cached.Id, id)) return project(cached.Sub);
            snapshotEntry = CloneSubEntry(entry);
            snapshotEpoch = Volatile.Read(ref _storeEpoch);
            pinnedFiles = new List<string>(2);
            PinSnapshotFileLocked(entry.DataFile, pinnedFiles);
            PinSnapshotFileLocked(entry.RawFile, pinnedFiles);
        }
        try {
            var payload = ReadNormalizedPayload(snapshotEntry, null);
            var backfilled = false;
            if (NeedsDnsBackfill(payload, snapshotEntry) && !string.IsNullOrEmpty(snapshotEntry.RawFile)) {
                if (ReadRawPayload(ProfilesDirectory, snapshotEntry.RawFile) is { Length: > 0 } src)
                    MergeHostsAndDnsFromRaw(payload, src);
                payload.DnsChecked = true;
                payload.DnsSchemaVersion = SubscriptionPayload.CurrentDnsSchemaVersion;
                backfilled = true;
            }
            var hydrated = HydrateEntry(snapshotEntry, payload, null);
            var result = project(hydrated);
            lock (_gate) {
                var cur = Volatile.Read(ref _storeEpoch) == snapshotEpoch
                    ? _index.Subscriptions.FirstOrDefault(s => s.Id == id) : null;
                var stillCurrent = cur != null
                    && cur.ObjectGeneration == snapshotEntry.ObjectGeneration
                    && cur.MetadataRevision == snapshotEntry.MetadataRevision
                    && cur.ContentRevision == snapshotEntry.ContentRevision
                    && EqI(cur.DataFile, snapshotEntry.DataFile)
                    && EqI(cur.RawFile, snapshotEntry.RawFile);
                if (backfilled && stillCurrent && cur != null) {
                    var oldData = cur.DataFile;
                    string? newData = null;
                    var committed = false;
                    try {
                        newData = StageJsonLocked(ProfilesDirectory, cur.Id, oldData, payload, J.Compact.SubscriptionPayload);
                        cur.DataFile = newData;
                        CommitIndexLocked();
                        committed = true;
                    } catch {
                        if (!committed) {
                            cur.DataFile = oldData;
                            CleanupStagedFileLocked(ProfilesDirectory, oldData, newData);
                        }
                    }
                    if (committed) TryPostCommit(() => RetirePayloadFileLocked(ProfilesDirectory, oldData, newData));
                }
                if (stillCurrent) _cachedProfile = (id, hydrated);
            }
            return result;
        } finally {
            if (pinnedFiles is { Count: > 0 })
                lock (_gate) UnpinSnapshotFilesLocked(pinnedFiles);
        }
    }

    public List<PolicyGroup> GetSubscriptionPolicyGroups(string? id) =>
        ProjectSubscription<List<PolicyGroup>>(id, static sub =>
            [.. (sub.PolicyGroups ?? []).OfType<PolicyGroup>().Select(static g => g.Clone())], []);

    public int GetSubscriptionRuleCount(string? id) =>
        ProjectSubscription(id, static sub => sub.ClashRules?.Count ?? 0, 0);

    public bool HasActiveSubscriptionClashRules() {
        string? activeId;
        lock (_gate) {
            activeId = _index.ActiveSub;
            if (string.IsNullOrWhiteSpace(activeId)) return false;
            if (_cachedProfile is { } cached && Eq(cached.Id, activeId))
                return (cached.Sub.ClashRules?.Count ?? 0) > 0;
        }
        return GetSubscriptionRuleCount(activeId) > 0;
    }

    internal (bool HasActiveSubClashRules, List<string>? SubNodeNames, List<(string Id, string BaseName)>? EnabledCustomNodes)
        CaptureActiveProfileTakeoverInputs() {
        SubscriptionIndexEntry? snapshotEntry = null;
        long snapshotEpoch = 0;
        List<string>? pinnedFiles = null;
        List<(string Id, string BaseName)>? enabledCustom = null;

        lock (_gate) {
            var idx = _index;
            var activeId = idx.ActiveSub;
            if (string.IsNullOrWhiteSpace(activeId)) return (false, null, null);
            if (idx.Subscriptions.FirstOrDefault(s => s.Id == activeId) is not { } entry) return (false, null, null);
            foreach (var c in idx.CustomNodes) {
                if (!c.Enabled) continue;
                enabledCustom ??= [];
                var cn = c.Node;
                var baseName = string.IsNullOrWhiteSpace(cn.Name)
                    ? $"{cn.Type.ToUpperInvariant()} {cn.Server}:{cn.Port}" : cn.Name;
                enabledCustom.Add((c.Id, baseName));
            }
            if (enabledCustom == null) return (false, null, null);
            if (_cachedProfile is { } cached && Eq(cached.Id, entry.Id)) {
                if ((cached.Sub.ClashRules?.Count ?? 0) == 0) return (false, null, null);
                var subNames = new List<string>(cached.Sub.Nodes.Count);
                foreach (var n in cached.Sub.Nodes)
                    if (n != null) subNames.Add(string.IsNullOrWhiteSpace(n.Name) ? "node" : n.Name);
                return (true, subNames, enabledCustom);
            }
            snapshotEntry = CloneSubEntry(entry);
            snapshotEpoch = Volatile.Read(ref _storeEpoch);
            pinnedFiles = new List<string>(2);
            PinSnapshotFileLocked(entry.DataFile, pinnedFiles);
            PinSnapshotFileLocked(entry.RawFile, pinnedFiles);
        }

        try {
            var payload = ReadNormalizedPayload(snapshotEntry, null);
            if (NeedsDnsBackfill(payload, snapshotEntry) && !string.IsNullOrEmpty(snapshotEntry.RawFile)
                && ReadRawPayload(ProfilesDirectory, snapshotEntry.RawFile) is { Length: > 0 } src)
                MergeHostsAndDnsFromRaw(payload, src);
            var hydrated = HydrateEntry(snapshotEntry, payload, null);
            var hasRules = (hydrated.ClashRules?.Count ?? 0) > 0;
            List<string>? subNames = null;
            if (hasRules) {
                subNames = new List<string>(hydrated.Nodes.Count);
                foreach (var n in hydrated.Nodes)
                    if (n != null) subNames.Add(string.IsNullOrWhiteSpace(n.Name) ? "node" : n.Name);
            }
            lock (_gate) {
                if (_cachedProfile?.Id != snapshotEntry.Id
                    && Volatile.Read(ref _storeEpoch) == snapshotEpoch
                    && _index.Subscriptions.FirstOrDefault(s => s.Id == snapshotEntry.Id) is { } cur
                    && cur.ObjectGeneration == snapshotEntry.ObjectGeneration
                    && cur.MetadataRevision == snapshotEntry.MetadataRevision
                    && cur.ContentRevision == snapshotEntry.ContentRevision
                    && EqI(cur.DataFile, snapshotEntry.DataFile)
                    && EqI(cur.RawFile, snapshotEntry.RawFile))
                    _cachedProfile = (snapshotEntry.Id, hydrated);
            }
            return hasRules ? (true, subNames, enabledCustom) : (false, null, null);
        } finally {
            if (pinnedFiles is { Count: > 0 })
                lock (_gate) UnpinSnapshotFilesLocked(pinnedFiles);
        }
    }

    public HydratedSubscription? GetSubscription(string? id, bool includeRaw = false, bool populateCache = true) {
        if (string.IsNullOrWhiteSpace(id)) return null;
        SubscriptionIndexEntry? snapshotEntry = null;
        long snapshotEpoch = 0;
        List<string>? pinnedFiles = null;
        lock (_gate) {
            if (_index.Subscriptions.FirstOrDefault(s => s.Id == id) is not { } entry) return null;
            if (!includeRaw && _cachedProfile?.Id == id) {
                Interlocked.Increment(ref _subscriptionCacheCloneCountForTest);
                return _cachedProfile.Value.Sub.Clone(false);
            }
            snapshotEntry = CloneSubEntry(entry);
            snapshotEpoch = Volatile.Read(ref _storeEpoch);
            pinnedFiles = new List<string>(2);
            PinSnapshotFileLocked(entry.DataFile, pinnedFiles);
            PinSnapshotFileLocked(entry.RawFile, pinnedFiles);
        }
        try {
            var rawText = includeRaw ? (ReadRawPayload(ProfilesDirectory, snapshotEntry.RawFile) ?? "") : null;
            var payload = ReadNormalizedPayload(snapshotEntry, rawText);
            var backfilled = false;
            if (NeedsDnsBackfill(payload, snapshotEntry)
                && (!string.IsNullOrEmpty(snapshotEntry.RawFile) || !string.IsNullOrEmpty(rawText))) {
                if ((rawText ?? ReadRawPayload(ProfilesDirectory, snapshotEntry.RawFile)) is { Length: > 0 } src)
                    MergeHostsAndDnsFromRaw(payload, src);
                payload.DnsChecked = true;
                payload.DnsSchemaVersion = SubscriptionPayload.CurrentDnsSchemaVersion;
                backfilled = true;
            }
            var hydrated = HydrateEntry(snapshotEntry, payload, rawText);
            lock (_gate) {
                var cur = Volatile.Read(ref _storeEpoch) == snapshotEpoch
                    ? _index.Subscriptions.FirstOrDefault(s => s.Id == id) : null;
                var stillCurrent = cur != null
                    && cur.ObjectGeneration == snapshotEntry.ObjectGeneration
                    && cur.MetadataRevision == snapshotEntry.MetadataRevision
                    && cur.ContentRevision == snapshotEntry.ContentRevision
                    && EqI(cur.DataFile, snapshotEntry.DataFile)
                    && EqI(cur.RawFile, snapshotEntry.RawFile);
                if (backfilled && stillCurrent && cur != null) {
                    var oldData = cur.DataFile;
                    string? newData = null;
                    var committed = false;
                    try {
                        newData = StageJsonLocked(ProfilesDirectory, cur.Id, oldData, payload, J.Compact.SubscriptionPayload);
                        cur.DataFile = newData;
                        CommitIndexLocked();
                        committed = true;
                    } catch {
                        if (!committed) {
                            cur.DataFile = oldData;
                            CleanupStagedFileLocked(ProfilesDirectory, oldData, newData);
                        }
                    }
                    if (committed) TryPostCommit(() => RetirePayloadFileLocked(ProfilesDirectory, oldData, newData));
                }
                if (!includeRaw && populateCache && stillCurrent) _cachedProfile = (id, hydrated.Clone(false));
            }
            return hydrated;
        } finally {
            if (pinnedFiles is { Count: > 0 })
                lock (_gate) UnpinSnapshotFilesLocked(pinnedFiles);
        }
    }

    private static SubscriptionIndexEntry PopulateSubEntry(SubscriptionIndexEntry e, HydratedSubscription sub,
        string dataFile, string? rawFile, List<FallbackNodeEntry>? fb, bool normNameUrl) {
        sub.CopyMetadataTo(e);
        if (normNameUrl) (e.Name, e.Url) = (string.IsNullOrWhiteSpace(sub.Name) ? "Profile" : sub.Name.Trim(), sub.Url?.Trim() ?? "");
        (e.UpdatedAt, e.ConfigHash) = (sub.UpdatedAt > 0 ? sub.UpdatedAt : NowMs,
            !string.IsNullOrEmpty(sub.ConfigHash) ? sub.ConfigHash : ModelFingerprints.ConfigFingerprint(sub));
        (e.NodeCount, e.ProviderCount, e.FallbackNodes, e.DataFile, e.RawFile) =
            (sub.Nodes.Count, sub.ClashProxyProviders.Count, fb, dataFile, rawFile);
        return e;
    }

    private static void EnforceSubscriptionTotalsLocked(AppStoreIndex idx, string subId, int nodeCount, int providerCount) {
        long otherNodes = 0, otherProvs = 0;
        foreach (var s in idx.Subscriptions) {
            if (Eq(s.Id, subId)) continue;
            otherNodes += s.NodeCount; otherProvs += s.ProviderCount;
        }
        if (otherNodes + nodeCount > MaxTotalSubscriptionNodes)
            throw new InvalidOperationException($"Total subscription proxy node limit reached ({MaxTotalSubscriptionNodes:N0}).");
        if (otherProvs + providerCount > MaxTotalProxyProviders)
            throw new InvalidOperationException($"Total proxy provider limit reached ({MaxTotalProxyProviders:N0}).");
    }

    public HydratedSubscription SaveSubscription(HydratedSubscription sub, bool makeActiveIfNone = true) => Transact(idx => {
        sub.Id = string.IsNullOrWhiteSpace(sub.Id) ? Guid.NewGuid().ToString() : sub.Id.Trim();
        Arg(sub.Id.Length > MaxIdLength, $"Subscription ID exceeds maximum length ({MaxIdLength}).");
        sub.AutoUpdateMinutes = Math.Clamp(sub.AutoUpdateMinutes, 0, MaxAutoUpdateMins);
        sub.Nodes = [.. (sub.Nodes ?? []).OfType<ProxyNode>()];
        sub.ClashProxyProviders = ProxyProviderValidator.NormalizeProxyProviders(sub.ClashProxyProviders);
        sub.ConfigHash = ModelFingerprints.ConfigFingerprint(sub);
        if (sub.UpdatedAt <= 0) sub.UpdatedAt = NowMs;
        var ex = idx.Subscriptions.FirstOrDefault(s => s.Id == sub.Id);
        if (ex == null && idx.Subscriptions.Count >= MaxSubscriptions)
            throw new InvalidOperationException($"Subscription limit reached ({MaxSubscriptions}).");
        EnforceSubscriptionTotalsLocked(idx, sub.Id, sub.Nodes.Count, sub.ClashProxyProviders.Count);
        var (oldData, oldRaw, isNew) = (ex?.DataFile, ex?.RawFile, ex == null);
        var (prevGen, prevMetaRev, prevSrcRev, prevContentRev) =
            ex != null ? (ex.ObjectGeneration, ex.MetadataRevision, ex.SourceRevision, ex.ContentRevision) : (0L, 1L, 1L, 1L);
        var (prevUrl, prevHash) = ex != null ? ((ex.Url ?? "").Trim(), ex.ConfigHash) : ("", "");
        var (payload, newData, newRaw) = StageSubscriptionPayload(sub, oldData, oldRaw);
        try {
            var allocatedGen = isNew ? AllocateObjectGeneration(idx) : prevGen;
            if (ex == null) idx.Subscriptions.Add(ex = new() { Id = sub.Id });
            var fb = SanitizeFallbackNodes(sub.FallbackNodes) ?? SanitizeFallbackNodes(ex.FallbackNodes);
            PopulateSubEntry(ex, sub, newData, newRaw, fb, true);
            if (isNew) (ex.ObjectGeneration, ex.MetadataRevision, ex.SourceRevision, ex.ContentRevision) = (allocatedGen, 1, 1, 1);
            else {
                var contentChanged = !Eq(prevHash, ex.ConfigHash) || !EqI(oldData, newData) || !EqI(oldRaw, newRaw);
                (ex.ObjectGeneration, ex.MetadataRevision, ex.SourceRevision, ex.ContentRevision) = (prevGen, prevMetaRev + 1,
                    !Eq(prevUrl, (ex.Url ?? "").Trim()) ? prevSrcRev + 1 : prevSrcRev, contentChanged ? prevContentRev + 1 : prevContentRev);
            }
            if (makeActiveIfNone && string.IsNullOrEmpty(idx.ActiveSub)) { idx.ActiveSub = ex.Id; idx.SelectionRevision++; }
            CommitIndexLocked();
        } catch { CleanupStagedSubscriptionFilesLocked(oldData, newData, oldRaw, newRaw); throw; }
        Interlocked.Increment(ref _secretMaterialVersion);
        RetireSubscriptionFilesPostCommitLocked(oldData, newData, oldRaw, newRaw, retireRaw: sub.Raw != null);
        var saved = HydrateEntry(ex, payload, sub.Raw);
        _cachedProfile = (ex.Id, saved.Clone(false));
        return saved.Clone(sub.Raw != null);
    });

    public void UpdateSubscriptionMetadata(string id, Action<SubscriptionIndexEntry> mutate) {
        if (!TryUpdateSubscriptionMetadata(id, mutate)) throw new KeyNotFoundException($"Profile '{id}' not found.");
    }

    public bool TryUpdateSubscriptionMetadata(string id, Action<SubscriptionIndexEntry> mutate) => Transact(idx => {
        if (idx.Subscriptions.FirstOrDefault(s => s.Id == id) is not { } e) return false;
        var (prevUrl, prevGen, prevMetaRev, prevSrcRev, prevContentRev) =
            ((e.Url ?? "").Trim(), e.ObjectGeneration, e.MetadataRevision, e.SourceRevision, e.ContentRevision);
        mutate(e);
        e.Url = (e.Url ?? "").Trim();
        e.AutoUpdateMinutes = Math.Clamp(e.AutoUpdateMinutes, 0, MaxAutoUpdateMins);
        e.FallbackNodes = SanitizeFallbackNodes(e.FallbackNodes);
        (e.ObjectGeneration, e.ContentRevision, e.MetadataRevision) = (prevGen, prevContentRev, prevMetaRev + 1);
        var urlChanged = !Eq(prevUrl, e.Url);
        e.SourceRevision = urlChanged ? prevSrcRev + 1 : prevSrcRev;
        CommitIndexLocked();
        if (urlChanged) Interlocked.Increment(ref _secretMaterialVersion);
        if (_cachedProfile?.Id == id) _cachedProfile = null;
        return true;
    });

    public bool TryBeginSubscriptionRefresh(string id, long attemptedAt, out SubscriptionRefreshTicket ticket) {
        SubscriptionRefreshTicket tk = default;
        var ok = !string.IsNullOrWhiteSpace(id) && TransactFast(idx => {
            if (idx.Subscriptions.FirstOrDefault(s => s.Id == id) is not { } ex) return false;
            if (attemptedAt > 0 && ex.AutoUpdateLastAttemptAt != attemptedAt) {
                var (prevAt, prevMut) = (ex.AutoUpdateLastAttemptAt, Volatile.Read(ref _storeMutationVersion));
                ex.AutoUpdateLastAttemptAt = attemptedAt;
                try {
                    CommitIndexLocked(skipBackupMirror: true);
                    if (_cachedProfile?.Id == id) _cachedProfile.Value.Sub.AutoUpdateLastAttemptAt = attemptedAt;
                } catch {
                    if (Volatile.Read(ref _storeMutationVersion) == prevMut) ex.AutoUpdateLastAttemptAt = prevAt;
                    throw;
                }
            }
            tk = new(ex.Id, (ex.Url ?? "").Trim(), ex.UpdateViaProxy, StoreEpoch,
                ex.ObjectGeneration, ex.SourceRevision, ex.ContentRevision);
            return true;
        });
        ticket = tk;
        return ok;
    }

    private bool TryCommitSubscriptionContentCore(
        string id, long? expectedStoreEpoch, Func<SubscriptionIndexEntry, RefreshCommitStatus>? validate,
        Func<SubscriptionIndexEntry, HydratedSubscription> buildNext,
        out RefreshCommitStatus status, out HydratedSubscription? previous, out HydratedSubscription? saved) {
        var st = RefreshCommitStatus.Deleted;
        HydratedSubscription? prevOut = null, savedOut = null;
        var ok = Transact(idx => {
            if (expectedStoreEpoch.HasValue && Volatile.Read(ref _storeEpoch) != expectedStoreEpoch.Value) {
                st = RefreshCommitStatus.Replaced; return false;
            }
            if (idx.Subscriptions.FirstOrDefault(s => s.Id == id) is not { } ex) { st = RefreshCommitStatus.Deleted; return false; }
            if (validate != null && validate(ex) is var check && check != RefreshCommitStatus.Committed) { st = check; return false; }
            var prevRaw = ReadRawPayload(ProfilesDirectory, ex.RawFile) ?? "";
            var prevHydrated = HydrateEntry(ex, ReadNormalizedPayload(ex, prevRaw), prevRaw).Clone(true);
            var (prevGen, prevMetaRev, prevSrcRev, prevContentRev) =
                (ex.ObjectGeneration, ex.MetadataRevision, ex.SourceRevision, ex.ContentRevision);
            var next = buildNext(ex);
            next.Nodes = [.. (next.Nodes ?? []).OfType<ProxyNode>()];
            next.ClashProxyProviders = ProxyProviderValidator.NormalizeProxyProviders(next.ClashProxyProviders);
            EnforceSubscriptionTotalsLocked(idx, ex.Id, next.Nodes.Count, next.ClashProxyProviders.Count);
            next.ConfigHash = ModelFingerprints.ConfigFingerprint(next);
            var (oldData, oldRaw) = (ex.DataFile, ex.RawFile);
            var (payload, newData, newRaw) = StageSubscriptionPayload(next, oldData, oldRaw);
            try {
                PopulateSubEntry(ex, next, newData, newRaw, next.FallbackNodes, true);
                (ex.ObjectGeneration, ex.MetadataRevision, ex.SourceRevision, ex.ContentRevision) =
                    (prevGen, prevMetaRev, prevSrcRev, prevContentRev + 1);
                CommitIndexLocked();
            } catch { CleanupStagedSubscriptionFilesLocked(oldData, newData, oldRaw, newRaw); throw; }
            Interlocked.Increment(ref _secretMaterialVersion);
            RetireSubscriptionFilesPostCommitLocked(oldData, newData, oldRaw, newRaw, retireRaw: true);
            var hydrated = HydrateEntry(ex, payload, next.Raw ?? "");
            _cachedProfile = (ex.Id, hydrated.Clone(false));
            (prevOut, savedOut, st) = (prevHydrated, hydrated.Clone(true), RefreshCommitStatus.Committed);
            return true;
        });
        (status, previous, saved) = (st, prevOut, savedOut);
        return ok;
    }

    private static HydratedSubscription BuildSubscriptionReplacement(
        SubscriptionIndexEntry ex, HydratedSubscription content, bool replaceUserInfo) => new() {
            Id = ex.Id, Name = ex.Name, Url = ex.Url,
            AutoUpdateMinutes = Math.Clamp(ex.AutoUpdateMinutes, 0, MaxAutoUpdateMins),
            UpdateViaProxy = ex.UpdateViaProxy, FallbackNodes = SanitizeFallbackNodes(ex.FallbackNodes),
            AutoUpdateLastAttemptAt = ex.AutoUpdateLastAttemptAt,
            UserInfo = replaceUserInfo ? content.UserInfo?.Clone() : ex.UserInfo?.Clone(),
            Format = content.Format, Nodes = content.Nodes ?? [], PolicyGroups = content.PolicyGroups ?? [],
            ClashRules = content.ClashRules ?? [], ClashRuleProviders = content.ClashRuleProviders ?? new(SC.Ordinal),
            ClashProxyProviders = content.ClashProxyProviders ?? new(SC.Ordinal),
            ClashHosts = content.ClashHosts ?? new(SC.Ordinal), ClashDns = content.ClashDns?.Clone(),
            Raw = content.Raw ?? "",
            UpdatedAt = content.UpdatedAt > 0 ? content.UpdatedAt : (ex.UpdatedAt > 0 ? ex.UpdatedAt : NowMs)
        };

    public bool TryCommitSubscriptionRefresh(
        in SubscriptionRefreshTicket ticket, ParsedSubscriptionResult parsed, string raw, SubscriptionUserInfo? fetchedUserInfo,
        long updatedAt, out RefreshCommitStatus status, out HydratedSubscription? previous, out HydratedSubscription? saved) {
        var tk = ticket;
        return TryCommitSubscriptionContentCore(
            tk.Id, tk.StoreEpoch,
            ex => ValidateEntryRefreshStamp(
                ex.ObjectGeneration, tk.ObjectGeneration, ex.ContentRevision, tk.ContentRevision,
                ex.SourceRevision, tk.SourceRevision, Eq((ex.Url ?? "").Trim(), (tk.Url ?? "").Trim())),
            ex => new() {
                Id = ex.Id, Name = ex.Name, Url = ex.Url,
                AutoUpdateMinutes = Math.Clamp(ex.AutoUpdateMinutes, 0, MaxAutoUpdateMins),
                UpdateViaProxy = ex.UpdateViaProxy, FallbackNodes = SanitizeFallbackNodes(ex.FallbackNodes),
                AutoUpdateLastAttemptAt = ex.AutoUpdateLastAttemptAt > 0 ? ex.AutoUpdateLastAttemptAt : (updatedAt > 0 ? updatedAt : NowMs),
                UserInfo = fetchedUserInfo?.Clone() ?? ex.UserInfo?.Clone(),
                Format = parsed.Format, Nodes = parsed.Nodes, PolicyGroups = parsed.PolicyGroups,
                ClashRules = parsed.ClashRules, ClashRuleProviders = parsed.ClashRuleProviders,
                ClashProxyProviders = parsed.ClashProxyProviders, ClashHosts = parsed.ClashHosts,
                ClashDns = parsed.ClashDns, Raw = raw ?? "", UpdatedAt = updatedAt > 0 ? updatedAt : NowMs
            }, out status, out previous, out saved);
    }

    public bool TryRestoreSubscriptionContent(
        string id, HydratedSubscription content, out HydratedSubscription? previous,
        out HydratedSubscription? saved, bool replaceUserInfo = true) =>
        TryCommitSubscriptionContentCore(
            id, null, null, ex => BuildSubscriptionReplacement(ex, content, replaceUserInfo),
            out _, out previous, out saved);

    public bool TryRollbackSubscriptionContent(
        string id, long expectedObjectGeneration, long expectedContentRevision,
        HydratedSubscription rollbackContent, out HydratedSubscription? restored) {
        ArgumentNullException.ThrowIfNull(rollbackContent);
        return TryCommitSubscriptionContentCore(
            id, null,
            ex => ValidateEntryRefreshStamp(ex.ObjectGeneration, expectedObjectGeneration, ex.ContentRevision, expectedContentRevision),
            ex => BuildSubscriptionReplacement(ex, rollbackContent, replaceUserInfo: true),
            out _, out _, out restored);
    }

    public bool RemoveSubscription(string id) => Transact(idx => {
        if (idx.Subscriptions.FirstOrDefault(s => s.Id == id) is not { } e) return false;
        idx.Subscriptions.Remove(e);
        var selChanged = false;
        if (idx.ActiveSub == id) (idx.ActiveSub, selChanged) = (idx.Subscriptions.FirstOrDefault()?.Id, true);
        if (idx.ManagedNodeOverride?.ProfileId == id) (idx.ManagedNodeOverride, selChanged) = (null, true);
        if (selChanged) idx.SelectionRevision++;
        CommitIndexLocked();
        Interlocked.Increment(ref _secretMaterialVersion);
        if (_cachedProfile?.Id == id) _cachedProfile = null;
        TryPostCommit(() => {
            var jOk = TransactionJournal.TryGetProtectedPayloadFiles(RootDirectory, out var jp);
            DeletePayloadLocked(ProfilesDirectory, e.DataFile, jp, jOk);
            DeletePayloadLocked(ProfilesDirectory, e.RawFile, jp, jOk);
        });
        return true;
    });

    // --- Custom Rule Sets & Local Rules ---
    private static HydratedCustomRuleSet HydrateCrsEntry(
        CustomRuleSetIndexEntry entry, List<string> rules, bool cloneList = false) {
        List<string> list = cloneList ? [.. rules] : rules;
        HydratedCustomRuleSet hydrated = new() { Rules = list };
        entry.CopyMetadataTo(hydrated);
        hydrated.Count = list.Count;
        return hydrated;
    }

    public List<CustomRuleSetMetadata> ListCustomRuleSets() => WithLock(static i => i.CustomRuleSets.Select(static c => {
        CustomRuleSetMetadata m = new();
        c.CopyMetadataTo(m); return m;
    }).ToList());

    public HydratedCustomRuleSet? GetCustomRuleSet(string id) {
        if (string.IsNullOrWhiteSpace(id)) return null;
        CustomRuleSetIndexEntry entry;
        List<string> pinnedFiles;
        lock (_gate) {
            if (_index.CustomRuleSets.FirstOrDefault(c => c.Id == id) is not { } e) return null;
            entry = CloneCrsEntry(e);
            pinnedFiles = new List<string>(1);
            PinSnapshotFileLocked(e.PayloadFile, pinnedFiles);
        }
        try {
            var rules = ReadJsonPayload(RemoteRulesDirectory, entry.PayloadFile, J.Default.CustomRuleSetPayload)?.Rules ?? [];
            return HydrateCrsEntry(entry, rules);
        } finally {
            if (pinnedFiles.Count > 0) lock (_gate) UnpinSnapshotFilesLocked(pinnedFiles);
        }
    }

    public List<HydratedCustomRuleSet> GetAllHydratedCustomRuleSets(bool enabledOnly = false) {
        List<CustomRuleSetIndexEntry> entries;
        List<string> pinnedFiles;
        lock (_gate) {
            entries = [];
            pinnedFiles = [];
            foreach (var e in _index.CustomRuleSets) {
                if (enabledOnly && !e.Enabled) continue;
                entries.Add(CloneCrsEntry(e));
                PinSnapshotFileLocked(e.PayloadFile, pinnedFiles);
            }
        }
        try {
            List<HydratedCustomRuleSet> list = new(entries.Count);
            foreach (var entry in entries) {
                var rules = ReadJsonPayload(RemoteRulesDirectory, entry.PayloadFile, J.Default.CustomRuleSetPayload)?.Rules ?? [];
                list.Add(HydrateCrsEntry(entry, rules));
            }
            return list;
        } finally {
            if (pinnedFiles.Count > 0) lock (_gate) UnpinSnapshotFilesLocked(pinnedFiles);
        }
    }

    public List<string> GetCustomRuleSetPreviewRules(int maxLines, bool enabledOnly = true, CancellationToken ct = default) {
        if (maxLines <= 0) return [];
        List<string?> payloadFiles;
        List<string> pinnedFiles;
        lock (_gate) {
            payloadFiles = [];
            pinnedFiles = [];
            foreach (var e in _index.CustomRuleSets) {
                if (enabledOnly && !e.Enabled) continue;
                payloadFiles.Add(e.PayloadFile);
                PinSnapshotFileLocked(e.PayloadFile, pinnedFiles);
            }
        }
        if (payloadFiles.Count == 0) return [];
        try {
            List<string> preview = new(Math.Min(maxLines, 80));
            foreach (var payloadFile in payloadFiles) {
                if (preview.Count >= maxLines) break;
                ct.ThrowIfCancellationRequested();
                var rules = ReadJsonPayload(RemoteRulesDirectory, payloadFile, J.Default.CustomRuleSetPayload)?.Rules;
                if (rules is not { Count: > 0 }) continue;
                for (var i = 0; i < rules.Count && preview.Count < maxLines; i++) {
                    var raw = rules[i];
                    if (!string.IsNullOrWhiteSpace(raw)) preview.Add(raw);
                }
            }
            return preview;
        } finally {
            if (pinnedFiles.Count > 0) lock (_gate) UnpinSnapshotFilesLocked(pinnedFiles);
        }
    }

    private static CustomRuleSetIndexEntry PopulateCrsEntry(
        CustomRuleSetIndexEntry e, HydratedCustomRuleSet crs, string payloadFile, bool norm) {
        crs.CopyMetadataTo(e);
        if (norm) (e.Name, e.Url) = (string.IsNullOrWhiteSpace(crs.Name) ? "Rule Set" : crs.Name.Trim(), crs.Url?.Trim() ?? "");
        (e.Format, e.Target, e.Kind, e.Count) = ("clash", LocalRulesEngine.NormalizeTarget(crs.Target), "inline", crs.Rules.Count);
        (e.AutoUpdateMinutes, e.UpdatedAt, e.PayloadFile) =
            (Math.Clamp(crs.AutoUpdateMinutes, 0, MaxAutoUpdateMins), crs.UpdatedAt > 0 ? crs.UpdatedAt : NowMs, payloadFile);
        return e;
    }

    private string StageCrs(string id, string? oldFile, List<string> rules, bool uniq = false) =>
        StageJsonLocked(RemoteRulesDirectory, id, oldFile, new CustomRuleSetPayload { Rules = rules }, J.Compact.CustomRuleSetPayload, uniq);

    private string CommitStagedCrsPayloadLocked(string id, string? oldFile, List<string> rules, Action<string> applyAndCommit) {
        var newFile = StageCrs(id, oldFile, rules);
        try { applyAndCommit(newFile); } catch { CleanupStagedFileLocked(RemoteRulesDirectory, oldFile, newFile); throw; }
        TryPostCommit(() => RetirePayloadFileLocked(RemoteRulesDirectory, oldFile, newFile));
        return newFile;
    }

    public HydratedCustomRuleSet SaveCustomRuleSet(HydratedCustomRuleSet crs) => Transact(idx => {
        crs.Id = string.IsNullOrWhiteSpace(crs.Id) ? Guid.NewGuid().ToString() : crs.Id.Trim();
        Arg(crs.Id.Length > MaxIdLength, $"Custom rule-set ID exceeds maximum length ({MaxIdLength}).");
        crs.Rules ??= [];
        var ex = idx.CustomRuleSets.FirstOrDefault(c => c.Id == crs.Id);
        if (ex == null && idx.CustomRuleSets.Count >= MaxCustomRuleSets)
            throw new InvalidOperationException($"Custom rule-set limit reached ({MaxCustomRuleSets}).");
        var (isNew, oldFile) = (ex == null, ex?.PayloadFile);
        var (prevGen, prevMetaRev, prevSrcRev, prevContentRev) =
            ex != null ? (ex.ObjectGeneration, ex.MetadataRevision, ex.SourceRevision, ex.ContentRevision) : (0L, 1L, 1L, 1L);
        var (prevUrl, prevTarget) = ex != null ? ((ex.Url ?? "").Trim(), LocalRulesEngine.NormalizeTarget(ex.Target)) : ("", "");
        CommitStagedCrsPayloadLocked(crs.Id, oldFile, crs.Rules, newFile => {
            var allocatedGen = isNew ? AllocateObjectGeneration(idx) : prevGen;
            if (ex == null) idx.CustomRuleSets.Add(ex = new() { Id = crs.Id });
            PopulateCrsEntry(ex, crs, newFile, true);
            if (isNew) (ex.ObjectGeneration, ex.MetadataRevision, ex.SourceRevision, ex.ContentRevision) = (allocatedGen, 1, 1, 1);
            else {
                var srcChanged = !Eq(prevUrl, (ex.Url ?? "").Trim()) || !Eq(prevTarget, ex.Target);
                (ex.ObjectGeneration, ex.MetadataRevision, ex.SourceRevision, ex.ContentRevision) = (prevGen, prevMetaRev + 1,
                    srcChanged ? prevSrcRev + 1 : prevSrcRev, !EqI(oldFile, newFile) ? prevContentRev + 1 : prevContentRev);
            }
            CommitIndexLocked();
        });
        Interlocked.Increment(ref _secretMaterialVersion);
        return HydrateCrsEntry(ex!, crs.Rules, cloneList: true);
    });

    public bool TryUpdateCustomRuleSetMetadata(string id, Action<CustomRuleSetIndexEntry> mutate) => Transact(idx => {
        if (idx.CustomRuleSets.FirstOrDefault(c => c.Id == id) is not { } e) return false;
        var (prevUrl, prevTarget) = ((e.Url ?? "").Trim(), LocalRulesEngine.NormalizeTarget(e.Target));
        var (prevGen, prevMetaRev, prevSrcRev, prevContentRev) =
            (e.ObjectGeneration, e.MetadataRevision, e.SourceRevision, e.ContentRevision);
        mutate(e);
        e.Name = string.IsNullOrWhiteSpace(e.Name) ? "Rule Set" : e.Name.Trim();
        e.Url = (e.Url ?? "").Trim();
        e.Target = LocalRulesEngine.NormalizeTarget(e.Target);
        e.AutoUpdateMinutes = Math.Clamp(e.AutoUpdateMinutes, 0, MaxAutoUpdateMins);
        (e.ObjectGeneration, e.ContentRevision, e.MetadataRevision) = (prevGen, prevContentRev, prevMetaRev + 1);
        var urlChanged = !Eq(prevUrl, e.Url);
        e.SourceRevision = urlChanged || !Eq(prevTarget, e.Target) ? prevSrcRev + 1 : prevSrcRev;
        CommitIndexLocked();
        if (urlChanged) Interlocked.Increment(ref _secretMaterialVersion);
        return true;
    });

    public bool TryBeginCustomRuleSetRefresh(string id, long attemptedAt, out CustomRuleSetRefreshTicket ticket) {
        CustomRuleSetRefreshTicket tk = default;
        var ok = !string.IsNullOrWhiteSpace(id) && TransactFast(idx => {
            if (idx.CustomRuleSets.FirstOrDefault(c => c.Id == id) is not { } ex) return false;
            if (attemptedAt > 0 && ex.AutoUpdateLastAttemptAt != attemptedAt) {
                var (prevAt, prevMut) = (ex.AutoUpdateLastAttemptAt, Volatile.Read(ref _storeMutationVersion));
                ex.AutoUpdateLastAttemptAt = attemptedAt;
                try { CommitIndexLocked(skipBackupMirror: true); } catch { if (Volatile.Read(ref _storeMutationVersion) == prevMut) ex.AutoUpdateLastAttemptAt = prevAt; throw; }
            }
            tk = new(ex.Id, (ex.Url ?? "").Trim(), LocalRulesEngine.NormalizeTarget(ex.Target), StoreEpoch,
                ex.ObjectGeneration, ex.SourceRevision, ex.ContentRevision);
            return true;
        });
        ticket = tk;
        return ok;
    }

    public bool TryCommitCustomRuleSetRefresh(
        in CustomRuleSetRefreshTicket ticket, List<string>? rules, string? error, long updatedAt,
        out RefreshCommitStatus status, out HydratedCustomRuleSet? previous, out HydratedCustomRuleSet? saved) {
        var tk = ticket;
        var st = RefreshCommitStatus.Deleted;
        HydratedCustomRuleSet? prevOut = null, savedOut = null;
        var ok = Transact(idx => {
            if (Volatile.Read(ref _storeEpoch) != tk.StoreEpoch) { st = RefreshCommitStatus.Replaced; return false; }
            if (idx.CustomRuleSets.FirstOrDefault(c => c.Id == tk.Id) is not { } ex) { st = RefreshCommitStatus.Deleted; return false; }
            var sourceMatches = Eq((ex.Url ?? "").Trim(), (tk.Url ?? "").Trim())
                && Eq(LocalRulesEngine.NormalizeTarget(ex.Target), LocalRulesEngine.NormalizeTarget(tk.Target));
            var check = ValidateEntryRefreshStamp(
                ex.ObjectGeneration, tk.ObjectGeneration, ex.ContentRevision, tk.ContentRevision,
                ex.SourceRevision, tk.SourceRevision, sourceMatches);
            if (check != RefreshCommitStatus.Committed) { st = check; return false; }
            var prevRules = ReadJsonPayload(RemoteRulesDirectory, ex.PayloadFile, J.Default.CustomRuleSetPayload)?.Rules ?? [];
            var prevHydrated = HydrateCrsEntry(ex, prevRules, cloneList: true);
            if (error == null && rules != null) {
                CommitStagedCrsPayloadLocked(ex.Id, ex.PayloadFile, rules, newFile => {
                    (ex.Error, ex.PayloadFile, ex.Count) = (null, newFile, rules.Count);
                    ex.UpdatedAt = updatedAt > 0 ? updatedAt : NowMs;
                    ex.ContentRevision++;
                    CommitIndexLocked();
                });
                (prevOut, savedOut, st) = (prevHydrated, HydrateCrsEntry(ex, rules, cloneList: true), RefreshCommitStatus.Committed);
                return true;
            }
            ex.Error = error;
            ex.MetadataRevision++;
            CommitIndexLocked();
            (prevOut, savedOut, st) = (prevHydrated, HydrateCrsEntry(ex, prevRules, cloneList: true), RefreshCommitStatus.Committed);
            return true;
        });
        (status, previous, saved) = (st, prevOut, savedOut);
        return ok;
    }

    public bool TryRollbackCustomRuleSetContent(
        string id, long expectedObjectGeneration, long expectedContentRevision,
        HydratedCustomRuleSet rollbackContent, out HydratedCustomRuleSet? restored) {
        ArgumentNullException.ThrowIfNull(rollbackContent);
        HydratedCustomRuleSet? resOut = null;
        var ok = Transact(idx => {
            if (idx.CustomRuleSets.FirstOrDefault(c => c.Id == id) is not { } ex) return false;
            if (ValidateEntryRefreshStamp(ex.ObjectGeneration, expectedObjectGeneration, ex.ContentRevision, expectedContentRevision)
                != RefreshCommitStatus.Committed)
                return false;
            var rules = rollbackContent.Rules ?? [];
            CommitStagedCrsPayloadLocked(ex.Id, ex.PayloadFile, rules, newFile => {
                (ex.PayloadFile, ex.Count, ex.Error) = (newFile, rules.Count, rollbackContent.Error);
                ex.UpdatedAt = rollbackContent.UpdatedAt > 0 ? rollbackContent.UpdatedAt : (ex.UpdatedAt > 0 ? ex.UpdatedAt : NowMs);
                ex.ContentRevision++;
                CommitIndexLocked();
            });
            resOut = HydrateCrsEntry(ex, rules, cloneList: true);
            return true;
        });
        restored = resOut;
        return ok;
    }

    public bool RemoveCustomRuleSet(string id) => Transact(idx => {
        if (idx.CustomRuleSets.FirstOrDefault(c => c.Id == id) is not { } e) return false;
        idx.CustomRuleSets.Remove(e);
        CommitIndexLocked();
        Interlocked.Increment(ref _secretMaterialVersion);
        TryPostCommit(() => DeletePayloadLocked(RemoteRulesDirectory, e.PayloadFile));
        return true;
    });

    public List<LocalRuleRecord> ListLocalRules() => WithLock(static i => i.LocalRules.Select(static r => r.Clone()).ToList());

    public LocalRuleRecord SaveLocalRule(LocalRuleRecord input) {
        var norm = LocalRulesEngine.ValidateAndNormalize(input);
        Arg(norm.Id.Length > MaxIdLength, $"Local rule ID exceeds maximum length ({MaxIdLength}).");
        return Transact(idx => {
            var i = idx.LocalRules.FindIndex(r => r.Id == norm.Id);
            if (i < 0 && idx.LocalRules.Count >= MaxLocalRules)
                throw new InvalidOperationException($"Local rule limit reached ({MaxLocalRules}).");
            if (i >= 0) idx.LocalRules[i] = norm;
            else idx.LocalRules.Add(norm);
            idx.LocalRulesRevision++;
            CommitIndexLocked();
            return norm.Clone();
        });
    }

    public bool RemoveLocalRule(string id) => Transact(idx => {
        var ok = idx.LocalRules.RemoveAll(r => r.Id == id) > 0;
        if (ok) { idx.LocalRulesRevision++; CommitIndexLocked(); }
        return ok;
    });

    public QuickRuleCommitResult ApplyQuickLocalRule(
        string matchType, string rawValue, string target, bool isEn = false, Action? afterSourceMutatedHookForTest = null) =>
        Transact(idx => {
            var plan = LocalRulesEngine.PlanQuickRuleMigration(idx.LocalRules, matchType, rawValue, target, isEn);
            if (!plan.Changed) return new QuickRuleCommitResult(plan, idx.LocalRulesRevision);
            if (plan.RemovedRuleIds.Count > 0) {
                HashSet<string> removed = new(plan.RemovedRuleIds, SC.Ordinal);
                idx.LocalRules.RemoveAll(r => removed.Contains(r.Id));
            }
            foreach (var src in plan.UpdatedSourceRules) {
                var si = idx.LocalRules.FindIndex(r => Eq(r.Id, src.Id));
                if (si >= 0) idx.LocalRules[si] = src.Clone();
            }
            afterSourceMutatedHookForTest?.Invoke();
            var ti = plan.TargetIsNew ? -1 : idx.LocalRules.FindIndex(r => Eq(r.Id, plan.TargetRule.Id));
            if (ti < 0) {
                Arg(plan.TargetRule.Id.Length > MaxIdLength, $"Local rule ID exceeds maximum length ({MaxIdLength}).");
                if (idx.LocalRules.Count >= MaxLocalRules)
                    throw new InvalidOperationException($"Local rule limit reached ({MaxLocalRules}).");
                idx.LocalRules.Add(plan.TargetRule.Clone());
            } else {
                idx.LocalRules[ti] = plan.TargetRule.Clone();
            }
            idx.LocalRulesRevision++;
            CommitIndexLocked();
            return new QuickRuleCommitResult(plan, idx.LocalRulesRevision);
        });

    // --- Standalone Custom Nodes ---
    public static CustomNodeRecord ValidateAndNormalizeCustomNode(CustomNodeRecord? input) {
        Arg(input?.Node == null, "Custom node payload is missing.");
        var node = input!.Node.Clone();
        var server = ClashYamlParser.StripIpv6Brackets((node.Server ?? "").Trim());
        Arg(string.IsNullOrEmpty(server) || server.Length > 255 || server.Any(static c => char.IsWhiteSpace(c) || char.IsControl(c)),
            "Server address must be a valid hostname or IP.");
        node.Server = server;
        Arg(node.Port is < 1 or > 65535, "Port must be between 1 and 65535.");
        var normType = CB.NormalizeProxyType(node);
        Arg(string.IsNullOrEmpty(normType) || !CB.SupportedProxyTypes.Contains(normType)
            || normType is "direct" or "reject" or "reject-drop", $"Unsupported proxy protocol: '{node.Type}'.");
        if (!CB.IsNodeSupported(node, out var reason))
            throw new ArgumentException($"Unsupported proxy configuration: {CB.FormatCompatibilityReason(reason, true)}.");
        var rawName = (node.Name ?? "").Replace('\r', ' ').Replace('\n', ' ').Replace(',', ' ').Trim();
        Arg(string.IsNullOrEmpty(rawName), "Node name is required.");
        if (rawName.Length > 128) rawName = rawName[..128].Trim();
        if (CB.ReservedNodeNamesIgnoreCase.Contains(rawName)) rawName += " Node";
        var dialer = (node.DialerProxy ?? "").Replace('\r', ' ').Replace('\n', ' ').Replace(',', ' ').Trim();
        if (dialer.Length > 256) dialer = dialer[..256].Trim();
        if (dialer.Length == 0 || string.Equals(dialer, "DIRECT", StringComparison.OrdinalIgnoreCase)) dialer = "";
        Arg(dialer.Length > 0 && Eq(dialer, rawName), "Node cannot use itself as transit proxy.");
        var id = string.IsNullOrWhiteSpace(input.Id) ? Guid.NewGuid().ToString() : input.Id.Trim();
        Arg(id.Length > MaxIdLength, "Custom node ID is invalid.");
        (node.Type, node.Name, node.CustomNodeId, node.DialerProxy) = (normType, rawName, id, dialer.Length > 0 ? dialer : null);
        return new() { Id = id, Enabled = input.Enabled, Node = node, UpdatedAt = input.UpdatedAt > 0 ? input.UpdatedAt : NowMs };
    }

    public bool HasEnabledCustomNodes() => WithLock(static i => i.CustomNodes.Any(static c => c.Enabled));
    public List<CustomNodeRecord> ListCustomNodes() => WithLock(static i => i.CustomNodes.Select(static c => c.Clone()).ToList());
    public CustomNodeRecord? GetCustomNode(string? id) => string.IsNullOrWhiteSpace(id) ? null
        : WithLock(i => i.CustomNodes.FirstOrDefault(c => Eq(c.Id, id))?.Clone());

    private (HashSet<string> Used, Dictionary<string, int> Next) BeginCustomNodeNamesLocked(string? excludeId = null, int extra = 0) {
        HashSet<string> used = new(_index.CustomNodes.Count + extra, SC.Ordinal);
        foreach (var c in _index.CustomNodes) if (excludeId == null || !Eq(c.Id, excludeId)) used.Add(c.Node.Name);
        return (used, new(SC.Ordinal));
    }

    private void CommitCustomNodesLocked() {
        CommitIndexLocked();
        Interlocked.Increment(ref _customNodesVersion);
        Interlocked.Increment(ref _secretMaterialVersion);
    }

    public CustomNodeRecord SaveCustomNode(CustomNodeRecord input) {
        var norm = ValidateAndNormalizeCustomNode(input);
        norm.UpdatedAt = NowMs;
        return Transact(idx => {
            var i = idx.CustomNodes.FindIndex(c => Eq(c.Id, norm.Id));
            if (i < 0 && idx.CustomNodes.Count >= MaxCustomNodes)
                throw new InvalidOperationException($"Custom node limit reached ({MaxCustomNodes:N0}).");
            var (used, next) = BeginCustomNodeNamesLocked(norm.Id);
            if (used.Contains(norm.Node.Name)) norm.Node.Name = CB.AllocateUniqueNodeName(norm.Node.Name, used, next);
            Arg(norm.Node.DialerProxy != null && Eq(norm.Node.DialerProxy, norm.Node.Name), "Node cannot use itself as transit proxy.");
            if (i >= 0) idx.CustomNodes[i] = norm;
            else idx.CustomNodes.Add(norm);
            CommitCustomNodesLocked();
            return norm.Clone();
        });
    }

    public List<CustomNodeRecord> SaveCustomNodesBatch(IEnumerable<ProxyNode> nodes) {
        var now = NowMs;
        List<CustomNodeRecord> validated = [.. nodes.OfType<ProxyNode>().Select(n => ValidateAndNormalizeCustomNode(
            new() { Id = Guid.NewGuid().ToString(), Enabled = true, UpdatedAt = now, Node = n }))];
        return validated.Count == 0 ? [] : Transact<List<CustomNodeRecord>>(idx => {
            if (idx.CustomNodes.Count + validated.Count > MaxCustomNodes)
                throw new InvalidOperationException($"Custom node limit reached ({MaxCustomNodes:N0}).");
            var (used, next) = BeginCustomNodeNamesLocked(extra: validated.Count);
            foreach (var r in validated) r.Node.Name = CB.AllocateUniqueNodeName(r.Node.Name, used, next);
            idx.CustomNodes.AddRange(validated);
            CommitCustomNodesLocked();
            return [.. validated.Select(static r => r.Clone())];
        });
    }

    public bool RemoveCustomNode(string id) => !string.IsNullOrWhiteSpace(id) && Transact(idx => {
        var ok = idx.CustomNodes.RemoveAll(c => Eq(c.Id, id)) > 0;
        if (ok) CommitCustomNodesLocked();
        return ok;
    });

    // --- Backup Snapshot Export / Atomic Replace ---
    public static string? ResolveRestoredActiveSubId<T>(
        string? requestedActiveSub, IEnumerable<T>? subscriptions, Func<T, string?> idSelector,
        bool legacyMissingActiveSubFallback = false) {
        ArgumentNullException.ThrowIfNull(idSelector);
        string? firstId = null;
        var hasRequested = !string.IsNullOrWhiteSpace(requestedActiveSub);
        if (subscriptions != null) {
            foreach (var item in subscriptions) {
                if (item == null || idSelector(item) is not { Length: > 0 } id) continue;
                firstId ??= id;
                if (hasRequested && Eq(id, requestedActiveSub)) return id;
            }
        }
        return hasRequested || legacyMissingActiveSubFallback ? firstId : null;
    }

    public static string? ResolveRestoredActiveSubId(
        BackupData snapshot, bool legacyMissingActiveSubFallback = false) {
        ArgumentNullException.ThrowIfNull(snapshot);
        return ResolveRestoredActiveSubId(
            snapshot.ActiveSub, snapshot.Subscriptions, static s => s?.Id,
            legacyMissingActiveSubFallback && !snapshot.ActiveSubSpecified);
    }

    public BackupData ExportSnapshot() {
        AppSettings settings;
        string? activeSub, selected;
        List<SubscriptionIndexEntry> subEntries;
        List<CustomRuleSetIndexEntry> crsEntries;
        List<LocalRuleRecord> localRules;
        List<CustomNodeRecord> customNodes;
        List<string> pinnedFiles = [];
        lock (_gate) {
            var idx = _index;
            settings = idx.Settings.Clone();
            (activeSub, selected) = (idx.ActiveSub, idx.Selected);
            subEntries = new List<SubscriptionIndexEntry>(idx.Subscriptions.Count);
            foreach (var s in idx.Subscriptions) {
                subEntries.Add(CloneSubEntry(s));
                PinSnapshotFileLocked(s.DataFile, pinnedFiles);
                PinSnapshotFileLocked(s.RawFile, pinnedFiles);
            }
            crsEntries = new List<CustomRuleSetIndexEntry>(idx.CustomRuleSets.Count);
            foreach (var c in idx.CustomRuleSets) {
                crsEntries.Add(CloneCrsEntry(c));
                PinSnapshotFileLocked(c.PayloadFile, pinnedFiles);
            }
            localRules = [.. idx.LocalRules.Select(static r => r.Clone())];
            customNodes = [.. idx.CustomNodes.Select(static c => c.Clone())];
        }
        try {
            var subs = new List<HydratedSubscription>(subEntries.Count);
            foreach (var entry in subEntries) {
                var rawText = ReadRawPayload(ProfilesDirectory, entry.RawFile) ?? "";
                var payload = ReadNormalizedPayload(entry, rawText);
                if (NeedsDnsBackfill(payload, entry) && rawText.Length > 0)
                    MergeHostsAndDnsFromRaw(payload, rawText);
                subs.Add(HydrateEntry(entry, payload, rawText));
            }
            var ruleSets = new List<HydratedCustomRuleSet>(crsEntries.Count);
            foreach (var e in crsEntries) {
                var rules = ReadJsonPayload(RemoteRulesDirectory, e.PayloadFile, J.Default.CustomRuleSetPayload)?.Rules ?? [];
                ruleSets.Add(HydrateCrsEntry(e, rules));
            }
            return new BackupData {
                Settings = settings, ActiveSub = activeSub, Selected = selected,
                Subscriptions = subs, CustomRuleSets = ruleSets,
                LocalRules = localRules, CustomNodes = customNodes
            };
        } finally {
            if (pinnedFiles.Count > 0)
                lock (_gate) UnpinSnapshotFilesLocked(pinnedFiles);
        }
    }

    public void ReplaceSnapshot(BackupData snapshot) => Transact(idx => {
        Arg(snapshot == null, "Backup snapshot is missing.");
        var subs = snapshot!.Subscriptions ?? [];
        var ruleSets = snapshot.CustomRuleSets ?? [];
        var localRules = snapshot.LocalRules ?? [];
        var customNodes = snapshot.CustomNodes ?? [];
        Arg(subs.Count > MaxSubscriptions, $"Subscription limit reached ({MaxSubscriptions}).");
        Arg(ruleSets.Count > MaxCustomRuleSets, $"Custom rule-set limit reached ({MaxCustomRuleSets}).");
        Arg(localRules.Count > MaxLocalRules, $"Local rule limit reached ({MaxLocalRules}).");
        Arg(customNodes.Count > MaxCustomNodes, $"Custom node limit reached ({MaxCustomNodes}).");
        var prevProf = idx.Subscriptions.SelectMany(static s => new[] { s.DataFile, s.RawFile })
            .OfType<string>().Where(static f => f.Length > 0).ToHashSet(SC.OrdinalIgnoreCase);
        var prevRules = idx.CustomRuleSets.Select(static c => c.PayloadFile)
            .OfType<string>().Where(static f => f.Length > 0).ToHashSet(SC.OrdinalIgnoreCase);
        List<string> stagedProf = [], stagedRules = [];
        try {
            var nextSettings = (snapshot.Settings ?? new()).Clone();
            RepairSettings(nextSettings);
            var nextLocal = localRules.Select(LocalRulesEngine.ValidateAndNormalize).ToList();
            foreach (var lr in nextLocal) Arg(lr.Id.Length > MaxIdLength, $"Local rule ID exceeds maximum length ({MaxIdLength}).");
            var nextCustom = SanitizeCustomNodes(customNodes);
            long totalNodes = 0, totalProvs = 0;
            HashSet<string> seenSubIds = new(SC.Ordinal), seenCrsIds = new(SC.Ordinal);
            List<SubscriptionIndexEntry> nextSubs = new(subs.Count);
            foreach (var sub in subs) {
                Arg(sub == null || string.IsNullOrWhiteSpace(sub.Id) || sub.Id.Length > MaxIdLength || !seenSubIds.Add(sub.Id),
                    "Snapshot contains missing, oversized, or duplicate subscription ID.");
                sub!.Nodes = [.. (sub.Nodes ?? []).OfType<ProxyNode>()];
                sub.ClashProxyProviders = ProxyProviderValidator.NormalizeProxyProviders(sub.ClashProxyProviders);
                Arg((totalNodes += sub.Nodes.Count) > MaxTotalSubscriptionNodes,
                    $"Total subscription proxy node limit reached ({MaxTotalSubscriptionNodes:N0}).");
                Arg((totalProvs += sub.ClashProxyProviders.Count) > MaxTotalProxyProviders,
                    $"Total proxy provider limit reached ({MaxTotalProxyProviders:N0}).");
                var (_, dataFile, rawFile) = StageSubscriptionPayload(sub, null, null, true, prevProf);
                if (!prevProf.Contains(dataFile)) stagedProf.Add(dataFile);
                if (rawFile is { Length: > 0 } rf && !prevProf.Contains(rf)) stagedProf.Add(rf);
                sub.ConfigHash = ModelFingerprints.ConfigFingerprint(sub);
                var entry = PopulateSubEntry(new(), sub, dataFile, rawFile, SanitizeFallbackNodes(sub.FallbackNodes), false);
                (entry.ObjectGeneration, entry.MetadataRevision, entry.SourceRevision, entry.ContentRevision) =
                    (AllocateObjectGeneration(idx), Math.Max(1L, entry.MetadataRevision),
                        Math.Max(1L, entry.SourceRevision), Math.Max(1L, entry.ContentRevision));
                nextSubs.Add(entry);
            }
            List<CustomRuleSetIndexEntry> nextCrs = new(ruleSets.Count);
            foreach (var crs in ruleSets) {
                Arg(crs == null || string.IsNullOrWhiteSpace(crs.Id) || crs.Id.Length > MaxIdLength || !seenCrsIds.Add(crs.Id),
                    "Snapshot contains missing, oversized, or duplicate custom rule-set ID.");
                crs!.Rules ??= [];
                var pf = StageCrs(crs.Id, null, crs.Rules, uniq: true);
                if (!prevRules.Contains(pf)) stagedRules.Add(pf);
                var entry = PopulateCrsEntry(new(), crs, pf, false);
                (entry.ObjectGeneration, entry.MetadataRevision, entry.SourceRevision, entry.ContentRevision) =
                    (AllocateObjectGeneration(idx), Math.Max(1L, entry.MetadataRevision),
                        Math.Max(1L, entry.SourceRevision), Math.Max(1L, entry.ContentRevision));
                nextCrs.Add(entry);
            }
            (idx.Settings, idx.Subscriptions, idx.Selected) = (nextSettings, nextSubs, snapshot.Selected);
            idx.ActiveSub = ResolveRestoredActiveSubId(snapshot.ActiveSub, nextSubs, static s => s.Id);
            (idx.CustomRuleSets, idx.CustomNodes, idx.LocalRules, idx.ManagedNodeOverride) = (nextCrs, nextCustom, nextLocal, null);
            (idx.SettingsRevision, idx.SelectionRevision, idx.LocalRulesRevision) =
                (idx.SettingsRevision + 1, idx.SelectionRevision + 1, idx.LocalRulesRevision + 1);
            CommitIndexLocked();
        } catch {
            var jOk = TransactionJournal.TryGetProtectedPayloadFiles(RootDirectory, out var jp);
            foreach (var f in stagedProf) DeletePayloadLocked(ProfilesDirectory, f, jp, jOk);
            foreach (var f in stagedRules) DeletePayloadLocked(RemoteRulesDirectory, f, jp, jOk);
            throw;
        }
        SyncScalarSettingsLocked();
        Interlocked.Increment(ref _customNodesVersion);
        Interlocked.Increment(ref _secretMaterialVersion);
        Interlocked.Increment(ref _storeEpoch);
        _cachedProfile = null;
        TryPostCommit(PruneOrphanPayloadsLocked);
    });
}
