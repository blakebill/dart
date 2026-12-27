using System.Diagnostics;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Runtime;
using Dart.Core.Storage;
using static Dart.Core.Models.Rt;

namespace Dart.Core.Services;

/// <summary>
/// Host callbacks for <see cref="RuleService"/> (configured by DartController or standalone tests).
/// Invoked outside AppStore._gate and outside CoreLifecycleLane; RestartCoreIfRunningAsync and CommitMutationAsync
/// acquire CoreLifecycleLane internally, while RecoverRunningCoreAfterRollbackAsync uses a bounded recovery timeout.
/// Caller CancellationTokens (linked with per-ruleset refresh CTS) propagate to fetch/apply hooks; apply failures
/// trigger one store rollback and recovery entry before rethrowing (superseded/shutdown cancellations skip rollback).
/// </summary>
public sealed class RuleServiceHooks {
    internal IMutationServiceHost? Host { get; init; }
    public Func<bool> IsActiveOrIntended { get; init; } = static () => false;
    public Func<bool> IsShuttingDown { get; init; } = static () => false;
    public Func<int> GetRunningProxyPort { get; init; } = static () => 0;
    public Func<CancellationToken, Task> RestartCoreIfRunningAsync { get; init; } = static _ => Task.CompletedTask;
    public Func<bool, CancellationToken, Task> CommitMutationAsync { get; init; } = static (_, _) => Task.CompletedTask;
    public Func<Exception, string, Task> RecoverRunningCoreAfterRollbackAsync { get; init; } = static (_, _) => Task.CompletedTask;
    public Action<bool>? TrimIfDeepSleep { get; init; }
    public Func<string, string, int, CancellationToken, Task<List<string>>>? FetchRemoteRuleSetAsync { get; init; }
}

public sealed class RuleService(AppStore store, RuleServiceHooks? hooks = null) : MutationServiceBase(hooks?.Host) {
    private readonly AppStore _store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly RuleServiceHooks _hooks = hooks ?? new();
    private readonly KeyedRefreshCancellationRegistry _crsRefreshes = new();

    private bool ActiveOrIntended => _hooks.IsActiveOrIntended();
    private bool ShuttingDown => _hooks.IsShuttingDown();
    private int RunningProxyPort => _hooks.GetRunningProxyPort();
    private void TrimIfDeepSleep(bool compact) => _hooks.TrimIfDeepSleep?.Invoke(compact);
    private CancellationTokenSource RegisterCrsRefresh(string id, CancellationToken ct) =>
        _crsRefreshes.Register(id, () => ShuttingDown, ct);
    private void UnregisterCrsRefresh(string id, CancellationTokenSource cts) => _crsRefreshes.Unregister(id, cts);
    public void CancelCrsRefreshes(string? id = null) => _crsRefreshes.Cancel(id);

    private async Task ApplyRuntimeMutationOrRollbackAsync(
        bool affectsRuntime, Func<bool> tryRollback, string label, CancellationToken ct) {
        if (!ActiveOrIntended) {
            MarkSavedPendingStartIfStopped();
            RaiseStateChanged();
            return;
        }
        if (!affectsRuntime) { RaiseStateChanged(); return; }
        try { await CA(_hooks.RestartCoreIfRunningAsync(ct)); } catch (OperationSupersededException) { throw; } catch (OperationCanceledException) when (ShuttingDown) { throw; } catch (Exception primaryEx) {
            if (tryRollback()) await CA(_hooks.RecoverRunningCoreAfterRollbackAsync(primaryEx, label));
            else RaiseStateChanged();
            throw;
        }
    }

