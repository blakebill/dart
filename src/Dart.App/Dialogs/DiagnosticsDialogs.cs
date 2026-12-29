using System.Text.Json;
using Dart.App.Helpers;
using Dart.Core.Converter;
using Dart.Core.Localization;
using Dart.Core.Models;
using Dart.Core.Runtime;
using Dart.Core.Serialization;
using Dart.Core.Smart;
using Dart.Core.Storage;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using static System.Math;
using static Dart.App.Helpers.UiKit;
using static Microsoft.UI.Xaml.Visibility;
using VAlign = Microsoft.UI.Xaml.VerticalAlignment;

namespace Dart.App.Dialogs;

public static partial class AppDialogs {
    // ==================== CONFIG CHECKER ====================
    private sealed partial class YamlPreviewLineControl : Grid {
        private readonly TextBlock _ln = new() {
            Width = 34, FontSize = 11, FontFamily = MonoFontFamily, Foreground = SubtleTextBrush(),
            TextAlignment = TextAlignment.Right, VerticalAlignment = VAlign.Top, Margin = new(0, 0, 8, 0)
        };
        private readonly TextBlock _code = Txt(size: 11, mono: true, wrap: true);
        public YamlPreviewLineControl() {
            InitCols(this, "Auto,1*", 0, _ln, _code);
            PointerEntered += (_, _) => { if (!_code.IsTextSelectionEnabled) _code.IsTextSelectionEnabled = true; };
        }
        public void Bind(int lineNum, string text) => (_ln.Text, _code.Text) = (lineNum.ToString(), text);
    }

