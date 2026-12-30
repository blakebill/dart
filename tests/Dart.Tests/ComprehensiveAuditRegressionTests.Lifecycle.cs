using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dart.Core.Converter;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Runtime;
using Dart.Core.Serialization;
using Dart.Core.Storage;
using Dart.Core.SystemIntegration;
using Xunit;

namespace Dart.Tests;

public sealed partial class ComprehensiveAuditRegressionTests
{
    [Fact]
    public async Task DesiredSnapshotCache_StoreStateStampKey_InvalidatesImmediatelyOnEveryAppStoreMutationPath()
    {
        var dir = Path.Combine(_tempDir, "desired-cache-exhaustive");
        var noBin = Path.Combine(_tempDir, "desired-cache-no-bin");
        Directory.CreateDirectory(noBin);
        using var ctrl = new DartController(dir, bundledBinDirectory: noBin, proxyBackend: new Wave2NoopProxyBackend());
        ctrl.Store.UpdateSettings(s => { s.Language = "en"; s.EnableTun = false; s.AutoSetSystemProxy = false; });

        var sub1 = ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "cache-sub-1",
            Name = "Cache Sub 1",
            Url = "https://sub1.example/clash.yaml",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "S1-Node-A", Type = "socks5", Server = "127.0.0.1", Port = 3001 }],
            Raw = "proxies:\n  - { name: S1-Node-A, type: socks5, server: 127.0.0.1, port: 3001 }\n"
        }, makeActiveIfNone: true);
        var sub2 = ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "cache-sub-2",
            Name = "Cache Sub 2",
            Url = "https://sub2.example/clash.yaml",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "S2-Node-A", Type = "socks5", Server = "127.0.0.1", Port = 3002 }],
            Raw = "proxies:\n  - { name: S2-Node-A, type: socks5, server: 127.0.0.1, port: 3002 }\n"
        }, makeActiveIfNone: false);

        // Cache hit identity on unchanged store + isolation from returned CoreRuntimeStatus.NodeOverride mutation
        ctrl.Store.SetNodeOverride(new ManagedNodeOverride { ProfileId = sub1.Id, Group = AppConstants.SmartGroup, Name = "S1-Node-A" });
        var hit1 = ctrl.CaptureCurrentDesiredSnapshot();
        var hit2 = ctrl.CaptureCurrentDesiredSnapshot();
        var uncached0 = ctrl.CaptureCurrentDesiredSnapshotUncached();
        Assert.Same(hit1, hit2);
        Assert.Equal(uncached0.Fingerprint, hit1.Fingerprint);
        var rtStatus = ctrl.CaptureRuntimeStatusSnapshotSync();
        Assert.NotNull(rtStatus.NodeOverride);
        rtStatus.NodeOverride!.Name = "TAMPERED";
        Assert.Equal("S1-Node-A", ctrl.CaptureCurrentDesiredSnapshot().NodeOverride!.Name);

        void AssertInvalidates(string label, Action mutate, bool expectFingerprintAdvance = true)
        {
            var beforeSnap = ctrl.CaptureCurrentDesiredSnapshot();
            var beforeStamp = ctrl.Store.GetStateVersionStamp();
            var beforeVer = ctrl.DesiredConfigVersion;
            Assert.Same(beforeSnap, ctrl.CaptureCurrentDesiredSnapshot());

            mutate();

            var afterStamp = ctrl.Store.GetStateVersionStamp();
            var afterSnap = ctrl.CaptureCurrentDesiredSnapshot();
            var afterUncached = ctrl.CaptureCurrentDesiredSnapshotUncached();
            var afterVer = ctrl.DesiredConfigVersion;

            Assert.True(afterStamp != beforeStamp, $"{label}: StoreStateStamp did not advance");
            Assert.False(ReferenceEquals(beforeSnap, afterSnap), $"{label}: cached ConfigInputSnapshot was not invalidated");
            Assert.Equal(afterUncached.Fingerprint, afterSnap.Fingerprint);
            Assert.Same(afterSnap, ctrl.CaptureCurrentDesiredSnapshot());
            if (expectFingerprintAdvance)
            {
                Assert.NotEqual(beforeSnap.Fingerprint, afterSnap.Fingerprint);
                Assert.Equal(beforeVer + 1, afterVer);
            }
        }

        // 1. UpdateSettings (settings mutation)
        AssertInvalidates("UpdateSettings(MixedPort)", () => ctrl.Store.UpdateSettings(s => s.MixedPort = 7895));
        AssertInvalidates("UpdateSettings(DnsRemote)", () => ctrl.Store.UpdateSettings(s => s.DnsRemote = "1.1.1.1"));

        // 2. ActiveSubId setter & CommitProfileActivation
        AssertInvalidates("ActiveSubId setter", () => ctrl.Store.ActiveSubId = sub2.Id);
        AssertInvalidates("CommitProfileActivation", () => ctrl.Store.CommitProfileActivation(sub1.Id));

        // 3. SaveSubscription (content change on active sub)
        AssertInvalidates("SaveSubscription", () => ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = sub1.Id,
            Name = "Cache Sub 1 Updated",
            Url = sub1.Url,
            Format = "clash",
            Nodes = [new ProxyNode { Name = "S1-Node-B", Type = "socks5", Server = "127.0.0.1", Port = 3011 }],
            Raw = "proxies:\n  - { name: S1-Node-B, type: socks5, server: 127.0.0.1, port: 3011 }\n"
        }));

        // 4. SetSubscriptionFallbackNodes
        AssertInvalidates("SetSubscriptionFallbackNodes", () =>
            ctrl.Store.SetSubscriptionFallbackNodes(sub1.Id, [new FallbackNodeEntry { Name = "S1-Node-B", Fingerprint = "fp-b" }]));

        // 5. TryCommitSubscriptionRefresh (ticket overload)
        Assert.True(ctrl.Store.TryBeginSubscriptionRefresh(sub1.Id, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out var subTicket));
        const string refYaml1 = "proxies:\n  - { name: S1-Refresh-1, type: socks5, server: 127.0.0.1, port: 3012 }\n";
        var parsedRef1 = SubscriptionService.ParseContent(refYaml1);
        HydratedSubscription? prevSub = null;
        HydratedSubscription? savedSub = null;
        AssertInvalidates("TryCommitSubscriptionRefresh(ticket)", () =>
            Assert.True(ctrl.Store.TryCommitSubscriptionRefresh(
                in subTicket, parsedRef1, refYaml1, null, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                out _, out prevSub, out savedSub)));

        // 6. TryRestoreSubscriptionContent
        var restoreCand = prevSub!.Clone(true);
        restoreCand.Nodes = [new ProxyNode { Name = "S1-Restored", Type = "socks5", Server = "127.0.0.1", Port = 3014 }];
        restoreCand.Raw = "proxies:\n  - { name: S1-Restored, type: socks5, server: 127.0.0.1, port: 3014 }\n";
        AssertInvalidates("TryRestoreSubscriptionContent", () =>
            Assert.True(ctrl.Store.TryRestoreSubscriptionContent(sub1.Id, restoreCand, out prevSub, out savedSub)));

        // 8. TryRollbackSubscriptionContent
        AssertInvalidates("TryRollbackSubscriptionContent", () =>
            Assert.True(ctrl.Store.TryRollbackSubscriptionContent(
                sub1.Id, savedSub!.ObjectGeneration, savedSub.ContentRevision, prevSub!, out _)));

        // 9. RemoveSubscription (removing active sub1 switches ActiveSub to sub2)
        AssertInvalidates("RemoveSubscription", () => Assert.True(ctrl.Store.RemoveSubscription(sub1.Id)));
        Assert.Equal(sub2.Id, ctrl.CaptureCurrentDesiredSnapshot().EffectiveProfileId);

        // 10. SaveCustomNode, toggle Enabled (SetCustomNodeEnabled), SaveCustomNodesBatch, RemoveCustomNode
        AssertInvalidates("SaveCustomNode(add)", () => ctrl.Store.SaveCustomNode(new CustomNodeRecord
        {
            Id = "cache-cn-1",
            Enabled = true,
            Node = new ProxyNode { Name = "Cache-CN-1", Type = "socks5", Server = "127.0.0.1", Port = 3021 }
        }));
        AssertInvalidates("SetCustomNodeEnabled(false)", () =>
        {
            var cn = ctrl.Store.GetCustomNode("cache-cn-1")!;
            cn.Enabled = false;
            ctrl.Store.SaveCustomNode(cn);
        });
        AssertInvalidates("SaveCustomNodesBatch", () => ctrl.Store.SaveCustomNodesBatch(
            [new ProxyNode { Name = "Cache-CN-Batch", Type = "socks5", Server = "127.0.0.1", Port = 3022 }]));
        AssertInvalidates("RemoveCustomNode", () => Assert.True(ctrl.Store.RemoveCustomNode("cache-cn-1")));

        // 11. SaveLocalRule, ApplyQuickLocalRule, RemoveLocalRule
        AssertInvalidates("SaveLocalRule", () => ctrl.Store.SaveLocalRule(new LocalRuleRecord
        {
            Id = "cache-lr-1",
            Name = "Cache Local Rule",
            Mode = "structured",
            MatchType = "domain_suffix",
            Target = "direct",
            Values = ["cache-lr.example"],
            Enabled = true
        }));
        AssertInvalidates("ApplyQuickLocalRule", () =>
            Assert.True(ctrl.Store.ApplyQuickLocalRule("domain_suffix", "quick-cache.example", "reject").Plan.Changed));
        AssertInvalidates("RemoveLocalRule", () => Assert.True(ctrl.Store.RemoveLocalRule("cache-lr-1")));

        // 12. SaveCustomRuleSet, TryCommitCustomRuleSetRefresh, TryRollback, Remove
        AssertInvalidates("SaveCustomRuleSet", () => ctrl.Store.SaveCustomRuleSet(new HydratedCustomRuleSet
        {
            Id = "cache-crs-1",
            Name = "Cache CRS",
            Url = "https://rules.example/cache.list",
            Target = "direct",
            Enabled = true,
            Rules = ["DOMAIN-SUFFIX,crs-a.example,DIRECT"]
        }));
        Assert.True(ctrl.Store.TryBeginCustomRuleSetRefresh("cache-crs-1", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out var crsTicket));
        HydratedCustomRuleSet? prevCrs = null;
        HydratedCustomRuleSet? savedCrs = null;
        AssertInvalidates("TryCommitCustomRuleSetRefresh(ticket)", () =>
            Assert.True(ctrl.Store.TryCommitCustomRuleSetRefresh(
                in crsTicket, ["DOMAIN-SUFFIX,crs-b.example,REJECT"], null, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                out _, out prevCrs, out savedCrs)));
        var crsLatest = ctrl.Store.GetCustomRuleSet("cache-crs-1")!;
        AssertInvalidates("TryRollbackCustomRuleSetContent", () =>
            Assert.True(ctrl.Store.TryRollbackCustomRuleSetContent(
                "cache-crs-1", crsLatest.ObjectGeneration, crsLatest.ContentRevision, prevCrs!, out _)));
        AssertInvalidates("RemoveCustomRuleSet", () => Assert.True(ctrl.Store.RemoveCustomRuleSet("cache-crs-1")));

        // 13. SelectedNode setter, CommitRoutingSelection, SetNodeOverride (set + clear)
        AssertInvalidates("SelectedNode setter", () => ctrl.Store.SelectedNode = AppConstants.FallbackGroup);
        AssertInvalidates("CommitRoutingSelection", () => ctrl.Store.CommitRoutingSelection(
            AppConstants.SmartGroup,
            new ManagedNodeOverride { ProfileId = sub2.Id, Group = AppConstants.SmartGroup, Name = "S2-Node-A" },
            updateOverride: true));
        AssertInvalidates("SetNodeOverride(clear)", () => ctrl.Store.SetNodeOverride(null));

        // 14. ReplaceSnapshot (advances StoreEpoch + StoreMutationVersion + CustomNodesVersion)
        var exported = ctrl.Store.ExportSnapshot();
        exported.Settings.MixedPort = 7912;
        var epochBefore = ctrl.Store.StoreEpoch;
        AssertInvalidates("ReplaceSnapshot", () => ctrl.Store.ReplaceSnapshot(exported));
        Assert.Equal(epochBefore + 1, ctrl.Store.StoreEpoch);

        // 15. Controller async mutation path also invalidates cache cleanly
        var snapBeforeAsync = ctrl.CaptureCurrentDesiredSnapshot();
        await ctrl.SetClashModeAsync("global");
        var snapAfterAsync = ctrl.CaptureCurrentDesiredSnapshot();
        Assert.False(ReferenceEquals(snapBeforeAsync, snapAfterAsync));
        Assert.Equal("global", snapAfterAsync.SettingsSnapshot.ClashMode);
        Assert.Equal(ctrl.CaptureCurrentDesiredSnapshotUncached().Fingerprint, snapAfterAsync.Fingerprint);
    }

    [Fact]
    public async Task ServiceHooks_Contract_SingleLifecycleEntryGate_SinglePersistenceCommit_And_NonDuplicatedCompensation()
    {
        var dir = Path.Combine(_tempDir, "hooks-contract");
        var noBin = Path.Combine(_tempDir, "hooks-contract-no-bin");
        Directory.CreateDirectory(noBin);
        using var ctrl = new DartController(dir, bundledBinDirectory: noBin, proxyBackend: new Wave2NoopProxyBackend());
        ctrl.Store.UpdateSettings(s =>
        {
            s.Language = "en";
            s.EnableTun = false;
            s.AutoSetSystemProxy = false;
            s.UseBuiltinRules = false;
            s.BlockQuic = false;
        });

        var subA = ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "hc-sub-a",
            Name = "HC Sub A",
            Url = "https://hc-a.example/sub",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "HC-A-1", Type = "socks5", Server = "127.0.0.1", Port = 4001 }],
            Raw = "proxies:\n  - { name: HC-A-1, type: socks5, server: 127.0.0.1, port: 4001 }\n"
        }, makeActiveIfNone: true);
        var subB = ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "hc-sub-b",
            Name = "HC Sub B",
            Url = "https://hc-b.example/sub",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "HC-B-1", Type = "socks5", Server = "127.0.0.1", Port = 4002 }],
            Raw = "proxies:\n  - { name: HC-B-1, type: socks5, server: 127.0.0.1, port: 4002 }\n"
        }, makeActiveIfNone: false);
        // Complete one-time lazy DNS schema backfill before asserting single-commit mutation deltas
        _ = ctrl.Store.GetSubscription(subA.Id);
        _ = ctrl.Store.GetSubscription(subB.Id);

        var stateChangedCount = 0;
        var txLogs = new List<string>();
        ctrl.StateChanged += () => Interlocked.Increment(ref stateChangedCount);
        ctrl.LogAdded += entry => { lock (txLogs) txLogs.Add(entry.Line); };

        // --- Contract 2: Single AppStore persistence commit per single-entity business mutation (stopped) ---
        async Task AssertSingleCommitAsync(string label, Func<Task> op)
        {
            var mv0 = ctrl.Store.StoreMutationVersion;
            await op();
            Assert.True(ctrl.Store.StoreMutationVersion == mv0 + 1,
                $"{label}: expected exactly 1 AppStore commit, saw {ctrl.Store.StoreMutationVersion - mv0}");
        }

        await AssertSingleCommitAsync("SaveLocalRuleAsync", () => ctrl.SaveLocalRuleAsync(new LocalRuleRecord
        {
            Id = "hc-lr-1",
            Name = "HC Rule",
            Mode = "structured",
            MatchType = "domain_suffix",
            Target = "direct",
            Values = ["hc-rule.example"],
            Enabled = true
        }));
        await AssertSingleCommitAsync("AddQuickLocalRuleAsync", () =>
            ctrl.AddQuickLocalRuleAsync("domain_suffix", "hc-quick.example", "reject"));
        await AssertSingleCommitAsync("RemoveLocalRuleAsync", () => ctrl.RemoveLocalRuleAsync("hc-lr-1"));
        await AssertSingleCommitAsync("SaveCustomNodeAsync", () => ctrl.SaveCustomNodeAsync(new CustomNodeRecord
        {
            Id = "hc-cn-1",
            Enabled = true,
            Node = new ProxyNode { Name = "HC-CN-1", Type = "socks5", Server = "127.0.0.1", Port = 4010 }
        }));
        await AssertSingleCommitAsync("RemoveCustomNodeAsync", () => ctrl.RemoveCustomNodeAsync("hc-cn-1"));
        await AssertSingleCommitAsync("SaveRemoteRuleSetAsync", () => ctrl.SaveRemoteRuleSetAsync(new HydratedCustomRuleSet
        {
            Id = "hc-crs-1",
            Name = "HC CRS",
            Url = "https://hc.example/rules.list",
            Target = "direct",
            Enabled = true,
            Rules = ["DOMAIN-SUFFIX,hc-crs.example,DIRECT"]
        }));
        await AssertSingleCommitAsync("RemoveRemoteRuleSetAsync", () => ctrl.RemoveRemoteRuleSetAsync("hc-crs-1"));
        await AssertSingleCommitAsync("SetSmartModeAsync", () => ctrl.SetSmartModeAsync("latency"));
        await AssertSingleCommitAsync("SetLogLevelAsync", () => ctrl.SetLogLevelAsync("debug"));
        await AssertSingleCommitAsync("UpdateSubscriptionMetadataAsync", () =>
            ctrl.UpdateSubscriptionMetadataAsync(subA.Id, "HC Sub A Renamed", subA.Url, 120, false));
        await AssertSingleCommitAsync("ActivateSubscriptionAsync(stopped)", () => ctrl.ActivateSubscriptionAsync(subB.Id));
        await AssertSingleCommitAsync("ActivateSubscriptionAsync(back to A)", () => ctrl.ActivateSubscriptionAsync(subA.Id));

        Assert.Equal(RuntimeConsistencyState.SavedPendingStart, ctrl.ConfigApplyState);
        Assert.True(Volatile.Read(ref stateChangedCount) >= 10);
        lock (txLogs)
        {
            Assert.Contains(txLogs, static l => l.Contains("UpdateSubscriptionMetadata", StringComparison.Ordinal));
            Assert.Contains(txLogs, static l => l.Contains("ActivateProfile", StringComparison.Ordinal));
        }

        // --- Contract 1: Single core lifecycle scheduling entry gate (Operations / CoreLifecycleLane) across Start/Restart/Stop ---
        var startInLane = false;
        var stopInLane = false;
        var reloadInLane = false;
        ctrl.Runtime.StartCoreTestHook = (_, _) =>
        {
            startInLane = ctrl.Runtime.IsInLifecycleLane;
            ctrl.Runtime.ForceCoreRunningForTest = true;
            return Task.CompletedTask;
        };
        ctrl.Runtime.StopCoreTestHook = () =>
        {
            stopInLane = ctrl.Runtime.IsInLifecycleLane;
            ctrl.Runtime.ForceCoreRunningForTest = false;
            return Task.CompletedTask;
        };
        ctrl.HotReloadTestHook = (_, _, _, _) =>
        {
            reloadInLane = ctrl.Runtime.IsInLifecycleLane;
            return Task.FromResult(true);
        };

        var entry0 = ctrl.Runtime.LifecycleEntryCount;
        await ctrl.StartCoreAsync();
        Assert.True(startInLane);
        Assert.Equal(entry0 + 1, ctrl.Runtime.LifecycleEntryCount);
        Assert.Equal(1, ctrl.Runtime.StartCallCount);
        Assert.Equal(0, ctrl.Runtime.ReentrancyViolationCount);

        await ctrl.RestartCoreIfRunningAsync();
        Assert.True(reloadInLane);
        Assert.Equal(entry0 + 2, ctrl.Runtime.LifecycleEntryCount);
        Assert.Equal(1, ctrl.Runtime.HotReloadCallCount);
        Assert.Equal(0, ctrl.Runtime.ReentrancyViolationCount);

        await ctrl.StopCoreAsync();
        Assert.True(stopInLane);
        Assert.Equal(entry0 + 3, ctrl.Runtime.LifecycleEntryCount);
        Assert.Equal(1, ctrl.Runtime.StopCallCount);
        Assert.Equal(0, ctrl.Runtime.ReentrancyViolationCount);

        // --- Contract 3: Non-duplicated failure compensation (single rollback/recovery entry on failed mutation) ---
        await ctrl.StartCoreAsync();
        ctrl.Runtime.StartCoreTestHook = null;
        ctrl.Runtime.StopCoreTestHook = null;

        // 3a. Failed SaveLocalRuleAsync: exactly 1 save + 1 rollback commit, exactly 1 recovery reload (not 2)
        var reloadedYamls = new List<string>();
        ctrl.HotReloadTestHook = (_, _, built, _) =>
        {
            lock (reloadedYamls) reloadedYamls.Add(built.Yaml);
            return Task.FromResult(!built.Yaml.Contains("fail-single-comp.example", StringComparison.Ordinal));
        };
        var mvBeforeRuleFail = ctrl.Store.StoreMutationVersion;
        var entryBeforeRuleFail = ctrl.Runtime.LifecycleEntryCount;
        await Assert.ThrowsAnyAsync<Exception>(() => ctrl.SaveLocalRuleAsync(new LocalRuleRecord
        {
            Id = "hc-fail-lr",
            Name = "Fail Once",
            Mode = "structured",
            MatchType = "domain_suffix",
            Target = "reject",
            Values = ["fail-single-comp.example"],
            Enabled = true
        }));
        Assert.Equal(mvBeforeRuleFail + 2, ctrl.Store.StoreMutationVersion); // 1 save + 1 rollback
        Assert.Equal(entryBeforeRuleFail + 2, ctrl.Runtime.LifecycleEntryCount); // 1 apply + 1 recovery
        Assert.Equal(0, ctrl.Runtime.ReentrancyViolationCount);
        lock (reloadedYamls) Assert.Equal(2, reloadedYamls.Count); // 1 failed apply + 1 single rollback reload
        Assert.Equal(RuntimeConsistencyState.RolledBack, ctrl.ConfigApplyState);

        // 3b. Failed ActivateSubscriptionAsync: 0 store commits, single in-lane compensation reload, 0 reentrancy
        var reloadedProfiles = new List<string>();
        ctrl.HotReloadTestHook = (prof, _, _, _) =>
        {
            lock (reloadedProfiles) reloadedProfiles.Add(prof.Id);
            return Task.FromResult(prof.Id != subB.Id);
        };
        var mvBeforeActFail = ctrl.Store.StoreMutationVersion;
        var entryBeforeActFail = ctrl.Runtime.LifecycleEntryCount;
        await Assert.ThrowsAnyAsync<Exception>(() => ctrl.ActivateSubscriptionAsync(subB.Id));
        Assert.Equal(mvBeforeActFail, ctrl.Store.StoreMutationVersion); // pre-commit failure -> 0 store commits
        Assert.Equal(entryBeforeActFail + 1, ctrl.Runtime.LifecycleEntryCount); // single CoreLifecycleLane entry!
        Assert.Equal(0, ctrl.Runtime.ReentrancyViolationCount);
        lock (reloadedProfiles) Assert.Equal([subB.Id, subA.Id], reloadedProfiles); // 1 failed apply + 1 compensation
        Assert.Equal(subA.Id, ctrl.Store.ActiveSubId);
        Assert.Equal(RuntimeConsistencyState.RolledBack, ctrl.ConfigApplyState);
        Assert.Empty(ctrl.Transactions.ListPending());

        // 3c. Failed SaveRawSubscriptionContentAsync: 0 store commits, single in-lane compensation reload
        reloadedYamls.Clear();
        ctrl.HotReloadTestHook = (_, _, built, _) =>
        {
            lock (reloadedYamls) reloadedYamls.Add(built.Yaml);
            return Task.FromResult(!built.Yaml.Contains("Raw-Fail-Node", StringComparison.Ordinal));
        };
        var mvBeforeRawFail = ctrl.Store.StoreMutationVersion;
        var entryBeforeRawFail = ctrl.Runtime.LifecycleEntryCount;
        const string badRaw = "proxies:\n  - { name: Raw-Fail-Node, type: socks5, server: 127.0.0.1, port: 4099 }\n";
        await Assert.ThrowsAnyAsync<Exception>(() => ctrl.SaveRawSubscriptionContentAsync(subA.Id, badRaw));
        Assert.Equal(mvBeforeRawFail, ctrl.Store.StoreMutationVersion);
        Assert.Equal(entryBeforeRawFail + 1, ctrl.Runtime.LifecycleEntryCount);
        Assert.Equal(0, ctrl.Runtime.ReentrancyViolationCount);
        lock (reloadedYamls) Assert.Equal(2, reloadedYamls.Count); // 1 failed apply + 1 compensation
        Assert.Equal(RuntimeConsistencyState.RolledBack, ctrl.ConfigApplyState);
        Assert.Empty(ctrl.Transactions.ListPending());

        ctrl.Runtime.ForceCoreRunningForTest = false;
    }

    private static byte[] CreateSyntheticPeBytes(byte versionTag)
    {
        var bytes = new byte[600 * 1024];
        bytes[0] = (byte)'M';
        bytes[1] = (byte)'Z';
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(0x3C, 4), 128);
        "PE\0\0"u8.CopyTo(bytes.AsSpan(128, 4));
        bytes[200] = versionTag;
        return bytes;
    }

    [Fact]
    public async Task UpdateGeoDataAndCore_CommitOrRestartFailureWithFailedRollback_PreservesRecoveryRequiredJournal()
    {
        // --- Part 1: UpdateGeoDataSafelyAsync commit failure after StopForCommitAsync + failed rollback restart ---
        {
            var dir = Path.Combine(_tempDir, "p1-geodata-commit-fail");
            var emptyBin = Path.Combine(dir, "no-bin");
            Directory.CreateDirectory(dir);
            using var ctrl = new DartController(dir, bundledBinDirectory: emptyBin, proxyBackend: new MockSystemProxyBackend());
            ctrl.Store.UpdateSettings(s => { s.Language = "en"; s.EnableTun = false; s.AutoSetSystemProxy = false; });
            ctrl.Store.SaveSubscription(new HydratedSubscription
            {
                Id = "sub-geo",
                Name = "Geo Sub",
                Format = "clash",
                Nodes = [new ProxyNode { Name = "G1", Type = "socks5", Server = "127.0.0.1", Port = 1081 }]
            }, makeActiveIfNone: true);

            Directory.CreateDirectory(ctrl.Core.CoreDataDirectory);
            var oldFgd = CreateSyntheticFgdBytes(1_700_001_000);
            File.WriteAllBytes(ctrl.Core.FletchGeoDataPath, oldFgd);

            var failStart = false;
            ctrl.Runtime.StartCoreTestHook = (_, _) =>
            {
                if (failStart) throw new InvalidOperationException("Simulated GeoData rollback restart failure");
                ctrl.Runtime.ForceCoreRunningForTest = true;
                return Task.CompletedTask;
            };
            ctrl.Runtime.StopCoreTestHook = () =>
            {
                ctrl.Runtime.ForceCoreRunningForTest = false;
                return Task.CompletedTask;
            };
            await ctrl.StartCoreAsync();

            var stateChangedCount = 0;
            ctrl.StateChanged += () => Interlocked.Increment(ref stateChangedCount);
            failStart = true;
            ctrl.Updates.UpdateGeoDataTestHook = async (beforeCommitAsync, _) =>
            {
                await beforeCommitAsync!();
                throw new IOException("Simulated staged GeoData commit failure");
            };

            var ex = await Assert.ThrowsAsync<OperationRecoveryException>(() => ctrl.UpdateGeoDataSafelyAsync());
            Assert.Equal(OperationResultStatus.FailedWithRecoveryRequired, ex.Status);
            Assert.IsType<IOException>(ex.InnerException);
            Assert.IsType<InvalidOperationException>(ex.RecoveryException);
            Assert.Equal(CoreRuntimeState.Faulted, ctrl.RuntimeState);
            Assert.Equal(RuntimeConsistencyState.Unknown, ctrl.ConfigApplyState);
            Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrl.ConsistencyState);
            Assert.Equal(1, ctrl.PendingRecoveryCount);
            Assert.True(Volatile.Read(ref stateChangedCount) >= 1);

            var pending = Assert.Single(ctrl.Transactions.ListPending());
            Assert.Equal("UpdateGeoData", pending.OperationType);
            Assert.Equal("RecoveryRequired", pending.Phase);
            Assert.Contains("Simulated GeoData rollback restart failure", pending.FailureReason ?? "", StringComparison.Ordinal);

            // Persisted on disk for fresh journal reader (must NOT have been completed/erased!)
            var persisted = Assert.Single(new TransactionJournal(dir).ListPending());
            Assert.Equal(pending.TransactionId, persisted.TransactionId);
            Assert.Equal("RecoveryRequired", persisted.Phase);
            Assert.Equal(oldFgd, File.ReadAllBytes(ctrl.Core.FletchGeoDataPath));
        }

        // --- Part 2: UpdateFletchCoreSafelyAsync commit failure after StopForCommitAsync + failed rollback restart ---
        {
            var dir = Path.Combine(_tempDir, "p1-core-commit-fail");
            var emptyBin = Path.Combine(dir, "no-bin");
            Directory.CreateDirectory(dir);
            using var ctrl = new DartController(dir, bundledBinDirectory: emptyBin, proxyBackend: new MockSystemProxyBackend());
            ctrl.Store.UpdateSettings(s => { s.Language = "en"; s.EnableTun = false; s.AutoSetSystemProxy = false; });
            ctrl.Store.SaveSubscription(new HydratedSubscription
            {
                Id = "sub-core",
                Name = "Core Sub",
                Format = "clash",
                Nodes = [new ProxyNode { Name = "C1", Type = "socks5", Server = "127.0.0.1", Port = 1082 }]
            }, makeActiveIfNone: true);

            Directory.CreateDirectory(ctrl.Core.FletchDirectory);
            var targetBin = Path.Combine(ctrl.Core.FletchDirectory, AppConstants.FletchBinaryName);
            var oldPe = CreateSyntheticPeBytes(0x11);
            File.WriteAllBytes(targetBin, oldPe);

            var failStart = false;
            ctrl.Runtime.StartCoreTestHook = (_, _) =>
            {
                if (failStart) throw new InvalidOperationException("Simulated Core rollback restart failure");
                ctrl.Runtime.ForceCoreRunningForTest = true;
                return Task.CompletedTask;
            };
            ctrl.Runtime.StopCoreTestHook = () =>
            {
                ctrl.Runtime.ForceCoreRunningForTest = false;
                return Task.CompletedTask;
            };
            await ctrl.StartCoreAsync();

            var stateChangedCount = 0;
            ctrl.StateChanged += () => Interlocked.Increment(ref stateChangedCount);
            failStart = true;
            ctrl.Updates.DownloadFletchCoreTestHook = async (beforeCommitAsync, _) =>
            {
                await beforeCommitAsync!();
                File.Copy(targetBin, ctrl.Core.FletchPreviousBinaryPath, overwrite: true);
                File.WriteAllBytes(targetBin, CreateSyntheticPeBytes(0x22));
                throw new IOException("Simulated core binary commit failure");
            };

            var ex = await Assert.ThrowsAsync<OperationRecoveryException>(() => ctrl.UpdateFletchCoreSafelyAsync());
            Assert.Equal(OperationResultStatus.FailedWithRecoveryRequired, ex.Status);
            Assert.IsType<IOException>(ex.InnerException);
            Assert.IsType<InvalidOperationException>(ex.RecoveryException);
            Assert.Equal(CoreRuntimeState.Faulted, ctrl.RuntimeState);
            Assert.Equal(RuntimeConsistencyState.Unknown, ctrl.ConfigApplyState);
            Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrl.ConsistencyState);
            Assert.Equal(1, ctrl.PendingRecoveryCount);
            Assert.True(Volatile.Read(ref stateChangedCount) >= 1);

            var pending = Assert.Single(ctrl.Transactions.ListPending());
            Assert.Equal("UpdateCoreBinary", pending.OperationType);
            Assert.Equal("RecoveryRequired", pending.Phase);
            Assert.Contains("Simulated Core rollback restart failure", pending.FailureReason ?? "", StringComparison.Ordinal);

            // Persisted on disk AND previous valid binary bytes were force-restored from .prev
            var persisted = Assert.Single(new TransactionJournal(dir).ListPending());
            Assert.Equal(pending.TransactionId, persisted.TransactionId);
            Assert.Equal("RecoveryRequired", persisted.Phase);
            Assert.Equal(oldPe, File.ReadAllBytes(targetBin));
        }

        // --- Part 3: Post-commit restart failure with successful rollback restores .prev and completes journal cleanly ---
        {
            var dir = Path.Combine(_tempDir, "p1-core-rollback-ok");
            var emptyBin = Path.Combine(dir, "no-bin");
            Directory.CreateDirectory(dir);
            using var ctrl = new DartController(dir, bundledBinDirectory: emptyBin, proxyBackend: new MockSystemProxyBackend());
            ctrl.Store.UpdateSettings(s => { s.Language = "en"; s.EnableTun = false; s.AutoSetSystemProxy = false; });
            ctrl.Store.SaveSubscription(new HydratedSubscription
            {
                Id = "sub-rb",
                Name = "Rollback Sub",
                Format = "clash",
                Nodes = [new ProxyNode { Name = "R1", Type = "socks5", Server = "127.0.0.1", Port = 1083 }]
            }, makeActiveIfNone: true);

            Directory.CreateDirectory(ctrl.Core.FletchDirectory);
            var targetBin = Path.Combine(ctrl.Core.FletchDirectory, AppConstants.FletchBinaryName);
            var oldPe = CreateSyntheticPeBytes(0x31);
            var newPe = CreateSyntheticPeBytes(0x32);
            File.WriteAllBytes(targetBin, oldPe);

            var startCalls = 0;
            ctrl.Runtime.StartCoreTestHook = (_, _) =>
            {
                var call = Interlocked.Increment(ref startCalls);
                if (call == 2) throw new InvalidOperationException("New core binary crashed on start");
                ctrl.Runtime.ForceCoreRunningForTest = true;
                return Task.CompletedTask;
            };
            ctrl.Runtime.StopCoreTestHook = () =>
            {
                ctrl.Runtime.ForceCoreRunningForTest = false;
                return Task.CompletedTask;
            };
            await ctrl.StartCoreAsync();

            var stateChangedCount = 0;
            ctrl.StateChanged += () => Interlocked.Increment(ref stateChangedCount);
            ctrl.Updates.DownloadFletchCoreTestHook = async (beforeCommitAsync, _) =>
            {
                await beforeCommitAsync!();
                File.Copy(targetBin, ctrl.Core.FletchPreviousBinaryPath, overwrite: true);
                File.WriteAllBytes(targetBin, newPe);
                ctrl.Core.InvalidateBinaryCache();
                return "9.9.9";
            };

            var startEx = await Assert.ThrowsAsync<InvalidOperationException>(() => ctrl.UpdateFletchCoreSafelyAsync());
            Assert.Contains("New core binary crashed on start", startEx.Message, StringComparison.Ordinal);
            Assert.Equal(3, Volatile.Read(ref startCalls)); // initial start + failed new start + successful rollback start
            Assert.Equal(oldPe, File.ReadAllBytes(targetBin)); // .prev force-restored despite valid PE header on newPe!
            Assert.Empty(ctrl.Transactions.ListPending());
            Assert.Equal(RuntimeConsistencyState.RolledBack, ctrl.ConfigApplyState);
            Assert.Equal(RecoveryHealthState.Healthy, ctrl.RecoverySummary.State);
            Assert.True(Volatile.Read(ref stateChangedCount) >= 1);
            ctrl.Runtime.ForceCoreRunningForTest = false;
        }
    }

    private sealed class LoopbackMockClashApiServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts;
        private readonly Task _loopTask;

        public int Port { get; }

        public LoopbackMockClashApiServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            _loopTask = Task.Run(RunLoopAsync);
        }

        private async Task RunLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
                catch { break; }
                _ = Task.Run(() => HandleClientAsync(client), CancellationToken.None);
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            await using (var stream = client.GetStream())
            {
                try
                {
                    var (requestLine, _) = await ReadHttpRequestAsync(stream, _cts.Token);
                    if (string.IsNullOrEmpty(requestLine)) return;

                    var parts = requestLine.Split(' ');
                    var method = parts.Length > 0 ? parts[0] : "GET";
                    var path = parts.Length > 1 ? parts[1] : "/";

                    int statusCode;
                    string statusText;
                    string responseBody;

                    if (method.Equals("GET", StringComparison.OrdinalIgnoreCase) &&
                        path.StartsWith("/traffic", StringComparison.Ordinal))
                    {
                        await Task.Delay(250, _cts.Token);
                        (statusCode, statusText, responseBody) = (200, "OK", "{\"up\":0,\"down\":0}\n");
                    }
                    else if (method.Equals("GET", StringComparison.OrdinalIgnoreCase) &&
                             path.StartsWith("/connections", StringComparison.Ordinal))
                    {
                        (statusCode, statusText, responseBody) = (200, "OK", """{"uploadTotal":0,"downloadTotal":0,"connections":[]}""");
                    }
                    else if (method.Equals("GET", StringComparison.OrdinalIgnoreCase) &&
                             path.StartsWith("/configs", StringComparison.Ordinal))
                    {
                        (statusCode, statusText, responseBody) = (200, "OK", """{"mode":"rule"}""");
                    }
                    else if (method.Equals("GET", StringComparison.OrdinalIgnoreCase) &&
                             path.Contains("/delay?", StringComparison.Ordinal))
                    {
                        (statusCode, statusText, responseBody) = (200, "OK", """{"delay":25}""");
                    }
                    else if (method.Equals("GET", StringComparison.OrdinalIgnoreCase) &&
                             path.Equals("/proxies", StringComparison.Ordinal))
                    {
                        (statusCode, statusText, responseBody) = (200, "OK", """{"proxies":{"DIRECT":{"name":"DIRECT","type":"Direct"}}}""");
                    }
                    else if (method.Equals("GET", StringComparison.OrdinalIgnoreCase) &&
                             path.StartsWith("/proxies/", StringComparison.Ordinal))
                    {
                        (statusCode, statusText, responseBody) = (200, "OK", """{"name":"Proxy","type":"Selector","now":"DIRECT","all":["DIRECT"]}""");
                    }
                    else if (method.Equals("GET", StringComparison.OrdinalIgnoreCase) &&
                             path.StartsWith("/rules", StringComparison.Ordinal))
                    {
                        (statusCode, statusText, responseBody) = (200, "OK", """{"rules":[{"type":"Match","payload":"","proxy":"DIRECT"}]}""");
                    }
                    else if (method.Equals("PUT", StringComparison.OrdinalIgnoreCase) ||
                             method.Equals("PATCH", StringComparison.OrdinalIgnoreCase) ||
                             method.Equals("DELETE", StringComparison.OrdinalIgnoreCase))
                    {
                        (statusCode, statusText, responseBody) = (204, "No Content", "");
                    }
                    else
                    {
                        (statusCode, statusText, responseBody) = (200, "OK", "{}");
                    }

                    var bodyBytes = Encoding.UTF8.GetBytes(responseBody);
                    var headerBytes = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 {statusCode} {statusText}\r\nContent-Type: application/json\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(headerBytes, _cts.Token);
                    if (bodyBytes.Length > 0) await stream.WriteAsync(bodyBytes, _cts.Token);
                    await stream.FlushAsync(_cts.Token);
                    try { client.Client.Shutdown(SocketShutdown.Send); } catch { }
                    var drainBuf = new byte[512];
                    using var drainCts = new CancellationTokenSource(100);
                    try { while (await stream.ReadAsync(drainBuf, drainCts.Token) > 0) { } } catch { }
                }
                catch { }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            try { await _loopTask; } catch { }
            _cts.Dispose();
        }
    }

    private static HydratedSubscription CreateParsedTestSub(string id, string name, string yaml, string url = "", int autoUpdateMinutes = 0, long updatedAt = 0)
    {
        var parsed = SubscriptionService.ParseContent(yaml);
        return new HydratedSubscription
        {
            Id = id,
            Name = name,
            Url = url,
            AutoUpdateMinutes = autoUpdateMinutes,
            UpdatedAt = updatedAt,
            Format = parsed.Format,
            Nodes = parsed.Nodes,
            PolicyGroups = parsed.PolicyGroups,
            ClashRules = parsed.ClashRules,
            ClashRuleProviders = parsed.ClashRuleProviders,
            ClashProxyProviders = parsed.ClashProxyProviders,
            ClashHosts = parsed.ClashHosts,
            ClashDns = parsed.ClashDns,
            Raw = yaml
        };
    }

    [Fact]
    public async Task DeactivatedSubscriptions_BackupExportRestoreAndControllerRestart_FullMatrix()
    {
        const string subAYaml = """
            proxies:
              - { name: "SubA-HK-01", type: socks5, server: 127.0.0.1, port: 2101 }
            proxy-groups:
              - { name: "✈️ AirportA", type: select, proxies: ["SubA-HK-01"] }
            rules:
              - DOMAIN-SUFFIX,suba.example,✈️ AirportA
              - MATCH,✈️ AirportA
            """;
        const string subBYaml = """
            proxies:
              - { name: "SubB-JP-01", type: socks5, server: 127.0.0.1, port: 2102 }
            proxy-groups:
              - { name: "✈️ AirportB", type: select, proxies: ["SubB-JP-01"] }
            rules:
              - DOMAIN-SUFFIX,subb.example,✈️ AirportB
              - MATCH,✈️ AirportB
            """;

        // --- Scenario A: Multiple subscriptions + enabled local nodes, running core ---
        {
            var dirA = Path.Combine(_tempDir, "xfeat-deact-bak-a");
            var emptyBinA = Path.Combine(dirA, "no-bin");
            var backupPathA = Path.Combine(_tempDir, "xfeat-deact-bak-a.json");
            var proxyA = new MockSystemProxyBackend();
            await using var apiA = new LoopbackMockClashApiServer();
            var (mixedA, _) = AllocateTwoFreePorts();

            using (var ctrl = new DartController(dirA, emptyBinA, proxyA))
            {
                ctrl.Store.UpdateSettings(s =>
                {
                    s.Language = "en";
                    s.EnableTun = false;
                    s.AutoSetSystemProxy = false;
                    s.UseBuiltinRules = false;
                    s.BlockQuic = false;
                    s.MixedPort = mixedA;
                    s.ClashApiPort = apiA.Port;
                });

                var subA = ctrl.Store.SaveSubscription(CreateParsedTestSub("sub-a", "Sub A", subAYaml), makeActiveIfNone: true);
                _ = ctrl.Store.SaveSubscription(CreateParsedTestSub("sub-b", "Sub B", subBYaml), makeActiveIfNone: false);
                await ctrl.SaveCustomNodeAsync(new CustomNodeRecord
                {
                    Id = "local-a",
                    Enabled = true,
                    Node = new ProxyNode { Name = "Local-A", Type = "socks5", Server = "127.0.0.1", Port = 2111 }
                });
                var localB = await ctrl.SaveCustomNodeAsync(new CustomNodeRecord
                {
                    Id = "local-b",
                    Enabled = true,
                    Node = new ProxyNode { Name = "Local-B", Type = "socks5", Server = "127.0.0.1", Port = 2112 }
                });

                BuiltCoreConfig? lastBuilt = null;
                ctrl.Runtime.StartCoreTestHook = (prep, _) =>
                {
                    lastBuilt = prep.Built;
                    ctrl.Runtime.ForceCoreRunningForTest = true;
                    return Task.CompletedTask;
                };
                ctrl.Runtime.StopCoreTestHook = () =>
                {
                    ctrl.Runtime.ForceCoreRunningForTest = false;
                    return Task.CompletedTask;
                };
                ctrl.HotReloadTestHook = (_, _, built, _) =>
                {
                    lastBuilt = built;
                    return Task.FromResult(true);
                };

                await ctrl.StartCoreAsync();
                Assert.True(ctrl.Runtime.IsCoreRunning);
                Assert.Equal(subA.Id, ctrl.Store.ActiveSubId);

                // Deactivate subscriptions -> switches running core to pure local nodes
                await ctrl.DeactivateSubscriptionAsync();
                Assert.Null(ctrl.Store.ActiveSubId);
                Assert.Equal(AppConstants.CustomOnlyProfileId, ctrl.GetEffectiveActiveProfileId());
                Assert.True(ctrl.Runtime.IsCoreRunning);
                Assert.NotNull(lastBuilt);
                Assert.Contains("Local-A", lastBuilt!.Yaml, StringComparison.Ordinal);
                Assert.Contains("Local-B", lastBuilt.Yaml, StringComparison.Ordinal);
                Assert.DoesNotContain("SubA-HK-01", lastBuilt.Yaml, StringComparison.Ordinal);
                Assert.DoesNotContain("✈️ AirportA", lastBuilt.Yaml, StringComparison.Ordinal);

                // Export backup while deactivated
                ctrl.Backups.ExportBackup(backupPathA);
                using (var exportedDoc = JsonDocument.Parse(File.ReadAllText(backupPathA)))
                {
                    Assert.True(exportedDoc.RootElement.GetProperty("data").TryGetProperty("activeSub", out var activeEl));
                    Assert.Equal(JsonValueKind.Null, activeEl.ValueKind);
                }

                // Mutate live state: activate sub-a and remove Local-B
                await ctrl.ActivateSubscriptionAsync(subA.Id);
                Assert.True(await ctrl.RemoveCustomNodeAsync(localB.Id));
                Assert.Equal(subA.Id, ctrl.Store.ActiveSubId);
                Assert.Null(ctrl.Store.GetCustomNode(localB.Id));
                Assert.True(ctrl.Runtime.IsCoreRunning);
                Assert.Contains("SubA-HK-01", lastBuilt.Yaml, StringComparison.Ordinal);

                // Restore backup while core is running
                var sel = ctrl.Backups.SelectBackupFile(backupPathA);
                var startErr = await ctrl.RestoreSelectedBackupAsync(sel.Token);
                Assert.Null(startErr);
                Assert.Null(ctrl.Store.ActiveSubId);
                Assert.Equal(AppConstants.CustomOnlyProfileId, ctrl.GetEffectiveActiveProfileId());
                Assert.True(ctrl.Runtime.IsCoreRunning);
                Assert.Contains("Local-A", lastBuilt.Yaml, StringComparison.Ordinal);
                Assert.Contains("Local-B", lastBuilt.Yaml, StringComparison.Ordinal);
                Assert.DoesNotContain("SubA-HK-01", lastBuilt.Yaml, StringComparison.Ordinal);
                Assert.DoesNotContain("SubB-JP-01", lastBuilt.Yaml, StringComparison.Ordinal);
                Assert.DoesNotContain("✈️ AirportA", lastBuilt.Yaml, StringComparison.Ordinal);
                Assert.DoesNotContain("✈️ AirportB", lastBuilt.Yaml, StringComparison.Ordinal);
                Assert.Empty(ctrl.Transactions.ListPending());
                Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConsistencyState);
                Assert.Equal(RecoveryHealthState.Healthy, ctrl.RecoverySummary.State);

                await ctrl.ShutdownAsync();
            }

            // Fresh controller restart + ReconcileStartupConsistencyAsync preserves deactivated state
            using (var ctrlRestart = new DartController(dirA, emptyBinA, proxyA))
            {
                await ctrlRestart.ReconcileStartupConsistencyAsync();
                Assert.Null(ctrlRestart.Store.ActiveSubId);
                Assert.Equal(AppConstants.CustomOnlyProfileId, ctrlRestart.GetEffectiveActiveProfileId());
                Assert.Empty(ctrlRestart.Transactions.ListPending());
                Assert.Equal(RecoveryHealthState.Healthy, ctrlRestart.RecoverySummary.State);
                await ctrlRestart.ShutdownAsync();
            }
        }

        // --- Scenario B: Multiple subscriptions + NO enabled local nodes, running core stops cleanly ---
        {
            var dirB = Path.Combine(_tempDir, "xfeat-deact-bak-b");
            var emptyBinB = Path.Combine(dirB, "no-bin");
            var backupPathB = Path.Combine(_tempDir, "xfeat-deact-bak-b.json");
            var proxyB = new MockSystemProxyBackend();
            await using var apiB = new LoopbackMockClashApiServer();
            var (mixedB, _) = AllocateTwoFreePorts();

            using (var ctrl = new DartController(dirB, emptyBinB, proxyB))
            {
                ctrl.Store.UpdateSettings(s =>
                {
                    s.Language = "en";
                    s.EnableTun = false;
                    s.AutoSetSystemProxy = false;
                    s.UseBuiltinRules = false;
                    s.BlockQuic = false;
                    s.MixedPort = mixedB;
                    s.ClashApiPort = apiB.Port;
                });

                var subA = ctrl.Store.SaveSubscription(CreateParsedTestSub("sub-a", "Sub A", subAYaml), makeActiveIfNone: true);
                _ = ctrl.Store.SaveSubscription(CreateParsedTestSub("sub-b", "Sub B", subBYaml), makeActiveIfNone: false);

                ctrl.Runtime.StartCoreTestHook = (_, _) =>
                {
                    ctrl.Runtime.ForceCoreRunningForTest = true;
                    return Task.CompletedTask;
                };
                ctrl.Runtime.StopCoreTestHook = () =>
                {
                    ctrl.Runtime.ForceCoreRunningForTest = false;
                    return Task.CompletedTask;
                };
                ctrl.HotReloadTestHook = (_, _, _, _) => Task.FromResult(true);

                await ctrl.DeactivateSubscriptionAsync();
                Assert.Null(ctrl.Store.ActiveSubId);
                Assert.Null(ctrl.GetEffectiveActiveProfileId());
                ctrl.Backups.ExportBackup(backupPathB);

                // Activate sub-a and start mock core
                await ctrl.ActivateSubscriptionAsync(subA.Id);
                await ctrl.StartCoreAsync();
                Assert.True(ctrl.Runtime.IsCoreRunning);
                Assert.True(ctrl.Store.LastRunning);

                // Restore deactivated no-local-node backup -> core stops cleanly
                var sel = ctrl.Backups.SelectBackupFile(backupPathB);
                var startErr = await ctrl.RestoreSelectedBackupAsync(sel.Token);
                Assert.Null(startErr);
                Assert.False(ctrl.Runtime.IsCoreRunning);
                Assert.False(ctrl.Store.LastRunning);
                Assert.Null(ctrl.Store.ActiveSubId);
                Assert.Null(ctrl.GetEffectiveActiveProfileId());
                Assert.Empty(ctrl.Transactions.ListPending());
                Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConsistencyState);
                Assert.Equal(RecoveryHealthState.Healthy, ctrl.RecoverySummary.State);

                await ctrl.ShutdownAsync();
            }

            using (var ctrlRestart = new DartController(dirB, emptyBinB, proxyB))
            {
                await ctrlRestart.ReconcileStartupConsistencyAsync();
                Assert.Null(ctrlRestart.Store.ActiveSubId);
                Assert.Null(ctrlRestart.GetEffectiveActiveProfileId());
                Assert.False(ctrlRestart.Store.LastRunning);
                Assert.Empty(ctrlRestart.Transactions.ListPending());
                Assert.Equal(RecoveryHealthState.Healthy, ctrlRestart.RecoverySummary.State);
                await ctrlRestart.ShutdownAsync();
            }
        }

        // --- Scenario C: Valid ActiveSub, Dangling ActiveSub, and Legacy pre-3.2.1 vs 3.2.1 JSON ---
        {
            var dirC = Path.Combine(_tempDir, "xfeat-deact-bak-c");
            var emptyBinC = Path.Combine(dirC, "no-bin");
            var baseBackupC = Path.Combine(_tempDir, "xfeat-deact-bak-c-base.json");
            var proxyC = new MockSystemProxyBackend();
            await using var apiC = new LoopbackMockClashApiServer();
            var (mixedC, _) = AllocateTwoFreePorts();

            string WriteMutatedBackup(string fileName, Action<JsonObject, JsonObject> mutate)
            {
                var root = JsonNode.Parse(File.ReadAllText(baseBackupC))!.AsObject();
                var data = root["data"]!.AsObject();
                mutate(root, data);
                var outPath = Path.Combine(_tempDir, fileName);
                File.WriteAllText(outPath, root.ToJsonString());
                return outPath;
            }

            using (var ctrl = new DartController(dirC, emptyBinC, proxyC))
            {
                ctrl.Store.UpdateSettings(s =>
                {
                    s.Language = "en";
                    s.EnableTun = false;
                    s.AutoSetSystemProxy = false;
                    s.UseBuiltinRules = false;
                    s.BlockQuic = false;
                    s.MixedPort = mixedC;
                    s.ClashApiPort = apiC.Port;
                });

                _ = ctrl.Store.SaveSubscription(CreateParsedTestSub("sub-a", "Sub A", subAYaml), makeActiveIfNone: true);
                _ = ctrl.Store.SaveSubscription(CreateParsedTestSub("sub-b", "Sub B", subBYaml), makeActiveIfNone: false);

                BuiltCoreConfig? lastBuilt = null;
                ctrl.Runtime.StartCoreTestHook = (prep, _) =>
                {
                    lastBuilt = prep.Built;
                    ctrl.Runtime.ForceCoreRunningForTest = true;
                    return Task.CompletedTask;
                };
                ctrl.Runtime.StopCoreTestHook = () =>
                {
                    ctrl.Runtime.ForceCoreRunningForTest = false;
                    return Task.CompletedTask;
                };
                ctrl.HotReloadTestHook = (_, _, built, _) =>
                {
                    lastBuilt = built;
                    return Task.FromResult(true);
                };

                await ctrl.StartCoreAsync();
                ctrl.Backups.ExportBackup(baseBackupC);

                // C1. Valid "activeSub": "sub-b"
                var validPath = WriteMutatedBackup("xfeat-c1-valid.json", (_, data) => data["activeSub"] = "sub-b");
                var sel1 = ctrl.Backups.SelectBackupFile(validPath);
                Assert.Null(await ctrl.RestoreSelectedBackupAsync(sel1.Token));
                Assert.Equal("sub-b", ctrl.Store.ActiveSubId);
                Assert.True(ctrl.Runtime.IsCoreRunning);
                Assert.Contains("SubB-JP-01", lastBuilt!.Yaml, StringComparison.Ordinal);
                Assert.Empty(ctrl.Transactions.ListPending());
                Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConsistencyState);
                Assert.Equal(RecoveryHealthState.Healthy, ctrl.RecoverySummary.State);

                // C2. Dangling "activeSub": "deleted-sub" -> consistent fallback to first subscription ("sub-a")
                var danglingPath = WriteMutatedBackup("xfeat-c2-dangling.json", (_, data) => data["activeSub"] = "deleted-sub");
                var rawDanglingDoc = JsonSerializer.Deserialize(File.ReadAllText(danglingPath), DartJsonContext.Default.BackupDocument)!;
                Assert.Equal("deleted-sub", rawDanglingDoc.Data.ActiveSub);
                var expectedDanglingToken = BackupManifestVerifier.ComputeExpectedForSnapshot(rawDanglingDoc.Data).ToToken();
                var (validatedDangling, _) = BackupService.LoadAndValidateBackup(danglingPath);
                Assert.Equal("sub-a", validatedDangling.Data.ActiveSub);

                var sel2 = ctrl.Backups.SelectBackupFile(danglingPath);
                Assert.Null(await ctrl.RestoreSelectedBackupAsync(sel2.Token));
                Assert.Equal("sub-a", ctrl.Store.ActiveSubId);
                Assert.Equal("sub-a", new AppStore(dirC).ActiveSubId);
                Assert.True(ctrl.Runtime.IsCoreRunning);
                Assert.Contains("SubA-HK-01", lastBuilt.Yaml, StringComparison.Ordinal);
                Assert.Equal(expectedDanglingToken, BackupManifestVerifier.ComputeFromStore(ctrl.Store).ManifestToken);
                Assert.Empty(ctrl.Transactions.ListPending());
                Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConsistencyState);
                Assert.Equal(RecoveryHealthState.Healthy, ctrl.RecoverySummary.State);

                // C3. Legacy "appVersion": "3.1.1" omitting "activeSub" -> falls back to "sub-a"
                await ctrl.ActivateSubscriptionAsync("sub-b");
                Assert.Equal("sub-b", ctrl.Store.ActiveSubId);
                var legacy311Path = WriteMutatedBackup("xfeat-c3-legacy311.json", (root, data) =>
                {
                    root["appVersion"] = "3.1.1";
                    data.Remove("activeSub");
                });
                var (validated311, _) = BackupService.LoadAndValidateBackup(legacy311Path);
                Assert.Equal("sub-a", validated311.Data.ActiveSub);

                var sel3 = ctrl.Backups.SelectBackupFile(legacy311Path);
                Assert.Null(await ctrl.RestoreSelectedBackupAsync(sel3.Token));
                Assert.Equal("sub-a", ctrl.Store.ActiveSubId);
                Assert.Equal("sub-a", new AppStore(dirC).ActiveSubId);
                Assert.True(ctrl.Runtime.IsCoreRunning);
                Assert.Contains("SubA-HK-01", lastBuilt.Yaml, StringComparison.Ordinal);
                Assert.Equal(
                    BackupManifestVerifier.ComputeExpectedForSnapshot(validated311.Data).ToToken(),
                    BackupManifestVerifier.ComputeFromStore(ctrl.Store).ManifestToken);
                Assert.Empty(ctrl.Transactions.ListPending());
                Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConsistencyState);
                Assert.Equal(RecoveryHealthState.Healthy, ctrl.RecoverySummary.State);

                // C4. Unpatched "appVersion": "3.2.1" omitting "activeSub" -> preserves ActiveSubId == null
                var unpatched321Path = WriteMutatedBackup("xfeat-c4-unpatched321.json", (root, data) =>
                {
                    root["appVersion"] = "3.2.1";
                    data.Remove("activeSub");
                });
                var (validated321, _) = BackupService.LoadAndValidateBackup(unpatched321Path);
                Assert.Null(validated321.Data.ActiveSub);

                var sel4 = ctrl.Backups.SelectBackupFile(unpatched321Path);
                Assert.Null(await ctrl.RestoreSelectedBackupAsync(sel4.Token));
                Assert.Null(ctrl.Store.ActiveSubId);
                Assert.Null(ctrl.GetEffectiveActiveProfileId());
                Assert.False(ctrl.Runtime.IsCoreRunning);
                Assert.False(ctrl.Store.LastRunning);
                Assert.Equal(
                    BackupManifestVerifier.ComputeExpectedForSnapshot(validated321.Data).ToToken(),
                    BackupManifestVerifier.ComputeFromStore(ctrl.Store).ManifestToken);
                Assert.Empty(ctrl.Transactions.ListPending());
                Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConsistencyState);
                Assert.Equal(RecoveryHealthState.Healthy, ctrl.RecoverySummary.State);

                await ctrl.ShutdownAsync();
            }

            using (var ctrlRestart = new DartController(dirC, emptyBinC, proxyC))
            {
                await ctrlRestart.ReconcileStartupConsistencyAsync();
                Assert.Null(ctrlRestart.Store.ActiveSubId);
                Assert.Empty(ctrlRestart.Transactions.ListPending());
                Assert.Equal(RecoveryHealthState.Healthy, ctrlRestart.RecoverySummary.State);
                await ctrlRestart.ShutdownAsync();
            }
        }
    }

    [Fact]
    public async Task DeactivatedSubscriptions_DueAutoRefreshRawEditAndDelete_KeepInactiveAndCoreUndisturbed()
    {
        const string initialYamlA = """
            proxies:
              - { name: "SubA-Initial", type: socks5, server: 127.0.0.1, port: 2201 }
            """;
        const string refreshedYamlA = """
            proxies:
              - { name: "SubA-Refreshed-1", type: socks5, server: 127.0.0.1, port: 2211 }
              - { name: "SubA-Refreshed-2", type: socks5, server: 127.0.0.1, port: 2212 }
            """;
        const string initialYamlB = """
            proxies:
              - { name: "SubB-Initial", type: socks5, server: 127.0.0.1, port: 2202 }
            """;
        const string editedYamlB = """
            proxies:
              - { name: "SubB-Edited-01", type: socks5, server: 127.0.0.1, port: 2222 }
            """;

        var dir = Path.Combine(_tempDir, "xfeat-deact-refresh-raw-del");
        var emptyBin = Path.Combine(dir, "no-bin");
        var proxy = new MockSystemProxyBackend();
        await using var apiServer = new LoopbackMockClashApiServer();
        await using var subServer = new DelayedLoopbackHttpServer(refreshedYamlA);
        subServer.ReleaseResponse.TrySetResult();

        var (mixedPort, _) = AllocateTwoFreePorts();
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var staleUpdatedAt = nowMs - 45 * 60_000L;

        using var ctrl = new DartController(dir, emptyBin, proxy);
        ctrl.Store.UpdateSettings(s =>
        {
            s.Language = "en";
            s.EnableTun = false;
            s.AutoSetSystemProxy = false;
            s.UseBuiltinRules = false;
            s.BlockQuic = false;
            s.MixedPort = mixedPort;
            s.ClashApiPort = apiServer.Port;
        });

        var subA = ctrl.Store.SaveSubscription(CreateParsedTestSub(
            "sub-a", "Sub A", initialYamlA,
            url: $"http://127.0.0.1:{subServer.Port}/sub-a",
            autoUpdateMinutes: 30,
            updatedAt: staleUpdatedAt), makeActiveIfNone: true);
        var subB = ctrl.Store.SaveSubscription(CreateParsedTestSub(
            "sub-b", "Sub B", initialYamlB,
            updatedAt: nowMs), makeActiveIfNone: false);
        await ctrl.SaveCustomNodeAsync(new CustomNodeRecord
        {
            Id = "local-only",
            Enabled = true,
            Node = new ProxyNode { Name = "Local-Only", Type = "socks5", Server = "127.0.0.1", Port = 2299 }
        });

        await ctrl.DeactivateSubscriptionAsync();
        Assert.Null(ctrl.Store.ActiveSubId);
        Assert.Equal(AppConstants.CustomOnlyProfileId, ctrl.GetEffectiveActiveProfileId());

        var startCount = 0;
        var stopCount = 0;
        var hotReloadCount = 0;
        BuiltCoreConfig? lastBuilt = null;
        ctrl.Runtime.StartCoreTestHook = (prep, _) =>
        {
            Interlocked.Increment(ref startCount);
            lastBuilt = prep.Built;
            ctrl.Runtime.ForceCoreRunningForTest = true;
            return Task.CompletedTask;
        };
        ctrl.Runtime.StopCoreTestHook = () =>
        {
            Interlocked.Increment(ref stopCount);
            ctrl.Runtime.ForceCoreRunningForTest = false;
            return Task.CompletedTask;
        };
        ctrl.HotReloadTestHook = (_, _, built, _) =>
        {
            Interlocked.Increment(ref hotReloadCount);
            lastBuilt = built;
            return Task.FromResult(true);
        };

        // Start mock core on pure local nodes
        await ctrl.StartCoreAsync();
        Assert.True(ctrl.Runtime.IsCoreRunning);
        Assert.Equal(1, Volatile.Read(ref startCount));
        Assert.Equal(0, Volatile.Read(ref hotReloadCount));
        Assert.Equal(0, Volatile.Read(ref stopCount));
        Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConsistencyState);
        Assert.NotNull(lastBuilt);
        Assert.Contains("Local-Only", lastBuilt!.Yaml, StringComparison.Ordinal);
        Assert.DoesNotContain("SubA-Initial", lastBuilt.Yaml, StringComparison.Ordinal);
        Assert.DoesNotContain("SubB-Initial", lastBuilt.Yaml, StringComparison.Ordinal);

        // 1. Due auto-update detection + RefreshSubscriptionAsync updates sub-a on disk without activating or reloading core
        var (dueSubs, dueCrs) = ctrl.Store.GetDueAutoUpdateTargets(nowMs);
        Assert.Equal("sub-a", Assert.Single(dueSubs).Id);
        Assert.Empty(dueCrs);

        var summary = await ctrl.RefreshSubscriptionAsync(subA.Id);
        Assert.True(subServer.RequestReceived.Task.IsCompleted);
        Assert.True(summary.Changed);
        Assert.Equal(2, summary.NodesAfter);
        Assert.Null(ctrl.Store.ActiveSubId);
        Assert.Equal(AppConstants.CustomOnlyProfileId, ctrl.GetEffectiveActiveProfileId());
        Assert.Equal(1, Volatile.Read(ref startCount));
        Assert.Equal(0, Volatile.Read(ref hotReloadCount));
        Assert.Equal(0, Volatile.Read(ref stopCount));
        Assert.Equal(1, ctrl.Runtime.StartCallCount);
        Assert.Equal(0, ctrl.Runtime.HotReloadCallCount);
        Assert.Equal(0, ctrl.Runtime.StopCallCount);
        Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConsistencyState);
        Assert.False(ctrl.HasUnappliedChanges);

        var diskSubA = new AppStore(dir).GetSubscription(subA.Id, includeRaw: true);
        Assert.NotNull(diskSubA);
        Assert.Equal(["SubA-Refreshed-1", "SubA-Refreshed-2"], diskSubA!.Nodes.Select(static n => n.Name).ToList());
        Assert.Contains("SubA-Refreshed-1", diskSubA.Raw ?? "", StringComparison.Ordinal);
        Assert.Empty(ctrl.Store.GetDueAutoUpdateTargets(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()).Subscriptions);

        // 2. SaveRawSubscriptionContentAsync on inactive sub-b persists without activating or restarting core
        var savedB = await ctrl.SaveRawSubscriptionContentAsync(subB.Id, editedYamlB);
        Assert.Equal(["SubB-Edited-01"], savedB.Nodes.Select(static n => n.Name).ToList());
        Assert.Null(ctrl.Store.ActiveSubId);
        Assert.Equal(AppConstants.CustomOnlyProfileId, ctrl.GetEffectiveActiveProfileId());
        Assert.Equal(1, Volatile.Read(ref startCount));
        Assert.Equal(0, Volatile.Read(ref hotReloadCount));
        Assert.Equal(0, Volatile.Read(ref stopCount));
        Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConsistencyState);
        Assert.False(ctrl.HasUnappliedChanges);

        var diskSubB = new AppStore(dir).GetSubscription(subB.Id, includeRaw: true);
        Assert.NotNull(diskSubB);
        Assert.Equal(["SubB-Edited-01"], diskSubB!.Nodes.Select(static n => n.Name).ToList());
        Assert.Contains("SubB-Edited-01", diskSubB.Raw ?? "", StringComparison.Ordinal);

        // 3. RemoveSubscriptionAsync(sub-a) removes sub-a without activating sub-b or disrupting running local-node core
        Assert.True(await ctrl.RemoveSubscriptionAsync(subA.Id));
        Assert.Null(ctrl.Store.ActiveSubId);
        Assert.Equal(AppConstants.CustomOnlyProfileId, ctrl.GetEffectiveActiveProfileId());
        Assert.Null(ctrl.Store.GetSubscriptionMetadata(subA.Id));
        Assert.Equal(subB.Id, Assert.Single(ctrl.Store.ListSubscriptions()).Id);
        Assert.True(ctrl.Runtime.IsCoreRunning);
        Assert.Equal(1, Volatile.Read(ref startCount));
        Assert.Equal(0, Volatile.Read(ref hotReloadCount));
        Assert.Equal(0, Volatile.Read(ref stopCount));
        Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConsistencyState);
        Assert.Equal(RecoveryHealthState.Healthy, ctrl.RecoverySummary.State);

        var diskAfterDel = new AppStore(dir);
        Assert.Null(diskAfterDel.ActiveSubId);
        Assert.Equal(subB.Id, Assert.Single(diskAfterDel.ListSubscriptions()).Id);

        await ctrl.ShutdownAsync();
    }

    [Fact]
    public async Task LocalNodeTakeover_SubscriptionSwitchAndRoutingRules_PersistAcrossCoreRestart()
    {
        const string subAYaml = """
            proxies:
              - { name: "SubA-HK-01", type: socks5, server: 127.0.0.1, port: 3101 }
              - { name: "SubA-US-01", type: socks5, server: 127.0.0.1, port: 3102 }
            proxy-groups:
              - { name: "✈️ AirportA", type: select, proxies: ["SubA-HK-01", "SubA-US-01"] }
              - { name: "🤖 AI-A", type: select, proxies: ["SubA-US-01"] }
              - { name: "🎯 DirectA", type: select, proxies: ["DIRECT", "✈️ AirportA"] }
              - { name: "🛑 RejectA", type: select, proxies: ["REJECT", "DIRECT"] }
            rules:
              - DOMAIN-SUFFIX,direct-a.example,DIRECT
              - DOMAIN-SUFFIX,direct-group-a.example,🎯 DirectA
              - DOMAIN-SUFFIX,reject-a.example,REJECT
              - DOMAIN-SUFFIX,reject-group-a.example,🛑 RejectA
              - DOMAIN-SUFFIX,ai-a.example,🤖 AI-A
              - MATCH,✈️ AirportA
            """;
        const string subBYaml = """
            proxies:
              - { name: "SubB-JP-01", type: socks5, server: 127.0.0.1, port: 3201 }
              - { name: "SubB-SG-01", type: socks5, server: 127.0.0.1, port: 3202 }
            proxy-groups:
              - { name: "✈️ AirportB", type: select, proxies: ["SubB-JP-01", "SubB-SG-01"] }
              - { name: "🎬 Media-B", type: select, proxies: ["SubB-SG-01"] }
              - { name: "🎯 DirectB", type: select, proxies: ["DIRECT", "✈️ AirportB"] }
              - { name: "🛑 RejectB", type: select, proxies: ["REJECT", "DIRECT"] }
            rules:
              - DOMAIN-SUFFIX,direct-b.example,DIRECT
              - DOMAIN-SUFFIX,direct-group-b.example,🎯 DirectB
              - DOMAIN-SUFFIX,reject-b.example,REJECT
              - DOMAIN-SUFFIX,reject-group-b.example,🛑 RejectB
              - DOMAIN-SUFFIX,media-b.example,🎬 Media-B
              - MATCH,✈️ AirportB
            """;

        var dir = Path.Combine(_tempDir, "xfeat-takeover-switch-restart");
        var emptyBin = Path.Combine(dir, "no-bin");
        var proxy = new MockSystemProxyBackend();
        await using var apiServer = new LoopbackMockClashApiServer();
        var (mixedPort, _) = AllocateTwoFreePorts();

        static void AssertProxyGroupStartsWith(string yaml, string expectedFirstMember)
        {
            var inProxyGroup = false;
            var inProxies = false;
            foreach (var rawLine in yaml.Split('\n'))
            {
                var line = rawLine.TrimEnd('\r');
                var trimmed = line.Trim();
                if (!inProxyGroup)
                {
                    if (trimmed.StartsWith("- name:", StringComparison.Ordinal) &&
                        trimmed.Contains(AppConstants.ProxyGroup, StringComparison.Ordinal))
                        inProxyGroup = true;
                    continue;
                }
                if (trimmed.StartsWith("- name:", StringComparison.Ordinal)) break;
                if (!inProxies)
                {
                    if (trimmed == "proxies:") inProxies = true;
                    continue;
                }
                if (trimmed.StartsWith("- ", StringComparison.Ordinal))
                {
                    var first = trimmed[2..].Trim().Trim('\'', '"');
                    Assert.Equal(expectedFirstMember, first);
                    return;
                }
            }
            Assert.Fail($"Proxy group '{AppConstants.ProxyGroup}' proxies list not found in generated YAML.");
        }

        string subAId;
        string subBId;
        using (var ctrl = new DartController(dir, emptyBin, proxy))
        {
            ctrl.Store.UpdateSettings(s =>
            {
                s.Language = "en";
                s.EnableTun = false;
                s.AutoSetSystemProxy = false;
                s.UseBuiltinRules = false;
                s.BlockQuic = false;
                s.MixedPort = mixedPort;
                s.ClashApiPort = apiServer.Port;
            });

            var subA = ctrl.Store.SaveSubscription(CreateParsedTestSub("sub-a", "Airport A", subAYaml), makeActiveIfNone: true);
            var subB = ctrl.Store.SaveSubscription(CreateParsedTestSub("sub-b", "Airport B", subBYaml), makeActiveIfNone: false);
            (subAId, subBId) = (subA.Id, subB.Id);

            await ctrl.SaveCustomNodeAsync(new CustomNodeRecord
            {
                Id = "local-exit",
                Enabled = true,
                Node = new ProxyNode { Name = "Local-Exit", Type = "socks5", Server = "127.0.0.1", Port = 3301 }
            });
            await ctrl.SaveLocalRuleAsync(new LocalRuleRecord
            {
                Id = "lr-direct",
                Name = "Local Direct",
                Mode = "structured",
                MatchType = "domain_suffix",
                Target = "direct",
                Values = ["local-direct.example"],
                Enabled = true
            });
            await ctrl.SaveLocalRuleAsync(new LocalRuleRecord
            {
                Id = "lr-reject",
                Name = "Local Reject",
                Mode = "structured",
                MatchType = "domain_suffix",
                Target = "reject",
                Values = ["local-reject.example"],
                Enabled = true
            });
            await ctrl.SelectNodeAsync(AppConstants.SmartGroup);

            BuiltCoreConfig? lastBuilt = null;
            var hotReloads = 0;
            ctrl.Runtime.StartCoreTestHook = (prep, _) =>
            {
                lastBuilt = prep.Built;
                ctrl.Runtime.ForceCoreRunningForTest = true;
                return Task.CompletedTask;
            };
            ctrl.Runtime.StopCoreTestHook = () =>
            {
                ctrl.Runtime.ForceCoreRunningForTest = false;
                return Task.CompletedTask;
            };
            ctrl.HotReloadTestHook = (_, _, built, _) =>
            {
                hotReloads++;
                lastBuilt = built;
                return Task.FromResult(true);
            };

            // 1. Start on sub-a with Smart: no takeover yet, airport policy groups route directly
            await ctrl.StartCoreAsync();
            Assert.Equal(subAId, ctrl.Store.ActiveSubId);
            Assert.NotNull(lastBuilt);
            Assert.False(lastBuilt!.LocalNodeTakeover);
            Assert.False(ctrl.IsLocalNodeTakeoverActive());
            Assert.Contains("DOMAIN-SUFFIX,ai-a.example,🤖 AI-A", lastBuilt.Rules);
            Assert.Contains("MATCH,✈️ AirportA", lastBuilt.Rules);
            Assert.Equal(0, hotReloads);

            // 2. Select "Local-Exit" -> LocalNodeTakeover activates while preserving DIRECT & REJECT rules
            await ctrl.SelectNodeAsync("Local-Exit");
            Assert.Equal(1, hotReloads);
            Assert.Equal("Local-Exit", ctrl.Store.SelectedNode);
            Assert.True(ctrl.IsLocalNodeTakeoverActive());
            Assert.True(lastBuilt.LocalNodeTakeover);
            AssertProxyGroupStartsWith(lastBuilt.Yaml, "Local-Exit");
            Assert.Contains("DOMAIN-SUFFIX,local-direct.example,DIRECT", lastBuilt.Rules);
            Assert.Contains("DOMAIN-SUFFIX,local-reject.example,REJECT", lastBuilt.Rules);
            Assert.Contains("DOMAIN-SUFFIX,direct-a.example,DIRECT", lastBuilt.Rules);
            Assert.Contains("DOMAIN-SUFFIX,direct-group-a.example,DIRECT", lastBuilt.Rules);
            Assert.Contains("DOMAIN-SUFFIX,reject-a.example,REJECT", lastBuilt.Rules);
            Assert.Contains("DOMAIN-SUFFIX,reject-group-a.example,REJECT", lastBuilt.Rules);
            Assert.Contains($"DOMAIN-SUFFIX,ai-a.example,{AppConstants.ProxyGroup}", lastBuilt.Rules);
            Assert.Contains($"MATCH,{AppConstants.ProxyGroup}", lastBuilt.Rules);

            // 3. Switch active subscription to sub-b -> preserves Local-Exit takeover & applies sub-b routing rules
            await ctrl.ActivateSubscriptionAsync(subBId);
            Assert.Equal(2, hotReloads);
            Assert.Equal(subBId, ctrl.Store.ActiveSubId);
            Assert.Equal("Local-Exit", ctrl.Store.SelectedNode);
            Assert.True(ctrl.IsLocalNodeTakeoverActive());
            Assert.True(lastBuilt.LocalNodeTakeover);
            Assert.Empty(ctrl.Transactions.ListPending());
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConsistencyState);
            AssertProxyGroupStartsWith(lastBuilt.Yaml, "Local-Exit");
            Assert.Contains("DOMAIN-SUFFIX,local-direct.example,DIRECT", lastBuilt.Rules);
            Assert.Contains("DOMAIN-SUFFIX,local-reject.example,REJECT", lastBuilt.Rules);
            Assert.Contains("DOMAIN-SUFFIX,direct-b.example,DIRECT", lastBuilt.Rules);
            Assert.Contains("DOMAIN-SUFFIX,direct-group-b.example,DIRECT", lastBuilt.Rules);
            Assert.Contains("DOMAIN-SUFFIX,reject-b.example,REJECT", lastBuilt.Rules);
            Assert.Contains("DOMAIN-SUFFIX,reject-group-b.example,REJECT", lastBuilt.Rules);
            Assert.Contains($"DOMAIN-SUFFIX,media-b.example,{AppConstants.ProxyGroup}", lastBuilt.Rules);
            Assert.Contains($"MATCH,{AppConstants.ProxyGroup}", lastBuilt.Rules);
            Assert.DoesNotContain("ai-a.example", lastBuilt.Yaml, StringComparison.Ordinal);
            Assert.DoesNotContain("SubA-HK-01", lastBuilt.Yaml, StringComparison.Ordinal);
            Assert.Contains("SubB-JP-01", lastBuilt.Yaml, StringComparison.Ordinal);

            await ctrl.ShutdownAsync();
        }

        // 4. Fresh controller restart + ReconcileStartupConsistencyAsync + StartCoreAsync preserves takeover & sub-b routing
        using (var ctrlRestart = new DartController(dir, emptyBin, proxy))
        {
            await ctrlRestart.ReconcileStartupConsistencyAsync();
            Assert.Equal(subBId, ctrlRestart.Store.ActiveSubId);
            Assert.Equal("Local-Exit", ctrlRestart.Store.SelectedNode);
            Assert.True(ctrlRestart.IsLocalNodeTakeoverActive());
            Assert.Equal(RecoveryHealthState.Healthy, ctrlRestart.RecoverySummary.State);

            BuiltCoreConfig? restartedBuilt = null;
            ctrlRestart.Runtime.StartCoreTestHook = (prep, _) =>
            {
                restartedBuilt = prep.Built;
                ctrlRestart.Runtime.ForceCoreRunningForTest = true;
                return Task.CompletedTask;
            };
            ctrlRestart.Runtime.StopCoreTestHook = () =>
            {
                ctrlRestart.Runtime.ForceCoreRunningForTest = false;
                return Task.CompletedTask;
            };

            await ctrlRestart.StartCoreAsync();
            Assert.True(ctrlRestart.Runtime.IsCoreRunning);
            Assert.Equal(subBId, ctrlRestart.Store.ActiveSubId);
            Assert.Equal("Local-Exit", ctrlRestart.Store.SelectedNode);
            Assert.True(ctrlRestart.IsLocalNodeTakeoverActive());
            Assert.Equal(RuntimeConsistencyState.Synced, ctrlRestart.ConsistencyState);
            Assert.Equal(RecoveryHealthState.Healthy, ctrlRestart.RecoverySummary.State);
            Assert.NotNull(restartedBuilt);
            Assert.True(restartedBuilt!.LocalNodeTakeover);
            AssertProxyGroupStartsWith(restartedBuilt.Yaml, "Local-Exit");
            Assert.Contains("DOMAIN-SUFFIX,local-direct.example,DIRECT", restartedBuilt.Rules);
            Assert.Contains("DOMAIN-SUFFIX,local-reject.example,REJECT", restartedBuilt.Rules);
            Assert.Contains("DOMAIN-SUFFIX,direct-b.example,DIRECT", restartedBuilt.Rules);
            Assert.Contains("DOMAIN-SUFFIX,direct-group-b.example,DIRECT", restartedBuilt.Rules);
            Assert.Contains("DOMAIN-SUFFIX,reject-b.example,REJECT", restartedBuilt.Rules);
            Assert.Contains("DOMAIN-SUFFIX,reject-group-b.example,REJECT", restartedBuilt.Rules);
            Assert.Contains($"DOMAIN-SUFFIX,media-b.example,{AppConstants.ProxyGroup}", restartedBuilt.Rules);
            Assert.Contains($"MATCH,{AppConstants.ProxyGroup}", restartedBuilt.Rules);
            Assert.DoesNotContain("ai-a.example", restartedBuilt.Yaml, StringComparison.Ordinal);

            await ctrlRestart.ShutdownAsync();
        }
    }

    private sealed class RoutedDelayedLoopbackHttpServer : IAsyncDisposable
    {
        private readonly System.Net.Sockets.TcpListener _listener;
        private readonly Dictionary<string, (int DelayMs, string StatusLine, string Body)> _routes;
        private readonly string? _gatedRoute;
        private readonly TimeSpan _gateTimeout;
        private readonly TaskCompletionSource<bool> _gateOpened = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;
        private int _inFlight;
        private int _maxConcurrent;
        private int _gatedRouteGateOpened;

        public int Port { get; }
        public int MaxConcurrentRequests => Volatile.Read(ref _maxConcurrent);
        public bool GatedRouteOpenedBeforeResponse => Volatile.Read(ref _gatedRouteGateOpened) != 0;

        public RoutedDelayedLoopbackHttpServer(
            Dictionary<string, (int DelayMs, string StatusLine, string Body)> routes,
            string? gatedRoute = null,
            TimeSpan? gateTimeout = null)
        {
            _routes = routes;
            _gatedRoute = gatedRoute;
            _gateTimeout = gateTimeout ?? TimeSpan.FromSeconds(5);
            _listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((System.Net.IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                System.Net.Sockets.TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
                catch { break; }
                _ = Task.Run(() => HandleClientAsync(client));
            }
        }

        private async Task HandleClientAsync(System.Net.Sockets.TcpClient client)
        {
            var cur = Interlocked.Increment(ref _inFlight);
            while (true)
            {
                var prev = Volatile.Read(ref _maxConcurrent);
                if (cur <= prev || Interlocked.CompareExchange(ref _maxConcurrent, cur, prev) == prev) break;
            }
            try
            {
                using (client)
                await using (var stream = client.GetStream())
                {
                    var buf = new byte[4096];
                    var read = await stream.ReadAsync(buf, _cts.Token);
                    var req = System.Text.Encoding.ASCII.GetString(buf, 0, Math.Max(0, read));
                    var firstLine = req.Split("\r\n", 2, StringSplitOptions.None)[0];
                    var parts = firstLine.Split(' ');
                    var path = parts.Length >= 2 ? parts[1] : "/";
                    var isKnownRoute = _routes.TryGetValue(path, out var r);
                    var (delayMs, statusLine, body) = isKnownRoute
                        ? r : (0, "HTTP/1.1 404 Not Found", "not found");
                    var isGatedRoute = _gatedRoute is not null && string.Equals(path, _gatedRoute, StringComparison.Ordinal);
                    if (isGatedRoute)
                    {
                        var gateOpened = false;
                        try
                        {
                            await _gateOpened.Task.WaitAsync(_gateTimeout, _cts.Token);
                            gateOpened = true;
                        }
                        catch (TimeoutException)
                        {
                            gateOpened = false;
                        }

                        if (gateOpened)
                            Volatile.Write(ref _gatedRouteGateOpened, 1);
                    }
                    if (delayMs > 0) await Task.Delay(delayMs, _cts.Token);
                    await TestFixtures.WriteHttpResponseAndDrainAsync(
                        client, stream, statusLine, "text/plain; charset=utf-8", body, _cts.Token);
                    if (isKnownRoute && !isGatedRoute)
                        _gateOpened.TrySetResult(true);
                }
            }
            catch { }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }

        public async ValueTask DisposeAsync()
        {
            try { await _cts.CancelAsync(); } catch { }
            try { _listener.Stop(); } catch { }
            try { await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            _cts.Dispose();
        }
    }

    [Fact]
    public async Task RunAutoUpdateTickAsync_BoundedConcurrencyBatch_CoalescesSingleReloadAndAvoidsHeadOfLineBlocking()
    {
        const string initialActiveYaml = """
            proxies:
              - { name: "Active-Old", type: socks5, server: 127.0.0.1, port: 3101 }
            """;
        const string updatedActiveYaml = """
            proxies:
              - { name: "Active-New", type: socks5, server: 127.0.0.1, port: 3111 }
            """;
        const string initialInactiveYaml = """
            proxies:
              - { name: "Inactive-Old", type: socks5, server: 127.0.0.1, port: 3102 }
            """;
        const string updatedInactiveYaml = """
            proxies:
              - { name: "Inactive-New", type: socks5, server: 127.0.0.1, port: 3112 }
            """;

        var routes = new Dictionary<string, (int DelayMs, string StatusLine, string Body)>(StringComparer.Ordinal)
        {
            ["/sub-active"] = (500, "HTTP/1.1 200 OK", updatedActiveYaml),
            ["/sub-inactive"] = (50, "HTTP/1.1 200 OK", updatedInactiveYaml),
            ["/crs-1"] = (50, "HTTP/1.1 200 OK", "DOMAIN-SUFFIX,crs1-new.example\n"),
            ["/crs-2"] = (50, "HTTP/1.1 200 OK", "DOMAIN-SUFFIX,crs2-new.example\n"),
            ["/crs-3"] = (50, "HTTP/1.1 200 OK", "DOMAIN-SUFFIX,crs3-new.example\n"),
            ["/crs-4"] = (50, "HTTP/1.1 200 OK", "DOMAIN-SUFFIX,crs4-new.example\n"),
        };

        var dir = Path.Combine(_tempDir, "auto-update-batch-coalesced");
        var emptyBin = Path.Combine(dir, "no-bin");
        var proxy = new MockSystemProxyBackend();
        await using var apiServer = new LoopbackMockClashApiServer();
        await using var http = new RoutedDelayedLoopbackHttpServer(routes, gatedRoute: "/sub-active");

        var (mixedPort, _) = AllocateTwoFreePorts();
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var staleUpdatedAt = nowMs - 45 * 60_000L;

        using var ctrl = new DartController(dir, emptyBin, proxy);
        ctrl.Store.UpdateSettings(s =>
        {
            s.Language = "en";
            s.EnableTun = false;
            s.AutoSetSystemProxy = false;
            s.UseBuiltinRules = false;
            s.BlockQuic = false;
            s.MixedPort = mixedPort;
            s.ClashApiPort = apiServer.Port;
        });

        var activeSub = ctrl.Store.SaveSubscription(CreateParsedTestSub(
            "sub-active", "Active Sub", initialActiveYaml,
            url: $"http://127.0.0.1:{http.Port}/sub-active",
            autoUpdateMinutes: 30,
            updatedAt: staleUpdatedAt), makeActiveIfNone: true);
        var inactiveSub = ctrl.Store.SaveSubscription(CreateParsedTestSub(
            "sub-inactive", "Inactive Sub", initialInactiveYaml,
            url: $"http://127.0.0.1:{http.Port}/sub-inactive",
            autoUpdateMinutes: 30,
            updatedAt: staleUpdatedAt), makeActiveIfNone: false);

        for (var i = 1; i <= 4; i++)
        {
            ctrl.Store.SaveCustomRuleSet(new HydratedCustomRuleSet
            {
                Id = $"crs-{i}",
                Name = $"CRS {i}",
                Url = $"http://127.0.0.1:{http.Port}/crs-{i}",
                Target = "DIRECT",
                Enabled = true,
                AutoUpdateMinutes = 30,
                UpdatedAt = staleUpdatedAt,
                Rules = [$"DOMAIN-SUFFIX,crs{i}-old.example,DIRECT"]
            });
        }

        ctrl.AttachMockRunningCoreForTest(apiServer.Port, initTopology: true);
        var hotReloadCount = 0;
        BuiltCoreConfig? lastBuilt = null;
        ctrl.HotReloadTestHook = (_, _, built, _) =>
        {
            Interlocked.Increment(ref hotReloadCount);
            lastBuilt = built;
            return Task.FromResult(true);
        };

        await ctrl.RunAutoUpdateTickAsync();

        Assert.Equal(1, Volatile.Read(ref hotReloadCount));
        Assert.Equal(1, ctrl.Runtime.HotReloadCallCount);
        Assert.InRange(http.MaxConcurrentRequests, 2, 4);
        Assert.True(
            http.GatedRouteOpenedBeforeResponse,
            "Expected at least one fast route to complete before /sub-active responded (no head-of-line blocking).");
        Assert.Equal(activeSub.Id, ctrl.Store.ActiveSubId);
        Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConsistencyState);

        Assert.NotNull(lastBuilt);
        Assert.Contains("Active-New", lastBuilt!.Yaml, StringComparison.Ordinal);
        for (var i = 1; i <= 4; i++)
            Assert.Contains($"DOMAIN-SUFFIX,crs{i}-new.example,DIRECT", lastBuilt.Rules);

        var diskStore = new AppStore(dir);
        Assert.Equal(["Active-New"], diskStore.GetSubscription(activeSub.Id)!.Nodes.Select(static n => n.Name).ToList());
        Assert.Equal(["Inactive-New"], diskStore.GetSubscription(inactiveSub.Id)!.Nodes.Select(static n => n.Name).ToList());
        for (var i = 1; i <= 4; i++)
            Assert.Equal([$"DOMAIN-SUFFIX,crs{i}-new.example,DIRECT"], diskStore.GetCustomRuleSet($"crs-{i}")!.Rules);

        Assert.True(ctrl.History.Has(activeSub.Id));
        Assert.True(ctrl.History.Has(inactiveSub.Id));
        await ctrl.ShutdownAsync();
    }

    [Fact]
    public async Task RunAutoUpdateTickAsync_InactiveSubscriptionsAndDisabledRuleSets_CommitWithZeroReloads()
    {
        const string initialInactiveYaml = """
            proxies:
              - { name: "Inactive-Initial", type: socks5, server: 127.0.0.1, port: 3201 }
            """;
        const string updatedInactiveYaml = """
            proxies:
              - { name: "Inactive-Updated", type: socks5, server: 127.0.0.1, port: 3211 }
            """;

        var routes = new Dictionary<string, (int DelayMs, string StatusLine, string Body)>(StringComparer.Ordinal)
        {
            ["/sub-inactive"] = (20, "HTTP/1.1 200 OK", updatedInactiveYaml),
            ["/crs-disabled"] = (20, "HTTP/1.1 200 OK", "DOMAIN-SUFFIX,disabled-new.example\n"),
        };

        var dir = Path.Combine(_tempDir, "auto-update-inactive-disabled");
        var emptyBin = Path.Combine(dir, "no-bin");
        var proxy = new MockSystemProxyBackend();
        await using var apiServer = new LoopbackMockClashApiServer();
        await using var http = new RoutedDelayedLoopbackHttpServer(routes);

        var (mixedPort, _) = AllocateTwoFreePorts();
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var staleUpdatedAt = nowMs - 45 * 60_000L;

        using var ctrl = new DartController(dir, emptyBin, proxy);
        ctrl.Store.UpdateSettings(s =>
        {
            s.Language = "en";
            s.EnableTun = false;
            s.AutoSetSystemProxy = false;
            s.UseBuiltinRules = false;
            s.BlockQuic = false;
            s.MixedPort = mixedPort;
            s.ClashApiPort = apiServer.Port;
        });

        var inactiveSub = ctrl.Store.SaveSubscription(CreateParsedTestSub(
            "sub-inactive", "Inactive Sub", initialInactiveYaml,
            url: $"http://127.0.0.1:{http.Port}/sub-inactive",
            autoUpdateMinutes: 30,
            updatedAt: staleUpdatedAt), makeActiveIfNone: true);
        await ctrl.SaveCustomNodeAsync(new CustomNodeRecord
        {
            Id = "local-only",
            Enabled = true,
            Node = new ProxyNode { Name = "Local-Only", Type = "socks5", Server = "127.0.0.1", Port = 3299 }
        });
        await ctrl.DeactivateSubscriptionAsync();

        ctrl.Store.SaveCustomRuleSet(new HydratedCustomRuleSet
        {
            Id = "crs-disabled",
            Name = "Disabled CRS",
            Url = $"http://127.0.0.1:{http.Port}/crs-disabled",
            Target = "DIRECT",
            Enabled = false,
            AutoUpdateMinutes = 30,
            UpdatedAt = staleUpdatedAt,
            Rules = ["DOMAIN-SUFFIX,disabled-old.example,DIRECT"]
        });

        ctrl.AttachMockRunningCoreForTest(apiServer.Port, initTopology: true);
        var hotReloadCount = 0;
        ctrl.HotReloadTestHook = (_, _, _, _) =>
        {
            Interlocked.Increment(ref hotReloadCount);
            return Task.FromResult(true);
        };

        await ctrl.RunAutoUpdateTickAsync();

        Assert.Equal(0, Volatile.Read(ref hotReloadCount));
        Assert.Equal(0, ctrl.Runtime.HotReloadCallCount);
        Assert.Null(ctrl.Store.ActiveSubId);
        Assert.Equal(AppConstants.CustomOnlyProfileId, ctrl.GetEffectiveActiveProfileId());
        Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConsistencyState);

        var diskStore = new AppStore(dir);
        Assert.Equal(["Inactive-Updated"], diskStore.GetSubscription(inactiveSub.Id)!.Nodes.Select(static n => n.Name).ToList());
        Assert.Equal(["DOMAIN-SUFFIX,disabled-new.example,DIRECT"], diskStore.GetCustomRuleSet("crs-disabled")!.Rules);
        Assert.True(ctrl.History.Has(inactiveSub.Id));
        await ctrl.ShutdownAsync();
    }

    [Fact]
    public async Task RunAutoUpdateTickAsync_CoalescedReloadFailure_RollsBackRuntimeMutationsAndRestoresCoreOnce()
    {
        const string initialActiveYaml = """
            proxies:
              - { name: "Active-Before", type: socks5, server: 127.0.0.1, port: 3301 }
            """;
        const string updatedActiveYaml = """
            proxies:
              - { name: "Active-After", type: socks5, server: 127.0.0.1, port: 3311 }
            """;
        const string initialInactiveYaml = """
            proxies:
              - { name: "Inactive-Before", type: socks5, server: 127.0.0.1, port: 3302 }
            """;
        const string updatedInactiveYaml = """
            proxies:
              - { name: "Inactive-After", type: socks5, server: 127.0.0.1, port: 3312 }
            """;

        var routes = new Dictionary<string, (int DelayMs, string StatusLine, string Body)>(StringComparer.Ordinal)
        {
            ["/sub-active"] = (20, "HTTP/1.1 200 OK", updatedActiveYaml),
            ["/sub-inactive"] = (20, "HTTP/1.1 200 OK", updatedInactiveYaml),
            ["/crs-1"] = (20, "HTTP/1.1 200 OK", "DOMAIN-SUFFIX,crs1-after.example\n"),
            ["/crs-2"] = (20, "HTTP/1.1 200 OK", "DOMAIN-SUFFIX,crs2-after.example\n"),
        };

        var dir = Path.Combine(_tempDir, "auto-update-rollback");
        var emptyBin = Path.Combine(dir, "no-bin");
        var proxy = new MockSystemProxyBackend();
        await using var apiServer = new LoopbackMockClashApiServer();
        await using var http = new RoutedDelayedLoopbackHttpServer(routes);

        var (mixedPort, _) = AllocateTwoFreePorts();
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var staleUpdatedAt = nowMs - 45 * 60_000L;

        using var ctrl = new DartController(dir, emptyBin, proxy);
        ctrl.Store.UpdateSettings(s =>
        {
            s.Language = "en";
            s.EnableTun = false;
            s.AutoSetSystemProxy = false;
            s.UseBuiltinRules = false;
            s.BlockQuic = false;
            s.MixedPort = mixedPort;
            s.ClashApiPort = apiServer.Port;
        });

        var activeSub = ctrl.Store.SaveSubscription(CreateParsedTestSub(
            "sub-active", "Active Sub", initialActiveYaml,
            url: $"http://127.0.0.1:{http.Port}/sub-active",
            autoUpdateMinutes: 30,
            updatedAt: staleUpdatedAt), makeActiveIfNone: true);
        var inactiveSub = ctrl.Store.SaveSubscription(CreateParsedTestSub(
            "sub-inactive", "Inactive Sub", initialInactiveYaml,
            url: $"http://127.0.0.1:{http.Port}/sub-inactive",
            autoUpdateMinutes: 30,
            updatedAt: staleUpdatedAt), makeActiveIfNone: false);

        for (var i = 1; i <= 2; i++)
        {
            ctrl.Store.SaveCustomRuleSet(new HydratedCustomRuleSet
            {
                Id = $"crs-{i}",
                Name = $"CRS {i}",
                Url = $"http://127.0.0.1:{http.Port}/crs-{i}",
                Target = "DIRECT",
                Enabled = true,
                AutoUpdateMinutes = 30,
                UpdatedAt = staleUpdatedAt,
                Rules = [$"DOMAIN-SUFFIX,crs{i}-before.example,DIRECT"]
            });
        }

        ctrl.AttachMockRunningCoreForTest(apiServer.Port, initTopology: true);
        var reloadAttempts = 0;
        BuiltCoreConfig? failedBuilt = null;
        BuiltCoreConfig? recoveredBuilt = null;
        ctrl.HotReloadTestHook = (_, _, built, _) =>
        {
            var attempt = Interlocked.Increment(ref reloadAttempts);
            if (attempt == 1)
            {
                failedBuilt = built;
                return Task.FromResult(false);
            }
            recoveredBuilt = built;
            return Task.FromResult(true);
        };

        await ctrl.RunAutoUpdateTickAsync();

        Assert.Equal(2, Volatile.Read(ref reloadAttempts));
        Assert.Equal(2, ctrl.Runtime.HotReloadCallCount);
        Assert.Equal(RuntimeConsistencyState.RolledBack, ctrl.ConfigApplyState);

        Assert.NotNull(failedBuilt);
        Assert.Contains("Active-After", failedBuilt!.Yaml, StringComparison.Ordinal);
        Assert.Contains("DOMAIN-SUFFIX,crs1-after.example,DIRECT", failedBuilt.Rules);
        Assert.Contains("DOMAIN-SUFFIX,crs2-after.example,DIRECT", failedBuilt.Rules);

        Assert.NotNull(recoveredBuilt);
        Assert.Contains("Active-Before", recoveredBuilt!.Yaml, StringComparison.Ordinal);
        Assert.Contains("DOMAIN-SUFFIX,crs1-before.example,DIRECT", recoveredBuilt.Rules);
        Assert.Contains("DOMAIN-SUFFIX,crs2-before.example,DIRECT", recoveredBuilt.Rules);

        var diskStore = new AppStore(dir);
        Assert.Equal(["Active-Before"], diskStore.GetSubscription(activeSub.Id)!.Nodes.Select(static n => n.Name).ToList());
        Assert.Equal(["DOMAIN-SUFFIX,crs1-before.example,DIRECT"], diskStore.GetCustomRuleSet("crs-1")!.Rules);
        Assert.Equal(["DOMAIN-SUFFIX,crs2-before.example,DIRECT"], diskStore.GetCustomRuleSet("crs-2")!.Rules);
        Assert.Equal(["Inactive-After"], diskStore.GetSubscription(inactiveSub.Id)!.Nodes.Select(static n => n.Name).ToList());
        Assert.False(ctrl.History.Has(activeSub.Id));
        Assert.True(ctrl.History.Has(inactiveSub.Id));
        await ctrl.ShutdownAsync();
    }

    [Fact]
    public async Task RunAutoUpdateTickAsync_WorkerErrorIsolationAndStoppedCore_CommitsHealthyTargetsAndMarksPendingStart()
    {
        const string initialActiveYaml = """
            proxies:
              - { name: "Active-Init", type: socks5, server: 127.0.0.1, port: 3401 }
            """;
        const string updatedActiveYaml = """
            proxies:
              - { name: "Active-OK", type: socks5, server: 127.0.0.1, port: 3411 }
            """;

        var routes = new Dictionary<string, (int DelayMs, string StatusLine, string Body)>(StringComparer.Ordinal)
        {
            ["/sub-active"] = (20, "HTTP/1.1 200 OK", updatedActiveYaml),
            ["/sub-broken"] = (20, "HTTP/1.1 500 Internal Server Error", "boom"),
            ["/crs-ok"] = (20, "HTTP/1.1 200 OK", "DOMAIN-SUFFIX,crs-ok.example\n"),
            ["/crs-broken"] = (20, "HTTP/1.1 500 Internal Server Error", "boom"),
        };

        var dir = Path.Combine(_tempDir, "auto-update-isolation-stopped");
        var emptyBin = Path.Combine(dir, "no-bin");
        var proxy = new MockSystemProxyBackend();
        await using var apiServer = new LoopbackMockClashApiServer();
        await using var http = new RoutedDelayedLoopbackHttpServer(routes);

        var (mixedPort, _) = AllocateTwoFreePorts();
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var staleUpdatedAt = nowMs - 45 * 60_000L;

        using var ctrl = new DartController(dir, emptyBin, proxy);
        ctrl.Store.UpdateSettings(s =>
        {
            s.Language = "en";
            s.EnableTun = false;
            s.AutoSetSystemProxy = false;
            s.UseBuiltinRules = false;
            s.BlockQuic = false;
            s.MixedPort = mixedPort;
            s.ClashApiPort = apiServer.Port;
        });

        var activeSub = ctrl.Store.SaveSubscription(CreateParsedTestSub(
            "sub-active", "Active Sub", initialActiveYaml,
            url: $"http://127.0.0.1:{http.Port}/sub-active",
            autoUpdateMinutes: 30,
            updatedAt: staleUpdatedAt), makeActiveIfNone: true);
        ctrl.Store.SaveSubscription(CreateParsedTestSub(
            "sub-broken", "Broken Sub", initialActiveYaml,
            url: $"http://127.0.0.1:{http.Port}/sub-broken",
            autoUpdateMinutes: 30,
            updatedAt: staleUpdatedAt), makeActiveIfNone: false);
        ctrl.Store.SaveCustomRuleSet(new HydratedCustomRuleSet
        {
            Id = "crs-ok",
            Name = "CRS OK",
            Url = $"http://127.0.0.1:{http.Port}/crs-ok",
            Target = "DIRECT",
            Enabled = true,
            AutoUpdateMinutes = 30,
            UpdatedAt = staleUpdatedAt,
            Rules = ["DOMAIN-SUFFIX,crs-old.example,DIRECT"]
        });
        ctrl.Store.SaveCustomRuleSet(new HydratedCustomRuleSet
        {
            Id = "crs-broken",
            Name = "CRS Broken",
            Url = $"http://127.0.0.1:{http.Port}/crs-broken",
            Target = "DIRECT",
            Enabled = true,
            AutoUpdateMinutes = 30,
            UpdatedAt = staleUpdatedAt,
            Rules = ["DOMAIN-SUFFIX,crs-broken-old.example,DIRECT"]
        });

        // Core is stopped (ActiveOrIntended == false): healthy targets commit, broken targets do not abort siblings
        await ctrl.RunAutoUpdateTickAsync();

        Assert.Equal(0, ctrl.Runtime.StartCallCount);
        Assert.Equal(0, ctrl.Runtime.HotReloadCallCount);
        Assert.Equal(RuntimeConsistencyState.SavedPendingStart, ctrl.ConfigApplyState);
        Assert.Equal(["Active-OK"], ctrl.Store.GetSubscription(activeSub.Id)!.Nodes.Select(static n => n.Name).ToList());
        Assert.Equal(["DOMAIN-SUFFIX,crs-ok.example,DIRECT"], ctrl.Store.GetCustomRuleSet("crs-ok")!.Rules);
        Assert.Equal(["DOMAIN-SUFFIX,crs-broken-old.example,DIRECT"], ctrl.Store.GetCustomRuleSet("crs-broken")!.Rules);
        Assert.True(ctrl.History.Has(activeSub.Id));
        await ctrl.ShutdownAsync();
    }

    [Fact]
    public async Task RunAutoUpdateTickAsync_CoalescedReloadAndRecoveryBothFail_MarksRecoveryRequired()
    {
        const string initialActiveYaml = """
            proxies:
              - { name: "Active-Pre", type: socks5, server: 127.0.0.1, port: 3501 }
            """;
        const string updatedActiveYaml = """
            proxies:
              - { name: "Active-Post", type: socks5, server: 127.0.0.1, port: 3511 }
            """;

        var routes = new Dictionary<string, (int DelayMs, string StatusLine, string Body)>(StringComparer.Ordinal)
        {
            ["/sub-active"] = (10, "HTTP/1.1 200 OK", updatedActiveYaml),
            ["/crs-1"] = (10, "HTTP/1.1 200 OK", "DOMAIN-SUFFIX,crs1-post.example\n"),
        };

        var dir = Path.Combine(_tempDir, "auto-update-recovery-required");
        var emptyBin = Path.Combine(dir, "no-bin");
        var proxy = new MockSystemProxyBackend();
        await using var apiServer = new LoopbackMockClashApiServer();
        await using var http = new RoutedDelayedLoopbackHttpServer(routes);

        var (mixedPort, _) = AllocateTwoFreePorts();
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var staleUpdatedAt = nowMs - 45 * 60_000L;

        using var ctrl = new DartController(dir, emptyBin, proxy);
        ctrl.Store.UpdateSettings(s =>
        {
            s.Language = "en";
            s.EnableTun = false;
            s.AutoSetSystemProxy = false;
            s.UseBuiltinRules = false;
            s.BlockQuic = false;
            s.MixedPort = mixedPort;
            s.ClashApiPort = apiServer.Port;
        });

        var activeSub = ctrl.Store.SaveSubscription(CreateParsedTestSub(
            "sub-active", "Active Sub", initialActiveYaml,
            url: $"http://127.0.0.1:{http.Port}/sub-active",
            autoUpdateMinutes: 30,
            updatedAt: staleUpdatedAt), makeActiveIfNone: true);
        ctrl.Store.SaveCustomRuleSet(new HydratedCustomRuleSet
        {
            Id = "crs-1",
            Name = "CRS 1",
            Url = $"http://127.0.0.1:{http.Port}/crs-1",
            Target = "DIRECT",
            Enabled = true,
            AutoUpdateMinutes = 30,
            UpdatedAt = staleUpdatedAt,
            Rules = ["DOMAIN-SUFFIX,crs1-pre.example,DIRECT"]
        });

        ctrl.AttachMockRunningCoreForTest(apiServer.Port, initTopology: true);
        ctrl.HotReloadTestHook = (_, _, _, _) => Task.FromResult(false);

        await ctrl.RunAutoUpdateTickAsync();

        Assert.Equal(2, ctrl.Runtime.HotReloadCallCount);
        Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrl.ConfigApplyState);
        Assert.Equal(CoreRuntimeState.Faulted, ctrl.RuntimeState);
        Assert.Equal(["Active-Pre"], ctrl.Store.GetSubscription(activeSub.Id)!.Nodes.Select(static n => n.Name).ToList());
        Assert.Equal(["DOMAIN-SUFFIX,crs1-pre.example,DIRECT"], ctrl.Store.GetCustomRuleSet("crs-1")!.Rules);
        await ctrl.ShutdownAsync();
    }
}
