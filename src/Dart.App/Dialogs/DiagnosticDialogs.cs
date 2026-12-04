using System.Text.Json;
using Dart.App.Helpers;
using Dart.Core.Localization;
using Dart.Core.Models;
using Dart.Core.Runtime;
using Dart.Core.Serialization;
using Dart.Core.Storage;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Dart.App.Dialogs;

public static partial class AppDialogs
{
    // 8. Route Inspector Dialog
    public static Task ShowRouteInspectorDialogAsync(XamlRoot? xamlRoot, DartController ctrl) =>
        RunDialogAsync(xamlRoot, root =>
        {
            var lang = ctrl.Store.CurrentLanguage;
            var isEn = lang == "en";
            return ShowInputToolDialogAsync(
                root, I18n.T("tools.route", lang), "www.google.com",
                isEn ? "Domain or IP address" : "输入域名或 IP 地址",
                isEn ? "Target host or IP" : "目标域名或 IP",
                isEn ? "Inspect" : "检查",
                autoRun: false, isEn,
                async (target, output, ct) =>
                {
                    var r = await ctrl.Toolbox.InspectRouteAsync(target, ct);
                    if (ct.IsCancellationRequested) return;
                    AddKvRow(output, isEn ? "Host" : "目标主机", r.Host);
                    AddKvRow(output, isEn ? "Resolved IPs" : "解析地址", r.Addresses.Count > 0 ? string.Join(", ", r.Addresses) : (r.DnsError ?? "-"));
                    AddKvRow(output, isEn ? "Config Source" : "配置来源", r.Source == "live" ? (isEn ? "Live runtime" : "当前运行配置") : (isEn ? "Generated preview" : "静态生成配置"));
                    AddKvRow(output, isEn ? "Matched Rule" : "命中规则", $"{r.MatchedType} {(string.IsNullOrEmpty(r.MatchedPayload) ? "" : "· " + r.MatchedPayload)}");
                    AddKvRow(output, isEn ? "Policy Chain" : "策略链路", string.Join(" → ", r.Chain));
                    AddKvRow(output, isEn ? "Final Outbound" : "最终出站", r.FinalOutbound);
                    AddKvRow(output, isEn ? "DNS Path" : "DNS 路径", r.DnsSkipped ? (isEn ? "Skipped (IP literal)" : "无需解析") : $"{r.DnsResolver} ({r.DnsDetour})");
                    AddKvRow(output, isEn ? "Confidence" : "准确度", r.Confidence);
                });
        });

