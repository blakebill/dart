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
    public async Task R1_ApplySuccess_MustNotBlindlyCompleteUnrelatedUnverifiedPendingTransactions()
    {
        var dir = Path.Combine(_tempDir, "r1-apply-success-repro");
        using var ctrl = new DartController(dir, bundledBinDirectory: Path.Combine(_tempDir, "no-bin-r1"));
        ctrl.Store.UpdateSettings(s => { s.Language = "en"; s.EnableTun = false; s.AutoSetSystemProxy = false; });
        var sample = ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "sample",
            Name = "Sample",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "Sample-1", Type = "socks5", Server = "127.0.0.1", Port = 1081 }]
        }, makeActiveIfNone: true);
        Assert.Equal("sample", ctrl.Store.ActiveSubId);

        ctrl.AttachMockRunningCoreForTest(19090, initTopology: true);

        var protectedFilePath = Path.Combine(ctrl.Store.ProfilesDirectory, "other-protected.json");
        File.WriteAllText(protectedFilePath, """{"protected":true}""");

        var tx1 = ctrl.Transactions.Begin(
            "ActivateProfile", resourceId: "other", previousValue: "sample", targetValue: "other",
            phase: "RecoveryRequired", previousRevision: sample.ConfigHash, targetRevision: "hash-other-expected",
            requiresActiveProfile: true, failureReason: "Switch to other failed");
        var tx2 = ctrl.Transactions.Begin(
            "RestoreBackup", resourceId: "other", previousValue: "sample", targetValue: "other",
            phase: "RecoveryRequired", protectedFiles: ["other-protected.json"],
            previousRevision: sample.ConfigHash, targetRevision: "hash-backup-other",
            requiresActiveProfile: true, failureReason: "Backup restore failed");
        var tx3 = ctrl.Transactions.Begin(
            "SaveRawSubscription", resourceId: "other", previousValue: "hash-other-old", targetValue: "hash-other-new",
            phase: "RecoveryRequired", previousRevision: "hash-other-old", targetRevision: "hash-other-new",
            requiresActiveProfile: true, failureReason: "Save raw failed");
        var tx4 = ctrl.Transactions.Begin(
            "SwitchTunMode", resourceId: null, previousValue: "false", targetValue: "invalid-tun-val",
            phase: "RecoveryRequired", failureReason: "TUN switch failed");
        var tx5 = ctrl.Transactions.Begin(
            "FutureOperation", resourceId: "future-res", previousValue: "v1", targetValue: "v2",
            phase: "RecoveryRequired", failureReason: "Unsupported future op");

        ctrl.HotReloadTestHook = (_, _, _, _) => Task.FromResult(true);
        await ctrl.RetryApplyPendingConfigAsync();
        ctrl.HotReloadTestHook = null;

        var pending = ctrl.Transactions.ListPending();
        Assert.Equal(5, pending.Count);
        Assert.Contains(pending, r => r.TransactionId == tx1.TransactionId);
        Assert.Contains(pending, r => r.TransactionId == tx2.TransactionId);
        Assert.Contains(pending, r => r.TransactionId == tx3.TransactionId);
        Assert.Contains(pending, r => r.TransactionId == tx4.TransactionId);
        Assert.Contains(pending, r => r.TransactionId == tx5.TransactionId);

        Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConfigApplyState);
        Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrl.ConsistencyState);
        Assert.Equal(5, ctrl.PendingRecoveryCount);
        Assert.All(ctrl.RecoverySummary.Items, item => Assert.False(string.IsNullOrWhiteSpace(item.Reason)));
        Assert.False(ctrl.RecoverySummary.Items.Single(i => i.TransactionId == tx4.TransactionId).CanRetry);
        Assert.False(ctrl.RecoverySummary.Items.Single(i => i.TransactionId == tx5.TransactionId).CanRetry);

        var status = await ctrl.GetRuntimeStatusAsync();
        Assert.Equal("synced", status.ConfigApplyState);
        Assert.Equal("recovery-required", status.RecoveryState);
        Assert.Equal("recovery-required", status.ConsistencyState);
        Assert.Equal(5, status.PendingRecoveryCount);
        Assert.Equal(5, status.PendingRecoveryItems.Count);

        ctrl.Store.PruneOrphanPayloads();
        Assert.True(File.Exists(protectedFilePath), "Protected file referenced by pending RestoreBackup must survive PruneOrphanPayloads.");
    }

    [Fact]
    public async Task R1_MixedVerifiedAndUnverified_EdgeCases_AndRepeatedStartupApplyIdempotence()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(serverCts.Token); }
                catch { break; }
                _ = Task.Run(async () =>
                {
                    using (client)
                    await using (var stream = client.GetStream())
                    {
                        try
                        {
                            var (firstLine, _) = await ReadHttpRequestAsync(stream, serverCts.Token);
                            if (firstLine == null) return;
                            await WriteHttpJsonResponseAsync(client, stream, 204, "No Content", "", serverCts.Token);
                        }
                        catch { }
                    }
                }, CancellationToken.None);
            }
        });

        var dir = Path.Combine(_tempDir, "r1-mixed-idempotent");
        var emptyBin = Path.Combine(_tempDir, "no-bin-r1-mixed");
        try
        {
            string txVerifiedId, txSameIdWrongVerId, txDiffIdSameHashId, txTunMismatchId, txFutureId;
            using (var ctrl = new DartController(dir, bundledBinDirectory: emptyBin))
            {
                ctrl.Store.UpdateSettings(s => { s.Language = "en"; s.EnableTun = false; s.AutoSetSystemProxy = false; });
                var sample = ctrl.Store.SaveSubscription(new HydratedSubscription
                {
                    Id = "sample",
                    Name = "Sample",
                    Format = "clash",
                    Nodes = [new ProxyNode { Name = "Shared-Node", Type = "socks5", Server = "127.0.0.1", Port = 1081 }]
                }, makeActiveIfNone: true);
                var cloneSameHash = ctrl.Store.SaveSubscription(new HydratedSubscription
                {
                    Id = "other-same-hash",
                    Name = "Other Same Hash",
                    Format = "clash",
                    Nodes = [new ProxyNode { Name = "Shared-Node", Type = "socks5", Server = "127.0.0.1", Port = 1081 }]
                }, makeActiveIfNone: false);
                Assert.Equal(sample.ConfigHash, cloneSameHash.ConfigHash);

                ctrl.AttachMockRunningCoreForTest(port, initTopology: true);

                // 1 verified record + 4 distinct unverified edge-case records
                txVerifiedId = ctrl.Transactions.Begin(
                    "ActivateProfile", resourceId: "sample", previousValue: "other-same-hash", targetValue: "sample",
                    phase: "RecoveryRequired", targetRevision: sample.ConfigHash, requiresActiveProfile: true).TransactionId;
                txSameIdWrongVerId = ctrl.Transactions.Begin(
                    "ActivateProfile", resourceId: "sample", previousValue: "other-same-hash", targetValue: "sample",
                    phase: "RecoveryRequired", targetRevision: "stale-different-hash", requiresActiveProfile: true).TransactionId;
                txDiffIdSameHashId = ctrl.Transactions.Begin(
                    "ActivateProfile", resourceId: "other-same-hash", previousValue: "sample", targetValue: "other-same-hash",
                    phase: "RecoveryRequired", targetRevision: cloneSameHash.ConfigHash, requiresActiveProfile: true).TransactionId;
                txTunMismatchId = ctrl.Transactions.Begin(
                    "SwitchTunMode", resourceId: null, previousValue: "false", targetValue: "true",
                    phase: "RecoveryRequired").TransactionId;
                txFutureId = ctrl.Transactions.Begin(
                    "FutureOperation", resourceId: "future", targetValue: "sample", targetRevision: sample.ConfigHash,
                    phase: "RecoveryRequired").TransactionId;

                // First apply completes ONLY txVerifiedId; 4 unverified remain
                await ctrl.RetryApplyPendingConfigAsync(serverCts.Token);
                var after1 = ctrl.Transactions.ListPending();
                Assert.Equal(4, after1.Count);
                Assert.DoesNotContain(after1, r => r.TransactionId == txVerifiedId);
                Assert.Contains(after1, r => r.TransactionId == txSameIdWrongVerId);
                Assert.Contains(after1, r => r.TransactionId == txDiffIdSameHashId);
                Assert.Contains(after1, r => r.TransactionId == txTunMismatchId);
                Assert.Contains(after1, r => r.TransactionId == txFutureId);

                // Repeated apply + RetryApplyPendingConfigAsync are idempotent and never delete the 4 unverified records
                await ctrl.RetryApplyPendingConfigAsync(serverCts.Token);
                await ctrl.RetryApplyPendingConfigAsync(serverCts.Token);
                var afterRetry = ctrl.Transactions.ListPending();
                Assert.Equal(4, afterRetry.Count);
                Assert.All(afterRetry, static r => Assert.Equal(0, r.RetryCount));
                Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConfigApplyState);
                Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrl.ConsistencyState);
                await ctrl.ShutdownAsync();
            }

            // Two consecutive startup reconciliations preserve all 4 unverified records & zero retry increments
            for (var boot = 1; boot <= 2; boot++)
            {
                using var ctrlBoot = new DartController(dir, bundledBinDirectory: emptyBin);
                await ctrlBoot.ReconcileStartupConsistencyAsync();
                var pendingBoot = ctrlBoot.Transactions.ListPending();
                Assert.Equal(4, pendingBoot.Count);
                Assert.DoesNotContain(pendingBoot, r => r.TransactionId == txVerifiedId);
                Assert.All(pendingBoot, static r => Assert.Equal(0, r.RetryCount));
                Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrlBoot.ConsistencyState);
                Assert.Equal(4, ctrlBoot.PendingRecoveryCount);
            }
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    [Fact]
    public async Task R2_ApplySuccess_MustNotHidePendingUpdateGeoDataRecoveryBehindSynced()
    {
        var dir = Path.Combine(_tempDir, "r2-geodata-recovery-repro");
        using var ctrl = new DartController(dir, bundledBinDirectory: Path.Combine(_tempDir, "no-bin-r2"));
        ctrl.Store.UpdateSettings(s => { s.Language = "en"; s.EnableTun = false; s.AutoSetSystemProxy = false; });
        ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "sample",
            Name = "Sample",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "Sample-1", Type = "socks5", Server = "127.0.0.1", Port = 1081 }]
        }, makeActiveIfNone: true);

        ctrl.AttachMockRunningCoreForTest(19091, initTopology: true);

        FileUtils.TryDelete(ctrl.Core.FletchGeoDataPath);
        var geoTx = ctrl.Transactions.Begin(
            "UpdateGeoData", resourceId: AppConstants.FletchGeoDataFileName,
            previousValue: null, targetValue: "sha256:expected-new-fgd-digest",
            phase: "RecoveryRequired",
            targetRevision: "sha256:expected-new-fgd-digest",
            failureReason: "GeoData update failed and previous backup missing");

        ctrl.HotReloadTestHook = (_, _, _, _) => Task.FromResult(true);
        await ctrl.RetryApplyPendingConfigAsync();
        ctrl.HotReloadTestHook = null;

        var pending = ctrl.Transactions.ListPending();
        var kept = Assert.Single(pending);
        Assert.Equal(geoTx.TransactionId, kept.TransactionId);
        Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConfigApplyState);
        Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrl.ConsistencyState);
        Assert.Equal(1, ctrl.PendingRecoveryCount);

        var status = await ctrl.GetRuntimeStatusAsync();
        Assert.Equal("synced", status.ConfigApplyState);
        Assert.Equal("recovery-required", status.RecoveryState);
        Assert.Equal("recovery-required", status.ConsistencyState);
        Assert.Equal(1, status.PendingRecoveryCount);
        Assert.False(status.HasUnappliedChanges);
    }

    [Fact]
    public async Task R2_GeoDataRecovery_RestartPersistence_ConfigRetryIsolation_Completion_Faults_AndStoppedCoreGuard()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(serverCts.Token); }
                catch { break; }
                _ = Task.Run(async () =>
                {
                    using (client)
                    await using (var stream = client.GetStream())
                    {
                        try
                        {
                            var (firstLine, _) = await ReadHttpRequestAsync(stream, serverCts.Token);
                            if (firstLine == null) return;
                            await WriteHttpJsonResponseAsync(client, stream, 204, "No Content", "", serverCts.Token);
                        }
                        catch { }
                    }
                }, CancellationToken.None);
            }
        });

        var dir = Path.Combine(_tempDir, "r2-full-lifecycle");
        var emptyBin = Path.Combine(_tempDir, "no-bin-r2-full");
        var oldFgd = CreateSyntheticFgdBytes(1_700_000_001);
        var targetFgd = CreateSyntheticFgdBytes(1_700_000_999);
        var targetSha = FileUtils.Sha256Hex(targetFgd);

        try
        {
            string geoTxId;
            using (var ctrl1 = new DartController(dir, bundledBinDirectory: emptyBin))
            {
                ctrl1.Store.UpdateSettings(s => { s.Language = "en"; s.EnableTun = false; s.AutoSetSystemProxy = false; });
                ctrl1.Store.SaveSubscription(new HydratedSubscription
                {
                    Id = "sample",
                    Name = "Sample",
                    Format = "clash",
                    Nodes = [new ProxyNode { Name = "Sample-1", Type = "socks5", Server = "127.0.0.1", Port = 1081 }]
                }, makeActiveIfNone: true);

                // Even with a VALID old fletch.fgd on disk, digest mismatch must keep UpdateGeoData pending!
                File.WriteAllBytes(ctrl1.Core.FletchGeoDataPath, oldFgd);
                geoTxId = ctrl1.Transactions.Begin(
                    "UpdateGeoData", resourceId: AppConstants.FletchGeoDataFileName,
                    previousValue: FileUtils.Sha256Hex(oldFgd), targetValue: $"sha256:{targetSha}",
                    phase: "RecoveryRequired", targetRevision: $"sha256:{targetSha}",
                    failureReason: "Previous GeoData update did not reach target digest").TransactionId;

                ctrl1.AttachMockRunningCoreForTest(port, initTopology: true);
                await ctrl1.RetryApplyPendingConfigAsync(serverCts.Token);
                Assert.Equal(RuntimeConsistencyState.Synced, ctrl1.ConfigApplyState);
                Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrl1.ConsistencyState);
                Assert.Equal(1, ctrl1.PendingRecoveryCount);

                // RetryApplyPendingConfigAsync reloads config but MUST NOT clear UpdateGeoData!
                await ctrl1.RetryApplyPendingConfigAsync(serverCts.Token);
                Assert.Equal(RuntimeConsistencyState.Synced, ctrl1.ConfigApplyState);
                Assert.False(ctrl1.HasUnappliedChanges);
                Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrl1.ConsistencyState);
                Assert.Single(ctrl1.Transactions.ListPending());
                await ctrl1.ShutdownAsync();
            }

            // Survives restart & reconciles fail-closed on read/write faults
            using (var ctrl2 = new DartController(dir, bundledBinDirectory: emptyBin))
            {
                await ctrl2.ReconcileStartupConsistencyAsync();
                Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrl2.ConsistencyState);
                var kept = Assert.Single(ctrl2.Transactions.ListPending());
                Assert.Equal(geoTxId, kept.TransactionId);
                Assert.Equal(0, kept.RetryCount);

                // SimulatedReadFaultForTest -> MUST report Unknown, NEVER Healthy
                ctrl2.Transactions.SimulatedReadFaultForTest = () => new IOException("simulated read lock");
                var readFaultSnap = await ctrl2.ReconcilePendingRecoveryAsync(serverCts.Token);
                Assert.Equal(RecoveryHealthState.Unknown, readFaultSnap.State);
                Assert.Equal(RuntimeConsistencyState.Unknown, ctrl2.ConsistencyState);
                Assert.Equal("unknown", (await ctrl2.GetRuntimeStatusAsync(ct: serverCts.Token)).RecoveryState);
                ctrl2.Transactions.SimulatedReadFaultForTest = null;

                // Now place target fletch.fgd on disk, but inject SimulatedWriteFaultForTest -> MUST report Unknown & keep record!
                File.WriteAllBytes(ctrl2.Core.FletchGeoDataPath, targetFgd);
                ctrl2.Transactions.SimulatedWriteFaultForTest = () => new IOException("simulated write failure");
                var writeFaultSnap = await ctrl2.ReconcilePendingRecoveryAsync(serverCts.Token);
                Assert.Equal(RecoveryHealthState.Unknown, writeFaultSnap.State);
                Assert.Equal(RuntimeConsistencyState.Unknown, ctrl2.ConsistencyState);
                Assert.Equal(1, writeFaultSnap.PendingCount);
                Assert.Single(ctrl2.Transactions.ListPending());
                ctrl2.Transactions.SimulatedWriteFaultForTest = null;

                // Clear fault -> completing UpdateGeoData verification clears recovery to Healthy & Synced!
                var healthySnap = await ctrl2.ReconcilePendingRecoveryAsync(serverCts.Token);
                Assert.Equal(RecoveryHealthState.Healthy, healthySnap.State);
                Assert.Equal(0, healthySnap.PendingCount);
                Assert.Empty(ctrl2.Transactions.ListPending());
                Assert.Equal(RuntimeConsistencyState.Synced, ctrl2.ConsistencyState);
                var stHealthy = await ctrl2.GetRuntimeStatusAsync(ct: serverCts.Token);
                Assert.Equal("healthy", stHealthy.RecoveryState);
                Assert.Equal("synced", stHealthy.ConsistencyState);
                Assert.Equal(0, stHealthy.PendingRecoveryCount);

                // Stopped core MUST NEVER clear active-profile RecoveryRequired records!
                var sampleHash = ctrl2.Store.GetSubscriptionMetadata("sample")!.ConfigHash;
                ctrl2.Transactions.Begin("ActivateProfile", "sample", "prev", "sample", "RecoveryRequired",
                    targetRevision: sampleHash, requiresActiveProfile: true);
                ctrl2.Transactions.Begin("RestoreBackup", "sample", "prev", "sample", "RecoveryRequired",
                    targetRevision: sampleHash, requiresActiveProfile: true);
                ctrl2.Transactions.Begin("SaveRawSubscription", "sample", "prev-h", sampleHash, "RecoveryRequired",
                    targetRevision: sampleHash, requiresActiveProfile: true);
                ctrl2.Transactions.Begin("SwitchTunMode", null, "true", "false", "RecoveryRequired");

                await ctrl2.ReconcileStartupConsistencyAsync();
                Assert.Equal(4, ctrl2.Transactions.ListPending().Count);
                Assert.Equal(4, ctrl2.PendingRecoveryCount);
                Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrl2.ConsistencyState);

                var stoppedManual = await ctrl2.ReconcilePendingRecoveryAsync(serverCts.Token);
                Assert.Equal(RecoveryHealthState.RecoveryRequired, stoppedManual.State);
                Assert.Equal(4, stoppedManual.PendingCount);

                // RetryPendingRecoveryTransactionAsync on unsupported FutureOperation never clears it
                var futTx = ctrl2.Transactions.Begin("FutureOperation", "fut-1", "a", "b", "RecoveryRequired");
                var futRetrySnap = await ctrl2.RetryPendingRecoveryTransactionAsync(futTx.TransactionId, serverCts.Token);
                Assert.Equal(RecoveryHealthState.RecoveryRequired, futRetrySnap.State);
                Assert.Contains(ctrl2.Transactions.ListPending(), r => r.TransactionId == futTx.TransactionId);

                // With mock running core, RetryPendingRecoveryTransactionAsync on ActivateProfile recovers ONLY ActivateProfile (+ matching RestoreBackup/SaveRaw/SwitchTun) while keeping FutureOperation!
                ctrl2.AttachMockRunningCoreForTest(port, initTopology: true);
                var actTx = ctrl2.Transactions.ListPending().First(r => r.OperationType == "ActivateProfile");
                var actRetrySnap = await ctrl2.RetryPendingRecoveryTransactionAsync(actTx.TransactionId, serverCts.Token);
                Assert.Equal(RecoveryHealthState.RecoveryRequired, actRetrySnap.State);
                var onlyFuture = Assert.Single(ctrl2.Transactions.ListPending());
                Assert.Equal(futTx.TransactionId, onlyFuture.TransactionId);
                Assert.Equal(1, actRetrySnap.PendingCount);
                await ctrl2.ShutdownAsync();
            }

            // ShutdownAsync with unhealed proxy sets RecoveryState="recovery-required" without polluting ConfigApplyState,
            // and subsequent stopped-core ReconcilePendingRecoveryAsync clears RecoveryRequired cleanly to Synced/healthy
            var proxyDir = Path.Combine(_tempDir, "r2-shutdown-proxy-recovery");
            var origProxy = new ProxyRegistrySnapshot
            {
                Enable = new() { Exists = true, Value = "1" },
                Server = new() { Exists = true, Value = "corp-orig:8080" },
                Override = new() { Exists = true, Value = "<local>" }
            };
            var proxyBackend = new MockSystemProxyBackend(new ProxyRegistrySnapshot
            {
                Enable = new() { Exists = true, Value = "1" },
                Server = new() { Exists = true, Value = "127.0.0.1:7890" },
                Override = new() { Exists = true, Value = AppConstants.DefaultProxyBypass }
            })
            {
                FailRestore = true,
                FailDisable = true
            };
            using (var ctrlShutdown = new DartController(proxyDir, bundledBinDirectory: emptyBin, proxyBackend: proxyBackend))
            {
                ctrlShutdown.Store.UpdateSettings(s => s.Language = "en");
                ctrlShutdown.Store.SetSystemProxyOwnership("127.0.0.1:7890", origProxy);

                await ctrlShutdown.ShutdownAsync();
                Assert.True(ctrlShutdown.SystemProxy.HasPendingUnrestoredOwnership);
                Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrlShutdown.ConsistencyState);
                Assert.Equal(RuntimeConsistencyState.Synced, ctrlShutdown.ConfigApplyState);
                var stAfterShutdown = await ctrlShutdown.GetRuntimeStatusAsync();
                Assert.Equal("recovery-required", stAfterShutdown.RecoveryState);
                Assert.Equal("synced", stAfterShutdown.ConfigApplyState);
                Assert.Equal("recovery-required", stAfterShutdown.ConsistencyState);
            }
            proxyBackend.FailRestore = false;
            proxyBackend.FailDisable = false;
            using (var ctrlHealed = new DartController(proxyDir, bundledBinDirectory: emptyBin, proxyBackend: proxyBackend))
            {
                ctrlHealed.Store.UpdateSettings(s => s.Language = "en");
                ctrlHealed.ApplyTracker.SetState(RuntimeConsistencyState.RecoveryRequired, null);
                Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrlHealed.ConfigApplyState);

                var healedSnap = await ctrlHealed.ReconcilePendingRecoveryAsync(serverCts.Token);
                Assert.Equal(RecoveryHealthState.Healthy, healedSnap.State);
                Assert.False(ctrlHealed.SystemProxy.HasPendingUnrestoredOwnership);
                Assert.Equal(RuntimeConsistencyState.Synced, ctrlHealed.ConfigApplyState);
                Assert.Equal(RuntimeConsistencyState.Synced, ctrlHealed.ConsistencyState);
                var stHealed = await ctrlHealed.GetRuntimeStatusAsync(ct: serverCts.Token);
                Assert.Equal("healthy", stHealed.RecoveryState);
                Assert.Equal("synced", stHealed.ConfigApplyState);
                Assert.Equal("synced", stHealed.ConsistencyState);
            }
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    [Fact]
    public void R3_ConfigApplyTracker_PureSnapshots_GenerationAndSequenceGuards_AndLivePatchIsolation()
    {
        var srcSettings = new AppSettings { ClashMode = "rule", EnableTun = false, LogLevel = "info", Theme = "light", Language = "en" };
        var srcPin = new ManagedNodeOverride { ProfileId = "prof-a", Group = AppConstants.SmartGroup, Name = "Node-1" };
        var srcFallback = new List<FallbackNodeEntry> { new() { Name = "Node-1" } };
        var srcRuleSets = new List<EnabledRuleSetStamp> { new("crs-1", 1, 1, "proxy") };

        var snap1 = ConfigInputSnapshot.Create(
            "prof-a", "hash-a", srcFallback, customNodesVersion: 1, localRulesRevision: 1,
            srcRuleSets, srcSettings, "Node-1", srcPin);

        // 1. Snapshot immutability: mutating caller inputs MUST NOT alter frozen snapshot or fingerprint
        srcSettings.ClashMode = "global";
        srcPin.Name = "Mutated";
        srcFallback.Add(new FallbackNodeEntry { Name = "Node-2" });
        srcRuleSets.Add(new EnabledRuleSetStamp("crs-2", 2, 1, "direct"));
        Assert.Equal("rule", snap1.SettingsSnapshot.ClashMode);
        Assert.Equal("Node-1", snap1.NodeOverride?.Name);
        Assert.Single(snap1.FallbackNodes);
        Assert.Single(snap1.EnabledRuleSets);

        // 2. UI-only settings changes MUST NOT alter fingerprint or bump DesiredConfigVersion
        var tracker = new ConfigApplyTracker(snap1);
        var uiOnly = snap1.WithMutatedFields(mutateSettings: s =>
        {
            s.Language = "zh";
            s.Theme = "dark";
            s.Notifications = false;
            s.AutoLaunch = true;
            s.SilentStart = true;
            s.AutoSetSystemProxy = false;
            return s;
        });
        Assert.Equal(snap1.Fingerprint, uiOnly.Fingerprint);
        Assert.Equal(1L, tracker.SyncDesired(uiOnly).Version);

        // 3. v10 vs v11 interleaving: confirming v10 ticket when Store is already at v11 -> SavedNotApplied (Applied=v10, Desired=v11)
        var snapV10 = ConfigInputSnapshot.Create(
            "prof-a", "hash-a", snap1.FallbackNodes, customNodesVersion: 1, localRulesRevision: 2,
            snap1.EnabledRuleSets, snap1.SettingsSnapshot, "Node-1", snap1.NodeOverride);
        var (stampedV10, v10) = tracker.SyncDesired(snapV10);
        Assert.Equal(2L, v10);
        var ticketV10 = tracker.CreateTicket(stampedV10, null, targetCoreGen: 1);

        var snapV11 = ConfigInputSnapshot.Create(
            "prof-b", "hash-b", snap1.FallbackNodes, customNodesVersion: 2, localRulesRevision: 3,
            snap1.EnabledRuleSets, new AppSettings { ClashMode = "global", EnableTun = true }, "Node-2", null);
        var (stampedV11, v11) = tracker.SyncDesired(snapV11);
        Assert.Equal(3L, v11);

        Assert.True(tracker.TryConfirmApplied(ticketV10, currentCoreGen: 1, stampedV11, isEn: true, out var st10, out var matched10));
        Assert.False(matched10);
        Assert.Equal(RuntimeConsistencyState.SavedNotApplied, st10.State);
        Assert.Equal(v10, st10.AppliedVersion);
        Assert.Equal(v11, st10.DesiredVersion);
        Assert.True(st10.HasUnappliedChanges);
        // Applied metadata MUST come strictly from ticketV10.InputSnapshot, NEVER from stampedV11
        Assert.Equal("prof-a", st10.AppliedProfileId);
        Assert.Equal("hash-a", st10.AppliedConfigHash);
        Assert.Equal("rule", st10.AppliedClashMode);
        Assert.Equal("Node-1", st10.AppliedSelectedNode);
        Assert.Equal(false, st10.AppliedEnableTun);

        // 4. Live patch isolation: patching ClashMode & SelectedNode while localRulesRevision/profile differ keeps SavedNotApplied
        var desiredAfterLive = stampedV11.WithMutatedFields(
            mutateSettings: s => { s.ClashMode = "direct"; return s; }, selectedNode: "Node-Live");
        Assert.True(tracker.TryConfirmLivePatch(
            expectedCoreGen: 1, currentCoreGen: 1,
            mutateSingleField: s => s.WithMutatedFields(mutateSettings: cfg => { cfg.ClashMode = "direct"; return cfg; }),
            desiredAfterLive, isEn: true, out var stLiveMode));
        Assert.Equal("direct", stLiveMode.AppliedClashMode);
        Assert.Equal(RuntimeConsistencyState.SavedNotApplied, stLiveMode.State);
        Assert.Equal(v10, stLiveMode.AppliedVersion);
        Assert.True(stLiveMode.HasUnappliedChanges);

        Assert.True(tracker.TryConfirmLivePatch(
            expectedCoreGen: 1, currentCoreGen: 1,
            mutateSingleField: s => s.WithMutatedFields(selectedNode: "Node-Live"),
            desiredAfterLive, isEn: true, out var stLiveNode));
        Assert.Equal("Node-Live", stLiveNode.AppliedSelectedNode);
        Assert.Equal(RuntimeConsistencyState.SavedNotApplied, stLiveNode.State);
        Assert.Equal(v10, stLiveNode.AppliedVersion);
        Assert.True(stLiveNode.HasUnappliedChanges);

        // Live patch with stale CoreGeneration is rejected
        Assert.False(tracker.TryConfirmLivePatch(
            expectedCoreGen: 1, currentCoreGen: 2,
            mutateSingleField: s => s.WithMutatedFields(selectedNode: "Stale-Gen-Node"),
            desiredAfterLive, isEn: true, out _));
        Assert.Equal("Node-Live", tracker.AppliedSelectedNode);

        // 5. Sequence & CoreGeneration guards on TryConfirmApplied and TryRecordFailure
        var (latestDesired, latestVer) = tracker.SyncDesired(desiredAfterLive);
        var ticketOldSeq = tracker.CreateTicket(stampedV10, null, targetCoreGen: 2);
        var ticketNewGen2 = tracker.CreateTicket(latestDesired, null, targetCoreGen: 2);
        Assert.True(ticketNewGen2.RequestSeq > ticketOldSeq.RequestSeq);

        Assert.True(tracker.TryConfirmApplied(ticketNewGen2, currentCoreGen: 2, latestDesired, isEn: true, out var stGen2, out var matchedGen2));
        Assert.True(matchedGen2);
        Assert.Equal(RuntimeConsistencyState.Synced, stGen2.State);
        Assert.Equal(latestVer, stGen2.AppliedVersion);
        Assert.False(stGen2.HasUnappliedChanges);

        // Late older RequestSeq success AND failure are rejected
        Assert.False(tracker.TryConfirmApplied(ticketOldSeq, currentCoreGen: 2, latestDesired, isEn: true, out _, out _));
        Assert.False(tracker.TryRecordFailure(ticketOldSeq.RequestSeq, 2, 2, true, true, "stale seq fail", latestDesired, true));
        Assert.Equal(RuntimeConsistencyState.Synced, tracker.State);

        // Pre-restart TargetCoreGeneration (G1 when current is G2) is rejected EVEN with a higher RequestSeq!
        var ticketPreRestartHigherSeq = tracker.CreateTicket(stampedV10, null, targetCoreGen: 1);
        Assert.True(ticketPreRestartHigherSeq.RequestSeq > ticketNewGen2.RequestSeq);
        Assert.False(tracker.TryConfirmApplied(ticketPreRestartHigherSeq, currentCoreGen: 2, latestDesired, isEn: true, out _, out _));
        Assert.False(tracker.TryRecordFailure(ticketPreRestartHigherSeq.RequestSeq, 1, 2, true, true, "pre-restart fail", latestDesired, true));
        Assert.Equal(RuntimeConsistencyState.Synced, tracker.State);
        Assert.Equal("prof-b", tracker.AppliedProfileId);

        // Clean live patch when synced converges to Synced and advances AppliedVersion == DesiredVersion
        var syncedLiveDesired = latestDesired.WithMutatedFields(mutateSettings: s => { s.ClashMode = "rule"; return s; });
        Assert.True(tracker.TryConfirmLivePatch(
            expectedCoreGen: 2, currentCoreGen: 2,
            mutateSingleField: s => s.WithMutatedFields(mutateSettings: cfg => { cfg.ClashMode = "rule"; return cfg; }),
            syncedLiveDesired, isEn: true, out var stSyncedLive));
        Assert.Equal(RuntimeConsistencyState.Synced, stSyncedLive.State);
        Assert.Equal(stSyncedLive.DesiredVersion, stSyncedLive.AppliedVersion);
        Assert.False(stSyncedLive.HasUnappliedChanges);

        // 6. ClearApplied resets applied fields without resetting DesiredConfigVersion or LastConfirmedApplySeq monotonicity
        var desBeforeClear = tracker.DesiredConfigVersion;
        var seqBeforeClear = tracker.LastConfirmedApplySeq;
        tracker.ClearApplied();
        Assert.Null(tracker.AppliedSnapshot);
        Assert.Equal(0L, tracker.AppliedConfigVersion);
        Assert.Null(tracker.AppliedProfileId);
        Assert.Equal(desBeforeClear, tracker.DesiredConfigVersion);
        Assert.Equal(seqBeforeClear, tracker.LastConfirmedApplySeq);
    }

    [Fact]
    public async Task R3_AsyncBarrier_V10V11Interleaving_AndCandidateApplyPaths_CatchConcurrentWritesAsSavedNotApplied()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(25));

        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(serverCts.Token); }
                catch { break; }
                _ = Task.Run(async () =>
                {
                    using (client)
                    await using (var stream = client.GetStream())
                    {
                        try
                        {
                            var (firstLine, _) = await ReadHttpRequestAsync(stream, serverCts.Token);
                            if (firstLine == null) return;
                            await WriteHttpJsonResponseAsync(client, stream, 204, "No Content", "", serverCts.Token);
                        }
                        catch { }
                    }
                }, CancellationToken.None);
            }
        });

        var dir = Path.Combine(_tempDir, "r3-async-barrier-interleaving");
        try
        {
            using var ctrl = new DartController(dir, bundledBinDirectory: Path.Combine(_tempDir, "no-bin-r3-barrier"));
            ctrl.Store.UpdateSettings(s => { s.Language = "en"; s.EnableTun = false; s.AutoSetSystemProxy = false; });
            var subA = ctrl.Store.SaveSubscription(new HydratedSubscription
            {
                Id = "r3-sub-a",
                Name = "Sub A",
                Format = "clash",
                Nodes = [new ProxyNode { Name = "A-Node-1", Type = "socks5", Server = "127.0.0.1", Port = 1081 }]
            }, makeActiveIfNone: true);
            var subB = ctrl.Store.SaveSubscription(new HydratedSubscription
            {
                Id = "r3-sub-b",
                Name = "Sub B",
                Format = "clash",
                Nodes = [new ProxyNode { Name = "B-Node-1", Type = "socks5", Server = "127.0.0.1", Port = 1082 }]
            }, makeActiveIfNone: false);

            ctrl.AttachMockRunningCoreForTest(port, initTopology: true);
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConfigApplyState);

            // 1. Deterministic async-barrier v10/v11 interleaving via BeforeConfirmAppliedHookForTest
            ctrl.Store.ApplyQuickLocalRule("domain_suffix", "v10-barrier.example", "direct", isEn: true);
            var v10 = ctrl.DesiredConfigVersion;

            var v10Paused = new TaskCompletionSource<ConfigApplyTicket>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseV10 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ctrl.BeforeConfirmAppliedHookForTest = async (ticket, ct) =>
            {
                v10Paused.TrySetResult(ticket);
                await releaseV10.Task.WaitAsync(ct);
            };

            var applyV10Task = ctrl.RestartCoreIfRunningAsync(serverCts.Token);
            var pausedTicket = await v10Paused.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(v10, pausedTicket.InputSnapshot.SourceDesiredVersion);

            // Mutate Store to v11 while v10 is paused right before confirmation
            ctrl.Store.ApplyQuickLocalRule("domain_suffix", "v11-barrier.example", "reject", isEn: true);
            var v11 = ctrl.DesiredConfigVersion;
            Assert.Equal(v10 + 1, v11);

            releaseV10.TrySetResult();
            await applyV10Task;
            ctrl.BeforeConfirmAppliedHookForTest = null;

            Assert.Equal(v10, ctrl.AppliedConfigVersion);
            Assert.Equal(v11, ctrl.DesiredConfigVersion);
            Assert.Equal(RuntimeConsistencyState.SavedNotApplied, ctrl.ConfigApplyState);
            Assert.True(ctrl.HasUnappliedChanges);

            // Both sync atomic snapshot and async status report identical coherent state
            var syncSnap = ctrl.CaptureRuntimeStatusSnapshotSync();
            var asyncSnap = await ctrl.GetRuntimeStatusAsync(ct: serverCts.Token);
            Assert.Equal("saved-not-applied", syncSnap.ConfigApplyState);
            Assert.Equal(v10, syncSnap.AppliedConfigVersion);
            Assert.Equal(v11, syncSnap.DesiredConfigVersion);
            Assert.True(syncSnap.HasUnappliedChanges);
            Assert.Equal(syncSnap.ConfigApplyState, asyncSnap.ConfigApplyState);
            Assert.Equal(syncSnap.AppliedConfigVersion, asyncSnap.AppliedConfigVersion);
            Assert.Equal(syncSnap.DesiredConfigVersion, asyncSnap.DesiredConfigVersion);

            // UI-only mutation during v11 retry barrier MUST NOT falsely trigger SavedNotApplied
            var uiPaused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseUi = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ctrl.BeforeConfirmAppliedHookForTest = async (_, ct) =>
            {
                uiPaused.TrySetResult();
                await releaseUi.Task.WaitAsync(ct);
            };
            var retryV11Task = ctrl.RetryApplyPendingConfigAsync(serverCts.Token);
            await uiPaused.Task.WaitAsync(TimeSpan.FromSeconds(5));
            ctrl.Store.UpdateSettings(s => { s.Theme = "dark"; s.Notifications = false; s.AutoLaunch = true; s.SilentStart = true; });
            releaseUi.TrySetResult();
            await retryV11Task;
            ctrl.BeforeConfirmAppliedHookForTest = null;
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConfigApplyState);
            Assert.Equal(v11, ctrl.AppliedConfigVersion);
            Assert.Equal(v11, ctrl.DesiredConfigVersion);
            Assert.False(ctrl.HasUnappliedChanges);

            // 2. Candidate path A: ActivateSubscriptionAsync(subB) paused mid-reload while concurrent local rule commits
            var actEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseAct = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ctrl.HotReloadTestHook = async (_, _, _, ct) =>
            {
                actEntered.TrySetResult();
                await releaseAct.Task.WaitAsync(ct);
                return true;
            };
            var actTask = ctrl.ActivateSubscriptionAsync(subB.Id, serverCts.Token);
            await actEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            ctrl.Store.ApplyQuickLocalRule("domain_suffix", "concurrent-activate.example", "direct", isEn: true);
            releaseAct.TrySetResult();
            await actTask;
            ctrl.HotReloadTestHook = null;

            Assert.Equal(subB.Id, ctrl.Store.ActiveSubId);
            Assert.Equal(subB.Id, ctrl.AppliedProfileId);
            Assert.Equal(subB.ConfigHash, ctrl.AppliedConfigHash);
            Assert.Equal(RuntimeConsistencyState.SavedNotApplied, ctrl.ConfigApplyState);
            Assert.True(ctrl.HasUnappliedChanges);
            Assert.True(ctrl.AppliedConfigVersion < ctrl.DesiredConfigVersion);

            await ctrl.RetryApplyPendingConfigAsync(serverCts.Token);
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConfigApplyState);
            Assert.False(ctrl.HasUnappliedChanges);

            // 3. Candidate path B: SaveRawSubscriptionContentAsync paused mid-reload while concurrent custom node commits
            const string editedYaml = """
                proxies:
                  - name: B-Node-Edited
                    type: socks5
                    server: 127.0.0.1
                    port: 1083
                """;
            var rawEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseRaw = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ctrl.HotReloadTestHook = async (_, _, _, ct) =>
            {
                rawEntered.TrySetResult();
                await releaseRaw.Task.WaitAsync(ct);
                return true;
            };
            var rawTask = ctrl.SaveRawSubscriptionContentAsync(subB.Id, editedYaml, serverCts.Token);
            await rawEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            ctrl.Store.SaveCustomNode(new CustomNodeRecord
            {
                Id = "concurrent-raw-custom",
                Enabled = true,
                Node = new ProxyNode { Name = "Custom-During-Raw", Type = "socks5", Server = "127.0.0.1", Port = 1099 }
            });
            releaseRaw.TrySetResult();
            var savedRaw = await rawTask;
            ctrl.HotReloadTestHook = null;

            Assert.Equal(subB.Id, ctrl.AppliedProfileId);
            Assert.Equal(savedRaw.ConfigHash, ctrl.AppliedConfigHash);
            Assert.Equal(RuntimeConsistencyState.SavedNotApplied, ctrl.ConfigApplyState);
            Assert.True(ctrl.HasUnappliedChanges);
            Assert.True(ctrl.AppliedConfigVersion < ctrl.DesiredConfigVersion);

            await ctrl.RetryApplyPendingConfigAsync(serverCts.Token);
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConfigApplyState);
            Assert.False(ctrl.HasUnappliedChanges);

            // 4. Candidate path C: SetClashModeAsync("block") paused mid-reload while concurrent local rule commits
            var blockEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseBlock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ctrl.HotReloadTestHook = async (_, _, _, ct) =>
            {
                blockEntered.TrySetResult();
                await releaseBlock.Task.WaitAsync(ct);
                return true;
            };
            var blockTask = ctrl.SetClashModeAsync("block", serverCts.Token);
            await blockEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            ctrl.Store.ApplyQuickLocalRule("domain_suffix", "concurrent-block.example", "reject", isEn: true);
            releaseBlock.TrySetResult();
            await blockTask;
            ctrl.HotReloadTestHook = null;

            Assert.Equal("block", ctrl.Store.CurrentClashMode);
            Assert.Equal("block", ctrl.AppliedClashMode);
            Assert.Equal(RuntimeConsistencyState.SavedNotApplied, ctrl.ConfigApplyState);
            Assert.True(ctrl.HasUnappliedChanges);
            Assert.True(ctrl.AppliedConfigVersion < ctrl.DesiredConfigVersion);

            await ctrl.RetryApplyPendingConfigAsync(serverCts.Token);
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConfigApplyState);
            Assert.Equal(ctrl.DesiredConfigVersion, ctrl.AppliedConfigVersion);
            Assert.False(ctrl.HasUnappliedChanges);
            Assert.Equal(subA.Id, ctrl.Store.ListSubscriptions().First(s => s.Id == subA.Id).Id);
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    [Fact]
    public async Task R3_LaneSerializationVsStoreInterleaving_PreRestartGenerationGuard_AndOutOfOrderRejection()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(25));

        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(serverCts.Token); }
                catch { break; }
                _ = Task.Run(async () =>
                {
                    using (client)
                    await using (var stream = client.GetStream())
                    {
                        try
                        {
                            var (firstLine, _) = await ReadHttpRequestAsync(stream, serverCts.Token);
                            if (firstLine == null) return;
                            await WriteHttpJsonResponseAsync(client, stream, 204, "No Content", "", serverCts.Token);
                        }
                        catch { }
                    }
                }, CancellationToken.None);
            }
        });

        var dir = Path.Combine(_tempDir, "r3-lane-vs-store-and-gen-guard");
        try
        {
            using var ctrl = new DartController(dir, bundledBinDirectory: Path.Combine(_tempDir, "no-bin-r3-lane"));
            ctrl.Store.UpdateSettings(s => { s.Language = "en"; s.EnableTun = false; s.AutoSetSystemProxy = false; });
            var subA = ctrl.Store.SaveSubscription(new HydratedSubscription
            {
                Id = "lane-sub-a",
                Name = "Lane A",
                Format = "clash",
                Nodes = [new ProxyNode { Name = "Lane-A-1", Type = "socks5", Server = "127.0.0.1", Port = 1081 }]
            }, makeActiveIfNone: true);
            var subB = ctrl.Store.SaveSubscription(new HydratedSubscription
            {
                Id = "lane-sub-b",
                Name = "Lane B",
                Format = "clash",
                Nodes = [new ProxyNode { Name = "Lane-B-1", Type = "socks5", Server = "127.0.0.1", Port = 1082 }]
            }, makeActiveIfNone: false);
            var subC = ctrl.Store.SaveSubscription(new HydratedSubscription
            {
                Id = "lane-sub-c",
                Name = "Lane C",
                Format = "clash",
                Nodes = [new ProxyNode { Name = "Lane-C-1", Type = "socks5", Server = "127.0.0.1", Port = 1083 }]
            }, makeActiveIfNone: false);

            ctrl.AttachMockRunningCoreForTest(port, initTopology: true);

            // 1. Serialization/superseding proof on CoreLifecycleLane: Activate(subC) supersedes in-flight Activate(subB)
            var activeReloads = 0;
            var maxConcurrentReloads = 0;
            var subBEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var subBCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ctrl.HotReloadTestHook = async (prof, _, _, ct) =>
            {
                var cur = Interlocked.Increment(ref activeReloads);
                int prevMax;
                do { prevMax = Volatile.Read(ref maxConcurrentReloads); }
                while (cur > prevMax && Interlocked.CompareExchange(ref maxConcurrentReloads, cur, prevMax) != prevMax);
                try
                {
                    if (prof.Id == subB.Id)
                    {
                        subBEntered.TrySetResult();
                        try { await Task.Delay(Timeout.Infinite, ct); }
                        catch (OperationCanceledException)
                        {
                            subBCancelled.TrySetResult();
                            throw;
                        }
                    }
                    return true;
                }
                finally { Interlocked.Decrement(ref activeReloads); }
            };

            var activateBTask = ctrl.ActivateSubscriptionAsync(subB.Id, serverCts.Token);
            await subBEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var activateCTask = ctrl.ActivateSubscriptionAsync(subC.Id, serverCts.Token);

            await subBCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var bEx = await Assert.ThrowsAnyAsync<Exception>(() => activateBTask);
            Assert.True(bEx is OperationSupersededException or OperationCanceledException, $"Unexpected exception: {bEx}");
            await activateCTask;
            ctrl.HotReloadTestHook = null;

            Assert.Equal(1, Volatile.Read(ref maxConcurrentReloads));
            Assert.Equal(subC.Id, ctrl.Store.ActiveSubId);
            Assert.Equal(subC.Id, ctrl.AppliedProfileId);
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConfigApplyState);

            // 2. Interleaving proof: save-first Store write does NOT block on CoreLifecycleLane and is caught as SavedNotApplied
            var reloadPaused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseReload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ctrl.HotReloadTestHook = async (_, _, _, ct) =>
            {
                reloadPaused.TrySetResult();
                await releaseReload.Task.WaitAsync(ct);
                return true;
            };
            var reloadTask = ctrl.RestartCoreIfRunningAsync(serverCts.Token);
            await reloadPaused.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var savedInterleaved = ctrl.Store.SaveLocalRule(new LocalRuleRecord
            {
                Id = "interleaved-rule",
                Name = "Interleaved",
                Mode = "structured",
                MatchType = "domain_suffix",
                Target = "direct",
                Values = ["interleaved.example"],
                Enabled = true
            });
            Assert.NotNull(savedInterleaved);
            releaseReload.TrySetResult();
            await reloadTask;
            ctrl.HotReloadTestHook = null;

            Assert.Equal(RuntimeConsistencyState.SavedNotApplied, ctrl.ConfigApplyState);
            Assert.True(ctrl.HasUnappliedChanges);
            Assert.True(ctrl.AppliedConfigVersion < ctrl.DesiredConfigVersion);

            await ctrl.RetryApplyPendingConfigAsync(serverCts.Token);
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConfigApplyState);

            // 3. Pre-restart CoreGeneration guard: callback captured on G1 CANNOT overwrite G2 after restart
            ctrl.Store.ApplyQuickLocalRule("domain_suffix", "gen1-pending.example", "direct", isEn: true);
            var gen1 = ctrl.CurrentCoreGeneration;
            var g1BarrierHit = new TaskCompletionSource<ConfigApplyTicket>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseG1Barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ctrl.BeforeConfirmAppliedHookForTest = async (ticket, ct) =>
            {
                g1BarrierHit.TrySetResult(ticket);
                await releaseG1Barrier.Task.WaitAsync(ct);
            };

            var g1ReloadTask = ctrl.RestartCoreIfRunningAsync(serverCts.Token);
            var g1Ticket = await g1BarrierHit.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(gen1, g1Ticket.TargetCoreGeneration);

            // Simulate kernel restart into G2 (new rule + new core generation G2 confirmed Synced)
            ctrl.Store.ApplyQuickLocalRule("domain_suffix", "gen2-confirmed.example", "proxy", isEn: true);
            ctrl.AttachMockRunningCoreForTest(port, initTopology: true);
            var gen2 = ctrl.CurrentCoreGeneration;
            var g2AppliedVer = ctrl.AppliedConfigVersion;
            Assert.True(gen2 > gen1);
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConfigApplyState);
            Assert.Equal(ctrl.DesiredConfigVersion, g2AppliedVer);

            // Release late G1 confirmation -> rejected by CoreGeneration guard, G2 stays Synced!
            releaseG1Barrier.TrySetResult();
            await g1ReloadTask;
            ctrl.BeforeConfirmAppliedHookForTest = null;

            Assert.Equal(gen2, ctrl.CurrentCoreGeneration);
            Assert.Equal(g2AppliedVer, ctrl.AppliedConfigVersion);
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConfigApplyState);
            Assert.False(ctrl.HasUnappliedChanges);

            // Explicit G1 ticket & G1 failure & out-of-order seq rejection
            var (curSnap, _) = ctrl.ApplyTracker.SyncDesired(ctrl.CaptureCurrentDesiredSnapshot());
            var staleGen1Ticket = ctrl.ApplyTracker.CreateTicket(curSnap, ctrl.GetEffectiveActiveProfile(), gen1);
            Assert.False(ctrl.ApplyTracker.TryConfirmApplied(
                staleGen1Ticket, ctrl.CurrentCoreGeneration, ctrl.CaptureCurrentDesiredSnapshot(), isEn: true, out _, out _));
            Assert.False(ctrl.ApplyTracker.TryRecordFailure(
                staleGen1Ticket.RequestSeq, gen1, ctrl.CurrentCoreGeneration, ctrl.Runtime.IsCoreRunning,
                isUnknown: true, "late G1 fail", ctrl.CaptureCurrentDesiredSnapshot(), isEn: true));
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConfigApplyState);
            Assert.Null(ctrl.LastConfigApplyMessage);
            Assert.Equal(subA.Id, ctrl.Store.ListSubscriptions().First(s => s.Id == subA.Id).Id);
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    [Fact]
    public async Task R3_LivePatchIsolation_AndAllSixPaths_ModeNodeRuleReloadSwitchAndRollback()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var failAllReloads = 0;
        var failNextReloadOnce = 0;

        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(serverCts.Token); }
                catch { break; }
                _ = Task.Run(async () =>
                {
                    using (client)
                    await using (var stream = client.GetStream())
                    {
                        try
                        {
                            var (firstLine, _) = await ReadHttpRequestAsync(stream, serverCts.Token);
                            if (firstLine == null) return;
                            if (firstLine.StartsWith("PUT /configs?force=true ", StringComparison.Ordinal))
                            {
                                if (Volatile.Read(ref failAllReloads) == 1
                                    || Interlocked.Exchange(ref failNextReloadOnce, 0) == 1)
                                {
                                    await WriteHttpJsonResponseAsync(
                                        client, stream, 500, "Internal Server Error", """{"message":"mock-500"}""", serverCts.Token);
                                    return;
                                }
                            }
                            await WriteHttpJsonResponseAsync(client, stream, 204, "No Content", "", serverCts.Token);
                        }
                        catch { }
                    }
                }, CancellationToken.None);
            }
        });

        var dir = Path.Combine(_tempDir, "r3-live-patch-and-six-paths");
        try
        {
            using var ctrl = new DartController(dir, bundledBinDirectory: Path.Combine(_tempDir, "no-bin-r3-6paths"));
            ctrl.Store.UpdateSettings(s => { s.Language = "en"; s.EnableTun = false; s.AutoSetSystemProxy = false; s.ClashMode = "rule"; });
            var subA = ctrl.Store.SaveSubscription(new HydratedSubscription
            {
                Id = "six-sub-a",
                Name = "Six A",
                Format = "clash",
                Nodes =
                [
                    new ProxyNode { Name = "Node-A", Type = "socks5", Server = "127.0.0.1", Port = 1081 },
                    new ProxyNode { Name = "Node-B", Type = "socks5", Server = "127.0.0.1", Port = 1082 }
                ]
            }, makeActiveIfNone: true);
            var subB = ctrl.Store.SaveSubscription(new HydratedSubscription
            {
                Id = "six-sub-b",
                Name = "Six B",
                Format = "clash",
                Nodes = [new ProxyNode { Name = "Node-B1", Type = "socks5", Server = "127.0.0.1", Port = 1083 }]
            }, makeActiveIfNone: false);

            ctrl.AttachMockRunningCoreForTest(port, initTopology: true);
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConfigApplyState);
            var appliedBase = ctrl.AppliedConfigVersion;

            // Path 1 (Rule edit failed reload -> SavedNotApplied)
            Volatile.Write(ref failAllReloads, 1);
            await ctrl.AddQuickLocalRuleAsync("domain_suffix", "pending-rule.example", "direct", serverCts.Token);
            Assert.Equal(RuntimeConsistencyState.SavedNotApplied, ctrl.ConfigApplyState);
            Assert.True(ctrl.HasUnappliedChanges);
            Assert.Equal(appliedBase, ctrl.AppliedConfigVersion);
            Assert.True(ctrl.DesiredConfigVersion > appliedBase);

            // Path 2 (Live mode switch MUST NOT confirm the unapplied local rule!)
            await ctrl.SetClashModeAsync("global", serverCts.Token);
            Assert.Equal("global", ctrl.Store.CurrentClashMode);
            Assert.Equal("global", ctrl.AppliedClashMode);
            Assert.Equal(RuntimeConsistencyState.SavedNotApplied, ctrl.ConfigApplyState);
            Assert.True(ctrl.HasUnappliedChanges);
            Assert.Equal(appliedBase, ctrl.AppliedConfigVersion);
            Assert.True(ctrl.DesiredConfigVersion > appliedBase);

            // Path 3 (Live node switch MUST NOT confirm the unapplied local rule!)
            await ctrl.SelectNodeAsync("Node-B", serverCts.Token);
            Assert.Equal("Node-B", ctrl.Store.SelectedNode);
            Assert.Equal("Node-B", ctrl.AppliedSelectedNode);
            Assert.Equal(RuntimeConsistencyState.SavedNotApplied, ctrl.ConfigApplyState);
            Assert.True(ctrl.HasUnappliedChanges);
            Assert.Equal(appliedBase, ctrl.AppliedConfigVersion);
            Assert.True(ctrl.DesiredConfigVersion > appliedBase);

            // Live log-level patch also stays isolated from the unapplied local rule
            await ctrl.SetLogLevelAsync("debug", serverCts.Token);
            Assert.Equal(RuntimeConsistencyState.SavedNotApplied, ctrl.ConfigApplyState);
            Assert.True(ctrl.HasUnappliedChanges);
            Assert.Equal(appliedBase, ctrl.AppliedConfigVersion);

            // Path 4 (Full reload reconciles all pending edits cleanly to Synced)
            Volatile.Write(ref failAllReloads, 0);
            await ctrl.RetryApplyPendingConfigAsync(serverCts.Token);
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConfigApplyState);
            Assert.False(ctrl.HasUnappliedChanges);
            Assert.Equal(ctrl.DesiredConfigVersion, ctrl.AppliedConfigVersion);
            Assert.Equal("global", ctrl.AppliedClashMode);
            Assert.Equal("Node-B", ctrl.AppliedSelectedNode);

            // Live mode & node switches when already Synced advance AppliedConfigVersion == DesiredConfigVersion
            await ctrl.SetClashModeAsync("rule", serverCts.Token);
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConfigApplyState);
            Assert.Equal(ctrl.DesiredConfigVersion, ctrl.AppliedConfigVersion);
            Assert.False(ctrl.HasUnappliedChanges);

            await ctrl.SelectNodeAsync("Node-A", serverCts.Token);
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConfigApplyState);
            Assert.Equal(ctrl.DesiredConfigVersion, ctrl.AppliedConfigVersion);
            Assert.False(ctrl.HasUnappliedChanges);

            // Path 5 (Subscription switch clean + rollback on failed reload)
            await ctrl.ActivateSubscriptionAsync(subB.Id, serverCts.Token);
            Assert.Equal(subB.Id, ctrl.Store.ActiveSubId);
            Assert.Equal(subB.Id, ctrl.AppliedProfileId);
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConfigApplyState);
            Assert.Equal(ctrl.DesiredConfigVersion, ctrl.AppliedConfigVersion);
            Assert.False(ctrl.HasUnappliedChanges);

            Volatile.Write(ref failNextReloadOnce, 1);
            await Assert.ThrowsAnyAsync<Exception>(() => ctrl.ActivateSubscriptionAsync(subA.Id, serverCts.Token));
            Assert.Equal(subB.Id, ctrl.Store.ActiveSubId);
            Assert.Equal(subB.Id, ctrl.AppliedProfileId);
            Assert.Equal(RuntimeConsistencyState.RolledBack, ctrl.ConfigApplyState);
            Assert.False(ctrl.HasUnappliedChanges);

            // Path 6 (SaveLocalRuleAsync rollback on failed reload restores Store & kernel coherently)
            Volatile.Write(ref failNextReloadOnce, 1);
            await Assert.ThrowsAnyAsync<Exception>(() => ctrl.SaveLocalRuleAsync(new LocalRuleRecord
            {
                Id = "rollback-local-rule",
                Name = "Rollback Rule",
                Mode = "structured",
                MatchType = "domain_suffix",
                Target = "reject",
                Values = ["should-rollback.example"],
                Enabled = true
            }, serverCts.Token));
            Assert.DoesNotContain(ctrl.Store.ListLocalRules(), static r => r.Id == "rollback-local-rule");
            Assert.Equal(RuntimeConsistencyState.RolledBack, ctrl.ConfigApplyState);
            Assert.Equal(ctrl.DesiredConfigVersion, ctrl.AppliedConfigVersion);
            Assert.False(ctrl.HasUnappliedChanges);
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    private sealed class Wave2NoopProxyBackend : ISystemProxyBackend
    {
        public ProxyRegistrySnapshot ReadSnapshot() => new();
        public void ApplyProxy(string server, string bypass) { }
        public void RestoreSnapshot(ProxyRegistrySnapshot snapshot) { }
        public void DisableIfServerMatches(string server) { }
    }

    private sealed record Wave2CommittedState(
        bool CustomEnabled,
        string CustomNodeName,
        string LocalDomain,
        string CrsTarget,
        string CrsDomain);

    [Fact]
    public async Task Issue23_EndToEnd_BuildPreparedConfig_And_DesiredSnapshot_RemainVersionConsistentUnderContinuousWritesAndRollback()
    {
        var dir = Path.Combine(_tempDir, "issue23-e2e-concurrency");
        var noBin = Path.Combine(_tempDir, "issue23-no-bin");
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
        ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "i23-sub",
            Name = "Issue23 Base",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "Base-Node", Type = "socks5", Server = "127.0.0.1", Port = 1081 }],
            Raw = "proxies:\n  - { name: Base-Node, type: socks5, server: 127.0.0.1, port: 1081 }\n"
        }, makeActiveIfNone: true);

        var stateGate = new Lock();
        var byVersions = new Dictionary<(long CustomVer, long LocalRev, long CrsRev), Wave2CommittedState>();

        void RecordCurrentState(bool customEnabled, string customName, string localDomain, string crsTarget, string crsDomain)
        {
            var stamp = ctrl.Store.GetStateVersionStamp();
            var localRev = ctrl.Store.LocalRulesRevision;
            var crsMeta = Assert.Single(ctrl.Store.ListCustomRuleSets(), static c => c.Id == "i23-crs");
            lock (stateGate)
            {
                byVersions[(stamp.CustomNodesVersion, localRev, crsMeta.ContentRevision)] =
                    new(customEnabled, customName, localDomain, crsTarget, crsDomain);
            }
        }

        // Seed v0 across custom node, local rule, and enabled custom rule-set
        ctrl.Store.SaveCustomNode(new CustomNodeRecord
        {
            Id = "i23-cn",
            Enabled = true,
            Node = new ProxyNode { Name = "CN-Step-0", Type = "socks5", Server = "127.0.0.1", Port = 2000 }
        });
        ctrl.Store.SaveLocalRule(new LocalRuleRecord
        {
            Id = "i23-lr",
            Name = "I23 Local",
            Mode = "structured",
            MatchType = "domain_suffix",
            Target = "direct",
            Values = ["lr-step-0.example"],
            Enabled = true
        });
        ctrl.Store.SaveCustomRuleSet(new HydratedCustomRuleSet
        {
            Id = "i23-crs",
            Name = "I23 CRS",
            Url = "https://rules.example/i23.list",
            Target = "direct",
            Enabled = true,
            Rules = ["DOMAIN-SUFFIX,crs-step-0.example,DIRECT"]
        });
        RecordCurrentState(true, "CN-Step-0", "lr-step-0.example", "direct", "crs-step-0.example");

        // Part 1: Deterministic sync-point proof — concurrent mutations landing AFTER AppStore lock release
        // (before payload hydration and during YAML building) MUST NOT tear the snapshot's YAML vs InputSnapshot!
        var hookFired = 0;
        var postSnapLocalRev = 0L;
        ctrl.Store.AfterSnapshotLockBeforeHydrateHookForTest = () =>
        {
            if (Interlocked.Exchange(ref hookFired, 1) != 0) return;
            ctrl.Store.SaveCustomNode(new CustomNodeRecord
            {
                Id = "i23-cn",
                Enabled = false,
                Node = new ProxyNode { Name = "CN-AfterLock", Type = "socks5", Server = "127.0.0.1", Port = 2001 }
            });
            ctrl.Store.SaveLocalRule(new LocalRuleRecord
            {
                Id = "i23-lr",
                Name = "I23 Local",
                Mode = "structured",
                MatchType = "domain_suffix",
                Target = "reject",
                Values = ["lr-after-lock.example"],
                Enabled = true
            });
            ctrl.Store.SaveCustomRuleSet(new HydratedCustomRuleSet
            {
                Id = "i23-crs",
                Name = "I23 CRS",
                Url = "https://rules.example/i23.list",
                Target = "reject",
                Enabled = true,
                Rules = ["DOMAIN-SUFFIX,crs-after-lock.example,REJECT"]
            });
            postSnapLocalRev = ctrl.Store.LocalRulesRevision;
            RecordCurrentState(false, "CN-AfterLock", "lr-after-lock.example", "reject", "crs-after-lock.example");
        };

        var (_, detBuilt, detSnap) = await ctrl.BuildPreparedCandidateConfigAsync(null);
        ctrl.Store.AfterSnapshotLockBeforeHydrateHookForTest = null;

        Assert.Equal(1, Volatile.Read(ref hookFired));
        // Built YAML and detSnap MUST reflect the pre-mutation atomic v0 snapshot (zero tear!)
        Assert.Contains("CN-Step-0", detBuilt.Yaml);
        Assert.DoesNotContain("CN-AfterLock", detBuilt.Yaml);
        Assert.Contains("lr-step-0.example", detBuilt.Yaml);
        Assert.DoesNotContain("lr-after-lock.example", detBuilt.Yaml);
        Assert.Contains("crs-step-0.example", detBuilt.Yaml);
        Assert.DoesNotContain("crs-after-lock.example", detBuilt.Yaml);
        Assert.True(detSnap.LocalRulesRevision < postSnapLocalRev);
        // Because newer state landed during build, detSnap is stamped strictly behind DesiredConfigVersion
        Assert.True(detSnap.SourceDesiredVersion < ctrl.DesiredConfigVersion);

        // Confirming detSnap against mock running core marks SavedNotApplied (never falsely Synced!)
        ctrl.AttachMockRunningCoreForTest(apiPort: 29451, initTopology: true);
        var staleTicket = new ConfigApplyTicket(
            ctrl.ApplyTracker.NextRequestSeq() + 100, ctrl.CurrentCoreGeneration, detSnap, null);
        Assert.True(ctrl.ApplyTracker.TryConfirmApplied(
            staleTicket, ctrl.CurrentCoreGeneration, ctrl.CaptureCurrentDesiredSnapshot(), isEn: true, out _, out _));
        Assert.Equal(RuntimeConsistencyState.SavedNotApplied, ctrl.ConfigApplyState);
        Assert.True(ctrl.HasUnappliedChanges);

        // Part 2: Continuous concurrent writes (custom node toggle + local rule + rule-set + injected save failures/rollbacks)
        // alongside continuous BuildPreparedCandidateConfigAsync, BuildCurrentConfigInternalAsync, and CaptureCurrentDesiredSnapshot
        var writerDone = 0;
        var committedSteps = 0;
        var rolledBackFaults = 0;
        var buildChecks = 0;
        var desiredChecks = 0;
        var currentConfigChecks = 0;
        var failures = new List<string>();
        var failNextPersist = 0;

        ctrl.Store.BeforePersistIndexHookForTest = () =>
        {
            if (Interlocked.Exchange(ref failNextPersist, 0) == 1)
                throw new IOException("Simulated concurrent persist fault");
        };

        var writerTask = Task.Factory.StartNew(() =>
        {
            var curEnabled = false;
            var curCnName = "CN-AfterLock";
            var curLrDomain = "lr-after-lock.example";
            var curCrsTarget = "reject";
            var curCrsDomain = "crs-after-lock.example";

            for (var step = 1; step <= 24; step++)
            {
                if (step % 4 == 0)
                {
                    var stampBefore = ctrl.Store.GetStateVersionStamp();
                    var desiredBefore = ctrl.DesiredConfigVersion;
                    var snapBefore = ctrl.CaptureCurrentDesiredSnapshot();
                    Interlocked.Exchange(ref failNextPersist, 1);
                    try
                    {
                        ctrl.Store.SaveLocalRule(new LocalRuleRecord
                        {
                            Id = "i23-lr",
                            Name = "Should Rollback",
                            Mode = "structured",
                            MatchType = "domain_suffix",
                            Target = "direct",
                            Values = [$"failed-rollback-{step}.example"],
                            Enabled = true
                        });
                        lock (failures) failures.Add($"Expected IOException on fault step {step}");
                    }
                    catch (IOException)
                    {
                        Interlocked.Increment(ref rolledBackFaults);
                        if (ctrl.Store.GetStateVersionStamp() != stampBefore)
                            lock (failures) failures.Add($"Stamp mutated on rolled-back write at step {step}");
                        if (ctrl.DesiredConfigVersion != desiredBefore)
                            lock (failures) failures.Add($"DesiredConfigVersion mutated on rolled-back write at step {step}");
                        if (ctrl.CaptureCurrentDesiredSnapshot().Fingerprint != snapBefore.Fingerprint)
                            lock (failures) failures.Add($"Desired snapshot changed on rolled-back write at step {step}");
                    }
                    continue;
                }

                switch (step % 3)
                {
                    case 0:
                        curEnabled = !curEnabled;
                        curCnName = $"CN-Step-{step}";
                        ctrl.Store.SaveCustomNode(new CustomNodeRecord
                        {
                            Id = "i23-cn",
                            Enabled = curEnabled,
                            Node = new ProxyNode { Name = curCnName, Type = "socks5", Server = "127.0.0.1", Port = 2100 + step }
                        });
                        break;
                    case 1:
                        curLrDomain = $"lr-step-{step}.example";
                        ctrl.Store.SaveLocalRule(new LocalRuleRecord
                        {
                            Id = "i23-lr",
                            Name = "I23 Local",
                            Mode = "structured",
                            MatchType = "domain_suffix",
                            Target = step % 2 == 0 ? "direct" : "reject",
                            Values = [curLrDomain],
                            Enabled = true
                        });
                        break;
                    default:
                        curCrsTarget = step % 2 == 0 ? "direct" : "reject";
                        curCrsDomain = $"crs-step-{step}.example";
                        var ruleTarget = curCrsTarget == "direct" ? "DIRECT" : "REJECT";
                        ctrl.Store.SaveCustomRuleSet(new HydratedCustomRuleSet
                        {
                            Id = "i23-crs",
                            Name = "I23 CRS",
                            Url = "https://rules.example/i23.list",
                            Target = curCrsTarget,
                            Enabled = true,
                            Rules = [$"DOMAIN-SUFFIX,{curCrsDomain},{ruleTarget}"]
                        });
                        break;
                }
                RecordCurrentState(curEnabled, curCnName, curLrDomain, curCrsTarget, curCrsDomain);
                Interlocked.Increment(ref committedSteps);
            }
            Volatile.Write(ref writerDone, 1);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        var builderReader = Task.Factory.StartNew(async () =>
        {
            while (Volatile.Read(ref writerDone) == 0 || Volatile.Read(ref buildChecks) < 12)
            {
                var (_, built, snap) = await ctrl.BuildPreparedCandidateConfigAsync(null);
                var crsStamp = Assert.Single(snap.EnabledRuleSets, static c => c.Id == "i23-crs");
                Wave2CommittedState? expected;
                lock (stateGate)
                    byVersions.TryGetValue((snap.CustomNodesVersion, snap.LocalRulesRevision, crsStamp.ContentRevision), out expected);
                if (expected != null)
                {
                    if (expected.CustomEnabled && !built.Yaml.Contains(expected.CustomNodeName, StringComparison.Ordinal))
                        lock (failures) failures.Add($"Missing enabled custom node {expected.CustomNodeName} for v={snap.CustomNodesVersion}");
                    if (!expected.CustomEnabled && built.Yaml.Contains("CN-Step-", StringComparison.Ordinal))
                        lock (failures) failures.Add($"Disabled custom node leaked into YAML for v={snap.CustomNodesVersion}");
                    if (!built.Yaml.Contains(expected.LocalDomain, StringComparison.Ordinal))
                        lock (failures) failures.Add($"Local rule mismatch: expected {expected.LocalDomain} for rev={snap.LocalRulesRevision}");
                    if (!built.Yaml.Contains(expected.CrsDomain, StringComparison.Ordinal))
                        lock (failures) failures.Add($"CRS rule mismatch: expected {expected.CrsDomain} for rev={crsStamp.ContentRevision}");
                    if (!string.Equals(crsStamp.Target, expected.CrsTarget, StringComparison.Ordinal))
                        lock (failures) failures.Add($"CRS target mismatch: expected {expected.CrsTarget}, got {crsStamp.Target}");
                }
                Assert.DoesNotContain("failed-rollback-", built.Yaml);
                Interlocked.Increment(ref buildChecks);
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();

        var desiredAndCurrentReader = Task.Factory.StartNew(async () =>
        {
            while (Volatile.Read(ref writerDone) == 0 || Volatile.Read(ref desiredChecks) < 30)
            {
                var dSnap = ctrl.CaptureCurrentDesiredSnapshot();
                Assert.Equal("i23-sub", dSnap.EffectiveProfileId);
                Assert.Single(dSnap.EnabledRuleSets);
                Interlocked.Increment(ref desiredChecks);

                if (Volatile.Read(ref desiredChecks) % 5 == 0)
                {
                    var (_, curBuilt) = await ctrl.BuildCurrentConfigInternalAsync();
                    Assert.DoesNotContain("failed-rollback-", curBuilt.Yaml);
                    Assert.Contains("Base-Node", curBuilt.Yaml);
                    Interlocked.Increment(ref currentConfigChecks);
                }
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();

        await Task.WhenAll(writerTask, builderReader, desiredAndCurrentReader).WaitAsync(TimeSpan.FromSeconds(30));
        ctrl.Store.BeforePersistIndexHookForTest = null;

        Assert.Empty(failures);
        Assert.Equal(18, committedSteps);
        Assert.Equal(6, rolledBackFaults);
        Assert.True(buildChecks >= 12);
        Assert.True(desiredChecks >= 30);
        Assert.True(currentConfigChecks >= 4);
        Assert.Equal(ctrl.CaptureCurrentDesiredSnapshotUncached().Fingerprint, ctrl.CaptureCurrentDesiredSnapshot().Fingerprint);
    }

}
