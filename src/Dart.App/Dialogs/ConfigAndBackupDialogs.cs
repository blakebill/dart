using Dart.App.Helpers;
using Dart.Core.Converter;
using Dart.Core.Localization;
using Dart.Core.Models;
using Dart.Core.Runtime;
using Dart.Core.SystemIntegration;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Dart.App.Dialogs;

public static partial class AppDialogs
{
    // 10. Config Checker Dialog (Instant Open + Properly Bounded Layout + Non-Overlapping Virtualized YAML Preview)
    public static Task ShowConfigCheckerDialogAsync(XamlRoot? xamlRoot, DartController ctrl) =>
        RunDialogAsync(xamlRoot, async root =>
        {
            var lang = ctrl.Store.CurrentLanguage;
            var isEn = lang == "en";
            var contentWidth = Math.Clamp(root.Size.Width - 120, 440, 620);
            var yamlHeight = Math.Clamp(root.Size.Height - 420, 150, 260);

            var sourceTitle = UiKit.Txt(isEn ? "Preparing configuration..." : "正在生成配置...", 13.5, semi: true, ellipsis: true);
            var checkingSpinner = new ProgressRing { Width = 14, Height = 14, IsActive = true, VerticalAlignment = VerticalAlignment.Center };
            var statusBadge = new BadgeSlot(isEn ? "Checking..." : "检查中...", "accent");
            var headerRow = UiKit.Cols("1*,Auto,Auto", 8, sourceTitle, checkingSpinner, statusBadge);

            var metaPanel = new StackPanel { Spacing = 4 };
            var validationMsgText = UiKit.Txt(isEn ? "Validating configuration syntax..." : "正在校验配置语法...", 12, subtle: true, wrap: true);
            validationMsgText.IsTextSelectionEnabled = true;
            var valScroll = MakeDialogScroll(new Border { Padding = new Thickness(0, 0, 14, 0), Child = validationMsgText }, maxHeight: 64);

            var valLabel = UiKit.Txt(isEn ? "Check Result" : "检查结果", 12, subtle: true);
            valLabel.VerticalAlignment = VerticalAlignment.Top;
            var valRow = UiKit.Cols("108,1*", 10, valLabel, valScroll);

            var switchBackBtn = new Button { Content = isEn ? "Switch to Mihomo" : "切回 Mihomo 内核", CornerRadius = new CornerRadius(6) };
            var compatInfoBar = new InfoBar { Severity = InfoBarSeverity.Warning, IsClosable = false, Visibility = Visibility.Collapsed, ActionButton = switchBackBtn };
            var summaryBox = UiKit.MakeSubPanel(UiKit.VStack(6, metaPanel, valRow, compatInfoBar), new Thickness(12, 8, 12, 8), 6);

            var fullYaml = "";
            var copyYamlBtn = UiKit.CreateToolbarButton("\uE8C8", isEn ? "Copy Full YAML" : "复制完整 YAML");
            copyYamlBtn.HorizontalAlignment = HorizontalAlignment.Right;
            copyYamlBtn.IsEnabled = false;
            copyYamlBtn.Click += (_, _) =>
            {
                if (!string.IsNullOrEmpty(fullYaml))
                    UiKit.CopyTextWithToast(fullYaml, ctrl, isEn ? "Copied full YAML to clipboard." : "已复制完整 YAML 到剪贴板。");
            };
            var previewHeader = UiKit.Cols("1*,Auto", 8, UiKit.Txt(isEn ? "Config Preview (YAML)" : "配置预览（YAML）", 12.5, semi: true), copyYamlBtn);

            var previewLines = Array.Empty<string>();
            var (yamlRepeater, lineFactory) = UiKit.CreatePooledRepeater(
                () => new YamlPreviewLineControl(),
                (row, idx) => { if (idx >= 0 && idx < previewLines.Length) row.Bind(idx + 1, previewLines[idx]); },
                spacing: 2, maxPool: 32);
            yamlRepeater.Margin = new Thickness(8, 6, 18, 10);
            var yamlContainer = UiKit.MakeSubPanel(MakeDialogScroll(yamlRepeater, height: yamlHeight), new Thickness(0), 6);

            var panel = UiKit.VStack(10, headerRow, summaryBox, previewHeader, yamlContainer);
            panel.Width = contentWidth;

            using var cts = new CancellationTokenSource();
            var token = cts.Token;
            var dlg = UiKit.CreateDialog(root, I18n.T("tools.config", lang));
            dlg.Resources["ContentDialogMaxWidth"] = 700.0;
            dlg.Content = panel;
            dlg.CloseButtonText = isEn ? "Close" : "关闭";

            switchBackBtn.Click += async (_, _) => await UiKit.RunSafeAsync(ctrl, async () =>
            {
                if (ctrl.Core.ResolveBinaryPathForCore(AppConstants.CoreTypeMihomo) == null)
                {
                    ctrl.RaiseToast(isEn
                        ? "Mihomo core is not installed yet. Install it in Settings -> Core Management."
                        : "尚未安装 Mihomo 内核，请前往「设置 -> 管理内核」安装。", true);
                    return;
                }
                try
                {
                    await ctrl.SwitchCoreTypeAsync(AppConstants.CoreTypeMihomo, token);
                    ctrl.RaiseToast(isEn ? "Switched back to Mihomo core." : "已切回 Mihomo 内核。", false);
                    dlg.Hide();
                }
                catch (OperationCanceledException) { }
            }, switchBackBtn);

            var dq = dlg.DispatcherQueue;
            var bgTask = Task.Run(async () =>
            {
                try
                {
                    var (profile, built) = await ctrl.BuildCurrentConfigInternalAsync().ConfigureAwait(false);
                    var activeCore = ctrl.Store.CurrentCoreType;
                    var enableTun = ctrl.Store.CurrentEnableTun;
                    var coreDisplay = activeCore == AppConstants.CoreTypeFletch ? (isEn ? "Fletch Core" : "Fletch 专属内核") : "Mihomo";
                    var yaml = built.Yaml;
                    var bytes = System.Text.Encoding.UTF8.GetByteCount(yaml);
                    var allLines = yaml.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
                    var cappedLines = allLines.Length <= 1500
                        ? allLines
                        : [.. allLines.Take(1500), isEn ? $"# ... ({allLines.Length - 1500} additional lines omitted; click Copy Full YAML for full content)" : $"# ... 其余 {allLines.Length - 1500} 行已省略，请点击「复制完整 YAML」获取完整内容"];
                    var dnsMode = enableTun ? "fake-ip" : "redir-host";

                    dq.TryEnqueue(() =>
                    {
                        if (token.IsCancellationRequested) return;
                        fullYaml = yaml;
                        copyYamlBtn.IsEnabled = true;
                        sourceTitle.Text = $"{profile.Name} ({profile.Format})";
                        metaPanel.Children.Clear();
                        AddCompactKvRow(metaPanel, isEn ? "Core" : "运行内核", coreDisplay);
                        AddCompactKvRow(metaPanel, isEn ? "Nodes" : "节点数量", isEn
                            ? $"{built.GeneratedNodes} / {profile.Nodes.Count} (Dropped: {built.DroppedNodes})"
                            : $"可用 {built.GeneratedNodes} / 共 {profile.Nodes.Count}（忽略 {built.DroppedNodes}）");
                        AddCompactKvRow(metaPanel, isEn ? "Rules" : "规则条数", built.GeneratedRules.ToString());
                        AddCompactKvRow(metaPanel, "DNS / TUN", $"{dnsMode} · TUN {(enableTun ? (isEn ? "ON" : "开") : (isEn ? "OFF" : "关"))}");
                        AddCompactKvRow(metaPanel, isEn ? "Size" : "文件大小", $"{I18n.FormatBytes(bytes)} · {allLines.Length} {(isEn ? "lines" : "行")}");

                        if (activeCore == AppConstants.CoreTypeFletch && built.IncompatibleNodes > 0)
                        {
                            var reasonSummary = CoreConfigBuilder.FormatCompatibilityReasonSummary(built.IncompatibleReasons, isEn);
                            compatInfoBar.Title = isEn ? "Fletch Compatibility Filter" : "Fletch 协议兼容过滤";
                            compatInfoBar.Message = isEn
                                ? $"Skipped {built.IncompatibleNodes} node(s) unsupported by Fletch ({reasonSummary})."
                                : $"已跳过 {built.IncompatibleNodes} 个 Fletch 暂不支持的节点（{reasonSummary}），不影响其余节点正常使用。";
                            compatInfoBar.IsOpen = true;
                            compatInfoBar.Visibility = Visibility.Visible;
                        }
                        else
                        {
                            compatInfoBar.IsOpen = false;
                            compatInfoBar.Visibility = Visibility.Collapsed;
                        }

                        previewLines = cappedLines;
                        yamlRepeater.ItemsSource = AotItemsVector.FromCount(previewLines.Length);
                    });

                    var bin = ctrl.Core.ResolveBinaryPath();
                    string valStatus, valBadgeText, valMsg;
                    if (bin == null)
                    {
                        valStatus = "missing";
                        valBadgeText = isEn ? "Missing Core" : "缺少内核";
                        valMsg = isEn ? $"{coreDisplay} core is not installed." : $"尚未安装 {coreDisplay} 内核。";
                    }
                    else
                    {
                        var (ok, output) = await ctrl.Core.ValidateConfigYamlAsync(yaml, token).ConfigureAwait(false);
                        valStatus = ok ? "pass" : "fail";
                        valBadgeText = ok ? (isEn ? "Passed" : "通过") : (isEn ? "Failed" : "未通过");
                        valMsg = string.IsNullOrWhiteSpace(output)
                            ? (ok ? (isEn ? "Configuration syntax validation passed." : "配置语法校验通过。") : (isEn ? "Configuration syntax validation failed." : "配置语法校验未通过。"))
                            : output.Trim();
                    }

                    dq.TryEnqueue(() =>
                    {
                        if (token.IsCancellationRequested) return;
                        checkingSpinner.IsActive = false;
                        checkingSpinner.Visibility = Visibility.Collapsed;
                        statusBadge.Set(valBadgeText, valStatus);
                        validationMsgText.Text = valMsg;
                        validationMsgText.Foreground = valStatus == "fail"
                            ? UiKit.BrushOf(UiKit.AccessibleDangerColor())
                            : UiKit.PrimaryTextBrush();
                    });
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    dq.TryEnqueue(() =>
                    {
                        if (token.IsCancellationRequested) return;
                        checkingSpinner.IsActive = false;
                        checkingSpinner.Visibility = Visibility.Collapsed;
                        statusBadge.Set(isEn ? "Error" : "异常", "fail");
                        validationMsgText.Text = ex.Message;
                        validationMsgText.Foreground = UiKit.BrushOf(UiKit.AccessibleDangerColor());
                        if (ctrl.Store.CurrentCoreType == AppConstants.CoreTypeFletch &&
                            ex.Message.Contains("Fletch", StringComparison.OrdinalIgnoreCase))
                        {
                            compatInfoBar.Title = isEn ? "Fletch Compatibility Notice" : "Fletch 兼容性提示";
                            compatInfoBar.Message = isEn
                                ? "You can switch back to Mihomo core with one click to use these nodes."
                                : "如需使用这些节点，可点击右侧按钮一键切回 Mihomo 内核。";
                            compatInfoBar.IsOpen = true;
                            compatInfoBar.Visibility = Visibility.Visible;
                        }
                    });
                }
            }, token);

            await ShowDialogCancellableAsync(dlg, cts, () => bgTask, () => { checkingSpinner.IsActive = false; lineFactory.TrimPool(); });
        });

