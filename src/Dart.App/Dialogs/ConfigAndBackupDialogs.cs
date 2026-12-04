using Dart.App.Helpers;
using Dart.Core.Converter;
using Dart.Core.Localization;
using Dart.Core.Models;
using Dart.Core.Runtime;
using Dart.Core.SystemIntegration;
using Microsoft.UI.Text;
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

            var headerRow = new Grid { ColumnSpacing = 8 };
            headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var sourceTitle = new TextBlock
            {
                Text = isEn ? "Preparing configuration..." : "正在生成配置...",
                FontSize = 13.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = UiKit.PrimaryTextBrush(),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            var checkingSpinner = new ProgressRing { Width = 14, Height = 14, IsActive = true, VerticalAlignment = VerticalAlignment.Center };
            var statusBadge = new BadgeSlot();
            statusBadge.Set(isEn ? "Checking..." : "检查中...", "accent");
            Grid.SetColumn(sourceTitle, 0);
            Grid.SetColumn(checkingSpinner, 1);
            Grid.SetColumn(statusBadge, 2);
            headerRow.Children.Add(sourceTitle);
            headerRow.Children.Add(checkingSpinner);
            headerRow.Children.Add(statusBadge);

            var metaPanel = new StackPanel { Spacing = 4 };
            var validationMsgText = new TextBlock
            {
                Text = isEn ? "Validating configuration syntax..." : "正在校验配置语法...",
                FontSize = 12,
                Foreground = UiKit.SubtleTextBrush(),
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            };
            var valScroll = MakeDialogScroll(new Border { Padding = new Thickness(0, 0, 14, 0), Child = validationMsgText }, maxHeight: 64);

            var valRow = new Grid { ColumnSpacing = 10 };
            valRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(108) });
            valRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            valRow.Children.Add(new TextBlock { Text = isEn ? "Check Result" : "检查结果", FontSize = 12, Foreground = UiKit.SubtleTextBrush(), VerticalAlignment = VerticalAlignment.Top });
            Grid.SetColumn(valScroll, 1);
            valRow.Children.Add(valScroll);

            var compatInfoBar = new InfoBar
            {
                Severity = InfoBarSeverity.Warning,
                IsClosable = false,
                Visibility = Visibility.Collapsed
            };
            var switchBackBtn = new Button
            {
                Content = isEn ? "Switch to Mihomo" : "切回 Mihomo 内核",
                CornerRadius = new CornerRadius(6)
            };
            compatInfoBar.ActionButton = switchBackBtn;

            var summaryBox = UiKit.MakeSubPanel(new StackPanel
            {
                Spacing = 6,
                Children = { metaPanel, valRow, compatInfoBar }
            }, new Thickness(12, 8, 12, 8), 6);

            var previewHeader = new Grid { ColumnSpacing = 8 };
            previewHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            previewHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            previewHeader.Children.Add(new TextBlock
            {
                Text = isEn ? "Config Preview (YAML)" : "配置预览（YAML）",
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = UiKit.PrimaryTextBrush(),
                VerticalAlignment = VerticalAlignment.Center
            });

            var fullYaml = "";
            var copyYamlBtn = UiKit.CreateToolbarButton("\uE8C8", isEn ? "Copy Full YAML" : "复制完整 YAML");
            copyYamlBtn.HorizontalAlignment = HorizontalAlignment.Right;
            copyYamlBtn.IsEnabled = false;
            copyYamlBtn.Click += (_, _) =>
            {
                if (!string.IsNullOrEmpty(fullYaml))
                    UiKit.CopyTextWithToast(fullYaml, ctrl, isEn ? "Copied full YAML to clipboard." : "已复制完整 YAML 到剪贴板。");
            };
            Grid.SetColumn(copyYamlBtn, 1);
            previewHeader.Children.Add(copyYamlBtn);

            var previewLines = Array.Empty<string>();
            var lineFactory = new PooledElementFactory(() => new YamlPreviewLineControl(), maxPool: 32);
            var yamlRepeater = new ItemsRepeater
            {
                Margin = new Thickness(8, 6, 18, 10),
                Layout = new StackLayout { Spacing = 2 },
                ItemTemplate = lineFactory
            };
            yamlRepeater.ElementPrepared += (_, e) =>
            {
                if (e.Element is YamlPreviewLineControl row && e.Index >= 0 && e.Index < previewLines.Length)
                    row.Bind(e.Index + 1, previewLines[e.Index]);
            };
            var yamlContainer = UiKit.MakeSubPanel(MakeDialogScroll(yamlRepeater, height: yamlHeight), new Thickness(0), 6);

            var panel = new Grid { Width = contentWidth, RowSpacing = 10 };
            for (var r = 0; r < 4; r++)
                panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(headerRow, 0);
            Grid.SetRow(summaryBox, 1);
            Grid.SetRow(previewHeader, 2);
            Grid.SetRow(yamlContainer, 3);
            panel.Children.Add(headerRow);
            panel.Children.Add(summaryBox);
            panel.Children.Add(previewHeader);
            panel.Children.Add(yamlContainer);

            var cts = new CancellationTokenSource();
            var token = cts.Token;
            var dlg = UiKit.CreateDialog(root, I18n.T("tools.config", lang));
            dlg.Resources["ContentDialogMaxWidth"] = 700.0;
            dlg.Content = panel;
            dlg.CloseButtonText = isEn ? "Close" : "关闭";
            dlg.Closed += (_, _) =>
            {
                checkingSpinner.IsActive = false;
                try { cts.Cancel(); } catch { }
                lineFactory.TrimPool();
            };

            switchBackBtn.Click += async (_, _) =>
            {
                switchBackBtn.IsEnabled = false;
                try
                {
                    if (ctrl.Core.ResolveBinaryPathForCore(AppConstants.CoreTypeMihomo) == null)
                    {
                        ctrl.RaiseToast(isEn
                            ? "Mihomo core is not installed yet. Install it in Settings -> Core Management."
                            : "尚未安装 Mihomo 内核，请前往「设置 -> 管理内核」安装。", true);
                        return;
                    }
                    await ctrl.SwitchCoreTypeAsync(AppConstants.CoreTypeMihomo, token);
                    ctrl.RaiseToast(isEn ? "Switched back to Mihomo core." : "已切回 Mihomo 内核。", false);
                    dlg.Hide();
                }
                catch (OperationSupersededException) { }
                catch (OperationCanceledException) { }
                catch (Exception ex) { ctrl.RaiseToast(ex.Message, true); }
                finally { switchBackBtn.IsEnabled = true; }
            };

            var dq = dlg.DispatcherQueue;
            var bgTask = Task.Run(async () =>
            {
                try
                {
                    var (profile, built) = await ctrl.BuildCurrentConfigInternalAsync().ConfigureAwait(false);
                    var activeCore = ctrl.Store.CurrentCoreType;
                    var enableTun = ctrl.Store.CurrentEnableTun;
                    var coreDisplay = activeCore == AppConstants.CoreTypeFletch
                        ? (isEn ? "Fletch Core" : "Fletch 专属内核")
                        : "Mihomo";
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

            try
            {
                await ShowDialogSerializedAsync(dlg);
            }
            finally
            {
                try { cts.Cancel(); } catch { }
                try { await bgTask.ConfigureAwait(false); } catch { }
                cts.Dispose();
            }
        });

    private sealed partial class YamlPreviewLineControl : Grid
    {
        private readonly TextBlock _ln = new()
        {
            Width = 34,
            FontSize = 11,
            FontFamily = UiKit.MonoFontFamily,
            Foreground = UiKit.SubtleTextBrush(),
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 0, 8, 0)
        };
        private readonly TextBlock _code = new()
        {
            FontSize = 11,
            FontFamily = UiKit.MonoFontFamily,
            Foreground = UiKit.PrimaryTextBrush(),
            TextWrapping = TextWrapping.Wrap
        };

        public YamlPreviewLineControl()
        {
            ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            SetColumn(_ln, 0);
            SetColumn(_code, 1);
            Children.Add(_ln);
            Children.Add(_code);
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

            exportBtn.Click += async (_, _) =>
            {
                if (!exportBtn.IsEnabled) return;
                exportBtn.IsEnabled = false;
                try
                {
                    var path = await UiKit.PickSaveFileAsync(ownerWindow, $"Dart-backup-{DateTime.Now:yyyyMMdd}.json", ".json", "Dart Backup");
                    if (string.IsNullOrEmpty(path)) return;
                    await Task.Run(() => ctrl.Backups.ExportBackup(path));
                    ctrl.RaiseToast(isEn ? $"Backup saved: {path}" : $"备份已导出：{path}", false);
                }
                catch (Exception ex) { ctrl.RaiseToast(ex.Message, true); }
                finally { exportBtn.IsEnabled = true; }
            };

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

            dlg.PrimaryButtonClick += async (_, e) =>
            {
                if (selectedSummary == null) return;
                var d = e.GetDeferral();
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
                    ctrl.RaiseToast(
                        restoredSettings.Language == "en" ? "Backup restored successfully." : "备份已成功恢复。",
                        false);
                }
                catch (Exception ex)
                {
                    ctrl.RaiseToast(ex.Message, true);
                    if (!restoredOk) e.Cancel = true;
                }
                finally { d.Complete(); }
            };

            var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { exportBtn, selectBtn } };
            dlg.Content = new StackPanel { Spacing = 12, MinWidth = 460, Children = { bar, summaryPanel } };
            await ShowDialogSerializedAsync(dlg);
        });
}