    public static async Task ShowConfigCheckerDialogAsync(XamlRoot? xamlRoot, DartController ctrl) {
        var openMainEditor = false;
        using (var g = Enter(xamlRoot, ctrl, out var root, out var en)) {
            if (!g.Ok) return;
            string T(string e, string z) => en ? e : z;
            TextBlock sourceTitle = Txt(T("Preparing configuration...", "正在生成配置..."), 13.5, semi: true, ellipsis: true),
                valMsg = MakeSelTxt(T("Validating configuration syntax...", "正在校验配置语法..."));
            var spinner = MakeProgressRing(14, active: true);
            var statusBadge = new BadgeSlot(T("Checking...", "检查中..."), "accent");
            var metaPanel = new StackPanel { Spacing = 4 };
            var compatBar = MakeInfoBar(InfoBarSeverity.Warning);
            var summaryBox = MakeSubPanel(VStack(6, metaPanel, Cols("108,1*", 10,
                Top(Txt(T("Check Result", "检查结果"), 12, subtle: true)),
                MakeDialogScroll(new Border { Padding = new(0, 0, 14, 0), Child = valMsg }, maxH: 64)), compatBar),
                new(12, 8, 12, 8), 6);
            string fullYaml = ""; string[] previewLines = [];
            var (noticeBar, showNotice, stopNotice) = CreateDialogNoticeBar();
            var editMainBtn = CreateActionButton("\uE70F", T("Edit Main Config", "编辑主配置"), out _, out _, out _);
            var copyYamlBtn = CreateActionButton("\uE8C8", T("Copy Full YAML", "复制完整 YAML"), out _, out _, out _);
            copyYamlBtn.IsEnabled = false;
            copyYamlBtn.Click += (_, _) => {
                if (fullYaml.Length > 0) {
                    CopyText(fullYaml);
                    showNotice(T("Copied full YAML to clipboard.", "已复制完整 YAML 到剪贴板。"), false);
                }
            };
            var (yamlRepeater, lineFactory) = CreatePooledRepeater(() => new YamlPreviewLineControl(),
                (row, i) => { if ((uint)i < (uint)previewLines.Length) row.Bind(i + 1, previewLines[i]); },
                spacing: 2, maxPool: 32);
            yamlRepeater.Margin = new(8, 6, 18, 10);
            using var scope = new DialogAsyncScope();
            var dlg = BuildDlg(root, I18n.T("tools.config", ctrl.Store.CurrentLanguage), VStack(10,
                Cols("1*,Auto,Auto", 8, sourceTitle, spinner, statusBadge), summaryBox,
                Cols("1*,Auto", 8, Txt(T("Config Preview (YAML)", "配置预览（YAML）"), 12.5, semi: true),
                    HStack(8, editMainBtn, copyYamlBtn)),
                MakeSubPanel(MakeDialogScroll(yamlRepeater, h: Clamp(root.Size.Height - 420, 150, 260)), new(0), 6), noticeBar),
                close: T("Close", "关闭"), w: DlgW(root, 440, 620), maxW: 700);
            editMainBtn.Click += (_, _) => { openMainEditor = true; dlg.Hide(); };
            void FinishVal(string badge, string tone, string text, bool danger) {
                SetSpinnerActive(spinner, false); statusBadge.Set(badge, tone);
                (valMsg.Text, valMsg.Foreground) =
                    (text, danger ? BrushOf(AccessibleDangerColor()) : PrimaryTextBrush());
            }
            async Task RunCheckAsync() {
                try {
                    var (profile, built, bytes, totalLines, capped) = await Task.Run(async () => {
                        var (p, b) = await ctrl.BuildCurrentConfigInternalAsync();
                        var all = b.Yaml.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
                        var tail = T(
                            $"# ... ({all.Length - 1500} additional lines omitted; click Copy Full YAML for full content)",
                            $"# ... 其余 {all.Length - 1500} 行已省略，请点击「复制完整 YAML」获取完整内容");
                        return (p, b, System.Text.Encoding.UTF8.GetByteCount(b.Yaml), all.Length,
                            all.Length <= 1500 ? all : [.. all.Take(1500), tail]);
                    }, scope.Token);
                    if (scope.Closed) return;
                    var tun = ctrl.Store.CurrentEnableTun;
                    (fullYaml, copyYamlBtn.IsEnabled, sourceTitle.Text) = (built.Yaml, true, $"{profile.Name} ({profile.Format})");
                    metaPanel.Children.Clear();
                    AddKvRows(metaPanel, [
                        (T("Core", "运行内核"), T("Fletch Core", "Fletch 专属内核")),
                        (T("Nodes", "节点数量"), T($"{built.GeneratedNodes} / {profile.Nodes.Count} (Dropped: {built.DroppedNodes})",
                            $"可用 {built.GeneratedNodes} / 共 {profile.Nodes.Count}（忽略 {built.DroppedNodes}）")),
                        (T("Rules", "规则条数"), built.GeneratedRules.ToString()),
                        ("DNS / TUN", $"{(tun ? "fake-ip" : "redir-host")} · TUN {(tun ? T("ON", "开") : T("OFF", "关"))}"),
                        (T("Size", "文件大小"), $"{I18n.FormatBytes(bytes)} · {totalLines} {T("lines", "行")}")], compact: true);
                    var hasIncompat = built.IncompatibleNodes > 0;
                    var reason = hasIncompat
                        ? CoreConfigBuilder.FormatCompatibilityReasonSummary(built.IncompatibleReasons, en) : null;
                    SetInfoBar(compatBar, hasIncompat, T("Protocol Compatibility Filter", "协议兼容过滤"), hasIncompat
                        ? T($"Skipped {built.IncompatibleNodes} unsupported node(s) ({reason}).",
                            $"已跳过 {built.IncompatibleNodes} 个暂不支持的节点（{reason}），不影响其余节点正常使用。") : null);
                    previewLines = capped; yamlRepeater.ItemsSource = AotItemsVector.FromCount(previewLines.Length);
                    if (ctrl.Core.ResolveBinaryPath() == null) {
                        FinishVal(T("Missing Core", "缺少内核"), "missing",
                            T("Fletch Core is not installed.", "尚未安装 Fletch 专属内核。"), false);
                        return;
                    }
                    var (ok, output) = await Task.Run(() => ctrl.Core.ValidateConfigYamlAsync(built.Yaml, scope.Token), scope.Token);
                    if (scope.Closed) return;
                    FinishVal(ok ? T("Passed", "通过") : T("Failed", "未通过"), ok ? "pass" : "fail",
                        !string.IsNullOrWhiteSpace(output) ? output.Trim()
                            : ok ? T("Configuration syntax validation passed.", "配置语法校验通过。")
                                 : T("Configuration syntax validation failed.", "配置语法校验未通过。"), !ok);
                } catch (OperationCanceledException) { } catch (Exception ex) { if (!scope.Closed) FinishVal(T("Error", "异常"), "fail", ex.Message, true); }
            }
            scope.Track(RunCheckAsync());
            await scope.ShowAsync(dlg, () => { stopNotice(); MakeDialogCleanup(spinner, lineFactory.TrimPool)(); });
        }
        if (openMainEditor) await ShowMainConfigEditorDialogAsync(xamlRoot, ctrl);
    }

