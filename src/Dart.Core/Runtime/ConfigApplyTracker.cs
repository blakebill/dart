using System.Text;
using Dart.Core.Models;
using Dart.Core.Storage;
using static Dart.Core.Models.Rt;

namespace Dart.Core.Runtime;

public sealed record ConfigInputSnapshot(
    string? EffectiveProfileId,
    string? ProfileConfigHash,
    IReadOnlyList<FallbackNodeEntry> FallbackNodes,
    long CustomNodesVersion,
    long LocalRulesRevision,
    IReadOnlyList<EnabledRuleSetStamp> EnabledRuleSets,
    AppSettings SettingsSnapshot,
    string SelectedNode,
    ManagedNodeOverride? NodeOverride,
    string Fingerprint,
    long SourceDesiredVersion = 0,
    string ProfileOverrideHash = "",
    FletchCapabilities? Capabilities = null) {
    public static ConfigInputSnapshot Create(
        string? effectiveProfileId,
        string? profileConfigHash,
        IReadOnlyList<FallbackNodeEntry>? fallbackNodes,
        long customNodesVersion,
        long localRulesRevision,
        IReadOnlyList<EnabledRuleSetStamp>? enabledRuleSets,
        AppSettings settingsSnapshot,
        string? selectedNode,
        ManagedNodeOverride? nodeOverride,
        long sourceDesiredVersion = 0,
        string? profileOverrideYaml = null,
        FletchCapabilities? capabilities = null) {
        var s = (settingsSnapshot ?? new AppSettings()).Clone();
        var pin = nodeOverride?.Clone();
        var sel = selectedNode ?? AppConstants.AutoGroup;
        FallbackNodeEntry[] fb = fallbackNodes is { Count: > 0 }
            ? [.. fallbackNodes.Where(static f => f != null && HasText(f.Name)).Select(static f => f.Clone())] : [];
        EnabledRuleSetStamp[] crs = enabledRuleSets is { Count: > 0 }
            ? [.. enabledRuleSets.Where(static c => c != null)] : [];
        var ovHash = HasText(profileOverrideYaml) ? FileUtils.Sha256Hex(profileOverrideYaml!) : "";
        var fp = ComputeFingerprint(
            effectiveProfileId, profileConfigHash, fb, customNodesVersion, localRulesRevision, crs, s, sel, pin, ovHash, capabilities);
        return new(
            effectiveProfileId, profileConfigHash,
            fb, customNodesVersion, localRulesRevision, crs, s, sel, pin, fp, sourceDesiredVersion, ovHash, capabilities);
    }

    public ConfigInputSnapshot WithMutatedFields(
        Func<AppSettings, AppSettings>? mutateSettings = null,
        string? selectedNode = null,
        ManagedNodeOverride? nodeOverride = null,
        bool replaceNodeOverride = false) {
        var s0 = SettingsSnapshot.Clone();
        var nextSettings = mutateSettings != null ? (mutateSettings(s0) ?? s0) : s0;
        var nextSel = selectedNode ?? SelectedNode;
        var nextPin = replaceNodeOverride ? nodeOverride : NodeOverride;
        var fp = ComputeFingerprint(
            EffectiveProfileId, ProfileConfigHash, FallbackNodes, CustomNodesVersion, LocalRulesRevision, EnabledRuleSets,
            nextSettings, nextSel, nextPin, ProfileOverrideHash, Capabilities);
        return new(
            EffectiveProfileId, ProfileConfigHash, FallbackNodes, CustomNodesVersion, LocalRulesRevision, EnabledRuleSets,
            nextSettings, nextSel, nextPin, fp, SourceDesiredVersion, ProfileOverrideHash, Capabilities);
    }

    public ConfigInputSnapshot WithCapabilities(FletchCapabilities? capabilities) {
        var current = Capabilities ?? FletchCapabilities.AllSupported;
        var next = capabilities ?? FletchCapabilities.AllSupported;
        if (current == next) return this;
        var fp = ComputeFingerprint(
            EffectiveProfileId, ProfileConfigHash, FallbackNodes, CustomNodesVersion, LocalRulesRevision, EnabledRuleSets,
            SettingsSnapshot, SelectedNode, NodeOverride, ProfileOverrideHash, next);
        return new(
            EffectiveProfileId, ProfileConfigHash, FallbackNodes, CustomNodesVersion, LocalRulesRevision, EnabledRuleSets,
            SettingsSnapshot, SelectedNode, NodeOverride, fp, SourceDesiredVersion, ProfileOverrideHash, next);
    }

    private static string ComputeFingerprint(
        string? effProfId, string? effProfHash, IReadOnlyList<FallbackNodeEntry> fallbackNodes,
        long customNodesVersion, long localRulesRevision, IReadOnlyList<EnabledRuleSetStamp> enabledRuleSets,
        AppSettings s, string selectedNode, ManagedNodeOverride? pin, string profileOverrideHash,
        FletchCapabilities? capabilities = null) {
        var caps = capabilities ?? FletchCapabilities.AllSupported;
        var sb = new StringBuilder(512);
        sb.Append(effProfId ?? "").Append('|').Append(effProfHash ?? "").Append('|');
        foreach (var f in fallbackNodes) sb.Append(f.Name).Append(',');
        sb.Append('|').Append(customNodesVersion).Append('|').Append(localRulesRevision).Append('|');
        foreach (var c in enabledRuleSets)
            sb.Append(c.Id).Append(':').Append(c.ObjectGeneration).Append(':')
                .Append(c.ContentRevision).Append(':').Append(c.Target).Append(';');
        sb.Append('|').Append(selectedNode).Append('|')
            .Append(pin?.ProfileId ?? "").Append(':').Append(pin?.Group ?? "").Append(':').Append(pin?.Name ?? "");
        sb.Append('|').Append(s.MixedPort).Append('|').Append(s.ClashApiPort)
            .Append('|').Append(s.AllowLan).Append('|').Append(AppConstants.NormalizeBindAddress(s.BindAddress))
            .Append('|').Append(s.EnableTun)
            .Append('|').Append(AppConstants.NormalizeTunStack(s.TunStack))
            .Append('|').Append(AppConstants.NormalizeTunMtu(s.TunMtu))
            .Append('|').Append(caps.TunStrictRoute && s.TunStrictRoute).Append('|').Append(s.TunAutoRoute)
            .Append('|').Append(caps.TunAutoDetectInterface && s.TunAutoDetectInterface).Append('|').Append(s.TunDnsHijack)
            .Append('|').Append(AppConstants.NormalizeTunDnsMode(s.TunDnsMode)).Append('|').Append(s.TunBypassLan)
            .Append('|').Append(string.Join(',', s.TunBypassCidrs))
            .Append('|').Append(string.Join(',', s.TunBypassProcesses))
            .Append('|').Append(string.Join(',', s.TunBypassDomains))
            .Append('|').Append(s.UseProfileDns).Append('|').Append(s.EnableDnsOverride)
            .Append('|').Append(s.DnsRemote).Append('|').Append(s.DnsLocal).Append('|').Append(caps.ProxyIpVersion ? s.DnsStrategy : "")
            .Append('|').Append(s.BlockQuic).Append('|').Append(s.EnableIpv6)
            .Append('|').Append(AppConstants.NormalizeLogLevel(s.LogLevel)).Append('|').Append(s.ClashMode)
            .Append('|').Append(s.UseBuiltinRules).Append('|').Append(s.SmartMode)
            .Append('|').Append(string.Join(',', s.SmartRegions)).Append('|').Append(s.TestUrl).Append('|');
        foreach (var kv in s.RuleOverrides.OrderBy(static k => k.Key, ScOrd))
            sb.Append(kv.Key).Append('=').Append(kv.Value).Append(';');
        sb.Append('|');
        foreach (var kv in s.RuleGroupSelections.OrderBy(static k => k.Key, ScOrd))
            sb.Append(kv.Key).Append('=').Append(kv.Value).Append(';');
        sb.Append('|').Append(s.MainConfigYaml ?? "");
        sb.Append('|').Append(HasText(s.GlobalProfileMergeYaml) ? FileUtils.Sha256Hex(s.GlobalProfileMergeYaml!) : "");
        sb.Append('|').Append(profileOverrideHash);
        return FileUtils.Sha256Hex(sb.ToString());
    }
}
public sealed record ConfigApplyTicket(
    long RequestSeq, long TargetCoreGeneration, ConfigInputSnapshot InputSnapshot, HydratedSubscription? EffectiveProfile);
