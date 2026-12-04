using System.Diagnostics;
using Dart.App.Helpers;
using Dart.Core.Localization;
using Dart.Core.Models;
using Dart.Core.Runtime;
using Dart.Core.Storage;
using Dart.Core.SystemIntegration;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Dart.App.Dialogs;

public static partial class AppDialogs
{
    // 4. Core Management Dialog
    public static Task ShowCoreManageDialogAsync(XamlRoot? xamlRoot, DartController ctrl, string? preselectCore = null) =>
        RunDialogAsync(xamlRoot, async root =>
        {
            var settings = ctrl.Store.GetSettings();
            var isEn = settings.Language == "en";
            var status = await ctrl.GetRuntimeStatusAsync();
            var activeCore = AppConstants.NormalizeCoreType(settings.CoreType);
            var viewedCore = string.IsNullOrWhiteSpace(preselectCore)
                ? activeCore
                : AppConstants.NormalizeCoreType(preselectCore);

            var coreCombo = new ComboBox { Header = isEn ? "Active Core Engine" : "当前运行内核", HorizontalAlignment = HorizontalAlignment.Stretch };
            coreCombo.Items.Add(new ComboBoxItem { Content = isEn ? "Fletch Core" : "Fletch 专属内核", Tag = AppConstants.CoreTypeFletch });
            coreCombo.Items.Add(new ComboBoxItem { Content = isEn ? "Mihomo Core" : "Mihomo 内核", Tag = AppConstants.CoreTypeMihomo });
            coreCombo.SelectedIndex = viewedCore == AppConstants.CoreTypeMihomo ? 1 : 0;

            var srcCombo = new ComboBox { Header = isEn ? "Mihomo Download Source" : "Mihomo 下载来源", HorizontalAlignment = HorizontalAlignment.Stretch };
            srcCombo.Items.Add(new ComboBoxItem { Content = isEn ? "Dart Custom Core (blakebill/mihomo)" : "定制内核 (blakebill/mihomo)", Tag = "custom" });
            srcCombo.Items.Add(new ComboBoxItem { Content = isEn ? "Official Mihomo (MetaCubeX/mihomo)" : "官方内核 (MetaCubeX/mihomo)", Tag = "official" });
            srcCombo.SelectedIndex = settings.CoreSource == "official" ? 1 : 0;

            var verStr = status.CoreVersion ?? await ctrl.Core.GetCoreVersionAsync();
            var pathText = new TextBlock
            {
                Text = $"{(verStr != null ? "v" + verStr : (isEn ? "Not installed" : "未安装"))}\n{status.CoreBinaryPath ?? (activeCore == AppConstants.CoreTypeFletch ? ctrl.Core.FletchDirectory : ctrl.Core.CoreDataDirectory)}",
                FontSize = 12,
                Foreground = UiKit.SubtleTextBrush(),
                IsTextSelectionEnabled = true,
                TextWrapping = TextWrapping.Wrap
            };

            var openDirBtn = new Button { Content = isEn ? "Open Core Folder" : "打开内核目录", CornerRadius = new CornerRadius(6) };
            openDirBtn.Click += (_, _) =>
            {
                try
                {
                    var bin = ctrl.Core.ResolveBinaryPath();
                    var targetDir = !string.IsNullOrEmpty(bin)
                        ? (Path.GetDirectoryName(bin) ?? ctrl.Core.CoreDataDirectory)
                        : (ctrl.Core.ActiveCoreType == AppConstants.CoreTypeFletch ? ctrl.Core.FletchDirectory : ctrl.Core.CoreDataDirectory);
                    Directory.CreateDirectory(targetDir);
                    Process.Start(new ProcessStartInfo(targetDir) { UseShellExecute = true });
                }
                catch { }
            };

            var smartBadge = new BadgeSlot();
            smartBadge.Set(status.KernelSmart ? (isEn ? "Supported" : "支持") : (isEn ? "App-managed" : "客户端接管"), status.KernelSmart ? "pass" : "neutral");
            var smartRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Children = { new TextBlock { Text = "Kernel Smart:", Foreground = UiKit.PrimaryTextBrush(), VerticalAlignment = VerticalAlignment.Center }, smartBadge }
            };

            var geoAccelBadge = new BadgeSlot();
            var geoAccelRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Visibility = Visibility.Collapsed,
                Children = { new TextBlock { Text = isEn ? "GeoData Engine:" : "GeoData 加速:", Foreground = UiKit.PrimaryTextBrush(), VerticalAlignment = VerticalAlignment.Center }, geoAccelBadge }
            };

            var progress = new ProgressBar { Minimum = 0, Maximum = 100, Visibility = Visibility.Collapsed };
            var msg = new TextBlock { FontSize = 12, Foreground = UiKit.SubtleTextBrush(), TextWrapping = TextWrapping.Wrap };

            var stack = new StackPanel
            {
                Spacing = 12,
                MinWidth = 440,
                Children = { coreCombo, srcCombo, pathText, openDirBtn, smartRow, geoAccelRow, progress, msg }
            };