    public static async Task ShowDropDiagnosticsDialogAsync(
        XamlRoot? xamlRoot, DartController ctrl, string title, NodeDropDiagnostics diagnostics, bool offerConfigPreview = false) {
        var openConfigPreview = false;
        using (var g = Enter(xamlRoot, ctrl, out var root, out var en)) {
            if (!g.Ok) return;
            string T(string e, string z) => en ? e : z;
            var reasonSummary = diagnostics.FormatReasonSummary(en, maxReasons: 6);
            var summaryHeader = MakeSubPanel(VStack(4,
                Cols("1*,Auto", 8,
                    Txt(T($"Skipped {diagnostics.SkippedCount} entry(ies)", $"共跳过 {diagnostics.SkippedCount} 条"), 13.5, semi: true),
                    MakeBadge(T($"{diagnostics.ReasonCounts.Count} reason(s)", $"{diagnostics.ReasonCounts.Count} 类原因"), "warn")),
                MakeSelTxt(reasonSummary, 12, subtle: true)), new(12, 8, 12, 8), 6);
            var list = new StackPanel { Spacing = 6, Padding = new(0, 0, 12, 0) };
            if (diagnostics.Samples.Count == 0) {
                list.Children.Add(MakeSubPanel(Txt(
                    T("No individual item samples were captured; inspect Config Preview for full generated details.",
                      "未捕获单条样本明细，可打开配置预览查看完整生成详情。"), 12, subtle: true, wrap: true), new(12, 8, 12, 8), 6));
            } else {
                foreach (var sample in diagnostics.Samples) {
                    var idxText = sample.Index > 0 ? $"#{sample.Index}" : "#";
                    var reasonText = NodeDropDiagnostics.FormatReasonLabel(sample.ReasonCode, en);
                    var row = Cols("Auto,1*,Auto", 8,
                        MakeBadge(idxText, "neutral"),
                        MakeTipTxt(sample.Label, 12.5, semi: true),
                        MakeBadge(reasonText, "warn"));
                    list.Children.Add(MakeRowCard(row));
                }
                if (diagnostics.SkippedCount > diagnostics.Samples.Count) {
                    var extra = diagnostics.SkippedCount - diagnostics.Samples.Count;
                    list.Children.Add(Txt(
                        T($"Showing first {diagnostics.Samples.Count} of {diagnostics.SkippedCount} skipped entries ({extra} more omitted).",
                          $"仅展示前 {diagnostics.Samples.Count} 条，共跳过 {diagnostics.SkippedCount} 条（其余 {extra} 条已省略）。"),
                        11.5, subtle: true, wrap: true));
                }
            }
            var dlg = BuildDlg(root, title, VStack(10, summaryHeader, MakeDialogScroll(list, maxH: 340)),
                pri: offerConfigPreview ? T("Config Preview", "配置预览") : null,
                close: T("Close", "关闭"), w: DlgW(root, 440, 580), maxW: 660,
                def: ContentDialogButton.Close);
            if (offerConfigPreview) dlg.PrimaryButtonClick += (_, _) => openConfigPreview = true;
            await ShowDialogSerializedAsync(dlg);
        }
        if (openConfigPreview) await ShowConfigCheckerDialogAsync(xamlRoot, ctrl);
    }

    // ==================== DIAGNOSTICS & CONNECTION DETAILS ====================
    public static Task ShowRouteInspectorDialogAsync(XamlRoot? xamlRoot, DartController ctrl) {
        var en = IsEn(ctrl);
        return ShowInputToolDialogAsync(xamlRoot, I18n.T("tools.route", ctrl.Store.CurrentLanguage), "www.google.com",
            L(en, "Domain or IP address", "输入域名或 IP 地址"), L(en, "Target host or IP", "目标域名或 IP"),
            L(en, "Inspect", "检查"), autoRun: false, en, async (target, output, ct) => {
                var r = await ctrl.ExplainRouteWithSmartAsync(target, ct: ct); if (ct.IsCancellationRequested) return;
                var src = r.Source switch {
                    "fletch-kernel" => L(en, "Fletch kernel dry-run", "Fletch 内核实时求值"),
                    "live" => L(en, "Live runtime", "当前运行配置"),
                    _ => L(en, "Generated preview", "静态生成配置")
                };
                var dns = r.DnsSkipped ? L(en, "Skipped (IP literal)", "无需解析") : $"{r.DnsResolver} ({r.DnsDetour})";
                var match = $"{r.MatchedType} {(string.IsNullOrEmpty(r.MatchedPayload) ? "" : "· " + r.MatchedPayload)}";
                List<(string, string)> rows = [
                    (L(en, "Host", "目标主机"), r.Host),
                    (L(en, "Resolved IPs", "解析地址"), r.Addresses.Count > 0 ? string.Join(", ", r.Addresses) : (r.DnsError ?? "-")),
                    (L(en, "Config Source", "配置来源"), src), (L(en, "Matched Rule", "命中规则"), match),
                    (L(en, "Policy Chain", "策略链路"), string.Join(" → ", r.Chain)),
                    (L(en, "Final Outbound", "最终出站"), r.FinalOutbound),
                    (L(en, "DNS Path", "DNS 路径"), dns), (L(en, "Confidence", "准确度"), r.Confidence)
                ];
                if (r.SmartScore.HasValue || !string.IsNullOrEmpty(r.SmartReason)) {
                    var scoreStr = r.SmartScore.HasValue ? $"{r.SmartScore}/100 ({r.SmartQualityLevel ?? "-"})" : "-";
                    var rttStr = r.SmartEwmaRttMs is > 0 ? $" · {r.SmartEwmaRttMs:0} ms" : "";
                    var reasonStr = !string.IsNullOrEmpty(r.SmartReason) ? $" · {r.SmartReason}" : "";
                    rows.Add(("Smart v2", $"{scoreStr}{rttStr}{reasonStr}"));
                }
                AddKvRows(output, rows.ToArray());
            });
    }

