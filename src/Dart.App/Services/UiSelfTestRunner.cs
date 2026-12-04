using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using Dart.App.Helpers;
using Dart.App.Views;
using Dart.Core.Models;
using Dart.Core.Serialization;
using Dart.Core.Storage;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace Dart.App.Services;

/// <summary>
/// Isolated in-process WinUI 3 UI verification harness invoked via <c>--ui-selftest [report.json]</c>.
/// Drives the real <see cref="MainWindow"/> visual tree to verify page lifecycle, caching, BackStack,
/// theme/language hot-switching, 400-log rendering performance &amp; windowing invariants, and Deep Sleep
/// release/restore without touching real user data, Mihomo, System Proxy, or TUN.
/// </summary>
internal static class UiSelfTestRunner
{
    public static async Task<int> RunAsync(App app, MainWindow win, string? reportPath)
    {
        var totalSw = Stopwatch.StartNew();
        var checks = new List<UiSelfTestCheckResult>();
        var metrics = new Dictionary<string, double>(StringComparer.Ordinal);
        var ctrl = app.Controller;

        async Task RunCheckAsync(string name, Func<Task<string>> body)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                var detail = await body();
                sw.Stop();
                checks.Add(new UiSelfTestCheckResult
                {
                    Name = name,
                    Passed = true,
                    DurationMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2),
                    Detail = detail
                });
            }
            catch (Exception ex)
            {
                sw.Stop();
                checks.Add(new UiSelfTestCheckResult
                {
                    Name = name,
                    Passed = false,
                    DurationMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2),
                    Detail = ex.Message
                });
            }
        }

        // Wait for initial window & dashboard render to settle
        await WaitUiSettleAsync(win.DispatcherQueue, cycles: 3);

        await RunCheckAsync("seed.test_data", async () =>
        {
            ctrl.Store.UpdateSettings(s =>
            {
                s.Language = "zh";
                s.Theme = "system";
                s.Notifications = false;
            });
            win.ApplyConfiguredTheme();
            win.ApplyLanguageImmediately("zh");

            var regions = new[] { "🇭🇰 香港", "🇯🇵 日本", "🇺🇸 美国", "🇸🇬 新加坡", "🇩🇪 德国", "🇹🇼 台湾", "🇬🇧 英国", "🇰🇷 韩国" };
            var nodes = new List<ProxyNode>(80);
            for (var i = 0; i < 80; i++)
            {
                nodes.Add(new ProxyNode
                {
                    Name = $"{regions[i % regions.Length]} Node-{i + 1:00}",
                    Type = (i % 3) switch { 0 => "vless", 1 => "trojan", _ => "ss" },
                    Server = $"node{i + 1}.example.invalid",
                    Port = 443,
                    Uuid = "00000000-0000-0000-0000-000000000001",
                    Password = "test-password",
                    Cipher = "aes-256-gcm"
                });
            }

            ctrl.Store.SaveSubscription(new HydratedSubscription
            {
                Id = "selftest-profile",
                Name = "SelfTest Profile",
                Format = "yaml",
                NodeCount = nodes.Count,
                UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Nodes = nodes,
                ClashRules =
                [
                    "DOMAIN-SUFFIX,example.com,🚀 节点选择",
                    "IP-CIDR,10.0.0.0/8,DIRECT",
                    "MATCH,🚀 节点选择"
                ]
            }, makeActiveIfNone: true);

            ctrl.Core.ClearLogs();
            for (var i = 1; i <= 400; i++)
            {
                var levelToken = (i % 10) switch
                {
                    0 => "level=error",
                    3 => "level=warning",
                    6 => "level=debug",
                    _ => "level=info"
                };
                var wrappedPayload = (i % 4 == 0)
                    ? " detail=long-wrapped-log-payload-for-directwrite-layout-regression-check-abcdefghijklmnopqrstuvwxyz-0123456789"
                    : "";
                ctrl.Core.AppendGuiLog($"{levelToken} msg=\"selftest log #{i:000}\"{wrappedPayload}");
            }

            await WaitUiSettleAsync(win.DispatcherQueue);
            var recent = ctrl.Core.GetRecentLogs();
            Require(recent.Count == 400, $"Expected 400 seeded logs, got {recent.Count}");
            return $"Seeded {nodes.Count} nodes + {recent.Count} logs";
        });

        await RunCheckAsync("lifecycle.all_pages", async () =>
        {
            var routeSequence = new (string NavArg, string ExpectedTab, string ExpectedZhTitle)[]
            {
                ("dashboard", "dashboard", "控制台"),
                ("nodes", "nodes", "代理与策略"),
                ("groups", "nodes", "代理与策略"),
                ("subs", "subs", "节点管理"),
                ("rules", "rules", "分流规则"),
                ("conns", "conns", "实时连接"),
                ("dns", "dns", "DNS 记录"),
                ("logs", "logs", "运行日志"),
                ("tools", "tools", "诊断工具"),
                ("settings", "settings", "设置")
            };

            foreach (var (navArg, expectedTab, expectedTitle) in routeSequence)
            {
                var navSw = Stopwatch.StartNew();
                var syncSw = Stopwatch.StartNew();
                win.NavigateToTab(navArg);
                syncSw.Stop();
                await WaitUiSettleAsync(win.DispatcherQueue);
                navSw.Stop();

                metrics[$"nav.{navArg}Ms"] = Math.Round(navSw.Elapsed.TotalMilliseconds, 2);
                if (navArg == "nodes")
                    metrics["nodes.coldSyncNavMs"] = Math.Round(syncSw.Elapsed.TotalMilliseconds, 2);
                Require(win.HasFrameContent, $"Frame content null after navigating to '{navArg}'");
                Require(string.Equals(win.ActiveTabKey, expectedTab, StringComparison.Ordinal),
                    $"Expected active tab '{expectedTab}' for '{navArg}', got '{win.ActiveTabKey}'");
                Require(string.Equals(win.CurrentShellPage?.TabKey, expectedTab, StringComparison.Ordinal),
                    $"Expected mounted page '{expectedTab}' for '{navArg}', got '{win.CurrentShellPage?.TabKey ?? "null"}'");
                Require(string.Equals(win.CurrentPageHeaderTitle, expectedTitle, StringComparison.Ordinal),
                    $"Expected header '{expectedTitle}' for '{navArg}', got '{win.CurrentPageHeaderTitle}'");

                // Exercise NativeAOT WinRT vector ItemsSource paths on NodesView & RulesView before leaving them
                if (navArg == "nodes" && win.CurrentShellPage is NodesView nv)
                {
                    metrics["nodes.createdRows"] = nv.CreatedPairRowCountForTest;
                    VerifyTopHeaderCentered(nv, "nodes", metrics);
                    nv.TriggerSearchSuggestionsForTest("Node-01");
                    nv.TriggerSearchSuggestionsForTest("__no_such_node__");
                    nv.TriggerSearchSuggestionsForTest("");
                    await WaitUiSettleAsync(win.DispatcherQueue);
                }
                else if (navArg == "subs" && win.Content?.XamlRoot is { } dlgRoot)
                {
                    if (win.CurrentShellPage is ProfilesView pv)
                        VerifyTopHeaderCentered(pv, "subs", metrics);
                    var selectedIdx = -1;
                    double barW = 0;
                    double item0W = 0;
                    var (bar, navItems, getSelected, select) = Dart.App.Dialogs.AppDialogs.CreateDialogSelectorBar(
                        [("手动填写", "\uE70F"), ("链接 / 批量导入", "\uE71B")],
                        idx => selectedIdx = idx);
                    var probeDlg = UiKit.CreateDialog(dlgRoot, "DialogTopNavProbe");
                    probeDlg.Content = UiKit.VStack(8, bar, new Microsoft.UI.Xaml.Controls.TextBox { Header = "Probe" });
                    probeDlg.CloseButtonText = "OK";
                    bar.Loaded += (_, _) =>
                    {
                        barW = bar.ActualWidth;
                        item0W = navItems[0].ActualWidth;
                        select(1);
                        probeDlg.Hide();
                    };
                    await probeDlg.ShowAsync();
                    metrics["dialog.topNavItem0Frame0W"] = Math.Round(item0W, 2);
                    Require(barW > 40, $"Dialog top NavigationView failed to mount (w={barW})");
                    Require(selectedIdx == 1 && getSelected() == 1 && ReferenceEquals(bar.SelectedItem, navItems[1]),
                        $"Dialog top NavigationView switch failed (idx={selectedIdx}, active={getSelected()})");
                }
                else if (navArg == "rules" && win.CurrentShellPage is RulesView rv)
                {
                    VerifyTopHeaderCentered(rv, "rules", metrics);
                    await rv.SelectSubTabForTestAsync("remote");
                    await WaitUiSettleAsync(win.DispatcherQueue);
                    await rv.SelectSubTabForTestAsync("live");
                    await WaitUiSettleAsync(win.DispatcherQueue);
                    await rv.SelectSubTabForTestAsync("local");
                    await WaitUiSettleAsync(win.DispatcherQueue);
                }
                else if (navArg == "dns")
                {
                    foreach (var rapidTab in new[] { "conns", "dns", "conns", "dns" })
                    {
                        win.NavigateToTab(rapidTab);
                        await WaitUiSettleAsync(win.DispatcherQueue);
                    }
                }
            }

            Require(win.HasAnimatedSettingsIconForTest, "Expected NavSettings to use dynamic AnimatedIcon");
            return $"Visited {routeSequence.Length} routes cleanly";
        });

        await RunCheckAsync("lifecycle.back_navigation", async () =>
        {
            Require(win.CanNavigateBack, "Expected ContentFrame.CanGoBack == true after multi-page navigation");
            Require(win.IsBackButtonUiEnabled, "Expected AppTitleBar.IsBackButtonEnabled == true");

            Require(win.TryGoBack(), "First TryGoBack() returned false");
            await WaitUiSettleAsync(win.DispatcherQueue);
            Require(win.ActiveTabKey == "tools", $"Expected 'tools' after first Back, got '{win.ActiveTabKey}'");

            Require(win.TryGoBack(), "Second TryGoBack() returned false");
            await WaitUiSettleAsync(win.DispatcherQueue);
            Require(win.ActiveTabKey == "logs", $"Expected 'logs' after second Back, got '{win.ActiveTabKey}'");

            return "BackStack walked settings -> tools -> logs";
        });

        await RunCheckAsync("perf.logs_400", async () =>
        {
            // Force a true cold entry into LogsView by evicting Frame cache via ApplyLanguageImmediately("zh")
            win.NavigateToTab("dashboard");
            await WaitUiSettleAsync(win.DispatcherQueue);
            win.ApplyLanguageImmediately("zh");
            await WaitUiSettleAsync(win.DispatcherQueue);

            var syncSw = Stopwatch.StartNew();
            var totalLogSw = Stopwatch.StartNew();
            win.NavigateToTab("logs");
            syncSw.Stop();
            await WaitUiSettleAsync(win.DispatcherQueue, cycles: 3);
            totalLogSw.Stop();

            var coldSyncMs = Math.Round(syncSw.Elapsed.TotalMilliseconds, 2);
            var coldTotalMs = Math.Round(totalLogSw.Elapsed.TotalMilliseconds, 2);
            metrics["logs.coldSyncNavMs"] = coldSyncMs;
            metrics["logs.coldTotalMs"] = coldTotalMs;

            var logsView = win.CurrentShellPage as LogsView;
            Require(logsView != null, "Expected active page to be LogsView");

            var diag = logsView!.GetDiagnosticsSnapshot();
            Require(diag.TotalFilteredCount == 400, $"Expected 400 filtered logs, got {diag.TotalFilteredCount}");
            Require(diag.VisibleRowCount == 60, $"Expected initial tail window of 60 rows, got {diag.VisibleRowCount}");
            Require(diag.HiddenEarlierCount == 340, $"Expected 340 hidden earlier logs, got {diag.HiddenEarlierCount}");
            Require(diag.EarlierBannerVisible, "Expected load-earlier banner to be visible when 340 logs are hidden");

            // Expand earlier logs (60 -> 140)
            logsView.TriggerExpandEarlierForTest();
            await WaitUiSettleAsync(win.DispatcherQueue);
            var expanded = logsView.GetDiagnosticsSnapshot();
            Require(expanded.VisibleRowCount == 140, $"Expected 140 rows after expand, got {expanded.VisibleRowCount}");
            Require(expanded.HiddenEarlierCount == 260, $"Expected 260 hidden rows after expand, got {expanded.HiddenEarlierCount}");

            // Filter to error -> reset to all (resets window to 60)
            logsView.SetLevelFilterForTest("error");
            await WaitUiSettleAsync(win.DispatcherQueue);
            var errDiag = logsView.GetDiagnosticsSnapshot();
            Require(errDiag.TotalFilteredCount > 0 && errDiag.TotalFilteredCount < 400,
                $"Expected error subset count in (0, 400), got {errDiag.TotalFilteredCount}");

            logsView.SetLevelFilterForTest("all");
            await WaitUiSettleAsync(win.DispatcherQueue);
            var resetDiag = logsView.GetDiagnosticsSnapshot();
            Require(resetDiag.VisibleRowCount == 60, $"Expected window reset to 60 rows, got {resetDiag.VisibleRowCount}");

            // Stream 10 new logs at the 400-log cap and measure incremental ring-buffer refresh
            for (var i = 1; i <= 10; i++)
                ctrl.Core.AppendGuiLog($"level=info msg=\"ring-rotate-burst #{i}\"");
            var latestSeq = ctrl.Core.GetRecentLogs()[^1].Sequence;

            var rotSw = Stopwatch.StartNew();
            logsView.Refresh();
            await WaitUiSettleAsync(win.DispatcherQueue);
            rotSw.Stop();
            var rotateMs = Math.Round(rotSw.Elapsed.TotalMilliseconds, 2);
            metrics["logs.ringRotate10Ms"] = rotateMs;

            var postRot = logsView.GetDiagnosticsSnapshot();
            Require(postRot.VisibleRowCount == 60, $"Expected 60 visible rows after rotation, got {postRot.VisibleRowCount}");
            Require(postRot.LastRenderedSequence == latestSeq,
                $"Expected last rendered sequence {latestSeq}, got {postRot.LastRenderedSequence}");

            // Verify CacheSize=3 keeps dashboard + nodes + logs cached AND off-page LogsView releases live rows
            win.NavigateToTab("dashboard");
            await WaitUiSettleAsync(win.DispatcherQueue);
            var offPage = logsView.GetDiagnosticsSnapshot();
            Require(offPage.VisibleRowCount == 0, $"Expected off-page LogsView to release live rows, got {offPage.VisibleRowCount}");
            Require(offPage.PooledRowCount is > 0 and <= 80, $"Expected pooled rows in (0, 80], got {offPage.PooledRowCount}");

            win.NavigateToTab("nodes");
            Require((win.CurrentShellPage as NodesView)?.HasRealizedItemsSourceForTest == true,
                "Expected cached NodesView to populate ItemsSource synchronously on Frame 0 re-entry");
            await WaitUiSettleAsync(win.DispatcherQueue);

            var warmSw = Stopwatch.StartNew();
            win.NavigateToTab("logs");
            await WaitUiSettleAsync(win.DispatcherQueue, cycles: 2);
            warmSw.Stop();
            var warmMs = Math.Round(warmSw.Elapsed.TotalMilliseconds, 2);
            metrics["logs.warmEnterMs"] = warmMs;

            Require(ReferenceEquals(win.CurrentShellPage, logsView),
                "Expected LogsView cache hit after visiting dashboard -> nodes -> logs (CacheSize=3)");
            var warmDiag = logsView.GetDiagnosticsSnapshot();
            Require(warmDiag.VisibleRowCount == 60, $"Expected 60 visible rows on warm re-entry, got {warmDiag.VisibleRowCount}");

            // Generous performance regression ceilings (safe for slow CI WARP VMs while catching 400-row stalls)
            Require(coldSyncMs < 500, $"Logs cold sync nav exceeded 500ms budget ({coldSyncMs}ms)");
            Require(coldTotalMs < 1500, $"Logs cold total enter exceeded 1500ms budget ({coldTotalMs}ms)");
            Require(warmMs < 600, $"Logs warm re-enter exceeded 600ms budget ({warmMs}ms)");
            Require(rotateMs < 400, $"Logs 10-entry ring rotation exceeded 400ms budget ({rotateMs}ms)");

            return $"coldSync={coldSyncMs}ms, coldTotal={coldTotalMs}ms, warm={warmMs}ms, rotate10={rotateMs}ms, rows=60/400 (cache hit)";
        });

        await RunCheckAsync("theme.switch_light_dark_system", async () =>
        {
            var themeSw = Stopwatch.StartNew();

            ctrl.Store.UpdateSettings(s => s.Theme = "light");
            win.ApplyConfiguredTheme();
            await win.RefreshShellAndActiveTabAsync();
            await WaitUiSettleAsync(win.DispatcherQueue);
            Require(win.CurrentRootRequestedTheme == ElementTheme.Light, $"Expected Light theme, got {win.CurrentRootRequestedTheme}");
            Require(!UiKit.IsDarkTheme, "Expected UiKit.IsDarkTheme == false in Light mode");

            foreach (var tab in new[] { "dashboard", "nodes", "logs", "settings" })
            {
                win.NavigateToTab(tab);
                await WaitUiSettleAsync(win.DispatcherQueue);
            }

            ctrl.Store.UpdateSettings(s => s.Theme = "dark");
            win.ApplyConfiguredTheme();
            await win.RefreshShellAndActiveTabAsync();
            await WaitUiSettleAsync(win.DispatcherQueue);
            Require(win.CurrentRootRequestedTheme == ElementTheme.Dark, $"Expected Dark theme, got {win.CurrentRootRequestedTheme}");
            Require(UiKit.IsDarkTheme, "Expected UiKit.IsDarkTheme == true in Dark mode");

            foreach (var tab in new[] { "dashboard", "nodes", "logs", "settings" })
            {
                win.NavigateToTab(tab);
                await WaitUiSettleAsync(win.DispatcherQueue);
            }

            ctrl.Store.UpdateSettings(s => s.Theme = "system");
            win.ApplyConfiguredTheme();
            await WaitUiSettleAsync(win.DispatcherQueue);
            Require(win.CurrentRootRequestedTheme == ElementTheme.Default, $"Expected Default theme for system, got {win.CurrentRootRequestedTheme}");

            themeSw.Stop();
            metrics["theme.roundTripMs"] = Math.Round(themeSw.Elapsed.TotalMilliseconds, 2);
            return $"Light -> Dark -> System verified across 4 views ({metrics["theme.roundTripMs"]}ms)";
        });

        await RunCheckAsync("i18n.switch_zh_en_zh", async () =>
        {
            var langSw = Stopwatch.StartNew();

            ctrl.Store.UpdateSettings(s => s.Language = "en");
            win.ApplyLanguageImmediately("en");
            await WaitUiSettleAsync(win.DispatcherQueue);

            Require(win.CurrentNavDashboardLabel == "Home", $"Expected 'Home', got '{win.CurrentNavDashboardLabel}'");
            Require(win.CurrentNavLogsLabel == "Logs", $"Expected 'Logs', got '{win.CurrentNavLogsLabel}'");
            Require(win.CurrentNavSettingsLabel == "Settings", $"Expected 'Settings', got '{win.CurrentNavSettingsLabel}'");

            var enRoutes = new (string Tab, string Title)[]
            {
                ("dashboard", "Home"),
                ("nodes", "Proxies & Groups"),
                ("logs", "Logs"),
                ("settings", "Settings")
            };
            foreach (var (tab, expectedTitle) in enRoutes)
            {
                win.NavigateToTab(tab);
                await WaitUiSettleAsync(win.DispatcherQueue, cycles: 2);
                Require(win.CurrentPageHeaderTitle == expectedTitle,
                    $"Expected EN title '{expectedTitle}' on '{tab}', got '{win.CurrentPageHeaderTitle}'");
                if (tab == "logs" && win.CurrentShellPage is LogsView lv)
                {
                    var d = lv.GetDiagnosticsSnapshot();
                    Require(d.WrapLabelText == "Wrap", $"Expected EN Wrap label, got '{d.WrapLabelText}'");
                    Require(d.CopyLabelText == "Copy", $"Expected EN Copy label, got '{d.CopyLabelText}'");
                    Require(d.EarlierBannerText.StartsWith("Load earlier logs", StringComparison.Ordinal),
                        $"Expected EN earlier banner, got '{d.EarlierBannerText}'");
                }
            }

            ctrl.Store.UpdateSettings(s => s.Language = "zh");
            win.ApplyLanguageImmediately("zh");
            await WaitUiSettleAsync(win.DispatcherQueue);
            Require(win.CurrentNavDashboardLabel == "控制台", $"Expected '控制台', got '{win.CurrentNavDashboardLabel}'");
            Require(win.CurrentNavLogsLabel == "运行日志", $"Expected '运行日志', got '{win.CurrentNavLogsLabel}'");
            Require(win.CurrentNavSettingsLabel == "设置", $"Expected '设置', got '{win.CurrentNavSettingsLabel}'");

            langSw.Stop();
            metrics["i18n.roundTripMs"] = Math.Round(langSw.Elapsed.TotalMilliseconds, 2);
            return $"zh -> en -> zh verified with cache eviction ({metrics["i18n.roundTripMs"]}ms)";
        });

        await RunCheckAsync("lifecycle.deep_sleep_restore", async () =>
        {
            win.NavigateToTab("groups");
            await WaitUiSettleAsync(win.DispatcherQueue);
            Require(win.ActiveTabKey == "nodes", $"Expected 'nodes' for groups sub-tab, got '{win.ActiveTabKey}'");

            win.HideToTray();
            Require(win.IsHiddenInTray, "Expected IsHiddenInTray == true after HideToTray()");

            win.EnterDeepSleep();
            await WaitUiSettleAsync(win.DispatcherQueue);
            Require(win.IsDeepSleeping, "Expected IsDeepSleeping == true after EnterDeepSleep()");
            Require(!win.HasFrameContent, "Expected ContentFrame.Content == null during Deep Sleep");
            Require(win.BackStackCount == 0, $"Expected BackStackCount == 0 during Deep Sleep, got {win.BackStackCount}");

            win.RestoreAndActivate();
            await WaitUiSettleAsync(win.DispatcherQueue, cycles: 3);
            Require(!win.IsHiddenInTray, "Expected IsHiddenInTray == false after RestoreAndActivate()");
            Require(!win.IsDeepSleeping, "Expected IsDeepSleeping == false after RestoreAndActivate()");
            Require(win.HasFrameContent, "Expected ContentFrame.Content restored after Deep Sleep");
            Require(win.ActiveTabKey == "nodes", $"Expected restored tab 'nodes', got '{win.ActiveTabKey}'");

            return "HideToTray -> EnterDeepSleep -> RestoreAndActivate clean";
        });

        var unhandled = app.SnapshotUnhandledExceptions();
        checks.Add(new UiSelfTestCheckResult
        {
            Name = "stability.zero_unhandled_exceptions",
            Passed = unhandled.Count == 0,
            DurationMs = 0,
            Detail = unhandled.Count == 0 ? "0 unhandled exceptions" : string.Join(" | ", unhandled)
        });

        var uiErrors = win.SnapshotErrorToasts();
        checks.Add(new UiSelfTestCheckResult
        {
            Name = "stability.zero_ui_error_toasts",
            Passed = uiErrors.Count == 0,
            DurationMs = 0,
            Detail = uiErrors.Count == 0 ? "0 UI error toasts" : string.Join(" | ", uiErrors)
        });

        totalSw.Stop();
        var allPassed = checks.All(c => c.Passed);
        var report = new UiSelfTestReport
        {
            Passed = allPassed,
            AppVersion = AppConstants.AppVersion,
            IsNativeAot = !RuntimeFeature.IsDynamicCodeSupported,
            RuntimeDescription = RuntimeInformation.FrameworkDescription,
            TotalDurationMs = Math.Round(totalSw.Elapsed.TotalMilliseconds, 2),
            UnhandledExceptionCount = unhandled.Count,
            UnhandledExceptions = unhandled,
            MetricsMs = metrics,
            Checks = checks
        };

        if (!string.IsNullOrWhiteSpace(reportPath))
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(reportPath));
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(report, DartJsonContext.Default.UiSelfTestReport);
            FileUtils.WriteTextAtomic(reportPath, json);
        }

        return allPassed ? 0 : 1;
    }

    private static void VerifyTopHeaderCentered(
        Microsoft.UI.Xaml.Controls.Page page,
        string pageKey,
        Dictionary<string, double> metrics)
    {
        Require(
            page.Content is Microsoft.UI.Xaml.Controls.StackPanel root &&
            root.Children.Count > 0 &&
            root.Children[0] is Microsoft.UI.Xaml.Controls.Border headerCard &&
            headerCard.Child is Microsoft.UI.Xaml.Controls.Grid topGrid &&
            topGrid.Children.Count >= 3,
            $"Expected top command header card on '{pageKey}'");

        var card = (Microsoft.UI.Xaml.Controls.Border)((Microsoft.UI.Xaml.Controls.StackPanel)page.Content!).Children[0];
        var grid = (Microsoft.UI.Xaml.Controls.Grid)card.Child!;
        Require(card.ActualHeight > 0, $"Top header card height was 0 on '{pageKey}'");
        Require(grid.RowDefinitions.Count == 1 && grid.RowSpacing == 0,
            $"Expected unwrapped 1-row top header on '{pageKey}', got rows={grid.RowDefinitions.Count}, rowSpacing={grid.RowSpacing}");

        double MeasureGapDiff(FrameworkElement elem, string label)
        {
            Require(elem.ActualHeight > 0, $"Header child '{label}' height was 0 on '{pageKey}'");
            var pt = elem.TransformToVisual(card).TransformPoint(new Windows.Foundation.Point(0, 0));
            var topGap = pt.Y - card.BorderThickness.Top;
            var bottomGap = card.ActualHeight - card.BorderThickness.Bottom - (pt.Y + elem.ActualHeight);
            var diff = Math.Round(Math.Abs(topGap - bottomGap), 2);
            Require(diff <= 2.0,
                $"Top header '{pageKey}.{label}' not vertically centered: topGap={topGap:F2}, bottomGap={bottomGap:F2}, cardH={card.ActualHeight:F2}, elemH={elem.ActualHeight:F2}");
            return diff;
        }

        var maxDiff = 0.0;
        if (grid.Children[1] is FrameworkElement badge && badge.Visibility == Visibility.Visible && badge.ActualHeight > 0)
            maxDiff = Math.Max(maxDiff, MeasureGapDiff(badge, "badge"));

        Require(grid.Children[2] is FrameworkElement rightActions, $"Expected rightActions element on '{pageKey}'");
        var rightEl = (FrameworkElement)grid.Children[2];
        maxDiff = Math.Max(maxDiff, MeasureGapDiff(rightEl, "rightActions"));

        if (rightEl is Microsoft.UI.Xaml.Controls.CommandBar cmdBar &&
            cmdBar.PrimaryCommands.Count > 0 &&
            cmdBar.PrimaryCommands[0] is FrameworkElement firstCmd &&
            firstCmd.Visibility == Visibility.Visible &&
            firstCmd.ActualHeight > 0)
        {
            maxDiff = Math.Max(maxDiff, MeasureGapDiff(firstCmd, "firstCmd"));
        }

        metrics[$"header.{pageKey}GapDiff"] = maxDiff;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static async Task WaitUiSettleAsync(DispatcherQueue dq, int cycles = 2)
    {
        for (var i = 0; i < cycles; i++)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!dq.TryEnqueue(DispatcherQueuePriority.Low, () => tcs.TrySetResult()))
                tcs.TrySetResult();
            await tcs.Task;
            await Task.Delay(25);
        }
    }
}
