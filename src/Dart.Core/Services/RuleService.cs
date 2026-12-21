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

public sealed class RuleService(AppStore store, RuleServiceHooks? hooks = null) {
    private readonly AppStore _store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly RuleServiceHooks _hooks = hooks ?? new();
    private readonly KeyedRefreshCancellationRegistry _crsRefreshes = new();

    private bool IsEn => _hooks.Host?.IsEnglish ?? true;
    private bool ActiveOrIntended => _hooks.IsActiveOrIntended();
    private bool ShuttingDown => _hooks.IsShuttingDown();
    private int RunningProxyPort => _hooks.GetRunningProxyPort();
    private void MarkSavedPendingStartIfStopped() => _hooks.Host?.MarkSavedPendingStartIfStopped();
    private void RaiseStateChanged() => _hooks.Host?.RaiseStateChanged();
    private void TrimIfDeepSleep(bool compact) => _hooks.TrimIfDeepSleep?.Invoke(compact);
    private long BeginTxLog(string op, string? resourceId = null) => _hooks.Host?.BeginTxLog(op, resourceId) ?? 0;
    private void EndTxLog(long txId, string op, OperationResultStatus status, long elapsedMs, string? detail = null) =>
        _hooks.Host?.EndTxLog(txId, op, status, elapsedMs, detail);

    private CancellationTokenSource RegisterCrsRefresh(string id, CancellationToken ct) =>
        _crsRefreshes.Register(id, () => ShuttingDown, ct);
    private void UnregisterCrsRefresh(string id, CancellationTokenSource cts) => _crsRefreshes.Unregister(id, cts);
    public void CancelCrsRefreshes(string? id = null) => _crsRefreshes.Cancel(id);