    public static async Task ShowNetworkDiagnosticsDialogAsync(XamlRoot? xamlRoot, Window ownerWindow, DartController ctrl) {
        using var g = Enter(xamlRoot, ctrl, out var root, out var en); if (!g.Ok) return;
        Button runBtn = MakeBtn(L(en, "Run Diagnostics", "开始诊断"), accent: true, minW: 120),
            exportBtn = MakeBtn(L(en, "Export Report", "导出报告"));
        exportBtn.Visibility = Collapsed;
        var list = new StackPanel { Spacing = 8 }; NetworkDiagResult? last = null;
        var spinner = new ProgressRing { IsActive = false, Margin = new(0, 16, 0, 16) };
        using var scope = new DialogAsyncScope();
        Task RunDiagAsync() => scope.RunExclusiveAsync(async ct => {
            list.Children.Clear();
            spinner.IsActive = true; list.Children.Add(spinner);
            var st = await ctrl.GetRuntimeStatusAsync(ct: ct);
            last = await ctrl.Toolbox.RunNetworkDiagnosticsAsync(st.SystemProxyOn, ct); if (scope.Closed) return;
            SmartInspectResponse? smartSnap = null;
            HaloHealthResponse? haloHealth = null;
            HaloStatsResponse? haloStats = null;
            HaloPerformanceResponse? haloPerf = null;
            if (st.Running) {
                try { smartSnap = await ctrl.GetSmartInspectAsync(16, ct); } catch { }
                var hasHalo = ctrl.GetCachedDisplayNodes().Any(static n => EqI(n.Type, "halo"));
                if (hasHalo) {
                    try { haloHealth = await ctrl.GetHaloHealthAsync(ct); } catch { }
                    try { haloStats = await ctrl.GetHaloStatsAsync(ct); } catch { }
                    try { haloPerf = await ctrl.GetHaloPerformanceAsync(ct); } catch { }
                }
                if (scope.Closed) return;
            }
            spinner.IsActive = false; list.Children.Clear();
            var summary = L(en, $"{last.PassCount} pass · {last.WarnCount} warn · {last.FailCount} fail",
                $"{last.PassCount} 通过 · {last.WarnCount} 警告 · {last.FailCount} 失败");
            var tone = last.FailCount > 0 ? "fail" : (last.WarnCount > 0 ? "warn" : "pass");
            list.Children.Add(MakeBadgeRowCard(Txt(L(en, "Engine: Fletch Core", "当前内核：Fletch 专属内核"), 14, semi: true),
                summary, tone, sub: true));
            foreach (var c in last.Checks)
                list.Children.Add(MakeRowCard(Cols("142,1*,Auto", 8, Txt(FormatDiagLabel(c.Id, en), 14, semi: true),
                    MakeTipTxt(c.Detail, subtle: true),
                    MakeBadge(c.DurationMs > 0 ? $"{c.Status} · {c.DurationMs}ms" : c.Status, c.Status))));
            if (smartSnap != null) {
                var smartDetail = SmartSelectionEngine.FormatDashboardSmartSummary(smartSnap, en);
                if (!string.IsNullOrEmpty(smartDetail))
                    list.Children.Add(MakeRowCard(Cols("142,1*,Auto", 8, Txt("Smart v2", 14, semi: true),
                        MakeTipTxt(smartDetail, subtle: true), MakeBadge(L(en, "Active", "运行中"), "pass"))));
            }
            if (haloHealth != null) {
                var zeroRtt = haloPerf?.QuicZeroRttAccepted ?? 0;
                var spliceSw = haloStats?.Streams?.RawSpliceSwitches ?? 0;
                var haloDetail = $"QUIC {haloHealth.ActiveQuicStreams} / H2 {haloHealth.ActiveH2Streams} / UDP {haloHealth.ActiveUdpSessions}"
                    + $" · 0-RTT {zeroRtt} · splice {spliceSw}"
                    + (haloHealth.UdpQueueDrops > 0 ? $" · drops {haloHealth.UdpQueueDrops}" : "");
                var hTone = EqI(haloHealth.Status, "ok") && haloHealth.UdpQueueDrops == 0 ? "pass" : "warn";
                list.Children.Add(MakeRowCard(Cols("142,1*,Auto", 8, Txt("Halo Telemetry", 14, semi: true),
                    MakeTipTxt(haloDetail, subtle: true), MakeBadge(haloHealth.Status, hTone))));
            }
            exportBtn.Visibility = Visible;
        }, busy => {
            runBtn.IsEnabled = !busy; if (!busy) spinner.IsActive = false;
        }, ex => ShowPanelError(list, ex.Message));
        var (noticeBar, showNotice, stopNotice) = CreateDialogNoticeBar();
        runBtn.Click += async (_, _) => await RunDiagAsync();
        exportBtn.Click += async (_, _) => {
            if (last == null) return;
            exportBtn.IsEnabled = false;
            try {
                var path = await PickSaveFileAsync(ownerWindow,
                    $"dart-network-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.json", ".json", "JSON Report");
                if (string.IsNullOrEmpty(path)) return;
                var json = JsonSerializer.Serialize(last, DartJsonContext.Default.NetworkDiagResult);
                var redacted = await ctrl.Toolbox.RedactForExportAsync(json);
                await Task.Run(() => FileUtils.WriteTextAtomic(path, redacted));
                showNotice(L(en, $"Saved report: {path}", $"诊断报告已导出：{path}"), false);
            } catch (Exception ex) { showNotice(ex.Message, true); } finally { exportBtn.IsEnabled = true; }
        };
        _ = RunDiagAsync();
        await scope.ShowAsync(BuildDlg(root, I18n.T("tools.diag", ctrl.Store.CurrentLanguage),
            VStack(10, HStack(8, runBtn, exportBtn), MakeDialogScroll(list, h: 360), noticeBar),
            close: L(en, "Close", "关闭"), w: DlgW(root), maxW: 640), () => { stopNotice(); spinner.IsActive = false; });
    }

