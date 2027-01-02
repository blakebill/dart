using System.Buffers;
using System.Collections.Immutable;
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
    string Id, string Url, bool UpdateViaProxy, long StoreEpoch, long ObjectGeneration, long SourceRevision, long ContentRevision,
    string? PreferredUserAgent = null, string? Format = null);
public readonly record struct CustomRuleSetRefreshTicket(
    string Id, string Url, string Target, long StoreEpoch, long ObjectGeneration, long SourceRevision, long ContentRevision);
public readonly record struct TransactionTimingBreakdown(
    double LockWaitMs, double LockHoldMs, double CloneMs, double SerializeMs, double DiskWriteMs,
    double TotalMs, long AllocatedBytes, double WriteLockWaitMs = 0, double WriteLockHoldMs = 0);
public readonly record struct StoreStateStamp(long StoreEpoch, long StoreMutationVersion, long CustomNodesVersion);
public readonly record struct ActiveProfileSummary(SubscriptionMetadata? ActiveSubscription, int SubscriptionCount, int EnabledCustomNodeCount);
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
    public const int DefaultMaxCachedRuleSetEntries = MaxCustomRuleSets;
    public const long DefaultMaxCachedRuleSetLines = 500_000;
    public const int MaxLocalRules = 10_000;
    public const int MaxCustomNodes = 2000;
    public const int MaxTotalSubscriptionNodes = 100_000;
    public const int MaxTotalProxyProviders = 10_000;
    public const int MaxAutoUpdateMins = AppConstants.MaxAutoUpdateMinutes;
    private static readonly SearchValues<char> SafeIdChars = SearchValues.Create("abcdefghijklmnopqrstuvwxyz0123456789_-");
    private static readonly SearchValues<char> PayloadStemChars =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_-");
    private sealed record ScalarSettings(string Language, string Theme, int MixedPort, bool EnableTun, string ClashMode, bool UseBuiltinRules);
    private sealed record CachedRuleSetPayload(
        string Id, long ObjectGeneration, long ContentRevision, string? PayloadFile, ImmutableArray<string> Rules);

    private readonly Lock _gate = new();
    private readonly Lock _writeGate = new();
    private AppStoreIndex _index = new() { SchemaVersion = CurrentSchemaVersion };
    private (string Id, HydratedSubscription Sub)? _cachedProfile;
    private readonly Dictionary<string, LinkedListNode<CachedRuleSetPayload>> _ruleSetPayloadCache = new(SC.Ordinal);
    private readonly LinkedList<CachedRuleSetPayload> _ruleSetPayloadLru = new();
    private long _cachedRuleSetLineCount;
    private int _maxCachedRuleSetEntries = DefaultMaxCachedRuleSetEntries;
    private long _maxCachedRuleSetLines = DefaultMaxCachedRuleSetLines;
    private HashSet<string> _backupReferencedFiles = new(SC.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _pinnedSnapshotFiles = new(SC.OrdinalIgnoreCase);
    private readonly HashSet<string> _deferredProfileDeletes = new(SC.OrdinalIgnoreCase);
    private readonly HashSet<string> _deferredRuleDeletes = new(SC.OrdinalIgnoreCase);
    private volatile ScalarSettings _scalars = new("zh", "system", 7890, false, "rule", false);
    private long _customNodesVersion = 1, _customRuleSetsVersion = 1, _storeMutationVersion = 1, _secretMaterialVersion = 1, _storeEpoch = 1;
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
    [ThreadStatic] private static double t_lastGateWaitMs;
    [ThreadStatic] private static double t_lastGateHoldMs;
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
    public long CustomRuleSetsVersion => Volatile.Read(ref _customRuleSetsVersion);
    public long StoreMutationVersion => Volatile.Read(ref _storeMutationVersion);
    public long SecretMaterialVersion => Volatile.Read(ref _secretMaterialVersion);
    public long StoreEpoch => Volatile.Read(ref _storeEpoch);
    public long SettingsRevision => WithLock(static i => i.SettingsRevision);
    public long SelectionRevision => WithLock(static i => i.SelectionRevision);
    public long LocalRulesRevision => WithLock(static i => i.LocalRulesRevision);
    public int LocalRulesCount => WithLock(static i => i.LocalRules.Count);
    public int CustomRuleSetsCount => WithLock(static i => i.CustomRuleSets.Count);
    public bool IsBackupDegraded { get => Volatile.Read(ref field); private set => Volatile.Write(ref field, value); }
    public string RootDirectory { get; }
    internal bool HasCachedProfile => WithLock(_ => _cachedProfile.HasValue);
    internal string? CachedProfileIdForTest => WithLock(_ => _cachedProfile?.Id);
    internal int CachedRuleSetCountForTest => WithLock(_ => _ruleSetPayloadCache.Count);
    internal long CachedRuleSetLineCountForTest => WithLock(_ => _cachedRuleSetLineCount);
    internal int MaxCachedRuleSetEntriesForTest {
        get => WithLock(_ => _maxCachedRuleSetEntries);
        set { lock (_gate) _maxCachedRuleSetEntries = value; }
    }
    internal long MaxCachedRuleSetLinesForTest {
        get => WithLock(_ => _maxCachedRuleSetLines);
        set { lock (_gate) _maxCachedRuleSetLines = value; }
    }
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

    private T Transact<T>(Func<AppStoreIndex, T> fn) {
        if (EnableTransactionTimingForTest) return TransactTimed(fn, cloneIndex: true);
        lock (_writeGate) return fn(CloneIndex(_index));
    }

    private T TransactFast<T>(Func<AppStoreIndex, T> fn) {
        if (EnableTransactionTimingForTest) return TransactTimed(fn, cloneIndex: false);
        lock (_writeGate) return fn(_index);
    }

    private void TransactFast(Action<AppStoreIndex> fn) => TransactFast(idx => {
        fn(idx); return 0;
    });

    private T TransactTimed<T>(Func<AppStoreIndex, T> fn, bool cloneIndex) {
        var totalT0 = Stopwatch.GetTimestamp();
        var alloc0 = GC.GetAllocatedBytesForCurrentThread();
        t_lastSerializeMs = 0;
        t_lastDiskWriteMs = 0;
        t_lastGateWaitMs = 0;
        t_lastGateHoldMs = 0;
        double writeWaitMs = 0, writeHoldMs = 0, cloneMs = 0;
        try {
            var waitT0 = Stopwatch.GetTimestamp();
            lock (_writeGate) {
                var lockT0 = Stopwatch.GetTimestamp();
                writeWaitMs = Stopwatch.GetElapsedTime(waitT0, lockT0).TotalMilliseconds;
                try {
                    if (cloneIndex) {
                        var cloneT0 = Stopwatch.GetTimestamp();
                        var candidate = CloneIndex(_index);
                        cloneMs = Stopwatch.GetElapsedTime(cloneT0).TotalMilliseconds;
                        return fn(candidate);
                    }
                    return fn(_index);
                } finally {
                    writeHoldMs = Stopwatch.GetElapsedTime(lockT0).TotalMilliseconds;
                }
            }
        } finally {
            var totalMs = Stopwatch.GetElapsedTime(totalT0).TotalMilliseconds;
            var allocBytes = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - alloc0);
            LastTransactionTimingForTest = new(
                t_lastGateWaitMs, t_lastGateHoldMs, cloneMs, t_lastSerializeMs, t_lastDiskWriteMs, totalMs, allocBytes,
                writeWaitMs, writeHoldMs);
        }
    }

    private void Transact(Action<AppStoreIndex> fn) => Transact(idx => {
        fn(idx); return 0;
    });
    private static void TryPostCommit(Action action) => Try(action);

    private void CommitFast(
        Func<AppStoreIndex, bool> mutate,
        bool skipBackupMirror = false,
        Action<AppStoreIndex>? onPublishedUnderGate = null) => TransactFast(idx => {
            var cand = ShallowCloneIndex(idx);
            if (!mutate(cand)) return;
            PersistAndPublishWriteLocked(cand, skipBackupMirror: skipBackupMirror, onPublishedUnderGate: onPublishedUnderGate);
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

    private static AppStoreIndex ShallowCloneIndex(AppStoreIndex src) => new() {
        SchemaVersion = src.SchemaVersion, Subscriptions = src.Subscriptions,
        Settings = src.Settings, Selected = src.Selected, ActiveSub = src.ActiveSub,
        CustomRuleSets = src.CustomRuleSets, LocalRules = src.LocalRules, CustomNodes = src.CustomNodes,
        LastRunning = src.LastRunning, OwnedSystemProxyServer = src.OwnedSystemProxyServer,
        OwnedSystemProxyRestore = src.OwnedSystemProxyRestore,
        PendingUwpLoopbackSids = src.PendingUwpLoopbackSids,
        ManagedNodeOverride = src.ManagedNodeOverride, LastSeenAppVersion = src.LastSeenAppVersion,
        GeoUpdatedAt = src.GeoUpdatedAt, GeoAttemptedAt = src.GeoAttemptedAt,
        NextObjectGeneration = src.NextObjectGeneration, SettingsRevision = src.SettingsRevision,
        SelectionRevision = src.SelectionRevision, LocalRulesRevision = src.LocalRulesRevision
    };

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
        lock (_writeGate) {
            HadExistingConfigOnLoad = File.Exists(ConfigPath) || File.Exists(ConfigBackupPath);
            var rawBak = TryRead(ConfigBackupPath);
            var bakLoaded = TryParse(rawBak);
            var initialBackupRefs = CollectReferencedPayloadFiles(bakLoaded);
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
            var candidate = loaded ?? new AppStoreIndex { SchemaVersion = CurrentSchemaVersion };
            var dirty = RepairIndex(candidate);
            lock (_gate) {
                _backupReferencedFiles = initialBackupRefs;
                _index = candidate;
                SyncScalarSettingsLocked();
            }
            if (dirty || !File.Exists(ConfigPath))
                PersistAndPublishWriteLocked(candidate, preserveRecovery: loaded == null && (hadCorrupt || File.Exists(RecoveryMarkerPath)));
        }
    }

    public void PruneOrphanPayloads() { lock (_writeGate) PruneOrphanPayloadsWriteLocked(); }
    internal List<string> GetReferencedPayloadFiles() => WithLock<List<string>>(static i => [.. CollectReferencedPayloadFiles(i)]);
    public void TrimMemoryCache() {
        lock (_gate) {
            _cachedProfile = null;
            ClearCachedRuleSetPayloadsLocked();
        }
    }

    private static ImmutableArray<string> ToImmutableRules(List<string>? rules) =>
        rules is not { Count: > 0 } ? [] : [.. rules];

    private static bool MatchesRuleSetIdentity(CustomRuleSetIndexEntry current, CustomRuleSetIndexEntry snapshot) =>
        current.ObjectGeneration == snapshot.ObjectGeneration
        && current.ContentRevision == snapshot.ContentRevision
        && EqI(current.PayloadFile, snapshot.PayloadFile);

    private bool TryGetCachedRuleSetPayloadLocked(CustomRuleSetIndexEntry entry, out ImmutableArray<string> rules) {
        if (_ruleSetPayloadCache.TryGetValue(entry.Id, out var node)) {
            var cached = node.Value;
            if (cached.ObjectGeneration == entry.ObjectGeneration
                && cached.ContentRevision == entry.ContentRevision
                && EqI(cached.PayloadFile, entry.PayloadFile)) {
                if (node != _ruleSetPayloadLru.First) {
                    _ruleSetPayloadLru.Remove(node);
                    _ruleSetPayloadLru.AddFirst(node);
                }
                rules = cached.Rules;
                return true;
            }
            _ruleSetPayloadCache.Remove(entry.Id);
            _ruleSetPayloadLru.Remove(node);
            _cachedRuleSetLineCount -= cached.Rules.Length;
        }
        rules = default;
        return false;
    }

    private void PutCachedRuleSetPayloadLocked(CustomRuleSetIndexEntry entry, ImmutableArray<string> rules) {
        var normalized = rules.IsDefault ? [] : rules;
        EvictCachedRuleSetPayloadLocked(entry.Id);
        var maxEntries = _maxCachedRuleSetEntries;
        var maxLines = _maxCachedRuleSetLines;
        if (maxEntries <= 0 || maxLines < 0 || normalized.Length > maxLines) return;
        while ((_ruleSetPayloadCache.Count >= maxEntries || _cachedRuleSetLineCount + normalized.Length > maxLines)
            && _ruleSetPayloadLru.Last is { } tail) {
            _ruleSetPayloadLru.RemoveLast();
            _ruleSetPayloadCache.Remove(tail.Value.Id);
            _cachedRuleSetLineCount -= tail.Value.Rules.Length;
        }
        var node = _ruleSetPayloadLru.AddFirst(
            new CachedRuleSetPayload(entry.Id, entry.ObjectGeneration, entry.ContentRevision, entry.PayloadFile, normalized));
        _ruleSetPayloadCache[entry.Id] = node;
        _cachedRuleSetLineCount += normalized.Length;
    }

    private void EvictCachedRuleSetPayloadLocked(string id) {
        if (_ruleSetPayloadCache.Remove(id, out var node)) {
            _ruleSetPayloadLru.Remove(node);
            _cachedRuleSetLineCount -= node.Value.Rules.Length;
        }
    }

    private void ClearCachedRuleSetPayloadsLocked() {
        _ruleSetPayloadCache.Clear();
        _ruleSetPayloadLru.Clear();
        _cachedRuleSetLineCount = 0;
    }

    private void PopulateCachedRuleSetPayloadsLocked(
        long storeEpoch, List<(CustomRuleSetIndexEntry Entry, ImmutableArray<string> Rules)> crsToCache) {
        if (Volatile.Read(ref _storeEpoch) != storeEpoch) return;
        var currentList = _index.CustomRuleSets;
        if (currentList.Count == 0) return;
        if (crsToCache.Count <= 4) {
            foreach (var (entry, rules) in crsToCache) {
                if (currentList.FirstOrDefault(c => c.Id == entry.Id) is { } cur
                    && MatchesRuleSetIdentity(cur, entry))
                    PutCachedRuleSetPayloadLocked(cur, rules);
            }
            return;
        }
        var byId = new Dictionary<string, CustomRuleSetIndexEntry>(currentList.Count, SC.Ordinal);
        foreach (var cur in currentList) byId[cur.Id] = cur;
        foreach (var (entry, rules) in crsToCache) {
            if (byId.TryGetValue(entry.Id, out var cur) && MatchesRuleSetIdentity(cur, entry))
                PutCachedRuleSetPayloadLocked(cur, rules);
        }
    }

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
            if (SubscriptionService.NormalizeKnownUserAgent(s.PreferredUserAgent) is var ua && !Eq(s.PreferredUserAgent, ua))
                (s.PreferredUserAgent, ch) = (ua, true);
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
        s.BindAddress = Norm(s.BindAddress, AC.NormalizeBindAddress(s.BindAddress));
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
        FixList(s.SmartRegions, NodeRegionDetector.NormalizeSmartRegions(s.SmartRegions), v => s.SmartRegions = v);
        FixList(s.TunBypassCidrs, ModelNormalizers.NormalizeTunBypassCidrs(s.TunBypassCidrs), v => s.TunBypassCidrs = v);
        FixList(s.TunBypassProcesses, ModelNormalizers.NormalizeTunBypassProcesses(s.TunBypassProcesses), v => s.TunBypassProcesses = v);
        FixList(s.TunBypassDomains, ModelNormalizers.NormalizeTunBypassDomains(s.TunBypassDomains), v => s.TunBypassDomains = v);
        FixList(s.SystemProxyBypass, ModelNormalizers.NormalizeSystemProxyBypass(s.SystemProxyBypass), v => s.SystemProxyBypass = v);
        string? normMain = null;
        if (!string.IsNullOrWhiteSpace(s.MainConfigYaml)) {
            var trimmed = SubscriptionService.NormalizeEditorLineEndings(s.MainConfigYaml).Trim();
            if (trimmed.Length > 0 && trimmed.Length <= CB.MaxMainConfigYamlChars) normMain = trimmed;
        }
        s.MainConfigYaml = Norm(s.MainConfigYaml, normMain);
        string? normGlobalMerge = null;
        if (!string.IsNullOrWhiteSpace(s.GlobalProfileMergeYaml)) {
            var trimmed = SubscriptionService.NormalizeEditorLineEndings(s.GlobalProfileMergeYaml).Trim();
            if (trimmed.Length > 0 && trimmed.Length <= CB.MaxMainConfigYamlChars) normGlobalMerge = trimmed;
        }
        s.GlobalProfileMergeYaml = Norm(s.GlobalProfileMergeYaml, normGlobalMerge);
        return ch;
    }

    public static void ValidateSettingsCandidate(AppSettings s) {
        Arg(s.MixedPort is < 1 or > 65535, "Mixed proxy port must be between 1 and 65535.");
        Arg(s.ClashApiPort is < 1 or > 65535, "Clash API port must be between 1 and 65535.");
        Arg(s.MixedPort == s.ClashApiPort, "Mixed proxy port and Clash API port cannot be identical.");
        Arg(!string.IsNullOrWhiteSpace(s.BindAddress) && !AC.IsValidBindAddress(s.BindAddress),
            "Bind address must be '*' or a valid IPv4/IPv6 address.");
        Arg(!IsValidDnsAddress(s.DnsRemote), "Invalid remote DNS server address.");
        Arg(!IsValidDnsAddress(s.DnsLocal), "Invalid local DNS server address.");
        Arg(!IsHttpUrl(s.TestUrl), "Latency test URL must be an http:// or https:// URL.");
        Arg(s.MainConfigYaml is { Length: > CB.MaxMainConfigYamlChars }, "Main configuration YAML exceeds 512 KB size limit.");
        Arg(s.GlobalProfileMergeYaml is { Length: > CB.MaxMainConfigYamlChars }, "Global profile merge YAML exceeds 512 KB size limit.");
        RepairSettings(s);
    }

    public static bool IsValidDnsAddress(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Trim() is var s && !s.Any(char.IsWhiteSpace)
        && (((s.Contains('.') || s.Contains(':')) && IPAddress.TryParse(s, out _)) || (Uri.TryCreate(s, UriKind.Absolute, out var u)
            && !string.IsNullOrWhiteSpace(u.Host) && u.Scheme is "https" or "tls" or "h3" or "http3" or "tcp" or "udp"));

    private void PersistAndPublishWriteLocked(
        AppStoreIndex candidate,
        bool preserveRecovery = false,
        bool skipBackupMirror = false,
        Action<AppStoreIndex>? onPublishedUnderGate = null) {
        var timed = EnableTransactionTimingForTest;
        var serT0 = timed ? Stopwatch.GetTimestamp() : 0L;
        var json = JsonSerializer.Serialize(candidate, J.Default.AppStoreIndex);
        if (timed) t_lastSerializeMs += Stopwatch.GetElapsedTime(serT0).TotalMilliseconds;
        BeforePersistIndexHookForTest?.Invoke();

        var diskT0 = timed ? Stopwatch.GetTimestamp() : 0L;
        try {
            FileUtils.WriteTextAtomic(ConfigPath, json);
        } finally {
            if (timed) t_lastDiskWriteMs += Stopwatch.GetElapsedTime(diskT0).TotalMilliseconds;
        }

        var waitT0 = timed ? Stopwatch.GetTimestamp() : 0L;
        lock (_gate) {
            var lockT0 = timed ? Stopwatch.GetTimestamp() : 0L;
            if (timed) t_lastGateWaitMs += Stopwatch.GetElapsedTime(waitT0, lockT0).TotalMilliseconds;
            try {
                _index = candidate;
                Interlocked.Increment(ref _storeMutationVersion);
                onPublishedUnderGate?.Invoke(candidate);
            } finally {
                if (timed) t_lastGateHoldMs += Stopwatch.GetElapsedTime(lockT0).TotalMilliseconds;
            }
        }

        if (preserveRecovery || (File.Exists(RecoveryMarkerPath) && candidate.Subscriptions.Count == 0)) return;
        if (skipBackupMirror && !IsBackupDegraded && File.Exists(ConfigBackupPath)) return;

        var bakT0 = timed ? Stopwatch.GetTimestamp() : 0L;
        try {
            FileUtils.WriteTextAtomic(ConfigBackupPath, json);
            var backupRefs = CollectReferencedPayloadFiles(candidate);
            var bakWaitT0 = timed ? Stopwatch.GetTimestamp() : 0L;
            lock (_gate) {
                var bakLockT0 = timed ? Stopwatch.GetTimestamp() : 0L;
                if (timed) t_lastGateWaitMs += Stopwatch.GetElapsedTime(bakWaitT0, bakLockT0).TotalMilliseconds;
                try {
                    _backupReferencedFiles = backupRefs;
                } finally {
                    if (timed) t_lastGateHoldMs += Stopwatch.GetElapsedTime(bakLockT0).TotalMilliseconds;
                }
            }
            IsBackupDegraded = false;
            FileUtils.TryDelete(RecoveryMarkerPath);
        } catch {
            IsBackupDegraded = true;
        } finally {
            if (timed) t_lastDiskWriteMs += Stopwatch.GetElapsedTime(bakT0).TotalMilliseconds;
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

    private bool IsReferencedByIndexLocked(AppStoreIndex idx, string dir, string fileName) =>
        EqI(dir, ProfilesDirectory)
            ? idx.Subscriptions.Any(s => EqI(s.DataFile, fileName) || EqI(s.RawFile, fileName))
            : EqI(dir, RemoteRulesDirectory) && idx.CustomRuleSets.Any(c => EqI(c.PayloadFile, fileName));

    private bool IsPayloadPinnedOrBackupProtected(string fileName) {
        lock (_gate) return _pinnedSnapshotFiles.ContainsKey(fileName) || _backupReferencedFiles.Contains(fileName);
    }

    private bool IsPayloadProtectedWriteLocked(string? fileName, HashSet<string>? journalProtected = null, bool journalReadable = true) {
        if (string.IsNullOrEmpty(fileName)) return false;
        if (!journalReadable) return true;
        if (IsPayloadPinnedOrBackupProtected(fileName)) return true;
        if (journalProtected != null) return journalProtected.Contains(fileName);
        return !TransactionJournal.TryGetProtectedPayloadFiles(RootDirectory, out var jp) || jp.Contains(fileName);
    }

    private void PinSnapshotFileLocked(string? fileName, List<string> pinned) {
        if (!IsValidPayloadFileName(fileName)) return;
        _pinnedSnapshotFiles[fileName!] = _pinnedSnapshotFiles.GetValueOrDefault(fileName!) + 1;
        pinned.Add(fileName!);
    }

    private List<(string Dir, string File)>? UnpinSnapshotFilesLocked(List<string> pinned) {
        List<string>? released = null;
        foreach (var f in pinned) {
            if (!_pinnedSnapshotFiles.TryGetValue(f, out var cnt)) continue;
            if (cnt <= 1) { _pinnedSnapshotFiles.Remove(f); (released ??= []).Add(f); } else _pinnedSnapshotFiles[f] = cnt - 1;
        }
        if (released == null || (_deferredProfileDeletes.Count == 0 && _deferredRuleDeletes.Count == 0)) return null;
        List<(string Dir, string File)>? toDelete = null;
        foreach (var f in released) {
            if (_deferredProfileDeletes.Remove(f) && !_backupReferencedFiles.Contains(f)
                && !_index.Subscriptions.Any(s => EqI(s.DataFile, f) || EqI(s.RawFile, f)))
                (toDelete ??= []).Add((ProfilesDirectory, f));
            if (_deferredRuleDeletes.Remove(f) && !_backupReferencedFiles.Contains(f)
                && !_index.CustomRuleSets.Any(c => EqI(c.PayloadFile, f)))
                (toDelete ??= []).Add((RemoteRulesDirectory, f));
        }
        return toDelete;
    }

    private void ExecuteDeferredPayloadDeletes(List<(string Dir, string File)>? toDelete) {
        if (toDelete is not { Count: > 0 }) return;
        if (!TransactionJournal.TryGetProtectedPayloadFiles(RootDirectory, out var jp)) return;
        foreach (var (dir, fileName) in toDelete) {
            if (jp.Contains(fileName)) continue;
            var p = Path.Combine(dir, fileName);
            FileUtils.TryDelete(p);
            FileUtils.TryDelete(p + ".bak");
        }
    }

    private void UnpinSnapshotFiles(List<string> pinned) {
        List<(string Dir, string File)>? toDelete;
        lock (_gate) toDelete = UnpinSnapshotFilesLocked(pinned);
        ExecuteDeferredPayloadDeletes(toDelete);
    }

    private void PruneOrphanPayloadsWriteLocked() {
        if (File.Exists(RecoveryMarkerPath)) return;
        if (!TransactionJournal.TryGetProtectedPayloadFiles(RootDirectory, out var journalProtected)) return;
        HashSet<string> keepProfile, keepRule;
        lock (_gate) {
            keepProfile = _index.Subscriptions.SelectMany(static s => new[] { s.DataFile, s.RawFile })
                .Concat(_backupReferencedFiles).Concat(journalProtected)
                .Where(static f => !string.IsNullOrEmpty(f))
                .SelectMany(static f => new[] { f!, f + ".bak" }).ToHashSet(SC.OrdinalIgnoreCase);
            keepRule = _index.CustomRuleSets.Select(static c => c.PayloadFile)
                .Concat(_backupReferencedFiles).Concat(journalProtected)
                .Where(static f => !string.IsNullOrEmpty(f))
                .SelectMany(static f => new[] { f!, f + ".bak" }).ToHashSet(SC.OrdinalIgnoreCase);
        }
        void Clean(string dir, HashSet<string> keep, bool isProfile) {
            if (!Directory.Exists(dir)) return;
            foreach (var p in Directory.EnumerateFiles(dir)) {
                var fn = Path.GetFileName(p);
                if (keep.Contains(fn)) continue;
                bool canDelete;
                lock (_gate) {
                    if (_pinnedSnapshotFiles.ContainsKey(fn)) {
                        (isProfile ? _deferredProfileDeletes : _deferredRuleDeletes).Add(fn);
                        canDelete = false;
                    } else if (fn.EndsWith(".bak", IC) && _pinnedSnapshotFiles.ContainsKey(fn[..^4])) {
                        canDelete = false;
                    } else {
                        canDelete = !_backupReferencedFiles.Contains(fn);
                    }
                }
                if (canDelete) FileUtils.TryDelete(p);
            }
        }
        Clean(ProfilesDirectory, keepProfile, isProfile: true);
        Clean(RemoteRulesDirectory, keepRule, isProfile: false);
    }

    private static bool FileHasDigest(string path, string digest) {
        try { return File.Exists(path) && EqI(FileUtils.Sha256File(path), digest); } catch { return false; }
    }

    private string StagePayloadBytesWriteLocked(string dir, string id, string? cur, byte[] bytes, string ext, bool forceUnique = false) {
        Directory.CreateDirectory(dir);
        var digest = FileUtils.Sha256Hex(bytes);
        if (!forceUnique && IsValidPayloadFileName(cur, ext) && FileHasDigest(Path.Combine(dir, cur!), digest)) return cur!;
        var plain = $"{SafeId(id)}.{ext}";
        var name = !forceUnique && string.IsNullOrEmpty(cur) && !IsPayloadProtectedWriteLocked(plain)
            ? plain : $"{SafeId(id)}-{digest[..24]}.{ext}";
        var target = Path.Combine(dir, name);
        if (!FileHasDigest(target, digest)) FileUtils.WriteBytesAtomic(target, bytes);
        return name;
    }

    private string StageJsonWriteLocked<T>(string dir, string id, string? cur, T val, JsonTypeInfo<T> ti, bool forceUnique = false) =>
        StagePayloadBytesWriteLocked(dir, id, cur, JsonSerializer.SerializeToUtf8Bytes(val, ti), "json", forceUnique);

    private (SubscriptionPayload Payload, string DataFile, string? RawFile) StageSubscriptionPayload(
        HydratedSubscription sub, string? oldData, string? oldRaw,
        bool forceUnique = false, HashSet<string>? preserveFiles = null) {
        var payload = sub.ToPayload(sub.ClashDns != null || sub.ClashHosts.Count > 0 || !EqI(sub.Format, "clash"));
        payload.ClashHosts = SanitizeHosts(sub.ClashHosts);
        payload.ClashDns = sub.ClashDns?.Clone();
        payload.ClashProxyProviders = ProxyProviderValidator.NormalizeProxyProviders(sub.ClashProxyProviders);
        var dataFile = StageJsonWriteLocked(ProfilesDirectory, sub.Id, oldData, payload, J.Compact.SubscriptionPayload, forceUnique);
        try {
            var rawFile = sub.Raw == null ? oldRaw : sub.Raw.Length == 0 ? null
                : StagePayloadBytesWriteLocked(ProfilesDirectory, sub.Id, oldRaw, Encoding.UTF8.GetBytes(sub.Raw), "raw", forceUnique);
            return (payload, dataFile, rawFile);
        } catch {
            if (!forceUnique || (preserveFiles != null && !preserveFiles.Contains(dataFile)))
                CleanupStagedFileWriteLocked(ProfilesDirectory, oldData, dataFile);
            throw;
        }
    }

    private void DeletePayloadWriteLocked(
        string dir, string? fileName, HashSet<string>? journalProtected = null, bool journalReadable = true) {
        if (!IsValidPayloadFileName(fileName)) return;
        if (!journalReadable) return;
        if (journalProtected != null) {
            if (journalProtected.Contains(fileName!)) return;
        } else if (!TransactionJournal.TryGetProtectedPayloadFiles(RootDirectory, out var jp) || jp.Contains(fileName!)) {
            return;
        }
        lock (_gate) {
            if (_pinnedSnapshotFiles.ContainsKey(fileName!)) {
                if (EqI(dir, ProfilesDirectory)) _deferredProfileDeletes.Add(fileName!);
                else if (EqI(dir, RemoteRulesDirectory)) _deferredRuleDeletes.Add(fileName!);
                return;
            }
            if (_backupReferencedFiles.Contains(fileName!) || IsReferencedByIndexLocked(_index, dir, fileName!)) return;
        }
        var p = Path.Combine(dir, fileName!);
        FileUtils.TryDelete(p);
        FileUtils.TryDelete(p + ".bak");
    }

    private void CleanupStagedFileWriteLocked(
        string dir, string? oldFile, string? newFile, HashSet<string>? journalProtected = null, bool journalReadable = true) {
        if (!string.IsNullOrEmpty(newFile) && !EqI(newFile, oldFile))
            DeletePayloadWriteLocked(dir, newFile, journalProtected, journalReadable);
    }

    private void CleanupStagedSubscriptionFilesWriteLocked(string? oldData, string? newData, string? oldRaw, string? newRaw) {
        var jOk = TransactionJournal.TryGetProtectedPayloadFiles(RootDirectory, out var jp);
        CleanupStagedFileWriteLocked(ProfilesDirectory, oldData, newData, jp, jOk);
        CleanupStagedFileWriteLocked(ProfilesDirectory, oldRaw, newRaw, jp, jOk);
    }

    private void RetirePayloadFileWriteLocked(
        string dir, string? oldFile, string? newFile, HashSet<string>? journalProtected = null, bool journalReadable = true) {
        if (!IsValidPayloadFileName(oldFile) || EqI(oldFile, newFile) || Path.Combine(dir, oldFile!) is var op && !File.Exists(op))
            return;
        if (IsValidPayloadFileName(newFile)) {
            try { File.Copy(op, Path.Combine(dir, newFile! + ".bak"), true); } catch { return; }
        }
        DeletePayloadWriteLocked(dir, oldFile, journalProtected, journalReadable);
    }

    private void RetireSubscriptionFilesPostCommitWriteLocked(
        string? oldData, string? newData, string? oldRaw, string? newRaw, bool retireRaw) =>
        TryPostCommit(() => {
            var jOk = TransactionJournal.TryGetProtectedPayloadFiles(RootDirectory, out var jp);
            RetirePayloadFileWriteLocked(ProfilesDirectory, oldData, newData, jp, jOk);
            if (retireRaw) RetirePayloadFileWriteLocked(ProfilesDirectory, oldRaw, newRaw, jp, jOk);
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

    private (SubscriptionIndexEntry Entry, long Epoch, List<string> PinnedFiles) PinSubscriptionSnapshotLocked(SubscriptionIndexEntry entry) {
        var pinnedFiles = new List<string>(2);
        PinSnapshotFileLocked(entry.DataFile, pinnedFiles);
        PinSnapshotFileLocked(entry.RawFile, pinnedFiles);
        return (CloneSubEntry(entry), Volatile.Read(ref _storeEpoch), pinnedFiles);
    }

    private HydratedSubscription HydratePinnedSubscription(SubscriptionIndexEntry entry) {
        var payload = ReadNormalizedPayload(entry, null);
        if (NeedsDnsBackfill(payload, entry) && !string.IsNullOrEmpty(entry.RawFile)
            && ReadRawPayload(ProfilesDirectory, entry.RawFile) is { Length: > 0 } src)
            MergeHostsAndDnsFromRaw(payload, src);
        return HydrateEntry(entry, payload, null);
    }

    private (HydratedSubscription Hydrated, SubscriptionPayload Payload, bool Backfilled) HydratePinnedSubscriptionWithDnsBackfill(
        SubscriptionIndexEntry entry, string? rawText = null) {
        var payload = ReadNormalizedPayload(entry, rawText);
        var backfilled = false;
        if (NeedsDnsBackfill(payload, entry)
            && (!string.IsNullOrEmpty(entry.RawFile) || !string.IsNullOrEmpty(rawText))) {
            if ((rawText ?? ReadRawPayload(ProfilesDirectory, entry.RawFile)) is { Length: > 0 } src)
                MergeHostsAndDnsFromRaw(payload, src);
            payload.DnsChecked = true;
            payload.DnsSchemaVersion = SubscriptionPayload.CurrentDnsSchemaVersion;
            backfilled = true;
        }
        return (HydrateEntry(entry, payload, rawText), payload, backfilled);
    }

    private void FinishSnapshotHydration(
        long storeEpoch, SubscriptionIndexEntry? subEntry, HydratedSubscription? hydratedForCache, List<string>? pinnedFiles,
        bool cloneForCache = true, bool preserveExistingCache = true,
        List<(CustomRuleSetIndexEntry Entry, ImmutableArray<string> Rules)>? crsToCache = null) {
        if (pinnedFiles is not { Count: > 0 } && hydratedForCache == null && crsToCache is not { Count: > 0 }) return;
        var cachedCopy = hydratedForCache == null
            ? null
            : (cloneForCache ? hydratedForCache.Clone(false) : hydratedForCache);
        List<(string Dir, string File)>? toDelete = null;
        lock (_gate) {
            if (cachedCopy != null && subEntry != null
                && (!preserveExistingCache || _cachedProfile?.Id != subEntry.Id)
                && IsSubscriptionSnapshotStillCurrentLocked(_index, subEntry.Id, storeEpoch, subEntry))
                _cachedProfile = (subEntry.Id, cachedCopy);
            if (crsToCache is { Count: > 0 }) PopulateCachedRuleSetPayloadsLocked(storeEpoch, crsToCache);
            if (pinnedFiles is { Count: > 0 }) toDelete = UnpinSnapshotFilesLocked(pinnedFiles);
        }
        ExecuteDeferredPayloadDeletes(toDelete);
    }

    private static List<string> CollectNodeNames(List<ProxyNode> nodes) {
        var names = new List<string>(nodes.Count);
        foreach (var n in nodes)
            if (n != null) names.Add(string.IsNullOrWhiteSpace(n.Name) ? "node" : n.Name);
        return names;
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
        List<(CustomRuleSetIndexEntry Entry, ImmutableArray<string> CachedRules, bool NeedsRead)> enabledCrsWork;
        List<EnabledRuleSetStamp> enabledCrsStamps;
        AppSettings settings;
        ManagedNodeOverride? nodeOverride;
        List<string>? pinnedFiles = null;
        List<(CustomRuleSetIndexEntry Entry, ImmutableArray<string> Rules)>? crsToCache = null;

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
                    enabledCrsWork = [];
                    enabledCrsStamps = [];
                    foreach (var c in idx.CustomRuleSets) {
                        if (!c.Enabled) continue;
                        var cloned = CloneCrsEntry(c);
                        enabledCrsStamps.Add(new(c.Id, c.ObjectGeneration, c.ContentRevision, c.Target));
                        if (TryGetCachedRuleSetPayloadLocked(c, out var cachedRules)) {
                            enabledCrsWork.Add((cloned, cachedRules, false));
                        } else {
                            enabledCrsWork.Add((cloned, default, true));
                            if (IsValidPayloadFileName(c.PayloadFile, "json")) {
                                pinnedFiles ??= [];
                                PinSnapshotFileLocked(c.PayloadFile, pinnedFiles);
                            }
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
                activeSub = HydratePinnedSubscription(activeSubToHydrate);
                hydratedForCache = activeSub;
            }

            var enabledRuleSets = new List<HydratedCustomRuleSet>(enabledCrsWork.Count);
            foreach (var (e, cachedRules, needsRead) in enabledCrsWork) {
                if (!needsRead) {
                    enabledRuleSets.Add(HydrateCrsEntry(e, cachedRules));
                    continue;
                }
                var loaded = ReadJsonPayload(RemoteRulesDirectory, e.PayloadFile, J.Default.CustomRuleSetPayload);
                if (loaded != null) {
                    var rulesList = loaded.Rules ?? [];
                    (crsToCache ??= []).Add((e, ToImmutableRules(rulesList)));
                    enabledRuleSets.Add(HydrateCrsEntry(e, rulesList));
                } else {
                    enabledRuleSets.Add(HydrateCrsEntry(e, []));
                }
            }

            return new(
                stamp, localRulesRev, settingsRev, selectionRev, activeSubId, activeSubMeta, activeSub,
                enabledCustomNodes, localRules, enabledRuleSets, enabledCrsStamps,
                settings, selectedNode, nodeOverride, lockWaitMs, lockHoldMs);
        } finally {
            FinishSnapshotHydration(stamp.StoreEpoch, activeSubToHydrate, hydratedForCache, pinnedFiles, crsToCache: crsToCache);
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
                activeSub = HydratePinnedSubscription(activeSubToHydrate);
                hydratedForCache = activeSub;
            }

            return new(stamp, activeSubId, activeSub, enabledCustomNodes);
        } finally {
            FinishSnapshotHydration(stamp.StoreEpoch, activeSubToHydrate, hydratedForCache, pinnedFiles);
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
                mainConfigChanged = !Eq(i.Settings.MainConfigYaml, cand.MainConfigYaml)
                    || !Eq(i.Settings.GlobalProfileMergeYaml, cand.GlobalProfileMergeYaml);
                (i.Settings, i.SettingsRevision) = (cand, i.SettingsRevision + 1);
                committed = cand.Clone();
                return true;
            },
            onPublishedUnderGate: _ => {
                if (mainConfigChanged) Interlocked.Increment(ref _secretMaterialVersion);
                SyncScalarSettingsLocked();
            });
        return committed;
    }
    public string? ActiveSubId {
        get => WithLock(static i => i.ActiveSub);
        internal set => CommitFast(i => {
            (i.ActiveSub, i.SelectionRevision) = (value, i.SelectionRevision + 1);
            return true;
        });
    }
    public string? SelectedNode {
        get => WithLock(static i => i.Selected);
        set => CommitFast(i => {
            (i.Selected, i.SelectionRevision) = (value, i.SelectionRevision + 1);
            return true;
        });
    }
    public bool LastRunning {
        get => WithLock(static i => i.LastRunning);
        set => CommitFast(i => {
            if (i.LastRunning == value) return false;
            i.LastRunning = value;
            return true;
        }, skipBackupMirror: true);
    }
    public (string? Server, ProxyRegistrySnapshot? Restore) GetSystemProxyOwnership() =>
        WithLock(static i => (i.OwnedSystemProxyServer, CloneProxySnapshot(i.OwnedSystemProxyRestore)));
    public void SetSystemProxyOwnership(string? server, ProxyRegistrySnapshot? restore) => CommitFast(i => {
        (i.OwnedSystemProxyServer, i.OwnedSystemProxyRestore) = (server, CloneProxySnapshot(restore));
        return true;
    });
    public List<string>? GetPendingUwpSids() => WithLock(static i => i.PendingUwpLoopbackSids?.ToList());
    public void SetPendingUwpSids(List<string>? sids) => CommitFast(i => {
        i.PendingUwpLoopbackSids = sids?.ToList();
        return true;
    });
    public ManagedNodeOverride? GetNodeOverride() => WithLock(static i => i.ManagedNodeOverride?.Clone());
    public void SetNodeOverride(ManagedNodeOverride? value) => CommitFast(i => {
        (i.ManagedNodeOverride, i.SelectionRevision) = (value?.Clone(), i.SelectionRevision + 1);
        return true;
    });
    public void CommitProfileActivation(string? activeSubId, bool clearIncompatibleOverride = true) => CommitFast(i => {
        if (activeSubId != null && i.Subscriptions.All(s => s.Id != activeSubId))
            throw new KeyNotFoundException($"Profile '{activeSubId}' not found.");
        i.ActiveSub = activeSubId;
        if (clearIncompatibleOverride && i.ManagedNodeOverride is { } ov
            && (string.IsNullOrEmpty(activeSubId) || string.IsNullOrEmpty(ov.ProfileId) || !Eq(ov.ProfileId, activeSubId)))
            i.ManagedNodeOverride = null;
        i.SelectionRevision++;
        return true;
    });
    public void CommitRoutingSelection(string? selectedNode, ManagedNodeOverride? nodeOverride, bool updateOverride = false) => CommitFast(i => {
        i.Selected = selectedNode;
        if (updateOverride) i.ManagedNodeOverride = nodeOverride?.Clone();
        i.SelectionRevision++;
        return true;
    });
    public (long UpdatedAt, long AttemptedAt) GetGeoTimestamps() => WithLock(static i => (i.GeoUpdatedAt, i.GeoAttemptedAt));
    public void SetGeoTimestamps(long? updatedAt = null, long? attemptedAt = null) => CommitFast(i => {
        var (nu, na) = (updatedAt ?? i.GeoUpdatedAt, attemptedAt ?? i.GeoAttemptedAt);
        if (nu == i.GeoUpdatedAt && na == i.GeoAttemptedAt) return false;
        (i.GeoUpdatedAt, i.GeoAttemptedAt) = (nu, na);
        return true;
    }, skipBackupMirror: true);
    public string? GetLastSeenAppVersion() => WithLock(static i => i.LastSeenAppVersion);
    public void SetLastSeenAppVersion(string? version) => CommitFast(i => {
        var n = AC.NormalizeVersionString(version);
        if (Eq(i.LastSeenAppVersion, n)) return false;
        i.LastSeenAppVersion = n;
        return true;
    }, skipBackupMirror: true);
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

    public List<SubscriptionMetadata> ListSubscriptions(Func<string, bool>? canRollbackPredicate = null) {
        var list = WithLock(static i => {
            var subs = i.Subscriptions;
            var copy = new List<SubscriptionMetadata>(subs.Count);
            foreach (var s in subs) copy.Add(ToMetadataCopy(s));
            return copy;
        });
        if (canRollbackPredicate != null) {
            foreach (var m in list) m.CanRollback = canRollbackPredicate(m.Id);
        }
        return list;
    }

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

    public ActiveProfileSummary GetActiveProfileSummary(string? activeProfileId) {
        lock (_gate) {
            var subs = _index.Subscriptions;
            SubscriptionMetadata? activeSub = null;
            if (!string.IsNullOrWhiteSpace(activeProfileId) && !Eq(activeProfileId, AC.CustomOnlyProfileId)) {
                foreach (var s in subs) {
                    if (!Eq(s.Id, activeProfileId)) continue;
                    activeSub = ToMetadataCopy(s);
                    break;
                }
            }
            var enabledCustomNodes = 0;
            foreach (var c in _index.CustomNodes) {
                if (c.Enabled) enabledCustomNodes++;
            }
            return new(activeSub, subs.Count, enabledCustomNodes);
        }
    }

    public void SetSubscriptionFallbackNodes(string id, IReadOnlyList<FallbackNodeEntry>? entries) => Transact(i => {
        var e = FindSubOrThrow(i, id);
        e.FallbackNodes = SanitizeFallbackNodes(entries);
        e.MetadataRevision++;
        PersistAndPublishWriteLocked(i, onPublishedUnderGate: _ => {
            if (_cachedProfile?.Id == id) _cachedProfile = null;
        });
    });

    public static string? SanitizeOverrideYaml(string? raw) {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = SubscriptionService.NormalizeEditorLineEndings(raw).Trim();
        if (trimmed.Length == 0) return null;
        Arg(trimmed.Length > CB.MaxMainConfigYamlChars, "Profile override YAML exceeds 512 KB size limit.");
        return trimmed;
    }

    public void SetSubscriptionOverrideYaml(string id, string? overrideYaml) => Transact(i => {
        var e = FindSubOrThrow(i, id);
        e.OverrideYaml = SanitizeOverrideYaml(overrideYaml);
        e.MetadataRevision++;
        PersistAndPublishWriteLocked(i, onPublishedUnderGate: _ => {
            Interlocked.Increment(ref _secretMaterialVersion);
            if (_cachedProfile?.Id == id) _cachedProfile = null;
        });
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
        SubscriptionIndexEntry snapshotEntry;
        long snapshotEpoch;
        List<string> pinnedFiles;
        lock (_gate) {
            if (_index.Subscriptions.FirstOrDefault(s => s.Id == id) is not { } entry) return notFoundValue;
            if (_cachedProfile is { } cached && Eq(cached.Id, id)) return project(cached.Sub);
            (snapshotEntry, snapshotEpoch, pinnedFiles) = PinSubscriptionSnapshotLocked(entry);
        }
        HydratedSubscription? hydratedForCache = null;
        try {
            var (hydrated, payload, backfilled) = HydratePinnedSubscriptionWithDnsBackfill(snapshotEntry);
            var result = project(hydrated);
            if (backfilled) {
                TryPersistDnsBackfill(id, snapshotEpoch, snapshotEntry, payload, hydrated, includeRaw: false, populateCache: true);
            } else {
                hydratedForCache = hydrated;
            }
            return result;
        } finally {
            FinishSnapshotHydration(snapshotEpoch, snapshotEntry, hydratedForCache, pinnedFiles, cloneForCache: false, preserveExistingCache: false);
        }
    }

    public List<PolicyGroup> GetSubscriptionPolicyGroups(string? id) =>
        ProjectSubscription<List<PolicyGroup>>(id, static sub =>
            [.. (sub.PolicyGroups ?? []).OfType<PolicyGroup>().Select(static g => g.Clone())], []);

    public int GetSubscriptionRuleCount(string? id) =>
        ProjectSubscription(id, static sub => sub.ClashRules?.Count ?? 0, 0);

    internal (bool HasActiveSubClashRules, List<string>? SubNodeNames, List<(string Id, string BaseName)>? EnabledCustomNodes)
        CaptureActiveProfileTakeoverInputs() {
        SubscriptionIndexEntry snapshotEntry;
        long snapshotEpoch;
        List<string> pinnedFiles;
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
                return (true, CollectNodeNames(cached.Sub.Nodes), enabledCustom);
            }
            (snapshotEntry, snapshotEpoch, pinnedFiles) = PinSubscriptionSnapshotLocked(entry);
        }

        HydratedSubscription? hydratedForCache = null;
        try {
            var hydrated = HydratePinnedSubscription(snapshotEntry);
            var hasRules = (hydrated.ClashRules?.Count ?? 0) > 0;
            var subNames = hasRules ? CollectNodeNames(hydrated.Nodes) : null;
            hydratedForCache = hydrated;
            return hasRules ? (true, subNames, enabledCustom) : (false, null, null);
        } finally {
            FinishSnapshotHydration(snapshotEpoch, snapshotEntry, hydratedForCache, pinnedFiles, cloneForCache: false, preserveExistingCache: true);
        }
    }

    public HydratedSubscription? GetSubscription(string? id, bool includeRaw = false, bool populateCache = true) {
        if (string.IsNullOrWhiteSpace(id)) return null;
        SubscriptionIndexEntry snapshotEntry;
        long snapshotEpoch;
        List<string> pinnedFiles;
        lock (_gate) {
            if (_index.Subscriptions.FirstOrDefault(s => s.Id == id) is not { } entry) return null;
            if (!includeRaw && _cachedProfile?.Id == id) {
                Interlocked.Increment(ref _subscriptionCacheCloneCountForTest);
                return _cachedProfile.Value.Sub.Clone(false);
            }
            (snapshotEntry, snapshotEpoch, pinnedFiles) = PinSubscriptionSnapshotLocked(entry);
        }
        HydratedSubscription? hydratedForCache = null;
        try {
            var rawText = includeRaw ? (ReadRawPayload(ProfilesDirectory, snapshotEntry.RawFile) ?? "") : null;
            var (hydrated, payload, backfilled) = HydratePinnedSubscriptionWithDnsBackfill(snapshotEntry, rawText);
            if (backfilled) {
                TryPersistDnsBackfill(id, snapshotEpoch, snapshotEntry, payload, hydrated, includeRaw, populateCache);
            } else if (!includeRaw && populateCache) {
                hydratedForCache = hydrated;
            }
            return hydrated;
        } finally {
            FinishSnapshotHydration(snapshotEpoch, snapshotEntry, hydratedForCache, pinnedFiles, cloneForCache: true, preserveExistingCache: false);
        }
    }

    private bool IsSubscriptionSnapshotStillCurrentLocked(
        AppStoreIndex idx, string id, long snapshotEpoch, SubscriptionIndexEntry snapshotEntry) =>
        Volatile.Read(ref _storeEpoch) == snapshotEpoch
        && idx.Subscriptions.FirstOrDefault(s => s.Id == id) is { } cur
        && cur.ObjectGeneration == snapshotEntry.ObjectGeneration
        && cur.MetadataRevision == snapshotEntry.MetadataRevision
        && cur.ContentRevision == snapshotEntry.ContentRevision
        && EqI(cur.DataFile, snapshotEntry.DataFile)
        && EqI(cur.RawFile, snapshotEntry.RawFile);

    private void TryPersistDnsBackfill(
        string id, long snapshotEpoch, SubscriptionIndexEntry snapshotEntry, SubscriptionPayload payload,
        HydratedSubscription hydrated, bool includeRaw, bool populateCache) {
        var cachedCopy = !includeRaw && populateCache ? hydrated.Clone(false) : null;
        var published = false;
        lock (_writeGate) {
            var idx = _index;
            var pos = Volatile.Read(ref _storeEpoch) == snapshotEpoch
                ? idx.Subscriptions.FindIndex(s => s.Id == id) : -1;
            var cur = pos >= 0 ? idx.Subscriptions[pos] : null;
            var stillCurrent = cur != null
                && cur.ObjectGeneration == snapshotEntry.ObjectGeneration
                && cur.MetadataRevision == snapshotEntry.MetadataRevision
                && cur.ContentRevision == snapshotEntry.ContentRevision
                && EqI(cur.DataFile, snapshotEntry.DataFile)
                && EqI(cur.RawFile, snapshotEntry.RawFile);
            if (stillCurrent && cur != null) {
                var oldData = cur.DataFile;
                string? newData = null;
                try {
                    newData = StageJsonWriteLocked(ProfilesDirectory, cur.Id, oldData, payload, J.Compact.SubscriptionPayload);
                    var cand = ShallowCloneIndex(idx);
                    var nextSubs = new List<SubscriptionIndexEntry>(idx.Subscriptions);
                    var nextCur = CloneSubEntry(cur);
                    nextCur.DataFile = newData;
                    nextSubs[pos] = nextCur;
                    cand.Subscriptions = nextSubs;
                    PersistAndPublishWriteLocked(cand, onPublishedUnderGate: _ => {
                        if (cachedCopy != null) _cachedProfile = (id, cachedCopy);
                    });
                    published = true;
                } catch {
                    if (!published) CleanupStagedFileWriteLocked(ProfilesDirectory, oldData, newData);
                }
                if (published) TryPostCommit(() => RetirePayloadFileWriteLocked(ProfilesDirectory, oldData, newData));
            }
        }
        if (!published && cachedCopy != null) {
            lock (_gate) {
                if (IsSubscriptionSnapshotStillCurrentLocked(_index, id, snapshotEpoch, snapshotEntry))
                    _cachedProfile = (id, cachedCopy);
            }
        }
    }

    private static SubscriptionIndexEntry PopulateSubEntry(SubscriptionIndexEntry e, HydratedSubscription sub,
        string dataFile, string? rawFile, List<FallbackNodeEntry>? fb, bool normNameUrl) {
        sub.CopyMetadataTo(e);
        e.PreferredUserAgent = SubscriptionService.NormalizeKnownUserAgent(e.PreferredUserAgent);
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
        sub.WebPageUrl = SubscriptionService.ParseProfileWebPageUrl(sub.WebPageUrl);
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
        HydratedSubscription saved;
        try {
            var allocatedGen = isNew ? AllocateObjectGeneration(idx) : prevGen;
            if (ex == null) idx.Subscriptions.Add(ex = new() { Id = sub.Id });
            var fb = SanitizeFallbackNodes(sub.FallbackNodes) ?? SanitizeFallbackNodes(ex.FallbackNodes);
            sub.OverrideYaml = SanitizeOverrideYaml(sub.OverrideYaml ?? ex.OverrideYaml);
            PopulateSubEntry(ex, sub, newData, newRaw, fb, true);
            if (isNew) (ex.ObjectGeneration, ex.MetadataRevision, ex.SourceRevision, ex.ContentRevision) = (allocatedGen, 1, 1, 1);
            else {
                var contentChanged = !Eq(prevHash, ex.ConfigHash) || !EqI(oldData, newData) || !EqI(oldRaw, newRaw);
                (ex.ObjectGeneration, ex.MetadataRevision, ex.SourceRevision, ex.ContentRevision) = (prevGen, prevMetaRev + 1,
                    !Eq(prevUrl, (ex.Url ?? "").Trim()) ? prevSrcRev + 1 : prevSrcRev, contentChanged ? prevContentRev + 1 : prevContentRev);
            }
            if (makeActiveIfNone && string.IsNullOrEmpty(idx.ActiveSub)) { idx.ActiveSub = ex.Id; idx.SelectionRevision++; }
            saved = HydrateEntry(ex, payload, sub.Raw);
            var cachedCopy = saved.Clone(false);
            PersistAndPublishWriteLocked(idx, onPublishedUnderGate: _ => {
                Interlocked.Increment(ref _secretMaterialVersion);
                _cachedProfile = (ex.Id, cachedCopy);
            });
        } catch { CleanupStagedSubscriptionFilesWriteLocked(oldData, newData, oldRaw, newRaw); throw; }
        RetireSubscriptionFilesPostCommitWriteLocked(oldData, newData, oldRaw, newRaw, retireRaw: sub.Raw != null);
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
        e.OverrideYaml = SanitizeOverrideYaml(e.OverrideYaml);
        (e.ObjectGeneration, e.ContentRevision, e.MetadataRevision) = (prevGen, prevContentRev, prevMetaRev + 1);
        var urlChanged = !Eq(prevUrl, e.Url);
        e.PreferredUserAgent = urlChanged ? null : SubscriptionService.NormalizeKnownUserAgent(e.PreferredUserAgent);
        e.SourceRevision = urlChanged ? prevSrcRev + 1 : prevSrcRev;
        PersistAndPublishWriteLocked(idx, onPublishedUnderGate: _ => {
            if (urlChanged) Interlocked.Increment(ref _secretMaterialVersion);
            if (_cachedProfile?.Id == id) _cachedProfile = null;
        });
        return true;
    });

    public bool TryBeginSubscriptionRefresh(string id, long attemptedAt, out SubscriptionRefreshTicket ticket) {
        SubscriptionRefreshTicket tk = default;
        var ok = !string.IsNullOrWhiteSpace(id) && TransactFast(idx => {
            var pos = idx.Subscriptions.FindIndex(s => s.Id == id);
            if (pos < 0) return false;
            var ex = idx.Subscriptions[pos];
            if (attemptedAt > 0 && ex.AutoUpdateLastAttemptAt != attemptedAt) {
                var cand = ShallowCloneIndex(idx);
                var nextSubs = new List<SubscriptionIndexEntry>(idx.Subscriptions);
                var nextEx = CloneSubEntry(ex);
                nextEx.AutoUpdateLastAttemptAt = attemptedAt;
                nextSubs[pos] = nextEx;
                cand.Subscriptions = nextSubs;
                PersistAndPublishWriteLocked(cand, skipBackupMirror: true, onPublishedUnderGate: _ => {
                    if (_cachedProfile?.Id == id) _cachedProfile.Value.Sub.AutoUpdateLastAttemptAt = attemptedAt;
                });
                ex = nextEx;
            }
            tk = new(ex.Id, (ex.Url ?? "").Trim(), ex.UpdateViaProxy, StoreEpoch,
                ex.ObjectGeneration, ex.SourceRevision, ex.ContentRevision,
                SubscriptionService.NormalizeKnownUserAgent(ex.PreferredUserAgent), ex.Format);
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
            HydratedSubscription hydrated;
            try {
                PopulateSubEntry(ex, next, newData, newRaw, next.FallbackNodes, true);
                (ex.ObjectGeneration, ex.MetadataRevision, ex.SourceRevision, ex.ContentRevision) =
                    (prevGen, prevMetaRev, prevSrcRev, prevContentRev + 1);
                hydrated = HydrateEntry(ex, payload, next.Raw ?? "");
                var cachedCopy = hydrated.Clone(false);
                PersistAndPublishWriteLocked(idx, onPublishedUnderGate: _ => {
                    Interlocked.Increment(ref _secretMaterialVersion);
                    _cachedProfile = (ex.Id, cachedCopy);
                });
            } catch { CleanupStagedSubscriptionFilesWriteLocked(oldData, newData, oldRaw, newRaw); throw; }
            RetireSubscriptionFilesPostCommitWriteLocked(oldData, newData, oldRaw, newRaw, retireRaw: true);
            (prevOut, savedOut, st) = (prevHydrated, hydrated.Clone(true), RefreshCommitStatus.Committed);
            return true;
        });
        (status, previous, saved) = (st, prevOut, savedOut);
        return ok;
    }

    private static HydratedSubscription BuildSubscriptionReplacement(
        SubscriptionIndexEntry ex, HydratedSubscription content, bool replaceUserInfo) => new() {
            Id = ex.Id, Name = ex.Name, Url = ex.Url, WebPageUrl = ex.WebPageUrl,
            PreferredUserAgent = SubscriptionService.NormalizeKnownUserAgent(content.PreferredUserAgent)
                ?? SubscriptionService.NormalizeKnownUserAgent(ex.PreferredUserAgent),
            AutoUpdateMinutes = Math.Clamp(ex.AutoUpdateMinutes, 0, MaxAutoUpdateMins),
            UpdateViaProxy = ex.UpdateViaProxy, FallbackNodes = SanitizeFallbackNodes(ex.FallbackNodes),
            OverrideYaml = ex.OverrideYaml,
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
        long updatedAt, out RefreshCommitStatus status, out HydratedSubscription? previous, out HydratedSubscription? saved,
        string? fetchedWebPageUrl = null, string? fetchedUserAgent = null) {
        var tk = ticket;
        var parsedWebPageUrl = SubscriptionService.ParseProfileWebPageUrl(fetchedWebPageUrl);
        var normalizedUserAgent = SubscriptionService.NormalizeKnownUserAgent(fetchedUserAgent);
        return TryCommitSubscriptionContentCore(
            tk.Id, tk.StoreEpoch,
            ex => ValidateEntryRefreshStamp(
                ex.ObjectGeneration, tk.ObjectGeneration, ex.ContentRevision, tk.ContentRevision,
                ex.SourceRevision, tk.SourceRevision, Eq((ex.Url ?? "").Trim(), (tk.Url ?? "").Trim())),
            ex => new() {
                Id = ex.Id, Name = ex.Name, Url = ex.Url, WebPageUrl = parsedWebPageUrl ?? ex.WebPageUrl,
                PreferredUserAgent = normalizedUserAgent ?? SubscriptionService.NormalizeKnownUserAgent(ex.PreferredUserAgent),
                AutoUpdateMinutes = Math.Clamp(ex.AutoUpdateMinutes, 0, MaxAutoUpdateMins),
                UpdateViaProxy = ex.UpdateViaProxy, FallbackNodes = SanitizeFallbackNodes(ex.FallbackNodes),
                OverrideYaml = ex.OverrideYaml,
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
        PersistAndPublishWriteLocked(idx, onPublishedUnderGate: _ => {
            Interlocked.Increment(ref _secretMaterialVersion);
            if (_cachedProfile?.Id == id) _cachedProfile = null;
        });
        TryPostCommit(() => {
            var jOk = TransactionJournal.TryGetProtectedPayloadFiles(RootDirectory, out var jp);
            DeletePayloadWriteLocked(ProfilesDirectory, e.DataFile, jp, jOk);
            DeletePayloadWriteLocked(ProfilesDirectory, e.RawFile, jp, jOk);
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

    private static HydratedCustomRuleSet HydrateCrsEntry(
        CustomRuleSetIndexEntry entry, ImmutableArray<string> rules) {
        List<string> list = rules.IsDefaultOrEmpty ? [] : [.. rules];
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
        ImmutableArray<string> cachedRules = default;
        bool hasCached;
        long snapshotEpoch = 0;
        List<string>? pinnedFiles = null;
        lock (_gate) {
            if (_index.CustomRuleSets.FirstOrDefault(c => c.Id == id) is not { } e) return null;
            entry = CloneCrsEntry(e);
            hasCached = TryGetCachedRuleSetPayloadLocked(e, out cachedRules);
            if (!hasCached) {
                snapshotEpoch = Volatile.Read(ref _storeEpoch);
                pinnedFiles = new List<string>(1);
                PinSnapshotFileLocked(e.PayloadFile, pinnedFiles);
            }
        }
        if (hasCached) return HydrateCrsEntry(entry, cachedRules);
        List<(CustomRuleSetIndexEntry Entry, ImmutableArray<string> Rules)>? crsToCache = null;
        try {
            var loaded = ReadJsonPayload(RemoteRulesDirectory, entry.PayloadFile, J.Default.CustomRuleSetPayload);
            if (loaded != null) {
                var rulesList = loaded.Rules ?? [];
                crsToCache = [(entry, ToImmutableRules(rulesList))];
                return HydrateCrsEntry(entry, rulesList);
            }
            return HydrateCrsEntry(entry, []);
        } finally {
            FinishSnapshotHydration(snapshotEpoch, null, null, pinnedFiles, crsToCache: crsToCache);
        }
    }

    public List<string> GetCustomRuleSetPreviewRules(int maxLines, bool enabledOnly = true, CancellationToken ct = default) {
        if (maxLines <= 0) return [];
        long snapshotEpoch;
        List<(CustomRuleSetIndexEntry? Entry, ImmutableArray<string> CachedRules, bool HasCached)> work;
        List<string>? pinnedFiles = null;
        lock (_gate) {
            snapshotEpoch = Volatile.Read(ref _storeEpoch);
            work = [];
            foreach (var e in _index.CustomRuleSets) {
                if (enabledOnly && !e.Enabled) continue;
                if (TryGetCachedRuleSetPayloadLocked(e, out var cachedRules)) {
                    work.Add((null, cachedRules, true));
                } else {
                    work.Add((CloneCrsEntry(e), default, false));
                    if (IsValidPayloadFileName(e.PayloadFile, "json")) {
                        pinnedFiles ??= [];
                        PinSnapshotFileLocked(e.PayloadFile, pinnedFiles);
                    }
                }
            }
        }
        if (work.Count == 0) return [];
        List<(CustomRuleSetIndexEntry Entry, ImmutableArray<string> Rules)>? crsToCache = null;
        try {
            List<string> preview = new(Math.Min(maxLines, 80));
            foreach (var (entry, cachedRules, hasCached) in work) {
                if (preview.Count >= maxLines) break;
                ct.ThrowIfCancellationRequested();
                if (hasCached) {
                    if (cachedRules.IsDefaultOrEmpty) continue;
                    for (var i = 0; i < cachedRules.Length && preview.Count < maxLines; i++) {
                        var raw = cachedRules[i];
                        if (!string.IsNullOrWhiteSpace(raw)) preview.Add(raw);
                    }
                    continue;
                }
                var loaded = ReadJsonPayload(RemoteRulesDirectory, entry!.PayloadFile, J.Default.CustomRuleSetPayload);
                if (loaded == null) continue;
                var rules = loaded.Rules ?? [];
                (crsToCache ??= []).Add((entry, ToImmutableRules(rules)));
                for (var i = 0; i < rules.Count && preview.Count < maxLines; i++) {
                    var raw = rules[i];
                    if (!string.IsNullOrWhiteSpace(raw)) preview.Add(raw);
                }
            }
            return preview;
        } finally {
            FinishSnapshotHydration(snapshotEpoch, null, null, pinnedFiles, crsToCache: crsToCache);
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
        StageJsonWriteLocked(RemoteRulesDirectory, id, oldFile, new CustomRuleSetPayload { Rules = rules }, J.Compact.CustomRuleSetPayload, uniq);

    private string CommitStagedCrsPayloadWriteLocked(string id, string? oldFile, List<string> rules, Action<string> applyAndCommit) {
        var newFile = StageCrs(id, oldFile, rules);
        try { applyAndCommit(newFile); } catch { CleanupStagedFileWriteLocked(RemoteRulesDirectory, oldFile, newFile); throw; }
        TryPostCommit(() => RetirePayloadFileWriteLocked(RemoteRulesDirectory, oldFile, newFile));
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
        CommitStagedCrsPayloadWriteLocked(crs.Id, oldFile, crs.Rules, newFile => {
            var allocatedGen = isNew ? AllocateObjectGeneration(idx) : prevGen;
            if (ex == null) idx.CustomRuleSets.Add(ex = new() { Id = crs.Id });
            PopulateCrsEntry(ex, crs, newFile, true);
            if (isNew) (ex.ObjectGeneration, ex.MetadataRevision, ex.SourceRevision, ex.ContentRevision) = (allocatedGen, 1, 1, 1);
            else {
                var srcChanged = !Eq(prevUrl, (ex.Url ?? "").Trim()) || !Eq(prevTarget, ex.Target);
                (ex.ObjectGeneration, ex.MetadataRevision, ex.SourceRevision, ex.ContentRevision) = (prevGen, prevMetaRev + 1,
                    srcChanged ? prevSrcRev + 1 : prevSrcRev, !EqI(oldFile, newFile) ? prevContentRev + 1 : prevContentRev);
            }
            var urlChanged = isNew ? !string.IsNullOrWhiteSpace(ex.Url) : !Eq(prevUrl, (ex.Url ?? "").Trim());
            var cachedRules = ToImmutableRules(crs.Rules);
            PersistAndPublishWriteLocked(idx, onPublishedUnderGate: _ => {
                Interlocked.Increment(ref _customRuleSetsVersion);
                if (urlChanged) Interlocked.Increment(ref _secretMaterialVersion);
                PutCachedRuleSetPayloadLocked(ex, cachedRules);
            });
        });
        return HydrateCrsEntry(ex!, crs.Rules, cloneList: true);
    });

    public bool TryBeginCustomRuleSetRefresh(string id, long attemptedAt, out CustomRuleSetRefreshTicket ticket) {
        CustomRuleSetRefreshTicket tk = default;
        var ok = !string.IsNullOrWhiteSpace(id) && TransactFast(idx => {
            var pos = idx.CustomRuleSets.FindIndex(c => c.Id == id);
            if (pos < 0) return false;
            var ex = idx.CustomRuleSets[pos];
            if (attemptedAt > 0 && ex.AutoUpdateLastAttemptAt != attemptedAt) {
                var cand = ShallowCloneIndex(idx);
                var nextCrs = new List<CustomRuleSetIndexEntry>(idx.CustomRuleSets);
                var nextEx = CloneCrsEntry(ex);
                nextEx.AutoUpdateLastAttemptAt = attemptedAt;
                nextCrs[pos] = nextEx;
                cand.CustomRuleSets = nextCrs;
                PersistAndPublishWriteLocked(cand, skipBackupMirror: true);
                ex = nextEx;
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
            ImmutableArray<string> cachedPrevRules = default;
            bool hasCachedPrev;
            lock (_gate) hasCachedPrev = TryGetCachedRuleSetPayloadLocked(ex, out cachedPrevRules);
            List<string>? diskPrevRules = null;
            bool loadedPrevFromDisk = false;
            HydratedCustomRuleSet prevHydrated;
            if (hasCachedPrev) {
                prevHydrated = HydrateCrsEntry(ex, cachedPrevRules);
            } else {
                var loadedPrev = ReadJsonPayload(RemoteRulesDirectory, ex.PayloadFile, J.Default.CustomRuleSetPayload);
                loadedPrevFromDisk = loadedPrev != null;
                diskPrevRules = loadedPrev?.Rules ?? [];
                prevHydrated = HydrateCrsEntry(ex, diskPrevRules, cloneList: true);
            }
            if (error == null && rules != null) {
                var nextCachedRules = ToImmutableRules(rules);
                CommitStagedCrsPayloadWriteLocked(ex.Id, ex.PayloadFile, rules, newFile => {
                    (ex.Error, ex.PayloadFile, ex.Count) = (null, newFile, rules.Count);
                    ex.UpdatedAt = updatedAt > 0 ? updatedAt : NowMs;
                    ex.ContentRevision++;
                    PersistAndPublishWriteLocked(idx, onPublishedUnderGate: _ => {
                        Interlocked.Increment(ref _customRuleSetsVersion);
                        PutCachedRuleSetPayloadLocked(ex, nextCachedRules);
                    });
                });
                (prevOut, savedOut, st) = (prevHydrated, HydrateCrsEntry(ex, rules, cloneList: true), RefreshCommitStatus.Committed);
                return true;
            }
            ex.Error = error;
            ex.MetadataRevision++;
            var prevToCache = !hasCachedPrev && loadedPrevFromDisk ? ToImmutableRules(diskPrevRules) : default;
            PersistAndPublishWriteLocked(idx, onPublishedUnderGate: _ => {
                Interlocked.Increment(ref _customRuleSetsVersion);
                if (!hasCachedPrev && loadedPrevFromDisk) PutCachedRuleSetPayloadLocked(ex, prevToCache);
            });
            var savedOnError = hasCachedPrev
                ? HydrateCrsEntry(ex, cachedPrevRules)
                : HydrateCrsEntry(ex, diskPrevRules!, cloneList: true);
            (prevOut, savedOut, st) = (prevHydrated, savedOnError, RefreshCommitStatus.Committed);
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
            var cachedRules = ToImmutableRules(rules);
            CommitStagedCrsPayloadWriteLocked(ex.Id, ex.PayloadFile, rules, newFile => {
                (ex.PayloadFile, ex.Count, ex.Error) = (newFile, rules.Count, rollbackContent.Error);
                ex.UpdatedAt = rollbackContent.UpdatedAt > 0 ? rollbackContent.UpdatedAt : (ex.UpdatedAt > 0 ? ex.UpdatedAt : NowMs);
                ex.ContentRevision++;
                PersistAndPublishWriteLocked(idx, onPublishedUnderGate: _ => {
                    Interlocked.Increment(ref _customRuleSetsVersion);
                    PutCachedRuleSetPayloadLocked(ex, cachedRules);
                });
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
        PersistAndPublishWriteLocked(idx, onPublishedUnderGate: _ => {
            Interlocked.Increment(ref _customRuleSetsVersion);
            Interlocked.Increment(ref _secretMaterialVersion);
            EvictCachedRuleSetPayloadLocked(id);
        });
        TryPostCommit(() => DeletePayloadWriteLocked(RemoteRulesDirectory, e.PayloadFile));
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
            PersistAndPublishWriteLocked(idx);
            return norm.Clone();
        });
    }

    public bool RemoveLocalRule(string id) => Transact(idx => {
        var ok = idx.LocalRules.RemoveAll(r => r.Id == id) > 0;
        if (ok) { idx.LocalRulesRevision++; PersistAndPublishWriteLocked(idx); }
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
            PersistAndPublishWriteLocked(idx);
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
        var normType = ProxyProtocolCatalog.NormalizeProxyType(node);
        Arg(string.IsNullOrEmpty(normType) || !CB.SupportedProxyTypes.Contains(normType)
            || normType is "direct" or "reject" or "reject-drop", $"Unsupported proxy protocol: '{node.Type}'.");
        if (!ProxyProtocolCatalog.IsNodeSupported(node, out var reason))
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

    private static (HashSet<string> Used, Dictionary<string, int> Next) BeginCustomNodeNames(
        AppStoreIndex idx, string? excludeId = null, int extra = 0) {
        HashSet<string> used = new(idx.CustomNodes.Count + extra, SC.Ordinal);
        foreach (var c in idx.CustomNodes) if (excludeId == null || !Eq(c.Id, excludeId)) used.Add(c.Node.Name);
        return (used, new(SC.Ordinal));
    }

    private void CommitCustomNodesWriteLocked(AppStoreIndex idx) =>
        PersistAndPublishWriteLocked(idx, onPublishedUnderGate: _ => {
            Interlocked.Increment(ref _customNodesVersion);
            Interlocked.Increment(ref _secretMaterialVersion);
        });

    public CustomNodeRecord SaveCustomNode(CustomNodeRecord input) {
        var norm = ValidateAndNormalizeCustomNode(input);
        norm.UpdatedAt = NowMs;
        return Transact(idx => {
            var i = idx.CustomNodes.FindIndex(c => Eq(c.Id, norm.Id));
            if (i < 0 && idx.CustomNodes.Count >= MaxCustomNodes)
                throw new InvalidOperationException($"Custom node limit reached ({MaxCustomNodes:N0}).");
            var (used, next) = BeginCustomNodeNames(idx, norm.Id);
            if (used.Contains(norm.Node.Name)) norm.Node.Name = ProxyProtocolCatalog.AllocateUniqueNodeName(norm.Node.Name, used, next);
            Arg(norm.Node.DialerProxy != null && Eq(norm.Node.DialerProxy, norm.Node.Name), "Node cannot use itself as transit proxy.");
            if (i >= 0) idx.CustomNodes[i] = norm;
            else idx.CustomNodes.Add(norm);
            CommitCustomNodesWriteLocked(idx);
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
            var (used, next) = BeginCustomNodeNames(idx, extra: validated.Count);
            foreach (var r in validated) r.Node.Name = ProxyProtocolCatalog.AllocateUniqueNodeName(r.Node.Name, used, next);
            idx.CustomNodes.AddRange(validated);
            CommitCustomNodesWriteLocked(idx);
            return [.. validated.Select(static r => r.Clone())];
        });
    }

    public bool RemoveCustomNode(string id) => !string.IsNullOrWhiteSpace(id) && Transact(idx => {
        var ok = idx.CustomNodes.RemoveAll(c => Eq(c.Id, id)) > 0;
        if (ok) CommitCustomNodesWriteLocked(idx);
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
            if (pinnedFiles.Count > 0) UnpinSnapshotFiles(pinnedFiles);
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
            PersistAndPublishWriteLocked(idx, onPublishedUnderGate: _ => {
                SyncScalarSettingsLocked();
                Interlocked.Increment(ref _customNodesVersion);
                Interlocked.Increment(ref _customRuleSetsVersion);
                Interlocked.Increment(ref _secretMaterialVersion);
                Interlocked.Increment(ref _storeEpoch);
                _cachedProfile = null;
                ClearCachedRuleSetPayloadsLocked();
            });
        } catch {
            var jOk = TransactionJournal.TryGetProtectedPayloadFiles(RootDirectory, out var jp);
            foreach (var f in stagedProf) DeletePayloadWriteLocked(ProfilesDirectory, f, jp, jOk);
            foreach (var f in stagedRules) DeletePayloadWriteLocked(RemoteRulesDirectory, f, jp, jOk);
            throw;
        }
        TryPostCommit(PruneOrphanPayloadsWriteLocked);
    });
}