            var finalRoot = ResolveXamlRoot(root);
            if (finalRoot == null) return;
            var dlg = UiKit.CreateDialog(finalRoot, isEn ? "Manage Proxy Core" : "管理运行内核");
            dlg.Content = stack;
            dlg.PrimaryButtonText = isEn ? "Download / Update Mihomo" : "下载 / 更新 Mihomo";
            dlg.SecondaryButtonText = isEn ? "Restart Core" : "重启内核";
            dlg.CloseButtonText = isEn ? "Close" : "关闭";
            dlg.DefaultButton = ContentDialogButton.Primary;

            var cts = new CancellationTokenSource();
            var closed = false;
            Task? activeOp = null;
            dlg.Closed += (_, _) =>
            {
                closed = true;
                try { cts.Cancel(); } catch { }
            };

            var downloadingCore = false;
            var switchingCore = false;
            var fletchCheckSeq = 0;

            async Task CheckFletchUpdateBannerAsync(string? currentVer)
            {
                var seq = ++fletchCheckSeq;
                try
                {
                    var proxyPort = ctrl.Core.IsRunning ? ctrl.Store.CurrentMixedPort : 0;
                    var info = await ctrl.Updates.CheckFletchCoreUpdateAsync(currentVer, proxyPort, cts.Token);
                    ctrl.RecordDetectedCoreUpdate(AppConstants.CoreTypeFletch, info.HasUpdate ? info.LatestVersion : null, currentVer);
                    if (closed || downloadingCore || switchingCore || viewedCore != AppConstants.CoreTypeFletch || seq != fletchCheckSeq)
                        return;
                    if (info.HasUpdate && !string.IsNullOrWhiteSpace(info.LatestVersion))
                    {
                        var curLabel = string.IsNullOrWhiteSpace(currentVer) ? (isEn ? "unknown" : "未知") : $"v{currentVer}";
                        msg.Text = isEn
                            ? $"New Fletch Core v{info.LatestVersion} is available (current {curLabel}). Click below to update the core independently without upgrading Dart."
                            : $"发现 Fletch 新版本 v{info.LatestVersion}（当前 {curLabel}），点击下方按钮即可独立更新内核（无需升级主程序）。";
                    }
                    else if (!string.IsNullOrWhiteSpace(currentVer))
                    {
                        msg.Text = isEn
                            ? $"Fletch Core v{currentVer} is up to date. Core updates are independent from Dart app releases."
                            : $"当前 Fletch 内核（v{currentVer}）已是最新版本；内核支持独立在线更新，无需升级主程序。";
                    }
                }
                catch { }
            }

            void ApplyCoreModeUi(string coreType, string? version, string? binPath, bool kSmart, CoreRuntimeStatus? liveStatus = null, bool pendingCoreInstall = false, bool triggerFletchUpdateCheck = false)
            {
                var isFletch = coreType == AppConstants.CoreTypeFletch;
                var coreName = isFletch ? "Fletch" : "Mihomo";
                srcCombo.Visibility = isFletch ? Visibility.Collapsed : Visibility.Visible;
                geoAccelRow.Visibility = isFletch ? Visibility.Visible : Visibility.Collapsed;
                dlg.PrimaryButtonText = pendingCoreInstall
                    ? (isEn ? $"Download & Switch to {coreName}" : $"下载并切换至 {coreName}")
                    : (isEn ? $"Download / Update {coreName}" : $"下载 / 更新 {coreName}");
                dlg.IsPrimaryButtonEnabled = !downloadingCore && !switchingCore;
                var fallbackDir = isFletch ? ctrl.Core.FletchDirectory : ctrl.Core.CoreDataDirectory;
                pathText.Text = $"{(version != null ? $"{coreName} v{version}" : (isEn ? "Not installed" : "未安装"))}\n{binPath ?? fallbackDir}";
                smartBadge.Set(
                    pendingCoreInstall ? (isEn ? "Not installed" : "尚未安装") : (kSmart ? (isEn ? "Supported" : "支持") : (isEn ? "App-managed" : "客户端接管")),
                    pendingCoreInstall ? "neutral" : (kSmart ? "pass" : "neutral"));
                if (isFletch)
                {
                    if (liveStatus is { Running: true, GeodataBackend: "fgd-mmap" })
                    {
                        geoAccelBadge.Set(
                            isEn
                                ? $"Fast Index · {liveStatus.FgdGeositeCategories} GeoSite / {liveStatus.FgdGeoipCategories} GeoIP"
                                : $"规则加速已启用 · {liveStatus.FgdGeositeCategories} GeoSite / {liveStatus.FgdGeoipCategories} GeoIP",
                            "teal");
                    }
                    else if (liveStatus is { Running: true } && !string.IsNullOrEmpty(liveStatus.GeodataBackend))
                        geoAccelBadge.Set(isEn ? "Standard Mode" : "常规模式", "warn");
                    else if (FileUtils.IsValidFletchGeoFile(ctrl.Core.FletchGeoDataPath))
                        geoAccelBadge.Set(isEn ? "fletch.fgd ready" : "fletch.fgd 已就绪", "pass");
                    else
                        geoAccelBadge.Set(isEn ? "fletch.fgd not generated" : "尚未生成 fletch.fgd", "neutral");
                }
                if (pendingCoreInstall)
                {
                    msg.Text = isFletch
                        ? (isEn
                            ? "Fletch Core is not installed yet. Click below to download the latest Fletch Core (and fast rule index if missing) and switch automatically."
                            : "尚未安装 Fletch 内核。点击下方按钮将自动从发布源下载最新 Fletch 内核（如缺少规则索引将同步拉取）并切换生效。")
                        : (isEn
                            ? "Mihomo is not bundled by default to keep the installer slim. Choose a download source and click the button below to download Mihomo (and required GeoData if missing) and switch automatically."
                            : "为精简安装包体积，默认未预装 Mihomo 内核。选择下载来源后点击下方按钮，将自动下载 Mihomo（如缺少规则库将同步拉取）并切换生效。");
                }
                else if (isFletch && (string.IsNullOrEmpty(msg.Text) || msg.Text.Contains("Mihomo", StringComparison.Ordinal)))
                {
                    msg.Text = isEn
                        ? "Fletch Core supports independent online updates without upgrading Dart, with built-in mmap fast rule indexing."
                        : "Fletch 内核支持独立在线更新（无需升级主程序），已集成 mmap 快速规则索引。";
                }
                else if (!isFletch && msg.Text.Contains("Fletch", StringComparison.Ordinal))
                {
                    msg.Text = "";
                }

                if (isFletch && !pendingCoreInstall && triggerFletchUpdateCheck)
                    _ = CheckFletchUpdateBannerAsync(version);
            }