    private static string FormatDiagLabel(string id, bool en) => id switch {
        "coreInstalled" => L(en, "Core Binary", "内核文件"),
        "coreRunning" => L(en, "Core Process", "内核进程"),
        "mixedPort" => L(en, "Mixed Port", "代理端口"),
        "apiPort" => L(en, "API Port", "控制端口"),
        "clashApi" => L(en, "Controller API", "控制接口"),
        "geodataBackend" => L(en, "GeoData Engine", "GeoData 引擎"),
        "systemProxy" => L(en, "System Proxy", "系统代理"),
        "tun" => L(en, "TUN Adapter", "TUN 虚拟网卡"),
        "dns" => L(en, "System DNS", "系统 DNS"),
        "directIp" => L(en, "Direct Egress", "直连出口 IP"),
        "proxyIp" => L(en, "Proxy Egress", "代理出口 IP"),
        "egressCompare" => L(en, "Egress Compare", "出口对比"),
        _ => id
    };

    public static Task ShowPortInspectorDialogAsync(XamlRoot? xamlRoot, DartController ctrl) {
        var s = ctrl.Store.GetSettings(); var en = IsEnLang(s.Language);
        return ShowInputToolDialogAsync(xamlRoot, I18n.T("tools.port", s.Language), $"{s.MixedPort}, {s.ClashApiPort}", "",
            L(en, "Ports to inspect", "要检查的端口号"), L(en, "Inspect", "检查"), autoRun: true, en, async (portsText, list, ct) => {
                foreach (var r in await ctrl.Toolbox.InspectPortsAsync(portsText, ct)) {
                    if (ct.IsCancellationRequested) return;
                    var owner = !r.Listening ? L(en, "Available", "空闲可用")
                        : r.OwnerName != null ? $"{r.OwnerName} (PID {r.OwnerPid})" : L(en, "Listening", "正在监听");
                    list.Children.Add(MakeBadgeRowCard(Txt($":{r.Port} ({r.Role}) — {owner}", 14), r.Status, r.Status, gap: 0));
                }
            }, useScroll: false);
    }

