using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Dart.Core.Converter;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Runtime;
using Dart.Core.Serialization;
using Dart.Core.SystemIntegration;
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

public sealed class AppStore {
    public const int CurrentSchemaVersion = 4, MaxIdLength = 256, MaxSubscriptions = 500, MaxCustomRuleSets = 2000,
        MaxLocalRules = 10_000, MaxCustomNodes = 2000, MaxTotalSubscriptionNodes = 100_000, MaxTotalProxyProviders = 10_000;
    private const int MaxAutoUpdateMins = 365 * 24 * 60;
    private const StringComparison Ord = StringComparison.Ordinal, Ci = StringComparison.OrdinalIgnoreCase;
    private static readonly SearchValues<char> SafeIdChars = SearchValues.Create("abcdefghijklmnopqrstuvwxyz0123456789_-");
    private static readonly SearchValues<char> PayloadStemChars =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_-");
    private sealed record ScalarSettings(string Language, string Theme, int MixedPort, bool EnableTun, string ClashMode);

    private readonly Lock _gate = new();
    private AppStoreIndex _index = new() { SchemaVersion = CurrentSchemaVersion };
    private (string Id, HydratedSubscription Sub)? _cachedProfile;
    private HashSet<string> _backupReferencedFiles = new(SC.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _pinnedSnapshotFiles = new(SC.OrdinalIgnoreCase);
    private readonly HashSet<string> _deferredProfileDeletes = new(SC.OrdinalIgnoreCase);
    private readonly HashSet<string> _deferredRuleDeletes = new(SC.OrdinalIgnoreCase);
    private volatile ScalarSettings _scalars = new("zh", "system", 7890, false, "rule");
    private long _customNodesVersion = 1, _storeMutationVersion = 1, _storeEpoch = 1;
    internal static volatile bool EnableTransactionTimingForTest;
    [ThreadStatic] internal static TransactionTimingBreakdown LastTransactionTimingForTest;
    [ThreadStatic] private static double t_lastSerializeMs;
    [ThreadStatic] private static double t_lastDiskWriteMs;
    internal Action? BeforePersistIndexHookForTest { get; set; }
    internal Action? BeforeSnapshotLockHookForTest { get; set; }
    internal Action? InsideSnapshotLockHookForTest { get; set; }
    internal Action? AfterSnapshotLockBeforeHydrateHookForTest { get; set; }

    public string CurrentLanguage => _scalars.Language; public string CurrentTheme => _scalars.Theme;
    public int CurrentMixedPort => _scalars.MixedPort; public bool CurrentEnableTun => _scalars.EnableTun;
    public string CurrentClashMode => _scalars.ClashMode; public bool HadExistingConfigOnLoad { get; private set; }
    public long CustomNodesVersion => Volatile.Read(ref _customNodesVersion);
    public long StoreMutationVersion => Volatile.Read(ref _storeMutationVersion);
    public long StoreEpoch => Volatile.Read(ref _storeEpoch);
    public long SettingsRevision => WithLock(static i => i.SettingsRevision);
    public long SelectionRevision => WithLock(static i => i.SelectionRevision);
    public long LocalRulesRevision => WithLock(static i => i.LocalRulesRevision);
    public bool IsBackupDegraded { get => Volatile.Read(ref field); private set => Volatile.Write(ref field, value); }
    public string RootDirectory { get; } internal bool HasCachedProfile => WithLock(_ => _cachedProfile.HasValue);
    internal int PinnedSnapshotFileCount => WithLock(_ => _pinnedSnapshotFiles.Count);
    public string ConfigPath => Path.Combine(RootDirectory, "config.json");
    public string ConfigBackupPath => Path.Combine(RootDirectory, "config.json.bak");
    public string ProfilesDirectory => Path.Combine(RootDirectory, "profiles");
    public string RemoteRulesDirectory => Path.Combine(RootDirectory, "remote-rules");
    public string RecoveryMarkerPath => Path.Combine(RootDirectory, ".payload-recovery-needed");

    public AppStore(string? customDirectory = null) {
        RootDirectory = FileUtils.ResolveAppDataDirectory(customDirectory);
        Directory.CreateDirectory(ProfilesDirectory); Directory.CreateDirectory(RemoteRulesDirectory);
        LoadAndRepair();
    }

    private static long NowMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private static bool Eq(string? a, string? b) => string.Equals(a, b, Ord);
    private static bool EqI(string? a, string? b) => string.Equals(a, b, Ci);
    private static void Arg(bool bad, string msg) { if (bad) throw new ArgumentException(msg); }
    private static bool IsHttpUrl(string? s) => !string.IsNullOrWhiteSpace(s) &&
        Uri.TryCreate(s.Trim(), UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps);
    private void SyncScalarSettingsLocked() => _scalars = new(_index.Settings.Language, _index.Settings.Theme,
        _index.Settings.MixedPort, _index.Settings.EnableTun, _index.Settings.ClashMode);
    private T WithLock<T>(Func<AppStoreIndex, T> fn) { lock (_gate) return fn(_index); }
    private void WithLock(Action<AppStoreIndex> fn) { lock (_gate) fn(_index); }
    private T Transact<T>(Func<AppStoreIndex, T> fn) {
        if (EnableTransactionTimingForTest) return TransactTimed(fn);
        lock (_gate) {
            var prevIdx = CloneIndex(_index);
            var prevCache = _cachedProfile;
            var prevCustomVer = Volatile.Read(ref _customNodesVersion);
            var prevMutVer = Volatile.Read(ref _storeMutationVersion);
            try { return fn(_index); }
            catch {
                if (Volatile.Read(ref _storeMutationVersion) == prevMutVer) {
                    (_index, _cachedProfile) = (prevIdx, prevCache);
                    Volatile.Write(ref _customNodesVersion, prevCustomVer);
                    SyncScalarSettingsLocked();
                }
                throw;
            }
        }
    }
    private T TransactTimed<T>(Func<AppStoreIndex, T> fn) {
        var totalT0 = Stopwatch.GetTimestamp();
        var alloc0 = GC.GetAllocatedBytesForCurrentThread();
        t_lastSerializeMs = 0; t_lastDiskWriteMs = 0;
        double lockWaitMs = 0, lockHoldMs = 0, cloneMs = 0;
        try {
            var waitT0 = Stopwatch.GetTimestamp();
            lock (_gate) {
                var lockT0 = Stopwatch.GetTimestamp();
                lockWaitMs = Stopwatch.GetElapsedTime(waitT0, lockT0).TotalMilliseconds;
                try {
                    var cloneT0 = Stopwatch.GetTimestamp();
                    var prevIdx = CloneIndex(_index);
                    cloneMs = Stopwatch.GetElapsedTime(cloneT0).TotalMilliseconds;
                    var prevCache = _cachedProfile;
                    var prevCustomVer = Volatile.Read(ref _customNodesVersion);
                    var prevMutVer = Volatile.Read(ref _storeMutationVersion);
                    try { return fn(_index); }
                    catch {
                        if (Volatile.Read(ref _storeMutationVersion) == prevMutVer) {
                            (_index, _cachedProfile) = (prevIdx, prevCache);
                            Volatile.Write(ref _customNodesVersion, prevCustomVer);
                            SyncScalarSettingsLocked();
                        }
                        throw;
                    }
                } finally { lockHoldMs = Stopwatch.GetElapsedTime(lockT0).TotalMilliseconds; }
            }
        } finally {
            var totalMs = Stopwatch.GetElapsedTime(totalT0).TotalMilliseconds;
            var allocBytes = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - alloc0);
            LastTransactionTimingForTest = new(
                lockWaitMs, lockHoldMs, cloneMs, t_lastSerializeMs, t_lastDiskWriteMs, totalMs, allocBytes);
        }
    }
    private void Transact(Action<AppStoreIndex> fn) => Transact(idx => { fn(idx); return 0; });
    private void Commit(Action<AppStoreIndex> fn) => Transact(idx => { fn(idx); CommitIndexLocked(); });
    private static void TryPostCommit(Action action) { try { action(); } catch { } }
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
        SchemaVersion = src.SchemaVersion,
        Subscriptions = [.. src.Subscriptions.Select(CloneSubEntry)],
        Settings = src.Settings.Clone(),
        Selected = src.Selected,
        ActiveSub = src.ActiveSub,
        CustomRuleSets = [.. src.CustomRuleSets.Select(CloneCrsEntry)],
        LocalRules = [.. src.LocalRules.Select(static r => r.Clone())],
        CustomNodes = [.. src.CustomNodes.Select(static c => c.Clone())],
        LastRunning = src.LastRunning,
        OwnedSystemProxyServer = src.OwnedSystemProxyServer,
        OwnedSystemProxyRestore = CloneProxySnapshot(src.OwnedSystemProxyRestore),
        PendingUwpLoopbackSids = src.PendingUwpLoopbackSids?.ToList(),
        ManagedNodeOverride = src.ManagedNodeOverride?.Clone(),
        LastSeenAppVersion = src.LastSeenAppVersion,
        GeoUpdatedAt = src.GeoUpdatedAt,
        GeoAttemptedAt = src.GeoAttemptedAt,
        NextObjectGeneration = src.NextObjectGeneration,
        SettingsRevision = src.SettingsRevision,
        SelectionRevision = src.SelectionRevision,
        LocalRulesRevision = src.LocalRulesRevision
    };
    private static SubscriptionIndexEntry CloneSubEntry(SubscriptionIndexEntry s) {
        SubscriptionIndexEntry c = new() { DataFile = s.DataFile, RawFile = s.RawFile };
        s.CopyMetadataTo(c); return c;
    }
    private static CustomRuleSetIndexEntry CloneCrsEntry(CustomRuleSetIndexEntry c) {
        CustomRuleSetIndexEntry d = new() { PayloadFile = c.PayloadFile };
        c.CopyMetadataTo(d); return d;
    }
    private static SubscriptionIndexEntry FindSubOrThrow(AppStoreIndex idx, string id) =>
        idx.Subscriptions.FirstOrDefault(s => s.Id == id) ?? throw new KeyNotFoundException($"Profile '{id}' not found.");

    public static string SafeId(string? id) =>
        (string.IsNullOrEmpty(id) ? "item" : id) is var raw && raw.Length <= 128 && !raw.AsSpan().ContainsAnyExcept(SafeIdChars)
            ? raw : FileUtils.Sha256Hex(raw)[..32];
    private static bool IsValidPayloadFileName(string? name, string? expectedExt = null) {
        var dot = name?.LastIndexOf('.') ?? -1;
        if (dot is < 1 or > 180) return false;
        var ext = name!.AsSpan(dot + 1);
        return (expectedExt != null ? ext.Equals(expectedExt, Ord) : ext.Equals("json", Ord) || ext.Equals("raw", Ord)) &&
               !name.AsSpan(0, dot).ContainsAnyExcept(PayloadStemChars);
    }

    private void LoadAndRepair() {
        static string? TryRead(string p) { try { return File.Exists(p) ? File.ReadAllText(p) : null; } catch { return null; } }
        static AppStoreIndex? TryParse(string? j)
            { try { return j == null ? null : JsonSerializer.Deserialize(j, J.Default.AppStoreIndex); } catch { return null; } }
        lock (_gate) {
            HadExistingConfigOnLoad = File.Exists(ConfigPath) || File.Exists(ConfigBackupPath);
            var rawBak = TryRead(ConfigBackupPath); var bakLoaded = TryParse(rawBak);
            _backupReferencedFiles = CollectReferencedPayloadFiles(bakLoaded);
            var rawPrimary = TryRead(ConfigPath); var loaded = TryParse(rawPrimary);
            if (loaded == null && bakLoaded != null && rawBak != null)
                { loaded = bakLoaded; rawPrimary = rawBak; FileUtils.WriteTextAtomic(ConfigPath, rawBak); }
            var hadCorrupt = loaded == null && (rawPrimary != null || File.Exists(ConfigBackupPath));
            if (hadCorrupt) {
                if (File.Exists(ConfigPath)) FileUtils.ReplaceFile(ConfigPath,
                    $"{ConfigPath}.corrupt-{Environment.ProcessId}-{Guid.NewGuid().ToString("N")[..8]}");
                FileUtils.WriteTextAtomic(RecoveryMarkerPath, DateTimeOffset.UtcNow.ToString("O"));
            }
            if (loaded == null && Directory.Exists(RootDirectory))
                foreach (var c in Directory.EnumerateFiles(RootDirectory, "config.json.corrupt-*")
                             .Select(static p => new FileInfo(p)).OrderByDescending(static f => f.LastWriteTimeUtc))
                    if (TryParse(TryRead(c.FullName)) is { Subscriptions.Count: > 0 } rec)
                        { loaded = rec; FileUtils.TryDelete(c.FullName); break; }
            _index = loaded ?? new AppStoreIndex { SchemaVersion = CurrentSchemaVersion };
            var dirty = RepairIndex(_index); SyncScalarSettingsLocked();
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
        string? FixFile(string? f, string ext) { if (f == null || IsValidPayloadFileName(f, ext)) return f; ch = true; return null; }
        long FixRev(long v) { if (v > 0) return v; ch = true; return 1; }
        if (idx.SchemaVersion != CurrentSchemaVersion) { idx.SchemaVersion = CurrentSchemaVersion; ch = true; }
        idx.SettingsRevision = FixRev(idx.SettingsRevision);
        idx.SelectionRevision = FixRev(idx.SelectionRevision);
        idx.LocalRulesRevision = FixRev(idx.LocalRulesRevision);
        ch |= RepairSettings(idx.Settings ??= new()) | ((idx.Subscriptions ??= []).RemoveAll(static s => s == null) > 0) |
            ((idx.CustomRuleSets ??= []).RemoveAll(static c => c == null) > 0) |
            ((idx.LocalRules ??= []).RemoveAll(static r => r == null) > 0);
        long maxGen = 0;
        foreach (var s in idx.Subscriptions) {
            s.Id = FixId(s.Id); s.DataFile = FixFile(s.DataFile, "json"); s.RawFile = FixFile(s.RawFile, "raw");
            s.ObjectGeneration = FixRev(s.ObjectGeneration); s.MetadataRevision = FixRev(s.MetadataRevision);
            s.SourceRevision = FixRev(s.SourceRevision); s.ContentRevision = FixRev(s.ContentRevision);
            if (s.ObjectGeneration > maxGen) maxGen = s.ObjectGeneration;
            if (SanitizeFallbackNodes(s.FallbackNodes) is var fb && !FallbackListsEqual(s.FallbackNodes, fb))
                { s.FallbackNodes = fb; ch = true; }
        }
        foreach (var c in idx.CustomRuleSets) {
            c.Id = FixId(c.Id); c.PayloadFile = FixFile(c.PayloadFile, "json");
            c.ObjectGeneration = FixRev(c.ObjectGeneration); c.MetadataRevision = FixRev(c.MetadataRevision);
            c.SourceRevision = FixRev(c.SourceRevision); c.ContentRevision = FixRev(c.ContentRevision);
            if (c.ObjectGeneration > maxGen) maxGen = c.ObjectGeneration;
        }
        var minNextGen = maxGen + 1;
        if (idx.NextObjectGeneration < minNextGen) { idx.NextObjectGeneration = minNextGen; ch = true; }
        if ((idx.CustomNodes ??= []).Count > 0) { idx.CustomNodes = SanitizeCustomNodes(idx.CustomNodes, true, out var nc); ch |= nc; }
        if (idx.OwnedSystemProxyRestore is { } r && (r.Enable == null || r.Server == null || r.Override == null))
            { r.Enable ??= new(); r.Server ??= new(); r.Override ??= new(); ch = true; }
        if (idx.PendingUwpLoopbackSids != null && idx.PendingUwpLoopbackSids.Where(static s => !string.IsNullOrWhiteSpace(s))
            .Select(static s => s.Trim()).Where(static s => UwpLoopbackService.ValidSidRegex().IsMatch(s))
            .Distinct(SC.OrdinalIgnoreCase).ToList() is var next && !next.SequenceEqual(idx.PendingUwpLoopbackSids, SC.Ordinal))
            { idx.PendingUwpLoopbackSids = next; ch = true; }
        if (idx.ActiveSub != null && idx.Subscriptions.All(s => s.Id != idx.ActiveSub))
            { idx.ActiveSub = idx.Subscriptions.FirstOrDefault()?.Id; ch = true; }
        return ch;
    }

    internal static List<CustomNodeRecord> SanitizeCustomNodes(IEnumerable<CustomNodeRecord>? raw, bool dedupeIds = false) =>
        SanitizeCustomNodes(raw, dedupeIds, out _);
    private static List<CustomNodeRecord> SanitizeCustomNodes(IEnumerable<CustomNodeRecord>? raw, bool dedupeIds, out bool changed) {
        changed = false; if (raw == null) return [];
        List<CustomNodeRecord> list = []; var seen = dedupeIds ? new HashSet<string>(SC.Ordinal) : null;
        foreach (var item in raw) try {
            var norm = ValidateAndNormalizeCustomNode(item);
            if (seen != null && !seen.Add(norm.Id))
                { norm.Id = Guid.NewGuid().ToString(); norm.Node.CustomNodeId = norm.Id; seen.Add(norm.Id); changed = true; }
            list.Add(norm);
        } catch { changed = true; }
        return list;
    }

    public static bool RepairSettings(AppSettings s) {
        var ch = false;
        T Fix<T>(T cur, T def, bool bad) { if (!bad) return cur; ch = true; return def; }
        T Norm<T>(T cur, T norm) => Fix(cur, norm, !EqualityComparer<T>.Default.Equals(cur, norm));
        string FixIn(string cur, string def, params ReadOnlySpan<string> ok) => Fix(cur, def, !ok.Contains(cur));
        static bool BadKey(string? x) => string.IsNullOrEmpty(x) || x.Length > 256 || x.IndexOfAny(['\r', '\n', ',']) >= 0;
        s.MixedPort = Fix(s.MixedPort, 7890, s.MixedPort is < 1 or > 65535);
        s.ClashApiPort = Fix(s.ClashApiPort, 9090, s.ClashApiPort is < 1 or > 65535);
        if (s.MixedPort == s.ClashApiPort) { s.MixedPort = 7890; s.ClashApiPort = 9090; ch = true; }
        s.LogLevel = Norm(s.LogLevel, AC.NormalizeLogLevel(s.LogLevel));
        s.DnsStrategy = FixIn(s.DnsStrategy, "prefer_ipv4", "prefer_ipv4", "prefer_ipv6", "ipv4_only", "ipv6_only");
        s.Language = FixIn(s.Language, "zh", "zh", "en"); s.Theme = FixIn(s.Theme, "system", "dark", "light", "system");
        s.ClashMode = FixIn(s.ClashMode, "rule", "rule", "global", "direct", "block");
        s.SmartMode = FixIn(s.SmartMode, "balanced", "balanced", "latency", "stable");
        s.TunStack = Norm(s.TunStack, AC.NormalizeTunStack(s.TunStack)); s.TunMtu = Norm(s.TunMtu, AC.NormalizeTunMtu(s.TunMtu));
        s.TunDnsMode = Norm(s.TunDnsMode, AC.NormalizeTunDnsMode(s.TunDnsMode));
        s.DnsRemote = Fix(s.DnsRemote, AC.DefaultDnsRemote, !IsValidDnsAddress(s.DnsRemote));
        s.DnsLocal = Fix(s.DnsLocal, AC.DefaultDnsLocal, !IsValidDnsAddress(s.DnsLocal));
        s.TestUrl = Fix(s.TestUrl, AC.DefaultTestUrl,
            !IsHttpUrl(s.TestUrl) || EqI(s.TestUrl!.Trim(), "https://www.gstatic.com/generate_204"));
        void PruneMap(Dictionary<string, string> m, Func<string, string?, bool> bad)
            { foreach (var k in m.Keys.ToList()) if (bad(k, m[k])) { m.Remove(k); ch = true; } }
        void FixList(List<string>? cur, List<string> norm, Action<List<string>> assign)
            { if (cur == null || !cur.SequenceEqual(norm, SC.Ordinal)) { assign(norm); ch = true; } }
        PruneMap(s.RuleOverrides ??= new(SC.Ordinal), static (_, v) => v is not ("source" or "proxy" or "direct" or "reject"));
        PruneMap(s.RuleGroupSelections ??= new(SC.Ordinal), static (k, v) => BadKey(k) || BadKey(v?.Trim()));
        FixList(s.SmartRegions, NormalizeSmartRegions(s.SmartRegions), v => s.SmartRegions = v);
        FixList(s.TunBypassCidrs, NormalizeTunBypassCidrs(s.TunBypassCidrs), v => s.TunBypassCidrs = v);
        FixList(s.TunBypassProcesses, NormalizeTunBypassProcesses(s.TunBypassProcesses), v => s.TunBypassProcesses = v);
        FixList(s.TunBypassDomains, NormalizeTunBypassDomains(s.TunBypassDomains), v => s.TunBypassDomains = v);
        return ch;
    }

    public static bool TryNormalizeTunBypassCidr(string? raw, out string canonical) {
        canonical = ""; if (string.IsNullOrWhiteSpace(raw)) return false;
        var s = raw.Trim(); int sl = s.IndexOf('/');
        var ipPart = (sl >= 0 ? s[..sl] : s).Trim().Trim('[', ']');
        if (ipPart.Length == 0 || (!ipPart.Contains('.') && !ipPart.Contains(':'))) return false;
        if (!IPAddress.TryParse(ipPart, out var ip)) return false;
        var v6 = ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6;
        int max = v6 ? 128 : 32, pre = max;
        if (sl >= 0 && (!int.TryParse(s[(sl + 1)..].Trim(), System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out pre))) return false;
        if (pre < 2 || pre > max) return false;
        Span<byte> bytes = stackalloc byte[v6 ? 16 : 4];
        if (!ip.TryWriteBytes(bytes, out _)) return false;
        int fb = pre / 8, rb = pre % 8;
        if (fb < bytes.Length) {
            if (rb > 0) bytes[fb] &= (byte)(0xFF << (8 - rb));
            for (var i = fb + (rb > 0 ? 1 : 0); i < bytes.Length; i++) bytes[i] = 0;
        }
        canonical = $"{new IPAddress(bytes)}/{pre}"; return true;
    }
    private static List<string> DistinctClean(IEnumerable<string>? raw, int cap, Func<string, string?> norm) {
        if (raw == null) return [];
        List<string> list = []; HashSet<string> seen = new(SC.OrdinalIgnoreCase);
        foreach (var item in raw) {
            if (list.Count >= cap) break;
            if (!string.IsNullOrWhiteSpace(item) && norm(item) is { Length: > 0 } c && seen.Add(c)) list.Add(c);
        }
        return list;
    }
    public static List<string> NormalizeTunBypassCidrs(IEnumerable<string>? raw) =>
        DistinctClean(raw, 256, static x => TryNormalizeTunBypassCidr(x, out var c) ? c : null);
    public static List<string> NormalizeTunBypassProcesses(IEnumerable<string>? raw) =>
        DistinctClean(raw, 256, static x => x.Trim().Trim('"', '\'').Trim() is { Length: > 0 and <= 260 } t
            && t.IndexOfAny(['\r', '\n', ',']) < 0 && !t.Any(char.IsControl) ? t : null);
    public static List<string> NormalizeTunBypassDomains(IEnumerable<string>? raw) => DistinctClean(raw, 512, static x => {
        var t = x.Trim();
        if (t.StartsWith("http://", Ci)) t = t[7..]; else if (t.StartsWith("https://", Ci)) t = t[8..];
        if (t.IndexOf('/') is >= 0 and var sl) t = t[..sl];
        t = t.Trim().TrimEnd('.').ToLowerInvariant();
        return t.Length is > 0 and <= 253 && t.IndexOfAny([' ', '\t', '\r', '\n', ',', ':']) < 0 && !t.Any(char.IsControl) ? t : null;
    });

    public static List<string> NormalizeSmartRegions(IEnumerable<string>? regions) => regions == null ? [] :
        [.. regions.Where(static r => !string.IsNullOrWhiteSpace(r)).Select(static r => r.Trim().ToUpperInvariant())
            .Where(static r => r.Length == 2 && char.IsAsciiLetterUpper(r[0]) && char.IsAsciiLetterUpper(r[1]))
            .Distinct(SC.Ordinal).OrderBy(static r => r, SC.Ordinal).Take(64)];

    public static void ValidateSettingsCandidate(AppSettings s) {
        Arg(s.MixedPort is < 1 or > 65535, "Mixed proxy port must be between 1 and 65535.");
        Arg(s.ClashApiPort is < 1 or > 65535, "Clash API port must be between 1 and 65535.");
        Arg(s.MixedPort == s.ClashApiPort, "Mixed proxy port and Clash API port cannot be identical.");
        Arg(!IsValidDnsAddress(s.DnsRemote), "Invalid remote DNS server address.");
        Arg(!IsValidDnsAddress(s.DnsLocal), "Invalid local DNS server address.");
        Arg(!IsHttpUrl(s.TestUrl), "Latency test URL must be an http:// or https:// URL."); RepairSettings(s);
    }

    public static bool IsValidDnsAddress(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Trim() is var s && !s.Any(char.IsWhiteSpace) &&
        (((s.Contains('.') || s.Contains(':')) && IPAddress.TryParse(s, out _)) || (Uri.TryCreate(s, UriKind.Absolute, out var u) &&
            !string.IsNullOrWhiteSpace(u.Host) && u.Scheme is "https" or "tls" or "h3" or "http3" or "tcp" or "udp"));

    private void CommitIndexLocked(bool preserveRecovery = false) {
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
            try {
                FileUtils.WriteTextAtomic(ConfigBackupPath, json);
                _backupReferencedFiles = CollectReferencedPayloadFiles(_index);
                IsBackupDegraded = false;
                FileUtils.TryDelete(RecoveryMarkerPath);
            } catch { IsBackupDegraded = true; }
        } finally {
            if (timed) t_lastDiskWriteMs += Stopwatch.GetElapsedTime(diskT0).TotalMilliseconds;
        }
    }

    private static Dictionary<string, List<string>> SanitizeHosts(Dictionary<string, List<string>>? src) {
        Dictionary<string, List<string>> dst = new(SC.Ordinal);
        if (src != null) foreach (var (k, v) in src)
            if (!string.IsNullOrWhiteSpace(k) && v?.Where(static x => !string.IsNullOrWhiteSpace(x))
                .Select(static x => x.Trim()).ToList() is { Count: > 0 } c) dst[k.Trim()] = c;
        return dst;
    }
    private bool IsPayloadProtectedLocked(string? fileName, HashSet<string>? journalProtected = null, bool journalReadable = true) {
        if (string.IsNullOrEmpty(fileName)) return false;
        if (_pinnedSnapshotFiles.ContainsKey(fileName)) return true;
        if (_backupReferencedFiles.Contains(fileName)) return true;
        if (!journalReadable) return true;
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
            if (cnt <= 1) { _pinnedSnapshotFiles.Remove(f); (released ??= []).Add(f); }
            else _pinnedSnapshotFiles[f] = cnt - 1;
        }
        if (released == null || (_deferredProfileDeletes.Count == 0 && _deferredRuleDeletes.Count == 0)) return;
        var jOk = TransactionJournal.TryGetProtectedPayloadFiles(RootDirectory, out var jp);
        foreach (var f in released) {
            if (_deferredProfileDeletes.Remove(f) &&
                !_index.Subscriptions.Any(s => EqI(s.DataFile, f) || EqI(s.RawFile, f)))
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
                if (fn.EndsWith(".bak", Ci) && _pinnedSnapshotFiles.ContainsKey(fn[..^4])) continue;
                FileUtils.TryDelete(p);
            }
        }
        Clean(ProfilesDirectory, _index.Subscriptions.SelectMany(static s => new[] { s.DataFile, s.RawFile }),
            _deferredProfileDeletes);
        Clean(RemoteRulesDirectory, _index.CustomRuleSets.Select(static c => c.PayloadFile), _deferredRuleDeletes);
    }

    private static bool FileHasDigest(string path, string digest) {
        try { return File.Exists(path) && EqI(FileUtils.Sha256File(path), digest); } catch { return false; }
    }
    private string StagePayloadBytesLocked(string dir, string id, string? cur, byte[] bytes, string ext, bool forceUnique = false) {
        Directory.CreateDirectory(dir); var digest = FileUtils.Sha256Hex(bytes);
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
        payload.ClashHosts = SanitizeHosts(sub.ClashHosts); payload.ClashDns = sub.ClashDns?.Clone();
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
        var p = Path.Combine(dir, fileName!); FileUtils.TryDelete(p); FileUtils.TryDelete(p + ".bak");
    }
    private void CleanupStagedFileLocked(
        string dir, string? oldFile, string? newFile, HashSet<string>? journalProtected = null, bool journalReadable = true) {
        if (!string.IsNullOrEmpty(newFile) && !EqI(newFile, oldFile)) DeletePayloadLocked(dir, newFile, journalProtected, journalReadable);
    }
    private void RetirePayloadFileLocked(
        string dir, string? oldFile, string? newFile, HashSet<string>? journalProtected = null, bool journalReadable = true) {
        if (!IsValidPayloadFileName(oldFile) || EqI(oldFile, newFile) || Path.Combine(dir, oldFile!) is var op && !File.Exists(op)) return;
        if (IsValidPayloadFileName(newFile)) { try { File.Copy(op, Path.Combine(dir, newFile! + ".bak"), true); } catch { return; } }
        DeletePayloadLocked(dir, oldFile, journalProtected, journalReadable);
    }
    private static T? ReadWithBackup<T>(string dir, string? fileName, string ext, Func<string, T?> reader) where T : class {
        if (!IsValidPayloadFileName(fileName, ext)) return null;
        static T? TryRead(Func<string, T?> fn, string p) { try { return fn(p); } catch { return null; } }
        var primary = Path.Combine(dir, fileName!);
        if (File.Exists(primary) && TryRead(reader, primary) is { } parsed) return parsed;
        if (primary + ".bak" is var bak && File.Exists(bak) && TryRead(reader, bak) is { } bakParsed)
            { try { File.Copy(bak, primary, true); } catch { } return bakParsed; }
        return null;
    }
    private static T? ReadJsonPayload<T>(string dir, string? fileName, JsonTypeInfo<T> ti) where T : class =>
        ReadWithBackup(dir, fileName, "json", p => { using var fs = File.OpenRead(p); return JsonSerializer.Deserialize(fs, ti); });
    private static string? ReadRawPayload(string dir, string? fileName) => ReadWithBackup(dir, fileName, "raw", File.ReadAllText);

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
            var activeMeta = !string.IsNullOrWhiteSpace(activeId) &&
                idx.Subscriptions.FirstOrDefault(s => s.Id == activeId) is { } sub ? ToMetadataCopy(sub) : null;
            var hasCustom = idx.CustomNodes.Any(static c => c.Enabled);
            List<EnabledRuleSetStamp> stamps = [];
            foreach (var c in idx.CustomRuleSets)
                if (c.Enabled) stamps.Add(new(c.Id, c.ObjectGeneration, c.ContentRevision, c.Target));
            return new(
                ReadStateStampLocked(), idx.LocalRulesRevision, idx.SettingsRevision, idx.SelectionRevision,
                activeId, activeMeta, hasCustom, stamps, idx.Settings.Clone(), idx.Selected,
                idx.ManagedNodeOverride?.Clone());
        }
    }
    public StoreConfigBuildSnapshot CaptureConfigBuildSnapshot(
        HydratedSubscription? candidateActiveSub = null, AppSettings? candidateSettings = null,
        string? candidateSelectedNode = null, ManagedNodeOverride? candidatePinOverride = null,
        bool useExplicitPin = false) {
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
                    activeSubId = idx.ActiveSub;
                    var activeEntry = !string.IsNullOrWhiteSpace(activeSubId)
                        ? idx.Subscriptions.FirstOrDefault(s => s.Id == activeSubId) : null;
                    activeSubMeta = activeEntry != null ? ToMetadataCopy(activeEntry) : null;
                    if (candidateActiveSub == null && activeEntry != null) {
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
                if ((!payload.DnsChecked || payload.DnsSchemaVersion < SubscriptionPayload.CurrentDnsSchemaVersion) &&
                    EqI(activeSubToHydrate.Format, "clash") && !string.IsNullOrEmpty(activeSubToHydrate.RawFile) &&
                    ReadRawPayload(ProfilesDirectory, activeSubToHydrate.RawFile) is { Length: > 0 } src) {
                    if (!ClashYamlParser.HasTopLevelHostsOrDns(src) &&
                        ShareLinkParser.TryDecodeCompactBase64(src.TrimStart('\uFEFF'), 12, out var dec, true) &&
                        ClashYamlParser.HasTopLevelHostsOrDns(dec)) src = dec;
                    var (hosts, dns) = ClashYamlParser.ParseHostsAndDns(src);
                    if (hosts.Count > 0) payload.ClashHosts = hosts;
                    if (dns != null) payload.ClashDns = dns;
                }
                activeSub = HydrateEntry(activeSubToHydrate, payload, null);
                hydratedForCache = activeSub;
            }

            var enabledRuleSets = new List<HydratedCustomRuleSet>(enabledCrsEntries.Count);
            foreach (var e in enabledCrsEntries) {
                var rules = ReadJsonPayload(RemoteRulesDirectory, e.PayloadFile, J.Default.CustomRuleSetPayload)?.Rules ?? [];
                HydratedCustomRuleSet h = new() { Rules = rules };
                e.CopyMetadataTo(h); h.Count = rules.Count;
                enabledRuleSets.Add(h);
            }

            return new(
                stamp, localRulesRev, settingsRev, selectionRev, activeSubId, activeSubMeta, activeSub,
                enabledCustomNodes, localRules, enabledRuleSets, enabledCrsStamps,
                settings, selectedNode, nodeOverride, lockWaitMs, lockHoldMs);
        } finally {
            if (pinnedFiles is { Count: > 0 } || hydratedForCache != null) {
                lock (_gate) {
                    if (hydratedForCache != null && activeSubToHydrate != null &&
                        _cachedProfile?.Id != activeSubToHydrate.Id &&
                        Volatile.Read(ref _storeEpoch) == stamp.StoreEpoch &&
                        _index.Subscriptions.FirstOrDefault(s => s.Id == activeSubToHydrate.Id) is { } cur &&
                        cur.ObjectGeneration == activeSubToHydrate.ObjectGeneration &&
                        cur.MetadataRevision == activeSubToHydrate.MetadataRevision &&
                        cur.ContentRevision == activeSubToHydrate.ContentRevision &&
                        EqI(cur.DataFile, activeSubToHydrate.DataFile) &&
                        EqI(cur.RawFile, activeSubToHydrate.RawFile))
                        _cachedProfile = (activeSubToHydrate.Id, hydratedForCache.Clone(false));
                    if (pinnedFiles is { Count: > 0 }) UnpinSnapshotFilesLocked(pinnedFiles);
                }
            }
        }
    }

    // --- Settings & Session State ---
    public AppSettings GetSettings() => WithLock(static i => i.Settings.Clone());
    public AppSettings UpdateSettings(Action<AppSettings> mutate) => Transact(i => {
        var cand = i.Settings.Clone(); mutate(cand); ValidateSettingsCandidate(cand);
        i.Settings = cand; i.SettingsRevision++; CommitIndexLocked(); SyncScalarSettingsLocked(); return i.Settings.Clone();
    });
    public string? ActiveSubId { get => WithLock(static i => i.ActiveSub); set => Commit(i => { i.ActiveSub = value; i.SelectionRevision++; }); }
    public string? SelectedNode { get => WithLock(static i => i.Selected); set => Commit(i => { i.Selected = value; i.SelectionRevision++; }); }
    public bool LastRunning { get => WithLock(static i => i.LastRunning); set => Commit(i => i.LastRunning = value); }
    public (string? Server, ProxyRegistrySnapshot? Restore) GetSystemProxyOwnership() =>
        WithLock(static i => (i.OwnedSystemProxyServer, CloneProxySnapshot(i.OwnedSystemProxyRestore)));
    public void SetSystemProxyOwnership(string? server, ProxyRegistrySnapshot? restore) =>
        Commit(i => { i.OwnedSystemProxyServer = server; i.OwnedSystemProxyRestore = CloneProxySnapshot(restore); });
    public List<string>? GetPendingUwpSids() => WithLock(static i => i.PendingUwpLoopbackSids?.ToList());
    public void SetPendingUwpSids(List<string>? sids) => Commit(i => i.PendingUwpLoopbackSids = sids?.ToList());
    public ManagedNodeOverride? GetNodeOverride() => WithLock(static i => i.ManagedNodeOverride?.Clone());
    public void SetNodeOverride(ManagedNodeOverride? value) =>
        Commit(i => { i.ManagedNodeOverride = value?.Clone(); i.SelectionRevision++; });
    public void CommitProfileActivation(string? activeSubId, bool clearIncompatibleOverride = true) => Commit(i => {
        if (activeSubId != null && i.Subscriptions.All(s => s.Id != activeSubId))
            throw new KeyNotFoundException($"Profile '{activeSubId}' not found.");
        i.ActiveSub = activeSubId;
        if (clearIncompatibleOverride && i.ManagedNodeOverride is { } ov &&
            (string.IsNullOrEmpty(activeSubId) || string.IsNullOrEmpty(ov.ProfileId) || !Eq(ov.ProfileId, activeSubId)))
            i.ManagedNodeOverride = null;
        i.SelectionRevision++;
    });
    public void CommitRoutingSelection(string? selectedNode, ManagedNodeOverride? nodeOverride, bool updateOverride = false) => Commit(i => {
        i.Selected = selectedNode;
        if (updateOverride) i.ManagedNodeOverride = nodeOverride?.Clone();
        i.SelectionRevision++;
    });
    public (long UpdatedAt, long AttemptedAt) GetGeoTimestamps() => WithLock(static i => (i.GeoUpdatedAt, i.GeoAttemptedAt));
    public void SetGeoTimestamps(long? updatedAt = null, long? attemptedAt = null) => Commit(i =>
        { if (updatedAt.HasValue) i.GeoUpdatedAt = updatedAt.Value; if (attemptedAt.HasValue) i.GeoAttemptedAt = attemptedAt.Value; });
    public string? GetLastSeenAppVersion() => WithLock(static i => i.LastSeenAppVersion);
    public void SetLastSeenAppVersion(string? version) => Transact(i => {
        if (AC.NormalizeVersionString(version) is var n && !Eq(i.LastSeenAppVersion, n))
            { i.LastSeenAppVersion = n; CommitIndexLocked(); }
    });
    private static ProxyRegistrySnapshot? CloneProxySnapshot(ProxyRegistrySnapshot? s) => s == null ? null : new() {
        OwnedServer = s.OwnedServer, Enable = new() { Exists = s.Enable?.Exists ?? false, Value = s.Enable?.Value },
        Server = new() { Exists = s.Server?.Exists ?? false, Value = s.Server?.Value },
        Override = new() { Exists = s.Override?.Exists ?? false, Value = s.Override?.Value } };

    // --- Subscriptions ---
    private static SubscriptionMetadata ToMetadataCopy(SubscriptionIndexEntry s, bool canRollback = false)
        { var m = new SubscriptionMetadata(); s.CopyMetadataTo(m); m.CanRollback = canRollback; return m; }
    private static HydratedSubscription HydrateEntry(SubscriptionIndexEntry e, SubscriptionPayload p, string? raw) {
        HydratedSubscription h = new() { Nodes = p.Nodes, PolicyGroups = p.PolicyGroups, ClashRules = p.ClashRules,
            ClashRuleProviders = p.ClashRuleProviders, ClashProxyProviders = p.ClashProxyProviders,
            ClashHosts = p.ClashHosts, ClashDns = p.ClashDns, Raw = raw };
        e.CopyMetadataTo(h); h.NodeCount = p.Nodes.Count; h.ProviderCount = p.ClashProxyProviders.Count; return h;
    }
    public List<SubscriptionMetadata> ListSubscriptions(Func<string, bool>? canRollbackPredicate = null) =>
        WithLock(i => i.Subscriptions.Select(s => ToMetadataCopy(s, canRollbackPredicate?.Invoke(s.Id) ?? false)).ToList());
    internal (IReadOnlyList<(string Id, string Name)> Subscriptions, IReadOnlyList<string> CustomRuleSets)
        GetDueAutoUpdateTargets(long nowUnixMs) {
        bool Due(int m, string? u, long up, long a) => m > 0 && !string.IsNullOrEmpty(u) && nowUnixMs - Math.Max(up, a) >= m * 60_000L;
        return WithLock(idx => (
            (IReadOnlyList<(string, string)>)[.. idx.Subscriptions.Where(s =>
                Due(s.AutoUpdateMinutes, s.Url, s.UpdatedAt, s.AutoUpdateLastAttemptAt)).Select(static s => (s.Id, s.Name))],
            (IReadOnlyList<string>)[.. idx.CustomRuleSets.Where(c =>
                Due(c.AutoUpdateMinutes, c.Url, c.UpdatedAt, c.AutoUpdateLastAttemptAt)).Select(static c => c.Id)]));
    }
    public SubscriptionMetadata? GetSubscriptionMetadata(string? id) => string.IsNullOrWhiteSpace(id) ? null
        : WithLock(i => i.Subscriptions.FirstOrDefault(x => x.Id == id) is { } s ? ToMetadataCopy(s) : null);
    public List<FallbackNodeEntry> GetSubscriptionFallbackNodes(string? id) => string.IsNullOrWhiteSpace(id) ? []
        : WithLock<List<FallbackNodeEntry>>(i => i.Subscriptions.FirstOrDefault(x => x.Id == id)?.FallbackNodes is { Count: > 0 } fb
            ? [.. fb.Select(static f => f.Clone())] : []);
    public void SetSubscriptionFallbackNodes(string id, IReadOnlyList<FallbackNodeEntry>? entries) => Transact(i => {
        var e = FindSubOrThrow(i, id); e.FallbackNodes = SanitizeFallbackNodes(entries); e.MetadataRevision++;
        CommitIndexLocked(); if (_cachedProfile?.Id == id) _cachedProfile = null;
    });
    public (string Name, string Raw)? GetSubscriptionNameAndRaw(string? id) => string.IsNullOrWhiteSpace(id) ? null
        : WithLock(i => i.Subscriptions.FirstOrDefault(s => s.Id == id) is { } e ? (e.Name, e.RawFile) : ((string, string?)?)null)
            is { } f ? (f.Item1, ReadRawPayload(ProfilesDirectory, f.Item2) ?? "") : null;

    public static List<FallbackNodeEntry>? SanitizeFallbackNodes(IEnumerable<FallbackNodeEntry>? raw) {
        if (raw == null) return null;
        List<FallbackNodeEntry> res = []; HashSet<string> names = new(SC.Ordinal), fps = new(SC.Ordinal);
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
        if (payload == null && (preloadedRaw ?? ReadRawPayload(ProfilesDirectory, entry.RawFile)) is { Length: > 0 } rawFb) try {
            var p = SubscriptionService.ParseContent(rawFb);
            payload = new() { Nodes = p.Nodes, PolicyGroups = p.PolicyGroups, ClashRules = p.ClashRules, ClashHosts = p.ClashHosts,
                ClashRuleProviders = p.ClashRuleProviders, ClashProxyProviders = p.ClashProxyProviders, ClashDns = p.ClashDns };
        } catch { }
        payload ??= new(); payload.Nodes = [.. (payload.Nodes ?? []).OfType<ProxyNode>()];
        payload.PolicyGroups = [.. (payload.PolicyGroups ?? []).OfType<PolicyGroup>()];
        payload.ClashRules = [.. (payload.ClashRules ?? []).Where(static r => !string.IsNullOrWhiteSpace(r))];
        payload.ClashRuleProviders = ModelCloneHelpers.CloneDict(payload.ClashRuleProviders, static v => v);
        payload.ClashProxyProviders = ProxyProviderValidator.NormalizeProxyProviders(payload.ClashProxyProviders);
        payload.ClashHosts = SanitizeHosts(payload.ClashHosts); return payload;
    }

    public HydratedSubscription? GetSubscription(string? id, bool includeRaw = false) =>
        string.IsNullOrWhiteSpace(id) ? null : WithLock(idx => {
        if (idx.Subscriptions.FirstOrDefault(s => s.Id == id) is not { } entry) return null;
        if (!includeRaw && _cachedProfile?.Id == id) return _cachedProfile.Value.Sub.Clone(false);
        var rawText = includeRaw ? (ReadRawPayload(ProfilesDirectory, entry.RawFile) ?? "") : null;
        var payload = ReadNormalizedPayload(entry, rawText);
        if ((!payload.DnsChecked || payload.DnsSchemaVersion < SubscriptionPayload.CurrentDnsSchemaVersion) &&
            EqI(entry.Format, "clash") && (!string.IsNullOrEmpty(entry.RawFile) || !string.IsNullOrEmpty(rawText))) {
            if ((rawText ?? ReadRawPayload(ProfilesDirectory, entry.RawFile)) is { Length: > 0 } src) {
                if (!ClashYamlParser.HasTopLevelHostsOrDns(src) &&
                    ShareLinkParser.TryDecodeCompactBase64(src.TrimStart('\uFEFF'), 12, out var dec, true) &&
                    ClashYamlParser.HasTopLevelHostsOrDns(dec)) src = dec;
                var (hosts, dns) = ClashYamlParser.ParseHostsAndDns(src);
                if (hosts.Count > 0) payload.ClashHosts = hosts; if (dns != null) payload.ClashDns = dns;
            }
            payload.DnsChecked = true; payload.DnsSchemaVersion = SubscriptionPayload.CurrentDnsSchemaVersion;
            var oldData = entry.DataFile; string? newData = null; var committed = false;
            try {
                newData = StageJsonLocked(ProfilesDirectory, entry.Id, oldData, payload, J.Compact.SubscriptionPayload);
                entry.DataFile = newData;
                CommitIndexLocked();
                committed = true;
            } catch {
                if (!committed) { entry.DataFile = oldData; CleanupStagedFileLocked(ProfilesDirectory, oldData, newData); }
            }
            if (committed) TryPostCommit(() => RetirePayloadFileLocked(ProfilesDirectory, oldData, newData));
        }
        var hydrated = HydrateEntry(entry, payload, rawText);
        if (!includeRaw) _cachedProfile = (id, hydrated.Clone(false)); return hydrated;
    });

    private static SubscriptionIndexEntry PopulateSubEntry(SubscriptionIndexEntry e, HydratedSubscription sub,
        string dataFile, string? rawFile, List<FallbackNodeEntry>? fb, bool normNameUrl) {
        sub.CopyMetadataTo(e);
        if (normNameUrl) { e.Name = string.IsNullOrWhiteSpace(sub.Name) ? "Profile" : sub.Name.Trim(); e.Url = sub.Url?.Trim() ?? ""; }
        e.UpdatedAt = sub.UpdatedAt > 0 ? sub.UpdatedAt : NowMs;
        e.ConfigHash = !string.IsNullOrEmpty(sub.ConfigHash) ? sub.ConfigHash : Fingerprints.ConfigFingerprint(sub);
        e.NodeCount = sub.Nodes.Count; e.ProviderCount = sub.ClashProxyProviders.Count;
        e.FallbackNodes = fb; e.DataFile = dataFile; e.RawFile = rawFile; return e;
    }
    private static void EnforceSubscriptionTotalsLocked(AppStoreIndex idx, string subId, int nodeCount, int providerCount) {
        long otherNodes = 0, otherProvs = 0;
        foreach (var s in idx.Subscriptions) { if (Eq(s.Id, subId)) continue; otherNodes += s.NodeCount; otherProvs += s.ProviderCount; }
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
        sub.ConfigHash = Fingerprints.ConfigFingerprint(sub); if (sub.UpdatedAt <= 0) sub.UpdatedAt = NowMs;
        var ex = idx.Subscriptions.FirstOrDefault(s => s.Id == sub.Id);
        if (ex == null && idx.Subscriptions.Count >= MaxSubscriptions)
            throw new InvalidOperationException($"Subscription limit reached ({MaxSubscriptions}).");
        EnforceSubscriptionTotalsLocked(idx, sub.Id, sub.Nodes.Count, sub.ClashProxyProviders.Count);
        var (oldData, oldRaw) = (ex?.DataFile, ex?.RawFile);
        var isNew = ex == null;
        var (prevGen, prevMetaRev, prevSrcRev, prevContentRev) =
            ex != null ? (ex.ObjectGeneration, ex.MetadataRevision, ex.SourceRevision, ex.ContentRevision) : (0L, 1L, 1L, 1L);
        var (prevUrl, prevHash) = ex != null ? ((ex.Url ?? "").Trim(), ex.ConfigHash) : ("", "");
        var (payload, newData, newRaw) = StageSubscriptionPayload(sub, oldData, oldRaw);
        try {
            var allocatedGen = isNew ? AllocateObjectGeneration(idx) : prevGen;
            if (ex == null) idx.Subscriptions.Add(ex = new() { Id = sub.Id });
            var fb = SanitizeFallbackNodes(sub.FallbackNodes) ?? SanitizeFallbackNodes(ex.FallbackNodes);
            PopulateSubEntry(ex, sub, newData, newRaw, fb, true);
            if (isNew) {
                ex.ObjectGeneration = allocatedGen;
                ex.MetadataRevision = 1; ex.SourceRevision = 1; ex.ContentRevision = 1;
            } else {
                ex.ObjectGeneration = prevGen;
                ex.MetadataRevision = prevMetaRev + 1;
                ex.SourceRevision = !Eq(prevUrl, (ex.Url ?? "").Trim()) ? prevSrcRev + 1 : prevSrcRev;
                var contentChanged = !Eq(prevHash, ex.ConfigHash) || !EqI(oldData, newData) || !EqI(oldRaw, newRaw);
                ex.ContentRevision = contentChanged ? prevContentRev + 1 : prevContentRev;
            }
            if (makeActiveIfNone && string.IsNullOrEmpty(idx.ActiveSub)) { idx.ActiveSub = ex.Id; idx.SelectionRevision++; }
            CommitIndexLocked();
        } catch {
            var jOk = TransactionJournal.TryGetProtectedPayloadFiles(RootDirectory, out var jp);
            CleanupStagedFileLocked(ProfilesDirectory, oldData, newData, jp, jOk);
            CleanupStagedFileLocked(ProfilesDirectory, oldRaw, newRaw, jp, jOk);
            throw;
        }
        TryPostCommit(() => {
            var jOk = TransactionJournal.TryGetProtectedPayloadFiles(RootDirectory, out var jp);
            RetirePayloadFileLocked(ProfilesDirectory, oldData, newData, jp, jOk);
            if (sub.Raw != null) RetirePayloadFileLocked(ProfilesDirectory, oldRaw, newRaw, jp, jOk);
        });
        var saved = HydrateEntry(ex, payload, sub.Raw);
        _cachedProfile = (ex.Id, saved.Clone(false)); return saved.Clone(sub.Raw != null);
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
        e.ObjectGeneration = prevGen; e.ContentRevision = prevContentRev;
        e.MetadataRevision = prevMetaRev + 1;
        e.SourceRevision = !Eq(prevUrl, e.Url) ? prevSrcRev + 1 : prevSrcRev;
        CommitIndexLocked(); if (_cachedProfile?.Id == id) _cachedProfile = null; return true;
    });
    public bool TryBeginSubscriptionRefresh(string id, long attemptedAt, out SubscriptionRefreshTicket ticket) {
        SubscriptionRefreshTicket tk = default;
        var ok = !string.IsNullOrWhiteSpace(id) && Transact(idx => {
            if (idx.Subscriptions.FirstOrDefault(s => s.Id == id) is not { } ex) return false;
            if (attemptedAt > 0 && ex.AutoUpdateLastAttemptAt != attemptedAt) {
                ex.AutoUpdateLastAttemptAt = attemptedAt; CommitIndexLocked();
                if (_cachedProfile?.Id == id) _cachedProfile = null;
            }
            tk = new(ex.Id, (ex.Url ?? "").Trim(), ex.UpdateViaProxy, StoreEpoch,
                ex.ObjectGeneration, ex.SourceRevision, ex.ContentRevision);
            return true;
        });
        ticket = tk; return ok;
    }
    private bool TryCommitSubscriptionContentCore(
        string id, long? expectedStoreEpoch, Func<SubscriptionIndexEntry, RefreshCommitStatus>? validate,
        Func<SubscriptionIndexEntry, HydratedSubscription> buildNext,
        out RefreshCommitStatus status, out HydratedSubscription? previous, out HydratedSubscription? saved) {
        var st = RefreshCommitStatus.Deleted;
        HydratedSubscription? prevOut = null, savedOut = null;
        var ok = Transact(idx => {
            if (expectedStoreEpoch.HasValue && Volatile.Read(ref _storeEpoch) != expectedStoreEpoch.Value)
                { st = RefreshCommitStatus.Replaced; return false; }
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
            next.ConfigHash = Fingerprints.ConfigFingerprint(next);
            var (oldData, oldRaw) = (ex.DataFile, ex.RawFile);
            var (payload, newData, newRaw) = StageSubscriptionPayload(next, oldData, oldRaw);
            try {
                PopulateSubEntry(ex, next, newData, newRaw, next.FallbackNodes, true);
                ex.ObjectGeneration = prevGen; ex.MetadataRevision = prevMetaRev;
                ex.SourceRevision = prevSrcRev; ex.ContentRevision = prevContentRev + 1;
                CommitIndexLocked();
            } catch {
                var jOk = TransactionJournal.TryGetProtectedPayloadFiles(RootDirectory, out var jp);
                CleanupStagedFileLocked(ProfilesDirectory, oldData, newData, jp, jOk);
                CleanupStagedFileLocked(ProfilesDirectory, oldRaw, newRaw, jp, jOk);
                throw;
            }
            TryPostCommit(() => {
                var jOk = TransactionJournal.TryGetProtectedPayloadFiles(RootDirectory, out var jp);
                RetirePayloadFileLocked(ProfilesDirectory, oldData, newData, jp, jOk);
                RetirePayloadFileLocked(ProfilesDirectory, oldRaw, newRaw, jp, jOk);
            });
            var hydrated = HydrateEntry(ex, payload, next.Raw ?? "");
            _cachedProfile = (ex.Id, hydrated.Clone(false));
            prevOut = prevHydrated; savedOut = hydrated.Clone(true); st = RefreshCommitStatus.Committed; return true;
        });
        status = st; previous = prevOut; saved = savedOut; return ok;
    }
    public bool TryCommitSubscriptionRefresh(
        in SubscriptionRefreshTicket ticket, ParsedSubscriptionResult parsed, string raw, SubscriptionUserInfo? fetchedUserInfo,
        long updatedAt, out RefreshCommitStatus status, out HydratedSubscription? previous, out HydratedSubscription? saved) {
        var tk = ticket;
        return TryCommitSubscriptionContentCore(tk.Id, tk.StoreEpoch, ex =>
            ex.ObjectGeneration != tk.ObjectGeneration ? RefreshCommitStatus.Replaced
            : ex.SourceRevision != tk.SourceRevision || !Eq((ex.Url ?? "").Trim(), (tk.Url ?? "").Trim()) ? RefreshCommitStatus.SourceChanged
            : ex.ContentRevision != tk.ContentRevision ? RefreshCommitStatus.ContentSuperseded : RefreshCommitStatus.Committed,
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
    public bool TryCommitSubscriptionRefresh(
        string id, ParsedSubscriptionResult parsed, string raw, SubscriptionUserInfo? fetchedUserInfo,
        long attemptedAt, long updatedAt, out HydratedSubscription? previous, out HydratedSubscription? saved) =>
        TryCommitSubscriptionContentCore(id, null, null, ex => new() {
            Id = ex.Id, Name = ex.Name, Url = ex.Url,
            AutoUpdateMinutes = Math.Clamp(ex.AutoUpdateMinutes, 0, MaxAutoUpdateMins),
            UpdateViaProxy = ex.UpdateViaProxy, FallbackNodes = SanitizeFallbackNodes(ex.FallbackNodes),
            AutoUpdateLastAttemptAt = attemptedAt, UserInfo = fetchedUserInfo?.Clone() ?? ex.UserInfo?.Clone(),
            Format = parsed.Format, Nodes = parsed.Nodes, PolicyGroups = parsed.PolicyGroups,
            ClashRules = parsed.ClashRules, ClashRuleProviders = parsed.ClashRuleProviders,
            ClashProxyProviders = parsed.ClashProxyProviders, ClashHosts = parsed.ClashHosts,
            ClashDns = parsed.ClashDns, Raw = raw ?? "", UpdatedAt = updatedAt > 0 ? updatedAt : NowMs
        }, out _, out previous, out saved);
    public bool TryRestoreSubscriptionContent(
        string id, HydratedSubscription content, out HydratedSubscription? previous,
        out HydratedSubscription? saved, bool replaceUserInfo = true) =>
        TryCommitSubscriptionContentCore(id, null, null, ex => new() {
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
        }, out _, out previous, out saved);
    public bool TryRollbackSubscriptionContent(
        string id, long expectedObjectGeneration, long expectedContentRevision,
        HydratedSubscription rollbackContent, out HydratedSubscription? restored) {
        ArgumentNullException.ThrowIfNull(rollbackContent);
        return TryCommitSubscriptionContentCore(id, null, ex =>
            ex.ObjectGeneration != expectedObjectGeneration ? RefreshCommitStatus.Replaced
            : ex.ContentRevision != expectedContentRevision ? RefreshCommitStatus.ContentSuperseded : RefreshCommitStatus.Committed,
            ex => new() {
                Id = ex.Id, Name = ex.Name, Url = ex.Url,
                AutoUpdateMinutes = Math.Clamp(ex.AutoUpdateMinutes, 0, MaxAutoUpdateMins),
                UpdateViaProxy = ex.UpdateViaProxy, FallbackNodes = SanitizeFallbackNodes(ex.FallbackNodes),
                AutoUpdateLastAttemptAt = ex.AutoUpdateLastAttemptAt,
                UserInfo = rollbackContent.UserInfo?.Clone(),
                Format = rollbackContent.Format, Nodes = rollbackContent.Nodes ?? [], PolicyGroups = rollbackContent.PolicyGroups ?? [],
                ClashRules = rollbackContent.ClashRules ?? [], ClashRuleProviders = rollbackContent.ClashRuleProviders ?? new(SC.Ordinal),
                ClashProxyProviders = rollbackContent.ClashProxyProviders ?? new(SC.Ordinal),
                ClashHosts = rollbackContent.ClashHosts ?? new(SC.Ordinal), ClashDns = rollbackContent.ClashDns?.Clone(),
                Raw = rollbackContent.Raw ?? "",
                UpdatedAt = rollbackContent.UpdatedAt > 0 ? rollbackContent.UpdatedAt : (ex.UpdatedAt > 0 ? ex.UpdatedAt : NowMs)
            }, out _, out _, out restored);
    }
    public bool RemoveSubscription(string id) => Transact(idx => {
        if (idx.Subscriptions.FirstOrDefault(s => s.Id == id) is not { } e) return false;
        idx.Subscriptions.Remove(e);
        var selChanged = false;
        if (idx.ActiveSub == id) { idx.ActiveSub = idx.Subscriptions.FirstOrDefault()?.Id; selChanged = true; }
        if (idx.ManagedNodeOverride?.ProfileId == id) { idx.ManagedNodeOverride = null; selChanged = true; }
        if (selChanged) idx.SelectionRevision++;
        CommitIndexLocked(); if (_cachedProfile?.Id == id) _cachedProfile = null;
        TryPostCommit(() => {
            var jOk = TransactionJournal.TryGetProtectedPayloadFiles(RootDirectory, out var jp);
            DeletePayloadLocked(ProfilesDirectory, e.DataFile, jp, jOk);
            DeletePayloadLocked(ProfilesDirectory, e.RawFile, jp, jOk);
        });
        return true;
    });

    // --- Custom Rule Sets & Local Rules ---
    public List<CustomRuleSetMetadata> ListCustomRuleSets() => WithLock(static i =>
        i.CustomRuleSets.Select(static c => { CustomRuleSetMetadata m = new(); c.CopyMetadataTo(m); return m; }).ToList());
    public HydratedCustomRuleSet? GetCustomRuleSet(string id) => WithLock(idx => {
        if (idx.CustomRuleSets.FirstOrDefault(c => c.Id == id) is not { } e) return null;
        var rules = ReadJsonPayload(RemoteRulesDirectory, e.PayloadFile, J.Default.CustomRuleSetPayload)?.Rules ?? [];
        HydratedCustomRuleSet h = new() { Rules = rules }; e.CopyMetadataTo(h); h.Count = rules.Count; return h;
    });
    public List<HydratedCustomRuleSet> GetAllHydratedCustomRuleSets(bool enabledOnly = false) =>
        [.. WithLock(i => i.CustomRuleSets.Where(c => !enabledOnly || c.Enabled).Select(static c => c.Id).ToList())
            .Select(GetCustomRuleSet).OfType<HydratedCustomRuleSet>()];
    private static CustomRuleSetIndexEntry PopulateCrsEntry(
        CustomRuleSetIndexEntry e, HydratedCustomRuleSet crs, string payloadFile, bool norm) {
        crs.CopyMetadataTo(e);
        if (norm) { e.Name = string.IsNullOrWhiteSpace(crs.Name) ? "Rule Set" : crs.Name.Trim(); e.Url = crs.Url?.Trim() ?? ""; }
        e.Format = "clash"; e.Target = LocalRulesEngine.NormalizeTarget(crs.Target); e.Kind = "inline"; e.Count = crs.Rules.Count;
        e.AutoUpdateMinutes = Math.Clamp(crs.AutoUpdateMinutes, 0, MaxAutoUpdateMins);
        e.UpdatedAt = crs.UpdatedAt > 0 ? crs.UpdatedAt : NowMs; e.PayloadFile = payloadFile; return e;
    }
    private string StageCrs(HydratedCustomRuleSet c, string? old, bool uniq = false) =>
        StageJsonLocked(RemoteRulesDirectory, c.Id, old, new CustomRuleSetPayload { Rules = c.Rules }, J.Compact.CustomRuleSetPayload, uniq);
    public HydratedCustomRuleSet SaveCustomRuleSet(HydratedCustomRuleSet crs) => Transact(idx => {
        crs.Id = string.IsNullOrWhiteSpace(crs.Id) ? Guid.NewGuid().ToString() : crs.Id.Trim();
        Arg(crs.Id.Length > MaxIdLength, $"Custom rule-set ID exceeds maximum length ({MaxIdLength}).");
        crs.Rules ??= [];
        var ex = idx.CustomRuleSets.FirstOrDefault(c => c.Id == crs.Id);
        if (ex == null && idx.CustomRuleSets.Count >= MaxCustomRuleSets)
            throw new InvalidOperationException($"Custom rule-set limit reached ({MaxCustomRuleSets}).");
        var isNew = ex == null; var oldFile = ex?.PayloadFile;
        var (prevGen, prevMetaRev, prevSrcRev, prevContentRev) =
            ex != null ? (ex.ObjectGeneration, ex.MetadataRevision, ex.SourceRevision, ex.ContentRevision) : (0L, 1L, 1L, 1L);
        var (prevUrl, prevTarget) = ex != null ? ((ex.Url ?? "").Trim(), LocalRulesEngine.NormalizeTarget(ex.Target)) : ("", "");
        var newFile = StageCrs(crs, oldFile);
        try {
            var allocatedGen = isNew ? AllocateObjectGeneration(idx) : prevGen;
            if (ex == null) idx.CustomRuleSets.Add(ex = new() { Id = crs.Id });
            PopulateCrsEntry(ex, crs, newFile, true);
            if (isNew) {
                ex.ObjectGeneration = allocatedGen;
                ex.MetadataRevision = 1; ex.SourceRevision = 1; ex.ContentRevision = 1;
            } else {
                ex.ObjectGeneration = prevGen;
                ex.MetadataRevision = prevMetaRev + 1;
                var srcChanged = !Eq(prevUrl, (ex.Url ?? "").Trim()) || !Eq(prevTarget, ex.Target);
                ex.SourceRevision = srcChanged ? prevSrcRev + 1 : prevSrcRev;
                ex.ContentRevision = !EqI(oldFile, newFile) ? prevContentRev + 1 : prevContentRev;
            }
            CommitIndexLocked();
        } catch { CleanupStagedFileLocked(RemoteRulesDirectory, oldFile, newFile); throw; }
        TryPostCommit(() => RetirePayloadFileLocked(RemoteRulesDirectory, oldFile, newFile));
        HydratedCustomRuleSet res = new() { Rules = [.. crs.Rules] }; ex.CopyMetadataTo(res); res.Count = crs.Rules.Count; return res;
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
        e.ObjectGeneration = prevGen; e.ContentRevision = prevContentRev;
        e.MetadataRevision = prevMetaRev + 1;
        e.SourceRevision = !Eq(prevUrl, e.Url) || !Eq(prevTarget, e.Target) ? prevSrcRev + 1 : prevSrcRev;
        CommitIndexLocked(); return true;
    });
    public bool TryBeginCustomRuleSetRefresh(string id, long attemptedAt, out CustomRuleSetRefreshTicket ticket) {
        CustomRuleSetRefreshTicket tk = default;
        var ok = !string.IsNullOrWhiteSpace(id) && Transact(idx => {
            if (idx.CustomRuleSets.FirstOrDefault(c => c.Id == id) is not { } ex) return false;
            if (attemptedAt > 0 && ex.AutoUpdateLastAttemptAt != attemptedAt) {
                ex.AutoUpdateLastAttemptAt = attemptedAt; CommitIndexLocked();
            }
            tk = new(ex.Id, (ex.Url ?? "").Trim(), LocalRulesEngine.NormalizeTarget(ex.Target), StoreEpoch,
                ex.ObjectGeneration, ex.SourceRevision, ex.ContentRevision);
            return true;
        });
        ticket = tk; return ok;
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
            if (ex.ObjectGeneration != tk.ObjectGeneration) { st = RefreshCommitStatus.Replaced; return false; }
            if (ex.SourceRevision != tk.SourceRevision || !Eq((ex.Url ?? "").Trim(), (tk.Url ?? "").Trim()) ||
                !Eq(LocalRulesEngine.NormalizeTarget(ex.Target), LocalRulesEngine.NormalizeTarget(tk.Target)))
                { st = RefreshCommitStatus.SourceChanged; return false; }
            if (ex.ContentRevision != tk.ContentRevision) { st = RefreshCommitStatus.ContentSuperseded; return false; }
            var prevRules = ReadJsonPayload(RemoteRulesDirectory, ex.PayloadFile, J.Default.CustomRuleSetPayload)?.Rules ?? [];
            HydratedCustomRuleSet prevHydrated = new() { Rules = [.. prevRules] };
            ex.CopyMetadataTo(prevHydrated); prevHydrated.Count = prevRules.Count;
            if (error == null && rules != null) {
                var oldFile = ex.PayloadFile;
                var newFile = StageJsonLocked(RemoteRulesDirectory, ex.Id, oldFile,
                    new CustomRuleSetPayload { Rules = rules }, J.Compact.CustomRuleSetPayload);
                try {
                    ex.Error = null; ex.PayloadFile = newFile; ex.Count = rules.Count;
                    ex.UpdatedAt = updatedAt > 0 ? updatedAt : NowMs; ex.ContentRevision++;
                    CommitIndexLocked();
                } catch { CleanupStagedFileLocked(RemoteRulesDirectory, oldFile, newFile); throw; }
                TryPostCommit(() => RetirePayloadFileLocked(RemoteRulesDirectory, oldFile, newFile));
                HydratedCustomRuleSet savedHydrated = new() { Rules = [.. rules] };
                ex.CopyMetadataTo(savedHydrated); savedHydrated.Count = rules.Count;
                prevOut = prevHydrated; savedOut = savedHydrated; st = RefreshCommitStatus.Committed; return true;
            }
            ex.Error = error; ex.MetadataRevision++;
            CommitIndexLocked();
            HydratedCustomRuleSet errHydrated = new() { Rules = [.. prevRules] };
            ex.CopyMetadataTo(errHydrated); errHydrated.Count = prevRules.Count;
            prevOut = prevHydrated; savedOut = errHydrated; st = RefreshCommitStatus.Committed; return true;
        });
        status = st; previous = prevOut; saved = savedOut; return ok;
    }
    public bool TryCommitCustomRuleSetRefresh(
        string id, List<string>? rules, string? error, long attemptedAt, long updatedAt, out bool enabled) {
        var en = false;
        var ok = Transact(idx => {
            if (idx.CustomRuleSets.FirstOrDefault(c => c.Id == id) is not { } ex) return false;
            ex.AutoUpdateLastAttemptAt = attemptedAt; ex.Error = error;
            if (error == null && rules != null) {
                var oldFile = ex.PayloadFile;
                var newFile = StageJsonLocked(RemoteRulesDirectory, ex.Id, oldFile,
                    new CustomRuleSetPayload { Rules = rules }, J.Compact.CustomRuleSetPayload);
                try {
                    ex.PayloadFile = newFile; ex.Count = rules.Count; ex.UpdatedAt = updatedAt > 0 ? updatedAt : NowMs;
                    ex.ContentRevision++;
                    CommitIndexLocked();
                } catch { CleanupStagedFileLocked(RemoteRulesDirectory, oldFile, newFile); throw; }
                TryPostCommit(() => RetirePayloadFileLocked(RemoteRulesDirectory, oldFile, newFile));
            } else { ex.MetadataRevision++; CommitIndexLocked(); }
            en = ex.Enabled; return true;
        });
        enabled = en; return ok;
    }
    public bool TryRollbackCustomRuleSetContent(
        string id, long expectedObjectGeneration, long expectedContentRevision,
        HydratedCustomRuleSet rollbackContent, out HydratedCustomRuleSet? restored) {
        ArgumentNullException.ThrowIfNull(rollbackContent);
        HydratedCustomRuleSet? resOut = null;
        var ok = Transact(idx => {
            if (idx.CustomRuleSets.FirstOrDefault(c => c.Id == id) is not { } ex) return false;
            if (ex.ObjectGeneration != expectedObjectGeneration || ex.ContentRevision != expectedContentRevision) return false;
            var rules = rollbackContent.Rules ?? [];
            var oldFile = ex.PayloadFile;
            var newFile = StageJsonLocked(RemoteRulesDirectory, ex.Id, oldFile,
                new CustomRuleSetPayload { Rules = rules }, J.Compact.CustomRuleSetPayload);
            try {
                ex.PayloadFile = newFile; ex.Count = rules.Count; ex.Error = rollbackContent.Error;
                ex.UpdatedAt = rollbackContent.UpdatedAt > 0 ? rollbackContent.UpdatedAt : (ex.UpdatedAt > 0 ? ex.UpdatedAt : NowMs);
                ex.ContentRevision++;
                CommitIndexLocked();
            } catch { CleanupStagedFileLocked(RemoteRulesDirectory, oldFile, newFile); throw; }
            TryPostCommit(() => RetirePayloadFileLocked(RemoteRulesDirectory, oldFile, newFile));
            HydratedCustomRuleSet h = new() { Rules = [.. rules] }; ex.CopyMetadataTo(h); h.Count = rules.Count;
            resOut = h; return true;
        });
        restored = resOut; return ok;
    }
    public bool RemoveCustomRuleSet(string id) => Transact(idx => {
        if (idx.CustomRuleSets.FirstOrDefault(c => c.Id == id) is not { } e) return false;
        idx.CustomRuleSets.Remove(e); CommitIndexLocked();
        TryPostCommit(() => DeletePayloadLocked(RemoteRulesDirectory, e.PayloadFile)); return true;
    });

    public List<LocalRuleRecord> ListLocalRules() => WithLock(static i => i.LocalRules.Select(static r => r.Clone()).ToList());
    public LocalRuleRecord SaveLocalRule(LocalRuleRecord input) {
        var norm = LocalRulesEngine.ValidateAndNormalize(input);
        Arg(norm.Id.Length > MaxIdLength, $"Local rule ID exceeds maximum length ({MaxIdLength}).");
        return Transact(idx => {
            var i = idx.LocalRules.FindIndex(r => r.Id == norm.Id);
            if (i < 0 && idx.LocalRules.Count >= MaxLocalRules)
                throw new InvalidOperationException($"Local rule limit reached ({MaxLocalRules}).");
            if (i >= 0) idx.LocalRules[i] = norm; else idx.LocalRules.Add(norm);
            idx.LocalRulesRevision++; CommitIndexLocked(); return norm.Clone();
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
            } else idx.LocalRules[ti] = plan.TargetRule.Clone();
            idx.LocalRulesRevision++;
            CommitIndexLocked();
            return new QuickRuleCommitResult(plan, idx.LocalRulesRevision);
        });

    // --- Standalone Custom Nodes ---
    public static CustomNodeRecord ValidateAndNormalizeCustomNode(CustomNodeRecord? input) {
        Arg(input?.Node == null, "Custom node payload is missing.");
        var node = input!.Node.Clone(); var server = ClashYamlParser.StripIpv6Brackets((node.Server ?? "").Trim());
        Arg(string.IsNullOrEmpty(server) || server.Length > 255 || server.Any(static c => char.IsWhiteSpace(c) || char.IsControl(c)),
            "Server address must be a valid hostname or IP.");
        node.Server = server; Arg(node.Port is < 1 or > 65535, "Port must be between 1 and 65535.");
        var normType = CB.NormalizeProxyType(node);
        Arg(string.IsNullOrEmpty(normType) || !CB.SupportedProxyTypes.Contains(normType) ||
            normType is "direct" or "reject" or "reject-drop", $"Unsupported proxy protocol: '{node.Type}'.");
        if (!CB.IsNodeSupported(node, out var reason))
            throw new ArgumentException($"Unsupported proxy configuration: {CB.FormatCompatibilityReason(reason, true)}.");
        var rawName = (node.Name ?? "").Replace('\r', ' ').Replace('\n', ' ').Replace(',', ' ').Trim();
        Arg(string.IsNullOrEmpty(rawName), "Node name is required."); if (rawName.Length > 128) rawName = rawName[..128].Trim();
        if (CB.ReservedNodeNamesIgnoreCase.Contains(rawName)) rawName += " Node";
        var dialer = (node.DialerProxy ?? "").Replace('\r', ' ').Replace('\n', ' ').Replace(',', ' ').Trim();
        if (dialer.Length > 256) dialer = dialer[..256].Trim();
        if (dialer.Length == 0 || string.Equals(dialer, "DIRECT", StringComparison.OrdinalIgnoreCase)) dialer = "";
        Arg(dialer.Length > 0 && Eq(dialer, rawName), "Node cannot use itself as transit proxy.");
        var id = string.IsNullOrWhiteSpace(input.Id) ? Guid.NewGuid().ToString() : input.Id.Trim();
        Arg(id.Length > MaxIdLength, "Custom node ID is invalid.");
        node.Type = normType; node.Name = rawName; node.CustomNodeId = id; node.DialerProxy = dialer.Length > 0 ? dialer : null;
        return new() { Id = id, Enabled = input.Enabled, Node = node, UpdatedAt = input.UpdatedAt > 0 ? input.UpdatedAt : NowMs };
    }

    public bool HasEnabledCustomNodes() => WithLock(static i => i.CustomNodes.Any(static c => c.Enabled));
    public List<CustomNodeRecord> ListCustomNodes() => WithLock(static i => i.CustomNodes.Select(static c => c.Clone()).ToList());
    public CustomNodeRecord? GetCustomNode(string? id) => string.IsNullOrWhiteSpace(id) ? null
        : WithLock(i => i.CustomNodes.FirstOrDefault(c => Eq(c.Id, id))?.Clone());
    private (HashSet<string> Used, Dictionary<string, int> Next) BeginCustomNodeNamesLocked(string? excludeId = null, int extra = 0) {
        HashSet<string> used = new(_index.CustomNodes.Count + extra, SC.Ordinal);
        foreach (var c in _index.CustomNodes) if (excludeId == null || !Eq(c.Id, excludeId)) used.Add(c.Node.Name);
        return (used, new(SC.Ordinal)); }
    private void CommitCustomNodesLocked() { CommitIndexLocked(); Interlocked.Increment(ref _customNodesVersion); }
    public CustomNodeRecord SaveCustomNode(CustomNodeRecord input) {
        var norm = ValidateAndNormalizeCustomNode(input); norm.UpdatedAt = NowMs;
        return Transact(idx => {
            var i = idx.CustomNodes.FindIndex(c => Eq(c.Id, norm.Id));
            if (i < 0 && idx.CustomNodes.Count >= MaxCustomNodes)
                throw new InvalidOperationException($"Custom node limit reached ({MaxCustomNodes:N0}).");
            var (used, next) = BeginCustomNodeNamesLocked(norm.Id);
            if (used.Contains(norm.Node.Name)) norm.Node.Name = CB.AllocateUniqueNodeName(norm.Node.Name, used, next);
            Arg(norm.Node.DialerProxy != null && Eq(norm.Node.DialerProxy, norm.Node.Name),
                "Node cannot use itself as transit proxy.");
            if (i >= 0) idx.CustomNodes[i] = norm; else idx.CustomNodes.Add(norm); CommitCustomNodesLocked(); return norm.Clone();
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
            idx.CustomNodes.AddRange(validated); CommitCustomNodesLocked(); return [.. validated.Select(static r => r.Clone())];
        });
    }
    public bool RemoveCustomNode(string id) => !string.IsNullOrWhiteSpace(id) &&
        Transact(idx => { var ok = idx.CustomNodes.RemoveAll(c => Eq(c.Id, id)) > 0; if (ok) CommitCustomNodesLocked(); return ok; });

    // --- Backup Snapshot Export / Atomic Replace ---
    public BackupData ExportSnapshot() => WithLock(idx => new BackupData {
        Settings = idx.Settings.Clone(), ActiveSub = idx.ActiveSub, Selected = idx.Selected,
        Subscriptions = [.. idx.Subscriptions.Select(s => GetSubscription(s.Id, true)).OfType<HydratedSubscription>()],
        CustomRuleSets = [.. idx.CustomRuleSets.Select(c => GetCustomRuleSet(c.Id)).OfType<HydratedCustomRuleSet>()],
        LocalRules = ListLocalRules(), CustomNodes = ListCustomNodes() });
    public void ReplaceSnapshot(BackupData snapshot) => Transact(idx => {
        Arg(snapshot == null, "Backup snapshot is missing.");
        var subs = snapshot!.Subscriptions ?? []; var ruleSets = snapshot.CustomRuleSets ?? [];
        var localRules = snapshot.LocalRules ?? []; var customNodes = snapshot.CustomNodes ?? [];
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
            var nextSettings = (snapshot.Settings ?? new()).Clone(); RepairSettings(nextSettings);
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
                sub.ConfigHash = Fingerprints.ConfigFingerprint(sub);
                var entry = PopulateSubEntry(new(), sub, dataFile, rawFile, SanitizeFallbackNodes(sub.FallbackNodes), false);
                entry.ObjectGeneration = AllocateObjectGeneration(idx);
                entry.MetadataRevision = Math.Max(1L, entry.MetadataRevision);
                entry.SourceRevision = Math.Max(1L, entry.SourceRevision);
                entry.ContentRevision = Math.Max(1L, entry.ContentRevision);
                nextSubs.Add(entry);
            }
            List<CustomRuleSetIndexEntry> nextCrs = new(ruleSets.Count);
            foreach (var crs in ruleSets) {
                Arg(crs == null || string.IsNullOrWhiteSpace(crs.Id) || crs.Id.Length > MaxIdLength || !seenCrsIds.Add(crs.Id),
                    "Snapshot contains missing, oversized, or duplicate custom rule-set ID.");
                crs!.Rules ??= [];
                var pf = StageCrs(crs, null, true);
                if (!prevRules.Contains(pf)) stagedRules.Add(pf);
                var entry = PopulateCrsEntry(new(), crs, pf, false);
                entry.ObjectGeneration = AllocateObjectGeneration(idx);
                entry.MetadataRevision = Math.Max(1L, entry.MetadataRevision);
                entry.SourceRevision = Math.Max(1L, entry.SourceRevision);
                entry.ContentRevision = Math.Max(1L, entry.ContentRevision);
                nextCrs.Add(entry);
            }
            idx.Settings = nextSettings; idx.Subscriptions = nextSubs;
            idx.ActiveSub = snapshot.ActiveSub != null && nextSubs.Any(s => s.Id == snapshot.ActiveSub)
                ? snapshot.ActiveSub : nextSubs.FirstOrDefault()?.Id;
            idx.Selected = snapshot.Selected; idx.CustomRuleSets = nextCrs; idx.CustomNodes = nextCustom;
            idx.LocalRules = nextLocal; idx.ManagedNodeOverride = null;
            idx.SettingsRevision++; idx.SelectionRevision++; idx.LocalRulesRevision++;
            CommitIndexLocked();
        } catch {
            var jOk = TransactionJournal.TryGetProtectedPayloadFiles(RootDirectory, out var jp);
            foreach (var f in stagedProf) DeletePayloadLocked(ProfilesDirectory, f, jp, jOk);
            foreach (var f in stagedRules) DeletePayloadLocked(RemoteRulesDirectory, f, jp, jOk);
            throw;
        }
        SyncScalarSettingsLocked(); Interlocked.Increment(ref _customNodesVersion);
        Interlocked.Increment(ref _storeEpoch); _cachedProfile = null;
        TryPostCommit(PruneOrphanPayloadsLocked);
    });
}
