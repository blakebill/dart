using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using Dart.App.Dialogs;
using Dart.App.Helpers;
using Dart.App.Views;
using Dart.Core.Models;
using Dart.Core.Serialization;
using Dart.Core.Storage;
using Dart.Core.SystemIntegration;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using static System.Math;

namespace Dart.App.Services;

internal static class UiSelfTestRunner {
    public static async Task<int> RunAsync(App app, MainWindow win, string? reportPath) {
        var totalSw = Stopwatch.StartNew(); List<UiSelfTestCheckResult> checks = [];
        var metrics = new Dictionary<string, double>(StringComparer.Ordinal);
        var ctrl = app.Controller; var dq = win.DispatcherQueue;

        void AddCheck(string name, bool passed, double ms, string detail) =>
            checks.Add(new() { Name = name, Passed = passed, DurationMs = Round(ms, 2), Detail = detail });
        async Task RunCheckAsync(string name, Func<Task<string>> body) {
            var sw = Stopwatch.StartNew();
            try { AddCheck(name, true, sw.Elapsed.TotalMilliseconds, await body()); } catch (Exception ex) { AddCheck(name, false, sw.Elapsed.TotalMilliseconds, ex.Message); }
        }
        async Task<double> MeasureAsync(Func<Task> op) { var sw = Stopwatch.StartNew(); await op(); return Round(sw.Elapsed.TotalMilliseconds, 2); }
        async Task<(double SyncMs, double TotalMs)> MeasureNavAsync(string tab, int cycles = 2) {
            var syncMs = 0.0;
            var totalMs = await MeasureAsync(async () => {
                var sw = Stopwatch.StartNew(); win.NavigateToTab(tab); syncMs = Round(sw.Elapsed.TotalMilliseconds, 2);
                await WaitUiSettleAsync(dq, cycles);
            });
            return (syncMs, totalMs);
        }
        async Task VisitTabsAsync(params string[] tabs) { foreach (var t in tabs) { win.NavigateToTab(t); await WaitUiSettleAsync(dq); } }
        await WaitUiSettleAsync(dq, cycles: 3);

        await RunCheckAsync("seed.test_data", async () => {
            ctrl.Store.UpdateSettings(s => (s.Language, s.Theme, s.Notifications, s.UseBuiltinRules) = ("zh", "system", false, false));
            win.ApplyConfiguredTheme(); win.ApplyLanguageImmediately("zh");
            string[] regions = ["🇭🇰 香港", "🇯🇵 日本", "🇺🇸 美国", "🇸🇬 新加坡", "🇩🇪 德国", "🇹🇼 台湾", "🇬🇧 英国", "🇰🇷 韩国"];
            var nodes = Enumerable.Range(0, 80).Select(i => {
                var r = i % 6 == 0;
                return new ProxyNode {
                    Name = $"{regions[i % regions.Length]} Node-{i + 1:00}",
                    Type = (i % 3) switch { 0 => "vless", 1 => "trojan", _ => "ss" }, Server = $"node{i + 1}.example.invalid", Port = 443,
                    Uuid = "00000000-0000-0000-0000-000000000001", Password = "test-password", Cipher = "aes-256-gcm",
                    Tls = r ? true : null, Servername = r ? "www.microsoft.com" : null, Flow = r ? "xtls-rprx-vision" : null,
                    Reality = r ? new() { PublicKey = "cHVibGlja2V5MTIzNDU2Nzg5MDEyMzQ1Njc4OTAxMjM", ShortId = "0123" } : null
                };
            }).ToList();
            ctrl.Store.SaveSubscription(new HydratedSubscription {
                Id = "selftest-profile", Name = "SelfTest Profile", Format = "yaml",
                NodeCount = nodes.Count, UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Nodes = nodes,
                PolicyGroups = [new() { Name = "📲 电报消息", Type = "select", Members = [nodes[0].Name, nodes[1].Name, "DIRECT"] },
                    new() { Name = "📹 流媒体", Type = "select", Members = [nodes[1].Name, nodes[2].Name, "DIRECT"] }],
                ClashRules = ["DOMAIN-SUFFIX,example.com,🚀 节点选择", "IP-CIDR,10.0.0.0/8,DIRECT", "MATCH,🚀 节点选择"]
            }, makeActiveIfNone: true);
            ctrl.Core.ClearLogs();
            const string longDetail = " detail=long-wrapped-log-payload-for-directwrite-layout"
                + "-regression-check-abcdefghijklmnopqrstuvwxyz-0123456789";
            for (var i = 1; i <= 400; i++) {
                var lvl = (i % 10) switch { 0 => "level=error", 3 => "level=warning", 6 => "level=debug", _ => "level=info" };
                ctrl.Core.AppendGuiLog($"{lvl} msg=\"selftest log #{i:000}\"{(i % 4 == 0 ? longDetail : "")}");
            }
            await WaitUiSettleAsync(dq); var recent = ctrl.Core.GetRecentLogs();
            Require(recent.Count == 400, $"Expected 400 seeded logs, got {recent.Count}");
            return $"Seeded {nodes.Count} nodes + {recent.Count} logs";
        });

        await RunCheckAsync("lifecycle.all_pages", async () => {
            (string NavArg, string Tab, string Zh)[] routes = [
                ("dashboard", "dashboard", "控制台"), ("nodes", "nodes", "节点与策略"), ("groups", "nodes", "节点与策略"),
                ("subs", "subs", "配置与订阅"), ("rules", "rules", "分流规则"), ("conns", "conns", "实时连接"),
                ("dns", "dns", "DNS 记录"), ("logs", "logs", "运行日志"), ("tools", "tools", "诊断工具"), ("settings", "settings", "设置")
            ];
            foreach (var (navArg, expectedTab, expectedTitle) in routes) {
                var (syncMs, totalMs) = await MeasureNavAsync(navArg);
                metrics[$"nav.{navArg}Ms"] = totalMs;
                if (navArg == "nodes") metrics["nodes.coldSyncNavMs"] = syncMs;
                Require(win.HasFrameContent, $"Frame content null after navigating to '{navArg}'");
                Require(win.ActiveTabKey == expectedTab,
                    $"Expected active tab '{expectedTab}' for '{navArg}', got '{win.ActiveTabKey}'");
                Require(win.CurrentShellPage?.TabKey == expectedTab,
                    $"Expected mounted page '{expectedTab}' for '{navArg}', got '{win.CurrentShellPage?.TabKey ?? "null"}'");
                Require(win.CurrentPageHeaderTitle == expectedTitle,
                    $"Expected header '{expectedTitle}' for '{navArg}', got '{win.CurrentPageHeaderTitle}'");

                switch (navArg) {
                    case "dashboard" when win.CurrentShellPage is DashboardView dv:
                        Require(dv.HasRenderedInitialSyncForTest, "Expected DashboardView sync populate on Frame 0");
                        await WaitUiSettleAsync(dq);
                        if (win.IsWindowWideEnoughForExpandedNavForTest)
                            Require(win.IsNavigationPaneOpenForTest,
                                $"Expected MainNav pane expanded when width ({win.MainNavActualWidthForTest:F0}) " +
                                $">= {win.MainNavExpandedThresholdForTest:F0}");
                        else if (win.MainNavActualWidthForTest > 0)
                            Require(!win.IsNavigationPaneOpenForTest,
                                $"Expected MainNav pane compact when display clamped width " +
                                $"({win.MainNavActualWidthForTest:F0}) < {win.MainNavExpandedThresholdForTest:F0}");
                        Require(dv.IsDashboardLayoutUnclippedForTest,
                            $"Expected DashboardView controls and bottom cards to fit without clipping ({dv.GetDashboardLayoutDiagForTest()})");
                        dv.PushTraffic(new() { Up = 2048, Down = 4096, TotalUp = 2048, TotalDown = 4096 }, "zh");
                        Require(dv.HasRenderedTrafficCurveForTest, "Expected TrafficChartControl curve/area points to render");
                        dv.PushTraffic(new(), "zh"); await WaitUiSettleAsync(dq); break;
                    case "nodes" when win.CurrentShellPage is NodesView nv:
                        metrics["nodes.createdRows"] = nv.CreatedPairRowCountForTest;
                        VerifyTopHeaderCentered(nv, "nodes", metrics);
                        Require(nv.IsToolbarUnclippedAtCurrentWidthForTest,
                            "Expected NodesTestAllButton unclipped at default width");
                        nv.OnHostMetricsChanged(412, 600, true); await WaitUiSettleAsync(dq);
                        Require(nv.IsToolbarUnclippedAtCurrentWidthForTest,
                            "Expected NodesTestAllButton unclipped at minimum 500px window width");
                        var (restoreW, restoreH) = win.CurrentContentViewportMetrics;
                        nv.OnHostMetricsChanged(restoreW, restoreH, true); await WaitUiSettleAsync(dq);
                        nv.SelectSubTabForTest("groups");
                        Require(nv.RenderedPolicyGroupCardCountForTest >= 2,
                            $"Expected >= 2 Policy Group cards on Frame 0, got {nv.RenderedPolicyGroupCardCountForTest}");
                        await WaitUiSettleAsync(dq);
                        var groupRebuilds0 = nv.PolicyGroupsRebuildCountForTest;
                        var groupCard0 = nv.GetPolicyGroupCardForTest(0);
                        var groupCard1 = nv.GetPolicyGroupCardForTest(1);
                        Require(groupCard0 != null && groupCard1 != null,
                            "Expected rendered Policy Group SettingsExpanderCard instances");
                        nv.RefreshPolicyGroupsForTest();
                        Require(nv.PolicyGroupsRebuildCountForTest == groupRebuilds0
                            && ReferenceEquals(nv.GetPolicyGroupCardForTest(0), groupCard0),
                            "Expected repeated Policy Groups refresh to perform zero card rebuilds");
                        groupCard0!.IsExpanded = true;
                        nv.RefreshPolicyGroupsForTest();
                        Require(nv.PolicyGroupsRebuildCountForTest == groupRebuilds0
                            && ReferenceEquals(nv.GetPolicyGroupCardForTest(0), groupCard0)
                            && groupCard0.IsExpanded,
                            "Expected expanding a Policy Group card + refresh to perform zero rebuilds");
                        var origSelectedNode = ctrl.Store.SelectedNode;
                        try {
                            await ctrl.SetPolicyGroupOverrideAsync("📲 电报消息", "proxy");
                            nv.RefreshPolicyGroupsForTest();
                            Require(nv.PolicyGroupsRebuildCountForTest == groupRebuilds0
                                && ReferenceEquals(nv.GetPolicyGroupCardForTest(0), groupCard0)
                                && ReferenceEquals(nv.GetPolicyGroupCardForTest(1), groupCard1)
                                && !groupCard0.CanExpand && !groupCard0.IsExpanded && groupCard1!.CanExpand,
                                "Expected override mode toggle to update card in place without rebuilding");
                            await ctrl.SetPolicyGroupOverrideAsync("📲 电报消息", "source");
                            nv.RefreshPolicyGroupsForTest();
                            Require(nv.PolicyGroupsRebuildCountForTest == groupRebuilds0
                                && ReferenceEquals(nv.GetPolicyGroupCardForTest(0), groupCard0)
                                && groupCard0.CanExpand && groupCard0.IsExpanded,
                                "Expected restoring source override to re-enable expansion in place");
                            ctrl.Store.SelectedNode = "🇭🇰 香港 Node-01";
                            nv.RefreshPolicyGroupsForTest();
                            Require(nv.PolicyGroupsRebuildCountForTest == groupRebuilds0
                                && ReferenceEquals(nv.GetPolicyGroupCardForTest(0), groupCard0),
                                "Expected SelectedNode change to refresh Policy Groups without rebuilding cards");
                        } finally {
                            await ctrl.SetPolicyGroupOverrideAsync("📲 电报消息", "source");
                            ctrl.Store.SelectedNode = origSelectedNode;
                            groupCard0.IsExpanded = false;
                            nv.RefreshPolicyGroupsForTest();
                        }
                        nv.SelectSubTabForTest("nodes"); await WaitUiSettleAsync(dq);
                        foreach (var q in (ReadOnlySpan<string>)["Node-01", "__no_such_node__", ""])
                            nv.TriggerSearchSuggestionsForTest(q);
                        await WaitUiSettleAsync(dq); break;
                    case "subs" when win.Content?.XamlRoot is { } dlgRoot:
                        if (win.CurrentShellPage is ProfilesView pv) {
                            VerifyTopHeaderCentered(pv, "subs", metrics);
                            Require(pv.HasInheritedAccentForegroundForTest, "Expected ProfilesView accent foreground");
                            pv.RefreshForTest(); var hashBeforeLocal = pv.LastCardsHashForTest;
                            ctrl.Store.UpdateSubscriptionMetadata("selftest-profile", static e => e.UpdateViaProxy = !e.UpdateViaProxy);
                            var addedRemoteProbe = false;
                            try {
                                pv.RefreshForTest();
                                Require(pv.LastCardsHashForTest == hashBeforeLocal,
                                    "Expected local-tab ProfilesView refresh to skip remote subscription card sync");
                                pv.SelectSubTabForTest("remote");
                                var remoteCard0 = pv.GetRemoteCardForTest(0);
                                var remoteRebuilds0 = pv.RemoteRebuildCountForTest;
                                Require(remoteCard0 != null, "Expected rendered remote subscription card");
                                ctrl.Store.SaveSubscription(new HydratedSubscription {
                                    Id = "selftest-profile-2", Name = "SelfTest Profile 2", Format = "yaml",
                                    NodeCount = 1, UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                                    Nodes = [new ProxyNode { Name = "Probe-1", Type = "ss", Server = "127.0.0.1", Port = 8388, Cipher = "aes-256-gcm", Password = "p" }]
                                }, makeActiveIfNone: false);
                                addedRemoteProbe = true;
                                pv.RefreshForTest();
                                var remoteCard1 = pv.GetRemoteCardForTest(1);
                                Require(pv.RemoteRebuildCountForTest == remoteRebuilds0
                                    && ReferenceEquals(pv.GetRemoteCardForTest(0), remoteCard0)
                                    && remoteCard1 != null,
                                    "Expected adding a second subscription to preserve existing card reference without full rebuild");
                                var hashBeforeRemote = pv.LastCardsHashForTest;
                                var remoteInPlace0 = pv.RemoteInPlaceUpdateCountForTest;
                                ctrl.Store.UpdateSubscriptionMetadata("selftest-profile", static e => e.UpdateViaProxy = !e.UpdateViaProxy);
                                pv.RefreshForTest();
                                Require(pv.LastCardsHashForTest != hashBeforeRemote
                                    && pv.RemoteRebuildCountForTest == remoteRebuilds0
                                    && pv.RemoteInPlaceUpdateCountForTest == remoteInPlace0 + 1
                                    && ReferenceEquals(pv.GetRemoteCardForTest(0), remoteCard0)
                                    && ReferenceEquals(pv.GetRemoteCardForTest(1), remoteCard1),
                                    "Expected UpdateViaProxy toggle to update only dirty remote card in place without full rebuild");
                                var origActiveSub = ctrl.Store.ActiveSubId;
                                var remoteInPlace1 = pv.RemoteInPlaceUpdateCountForTest;
                                ctrl.Store.ActiveSubId = "selftest-profile-2";
                                pv.RefreshForTest();
                                Require(pv.RemoteRebuildCountForTest == remoteRebuilds0
                                    && pv.RemoteInPlaceUpdateCountForTest == remoteInPlace1 + 2
                                    && ReferenceEquals(pv.GetRemoteCardForTest(0), remoteCard0)
                                    && ReferenceEquals(pv.GetRemoteCardForTest(1), remoteCard1),
                                    "Expected active subscription switch to update only old and new active cards in place");
                                ctrl.Store.ActiveSubId = origActiveSub;
                                ctrl.Store.RemoveSubscription("selftest-profile-2");
                                addedRemoteProbe = false;
                                pv.RefreshForTest();
                                Require(pv.RemoteRebuildCountForTest == remoteRebuilds0
                                    && ReferenceEquals(pv.GetRemoteCardForTest(0), remoteCard0),
                                    "Expected removing a subscription to preserve untouched card reference without full rebuild");
                            } finally {
                                if (addedRemoteProbe) ctrl.Store.RemoveSubscription("selftest-profile-2");
                                if (ctrl.Store.GetSubscriptionMetadata("selftest-profile")?.UpdateViaProxy == true)
                                    ctrl.Store.UpdateSubscriptionMetadata("selftest-profile", static e => e.UpdateViaProxy = false);
                                if (ctrl.Store.ActiveSubId != "selftest-profile") ctrl.Store.ActiveSubId = "selftest-profile";
                                pv.SelectSubTabForTest("local");
                                pv.RefreshForTest();
                            }
                            var localRebuilds0 = pv.LocalRebuildCountForTest;
                            pv.RefreshForTest();
                            Require(pv.LocalRebuildCountForTest == localRebuilds0,
                                "Expected unchanged ProfilesView refresh to skip local node rebuild");
                            var origLang = ctrl.Store.CurrentLanguage;
                            var origDark = UiKit.IsDarkTheme;
                            CustomNodeRecord? probeNode = null, probeNode2 = null;
                            try {
                                pv.SelectSubTabForTest("remote");
                                var localRebuildsOnRemote = pv.LocalRebuildCountForTest;
                                probeNode = ctrl.Store.SaveCustomNode(new CustomNodeRecord {
                                    Id = "selftest-local-node", Enabled = true,
                                    Node = new ProxyNode {
                                        Name = "SelfTest Local SS", Type = "ss", Server = "127.0.0.1", Port = 8388,
                                        Cipher = "aes-256-gcm", Password = "selftest-password"
                                    }
                                });
                                pv.RefreshForTest();
                                Require(pv.LocalRebuildCountForTest == localRebuildsOnRemote,
                                    "Expected remote-tab refresh to skip local node loading and rebuild");

                                pv.SelectSubTabForTest("local");
                                var localCard0 = pv.GetLocalCardForTest(0);
                                var localRebuildsAfterAdd1 = pv.LocalRebuildCountForTest;
                                Require(localCard0 != null, "Expected local node card after adding first custom node");

                                probeNode2 = ctrl.Store.SaveCustomNode(new CustomNodeRecord {
                                    Id = "selftest-local-node-2", Enabled = true,
                                    Node = new ProxyNode {
                                        Name = "SelfTest Local SS 2", Type = "ss", Server = "127.0.0.2", Port = 8388,
                                        Cipher = "aes-256-gcm", Password = "selftest-password-2"
                                    }
                                });
                                pv.RefreshForTest();
                                var localCard1 = pv.GetLocalCardForTest(1);
                                Require(pv.LocalRebuildCountForTest == localRebuildsAfterAdd1
                                    && ReferenceEquals(pv.GetLocalCardForTest(0), localCard0)
                                    && localCard1 != null,
                                    "Expected adding a second local node to preserve existing card reference without full rebuild");

                                var localInPlace0 = pv.LocalInPlaceUpdateCountForTest;
                                var shareChecks0 = pv.LocalShareLinkCheckCountForTest;
                                probeNode.Enabled = false;
                                ctrl.Store.SaveCustomNode(probeNode);
                                pv.RefreshForTest();
                                Require(pv.LocalRebuildCountForTest == localRebuildsAfterAdd1
                                    && pv.LocalInPlaceUpdateCountForTest == localInPlace0 + 1
                                    && pv.LocalShareLinkCheckCountForTest == shareChecks0
                                    && ReferenceEquals(pv.GetLocalCardForTest(0), localCard0)
                                    && ReferenceEquals(pv.GetLocalCardForTest(1), localCard1),
                                    "Expected toggling local node Enabled to update 1 card in place with 0 full rebuilds and 0 TryBuildShareLink calls");

                                pv.RefreshForTest();
                                Require(pv.LocalRebuildCountForTest == localRebuildsAfterAdd1
                                    && pv.LocalInPlaceUpdateCountForTest == localInPlace0 + 1,
                                    "Expected unchanged refresh after toggle to skip local node work");

                                var altLang = origLang == "en" ? "zh" : "en";
                                ctrl.Store.UpdateSettings(s => s.Language = altLang);
                                pv.RefreshForTest();
                                var localRebuildsAfterLang = pv.LocalRebuildCountForTest;
                                Require(localRebuildsAfterLang == localRebuildsAfterAdd1 + 1,
                                    "Expected language change to trigger local node rebuild");

                                UiKit.SyncThemePalette(!origDark);
                                pv.RefreshForTest();
                                Require(pv.LocalRebuildCountForTest == localRebuildsAfterLang + 1,
                                    "Expected theme change to trigger local node rebuild");
                            } finally {
                                UiKit.SyncThemePalette(origDark);
                                ctrl.Store.UpdateSettings(s => s.Language = origLang);
                                if (probeNode != null) ctrl.Store.RemoveCustomNode(probeNode.Id);
                                if (probeNode2 != null) ctrl.Store.RemoveCustomNode(probeNode2.Id);
                                pv.SelectSubTabForTest("local");
                                pv.RefreshForTest();
                            }
                        }
                        await RunSubsDialogAndRawEditorProbesAsync(win, dlgRoot, metrics); break;
                    case "rules" when win.CurrentShellPage is RulesView rv:
                        VerifyTopHeaderCentered(rv, "rules", metrics);
                        Require(rv.AuthoritativeLiveLoadCountForTest == 0,
                            $"Expected 0 authoritative live rule loads on initial local sub-tab, got {rv.AuthoritativeLiveLoadCountForTest}");
                        rv.TriggerLiveSubTabSwitchSyncForTest();
                        Require(rv.RealizedLiveRuleRowCountForTest > 0,
                            $"Expected Effective Rules rows on Frame 0, got {rv.RealizedLiveRuleRowCountForTest}");
                        await WaitUiSettleAsync(dq);
                        Require(rv.AuthoritativeLiveLoadCountForTest > 0,
                            $"Expected authoritative live rule load after switching to live sub-tab, got {rv.AuthoritativeLiveLoadCountForTest}");
                        var loadsBeforeRemote = rv.AuthoritativeLiveLoadCountForTest;
                        await rv.SelectSubTabForTestAsync("remote"); await WaitUiSettleAsync(dq);
                        Require(rv.AuthoritativeLiveLoadCountForTest == loadsBeforeRemote,
                            $"Expected 0 live rule loads on remote sub-tab switch (before={loadsBeforeRemote}, after={rv.AuthoritativeLiveLoadCountForTest})");
                        await rv.SelectSubTabForTestAsync("live"); await WaitUiSettleAsync(dq);
                        Require(rv.AuthoritativeLiveLoadCountForTest > loadsBeforeRemote,
                            $"Expected live rule load on live sub-tab refresh (before={loadsBeforeRemote}, after={rv.AuthoritativeLiveLoadCountForTest})");
                        var loadsBeforeLocal = rv.AuthoritativeLiveLoadCountForTest;
                        await rv.SelectSubTabForTestAsync("local"); await WaitUiSettleAsync(dq);
                        Require(rv.AuthoritativeLiveLoadCountForTest == loadsBeforeLocal,
                            $"Expected 0 live rule loads on local sub-tab switch (before={loadsBeforeLocal}, after={rv.AuthoritativeLiveLoadCountForTest})");
                        try {
                            var lrA = ctrl.Store.SaveLocalRule(new LocalRuleRecord {
                                Id = "selftest-lr-a", Name = "SelfTest Rule A", Mode = "structured",
                                MatchType = "domain_suffix", Target = "proxy", Enabled = true, Values = ["a.example.com"]
                            });
                            _ = ctrl.Store.SaveLocalRule(new LocalRuleRecord {
                                Id = "selftest-lr-b", Name = "SelfTest Rule B", Mode = "structured",
                                MatchType = "domain_suffix", Target = "direct", Enabled = true, Values = ["b.example.com"]
                            });
                            rv.RefreshStoreRulesForTest();
                            var lrCardABefore = rv.GetLocalRuleCardForTest("selftest-lr-a");
                            var lrCardBBefore = rv.GetLocalRuleCardForTest("selftest-lr-b");
                            Require(lrCardABefore != null && lrCardBBefore != null,
                                "Expected local rule cards to be realized before single-item edit");

                            lrA.Enabled = false;
                            lrA.Name = "SelfTest Rule A Edited";
                            ctrl.Store.SaveLocalRule(lrA);
                            rv.RefreshStoreRulesForTest();
                            var lrCardAAfter = rv.GetLocalRuleCardForTest("selftest-lr-a");
                            var lrCardBAfter = rv.GetLocalRuleCardForTest("selftest-lr-b");
                            Require(ReferenceEquals(lrCardABefore, lrCardAAfter),
                                "Expected edited local rule card to update in place (ReferenceEquals)");
                            Require(ReferenceEquals(lrCardBBefore, lrCardBAfter),
                                "Expected unchanged local rule card to preserve object identity (ReferenceEquals)");

                            await rv.SelectSubTabForTestAsync("remote"); await WaitUiSettleAsync(dq);
                            _ = ctrl.Store.SaveCustomRuleSet(new HydratedCustomRuleSet {
                                Id = "selftest-crs-a", Name = "SelfTest Set A", Url = "https://example.com/a.yaml",
                                Target = "proxy", Enabled = true, Rules = ["DOMAIN-SUFFIX,a.example.com,Proxy"]
                            });
                            _ = ctrl.Store.SaveCustomRuleSet(new HydratedCustomRuleSet {
                                Id = "selftest-crs-b", Name = "SelfTest Set B", Url = "https://example.com/b.yaml",
                                Target = "direct", Enabled = true, Rules = ["DOMAIN-SUFFIX,b.example.com,DIRECT"]
                            });
                            rv.RefreshStoreRulesForTest();
                            var crsCardABefore = rv.GetRemoteRuleSetCardForTest("selftest-crs-a");
                            var crsCardBBefore = rv.GetRemoteRuleSetCardForTest("selftest-crs-b");
                            Require(crsCardABefore != null && crsCardBBefore != null,
                                "Expected remote rule-set cards to be realized before refresh");

                            Require(ctrl.Store.TryBeginCustomRuleSetRefresh("selftest-crs-a", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out var crsTicket),
                                "Expected TryBeginCustomRuleSetRefresh to succeed for selftest-crs-a");
                            Require(ctrl.Store.TryCommitCustomRuleSetRefresh(
                                    crsTicket, ["DOMAIN-SUFFIX,a1.example.com,Proxy", "DOMAIN-SUFFIX,a2.example.com,Proxy"],
                                    null, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out _, out _, out _),
                                "Expected TryCommitCustomRuleSetRefresh to commit for selftest-crs-a");
                            rv.RefreshStoreRulesForTest();
                            var crsCardAAfter = rv.GetRemoteRuleSetCardForTest("selftest-crs-a");
                            var crsCardBAfter = rv.GetRemoteRuleSetCardForTest("selftest-crs-b");
                            Require(ReferenceEquals(crsCardABefore, crsCardAAfter),
                                "Expected refreshed remote rule-set card to update in place (ReferenceEquals)");
                            Require(ReferenceEquals(crsCardBBefore, crsCardBAfter),
                                "Expected unchanged remote rule-set card to preserve object identity (ReferenceEquals)");
                        } finally {
                            ctrl.Store.RemoveLocalRule("selftest-lr-a");
                            ctrl.Store.RemoveLocalRule("selftest-lr-b");
                            ctrl.Store.RemoveCustomRuleSet("selftest-crs-a");
                            ctrl.Store.RemoveCustomRuleSet("selftest-crs-b");
                            await rv.SelectSubTabForTestAsync("local");
                            rv.RefreshStoreRulesForTest();
                        }
                        break;
                    case "conns" when win.CurrentShellPage is ConnectionsView cv:
                        await cv.ExerciseSubTabRecyclingForTestAsync(() => WaitUiSettleAsync(dq)); break;
                    case "dns": await VisitTabsAsync("conns", "dns", "conns", "dns"); break;
                    case "settings" when win.CurrentShellPage is SettingsView sv:
                        var (cards, legacy, toggleOk) = sv.ExerciseAllCategoriesForTest();
                        Require(cards >= 5 && legacy == 0 && toggleOk,
                            $"SettingsView expander check failed (cards={cards}, legacy={legacy}, toggle={toggleOk})"); break;
                }
            }

            Require(win.HasAnimatedSettingsIconForTest, "Expected NavSettings to use dynamic AnimatedIcon");
            var dicts = Application.Current.Resources.ThemeDictionaries;
            Require(dicts.ContainsKey("Light") && dicts.ContainsKey("Dark") && dicts.ContainsKey("HighContrast"),
                "Expected App.xaml ThemeDictionaries to explicitly define Light, Dark, and HighContrast");
            Require(!dicts.ContainsKey("Default"), "Expected App.xaml ThemeDictionaries not to use Default key");
            Require(!string.IsNullOrWhiteSpace(UiKit.IconFontFamily.Source), "Expected valid UiKit.IconFontFamily");
            Require(win.HasExpectedShellAutomationIdsForTest, "Expected stable shell AutomationIds");
            return $"Visited {routes.Length} routes cleanly";
        });

        await RunCheckAsync("lifecycle.back_navigation", async () => {
            Require(win.CanNavigateBack, "Expected ContentFrame.CanGoBack == true after multi-page navigation");
            Require(win.IsBackButtonUiEnabled, "Expected AppTitleBar.IsBackButtonEnabled == true");
            Require(win.TryGoBack(), "First TryGoBack() returned false"); await WaitUiSettleAsync(dq);
            Require(win.ActiveTabKey == "tools", $"Expected 'tools' after first Back, got '{win.ActiveTabKey}'");
            Require(win.TryGoBack(), "Second TryGoBack() returned false"); await WaitUiSettleAsync(dq);
            Require(win.ActiveTabKey == "logs", $"Expected 'logs' after second Back, got '{win.ActiveTabKey}'");
            return "BackStack walked settings -> tools -> logs";
        });

        await RunCheckAsync("perf.logs_400", async () => {
            await VisitTabsAsync("dashboard"); win.ApplyLanguageImmediately("zh"); await WaitUiSettleAsync(dq);
            var (coldSyncMs, coldTotalMs) = await MeasureNavAsync("logs", cycles: 3);
            (metrics["logs.coldSyncNavMs"], metrics["logs.coldTotalMs"]) = (coldSyncMs, coldTotalMs);
            var lv = win.CurrentShellPage as LogsView; Require(lv != null, "Expected active page to be LogsView");
            var d = lv!.GetDiagnosticsSnapshot();
            Require(d.TotalFilteredCount == 400 && d.VisibleRowCount == 60 && d.HiddenEarlierCount == 340 && d.EarlierBannerVisible,
                $"Unexpected initial logs snapshot ({d.VisibleRowCount}/{d.TotalFilteredCount}, hidden={d.HiddenEarlierCount})");
            lv.TriggerExpandEarlierForTest(); await WaitUiSettleAsync(dq);
            var exp = lv.GetDiagnosticsSnapshot();
            Require(exp.VisibleRowCount == 140 && exp.HiddenEarlierCount == 260,
                $"Expected 140/260 after expand, got {exp.VisibleRowCount}/{exp.HiddenEarlierCount}");
            lv.SetLevelFilterForTest("error"); await WaitUiSettleAsync(dq);
            var errCount = lv.GetDiagnosticsSnapshot().TotalFilteredCount;
            Require(errCount is > 0 and < 400, $"Expected error subset count in (0, 400), got {errCount}");
            lv.SetLevelFilterForTest("all"); await WaitUiSettleAsync(dq);
            Require(lv.GetDiagnosticsSnapshot().VisibleRowCount == 60, "Expected window reset to 60 rows");
            for (var i = 1; i <= 10; i++) ctrl.Core.AppendGuiLog($"level=info msg=\"ring-rotate-burst #{i}\"");
            var latestSeq = ctrl.Core.GetRecentLogs()[^1].Sequence;
            var rotateMs = metrics["logs.ringRotate10Ms"] =
                await MeasureAsync(async () => { lv.Refresh(); await WaitUiSettleAsync(dq); });
            var postRot = lv.GetDiagnosticsSnapshot();
            Require(postRot.VisibleRowCount == 60 && postRot.LastRenderedSequence == latestSeq,
                $"Expected 60 rows / seq {latestSeq}, got {postRot.VisibleRowCount} / {postRot.LastRenderedSequence}");
            await VisitTabsAsync("dashboard");
            var offPage = lv.GetDiagnosticsSnapshot();
            Require(offPage.VisibleRowCount == 0, $"Expected off-page LogsView 0 live rows, got {offPage.VisibleRowCount}");
            Require(offPage.PooledRowCount is > 0 and <= 80, $"Expected pooled rows in (0, 80], got {offPage.PooledRowCount}");
            win.NavigateToTab("nodes");
            Require((win.CurrentShellPage as NodesView)?.HasRealizedItemsSourceForTest == true,
                "Expected cached NodesView to populate ItemsSource synchronously on Frame 0 re-entry");
            await WaitUiSettleAsync(dq);
            var (_, warmMs) = await MeasureNavAsync("logs", cycles: 2);
            metrics["logs.warmEnterMs"] = warmMs;
            Require(ReferenceEquals(win.CurrentShellPage, lv), "Expected LogsView cache hit (CacheSize=3)");
            Require(lv.GetDiagnosticsSnapshot().VisibleRowCount == 60, "Expected 60 visible rows on warm re-entry");
            var (restoreW, restoreH) = win.CurrentContentViewportMetrics;
            var origLang = ctrl.Store.CurrentLanguage;
            string[] toolbarLangs = ["zh", "en"];
            double[] toolbarWidths = [412, 480, 640, 719, 720, 772, 860, 920, 946, 1139, 1140, 1280];
            try {
                foreach (var lang in toolbarLangs) {
                    ctrl.Store.UpdateSettings(s => s.Language = lang);
                    lv.Refresh();
                    foreach (var w in toolbarWidths) {
                        (lv.Width, lv.HorizontalAlignment) = (w, HorizontalAlignment.Left);
                        lv.OnHostMetricsChanged(w, restoreH, true);
                        await WaitUiSettleAsync(dq, 1);
                        Require(lv.IsToolbarUnclippedForTest(out var tbDiag),
                            $"LogsView toolbar overlap/clipping at lang={lang}, w={w}: {tbDiag}");
                    }
                }
            } finally {
                (lv.Width, lv.HorizontalAlignment) = (double.NaN, HorizontalAlignment.Stretch);
                ctrl.Store.UpdateSettings(s => s.Language = origLang);
                lv.Refresh();
                lv.OnHostMetricsChanged(restoreW, restoreH, true);
                await WaitUiSettleAsync(dq);
            }
            Require(coldSyncMs < 500 && coldTotalMs < 1500 && warmMs < 600 && rotateMs < 400,
                $"Logs perf budget exceeded (coldSync={coldSyncMs}, coldTotal={coldTotalMs}, warm={warmMs}, rotate={rotateMs})");
            return $"coldSync={coldSyncMs}ms, coldTotal={coldTotalMs}ms, warm={warmMs}ms, rotate10={rotateMs}ms (cache hit)";
        });

        await RunCheckAsync("theme.switch_light_dark_system", async () => {
            (string Pref, ElementTheme Theme, bool? Dark)[] steps =
                [("light", ElementTheme.Light, false), ("dark", ElementTheme.Dark, true), ("system", ElementTheme.Default, null)];
            var ms = metrics["theme.roundTripMs"] = await MeasureAsync(async () => {
                foreach (var (pref, expTheme, expDark) in steps) {
                    ctrl.Store.UpdateSettings(s => s.Theme = pref); win.ApplyConfiguredTheme();
                    if (expDark.HasValue) await win.RefreshShellAndActiveTabAsync();
                    await WaitUiSettleAsync(dq);
                    Require(win.CurrentRootRequestedTheme == expTheme,
                        $"Expected {expTheme} for '{pref}', got {win.CurrentRootRequestedTheme}");
                    if (expDark.HasValue) {
                        Require(UiKit.IsDarkTheme == expDark.Value, $"Expected IsDarkTheme == {expDark.Value} in {pref} mode");
                        await VisitTabsAsync("dashboard", "nodes", "logs", "settings");
                    }
                }
            });
            return $"Light -> Dark -> System verified across 4 views ({ms}ms)";
        });

        await RunCheckAsync("i18n.switch_zh_en_zh", async () => {
            async Task ApplyAndVerifyNavAsync(string lang, string dLbl, string lLbl, string sLbl) {
                ctrl.Store.UpdateSettings(s => s.Language = lang); win.ApplyLanguageImmediately(lang); await WaitUiSettleAsync(dq);
                Require(win.CurrentNavDashboardLabel == dLbl && win.CurrentNavLogsLabel == lLbl
                    && win.CurrentNavSettingsLabel == sLbl,
                    $"{lang} nav mismatch: {win.CurrentNavDashboardLabel}/{win.CurrentNavLogsLabel}/{win.CurrentNavSettingsLabel}");
            }
            (string Tab, string Title)[] enTabs =
                [("dashboard", "Home"), ("nodes", "Nodes & Groups"), ("subs", "Profiles"), ("logs", "Logs"), ("settings", "Settings")];
            var ms = metrics["i18n.roundTripMs"] = await MeasureAsync(async () => {
                await ApplyAndVerifyNavAsync("en", "Home", "Logs", "Settings");
                foreach (var (tab, title) in enTabs) {
                    win.NavigateToTab(tab); await WaitUiSettleAsync(dq, cycles: 2);
                    Require(win.CurrentPageHeaderTitle == title,
                        $"Expected EN title '{title}' on '{tab}', got '{win.CurrentPageHeaderTitle}'");
                    if (tab == "logs" && win.CurrentShellPage is LogsView lv) {
                        var d = lv.GetDiagnosticsSnapshot();
                        Require(d.WrapLabelText == "Wrap" && d.CopyLabelText == "Copy"
                            && d.EarlierBannerText.StartsWith("Load earlier logs", StringComparison.Ordinal),
                            $"EN LogsView labels mismatch: '{d.WrapLabelText}' / '{d.CopyLabelText}' / '{d.EarlierBannerText}'");
                    }
                }
                await ApplyAndVerifyNavAsync("zh", "控制台", "运行日志", "设置");
            });
            return $"zh -> en -> zh verified with cache eviction ({ms}ms)";
        });

        await RunCheckAsync("lifecycle.deep_sleep_restore", async () => {
            var maxJson = MainWindow.FormatWindowBoundsJson(120, 80, 1980, 1260, 1320, 840, 144, maximized: true);
            Require(MainWindow.TryParseWindowBoundsJson(maxJson, out var mx, out var my, out var mlw, out var mlh, out var mMax)
                && mx == 120 && my == 80 && mlw == 1320 && mlh == 840 && mMax,
                $"Maximized bounds round-trip failed ({mx},{my},{mlw}x{mlh},max={mMax})");
            Require(MainWindow.TryParseWindowBoundsJson(
                "{\"x\":60,\"y\":40,\"w\":1400,\"h\":820,\"ew\":1400,\"eh\":820,\"dpi\":96}",
                out _, out _, out var llw, out var llh, out var lMax) && llw == 1400 && llh == 820 && !lMax,
                $"Legacy window bounds parse failed ({llw}x{llh},max={lMax})");
            Require(MainWindow.TryParseWindowBoundsJson(
                "{\"x\":50,\"y\":50,\"w\":2450,\"h\":734,\"ew\":1400,\"eh\":419,\"dpi\":168}",
                out _, out _, out var clw, out var clh, out var cMax) && clw == 1400 && clh == 420 && !cMax,
                $"High-DPI min-height clamp failed ({clw}x{clh})");
            Require(!MainWindow.TryParseWindowBoundsJson(
                "{\"x\":-32000,\"y\":-32000,\"ew\":160,\"eh\":28,\"dpi\":96}",
                out _, out _, out _, out _, out _),
                "Expected minimized off-screen bounds to be rejected");
            await VisitTabsAsync("groups");
            Require(win.ActiveTabKey == "nodes", $"Expected 'nodes' for groups sub-tab, got '{win.ActiveTabKey}'");
            win.HideToTray(); Require(win.IsHiddenInTray, "Expected IsHiddenInTray == true after HideToTray()");
            win.EnterDeepSleep(); await WaitUiSettleAsync(dq);
            Require(win.IsDeepSleeping && !win.HasFrameContent && win.BackStackCount == 0,
                $"Deep Sleep failed (sleep={win.IsDeepSleeping}, content={win.HasFrameContent}, back={win.BackStackCount})");
            win.RestoreAndActivate(); await WaitUiSettleAsync(dq, cycles: 3);
            Require(!win.IsHiddenInTray && !win.IsDeepSleeping && win.HasFrameContent && win.ActiveTabKey == "nodes",
                $"Restore invariant failed (hidden={win.IsHiddenInTray}, sleep={win.IsDeepSleeping}, tab={win.ActiveTabKey})");
            return "HideToTray -> EnterDeepSleep -> RestoreAndActivate clean";
        });

        var unhandled = app.SnapshotUnhandledExceptions();
        AddCheck("stability.zero_unhandled_exceptions", unhandled.Count == 0, 0,
            unhandled.Count == 0 ? "0 unhandled exceptions" : string.Join(" | ", unhandled));
        var uiErrors = win.SnapshotErrorToasts();
        AddCheck("stability.zero_ui_error_toasts", uiErrors.Count == 0, 0,
            uiErrors.Count == 0 ? "0 UI error toasts" : string.Join(" | ", uiErrors));

        var allPassed = checks.All(c => c.Passed);
        if (!string.IsNullOrWhiteSpace(reportPath)) {
            if (Path.GetDirectoryName(Path.GetFullPath(reportPath)) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
            var report = new UiSelfTestReport {
                Passed = allPassed, AppVersion = AppConstants.AppVersion,
                IsNativeAot = !RuntimeFeature.IsDynamicCodeSupported,
                RuntimeDescription = RuntimeInformation.FrameworkDescription,
                TotalDurationMs = Round(totalSw.Elapsed.TotalMilliseconds, 2),
                UnhandledExceptionCount = unhandled.Count, UnhandledExceptions = unhandled,
                MetricsMs = metrics, Checks = checks
            };
            FileUtils.WriteTextAtomic(reportPath, JsonSerializer.Serialize(report, DartJsonContext.Default.UiSelfTestReport));
        }
        return allPassed ? 0 : 1;
    }

    private static async Task RunSubsDialogAndRawEditorProbesAsync(
        MainWindow win, XamlRoot dlgRoot, Dictionary<string, double> metrics) {
        var multiProbe = AppDialogs.MakeBox(
            "Profile Content", "port: 7890\nsocks-port: 7891\nproxies:\n  - name: N1", multiline: true);
        Require(multiProbe.AcceptsReturn && multiProbe.Text.Contains("socks-port: 7891", StringComparison.Ordinal)
            && multiProbe.Text.Contains("proxies:", StringComparison.Ordinal),
            $"Expected multiline MakeBox to preserve all lines, got '{multiProbe.Text}'");

        int selectedIdx = -1; double barW = 0, item0W = 0;
        var (bar, navItems, getSelected, select) = AppDialogs.CreateDialogSelectorBar(
            [("手动填写", "\uE70F"), ("链接 / 批量导入", "\uE71B")], idx => selectedIdx = idx);
        var probeDlg = UiKit.CreateDialog(dlgRoot, "DialogTopNavProbe");
        (probeDlg.Content, probeDlg.CloseButtonText) = (UiKit.VStack(8, bar, new TextBox { Header = "Probe" }), "OK");
        bar.Loaded += (_, _) => { (barW, item0W) = (bar.ActualWidth, navItems[0].ActualWidth); select(1); probeDlg.Hide(); };
        await probeDlg.ShowAsync();
        metrics["dialog.topNavItem0Frame0W"] = Round(item0W, 2);
        Require(barW > 40, $"Dialog top NavigationView failed to mount (w={barW})");
        Require(selectedIdx == 1 && getSelected() == 1 && ReferenceEquals(bar.SelectedItem, navItems[1]),
            $"Dialog top NavigationView switch failed (idx={selectedIdx}, active={getSelected()})");

        var rawLines = new List<string>(10_000) { "mixed-port: 7890", "proxy-groups:" };
        var wideMembers = Enumerable.Range(1, 140).Select(static k =>
            $"\"{(k % 4) switch { 0 => "🇭🇰 香港", 1 => "🇯🇵 日本", 2 => "🇺🇸 美国", _ => "🇸🇬 新加坡" }} IEPL-{k:000}\"");
        var wideGroup = "  - { name: \"🚀 节点选择\", type: select, proxies: [" + string.Join(", ", wideMembers) + "] }";
        for (var g = 0; g < 32; g++) rawLines.Add(wideGroup);
        for (var r = rawLines.Count; r < 10_000; r++) rawLines.Add($"  - DOMAIN-SUFFIX,rule{r}.example.com,🚀 节点选择");
        var rawYaml = string.Join('\n', rawLines);
        var ownerHwnd = WinRT.Interop.WindowNative.GetWindowHandle(win);

        double rawOpenMs = 0, hAvgMs = 0, vAvgMs = 0; bool foundHit = false, caretMoved = false, editedChanged = false;
        int roundTripLen = 0, maxColsBefore = 0, maxColsAfterDelete = -1; Windows.UI.Color lightBg = default, darkBg = default;
        var rawOpenSw = Stopwatch.StartNew();
        static double BenchLoop(int n, Action<int> step) { var sw = Stopwatch.StartNew(); for (var i = 0; i < n; i++) step(i); return sw.Elapsed.TotalMilliseconds / n; }
        await RawProfileEditorWindow.ShowModalAsync(
            ownerHwnd, "RawEditorPerfProbe", rawYaml, UiKit.IsDarkTheme, isEn: false, _ => Task.FromResult<string?>(null), ed => {
                void HookFirstFrame() {
                    EventHandler<object>? onRender = null;
                    onRender = (_, _) => {
                        CompositionTarget.Rendering -= onRender; rawOpenMs = rawOpenSw.Elapsed.TotalMilliseconds;
                        ed.DispatcherQueue.TryEnqueue(() => {
                            hAvgMs = BenchLoop(40, s => { ed.SetLeftColForTest(s * 16); ed.EditorRoot.UpdateLayout(); });
                            vAvgMs = BenchLoop(25, s => { ed.SetTopLineForTest(s * 400); ed.EditorRoot.UpdateLayout(); });
                            foundHit = ed.FindNextForTest("rule9999.example.com"); caretMoved = ed.VerifyCaretMovesForTest();
                            ed.InsertTextForTest("# test"); editedChanged = ed.ReadNormalizedText().Length != rawYaml.Length;
                            ed.UndoForTest(); roundTripLen = ed.ReadNormalizedText().Length;
                            ed.ApplyThemeForTest(false); lightBg = ed.EditorBgColorForTest;
                            ed.ApplyThemeForTest(true); darkBg = ed.EditorBgColorForTest;
                            ed.ApplyThemeForTest(UiKit.IsDarkTheme); maxColsBefore = ed.MaxColsForTest;
                            ed.SelectAllForTest(); ed.DeleteSelectionForTest(); maxColsAfterDelete = ed.MaxColsForTest;
                            ed.UndoForTest(); ed.CloseForTest();
                        });
                    };
                    CompositionTarget.Rendering += onRender;
                }
                if (ed.EditorRoot.IsLoaded) HookFirstFrame();
                else {
                    RoutedEventHandler? onL = null;
                    onL = (_, _) => { ed.EditorRoot.Loaded -= onL; HookFirstFrame(); };
                    ed.EditorRoot.Loaded += onL;
                }
            });
        await WaitUiSettleAsync(win.DispatcherQueue, cycles: 1);
        (metrics["rawEditor.openMs"], metrics["rawEditor.hScrollAvgMs"], metrics["rawEditor.vScrollAvgMs"]) =
            (Round(rawOpenMs, 2), Round(hAvgMs, 3), Round(vAvgMs, 3));
        Require(Win32Native.IsWindowEnabled(ownerHwnd), "MainWindow was not re-enabled after WinUI 3 modal editor closed");
        Require(foundHit && caretMoved && editedChanged && roundTripLen == rawYaml.Length,
            $"WinUI 3 raw editor check failed (found={foundHit}, edited={editedChanged}, len={roundTripLen}/{rawYaml.Length})");
        Require(lightBg != darkBg, $"WinUI 3 raw editor live theme switch failed (light={lightBg}, dark={darkBg})");
        Require(maxColsBefore > 200 && maxColsAfterDelete == 0,
            $"WinUI 3 raw editor _maxCols shrink failed (before={maxColsBefore}, after={maxColsAfterDelete})");
        Require(hAvgMs < 5.0 && vAvgMs < 5.0, $"WinUI 3 raw editor scroll too slow: h={hAvgMs:F2}ms, v={vAvgMs:F2}ms");
    }

    private static void VerifyTopHeaderCentered(Page page, string pageKey, Dictionary<string, double> metrics) {
        var card = page.Content is StackPanel { Children.Count: > 0 } root ? root.Children[0] as Border : null;
        var grid = card?.Child as Grid;
        Require(grid is { Children.Count: >= 3 } && card!.ActualHeight > 0, $"Expected top command header card on '{pageKey}'");
        Require(grid!.RowDefinitions.Count == 1 && grid.RowSpacing == 0, $"Expected unwrapped 1-row top header on '{pageKey}'");
        double GapDiff(FrameworkElement el, string label) {
            Require(el.ActualHeight > 0, $"Header child '{label}' height was 0 on '{pageKey}'");
            var y = el.TransformToVisual(card!).TransformPoint(new(0, 0)).Y;
            var diff = Round(Abs((y - card!.BorderThickness.Top)
                - (card.ActualHeight - card.BorderThickness.Bottom - (y + el.ActualHeight))), 2);
            Require(diff <= 2.0, $"Top header '{pageKey}.{label}' not vertically centered (diff={diff})");
            return diff;
        }
        var maxDiff = grid.Children[1] is FrameworkElement { Visibility: Visibility.Visible, ActualHeight: > 0 } b
            ? GapDiff(b, "badge") : 0.0;
        var rightEl = grid.Children[2] as FrameworkElement; Require(rightEl != null, $"Expected rightActions element on '{pageKey}'");
        maxDiff = Max(maxDiff, GapDiff(rightEl!, "rightActions"));
        if (rightEl is CommandBar { PrimaryCommands.Count: > 0 } cb
            && cb.PrimaryCommands[0] is FrameworkElement { Visibility: Visibility.Visible, ActualHeight: > 0 } cmd)
            maxDiff = Max(maxDiff, GapDiff(cmd, "firstCmd"));
        metrics[$"header.{pageKey}GapDiff"] = maxDiff;
    }

    private static void Require(bool cond, string msg) { if (!cond) throw new InvalidOperationException(msg); }
    private static async Task WaitUiSettleAsync(DispatcherQueue dq, int cycles = 2) {
        for (var i = 0; i < cycles; i++) {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!dq.TryEnqueue(DispatcherQueuePriority.Low, () => tcs.TrySetResult())) tcs.TrySetResult();
            await tcs.Task; await Task.Delay(25);
        }
    }
}