            if (ctrl.Core.ResolveBinaryPathForCore(viewedCore) == null)
                ApplyCoreModeUi(viewedCore, null, null, false, null, pendingCoreInstall: true);
            else
                ApplyCoreModeUi(activeCore, verStr, status.CoreBinaryPath, status.KernelSmart, status, triggerFletchUpdateCheck: activeCore == AppConstants.CoreTypeFletch);

            coreCombo.SelectionChanged += async (_, _) =>
            {
                if (closed || switchingCore || downloadingCore) return;
                var selected = (coreCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? AppConstants.CoreTypeFletch;
                viewedCore = selected;
                var prev = ctrl.Store.CurrentCoreType;

                if (ctrl.Core.ResolveBinaryPathForCore(selected) == null)
                {
                    ApplyCoreModeUi(selected, null, null, false, null, pendingCoreInstall: true);
                    return;
                }

                if (string.Equals(selected, prev, StringComparison.Ordinal))
                {
                    var curStatus = await ctrl.GetRuntimeStatusAsync(ct: cts.Token);
                    var curVer = curStatus.CoreVersion ?? await ctrl.Core.GetCoreVersionAsync(cts.Token);
                    if (!closed)
                        ApplyCoreModeUi(selected, curVer, curStatus.CoreBinaryPath, curStatus.KernelSmart, curStatus, triggerFletchUpdateCheck: selected == AppConstants.CoreTypeFletch);
                    return;
                }

                switchingCore = true;
                coreCombo.IsEnabled = false;
                dlg.IsPrimaryButtonEnabled = false;
                dlg.IsSecondaryButtonEnabled = false;
                msg.Text = isEn ? "Switching proxy core..." : "正在切换运行内核...";
                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                activeOp = tcs.Task;
                try
                {
                    await ctrl.SwitchCoreTypeAsync(selected, cts.Token);
                    if (!closed)
                    {
                        var nextStatus = await ctrl.GetRuntimeStatusAsync(ct: cts.Token);
                        var nextVer = nextStatus.CoreVersion ?? await ctrl.Core.GetCoreVersionAsync(cts.Token);
                        msg.Text = isEn
                            ? $"Switched to {(selected == AppConstants.CoreTypeFletch ? "Fletch Core" : "Mihomo Core")}."
                            : $"已切换至 {(selected == AppConstants.CoreTypeFletch ? "Fletch 专属内核" : "Mihomo 内核")}。";
                        ApplyCoreModeUi(selected, nextVer, nextStatus.CoreBinaryPath, nextStatus.KernelSmart, nextStatus, triggerFletchUpdateCheck: selected == AppConstants.CoreTypeFletch);
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    if (!closed)
                    {
                        msg.Text = ex.Message;
                        viewedCore = prev;
                        coreCombo.SelectedIndex = prev == AppConstants.CoreTypeMihomo ? 1 : 0;
                    }
                }
                finally
                {
                    switchingCore = false;
                    tcs.TrySetResult();
                    if (!closed)
                    {
                        coreCombo.IsEnabled = true;
                        dlg.IsSecondaryButtonEnabled = true;
                        dlg.IsPrimaryButtonEnabled = !downloadingCore;
                    }
                }
            };

            dlg.PrimaryButtonClick += async (_, e) =>
            {
                e.Cancel = true;
                if (downloadingCore || switchingCore || closed) return;
                downloadingCore = true;
                fletchCheckSeq++;
                coreCombo.IsEnabled = false;
                dlg.IsPrimaryButtonEnabled = false;
                dlg.IsSecondaryButtonEnabled = false;
                progress.Visibility = Visibility.Visible;
                progress.Value = 0;
                msg.Text = isEn ? "Downloading and verifying SHA-256..." : "正在下载并校验 SHA-256...";
                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                activeOp = tcs.Task;
                try
                {
                    var targetCore = viewedCore;
                    var isFletch = targetCore == AppConstants.CoreTypeFletch;
                    var src = isFletch ? "" : ((srcCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "custom");
                    if (!isFletch)
                        ctrl.Store.UpdateSettings(s => s.CoreSource = src);

                    var needInstallAndSwitch =
                        ctrl.Store.CurrentCoreType != targetCore ||
                        ctrl.Core.ResolveBinaryPathForCore(targetCore) == null;

                    var stageProgress = new Progress<(double Progress, string Stage)>(u =>
                    {
                        if (!closed)
                        {
                            progress.Value = Math.Clamp(u.Progress * 100, 0, 100);
                            msg.Text = u.Stage;
                        }
                    });
                    var pctProgress = new Progress<double>(p => { if (!closed) progress.Value = Math.Clamp(p * 100, 0, 100); });

                    var ver = (isFletch, needInstallAndSwitch) switch
                    {
                        (true, true) => await ctrl.InstallAndSwitchToFletchAsync(stageProgress, cts.Token),
                        (true, false) => await ctrl.UpdateFletchCoreSafelyAsync(pctProgress, cts.Token),
                        (false, true) => await ctrl.InstallAndSwitchToMihomoAsync(src, stageProgress, cts.Token),
                        (false, false) => await ctrl.UpdateCoreSafelyAsync(src, pctProgress, cts.Token)
                    };

                    if (!closed)
                    {
                        var nextStatus = await ctrl.GetRuntimeStatusAsync(ct: cts.Token);
                        var (kSmart, _) = ctrl.Core.GetCachedKernelSmart();
                        var name = isFletch ? "Fletch" : "Mihomo";
                        msg.Text = needInstallAndSwitch
                            ? (isEn ? $"Downloaded and switched to {name} v{ver}." : $"已下载并切换至 {name} v{ver}。")
                            : (isEn ? $"Updated {(isFletch ? "Fletch Core" : "Mihomo")} to v{ver}." : $"已更新至 {name} v{ver}。");
                        ApplyCoreModeUi(targetCore, ver, ctrl.Core.ResolveBinaryPath(bypassCache: true), nextStatus.KernelSmart || kSmart, nextStatus);
                    }
                    ctrl.RaiseStateChanged();
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    if (!closed) msg.Text = ex.Message;
                }
                finally
                {
                    downloadingCore = false;
                    tcs.TrySetResult();
                    if (!closed)
                    {
                        progress.Visibility = Visibility.Collapsed;
                        coreCombo.IsEnabled = true;
                        dlg.IsPrimaryButtonEnabled = !switchingCore;
                        dlg.IsSecondaryButtonEnabled = true;
                    }
                }
            };

            dlg.SecondaryButtonClick += async (_, e) =>
            {
                var d = e.GetDeferral();
                try
                {
                    if (ctrl.Core.IsRunning) await ctrl.RestartCoreIfRunningAsync(cts.Token);
                    else await ctrl.StartCoreAsync(cts.Token);
                }
                catch (OperationSupersededException) { }
                catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
                catch (Exception ex) { ctrl.RaiseToast(ex.Message, true); }
                finally { d.Complete(); }
            };

            try
            {
                await ShowDialogSerializedAsync(dlg);
            }
            finally
            {
                try { cts.Cancel(); } catch { }
                if (activeOp != null)
                {
                    try { await activeOp; } catch { }
                }
                cts.Dispose();
            }
        });

    // 5. Smart Regions Dialog
    public static Task ShowSmartRegionsDialogAsync(XamlRoot? xamlRoot, DartController ctrl) =>
        RunDialogAsync(xamlRoot, async root =>
        {
            var settings = ctrl.Store.GetSettings();
            var isEn = settings.Language == "en";
            var nodes = await ctrl.GetAllDisplayNodesAsync();
            var regions = Dart.Core.Parsers.NodeRegionDetector.SummarizeRegions(nodes, settings.Language);
            var selectedSet = settings.SmartRegions.ToHashSet(StringComparer.Ordinal);
            var allCheckedInitially = selectedSet.Count == 0;

            var checks = new List<CheckBox>();
            var listPanel = new StackPanel { Spacing = 8 };
            if (regions.Count == 0)
            {
                listPanel.Children.Add(new TextBlock
                {
                    Text = isEn ? "No nodes available to classify by region." : "当前配置暂无可识别地区的节点。",
                    Foreground = UiKit.SubtleTextBrush(),
                    FontSize = 12
                });
            }
            foreach (var r in regions)
            {
                var cb = new CheckBox
                {
                    Content = $"{r.Label} ({r.Count})",
                    Tag = r.Code,
                    IsChecked = allCheckedInitially || selectedSet.Contains(r.Code)
                };
                checks.Add(cb);
                listPanel.Children.Add(cb);
            }

            var btnAll = new Button { Content = isEn ? "Select All" : "全选", CornerRadius = new CornerRadius(6) };
            var btnClear = new Button { Content = isEn ? "Clear" : "清除", CornerRadius = new CornerRadius(6) };
            btnAll.Click += (_, _) => { foreach (var c in checks) c.IsChecked = true; };
            btnClear.Click += (_, _) => { foreach (var c in checks) c.IsChecked = false; };

            var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { btnAll, btnClear } };
            var body = new StackPanel { Spacing = 12, MinWidth = 400, Children = { bar, MakeDialogScroll(listPanel, maxHeight: 360) } };

            var finalRoot = ResolveXamlRoot(root);
            if (finalRoot == null) return;
            var dlg = UiKit.CreateDialog(finalRoot, isEn ? "Smart Candidate Regions" : "Smart 候选地区范围");
            dlg.Content = body;
            dlg.PrimaryButtonText = isEn ? "Apply" : "应用";
            dlg.CloseButtonText = isEn ? "Cancel" : "取消";
            dlg.DefaultButton = ContentDialogButton.Primary;

            dlg.PrimaryButtonClick += async (_, e) =>
            {
                if (checks.Count == 0) return;
                var d = e.GetDeferral();
                try
                {
                    var picked = checks.Where(c => c.IsChecked == true).Select(c => (string)c.Tag).ToList();
                    if (picked.Count == 0)
                    {
                        e.Cancel = true;
                        ctrl.RaiseToast(isEn ? "Select at least one region." : "请至少选择一个地区。", true);
                        return;
                    }
                    var saveList = picked.Count == checks.Count ? [] : picked;
                    ctrl.Store.UpdateSettings(s => s.SmartRegions = saveList);
                    await ctrl.RestartCoreIfRunningAsync();
                    ctrl.RaiseStateChanged();
                }
                catch (OperationSupersededException) { }
                catch (Exception ex)
                {
                    e.Cancel = true;
                    ctrl.RaiseToast(ex.Message, true);
                }
                finally { d.Complete(); }
            };

            await ShowDialogSerializedAsync(dlg);
        });