public sealed record ConfigApplyStatusSnapshot(
    RuntimeConsistencyState State,
    string? Message,
    long DesiredVersion,
    long AppliedVersion,
    bool HasUnappliedChanges,
    string? AppliedProfileId,
    string? AppliedConfigHash,
    string? AppliedClashMode,
    string? AppliedSelectedNode,
    bool? AppliedEnableTun);

public sealed class ConfigApplyTracker {
    private sealed record DesiredSnapshotCacheEntry(StoreStateStamp Stamp, ConfigInputSnapshot Snapshot);
    private const string PendingChangesEn = "Saved, not yet applied: newer configuration changes are pending.";
    private const string PendingChangesZh = "已保存，未生效：存在更新的配置变更待应用。";

    private readonly Lock _gate = new();
    private string _lastDesiredFingerprint;
    private long _desiredConfigVersion = 1;
    private ConfigInputSnapshot? _appliedSnapshot;
    private long _appliedConfigVersion;
    private long _applyReqSeq;
    private long _lastConfirmedApplySeq;
    private DesiredSnapshotCacheEntry? _desiredSnapshotCache;
    private volatile FletchCapabilities _capabilities = FletchCapabilities.AllSupported;
    private volatile bool _bypassDesiredSnapshotCacheForTest;
    private RuntimeConsistencyState _state = RuntimeConsistencyState.Synced;
    private string? _message;