    // 9. One-Click Network Diagnostics Dialog
    public static Task ShowNetworkDiagnosticsDialogAsync(XamlRoot? xamlRoot, Window ownerWindow, DartController ctrl) =>
        RunDialogAsync(xamlRoot, async root =>
        {
            var lang = ctrl.Store.CurrentLanguage;
            var isEn = lang == "en";
            var runBtn = new Button { Content = isEn ? "Run Diagnostics" : "开始诊断", MinWidth = 120, CornerRadius = new CornerRadius(6), Style = UiKit.TryGetStyle("AccentButtonStyle") };
            var exportBtn = new Button { Content = isEn ? "Export Report" : "导出报告", CornerRadius = new CornerRadius(6), Visibility = Visibility.Collapsed };
            var listPanel = new StackPanel { Spacing = 8 };
            NetworkDiagResult? lastResult = null;
            ProgressRing? diagSpinner = null;

            void StopDiagSpinner()
            {
                if (diagSpinner != null) { diagSpinner.IsActive = false; diagSpinner = null; }
            }

            using var diagCts = new CancellationTokenSource();
            var diagClosed = false;

            async Task ExecuteDiagAsync()
            {
                runBtn.IsEnabled = false;
                StopDiagSpinner();
                listPanel.Children.Clear();
                diagSpinner = new ProgressRing { IsActive = true, Margin = new Thickness(0, 16, 0, 16) };
                listPanel.Children.Add(diagSpinner);
                try
                {
                    var status = await ctrl.GetRuntimeStatusAsync();
                    lastResult = await ctrl.Toolbox.RunNetworkDiagnosticsAsync(status.SystemProxyOn, diagCts.Token);
                    if (diagClosed) return;
                    StopDiagSpinner();
                    listPanel.Children.Clear();
                    var diagIsFletch = lastResult.CoreType == AppConstants.CoreTypeFletch;
                    var summaryRow = UiKit.Cols("1*,Auto", 8,
                        UiKit.Txt(
                            isEn ? $"Engine: {(diagIsFletch ? "Fletch Core" : "Mihomo")}" : $"当前内核：{(diagIsFletch ? "Fletch 专属内核" : "Mihomo")}",
                            14, semi: true),
                        UiKit.MakeBadge(
                            isEn ? $"{lastResult.PassCount} pass · {lastResult.WarnCount} warn · {lastResult.FailCount} fail"
                                 : $"{lastResult.PassCount} 通过 · {lastResult.WarnCount} 警告 · {lastResult.FailCount} 失败",
                            lastResult.FailCount > 0 ? "fail" : (lastResult.WarnCount > 0 ? "warn" : "pass")));
                    listPanel.Children.Add(UiKit.MakeSubPanel(summaryRow, new Thickness(12, 8, 12, 8), 8));

                    foreach (var c in lastResult.Checks)
                    {
                        var detailBlock = UiKit.Txt(c.Detail, 12, subtle: true, ellipsis: true);
                        ToolTipService.SetToolTip(detailBlock, c.Detail);
                        var row = UiKit.Cols("142,1*,Auto", 8,
                            UiKit.Txt(FormatDiagCheckLabel(c.Id, isEn), 14, semi: true),
                            detailBlock,
                            UiKit.MakeBadge(c.DurationMs > 0 ? $"{c.Status} · {c.DurationMs}ms" : c.Status, c.Status));
                        listPanel.Children.Add(UiKit.MakePanel(row, new Thickness(12, 8, 12, 8), 8));
                    }
                    exportBtn.Visibility = Visibility.Visible;
                }
                catch (OperationCanceledException) { StopDiagSpinner(); }
                catch (Exception ex)
                {
                    StopDiagSpinner();
                    if (!diagClosed)
                    {
                        listPanel.Children.Clear();
                        listPanel.Children.Add(new TextBlock { Text = ex.Message, Foreground = UiKit.BrushOf(UiKit.AccessibleDangerColor()) });
                    }
                }
                finally { if (!diagClosed) runBtn.IsEnabled = true; }
            }

            runBtn.Click += async (_, _) => await ExecuteDiagAsync();
            exportBtn.Click += async (_, _) =>
            {
                if (lastResult == null) return;
                await UiKit.RunSafeAsync(ctrl, async () =>
                {
                    var savePath = await UiKit.PickSaveFileAsync(ownerWindow, $"dart-network-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.json", ".json", "JSON Report");
                    if (!string.IsNullOrEmpty(savePath))
                    {
                        var rawJson = JsonSerializer.Serialize(lastResult, DartJsonContext.Default.NetworkDiagResult);
                        FileUtils.WriteTextAtomic(savePath, ctrl.Toolbox.RedactForExport(rawJson));
                        ctrl.RaiseToast(savePath, false);
                    }
                }, exportBtn);
            };

            var body = UiKit.VStack(10, UiKit.HStack(8, runBtn, exportBtn), MakeDialogScroll(listPanel, height: 360));
            body.Width = Math.Clamp(root.Size.Width - 120, 440, 560);

            _ = ExecuteDiagAsync();
            var dlg = UiKit.CreateDialog(root, I18n.T("tools.diag", lang));
            dlg.Resources["ContentDialogMaxWidth"] = 640.0;
            dlg.Content = body;
            dlg.CloseButtonText = isEn ? "Close" : "关闭";
            await ShowDialogCancellableAsync(dlg, diagCts, onClosed: () => { diagClosed = true; StopDiagSpinner(); });
        });

    private static string FormatDiagCheckLabel(string id, bool isEn) => id switch
    {
        "coreInstalled" => isEn ? "Core Binary" : "内核文件",
        "coreRunning" => isEn ? "Core Process" : "内核进程",
        "mixedPort" => isEn ? "Mixed Port" : "代理端口",
        "apiPort" => isEn ? "API Port" : "控制端口",
        "clashApi" => isEn ? "Controller API" : "控制接口",
        "geodataBackend" => isEn ? "GeoData Engine" : "GeoData 引擎",
        "systemProxy" => isEn ? "System Proxy" : "系统代理",
        "tun" => isEn ? "TUN Adapter" : "TUN 虚拟网卡",
        "dns" => isEn ? "System DNS" : "系统 DNS",
        "directIp" => isEn ? "Direct Egress" : "直连出口 IP",
        "proxyIp" => isEn ? "Proxy Egress" : "代理出口 IP",
        "egressCompare" => isEn ? "Egress Compare" : "出口对比",
        _ => id
    };

