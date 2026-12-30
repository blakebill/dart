using System.Diagnostics;
using System.Security.Cryptography;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Runtime;
using Dart.Core.Serialization;
using Dart.Core.Storage;
using static Dart.Core.Models.AppConstants;
using static Dart.Core.Models.Rt;

namespace Dart.Core.Services;

/// <summary>
/// Host callbacks for <see cref="SubscriptionNodeService"/> (configured by DartController or standalone tests).
/// Invoked outside AppStore._gate; CommitMutationAsync, StartCoreAsync, and RestartCoreIfRunningAsync
/// run outside CoreLifecycleLane. Caller CancellationTokens (linked with per-subscription refresh CTS) propagate
/// to fetch/apply hooks; apply or commit failures execute single rollback/compensation before rethrowing.
/// </summary>
public sealed class SubscriptionNodeServiceHooks {
    internal IMutationServiceHost? Host { get; init; }
    public Func<bool, CancellationToken, bool, Task> CommitMutationAsync { get; init; } = static (_, _, _) => Task.CompletedTask;
    public Func<CancellationToken, Task> StartCoreAsync { get; init; } = static _ => Task.CompletedTask;
    public Func<CancellationToken, Task> RestartCoreIfRunningAsync { get; init; } = static _ => Task.CompletedTask;
    public Action<bool>? TrimIfDeepSleep { get; init; }
    public Func<string, int, CancellationToken, int, Task<FetchedSubscriptionResult>>? FetchSubscriptionAsync { get; init; }
    public Action<string, NodeDropDiagnostics?>? RecordProfileDropDiagnostics { get; init; }
    public Action<NodeDropDiagnostics?>? RecordCustomImportDiagnostics { get; init; }
}