    internal bool BypassDesiredSnapshotCacheForTest {
        get => _bypassDesiredSnapshotCacheForTest;
        set => _bypassDesiredSnapshotCacheForTest = value;
    }

    public FletchCapabilities Capabilities {
        get => _capabilities;
        set {
            var next = value ?? FletchCapabilities.AllSupported;
            lock (_gate) {
                if (_capabilities == next) return;
                _capabilities = next;
                Volatile.Write(ref _desiredSnapshotCache, null);
                if (_appliedSnapshot != null) {
                    var matchedLast = Eq(_appliedSnapshot.Fingerprint, _lastDesiredFingerprint);
                    _appliedSnapshot = _appliedSnapshot.WithCapabilities(next);
                    if (matchedLast) _lastDesiredFingerprint = _appliedSnapshot.Fingerprint;
                }
            }
        }
    }

    private static bool IsStampNewerOrEqual(StoreStateStamp a, StoreStateStamp b) =>
        a.StoreEpoch != b.StoreEpoch ? a.StoreEpoch > b.StoreEpoch
        : a.StoreMutationVersion != b.StoreMutationVersion ? a.StoreMutationVersion > b.StoreMutationVersion
        : a.CustomNodesVersion >= b.CustomNodesVersion;

    private static ConfigInputSnapshot BuildDesiredSnapshotFromStore(
        StoreDesiredInputsSnapshot d, FletchCapabilities? capabilities = null) {
        var effId = d.ActiveSubMetadata?.Id ?? (d.HasEnabledCustomNodes ? AppConstants.CustomOnlyProfileId : null);
        return ConfigInputSnapshot.Create(
            effId, d.ActiveSubMetadata?.ConfigHash, d.ActiveSubMetadata?.FallbackNodes,
            d.Stamp.CustomNodesVersion, d.LocalRulesRevision, d.EnabledRuleSetStamps,
            d.Settings, d.SelectedNode, d.NodeOverride,
            profileOverrideYaml: d.ActiveSubMetadata?.OverrideYaml, capabilities: capabilities);
    }