    // 11. Port Inspector Dialog
    public static Task ShowPortInspectorDialogAsync(XamlRoot? xamlRoot, DartController ctrl) =>
        RunDialogAsync(xamlRoot, root =>
        {
            var s = ctrl.Store.GetSettings();
            var isEn = s.Language == "en";
            return ShowInputToolDialogAsync(
                root, I18n.T("tools.port", s.Language), $"{s.MixedPort}, {s.ClashApiPort}", "",
                isEn ? "Ports to inspect" : "要检查的端口号",
                isEn ? "Inspect" : "检查",
                autoRun: true, isEn,
                async (portsText, list, ct) =>
                {
                    var rows = await ctrl.Toolbox.InspectPortsAsync(portsText, ct);
                    if (ct.IsCancellationRequested) return;
                    foreach (var r in rows)
                    {
                        var owner = r.Listening
                            ? (r.OwnerName != null ? $"{r.OwnerName} (PID {r.OwnerPid})" : (isEn ? "Listening" : "正在监听"))
                            : (isEn ? "Available" : "空闲可用");
                        var line = UiKit.Cols("1*,Auto", 0, UiKit.Txt($":{r.Port} ({r.Role}) — {owner}", 14), UiKit.MakeBadge(r.Status, r.Status));
                        list.Children.Add(UiKit.MakePanel(line, new Thickness(12, 8, 12, 8), 8));
                    }
                }, useScroll: false);
        });

    // 13. DNS Comparison Dialog
    public static Task ShowDnsCompareDialogAsync(XamlRoot? xamlRoot, DartController ctrl) =>
        RunDialogAsync(xamlRoot, root =>
        {
            var lang = ctrl.Store.CurrentLanguage;
            var isEn = lang == "en";
            return ShowInputToolDialogAsync(
                root, I18n.T("tools.dns", lang), "www.google.com", "",
                isEn ? "Domain to query" : "查询域名",
                isEn ? "Compare" : "对比",
                autoRun: false, isEn,
                async (host, resultsPanel, ct) =>
                {
                    var res = await ctrl.Toolbox.CompareDnsAsync(host, ct);
                    if (ct.IsCancellationRequested) return;
                    resultsPanel.Children.Add(UiKit.HStack(8,
                        UiKit.Txt(isEn ? "Assessment:" : "污染检测：", 14, semi: true),
                        UiKit.MakeBadge(res.AssessmentResult, res.AssessmentStatus)));

                    foreach (var p in res.Results)
                    {
                        var top = UiKit.Cols("1*,Auto", 0,
                            UiKit.Txt($"{p.Id.ToUpperInvariant()} · {p.Address} ({p.Via})", 14, semi: true),
                            UiKit.MakeBadge($"{p.Status} · {p.DurationMs}ms", p.Status));
                        var answers = UiKit.Txt(p.Answers.Count > 0 ? string.Join(", ", p.Answers) : (p.Error ?? "-"), 12, subtle: true, wrap: true);
                        answers.IsTextSelectionEnabled = true;
                        resultsPanel.Children.Add(UiKit.MakePanel(UiKit.VStack(4, top, answers), new Thickness(12, 8, 12, 8), 8));
                    }
                });
        });

    private static string FormatEndpoint(string ip, string port) =>
        string.IsNullOrEmpty(ip) ? "-" : (string.IsNullOrEmpty(port) ? ip : $"{ip}:{port}");