    public async Task<LocalRuleRecord> SaveLocalRuleAsync(LocalRuleRecord record, CancellationToken ct = default) {
        var prev = HasText(record.Id) ? _store.ListLocalRules().FirstOrDefault(r => Eq(r.Id, record.Id)) : null;
        var saved = _store.SaveLocalRule(record);
        var (epochAfter, revAfter) = (_store.StoreEpoch, _store.LocalRulesRevision);
        await CA(ApplyRuntimeMutationOrRollbackAsync(true, () => {
            if (_store.StoreEpoch != epochAfter || _store.LocalRulesRevision != revAfter) return false;
            Try(() => {
                if (prev != null) _store.SaveLocalRule(prev);
                else _store.RemoveLocalRule(saved.Id);
            });
            return true;
        }, "local rule change", ct));
        return saved;
    }
    public async Task<bool> RemoveLocalRuleAsync(string id, CancellationToken ct = default) {
        if (Blank(id)) return false;
        var prev = _store.ListLocalRules().FirstOrDefault(r => Eq(r.Id, id));
        if (prev == null || !_store.RemoveLocalRule(id)) return false;
        var (epochAfter, revAfter) = (_store.StoreEpoch, _store.LocalRulesRevision);
        await CA(ApplyRuntimeMutationOrRollbackAsync(true, () => {
            if (_store.StoreEpoch != epochAfter || _store.LocalRulesRevision != revAfter) return false;
            Try(() => _store.SaveLocalRule(prev));
            return true;
        }, "local rule removal", ct));
        return true;
    }
    public async Task<string> AddQuickLocalRuleAsync(
        string matchType, string rawValue, string target, CancellationToken ct = default) {
        var isEn = IsEn;
        var commit = _store.ApplyQuickLocalRule(matchType, rawValue, target, isEn);
        if (commit.Plan.Changed) await CA(_hooks.CommitMutationAsync(true, ct));
        return LocalRulesEngine.FormatQuickRuleSummary(
            commit.Plan.MatchType, commit.Plan.NormalizedValue, commit.Plan.Target, isEn);
    }