    internal static ConfigInputSnapshot CaptureInitialDesiredSnapshot(AppStore store) =>
        BuildDesiredSnapshotFromStore(store.CaptureDesiredStateInputs());

    internal ConfigInputSnapshot CaptureDesiredSnapshotUncached(AppStore store) =>
        BuildDesiredSnapshotFromStore(store.CaptureDesiredStateInputs(), _capabilities);

    internal ConfigInputSnapshot CaptureDesiredSnapshot(AppStore store) {
        if (_bypassDesiredSnapshotCacheForTest) return CaptureDesiredSnapshotUncached(store);
        var stamp = store.GetStateVersionStamp();
        var cached = Volatile.Read(ref _desiredSnapshotCache);
        if (cached != null && cached.Stamp == stamp) return cached.Snapshot;
        var d = store.CaptureDesiredStateInputs();
        var snap = BuildDesiredSnapshotFromStore(d, _capabilities);
        if (cached == null || IsStampNewerOrEqual(d.Stamp, cached.Stamp))
            Volatile.Write(ref _desiredSnapshotCache, new(d.Stamp, snap));
        return snap;
    }

    public ConfigApplyTracker(ConfigInputSnapshot initialDesired) {
        ArgumentNullException.ThrowIfNull(initialDesired);
        _lastDesiredFingerprint = initialDesired.Fingerprint;
    }

    public RuntimeConsistencyState State { get { lock (_gate) return _state; } }
    public string? Message { get { lock (_gate) return _message; } }
    public long DesiredConfigVersion { get { lock (_gate) return _desiredConfigVersion; } }
    public long AppliedConfigVersion { get { lock (_gate) return _appliedConfigVersion; } }
    public long LastConfirmedApplySeq { get { lock (_gate) return _lastConfirmedApplySeq; } }
    public ConfigInputSnapshot? AppliedSnapshot { get { lock (_gate) return _appliedSnapshot; } }
    public string? AppliedProfileId { get { lock (_gate) return _appliedSnapshot?.EffectiveProfileId; } }
    public string? AppliedConfigHash { get { lock (_gate) return _appliedSnapshot?.ProfileConfigHash; } }
    public string? AppliedClashMode { get { lock (_gate) return _appliedSnapshot?.SettingsSnapshot.ClashMode; } }
    public string? AppliedSelectedNode { get { lock (_gate) return _appliedSnapshot?.SelectedNode; } }
    public bool? AppliedEnableTun { get { lock (_gate) return _appliedSnapshot?.SettingsSnapshot.EnableTun; } }

    public long NextRequestSeq() => Interlocked.Increment(ref _applyReqSeq);

    public (ConfigInputSnapshot Snapshot, long Version) SyncDesired(ConfigInputSnapshot currentDesired) {
        ArgumentNullException.ThrowIfNull(currentDesired);
        lock (_gate) {
            var ver = SyncDesiredLocked(currentDesired.Fingerprint);
            return (currentDesired with { SourceDesiredVersion = ver }, ver);
        }
    }

    public ConfigApplyTicket CreateTicket(
        ConfigInputSnapshot builtInput, HydratedSubscription? effProf, long targetCoreGen, long? existingReqSeq = null) {
        ArgumentNullException.ThrowIfNull(builtInput);
        ConfigInputSnapshot stamped;
        lock (_gate) {
            var ver = builtInput.SourceDesiredVersion > 0
                ? builtInput.SourceDesiredVersion
                : SyncDesiredLocked(builtInput.Fingerprint);
            stamped = builtInput.SourceDesiredVersion == ver ? builtInput : builtInput with { SourceDesiredVersion = ver };
        }
        return new(existingReqSeq ?? NextRequestSeq(), targetCoreGen, stamped, effProf);
    }