    // 10. Connection Details Dialog
    public static Task ShowConnectionDetailsDialogAsync(XamlRoot? xamlRoot, ConnectionItem conn, bool isEn) =>
        RunDialogAsync(xamlRoot, async resolvedRoot =>
        {
            var lang = isEn ? "en" : "zh";
            var nowUtc = DateTimeOffset.UtcNow;
            var isClosed = conn.ClosedAtUnixMs > 0;
            var host = conn.Metadata.Host;
            var destEp = FormatEndpoint(conn.Metadata.DestinationIp, conn.Metadata.DestinationPort);
            var srcEp = FormatEndpoint(conn.Metadata.SourceIp, conn.Metadata.SourcePort);
            var procName = ConnectionAnalytics.GetProcessName(conn);
            var chainText = conn.Chains.Count > 0
                ? string.Join(" → ", Enumerable.Reverse(conn.Chains).Select(c => UiKit.CleanStrategyName(c, lang)))
                : "-";
            var durationStr = ConnectionAnalytics.FormatDuration(ConnectionAnalytics.GetDurationSeconds(conn, nowUtc));
            var netText = string.IsNullOrEmpty(conn.Metadata.Type)
                ? conn.Metadata.Network.ToUpperInvariant()
                : $"{conn.Metadata.Network.ToUpperInvariant()} · {conn.Metadata.Type}";
            var startDisplay = DateTimeOffset.TryParse(conn.Start, out var startDto)
                ? startDto.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")
                : "-";
            var statusDisplay = isClosed
                ? (isEn
                    ? $"Closed ({DateTimeOffset.FromUnixTimeMilliseconds(conn.ClosedAtUnixMs).ToLocalTime():HH:mm:ss})"
                    : $"已关闭 ({DateTimeOffset.FromUnixTimeMilliseconds(conn.ClosedAtUnixMs).ToLocalTime():HH:mm:ss})")
                : (isEn ? "Active" : "活动中");

            var panel = new StackPanel { Spacing = 8, Padding = new Thickness(0, 0, 12, 0) };
            AddKvRow(panel, isEn ? "Status" : "状态", statusDisplay);
            AddKvRow(panel, isEn ? "Network" : "网络协议", netText);
            if (!string.IsNullOrEmpty(host)) AddKvRow(panel, isEn ? "Host / SNI" : "目标域名", host);
            AddKvRow(panel, isEn ? "Destination" : "目标地址", destEp);
            AddKvRow(panel, isEn ? "Source" : "来源地址", srcEp);
            if (!string.IsNullOrEmpty(procName)) AddKvRow(panel, isEn ? "Process" : "来源进程", procName);
            if (!string.IsNullOrEmpty(conn.Metadata.ProcessPath)) AddKvRow(panel, isEn ? "Process Path" : "进程路径", conn.Metadata.ProcessPath);
            AddKvRow(panel, isEn ? "Matched Rule" : "命中规则", string.IsNullOrEmpty(conn.Rule) ? "-" : conn.Rule);
            AddKvRow(panel, isEn ? "Outbound Chain" : "出站链路", chainText);
            AddKvRow(panel, isEn ? "Started / Duration" : "建立时间 / 时长", $"{startDisplay} ({durationStr})");
            if (!isClosed)
                AddKvRow(panel, isEn ? "Live Speed" : "实时速率", $"↓ {I18n.FormatRate(conn.DownloadRate)}  ·  ↑ {I18n.FormatRate(conn.UploadRate)}");
            AddKvRow(panel, isEn ? "Total Traffic" : "累计流量", $"↓ {I18n.FormatBytes(conn.Download)}  ·  ↑ {I18n.FormatBytes(conn.Upload)}");
            AddKvRow(panel, isEn ? "Connection ID" : "连接 ID", string.IsNullOrEmpty(conn.Id) ? "-" : conn.Id);

            var dlg = UiKit.CreateDialog(resolvedRoot, isEn ? "Connection Details" : "连接详情");
            dlg.Resources["ContentDialogMaxWidth"] = 640.0;
            dlg.Content = MakeDialogScroll(panel, maxHeight: 420, width: Math.Clamp(resolvedRoot.Size.Width - 120, 440, 560));
            dlg.PrimaryButtonText = isEn ? "Copy Summary" : "复制摘要";
            dlg.CloseButtonText = isEn ? "Close" : "关闭";
            dlg.PrimaryButtonClick += (_, e) =>
            {
                e.Cancel = true;
                var summary =
                    $"Status: {statusDisplay}\r\nNetwork: {netText}\r\nHost: {host}\r\nDestination: {destEp}\r\n" +
                    $"Source: {srcEp}\r\nProcess: {procName} ({conn.Metadata.ProcessPath})\r\nRule: {conn.Rule}\r\n" +
                    $"Chain: {chainText}\r\nStarted: {startDisplay} ({durationStr})\r\n" +
                    $"Traffic: Down {I18n.FormatBytes(conn.Download)} / Up {I18n.FormatBytes(conn.Upload)}\r\nID: {conn.Id}";
                UiKit.CopyText(summary);
            };

            await ShowDialogSerializedAsync(dlg);
        });
}