    // 6. GeoData Dialog
    public static Task ShowGeoDataDialogAsync(XamlRoot? xamlRoot, DartController ctrl) =>
        RunDialogAsync(xamlRoot, async root =>
        {
            var isEn = ctrl.Store.CurrentLanguage == "en";
            var fletchInstalled = ctrl.Core.IsFletchInstalled;
            var fgdBannerHost = new Border { Visibility = Visibility.Collapsed };
            var listPanel = new StackPanel { Spacing = 8 };
            var progress = new ProgressBar { Minimum = 0, Maximum = 100, Visibility = Visibility.Collapsed };
            var statusText = new TextBlock { FontSize = 12, Foreground = UiKit.SubtleTextBrush(), TextWrapping = TextWrapping.Wrap };

            void RenderInventory(List<GeoDataFileInfo> items, CoreRuntimeStatus? liveStatus)
            {
                if (liveStatus is { Running: true, CoreType: AppConstants.CoreTypeFletch })
                {
                    var isMmap = string.Equals(liveStatus.GeodataBackend, "fgd-mmap", StringComparison.OrdinalIgnoreCase);
                    var bannerRow = new Grid { ColumnSpacing = 8 };
                    bannerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    bannerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    var title = isMmap
                        ? (isEn
                            ? $"Fletch fast rule index active · {liveStatus.FgdGeositeCategories} GeoSite · {liveStatus.FgdGeoipCategories} GeoIP"
                            : $"Fletch 快速规则索引已启用 · {liveStatus.FgdGeositeCategories} GeoSite · {liveStatus.FgdGeoipCategories} GeoIP")
                        : (isEn
                            ? "Fletch is in standard rule mode; update fletch.fgd to enable fast rule index"
                            : "Fletch 当前为常规规则读取模式，更新 fletch.fgd 即可启用规则加速");

                    var lbl = new TextBlock
                    {
                        Text = title,
                        FontSize = 12,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = UiKit.PrimaryTextBrush(),
                        TextWrapping = TextWrapping.Wrap,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    var accelBadge = UiKit.MakeBadge(isMmap ? (isEn ? "Fast Index" : "规则加速") : (isEn ? "Standard" : "常规模式"), isMmap ? "teal" : "warn");
                    Grid.SetColumn(lbl, 0);
                    Grid.SetColumn(accelBadge, 1);
                    bannerRow.Children.Add(lbl);
                    bannerRow.Children.Add(accelBadge);
                    fgdBannerHost.Child = UiKit.MakeSubPanel(bannerRow, new Thickness(12, 8, 12, 8), 8);
                    fgdBannerHost.Visibility = Visibility.Visible;
                }
                else
                {
                    fgdBannerHost.Visibility = Visibility.Collapsed;
                }

                listPanel.Children.Clear();
                var activeIsFletch = ctrl.Core.ActiveCoreType == AppConstants.CoreTypeFletch;
                foreach (var item in items)
                {
                    var isFgd = string.Equals(item.Name, AppConstants.FletchGeoDataFileName, StringComparison.OrdinalIgnoreCase);
                    if (activeIsFletch != isFgd) continue;

                    var row = new Grid { ColumnSpacing = 8 };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    var meta = item.Size > 0 ? I18n.FormatBytes(item.Size) : "-";
                    if (isFgd && (item.GeositeCategories > 0 || item.GeoipCategories > 0))
                    {
                        meta = item.HasAsn
                            ? $"{meta} · {item.GeositeCategories} GeoSite / {item.GeoipCategories} GeoIP / ASN"
                            : $"{meta} · {item.GeositeCategories} GeoSite / {item.GeoipCategories} GeoIP";
                    }
                    var txt = new TextBlock
                    {
                        Text = $"{item.Name}  ({meta})",
                        Foreground = UiKit.PrimaryTextBrush(),
                        VerticalAlignment = VerticalAlignment.Center,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    };

                    var (badgeText, badgeStyle) = ResolveGeoBadge(item, isFgd, liveStatus, isEn);
                    var badge = UiKit.MakeBadge(badgeText, badgeStyle);
                    Grid.SetColumn(badge, 1);
                    row.Children.Add(txt);
                    row.Children.Add(badge);
                    listPanel.Children.Add(UiKit.MakePanel(row, new Thickness(12, 8, 12, 8), 8));
                }
            }

            var geoCts = new CancellationTokenSource();
            var geoClosed = false;
            Task? activeGeoOp = null;

            var body = new StackPanel { Spacing = 12, MinWidth = 460, Children = { fgdBannerHost, listPanel, progress, statusText } };
            var canRebuildFromDat = ctrl.Core.ActiveCoreType == AppConstants.CoreTypeFletch &&
                fletchInstalled &&
                ctrl.Core.HasValidDatGeoFiles();
            var dlg = UiKit.CreateDialog(root, "GeoData");
            dlg.Content = body;
            dlg.PrimaryButtonText = isEn ? "Update GeoData" : "更新 GeoData";
            if (canRebuildFromDat)
                dlg.SecondaryButtonText = isEn ? "Rebuild Rule Index" : "重建规则索引";
            dlg.CloseButtonText = isEn ? "Close" : "关闭";
            dlg.DefaultButton = ContentDialogButton.Primary;
            dlg.Closed += (_, _) =>
            {
                geoClosed = true;
                try { geoCts.Cancel(); } catch { }
            };

            var busyGeo = false;

            async Task RefreshInventoryAsync()
            {
                try
                {
                    var itemsTask = Task.Run(() => ctrl.Core.GetGeoDataInventory());
                    var statusTask = ctrl.GetRuntimeStatusAsync(ct: geoCts.Token);
                    await Task.WhenAll(itemsTask, statusTask);
                    if (!geoClosed)
                    {
                        RenderInventory(itemsTask.Result, statusTask.Result);
                        if (canRebuildFromDat && !busyGeo)
                            dlg.IsSecondaryButtonEnabled = ctrl.Core.HasValidDatGeoFiles();
                    }
                }
                catch { }
            }

            _ = RefreshInventoryAsync();

            async Task RunGeoActionAsync(bool indeterminate, string startMsg, Func<Task<string>> action)
            {
                if (busyGeo || geoClosed) return;
                busyGeo = true;
                dlg.IsPrimaryButtonEnabled = false;
                dlg.IsSecondaryButtonEnabled = false;
                progress.Visibility = Visibility.Visible;
                progress.IsIndeterminate = indeterminate;
                progress.Value = 0;
                statusText.Text = startMsg;
                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                activeGeoOp = tcs.Task;
                try
                {
                    var doneMsg = await action();
                    await RefreshInventoryAsync();
                    if (!geoClosed) statusText.Text = doneMsg;
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { if (!geoClosed) statusText.Text = ex.Message; }
                finally
                {
                    busyGeo = false;
                    tcs.TrySetResult();
                    if (!geoClosed)
                    {
                        progress.IsIndeterminate = false;
                        progress.Visibility = Visibility.Collapsed;
                        dlg.IsPrimaryButtonEnabled = true;
                        dlg.IsSecondaryButtonEnabled = canRebuildFromDat && ctrl.Core.HasValidDatGeoFiles();
                    }
                }
            }

            dlg.PrimaryButtonClick += async (_, e) =>
            {
                e.Cancel = true;
                var isFletchCore = ctrl.Core.ActiveCoreType == AppConstants.CoreTypeFletch;
                await RunGeoActionAsync(
                    indeterminate: false,
                    isFletchCore
                        ? (isEn ? "Downloading & verifying fletch.fgd.zst..." : "正在下载并校验 fletch.fgd.zst...")
                        : (isEn ? "Downloading GeoIP / Geosite / MMDB..." : "正在下载并校验 GeoData..."),
                    async () =>
                    {
                        await ctrl.UpdateGeoDataSafelyAsync(new Progress<double>(p => { if (!geoClosed) progress.Value = p * 100; }), geoCts.Token);
                        return isFletchCore
                            ? (isEn ? "fletch.fgd updated successfully." : "fletch.fgd 规则索引更新完成。")
                            : (isEn ? "GeoData updated successfully." : "GeoData 更新完成。");
                    });
            };

            dlg.SecondaryButtonClick += async (_, e) =>
            {
                e.Cancel = true;
                if (!fletchInstalled) return;
                await RunGeoActionAsync(
                    indeterminate: true,
                    isEn ? "Generating Fletch fast rule index (fletch.fgd)..." : "正在生成 Fletch 快速规则索引 (fletch.fgd)...",
                    async () =>
                    {
                        var (compiled, hotReloaded) = await ctrl.CompileFletchGeoDataAsync(geoCts.Token);
                        var sizeStr = I18n.FormatBytes(compiled.FileSize);
                        return hotReloaded
                            ? (isEn
                                ? $"Hot-reloaded fast rule index (fletch.fgd): {sizeStr}, {compiled.GeositeCategories} GeoSite / {compiled.GeoipCategories} GeoIP in {compiled.CompileMs} ms."
                                : $"已在线热更新快速规则索引 (fletch.fgd)：{sizeStr}，{compiled.GeositeCategories} GeoSite / {compiled.GeoipCategories} GeoIP，耗时 {compiled.CompileMs} ms。")
                            : (isEn
                                ? $"Generated fast rule index (fletch.fgd): {sizeStr}, {compiled.GeositeCategories} GeoSite / {compiled.GeoipCategories} GeoIP in {compiled.CompileMs} ms."
                                : $"已生成快速规则索引 (fletch.fgd)：{sizeStr}，{compiled.GeositeCategories} GeoSite / {compiled.GeoipCategories} GeoIP，耗时 {compiled.CompileMs} ms。");
                    });
            };

            try
            {
                await ShowDialogSerializedAsync(dlg);
            }
            finally
            {
                try { geoCts.Cancel(); } catch { }
                if (activeGeoOp != null)
                {
                    try { await activeGeoOp; } catch { }
                }
                geoCts.Dispose();
            }
        });

    private static (string Text, string Style) ResolveGeoBadge(GeoDataFileInfo item, bool isFgd, CoreRuntimeStatus? liveStatus, bool isEn)
    {
        if (isFgd)
        {
            if (item.Status == "compiled" && liveStatus is { Running: true, CoreType: AppConstants.CoreTypeFletch, GeodataBackend: "fgd-mmap" })
                return (isEn ? "Fast Index" : "规则加速", "teal");
            return item.Status switch
            {
                "compiled" => (isEn ? "Ready" : "已就绪", "teal"),
                "stale" => (isEn ? "Needs Rebuild" : "待更新", "warn"),
                _ => (isEn ? "Missing" : "未生成", "fail")
            };
        }
        if (item.Status == "missing")
        {
            return string.Equals(item.Name, "ASN.mmdb", StringComparison.OrdinalIgnoreCase)
                ? (isEn ? "Optional" : "可选", "neutral")
                : (isEn ? "Missing" : "缺失", "fail");
        }
        var label = item.Status switch
        {
            "updated" => isEn ? "Updated" : "已更新",
            "bundled" => isEn ? "Bundled" : "已内置",
            "stale" => isEn ? "Outdated" : "待更新",
            "corrupt" => isEn ? "Corrupt" : "已损坏",
            _ => item.Status
        };
        var tone = item.Status switch
        {
            "updated" or "bundled" or "compiled" => "pass",
            "stale" => "warn",
            _ => "fail"
        };
        return (label, tone);
    }

    // 7. UWP Loopback Dialog (Instant Dialog Pop + Virtualized ItemsRepeater + Native FirewallAPI)
    public static Task ShowUwpLoopbackDialogAsync(XamlRoot? xamlRoot, DartController ctrl) =>
        RunDialogAsync(xamlRoot, async root =>
        {
            var isEn = ctrl.Store.CurrentLanguage == "en";
            var searchBox = UiKit.CreateSearchBox(isEn ? "Filter UWP apps..." : "搜索 UWP 应用...");
            var showSysCheck = new CheckBox { Content = isEn ? "Include system packages" : "显示系统组件", IsChecked = false };

            var loadingRing = new ProgressRing { Width = 24, Height = 24, IsActive = true, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            var emptyText = new TextBlock
            {
                Text = isEn ? "No matching UWP packages." : "未找到匹配的 UWP 应用。",
                FontSize = 12.5,
                Foreground = UiKit.SubtleTextBrush(),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Collapsed
            };

            var allApps = new List<UwpAppItem>();
            var filteredApps = new List<UwpAppItem>();
            var initialExemptSids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var selectedSids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var rowFactory = new PooledElementFactory(() => new UwpCheckRowControl((sid, isChecked) =>
            {
                if (isChecked) selectedSids.Add(sid);
                else selectedSids.Remove(sid);
            }), maxPool: 24);

            var repeater = new ItemsRepeater
            {
                Layout = new StackLayout { Spacing = 4 },
                ItemTemplate = rowFactory
            };
            repeater.ElementPrepared += (_, e) =>
            {
                if (e.Element is UwpCheckRowControl row && e.Index >= 0 && e.Index < filteredApps.Count)
                {
                    var item = filteredApps[e.Index];
                    row.Bind(item, selectedSids.Contains(item.Sid));
                }
            };

            var renderedCount = -1;
            void RenderFiltered()
            {
                var q = searchBox.Text.Trim();
                var incSys = showSysCheck.IsChecked == true;
                filteredApps = allApps
                    .Where(a => (incSys || !a.IsSystem) &&
                                (string.IsNullOrEmpty(q) || a.Name.Contains(q, StringComparison.OrdinalIgnoreCase)))
                    .ToList();

                UiKit.SyncRepeater(repeater, filteredApps.Count, ref renderedCount, (el, idx) =>
                {
                    if (el is UwpCheckRowControl row)
                    {
                        var item = filteredApps[idx];
                        row.Bind(item, selectedSids.Contains(item.Sid));
                    }
                });
                emptyText.Visibility = loadingRing.Visibility == Visibility.Collapsed && filteredApps.Count == 0
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }

            searchBox.TextChanged += (_, _) => RenderFiltered();
            searchBox.QuerySubmitted += (_, _) => RenderFiltered();
            showSysCheck.Checked += (_, _) => RenderFiltered();
            showSysCheck.Unchecked += (_, _) => RenderFiltered();

            var listHost = new Grid { Height = 340, Children = { MakeDialogScroll(repeater), loadingRing, emptyText } };

            var body = new StackPanel { Spacing = 10, MinWidth = 460, Children = { searchBox, showSysCheck } };
            if (!AdminService.IsAdministrator())
            {
                body.Children.Add(new TextBlock
                {
                    Text = isEn
                        ? "Modifying exemptions requires Administrator UAC approval and a brief restart."
                        : "修改回环豁免需要管理员授权（UAC）并短暂重启应用。",
                    FontSize = 11.5,
                    Foreground = UiKit.SubtleTextBrush(),
                    TextWrapping = TextWrapping.Wrap
                });
            }
            body.Children.Add(listHost);

            var dlg = UiKit.CreateDialog(root, isEn ? "UWP Loopback Exemptions" : "UWP 回环豁免");
            dlg.Content = body;
            dlg.PrimaryButtonText = isEn ? "Apply" : "应用";
            dlg.CloseButtonText = isEn ? "Close" : "关闭";
            dlg.IsPrimaryButtonEnabled = false;
            dlg.DefaultButton = ContentDialogButton.Primary;
            var uwpClosed = false;
            dlg.Closed += (_, _) =>
            {
                uwpClosed = true;
                loadingRing.IsActive = false;
                rowFactory.TrimPool();
            };

            var dq = dlg.DispatcherQueue;
            _ = Task.Run(() => ctrl.Uwp.ListAppsAsync()).ContinueWith(t =>
            {
                dq.TryEnqueue(() =>
                {
                    loadingRing.IsActive = false;
                    loadingRing.Visibility = Visibility.Collapsed;
                    if (uwpClosed) return;
                    if (t.IsCompletedSuccessfully)
                    {
                        allApps = t.Result;
                        foreach (var a in allApps)
                        {
                            if (a.Exempt)
                            {
                                initialExemptSids.Add(a.Sid);
                                selectedSids.Add(a.Sid);
                            }
                        }
                        dlg.IsPrimaryButtonEnabled = true;
                        RenderFiltered();
                    }
                    else
                    {
                        emptyText.Text = t.Exception?.InnerException?.Message ?? "Failed to enumerate UWP apps.";
                        emptyText.Visibility = Visibility.Visible;
                    }
                });
            }, TaskScheduler.Default);

            dlg.PrimaryButtonClick += async (_, e) =>
            {
                var d = e.GetDeferral();
                var picked = selectedSids.ToList();
                var shouldExitForElevation = false;
                try
                {
                    if (initialExemptSids.SetEquals(picked))
                    {
                        ctrl.RaiseToast(isEn ? "No UWP loopback changes to apply." : "UWP 回环豁免无变动。", false);
                        return;
                    }

                    if (!AdminService.IsAdministrator())
                    {
                        ctrl.Store.SetPendingUwpSids(picked);
                        if (await ctrl.RelaunchElevatedAndShutdownAsync(forTun: false))
                        {
                            shouldExitForElevation = true;
                        }
                        else
                        {
                            ctrl.Store.SetPendingUwpSids(null);
                            ctrl.RaiseToast(isEn ? "Administrator authorization was canceled." : "已取消管理员授权，未应用更改。", true);
                            e.Cancel = true;
                        }
                    }
                    else
                    {
                        await ctrl.Uwp.ApplyExemptionsAsync(picked);
                        ctrl.RaiseToast(isEn ? "UWP loopback updated." : "UWP 回环豁免已更新。", false);
                    }
                }
                catch (Exception ex)
                {
                    ctrl.RaiseToast(ex.Message, true);
                    e.Cancel = true;
                }
                finally { d.Complete(); }
                if (shouldExitForElevation)
                    App.CurrentApp.ExitAfterControllerShutdown();
            };

            await ShowDialogSerializedAsync(dlg);
        });

    private sealed partial class UwpCheckRowControl : CheckBox
    {
        private string _sid = "";
        private bool _suppress;

        public UwpCheckRowControl(Action<string, bool> onToggled)
        {
            HorizontalAlignment = HorizontalAlignment.Stretch;
            Checked += (_, _) => { if (!_suppress && !string.IsNullOrEmpty(_sid)) onToggled(_sid, true); };
            Unchecked += (_, _) => { if (!_suppress && !string.IsNullOrEmpty(_sid)) onToggled(_sid, false); };
        }

        public void Bind(UwpAppItem item, bool isChecked)
        {
            _suppress = true;
            _sid = item.Sid;
            Content = item.Name;
            IsChecked = isChecked;
            _suppress = false;
        }
    }
}