    public bool TryConfirmApplied(
        ConfigApplyTicket ticket, long currentCoreGen, ConfigInputSnapshot latestStoreDesired,
        bool isEn, out ConfigApplyStatusSnapshot status, out bool matchesDesired) {
        ArgumentNullException.ThrowIfNull(ticket);
        ArgumentNullException.ThrowIfNull(latestStoreDesired);
        lock (_gate) {
            if (ticket.TargetCoreGeneration > 0 && ticket.TargetCoreGeneration != currentCoreGen) {
                matchesDesired = false;
                status = CaptureSnapshotLocked(latestStoreDesired, currentCoreGen > 0);
                return false;
            }
            if (ticket.RequestSeq < _lastConfirmedApplySeq) {
                matchesDesired = false;
                status = CaptureSnapshotLocked(latestStoreDesired, currentCoreGen > 0);
                return false;
            }
            _lastConfirmedApplySeq = ticket.RequestSeq;
            var latestVer = SyncDesiredLocked(latestStoreDesired.Fingerprint);
            var snap = ticket.InputSnapshot.WithCapabilities(_capabilities);
            matchesDesired = Eq(snap.Fingerprint, latestStoreDesired.Fingerprint);
            if (matchesDesired) {
                _appliedSnapshot = snap with { SourceDesiredVersion = latestVer };
                _appliedConfigVersion = latestVer;
                SetStateLocked(RuntimeConsistencyState.Synced, null);
            } else {
                var appliedVer = snap.SourceDesiredVersion;
                if (appliedVer <= 0 || appliedVer >= latestVer) appliedVer = latestVer > 1 ? latestVer - 1 : 0;
                _appliedSnapshot = snap with { SourceDesiredVersion = appliedVer };
                _appliedConfigVersion = appliedVer;
                if (_state != RuntimeConsistencyState.RecoveryRequired)
                    SetStateLocked(RuntimeConsistencyState.SavedNotApplied, isEn ? PendingChangesEn : PendingChangesZh);
            }
            status = CaptureSnapshotLocked(latestStoreDesired, isCoreRunning: true);
            return true;
        }
    }

    public bool TryConfirmLivePatch(
        long expectedCoreGen, long currentCoreGen, Func<ConfigInputSnapshot, ConfigInputSnapshot> mutateSingleField,
        ConfigInputSnapshot latestStoreDesired, bool isEn, out ConfigApplyStatusSnapshot status) {
        ArgumentNullException.ThrowIfNull(mutateSingleField);
        ArgumentNullException.ThrowIfNull(latestStoreDesired);
        lock (_gate) {
            if (expectedCoreGen != currentCoreGen || _appliedSnapshot == null) {
                status = CaptureSnapshotLocked(latestStoreDesired, currentCoreGen > 0);
                return false;
            }
            var latestVer = SyncDesiredLocked(latestStoreDesired.Fingerprint);
            var patched = mutateSingleField(_appliedSnapshot);
            if (Eq(patched.Fingerprint, latestStoreDesired.Fingerprint)) {
                _lastConfirmedApplySeq = NextRequestSeq();
                _appliedSnapshot = patched with { SourceDesiredVersion = latestVer };
                _appliedConfigVersion = latestVer;
                SetStateLocked(RuntimeConsistencyState.Synced, null);
            } else {
                _appliedSnapshot = patched;
                if (_state != RuntimeConsistencyState.RecoveryRequired && _state != RuntimeConsistencyState.Unknown) {
                    var msg = _state == RuntimeConsistencyState.SavedNotApplied && HasText(_message)
                        ? _message : (isEn ? PendingChangesEn : PendingChangesZh);
                    SetStateLocked(RuntimeConsistencyState.SavedNotApplied, msg);
                }
            }
            status = CaptureSnapshotLocked(latestStoreDesired, isCoreRunning: true);
            return true;
        }
    }