    public async Task<LocalRuleRecord> SaveLocalRuleAsync(LocalRuleRecord record, CancellationToken ct = default) {
        var prev = HasText(record.Id) ? _store.ListLocalRules().FirstOrDefault(r => Eq(r.Id, record.Id)) : null;
        var saved = _store.SaveLocalRule(record);
        var (epochAfter, revAfter) = (_store.StoreEpoch, _store.LocalRulesRevision);
        if (!ActiveOrIntended) { MarkSavedPendingStartIfStopped(); RaiseStateChanged(); return saved; }
        try { await CA(_hooks.RestartCoreIfRunningAsync(ct)); return saved; }
        catch (OperationSupersededException) { throw; }
        catch (OperationCanceledException) when (ShuttingDown) { throw; }
        catch (Exception primaryEx) {
            if (_store.StoreEpoch == epochAfter && _store.LocalRulesRevision == revAfter) {
                Try(() => { if (prev != null) _store.SaveLocalRule(prev); else _store.RemoveLocalRule(saved.Id); });
                await CA(_hooks.RecoverRunningCoreAfterRollbackAsync(primaryEx, "local rule change"));
            } else RaiseStateChanged();
            throw;
        }
    }
    public async Task<bool> RemoveLocalRuleAsync(string id, CancellationToken ct = default) {
        if (Blank(id)) return false;
        var prev = _store.ListLocalRules().FirstOrDefault(r => Eq(r.Id, id));
        if (prev == null || !_store.RemoveLocalRule(id)) return false;
        var (epochAfter, revAfter) = (_store.StoreEpoch, _store.LocalRulesRevision);
        if (!ActiveOrIntended) { MarkSavedPendingStartIfStopped(); RaiseStateChanged(); return true; }
        try { await CA(_hooks.RestartCoreIfRunningAsync(ct)); return true; }
        catch (OperationSupersededException) { throw; }
        catch (OperationCanceledException) when (ShuttingDown) { throw; }
        catch (Exception primaryEx) {
            if (_store.StoreEpoch == epochAfter && _store.LocalRulesRevision == revAfter) {
                Try(() => _store.SaveLocalRule(prev));
                await CA(_hooks.RecoverRunningCoreAfterRollbackAsync(primaryEx, "local rule removal"));
            } else RaiseStateChanged();
            throw;
        }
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
        var affectsRuntime = saved.Enabled || prev?.Enabled == true;
        if (!ActiveOrIntended) { MarkSavedPendingStartIfStopped(); RaiseStateChanged(); return saved; }
        if (!affectsRuntime) { RaiseStateChanged(); return saved; }
        try { await CA(_hooks.RestartCoreIfRunningAsync(ct)); return saved; }
        catch (OperationSupersededException) { throw; }
        catch (OperationCanceledException) when (ShuttingDown) { throw; }
        catch (Exception primaryEx) {
            var cur = _store.ListCustomRuleSets().FirstOrDefault(c => Eq(c.Id, saved.Id));
            if (_store.StoreEpoch == epochAfter && cur != null && cur.ObjectGeneration == saved.ObjectGeneration
                && cur.MetadataRevision == saved.MetadataRevision && cur.ContentRevision == saved.ContentRevision) {
                Try(() => { if (prev != null) _store.SaveCustomRuleSet(prev); else _store.RemoveCustomRuleSet(saved.Id); });
                await CA(_hooks.RecoverRunningCoreAfterRollbackAsync(primaryEx, "remote rule-set save"));
            } else RaiseStateChanged();
            throw;
        }
    }
    public async Task<bool> RemoveRemoteRuleSetAsync(string id, CancellationToken ct = default) {
        if (Blank(id)) return false;
        var prev = _store.GetCustomRuleSet(id);
        var removed = _store.RemoveCustomRuleSet(id);
        var epochAfter = _store.StoreEpoch;
        CancelCrsRefreshes(id);
        if (!removed) return false;
        if (!ActiveOrIntended) { MarkSavedPendingStartIfStopped(); RaiseStateChanged(); return true; }
        if (prev?.Enabled != true) { RaiseStateChanged(); return true; }
        try { await CA(_hooks.RestartCoreIfRunningAsync(ct)); return true; }
        catch (OperationSupersededException) { throw; }
        catch (OperationCanceledException) when (ShuttingDown) { throw; }
        catch (Exception primaryEx) {
            if (_store.StoreEpoch == epochAfter && _store.ListCustomRuleSets().All(c => !Eq(c.Id, id))) {
                Try(() => _store.SaveCustomRuleSet(prev));
                await CA(_hooks.RecoverRunningCoreAfterRollbackAsync(primaryEx, "remote rule-set removal"));
            } else RaiseStateChanged();
            throw;
        }
    }
    public async Task RefreshRemoteRuleSetAsync(string id, CancellationToken ct = default) {
        if (Blank(id)) throw new KeyNotFoundException("Rule-set not found.");
        var txId = BeginTxLog("RefreshRemoteRuleSet", id); var sw = Stopwatch.StartNew();
        using var linkedCts = RegisterCrsRefresh(id, ct);
        var rct = linkedCts.Token;
        try {
            if (!_store.TryBeginCustomRuleSetRefresh(id, NowMs(), out var ticket))
                throw new KeyNotFoundException("Rule-set not found.");
            var fetch = _hooks.FetchRemoteRuleSetAsync ?? SubscriptionService.FetchRemoteRuleSetAsync;
            List<string> rules;
            try {
                rules = await CA(fetch(ticket.Url, ticket.Target, RunningProxyPort, rct));
            } catch (OperationCanceledException) when (rct.IsCancellationRequested) {
                throw;
            } catch (Exception err) {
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
            try {
                if (!ActiveOrIntended) { MarkSavedPendingStartIfStopped(); RaiseStateChanged(); }
                else if (!saved!.Enabled) RaiseStateChanged();
                else {
                    try { await CA(_hooks.RestartCoreIfRunningAsync(rct)); }
                    catch (OperationSupersededException) { throw; }
                    catch (OperationCanceledException) when (ShuttingDown) { throw; }
                    catch (Exception primaryEx) {
                        var rolled = _store.TryRollbackCustomRuleSetContent(
                            id, saved.ObjectGeneration, saved.ContentRevision, prev!, out _);
                        if (rolled) await CA(_hooks.RecoverRunningCoreAfterRollbackAsync(primaryEx, "remote rule-set update"));
                        else RaiseStateChanged();
                        throw;
                    }
                }
            } finally { TrimIfDeepSleep(true); }
            EndTxLog(txId, "RefreshRemoteRuleSet", OperationResultStatus.Succeeded, sw.ElapsedMilliseconds);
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
        } finally { UnregisterCrsRefresh(id, linkedCts); }
    }
}