    public static Task ShowDnsCompareDialogAsync(XamlRoot? xamlRoot, DartController ctrl) {
        var en = IsEn(ctrl);
        return ShowInputToolDialogAsync(xamlRoot, I18n.T("tools.dns", ctrl.Store.CurrentLanguage), "www.google.com", "",
            L(en, "Domain to query", "查询域名"), L(en, "Compare", "对比"), autoRun: false, en, async (host, panel, ct) => {
                var res = await ctrl.Toolbox.CompareDnsAsync(host, ct); if (ct.IsCancellationRequested) return;
                panel.Children.Add(HStack(8, Txt(L(en, "Assessment:", "污染检测："), 14, semi: true),
                    MakeBadge(res.AssessmentResult, res.AssessmentStatus)));
                foreach (var p in res.Results)
                    panel.Children.Add(MakeRowCard(VStack(4, Cols("1*,Auto", 0,
                        Txt($"{p.Id.ToUpperInvariant()} · {p.Address} ({p.Via})", 14, semi: true),
                        MakeBadge($"{p.Status} · {p.DurationMs}ms", p.Status)),
                        MakeSelTxt(p.Answers.Count > 0 ? string.Join(", ", p.Answers) : (p.Error ?? "-")))));
            });
    }

    public static async Task ShowConnectionDetailsDialogAsync(XamlRoot? xamlRoot, ConnectionItem conn, bool isEn) {
        using var g = Enter(xamlRoot, out var root); if (!g.Ok) return;
        var isClosed = conn.ClosedAtUnixMs > 0; var lang = isEn ? "en" : "zh";
        var m = conn.Metadata;
        string procName = ConnectionAnalytics.GetProcessName(conn),
            down = I18n.FormatBytes(conn.Download), up = I18n.FormatBytes(conn.Upload),
            netProto = m.Network.ToUpperInvariant(),
            started = DateTimeOffset.TryParse(conn.Start, out var dto) ? dto.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") : "-",
            dur = ConnectionAnalytics.FormatDuration(ConnectionAnalytics.GetDurationSeconds(conn, DateTimeOffset.UtcNow)),
            closedAt = isClosed
                ? DateTimeOffset.FromUnixTimeMilliseconds(conn.ClosedAtUnixMs).ToLocalTime().ToString("HH:mm:ss") : "",
            status = isClosed ? $"{L(isEn, "Closed", "已关闭")} ({closedAt})" : L(isEn, "Active", "活动中");
        var speed = $"↓ {I18n.FormatRate(conn.DownloadRate)}  ·  ↑ {I18n.FormatRate(conn.UploadRate)}";
        (string En, string Zh, string Val, bool Show, string? CopyKey)[] rows = [
            ("Status", "状态", status, true, "Status"),
            ("Network", "网络协议", string.IsNullOrEmpty(m.Type) ? netProto : $"{netProto} · {m.Type}", true, "Network"),
            ("Host / SNI", "目标域名", m.Host, !string.IsNullOrEmpty(m.Host), "Host"),
            ("Destination", "目标地址", Ep(m.DestinationIp, m.DestinationPort), true, "Destination"),
            ("Source", "来源地址", Ep(m.SourceIp, m.SourcePort), true, "Source"),
            ("Process", "来源进程", procName, !string.IsNullOrEmpty(procName), "Process"),
            ("Process Path", "进程路径", m.ProcessPath, !string.IsNullOrEmpty(m.ProcessPath), null),
            ("Matched Rule", "命中规则", string.IsNullOrEmpty(conn.Rule) ? "-" : conn.Rule, true, "Rule"),
            ("Outbound Chain", "出站链路", conn.Chains.Count > 0
                ? string.Join(" → ", Enumerable.Reverse(conn.Chains).Select(c => CleanStrategyName(c, lang))) : "-", true, "Chain"),
            ("Started / Duration", "建立时间 / 时长", $"{started} ({dur})", true, "Started"),
            ("Live Speed", "实时速率", speed, !isClosed, null),
            ("Total Traffic", "累计流量", $"↓ {down}  ·  ↑ {up}", true, "Traffic"),
            ("Connection ID", "连接 ID", string.IsNullOrEmpty(conn.Id) ? "-" : conn.Id, true, "ID")
        ];
        var panel = new StackPanel { Spacing = 8, Padding = new(0, 0, 12, 0) };
        foreach (var r in rows) if (r.Show) AddKvRow(panel, isEn ? r.En : r.Zh, r.Val);
        var dlg = BuildDlg(root, L(isEn, "Connection Details", "连接详情"), MakeDialogScroll(panel, maxH: 420, w: DlgW(root)),
            pri: L(isEn, "Copy Summary", "复制摘要"), close: L(isEn, "Close", "关闭"), maxW: 640);
        dlg.PrimaryButtonClick += (_, e) => {
            e.Cancel = true;
            CopyText(string.Join("\r\n", rows.Where(r => r.CopyKey != null).Select(r => r.CopyKey switch {
                "Process" => $"Process: {procName} ({m.ProcessPath})",
                "Rule" => $"Rule: {conn.Rule}",
                "Traffic" => $"Traffic: Down {down} / Up {up}",
                "ID" => $"ID: {conn.Id}",
                _ => $"{r.CopyKey}: {r.Val}"
            })));
        };
        await ShowDialogSerializedAsync(dlg);
    }