public sealed class SubscriptionNodeService(
    AppStore store, ProfileHistoryStore history, TransactionJournal transactions,
    RecoveryCoordinator recovery, RuntimeService runtime, ConfigApplyTracker applyTracker,
    SubscriptionNodeServiceHooks? hooks = null, CoreManager? core = null,
    ProfileActivationService? activation = null) : MutationServiceBase(hooks?.Host) {
    private readonly AppStore _store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly ProfileHistoryStore _history = history ?? throw new ArgumentNullException(nameof(history));
    private readonly TransactionJournal _transactions = transactions ?? throw new ArgumentNullException(nameof(transactions));
    private readonly RecoveryCoordinator _recovery = recovery ?? throw new ArgumentNullException(nameof(recovery));
    private readonly RuntimeService _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
    private readonly ConfigApplyTracker _applyTracker = applyTracker ?? throw new ArgumentNullException(nameof(applyTracker));
    private readonly SubscriptionNodeServiceHooks _hooks = hooks ?? new();
    private readonly CoreManager? _core = core;
    private readonly ProfileActivationService? _activation = activation;
    private readonly KeyedRefreshCancellationRegistry _subRefreshes = new();

    private AppSettings Cfg => _store.GetSettings();
    private int RunningProxyPort => _core?.IsRunning == true ? _store.CurrentMixedPort : 0;
    private bool HasCoreBinary => _core?.ResolveBinaryPath() != null;
    private bool IsCoreProcessRunning => _core?.IsRunning ?? _runtime.IsCoreRunning;
    private string? EffectiveActiveProfileId => _activation?.GetEffectiveActiveProfileId() ?? _store.ActiveSubId;
    private void TrimIfDeepSleep(bool compact) => _hooks.TrimIfDeepSleep?.Invoke(compact);
    private ProfileVersionConflictException NewVersionConflict(string id) => new(id, Msg(
        "Profile was updated in the background since you opened the editor. Click Save again to overwrite with your draft.",
        "打开编辑器后配置已在后台更新。再次点击「保存」将以当前草稿覆盖，或关闭放弃。"));
    private Task<bool> ConfirmAppliedTicketAsync(ConfigApplyTicket ticket, bool completePendingRecovery, CancellationToken ct) =>
        _runtime.ConfirmAppliedTicketAsync(ticket, completePendingRecovery, ct);

    public static string GenerateRandomProfileName(IReadOnlyCollection<string>? existingNames = null) {
        const string alpha = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        static string Gen(int len) => string.Create(len, alpha, static (sp, a) => {
            for (var i = 0; i < sp.Length; i++)
                sp[i] = a[RandomNumberGenerator.GetInt32(a.Length)];
        });
        for (var i = 0; i < 32; i++)
            if (Gen(i < 24 ? 4 : 6) is var c && (existingNames == null || !existingNames.Contains(c, ScIc))) return c;
        return Gen(6);
    }
    private static HydratedSubscription ApplyParsed(HydratedSubscription t, ParsedSubscriptionResult p, string raw, long now) {
        (t.Format, t.UpdatedAt, t.Nodes, t.PolicyGroups) = (p.Format, now, p.Nodes, p.PolicyGroups);
        (t.ClashRules, t.ClashRuleProviders, t.ClashProxyProviders) = (p.ClashRules, p.ClashRuleProviders, p.ClashProxyProviders);
        (t.ClashHosts, t.ClashDns, t.Raw) = (p.ClashHosts, p.ClashDns, raw);
        return t;
    }
    private static void RequireNodesOrProviders(ParsedSubscriptionResult p, string msg) {
        if (p.Nodes.Count == 0 && p.ClashProxyProviders.Count == 0) throw new InvalidDataException(msg);
    }

    private void ClearDeadSelection(string? a, string? b = null) {
        if (_store.SelectedNode is { Length: > 0 } s && (Eq(s, a) || Eq(s, b))) _store.SelectedNode = AutoGroup;
        if (_store.GetNodeOverride()?.Name is { Length: > 0 } o && (Eq(o, a) || Eq(o, b))) _store.SetNodeOverride(null);
    }
    public async Task<CustomNodeRecord> SaveCustomNodeAsync(CustomNodeRecord record, CancellationToken ct = default) {
        var oldName = HasText(record.Id) ? _store.GetCustomNode(record.Id)?.Node.Name : null;
        var saved = _store.SaveCustomNode(record);
        if (!saved.Enabled) ClearDeadSelection(oldName, saved.Node.Name);
        else if (!string.IsNullOrEmpty(oldName) && !Eq(oldName, saved.Node.Name) && Eq(_store.SelectedNode, oldName))
            _store.SelectedNode = saved.Node.Name;
        await CA(_hooks.CommitMutationAsync(true, ct, true));
        return saved;
    }
    public async Task<List<CustomNodeRecord>> ImportCustomNodesAsync(
        string rawText, string defaultHostPortProto = "socks5", string? dialerProxy = null, CancellationToken ct = default) =>
        (await CA(ImportCustomNodesWithDiagnosticsAsync(rawText, defaultHostPortProto, dialerProxy, ct))).Imported;

    public async Task<CustomNodeImportResult> ImportCustomNodesWithDiagnosticsAsync(
        string rawText, string defaultHostPortProto = "socks5", string? dialerProxy = null, CancellationToken ct = default) {
        var (parsed, diag) = ShareLinkParser.ParseCustomNodeBatchInputWithDiagnostics(rawText, defaultHostPortProto);
        if (parsed.Count == 0) throw new InvalidDataException(
            Msg("No valid share links or proxy endpoints found.", "未能识别有效的节点分享链接或代理地址。"));
        if (!Blank(dialerProxy)) foreach (var n in parsed) if (Blank(n.DialerProxy)) n.DialerProxy = dialerProxy.Trim();
        var saved = _store.SaveCustomNodesBatch(parsed);
        _hooks.RecordCustomImportDiagnostics?.Invoke(diag.HasDrops ? diag.Clone("custom-import") : null);
        await CA(_hooks.CommitMutationAsync(true, ct, false));
        return new() { Imported = saved, Diagnostics = diag };
    }
    public async Task<bool> RemoveCustomNodeAsync(string id, CancellationToken ct = default) {
        var ex = _store.GetCustomNode(id);
        if (!_store.RemoveCustomNode(id)) return false;
        if (ex != null) ClearDeadSelection(ex.Node.Name);
        await CA(_hooks.CommitMutationAsync(true, ct, true));
        return true;
    }

    private CancellationTokenSource RegisterSubscriptionRefresh(string id, CancellationToken ct) =>
        _subRefreshes.Register(id, () => _runtime.ShuttingDown, ct);
    private void UnregisterSubscriptionRefresh(string id, CancellationTokenSource cts) => _subRefreshes.Unregister(id, cts);
    public void CancelSubscriptionRefreshes(string? id = null) => _subRefreshes.Cancel(id);

    public async Task<HydratedSubscription> AddSubscriptionAsync(
        string? customName, string inputUrlOrText, CancellationToken ct = default, bool autoStartIfReady = false) {
        var trimmed = (inputUrlOrText ?? "").Trim();
        if (trimmed.Length == 0) throw new ArgumentException("Please provide a subscription URL or share links.");
        var names = _store.ListSubscriptions().Select(static s => s.Name).ToHashSet(ScIc);
        ParsedSubscriptionResult parsed;
        string raw, url = "";
        SubscriptionUserInfo? userInfo = null;
        string? fetchedName = null, webPageUrl = null, preferredUserAgent = null;
        var autoUpdateMinutes = 0;
        if (!trimmed.Contains('\n') && !trimmed.Contains('\r')
            && (trimmed.StartsWith("http://", IC) || trimmed.StartsWith("https://", IC))) {
            var fetch = _hooks.FetchSubscriptionAsync ?? SubscriptionService.FetchSubscriptionAsync;
            var f = await CA(fetch(trimmed, RunningProxyPort, ct, 0));
            RequireNodesOrProviders(f.Parsed, "Subscription response did not contain any valid nodes or proxy-providers.");
            (parsed, raw, url, userInfo, fetchedName, autoUpdateMinutes, webPageUrl, preferredUserAgent) =
                (f.Parsed, f.Raw, trimmed, f.UserInfo, f.ProfileName, f.UpdateIntervalMinutes ?? 0, f.WebPageUrl, f.UserAgent);
        } else {
            parsed = await CA(SubscriptionService.ParseContentAsync(trimmed, ct));
            RequireNodesOrProviders(parsed, "Could not parse any valid Clash nodes or share links.");
            raw = trimmed;
        }
        var name = !Blank(customName) ? customName.Trim()
            : !Blank(fetchedName) ? fetchedName.Trim()
            : GenerateRandomProfileName(names);
        var sub = new HydratedSubscription {
            Id = Guid.NewGuid().ToString(), Name = name, Url = url, UserInfo = userInfo,
            AutoUpdateMinutes = autoUpdateMinutes, WebPageUrl = webPageUrl,
            PreferredUserAgent = SubscriptionService.NormalizeKnownUserAgent(preferredUserAgent)
        };
        var saved = _store.SaveSubscription(ApplyParsed(sub, parsed, raw, NowMs()), true);
        var dropDiag = parsed.Diagnostics.HasDrops ? parsed.Diagnostics.Clone("import") : null;
        saved.LastDropDiagnostics = dropDiag;
        _hooks.RecordProfileDropDiagnostics?.Invoke(saved.Id, dropDiag);
        MarkSavedPendingStartIfStopped();
        RaiseStateChanged();
        if (autoStartIfReady && !IsCoreProcessRunning && HasCoreBinary && EffectiveActiveProfileId != null)
            await CA(_hooks.StartCoreAsync(ct));
        return saved;
    }
    public Task UpdateSubscriptionMetadataAsync(
        string id, string name, string url, int autoUpdateMinutes, bool updateViaProxy, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        if (Blank(id)) throw new KeyNotFoundException("Subscription not found.");
        var (txId, sw, trimmedUrl, urlChanged) = (BeginTxLog("UpdateSubscriptionMetadata", id), Stopwatch.StartNew(), (url ?? "").Trim(), false);
        var found = _store.TryUpdateSubscriptionMetadata(id, e => {
            urlChanged = !Eq((e.Url ?? "").Trim(), trimmedUrl);
            e.Name = Blank(name) ? "Profile" : name.Trim();
            e.Url = trimmedUrl;
            e.AutoUpdateMinutes = autoUpdateMinutes;
            e.UpdateViaProxy = updateViaProxy;
            if (urlChanged) e.PreferredUserAgent = null;
        });
        if (!found) {
            EndTxLog(txId, "UpdateSubscriptionMetadata", OperationResultStatus.FailedWithoutChange, sw.ElapsedMilliseconds, "not found");
            throw new KeyNotFoundException("Subscription not found.");
        }
        if (urlChanged) CancelSubscriptionRefreshes(id);
        MarkSavedPendingStartIfStopped();
        RaiseStateChanged();
        EndTxLog(txId, "UpdateSubscriptionMetadata", OperationResultStatus.Succeeded, sw.ElapsedMilliseconds);
        return Task.CompletedTask;
    }
    private async Task ApplySubMutationOrRollbackAsync(
        string id, long expectedObjectGeneration, long expectedCommittedContentRevision,
        HydratedSubscription rollback, bool wasRun, CancellationToken ct) {
        if (!wasRun) {
            if (_store.GetSubscriptionMetadata(id) is { } m && m.ObjectGeneration == expectedObjectGeneration
                && m.ContentRevision == expectedCommittedContentRevision) await CA(_history.SaveAsync(rollback, CancellationToken.None));
            MarkSavedPendingStartIfStopped();
            RaiseStateChanged();
            return;
        }
        try {
            await CA(_hooks.RestartCoreIfRunningAsync(ct));
            if (_store.GetSubscriptionMetadata(id) is { } m && m.ObjectGeneration == expectedObjectGeneration)
                await CA(_history.SaveAsync(rollback, CancellationToken.None));
        } catch (OperationSupersededException) {
            if (_store.GetSubscriptionMetadata(id) is { } m && m.ObjectGeneration == expectedObjectGeneration)
                await CA(_history.SaveAsync(rollback, CancellationToken.None));
            throw;
        } catch (OperationCanceledException) when (_runtime.ShuttingDown) { throw; } catch (Exception primaryEx) {
            var rolledBack = _store.TryRollbackSubscriptionContent(
                id, expectedObjectGeneration, expectedCommittedContentRevision, rollback, out _);
            if (!rolledBack) { RaiseStateChanged(); throw; }
            Exception? recEx = null;
            if (!_runtime.ShuttingDown && (_runtime.CoreIntended || IsCoreProcessRunning)) {
                using var recCts = CreateRecoveryCts(15_000);
                try {
                    if (!IsCoreProcessRunning) await CA(_hooks.StartCoreAsync(recCts.Token));
                    else if (!Eq(_applyTracker.AppliedProfileId, id) || Blank(_applyTracker.AppliedConfigHash)
                        || !Eq(_applyTracker.AppliedConfigHash, rollback.ConfigHash))
                        await CA(_hooks.RestartCoreIfRunningAsync(recCts.Token));
                } catch (Exception ex) { recEx = ex; }
            }
            if (recEx != null) {
                _runtime.RuntimeState = CoreRuntimeState.Faulted;
                var errMsg = Msg($"Failed to restore core after rolling back profile change: {recEx.Message}",
                    $"回滚配置变更后恢复内核运行失败：{recEx.Message}");
                _applyTracker.SetState(RuntimeConsistencyState.RecoveryRequired, errMsg);
                RaiseStateChanged();
                throw new OperationRecoveryException(errMsg, OperationResultStatus.FailedWithRecoveryRequired, primaryEx, recEx);
            }
            _applyTracker.MarkRolledBack(Msg("Profile change failed to apply and was rolled back.", "配置变更应用失败，已自动回滚。"));
            RaiseStateChanged();
            throw;
        }
    }
    public async Task<bool> RemoveSubscriptionAsync(string id, CancellationToken ct = default) {
        if (Blank(id)) return false;
        var (wasActive, removed) = (Eq(_store.ActiveSubId, id), _store.RemoveSubscription(id));
        CancelSubscriptionRefreshes(id);
        _history.Remove(id);
        _hooks.RecordProfileDropDiagnostics?.Invoke(id, null);
        if (!removed) return false;
        if (wasActive && _runtime.ActiveOrIntended) {
            if (EffectiveActiveProfileId != null) await CA(_hooks.RestartCoreIfRunningAsync(ct));
            else await CA(_runtime.RunExclusiveStopAsync(true, ct));
        } else {
            MarkSavedPendingStartIfStopped();
            RaiseStateChanged();
        }
        return true;
    }
    public async Task<ProfileUpdateSummary> RefreshSubscriptionAsync(string id, CancellationToken ct = default) =>
        (await CA(RefreshSubscriptionCoreAsync(id, applyImmediately: true, trimOnExit: true, ct))).Summary;

    internal Task<(ProfileUpdateSummary Summary, DeferredRefreshMutation Mutation)> RefreshSubscriptionDeferredAsync(
        string id, CancellationToken ct = default) =>
        RefreshSubscriptionCoreAsync(id, applyImmediately: false, trimOnExit: false, ct);

    private async Task<(ProfileUpdateSummary Summary, DeferredRefreshMutation Mutation)> RefreshSubscriptionCoreAsync(
        string id, bool applyImmediately, bool trimOnExit, CancellationToken ct) {
        if (Blank(id)) throw new KeyNotFoundException("Subscription not found.");
        var (txId, sw) = (BeginTxLog("RefreshSubscription", id), Stopwatch.StartNew());
        using var linkedCts = RegisterSubscriptionRefresh(id, ct);
        var rct = linkedCts.Token;
        try {
            if (!_store.TryBeginSubscriptionRefresh(id, NowMs(), out var ticket))
                throw new KeyNotFoundException("Subscription not found.");
            if (Blank(ticket.Url))
                throw new InvalidOperationException("Local profiles do not have a remote URL to update.");
            var port = RunningProxyPort;
            var (primaryPort, fallbackPort) = (ticket.UpdateViaProxy ? port : 0, ticket.UpdateViaProxy ? 0 : port);
            var fetched = _hooks.FetchSubscriptionAsync != null
                ? await CA(_hooks.FetchSubscriptionAsync(ticket.Url, primaryPort, rct, fallbackPort))
                : await CA(SubscriptionService.FetchSubscriptionAsync(
                    ticket.Url, primaryPort, rct, fallbackPort, ticket.PreferredUserAgent, ticket.Format));
            RequireNodesOrProviders(fetched.Parsed,
                "Subscription update returned 0 nodes and 0 proxy-providers; kept existing configuration.");
            if (!_store.TryCommitSubscriptionRefresh(in ticket, fetched.Parsed, fetched.Raw, fetched.UserInfo,
                NowMs(), out var status, out var prev, out var saved, fetched.WebPageUrl, fetched.UserAgent)) {
                throw status switch {
                    RefreshCommitStatus.Deleted or RefreshCommitStatus.Replaced =>
                        new KeyNotFoundException("Subscription was deleted or replaced during update."),
                    RefreshCommitStatus.SourceChanged or RefreshCommitStatus.ContentSuperseded =>
                        new OperationSupersededException("subscription-refresh", rct),
                    _ => new InvalidOperationException($"Subscription refresh commit failed ({status}).")
                };
            }
            var summary = ModelFingerprints.ComputeUpdateSummary(prev!, saved!);
            var dropDiag = fetched.Parsed.Diagnostics.HasDrops ? fetched.Parsed.Diagnostics.Clone("refresh") : null;
            summary.DropDiagnostics = dropDiag;
            var affectsRuntime = Eq(_store.ActiveSubId, id);
            var expectedGen = saved!.ObjectGeneration;
            var expectedRev = saved.ContentRevision;
            var rollback = prev!;
            var mutation = new DeferredRefreshMutation(
                affectsRuntime,
                () => _store.TryRollbackSubscriptionContent(id, expectedGen, expectedRev, rollback, out _),
                OnApplied: async () => {
                    _hooks.RecordProfileDropDiagnostics?.Invoke(id, dropDiag);
                    if (_store.GetSubscriptionMetadata(id) is { } m && m.ObjectGeneration == expectedGen)
                        await CA(_history.SaveAsync(rollback, CancellationToken.None));
                },
                OnCommittedWithoutReload: async () => {
                    _hooks.RecordProfileDropDiagnostics?.Invoke(id, dropDiag);
                    if (_store.GetSubscriptionMetadata(id) is { } m && m.ObjectGeneration == expectedGen
                        && m.ContentRevision == expectedRev)
                        await CA(_history.SaveAsync(rollback, CancellationToken.None));
                });
            if (applyImmediately) {
                var wasRun = affectsRuntime && _runtime.ActiveOrIntended;
                await CA(ApplySubMutationOrRollbackAsync(id, expectedGen, expectedRev, rollback, wasRun, rct));
                _hooks.RecordProfileDropDiagnostics?.Invoke(id, dropDiag);
            }
            EndTxLog(txId, "RefreshSubscription", OperationResultStatus.Succeeded, sw.ElapsedMilliseconds);
            return (summary, mutation);
        } catch (OperationSupersededException ex) {
            EndTxLog(txId, "RefreshSubscription", OperationResultStatus.Superseded, sw.ElapsedMilliseconds, ex.Message);
            throw;
        } catch (OperationCanceledException ex) {
            EndTxLog(txId, "RefreshSubscription", OperationResultStatus.Cancelled, sw.ElapsedMilliseconds, ex.Message);
            throw;
        } catch (Exception ex) {
            EndTxLog(txId, "RefreshSubscription",
                ex is OperationRecoveryException ore ? ore.Status : OperationResultStatus.FailedWithoutChange,
                sw.ElapsedMilliseconds, ex.Message);
            throw;
        } finally {
            UnregisterSubscriptionRefresh(id, linkedCts);
            if (trimOnExit) TrimIfDeepSleep(true);
        }
    }
    public async Task<HydratedSubscription> SaveRawSubscriptionContentAsync(
        string id, string rawContent, CancellationToken ct = default,
        string? expectedConfigHash = null, bool applyToRuntime = true) {
        var (txId, sw) = (BeginTxLog("SaveRawSubscription", id), Stopwatch.StartNew());
        try {
            var norm = SubscriptionService.NormalizeEditorLineEndings(rawContent);
            var parsed = await CA(Task.Run(() => SubscriptionService.ParseContent(norm), ct));
            if (parsed.YamlSyntaxError is { } yamlErr) throw YamlEditorSupport.CreateSyntaxException(yamlErr, IsEn);
            RequireNodesOrProviders(parsed, "Edited content contains no supported nodes or proxy-providers.");
            var dropDiag = parsed.Diagnostics.HasDrops ? parsed.Diagnostics.Clone("raw-save") : null;
            var meta = _store.GetSubscriptionMetadata(id) ?? throw new KeyNotFoundException("Subscription not found.");
            if (expectedConfigHash != null && !Eq(meta.ConfigHash, expectedConfigHash)) throw NewVersionConflict(id);
            HydratedSubscription BuildCandidate(SubscriptionMetadata m) {
                var c = new HydratedSubscription();
                m.CopyMetadataTo(c);
                ApplyParsed(c, parsed, norm, NowMs());
                c.ClashProxyProviders = ProxyProviderValidator.NormalizeProxyProviders(c.ClashProxyProviders);
                c.ConfigHash = ModelFingerprints.ConfigFingerprint(c);
                return c;
            }
            if (Eq(_store.ActiveSubId, id) && _runtime.ActiveOrIntended && applyToRuntime) {
                var savedLive = await CA(_runtime.RunLifecycleAsync(async opCt => {
                    var liveMeta = _store.GetSubscriptionMetadata(id) ?? throw new KeyNotFoundException("Subscription not found.");
                    if (expectedConfigHash != null && !Eq(liveMeta.ConfigHash, expectedConfigHash)) throw NewVersionConflict(id);
                    var cand = BuildCandidate(liveMeta);
                    if (!Eq(_store.ActiveSubId, id) || !_runtime.ActiveOrIntended) {
                        if (Eq(_store.ActiveSubId, id) && _activation != null)
                            await CA(_activation.BuildValidatedCandidateConfigAsync(cand, Cfg, validateWithCore: HasCoreBinary, ct: opCt));
                        if (!_store.TryRestoreSubscriptionContent(id, cand, out var p0, out var s0, replaceUserInfo: false))
                            throw new KeyNotFoundException("Subscription not found.");
                        if (p0 != null) await CA(TryAsync(() => _history.SaveAsync(p0, CancellationToken.None)));
                        _hooks.RecordProfileDropDiagnostics?.Invoke(id, dropDiag);
                        MarkSavedPendingStartIfStopped();
                        RaiseStateChanged();
                        s0!.LastDropDiagnostics = dropDiag;
                        return s0;
                    }
                    var act = _activation ?? throw new InvalidOperationException("ProfileActivationService is not configured.");
                    var prepCand = await CA(act.BuildPreparedApplyAsync(
                        cand, Cfg, validateWithCore: HasCoreBinary, isPreCommitCandidate: true, ct: opCt));
                    var (wasSys, reqSeq) = (_runtime.HasSystemProxy, _applyTracker.NextRequestSeq());
                    var jRec = await CA(_transactions.BeginAsync("SaveRawSubscription", id, liveMeta.ConfigHash, cand.ConfigHash,
                        "ApplyingExternal", previousRevision: liveMeta.ConfigHash, targetRevision: cand.ConfigHash,
                        requiresActiveProfile: true, ct: opCt));
                    using var txScope = _recovery.TrackInFlight(jRec.TransactionId);
                    try {
                        ConfigApplyTicket appliedTicket;
                        try {
                            await CA(_runtime.CancelAuxLanesAsync());
                            appliedTicket = await CA(_runtime.ReloadOrRestartCandidateUnlockedAsync(
                                prepCand, opCt, null, closeConns: false, reqSeq: reqSeq, confirmApplied: false));
                        } catch (Exception applyEx) {
                            if (!_runtime.ShuttingDown) {
                                await CA(TryAsync(() => _transactions.UpdatePhaseAsync(jRec.TransactionId, "RollingBack")));
                                await CA(act.CompensateActiveKernelUnlockedAsync(
                                    null, Cfg, wasSys, applyEx, jRec.TransactionId, releaseInFlight: txScope.Dispose));
                            } else await CA(TryAsync(() => _transactions.CompleteAsync(jRec.TransactionId)));
                            throw;
                        }
                        try {
                            if (expectedConfigHash != null && _store.GetSubscriptionMetadata(id) is { } curM
                                && !Eq(curM.ConfigHash, expectedConfigHash)) throw NewVersionConflict(id);
                            if (!_store.TryRestoreSubscriptionContent(id, cand, out var prev, out var saved, replaceUserInfo: false))
                                throw new KeyNotFoundException("Subscription not found.");
                            await CA(TryAsync(() => _transactions.CompleteAsync(jRec.TransactionId)));
                            txScope.Dispose();
                            _recovery.CompleteSupersededForExplicitOperation("SaveRawSubscription", id, jRec.TransactionId,
                                $"Superseded by verified raw save of '{id}'.", Log);
                            await CA(ConfirmAppliedTicketAsync(appliedTicket, true, opCt));
                            if (prev != null) await CA(TryAsync(() => _history.SaveAsync(prev, CancellationToken.None)));
                            _hooks.RecordProfileDropDiagnostics?.Invoke(id, dropDiag);
                            RaiseStateChanged();
                            saved!.LastDropDiagnostics = dropDiag;
                            return saved;
                        } catch (Exception commitEx) {
                            if (!_runtime.ShuttingDown) {
                                await CA(TryAsync(() => _transactions.UpdatePhaseAsync(jRec.TransactionId, "RollingBack")));
                                await CA(act.CompensateActiveKernelUnlockedAsync(
                                    null, Cfg, wasSys, commitEx, jRec.TransactionId, releaseInFlight: txScope.Dispose));
                            } else await CA(TryAsync(() => _transactions.CompleteAsync(jRec.TransactionId)));
                            throw;
                        }
                    } finally { txScope.Dispose(); }
                }, ct));
                EndTxLog(txId, "SaveRawSubscription", OperationResultStatus.Succeeded, sw.ElapsedMilliseconds);
                return savedLive;
            }
            var next = BuildCandidate(meta);
            if (Eq(_store.ActiveSubId, id) && _activation != null)
                await CA(_activation.BuildValidatedCandidateConfigAsync(next, Cfg, validateWithCore: HasCoreBinary, ct: ct));
            if (expectedConfigHash != null && _store.GetSubscriptionMetadata(id) is { } checkMeta
                && !Eq(checkMeta.ConfigHash, expectedConfigHash)) throw NewVersionConflict(id);
            if (!_store.TryRestoreSubscriptionContent(id, next, out var prevStopped, out var savedStopped, replaceUserInfo: false))
                throw new KeyNotFoundException("Subscription not found.");
            if (prevStopped != null) await CA(TryAsync(() => _history.SaveAsync(prevStopped, CancellationToken.None)));
            _hooks.RecordProfileDropDiagnostics?.Invoke(id, dropDiag);
            if (!_runtime.ActiveOrIntended) MarkSavedPendingStartIfStopped();
            RaiseStateChanged();
            EndTxLog(txId, "SaveRawSubscription", OperationResultStatus.Succeeded, sw.ElapsedMilliseconds);
            savedStopped!.LastDropDiagnostics = dropDiag;
            return savedStopped;
        } catch (Exception ex) {
            EndTxLog(txId, "SaveRawSubscription",
                ex is OperationRecoveryException ore ? ore.Status
                    : ex is OperationCanceledException ? OperationResultStatus.Cancelled : OperationResultStatus.FailedWithoutChange,
                sw.ElapsedMilliseconds, ex.Message);
            throw;
        }
    }
    public async Task RollbackSubscriptionAsync(string id, CancellationToken ct = default) {
        var (txId, sw) = (BeginTxLog("RollbackSubscription", id), Stopwatch.StartNew());
        try {
            var prev = _history.Load(id) ?? throw new InvalidOperationException("No previous version is available.");
            var meta = _store.GetSubscriptionMetadata(id) ?? throw new KeyNotFoundException("Subscription not found.");
            if (Eq(_store.ActiveSubId, id)) {
                var cand = prev.Clone(true);
                meta.CopyMetadataTo(cand);
                (cand.Format, cand.Nodes, cand.PolicyGroups) = (prev.Format, prev.Nodes, prev.PolicyGroups);
                (cand.ClashRules, cand.ClashRuleProviders, cand.ClashProxyProviders) =
                    (prev.ClashRules, prev.ClashRuleProviders, prev.ClashProxyProviders);
                (cand.ClashHosts, cand.ClashDns, cand.Raw) = (prev.ClashHosts, prev.ClashDns, prev.Raw);
                if (_activation != null)
                    await CA(_activation.BuildValidatedCandidateConfigAsync(cand, Cfg, validateWithCore: HasCoreBinary, ct: ct));
            }
            if (!_store.TryRestoreSubscriptionContent(id, prev, out var cur, out var saved))
                throw new KeyNotFoundException("Subscription not found.");
            var wasRun = Eq(_store.ActiveSubId, id) && _runtime.ActiveOrIntended;
            await CA(ApplySubMutationOrRollbackAsync(id, saved!.ObjectGeneration, saved.ContentRevision, cur!, wasRun, ct));
            _hooks.RecordProfileDropDiagnostics?.Invoke(id, null);
            EndTxLog(txId, "RollbackSubscription", OperationResultStatus.Succeeded, sw.ElapsedMilliseconds);
        } catch (Exception ex) {
            EndTxLog(txId, "RollbackSubscription",
                ex is OperationRecoveryException ore ? ore.Status
                    : ex is OperationCanceledException ? OperationResultStatus.Cancelled : OperationResultStatus.FailedWithoutChange,
                sw.ElapsedMilliseconds, ex.Message);
            throw;
        }
    }
}