    public bool TryRecordFailure(
        long reqSeq, long expectedCoreGen, long currentCoreGen, bool isCoreRunning, bool isUnknown,
        string errorMessage, ConfigInputSnapshot latestStoreDesired, bool isEn) {
        ArgumentNullException.ThrowIfNull(latestStoreDesired);
        lock (_gate) {
            SyncDesiredLocked(latestStoreDesired.Fingerprint);
            if (reqSeq < _lastConfirmedApplySeq) return false;
            if (expectedCoreGen > 0 && currentCoreGen != expectedCoreGen && currentCoreGen > expectedCoreGen) return false;
            if (_state == RuntimeConsistencyState.RecoveryRequired) return false;
            if (isCoreRunning && _appliedSnapshot != null && Eq(_appliedSnapshot.Fingerprint, latestStoreDesired.Fingerprint)
                && !isUnknown)
                return false;
            var msg = isUnknown
                ? (isEn ? $"Saved, runtime state unknown: {errorMessage}" : $"已保存，运行状态未知：{errorMessage}")
                : (isEn ? $"Saved, not yet applied: {errorMessage}" : $"已保存，未生效：{errorMessage}");
            SetStateLocked(isUnknown ? RuntimeConsistencyState.Unknown : RuntimeConsistencyState.SavedNotApplied, msg);
            return true;
        }
    }

    public void ClearApplied() {
        lock (_gate) {
            _appliedSnapshot = null;
            _appliedConfigVersion = 0;
        }
    }

    public void MarkApplying() { lock (_gate) SetStateLocked(RuntimeConsistencyState.Applying, _message); }

    public void RestoreFromApplying(RuntimeConsistencyState prev) {
        lock (_gate) {
            if (_state != RuntimeConsistencyState.Applying) return;
            SetStateLocked(prev == RuntimeConsistencyState.Applying ? RuntimeConsistencyState.Unknown : prev, _message);
        }
    }

    public void MarkSavedPendingStart(ConfigInputSnapshot latestStoreDesired) {
        ArgumentNullException.ThrowIfNull(latestStoreDesired);
        lock (_gate) {
            SyncDesiredLocked(latestStoreDesired.Fingerprint);
            if (_state != RuntimeConsistencyState.RecoveryRequired)
                SetStateLocked(RuntimeConsistencyState.SavedPendingStart, null);
        }
    }

    public void MarkRolledBack(string? msg) { lock (_gate) SetStateLocked(RuntimeConsistencyState.RolledBack, msg); }
    public void SetState(RuntimeConsistencyState state, string? msg) { lock (_gate) SetStateLocked(state, msg); }

    public ConfigApplyStatusSnapshot CaptureSnapshot(ConfigInputSnapshot latestStoreDesired, bool isCoreRunning) {
        ArgumentNullException.ThrowIfNull(latestStoreDesired);
        lock (_gate) return CaptureSnapshotLocked(latestStoreDesired, isCoreRunning);
    }

    private long SyncDesiredLocked(string fingerprint) {
        if (!Eq(_lastDesiredFingerprint, fingerprint)) {
            _lastDesiredFingerprint = fingerprint;
            _desiredConfigVersion++;
        }
        return _desiredConfigVersion;
    }

    private void SetStateLocked(RuntimeConsistencyState state, string? msg) => (_state, _message) = (state, msg);

    private ConfigApplyStatusSnapshot CaptureSnapshotLocked(ConfigInputSnapshot latestStoreDesired, bool isCoreRunning) {
        var desiredVer = SyncDesiredLocked(latestStoreDesired.Fingerprint);
        var hasUnapplied = _state is RuntimeConsistencyState.SavedNotApplied
            or RuntimeConsistencyState.SavedPendingStart or RuntimeConsistencyState.Unknown
            || (isCoreRunning && (_appliedSnapshot == null || !Eq(_appliedSnapshot.Fingerprint, latestStoreDesired.Fingerprint)));
        return new(
            _state, _message, desiredVer, _appliedConfigVersion, hasUnapplied,
            _appliedSnapshot?.EffectiveProfileId, _appliedSnapshot?.ProfileConfigHash,
            _appliedSnapshot?.SettingsSnapshot.ClashMode, _appliedSnapshot?.SelectedNode,
            _appliedSnapshot?.SettingsSnapshot.EnableTun);
    }
}