    // ==================== PENDING RECOVERY DETAILS ====================
    private static string FormatRecoveryOpLabel(string op, bool en) => (op ?? "").Trim() switch {
        var s when EqI(s, "UpdateGeoData") => L(en, "GeoData Update", "规则数据更新"),
        var s when EqI(s, "UpdateCoreBinary") => L(en, "Fletch Core Update", "Fletch 内核更新"),
        var s when EqI(s, "RestoreBackup") => L(en, "Backup Restore", "备份恢复"),
        var s when EqI(s, "ActivateProfile") => L(en, "Profile Switch", "配置切换"),
        var s when EqI(s, "SaveRawSubscription") => L(en, "Profile Save", "配置保存"),
        var s when EqI(s, "SwitchTunMode") => L(en, "TUN Switch", "TUN 切换"),
        var s when s.Length > 0 => s,
        _ => L(en, "Unknown Operation", "未知操作")
    };

    private static (string Label, string Tone) FormatRecoveryPhase(string phase, bool en) => (phase ?? "").Trim() switch {
        var s when EqI(s, "RecoveryRequired") => (L(en, "Recovery Required", "需恢复"), "fail"),
        var s when EqI(s, "RollingBack") => (L(en, "Rolling Back", "回滚中"), "warn"),
        var s when EqI(s, "ApplyingExternal") => (L(en, "Applying", "应用中"), "warn"),
        var s when EqI(s, "CommittedIndex") => (L(en, "Committed", "已提交"), "accent"),
        var s when EqI(s, "Preparing") || EqI(s, "Prepared") || EqI(s, "started") => (L(en, "Preparing", "准备中"), "neutral"),
        var s when s.Length > 0 => (s, "neutral"),
        _ => ("-", "neutral")
    };

