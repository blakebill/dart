using System.Diagnostics;
using System.Text.Json;
using Dart.App.Helpers;
using Dart.Core.Localization;
using Dart.Core.Models;
using Dart.Core.Runtime;
using Dart.Core.Serialization;
using Dart.Core.Storage;
using Dart.Core.SystemIntegration;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Dart.App.Dialogs;

public static partial class AppDialogs
{
    // 4. Core Management Dialog
    public static async Task ShowCoreManageDialogAsync(XamlRoot? xamlRoot, DartController ctrl)
    {
        var resolvedRoot = ResolveXamlRoot(xamlRoot);
        if (resolvedRoot == null || _dialogActive) return;
        _dialogActive = true;
        try
        {
            await ShowCoreManageDialogCoreAsync(resolvedRoot, ctrl);
        }
        finally
        {
            _dialogActive = false;
        }
    }

    private static async Task ShowCoreManageDialogCoreAsync(XamlRoot xamlRoot, DartController ctrl)
    {
        var settings = ctrl.Store.GetSettings();
        var isEn = settings.Language == "en";
        var status = await ctrl.GetRuntimeStatusAsync();

        var srcCombo = new ComboBox { Header = isEn ? "Download Source" : "下载来源", HorizontalAlignment = HorizontalAlignment.Stretch };
        srcCombo.Items.Add(new ComboBoxItem { Content = isEn ? "Dart Custom Core (blakebill/mihomo)" : "定制内核 (blakebill/mihomo)", Tag = "custom" });
        srcCombo.Items.Add(new ComboBoxItem { Content = isEn ? "Official Mihomo (MetaCubeX/mihomo)" : "官方内核 (MetaCubeX/mihomo)", Tag = "official" });
        srcCombo.SelectedIndex = settings.CoreSource == "official" ? 1 : 0;

        var verStr = status.CoreVersion ?? await ctrl.Core.GetCoreVersionAsync();
        var pathText = new TextBlock
        {
            Text = $"{(verStr != null ? "v" + verStr : (isEn ? "Not installed" : "未安装"))}\n{status.CoreBinaryPath ?? ctrl.Core.MihomoDirectory}",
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
                Directory.CreateDirectory(ctrl.Core.MihomoDirectory);
                Process.Start(new ProcessStartInfo(ctrl.Core.MihomoDirectory) { UseShellExecute = true });
            }
            catch { }
        };

        var smartRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        smartRow.Children.Add(new TextBlock { Text = "Kernel Smart:", Foreground = UiKit.PrimaryTextBrush(), VerticalAlignment = VerticalAlignment.Center });
        smartRow.Children.Add(UiKit.MakeBadge(
            status.KernelSmart ? (isEn ? "Supported" : "支持") : (isEn ? "App-managed" : "客户端接管"),
            status.KernelSmart ? "pass" : "neutral"));

        var progress = new ProgressBar { Minimum = 0, Maximum = 100, Visibility = Visibility.Collapsed };
        var msg = new TextBlock { FontSize = 12, Foreground = UiKit.SubtleTextBrush(), TextWrapping = TextWrapping.Wrap };

        var stack = new StackPanel { Spacing = 12, MinWidth = 440 };
        stack.Children.Add(srcCombo);
        stack.Children.Add(pathText);
        stack.Children.Add(openDirBtn);
        stack.Children.Add(smartRow);
        stack.Children.Add(progress);
        stack.Children.Add(msg);