    public async Task<HydratedCustomRuleSet> AddRemoteRuleSetAsync(
        string? name, string url, string target, CancellationToken ct = default) {
        var fetch = _hooks.FetchRemoteRuleSetAsync ?? SubscriptionService.FetchRemoteRuleSetAsync;
        var rules = await CA(fetch(url, target, RunningProxyPort, ct));
        var host = Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) ? u.Host : "Remote Rule";
        var saved = _store.SaveCustomRuleSet(new() {
            Id = Guid.NewGuid().ToString(), Name = Blank(name) ? host : name.Trim(),
            Url = url.Trim(), Target = target, Enabled = true, Rules = rules, UpdatedAt = NowMs()
        });
        await CA(_hooks.CommitMutationAsync(true, ct));
        return saved;
    }
    public async Task<HydratedCustomRuleSet> SaveRemoteRuleSetAsync(HydratedCustomRuleSet crs, CancellationToken ct = default) {
        var prev = HasText(crs.Id) ? _store.GetCustomRuleSet(crs.Id) : null;
        var srcChanged = prev != null && (!Eq((prev.Url ?? "").Trim(), (crs.Url ?? "").Trim())
            || !Eq(LocalRulesEngine.NormalizeTarget(prev.Target), LocalRulesEngine.NormalizeTarget(crs.Target)));
        var saved = _store.SaveCustomRuleSet(crs);
        var epochAfter = _store.StoreEpoch;
        if (srcChanged) CancelCrsRefreshes(saved.Id);
        await CA(ApplyRuntimeMutationOrRollbackAsync(saved.Enabled || prev?.Enabled == true, () => {
            var cur = _store.ListCustomRuleSets().FirstOrDefault(c => Eq(c.Id, saved.Id));
            if (_store.StoreEpoch != epochAfter || cur == null || cur.ObjectGeneration != saved.ObjectGeneration
                || cur.MetadataRevision != saved.MetadataRevision || cur.ContentRevision != saved.ContentRevision) return false;
            Try(() => {
                if (prev != null) _store.SaveCustomRuleSet(prev);
                else _store.RemoveCustomRuleSet(saved.Id);
            });
            return true;
        }, "remote rule-set save", ct));
        return saved;
    }
    public async Task<bool> RemoveRemoteRuleSetAsync(string id, CancellationToken ct = default) {
        if (Blank(id)) return false;
        var (prev, removed, epochAfter) = (_store.GetCustomRuleSet(id), _store.RemoveCustomRuleSet(id), _store.StoreEpoch);
        CancelCrsRefreshes(id);
        if (!removed) return false;
        await CA(ApplyRuntimeMutationOrRollbackAsync(prev?.Enabled == true, () => {
            if (_store.StoreEpoch != epochAfter || !_store.ListCustomRuleSets().All(c => !Eq(c.Id, id))) return false;
            Try(() => _store.SaveCustomRuleSet(prev!));
            return true;
        }, "remote rule-set removal", ct));
        return true;
    }
    public async Task RefreshRemoteRuleSetAsync(string id, CancellationToken ct = default) =>
        await CA(RefreshRemoteRuleSetCoreAsync(id, applyImmediately: true, trimOnExit: true, ct));

    internal Task<DeferredRefreshMutation> RefreshRemoteRuleSetDeferredAsync(string id, CancellationToken ct = default) =>
        RefreshRemoteRuleSetCoreAsync(id, applyImmediately: false, trimOnExit: false, ct);

    private async Task<DeferredRefreshMutation> RefreshRemoteRuleSetCoreAsync(
        string id, bool applyImmediately, bool trimOnExit, CancellationToken ct) {
        if (Blank(id)) throw new KeyNotFoundException("Rule-set not found.");
        var (txId, sw) = (BeginTxLog("RefreshRemoteRuleSet", id), Stopwatch.StartNew());
        using var linkedCts = RegisterCrsRefresh(id, ct);
        var rct = linkedCts.Token;
        try {
            if (!_store.TryBeginCustomRuleSetRefresh(id, NowMs(), out var ticket))
                throw new KeyNotFoundException("Rule-set not found.");
            var fetch = _hooks.FetchRemoteRuleSetAsync ?? SubscriptionService.FetchRemoteRuleSetAsync;
            List<string> rules;
            try { rules = await CA(fetch(ticket.Url, ticket.Target, RunningProxyPort, rct)); } catch (OperationCanceledException) when (rct.IsCancellationRequested) { throw; } catch (Exception err) {
                _store.TryCommitCustomRuleSetRefresh(in ticket, null, err.Message, 0, out _, out _, out _);
                throw;
            }
            if (!_store.TryCommitCustomRuleSetRefresh(in ticket, rules, null, NowMs(),
                out var status, out var prev, out var saved)) {
                throw status switch {
                    RefreshCommitStatus.Deleted or RefreshCommitStatus.Replaced =>
                        new KeyNotFoundException("Rule-set was deleted or replaced during update."),
                    RefreshCommitStatus.SourceChanged or RefreshCommitStatus.ContentSuperseded =>
                        new OperationSupersededException("remote-ruleset-refresh", rct),
                    _ => new InvalidOperationException($"Rule-set refresh commit failed ({status}).")
                };
            }
            var expectedGen = saved!.ObjectGeneration;
            var expectedRev = saved.ContentRevision;
            var rollback = prev!;
            var mutation = new DeferredRefreshMutation(
                saved.Enabled,
                () => _store.TryRollbackCustomRuleSetContent(id, expectedGen, expectedRev, rollback, out _));
            if (applyImmediately) {
                await CA(ApplyRuntimeMutationOrRollbackAsync(mutation.AffectsRuntime, mutation.TryRollback,
                    "remote rule-set update", rct));
            }
            EndTxLog(txId, "RefreshRemoteRuleSet", OperationResultStatus.Succeeded, sw.ElapsedMilliseconds);
            return mutation;
        } catch (OperationSupersededException ex) {
            EndTxLog(txId, "RefreshRemoteRuleSet", OperationResultStatus.Superseded, sw.ElapsedMilliseconds, ex.Message);
            throw;
        } catch (OperationCanceledException ex) {
            EndTxLog(txId, "RefreshRemoteRuleSet", OperationResultStatus.Cancelled, sw.ElapsedMilliseconds, ex.Message);
            throw;
        } catch (Exception ex) {
            EndTxLog(txId, "RefreshRemoteRuleSet",
                ex is OperationRecoveryException ore ? ore.Status : OperationResultStatus.FailedWithoutChange,
                sw.ElapsedMilliseconds, ex.Message);
            throw;
        } finally {
            UnregisterCrsRefresh(id, linkedCts);
            if (trimOnExit) TrimIfDeepSleep(true);
        }
    }
}