    public static async Task ShowPendingRecoveryDialogAsync(XamlRoot? xamlRoot, DartController ctrl) {
        using var g = Enter(xamlRoot, ctrl, out var root, out var en); if (!g.Ok) return;
        string T(string e, string z) => en ? e : z;
        var summaryText = Txt(size: 12.5, subtle: true, wrap: true); var stateBadge = new BadgeSlot();
        var journalBar = MakeInfoBar(InfoBarSeverity.Error);
        var journalRecheckBtn = UiKit.MakeBtn(T("Recheck", "重新检查"), fontSize: 12);
        journalBar.ActionButton = journalRecheckBtn;
        var errBar = MakeErrorBar(); var list = new StackPanel { Spacing = 8, Padding = new(0, 0, 12, 0) };
        List<Button> retryButtons = []; using var scope = new DialogAsyncScope();
        var dlg = BuildDlg(root, T("Pending Recovery Tasks", "待恢复任务详情"),
            VStack(10, Cols("1*,Auto", 8, summaryText, stateBadge), journalBar, MakeDialogScroll(list, maxH: 360), errBar),
            pri: T("Recheck", "重新检查"), close: T("Close", "关闭"), w: DlgW(root, 440, 560), maxW: 640,
            def: ContentDialogButton.Close);
        void SetBusy(bool busy) {
            dlg.IsPrimaryButtonEnabled = journalRecheckBtn.IsEnabled = !busy;
            foreach (var b in retryButtons) b.IsEnabled = !busy;
        }
        Action<RecoveryStateSnapshot> render = null!;
        Task RunActionAsync(Func<CancellationToken, Task<RecoveryStateSnapshot>> work) => scope.RunExclusiveAsync(async ct => {
            SetErrorBar(errBar, null);
            var next = await work(ct); if (!scope.Closed) render(next);
        }, SetBusy, ex => {
            SetErrorBar(errBar, ex.Message); render(ctrl.RecoverySummary);
        });
        render = snap => {
            var hasJournalErr = !string.IsNullOrWhiteSpace(snap.JournalError);
            var (badgeTxt, badgeTone, sumTxt) = snap.State switch {
                RecoveryHealthState.Healthy => (T("Healthy", "正常"), "pass",
                    T("All recovery tasks have been resolved.", "所有待恢复任务已处理完成。")),
                RecoveryHealthState.Unknown => (T("Unconfirmed", "状态未知"), "warn",
                    T("Recovery state could not be confirmed. Review the journal error below and recheck.",
                      "恢复状态无法确认，请查看下方事务日志错误并重新检查。")),
                _ => (T("Recovery Pending", "待恢复"), "warn", snap.PendingCount > 0
                    ? T($"{snap.PendingCount} recovery task(s) pending verification or retry.",
                        $"仍有 {snap.PendingCount} 项恢复任务待验证或重试。")
                    : T("System recovery issue requires attention.", "检测到需要处理的系统恢复项。"))
            };
            stateBadge.Set(badgeTxt, badgeTone); summaryText.Text = sumTxt;
            SetInfoBar(journalBar, hasJournalErr, T("Recovery journal error", "恢复日志读写失败"), snap.JournalError);
            list.Children.Clear(); retryButtons.Clear();
            if (snap.Items.Count == 0) {
                if (snap.State == RecoveryHealthState.Healthy)
                    list.Children.Add(MakeSubPanel(Txt(T("No pending recovery tasks.", "当前没有待恢复任务。"),
                        12.5, subtle: true, wrap: true), new(12, 10, 12, 10)));
                else if (!hasJournalErr) {
                    var extMsg = (en ? snap.MessageEn : snap.MessageZh)
                        ?? T("Recovery issue detected. Click Recheck to re-verify.", "检测到未完成的恢复项，请点击「重新检查」重新验证。");
                    list.Children.Add(MakeSubPanel(MakeSelTxt(extMsg, 12.5, subtle: false), new(12, 10, 12, 10)));
                }
                return;
            }
            foreach (var item in snap.Items) {
                var (phLbl, phTone) = FormatRecoveryPhase(item.Phase, en);
                Button? retryBtn = null;
                if (item.CanRetry) {
                    var txId = item.TransactionId;
                    retryBtn = UiKit.MakeBtn(T("Retry", "重试"), fontSize: 12, accent: true, minWidth: 68);
                    retryBtn.IsEnabled = !scope.Busy;
                    retryBtn.Click += async (_, _) => await RunActionAsync(ct => ctrl.RetryPendingRecoveryTransactionAsync(txId, ct));
                    retryButtons.Add(retryBtn);
                }
                var card = VStack(6,
                    Cols("1*,Auto", 8, HStack(8, Txt(FormatRecoveryOpLabel(item.OperationType, en), 13.5, semi: true),
                        MakeBadge(phLbl, phTone)), retryBtn),
                    !string.IsNullOrWhiteSpace(item.ResourceId) ? Txt(T($"Target: {item.ResourceId}",
                        $"目标对象：{item.ResourceId}"), 11.5, subtle: true, mono: true, wrap: true) : null,
                    !string.IsNullOrWhiteSpace(item.Reason) ? MakeSelTxt(item.Reason!, 12, subtle: true) : null,
                    !item.CanRetry ? Txt(T("Not auto-retryable; inspect the cause and click Recheck.",
                        "该项不支持自动重试，请排查原因后点击「重新检查」。"), 11.5, subtle: true, wrap: true) : null);
                list.Children.Add(MakePanel(card, new(12, 10, 12, 10), 8));
            }
        };
        Task ReconcileAsync() => RunActionAsync(ct => ctrl.ReconcilePendingRecoveryAsync(ct));
        journalRecheckBtn.Click += async (_, _) => await ReconcileAsync();
        dlg.PrimaryButtonClick += async (_, e) => {
            e.Cancel = true; await ReconcileAsync();
        };
        render(ctrl.RecoverySummary);
        await scope.ShowAsync(dlg);
    }
}