        var finalRoot = ResolveXamlRoot(xamlRoot);
        if (finalRoot == null) return;
        var dlg = UiKit.CreateDialog(finalRoot, isEn ? "Manage Mihomo Core" : "管理 Mihomo 内核");
        dlg.Content = stack;
        dlg.PrimaryButtonText = isEn ? "Download / Update Core" : "下载 / 更新内核";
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
        dlg.PrimaryButtonClick += async (_, e) =>
        {
            e.Cancel = true;
            if (downloadingCore || closed) return;
            downloadingCore = true;
            dlg.IsPrimaryButtonEnabled = false;
            dlg.IsSecondaryButtonEnabled = false;
            var src = (srcCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "custom";
            ctrl.Store.UpdateSettings(s => s.CoreSource = src);
            progress.Visibility = Visibility.Visible;
            progress.Value = 0;
            msg.Text = isEn ? "Downloading and verifying SHA-256..." : "正在下载并校验 SHA-256...";
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            activeOp = tcs.Task;
            try
            {
                var ver = await ctrl.UpdateCoreSafelyAsync(
                    src,
                    new Progress<double>(p => { if (!closed) progress.Value = p * 100; }),
                    cts.Token);
                if (!closed)
                {
                    msg.Text = isEn ? $"Updated Mihomo to v{ver}." : $"已更新至 Mihomo v{ver}。";
                    pathText.Text = $"v{ver}\n{ctrl.Core.ResolveBinaryPath(bypassCache: true) ?? ctrl.Core.MihomoDirectory}";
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
                    dlg.IsPrimaryButtonEnabled = true;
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
    }

    // 5. Smart Regions Dialog
    public static async Task ShowSmartRegionsDialogAsync(XamlRoot? xamlRoot, DartController ctrl)
    {
        var resolvedRoot = ResolveXamlRoot(xamlRoot);
        if (resolvedRoot == null || _dialogActive) return;
        _dialogActive = true;
        try
        {
            await ShowSmartRegionsDialogCoreAsync(resolvedRoot, ctrl);
        }
        finally
        {
            _dialogActive = false;
        }
    }

    private static async Task ShowSmartRegionsDialogCoreAsync(XamlRoot xamlRoot, DartController ctrl)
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

        var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        bar.Children.Add(btnAll);
        bar.Children.Add(btnClear);

        var root = new StackPanel { Spacing = 12, MinWidth = 400 };
        root.Children.Add(bar);
        root.Children.Add(new ScrollViewer
        {
            Content = listPanel,
            MaxHeight = 360,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        });

        var finalRoot = ResolveXamlRoot(xamlRoot);
        if (finalRoot == null) return;
        var dlg = UiKit.CreateDialog(finalRoot, isEn ? "Smart Candidate Regions" : "Smart 候选地区范围");
        dlg.Content = root;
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
            catch (Exception ex)
            {
                e.Cancel = true;
                ctrl.RaiseToast(ex.Message, true);
            }
            finally
            {
                d.Complete();
            }
        };

        await ShowDialogSerializedAsync(dlg);
    }

    // 6. GeoData Dialog
    public static async Task ShowGeoDataDialogAsync(XamlRoot? xamlRoot, DartController ctrl)
    {
        var resolvedRoot = ResolveXamlRoot(xamlRoot);
        if (resolvedRoot == null || _dialogActive) return;
        _dialogActive = true;
        try
        {
            await ShowGeoDataDialogCoreAsync(resolvedRoot, ctrl);
        }
        finally
        {
            _dialogActive = false;
        }
    }

    private static async Task ShowGeoDataDialogCoreAsync(XamlRoot xamlRoot, DartController ctrl)
    {
        var isEn = ctrl.Store.GetSettings().Language == "en";
        var listPanel = new StackPanel { Spacing = 8 };
        var progress = new ProgressBar { Minimum = 0, Maximum = 100, Visibility = Visibility.Collapsed };
        var statusText = new TextBlock { FontSize = 12, Foreground = UiKit.SubtleTextBrush(), TextWrapping = TextWrapping.Wrap };

        void RenderInventory(List<GeoDataFileInfo> items)
        {
            listPanel.Children.Clear();
            foreach (var item in items)
            {
                var row = new Grid();
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var meta = item.Size > 0 ? I18n.FormatBytes(item.Size) : "-";
                var txt = new TextBlock { Text = $"{item.Name}  ({meta})", Foreground = UiKit.PrimaryTextBrush(), VerticalAlignment = VerticalAlignment.Center };
                var badge = UiKit.MakeBadge(item.Status, item.Status is "updated" or "bundled" ? "pass" : "fail");
                Grid.SetColumn(badge, 1);
                row.Children.Add(txt);
                row.Children.Add(badge);
                listPanel.Children.Add(UiKit.MakePanel(row, new Thickness(12, 8, 12, 8), 8));
            }
        }

        var geoCts = new CancellationTokenSource();
        var geoClosed = false;
        Task? activeGeoOp = null;

        async Task RefreshInventoryAsync()
        {
            try
            {
                var items = await Task.Run(() => ctrl.Core.GetGeoDataInventory());
                if (!geoClosed)
                    RenderInventory(items);
            }
            catch { }
        }

        var root = new StackPanel { Spacing = 12, MinWidth = 420 };
        root.Children.Add(listPanel);
        root.Children.Add(progress);
        root.Children.Add(statusText);

        var dlg = UiKit.CreateDialog(xamlRoot, "GeoData");
        dlg.Content = root;
        dlg.PrimaryButtonText = isEn ? "Update GeoData" : "更新 GeoData";
        dlg.CloseButtonText = isEn ? "Close" : "关闭";
        dlg.DefaultButton = ContentDialogButton.Primary;
        dlg.Closed += (_, _) =>
        {
            geoClosed = true;
            try { geoCts.Cancel(); } catch { }
        };
        _ = RefreshInventoryAsync();

        var updatingGeo = false;
        dlg.PrimaryButtonClick += async (_, e) =>
        {
            e.Cancel = true;
            if (updatingGeo || geoClosed) return;
            updatingGeo = true;
            dlg.IsPrimaryButtonEnabled = false;
            progress.Visibility = Visibility.Visible;
            progress.Value = 0;
            statusText.Text = isEn ? "Downloading GeoIP / Geosite / MMDB..." : "正在下载并校验 GeoData...";
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            activeGeoOp = tcs.Task;
            try
            {
                await ctrl.UpdateGeoDataSafelyAsync(new Progress<double>(p => { if (!geoClosed) progress.Value = p * 100; }), geoCts.Token);
                await RefreshInventoryAsync();
                if (!geoClosed) statusText.Text = isEn ? "GeoData updated successfully." : "GeoData 更新完成。";
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (!geoClosed) statusText.Text = ex.Message;
            }
            finally
            {
                updatingGeo = false;
                tcs.TrySetResult();
                if (!geoClosed)
                {
                    progress.Visibility = Visibility.Collapsed;
                    dlg.IsPrimaryButtonEnabled = true;
                }
            }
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
    }

    // 7. UWP Loopback Dialog (Instant Dialog Pop + Virtualized ItemsRepeater + Native FirewallAPI)
    public static async Task ShowUwpLoopbackDialogAsync(XamlRoot? xamlRoot, DartController ctrl)
    {
        var resolvedRoot = ResolveXamlRoot(xamlRoot);
        if (resolvedRoot == null || _dialogActive) return;
        _dialogActive = true;
        try
        {
            await ShowUwpLoopbackDialogCoreAsync(resolvedRoot, ctrl);
        }
        finally
        {
            _dialogActive = false;
        }
    }

    private static async Task ShowUwpLoopbackDialogCoreAsync(XamlRoot xamlRoot, DartController ctrl)
    {
        var isEn = ctrl.Store.GetSettings().Language == "en";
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

        var rowFactory = new UwpCheckRowFactory((sid, isChecked) =>
        {
            if (isChecked) selectedSids.Add(sid);
            else selectedSids.Remove(sid);
        });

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

        void RenderFiltered()
        {
            var q = searchBox.Text.Trim();
            var incSys = showSysCheck.IsChecked == true;
            filteredApps = allApps
                .Where(a => (incSys || !a.IsSystem) &&
                            (string.IsNullOrEmpty(q) || a.Name.Contains(q, StringComparison.OrdinalIgnoreCase)))
                .ToList();

            repeater.ItemsSource = filteredApps;
            emptyText.Visibility = loadingRing.Visibility == Visibility.Collapsed && filteredApps.Count == 0
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        searchBox.TextChanged += (_, _) => RenderFiltered();
        searchBox.QuerySubmitted += (_, _) => RenderFiltered();
        showSysCheck.Checked += (_, _) => RenderFiltered();
        showSysCheck.Unchecked += (_, _) => RenderFiltered();

        var listHost = new Grid { Height = 340 };
        listHost.Children.Add(new ScrollViewer
        {
            Content = repeater,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        });
        listHost.Children.Add(loadingRing);
        listHost.Children.Add(emptyText);

        var root = new StackPanel { Spacing = 10, MinWidth = 460 };
        root.Children.Add(searchBox);
        root.Children.Add(showSysCheck);
        if (!AdminService.IsAdministrator())
        {
            root.Children.Add(new TextBlock
            {
                Text = isEn
                    ? "Modifying exemptions requires Administrator UAC approval and a brief restart."
                    : "修改回环豁免需要管理员授权（UAC）并短暂重启应用。",
                FontSize = 11.5,
                Foreground = UiKit.SubtleTextBrush(),
                TextWrapping = TextWrapping.Wrap
            });
        }
        root.Children.Add(listHost);

        var dlg = UiKit.CreateDialog(xamlRoot, isEn ? "UWP Loopback Exemptions" : "UWP 回环豁免");
        dlg.Content = root;
        dlg.PrimaryButtonText = isEn ? "Apply" : "应用";
        dlg.CloseButtonText = isEn ? "Close" : "关闭";
        dlg.IsPrimaryButtonEnabled = false;
        dlg.DefaultButton = ContentDialogButton.Primary;
        var uwpClosed = false;
        dlg.Closed += (_, _) =>
        {
            uwpClosed = true;
            loadingRing.IsActive = false;
        };

        var dq = dlg.DispatcherQueue;
        // Load asynchronously on thread pool while dialog opens immediately with zero UI lag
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
            finally
            {
                d.Complete();
            }
            if (shouldExitForElevation)
                App.CurrentApp.ExitAfterControllerShutdown();
        };

        await ShowDialogSerializedAsync(dlg);
    }

    private sealed partial class UwpCheckRowFactory(Action<string, bool> onToggled) : IElementFactory
    {
        private readonly Stack<UwpCheckRowControl> _pool = new();

        public UIElement GetElement(ElementFactoryGetArgs args) =>
            _pool.Count > 0 ? _pool.Pop() : new UwpCheckRowControl(onToggled);

        public void RecycleElement(ElementFactoryRecycleArgs args)
        {
            if (args.Element is UwpCheckRowControl r)
                _pool.Push(r);
        }
    }

    private sealed partial class UwpCheckRowControl : UserControl
    {
        private readonly CheckBox _cb = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
        private string _sid = "";
        private bool _suppress;

        public UwpCheckRowControl(Action<string, bool> onToggled)
        {
            _cb.Checked += (_, _) => { if (!_suppress && !string.IsNullOrEmpty(_sid)) onToggled(_sid, true); };
            _cb.Unchecked += (_, _) => { if (!_suppress && !string.IsNullOrEmpty(_sid)) onToggled(_sid, false); };
            Content = _cb;
        }

        public void Bind(UwpAppItem item, bool isChecked)
        {
            _suppress = true;
            _sid = item.Sid;
            _cb.Content = item.Name;
            _cb.IsChecked = isChecked;
            _suppress = false;
        }
    }
}