    private sealed partial class YamlPreviewLineControl : Grid
    {
        private readonly TextBlock _ln = new()
        {
            Width = 34, FontSize = 11, FontFamily = UiKit.MonoFontFamily,
            Foreground = UiKit.SubtleTextBrush(), TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 0, 8, 0)
        };
        private readonly TextBlock _code = UiKit.Txt(size: 11, mono: true, wrap: true);

        public YamlPreviewLineControl()
        {
            UiKit.InitCols(this, "Auto,1*", 0, _ln, _code);
            // Defer text-selection peer creation until pointer hover/press for faster scrolling
            PointerEntered += (_, _) => { if (!_code.IsTextSelectionEnabled) _code.IsTextSelectionEnabled = true; };
        }

        public void Bind(int lineNum, string text)
        {
            _ln.Text = lineNum.ToString();
            _code.Text = text;
        }
    }

    // 12. Backup & Restore Dialog
    public static Task ShowBackupRestoreDialogAsync(XamlRoot? xamlRoot, Window ownerWindow, DartController ctrl) =>
        RunDialogAsync(xamlRoot, async root =>
        {
            var lang = ctrl.Store.CurrentLanguage;
            var isEn = lang == "en";
            var exportBtn = new Button { Content = isEn ? "Export Backup" : "导出备份", MinWidth = 120, CornerRadius = new CornerRadius(6), Style = UiKit.TryGetStyle("AccentButtonStyle") };
            var selectBtn = new Button { Content = isEn ? "Select Backup File..." : "选择备份文件...", CornerRadius = new CornerRadius(6) };
            var summaryPanel = new StackPanel { Spacing = 8 };
            BackupSummary? selectedSummary = null;

            var dlg = UiKit.CreateDialog(root, I18n.T("tools.backup", lang));
            dlg.CloseButtonText = isEn ? "Close" : "关闭";

            exportBtn.Click += async (_, _) => await UiKit.RunSafeAsync(ctrl, async () =>
            {
                var path = await UiKit.PickSaveFileAsync(ownerWindow, $"Dart-backup-{DateTime.Now:yyyyMMdd}.json", ".json", "Dart Backup");
                if (string.IsNullOrEmpty(path)) return;
                await Task.Run(() => ctrl.Backups.ExportBackup(path));
                ctrl.RaiseToast(isEn ? $"Backup saved: {path}" : $"备份已导出：{path}", false);
            }, exportBtn);

            selectBtn.Click += async (_, _) =>
            {
                if (!selectBtn.IsEnabled) return;
                selectBtn.IsEnabled = false;
                try
                {
                    var path = await UiKit.PickOpenFileAsync(ownerWindow, ".json");
                    if (string.IsNullOrEmpty(path)) return;
                    summaryPanel.Children.Clear();
                    selectedSummary = await Task.Run(() => ctrl.Backups.SelectBackupFile(path));
                    AddKvRow(summaryPanel, isEn ? "File" : "备份文件", selectedSummary.FileName);
                    AddKvRow(summaryPanel, isEn ? "Created" : "创建时间", selectedSummary.CreatedAt);
                    AddKvRow(summaryPanel, isEn ? "Profiles / Nodes" : "配置 / 节点数", $"{selectedSummary.Configs} / {selectedSummary.Nodes}");
                    AddKvRow(summaryPanel, isEn ? "Rules (Local / Remote)" : "规则（本地 / 远程）", $"{selectedSummary.LocalRules} / {selectedSummary.RemoteRules}");
                    dlg.PrimaryButtonText = isEn ? "Restore Backup" : "确认恢复";
                }
                catch (Exception ex)
                {
                    selectedSummary = null;
                    dlg.PrimaryButtonText = "";
                    summaryPanel.Children.Clear();
                    summaryPanel.Children.Add(new TextBlock { Text = ex.Message, Foreground = UiKit.BrushOf(UiKit.AccessibleDangerColor()), TextWrapping = TextWrapping.Wrap });
                }
                finally { selectBtn.IsEnabled = true; }
            };

            BindDeferredClick(dlg, true, async e =>
            {
                if (selectedSummary == null) return;
                var token = selectedSummary.Token;
                var restoredOk = false;
                try
                {
                    var wasRunning = ctrl.Core.IsRunning;
                    if (wasRunning) await ctrl.StopCoreAsync(rememberStopped: false);
                    await Task.Run(() => ctrl.Backups.RestoreSelectedBackup(token));
                    restoredOk = true;
                    selectedSummary = null;
                    dlg.PrimaryButtonText = "";

                    var restoredSettings = ctrl.Store.GetSettings();
                    ctrl.Smart.SetMode(restoredSettings.SmartMode);
                    if (!ctrl.IsCustomDataDirectory)
                        await AutoLaunchService.ApplyAsync(restoredSettings.AutoLaunch, restoredSettings.SilentStart, elevatedForTun: false, interactive: false);

                    if (App.CurrentApp.MainShell is { } shell)
                    {
                        shell.ApplyConfiguredTheme();
                        shell.ApplyLanguageImmediately(restoredSettings.Language);
                    }

                    if (wasRunning)
                    {
                        try { await ctrl.StartCoreAsync(); }
                        catch (Exception startEx)
                        {
                            ctrl.RaiseStateChanged();
                            ctrl.RaiseToast(
                                restoredSettings.Language == "en"
                                    ? $"Backup restored, but core restart failed: {startEx.Message}"
                                    : $"备份已恢复，但重启内核失败：{startEx.Message}",
                                true);
                            return;
                        }
                    }

                    ctrl.RaiseStateChanged();
                    ctrl.RaiseToast(restoredSettings.Language == "en" ? "Backup restored successfully." : "备份已成功恢复。", false);
                }
                catch when (!restoredOk)
                {
                    e.Cancel = true;
                    throw;
                }
            }, toastCtrl: ctrl, cancelOnError: false);

            var body = UiKit.VStack(12, UiKit.HStack(8, exportBtn, selectBtn), summaryPanel);
            body.MinWidth = 460;
            dlg.Content = body;
            await ShowDialogSerializedAsync(dlg);
        });
}
