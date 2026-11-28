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
    private static bool _dialogActive;
    private static ContentDialog? _currentDialog;

    private static XamlRoot? ResolveXamlRoot(XamlRoot? candidate) =>
        candidate ?? App.CurrentApp.MainShell?.Content?.XamlRoot;

    public static void DismissActiveDialog()
    {
        var dlg = _currentDialog;
        if (dlg != null)
        {
            try { dlg.Hide(); } catch { }
        }
    }

    private static async Task<ContentDialogResult> ShowDialogSerializedAsync(ContentDialog dlg)
    {
        _currentDialog = dlg;
        try
        {
            return await dlg.ShowAsync();
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            return ContentDialogResult.None;
        }
        finally
        {
            if (ReferenceEquals(_currentDialog, dlg))
                _currentDialog = null;
        }
    }

    public static async Task<ContentDialogResult> ShowCustomDialogAsync(XamlRoot? xamlRoot, Func<XamlRoot, ContentDialog> factory)
    {
        var root = ResolveXamlRoot(xamlRoot);
        if (root == null || _dialogActive) return ContentDialogResult.None;
        _dialogActive = true;
        try
        {
            var dlg = factory(root);
            return await ShowDialogSerializedAsync(dlg);
        }
        finally
        {
            _dialogActive = false;
        }
    }

    public static async Task<bool> ConfirmTunElevationAsync(XamlRoot? xamlRoot, string lang)
    {
        var root = ResolveXamlRoot(xamlRoot);
        if (root == null || _dialogActive) return false;
        _dialogActive = true;
        try
        {
            var isEn = lang == "en";
            var dlg = UiKit.CreateDialog(root, isEn ? "TUN mode requires administrator rights" : "TUN 模式需要管理员权限");
            dlg.Content = isEn
                ? "Restart Dart Network Control as administrator to enable TUN mode?"
                : "是否以管理员身份重新启动 Dart Network Control 并启用 TUN 模式？";
            dlg.PrimaryButtonText = isEn ? "Restart as administrator" : "以管理员身份重启";
            dlg.CloseButtonText = isEn ? "Cancel" : "取消";
            dlg.DefaultButton = ContentDialogButton.Primary;
            return await ShowDialogSerializedAsync(dlg) == ContentDialogResult.Primary;
        }
        finally
        {
            _dialogActive = false;
        }
    }

    // 1. Local Rule & App Routing Dialog
    public static async Task ShowLocalRuleDialogAsync(XamlRoot? xamlRoot, DartController ctrl, LocalRuleRecord? existing = null)
    {
        var resolvedRoot = ResolveXamlRoot(xamlRoot);
        if (resolvedRoot == null || _dialogActive) return;
        _dialogActive = true;
        try
        {
            await ShowLocalRuleDialogCoreAsync(resolvedRoot, ctrl, existing);
        }
        finally
        {
            _dialogActive = false;
        }
    }

    private static async Task ShowLocalRuleDialogCoreAsync(XamlRoot xamlRoot, DartController ctrl, LocalRuleRecord? existing = null)
    {
        var lang = ctrl.Store.GetSettings().Language;
        var isEn = lang == "en";

        var nameBox = new TextBox
        {
            Header = isEn ? "Rule Name" : "规则名称",
            Text = existing?.Name ?? "",
            PlaceholderText = isEn ? "e.g. Direct Games / Proxy Apps" : "例如：游戏直连 / 指定应用代理"
        };

        var modeRadios = new RadioButtons
        {
            Header = isEn ? "Editor Mode" : "编辑模式",
            MaxColumns = 2
        };
        modeRadios.Items.Add(new RadioButton { Content = isEn ? "Structured Rule" : "结构化向导", Tag = "structured" });
        modeRadios.Items.Add(new RadioButton { Content = isEn ? "Raw Mihomo Rules" : "原生规则文本", Tag = "text" });
        modeRadios.SelectedIndex = existing?.Mode == "text" ? 1 : 0;

        var typeCombo = new ComboBox { Header = isEn ? "Match Type" : "匹配类型", HorizontalAlignment = HorizontalAlignment.Stretch };
        var matchTypes = new (string Key, string Label)[]
        {
            ("domain_suffix", "DOMAIN-SUFFIX"),
            ("domain", "DOMAIN"),
            ("domain_keyword", "DOMAIN-KEYWORD"),
            ("ip_cidr", "IP-CIDR"),
            ("ip_asn", "IP-ASN"),
            ("process_name", "PROCESS-NAME")
        };
        foreach (var (k, lbl) in matchTypes)
            typeCombo.Items.Add(new ComboBoxItem { Content = lbl, Tag = k });
        typeCombo.SelectedIndex = Math.Max(0, Array.FindIndex(matchTypes, m => m.Key == (existing?.MatchType ?? "domain_suffix")));

        var targetCombo = new ComboBox { Header = isEn ? "Target" : "目标策略", HorizontalAlignment = HorizontalAlignment.Stretch };
        targetCombo.Items.Add(new ComboBoxItem { Content = isEn ? "Proxy" : "代理 (Proxy)", Tag = "proxy" });
        targetCombo.Items.Add(new ComboBoxItem { Content = isEn ? "Direct (DIRECT)" : "直连 (DIRECT)", Tag = "direct" });
        targetCombo.Items.Add(new ComboBoxItem { Content = isEn ? "Reject (REJECT)" : "拒绝 (REJECT)", Tag = "reject" });
        targetCombo.SelectedIndex = (existing?.Target ?? "proxy") switch { "direct" => 1, "reject" => 2, _ => 0 };

        var procCombo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = isEn ? "Select running app..." : "选择正在运行的程序..." };
        AutomationProperties.SetName(procCombo, isEn ? "Running application" : "正在运行的应用程序");

        var procReloadLabel = isEn ? "Refresh running processes" : "刷新运行中程序列表";
        var procReloadBtn = new Button { Content = UiKit.FluentIcon("\uE72C", 13), Margin = new Thickness(8, 0, 8, 0) };
        AutomationProperties.SetName(procReloadBtn, procReloadLabel);
        ToolTipService.SetToolTip(procReloadBtn, procReloadLabel);

        var procAddBtn = new Button { Content = isEn ? "Add" : "添加" };
        var valuesBox = new TextBox
        {
            Header = isEn ? "Entries (one per line)" : "匹配内容（每行一条）",
            AcceptsReturn = true,
            Height = 160,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = UiKit.MonoFontFamily,
            Text = existing != null ? string.Join('\n', existing.Values) : ""
        };

        var procLoadSeq = 0;
        async Task LoadProcsAsync(bool force)
        {
            var seq = ++procLoadSeq;
            procReloadBtn.IsEnabled = false;
            try
            {
                var apps = await Task.Run(() => ctrl.Processes.ListRunningApps(force));
                if (seq != procLoadSeq) return;
                procCombo.Items.Clear();
                foreach (var app in apps)
                    procCombo.Items.Add(new ComboBoxItem { Content = $"{app.Name} · {app.Executable}", Tag = app.Executable });
                if (procCombo.Items.Count > 0) procCombo.SelectedIndex = 0;
            }
            catch { }
            finally
            {
                if (seq == procLoadSeq)
                    procReloadBtn.IsEnabled = true;
            }
        }
        procReloadBtn.Click += (_, _) => _ = LoadProcsAsync(true);
        procAddBtn.Click += (_, _) =>
        {
            if (procCombo.SelectedItem is ComboBoxItem { Tag: string exe })
            {
                valuesBox.Text = string.IsNullOrWhiteSpace(valuesBox.Text) ? exe : $"{valuesBox.Text.TrimEnd()}\n{exe}";
            }
        };

        var procRow = new Grid { Margin = new Thickness(0, 4, 0, 4) };
        procRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        procRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        procRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(procCombo, 0);
        Grid.SetColumn(procReloadBtn, 1);
        Grid.SetColumn(procAddBtn, 2);
        procRow.Children.Add(procCombo);
        procRow.Children.Add(procReloadBtn);
        procRow.Children.Add(procAddBtn);

        var structuredPanel = new StackPanel { Spacing = 12 };
        structuredPanel.Children.Add(typeCombo);
        structuredPanel.Children.Add(targetCombo);
        structuredPanel.Children.Add(procRow);
        structuredPanel.Children.Add(valuesBox);

        var textRulesBox = new TextBox
        {
            Header = isEn ? "Mihomo Rules (e.g. DOMAIN-SUFFIX,openai.com,PROXY)" : "Mihomo 规则行（如 DOMAIN-SUFFIX,openai.com,PROXY）",
            AcceptsReturn = true,
            Height = 232,
            FontFamily = UiKit.MonoFontFamily,
            Text = existing != null ? string.Join('\n', existing.Rules) : ""
        };

        void SyncPaneVisibility()
        {
            var isText = (modeRadios.SelectedItem as RadioButton)?.Tag as string == "text";
            structuredPanel.Visibility = isText ? Visibility.Collapsed : Visibility.Visible;
            textRulesBox.Visibility = isText ? Visibility.Visible : Visibility.Collapsed;
            var isProc = !isText && (typeCombo.SelectedItem as ComboBoxItem)?.Tag as string == "process_name";
            procRow.Visibility = isProc ? Visibility.Visible : Visibility.Collapsed;
            if (isProc && procCombo.Items.Count == 0) _ = LoadProcsAsync(false);
        }
        modeRadios.SelectionChanged += (_, _) => SyncPaneVisibility();
        typeCombo.SelectionChanged += (_, _) => SyncPaneVisibility();
        SyncPaneVisibility();

        var errBar = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = false, IsOpen = false, Visibility = Visibility.Collapsed };
        var root = new StackPanel { Spacing = 12, MinWidth = 460 };
        root.Children.Add(nameBox);
        root.Children.Add(modeRadios);
        root.Children.Add(structuredPanel);
        root.Children.Add(textRulesBox);
        root.Children.Add(errBar);

        var dlg = UiKit.CreateDialog(xamlRoot, existing == null
            ? (isEn ? "Add Local Rule" : "添加本地规则")
            : (isEn ? "Edit Local Rule" : "编辑本地规则"));
        dlg.Content = new ScrollViewer
        {
            Content = root,
            MaxHeight = 520,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        dlg.PrimaryButtonText = isEn ? "Save" : "保存";
        dlg.CloseButtonText = isEn ? "Close" : "关闭";
        dlg.DefaultButton = ContentDialogButton.Primary;

        dlg.PrimaryButtonClick += async (_, e) =>
        {
            var deferral = e.GetDeferral();
            try
            {
                var mode = (modeRadios.SelectedItem as RadioButton)?.Tag as string ?? "structured";
                var rec = new LocalRuleRecord
                {
                    Id = existing?.Id ?? Guid.NewGuid().ToString(),
                    Name = nameBox.Text,
                    Mode = mode,
                    MatchType = (typeCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "domain_suffix",
                    Target = (targetCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "proxy",
                    Values = valuesBox.Text
                        .Split(['\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .ToList(),
                    Rules = textRulesBox.Text
                        .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                        .ToList(),
                    Enabled = existing?.Enabled ?? true
                };
                ctrl.Store.SaveLocalRule(rec);
                await ctrl.RestartCoreIfRunningAsync();
                ctrl.RaiseStateChanged();
            }
            catch (Exception ex)
            {
                e.Cancel = true;
                errBar.IsOpen = false;
                errBar.Message = ex.Message;
                errBar.Visibility = Visibility.Visible;
                errBar.IsOpen = true;
            }
            finally
            {
                deferral.Complete();
            }
        };

        await ShowDialogSerializedAsync(dlg);
    }

    // 2. Remote Rule-Set Edit Dialog
    public static async Task ShowRemoteRuleDialogAsync(XamlRoot? xamlRoot, DartController ctrl, CustomRuleSetMetadata meta)
    {
        var resolvedRoot = ResolveXamlRoot(xamlRoot);
        if (resolvedRoot == null || _dialogActive) return;
        _dialogActive = true;
        try
        {
            await ShowRemoteRuleDialogCoreAsync(resolvedRoot, ctrl, meta);
        }
        finally
        {
            _dialogActive = false;
        }
    }

    private static async Task ShowRemoteRuleDialogCoreAsync(XamlRoot xamlRoot, DartController ctrl, CustomRuleSetMetadata meta)
    {
        var isEn = ctrl.Store.GetSettings().Language == "en";
        var full = ctrl.Store.GetCustomRuleSet(meta.Id);
        if (full == null) return;

        var nameBox = new TextBox { Header = isEn ? "Name" : "名称", Text = full.Name };
        var urlBox = new TextBox { Header = "URL", Text = full.Url };
        var targetCombo = new ComboBox { Header = isEn ? "Target" : "目标策略", HorizontalAlignment = HorizontalAlignment.Stretch };
        targetCombo.Items.Add(new ComboBoxItem { Content = isEn ? "Proxy" : "代理", Tag = "proxy" });
        targetCombo.Items.Add(new ComboBoxItem { Content = isEn ? "Direct" : "直连", Tag = "direct" });
        targetCombo.Items.Add(new ComboBoxItem { Content = isEn ? "Reject" : "拒绝", Tag = "reject" });
        targetCombo.SelectedIndex = full.Target switch { "direct" => 1, "reject" => 2, _ => 0 };

        var autoCombo = new ComboBox { Header = isEn ? "Auto-update" : "自动更新间隔", HorizontalAlignment = HorizontalAlignment.Stretch };
        int[] mins = [0, 60, 360, 720, 1440, 4320, 10080];
        string[] labels = isEn
            ? ["Off", "1 h", "6 h", "12 h", "24 h", "3 d", "7 d"]
            : ["关闭", "1 小时", "6 小时", "12 小时", "24 小时", "3 天", "7 天"];
        for (var i = 0; i < mins.Length; i++)
            autoCombo.Items.Add(new ComboBoxItem { Content = labels[i], Tag = mins[i] });
        autoCombo.SelectedIndex = Math.Max(0, Array.IndexOf(mins, full.AutoUpdateMinutes));

        var enabledCheck = new CheckBox { Content = isEn ? "Enabled" : "启用规则集", IsChecked = full.Enabled };

        var stack = new StackPanel { Spacing = 12, MinWidth = 420 };
        stack.Children.Add(nameBox);
        stack.Children.Add(urlBox);
        stack.Children.Add(targetCombo);
        stack.Children.Add(autoCombo);
        stack.Children.Add(enabledCheck);

        var dlg = UiKit.CreateDialog(xamlRoot, isEn ? "Edit Remote Rule-Set" : "编辑远程规则集");
        dlg.Content = stack;
        dlg.PrimaryButtonText = isEn ? "Save" : "保存";
        dlg.SecondaryButtonText = isEn ? "Refresh Now" : "立即刷新";
        dlg.CloseButtonText = isEn ? "Close" : "关闭";
        dlg.DefaultButton = ContentDialogButton.Primary;

        dlg.PrimaryButtonClick += async (_, e) =>
        {
            var d = e.GetDeferral();
            try
            {
                full.Name = nameBox.Text.Trim();
                full.Url = urlBox.Text.Trim();
                full.Target = (targetCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "proxy";
                full.AutoUpdateMinutes = (autoCombo.SelectedItem as ComboBoxItem)?.Tag is int m ? m : 0;
                full.Enabled = enabledCheck.IsChecked == true;
                ctrl.Store.SaveCustomRuleSet(full);
                await ctrl.RestartCoreIfRunningAsync();
                ctrl.RaiseStateChanged();
            }
            catch (Exception ex) { ctrl.RaiseToast(ex.Message, true); e.Cancel = true; }
            finally { d.Complete(); }
        };

        dlg.SecondaryButtonClick += async (_, e) =>
        {
            var d = e.GetDeferral();
            try { await ctrl.RefreshRemoteRuleSetAsync(full.Id); }
            catch (Exception ex) { ctrl.RaiseToast(ex.Message, true); e.Cancel = true; }
            finally { d.Complete(); }
        };

        await ShowDialogSerializedAsync(dlg);
    }

    // 3. Raw Profile Editor Dialog
    public static async Task ShowRawProfileEditorDialogAsync(XamlRoot? xamlRoot, DartController ctrl, string profileId)
    {
        var resolvedRoot = ResolveXamlRoot(xamlRoot);
        if (resolvedRoot == null || _dialogActive) return;
        _dialogActive = true;
        try
        {
            await ShowRawProfileEditorDialogCoreAsync(resolvedRoot, ctrl, profileId);
        }
        finally
        {
            _dialogActive = false;
        }
    }

    private static async Task ShowRawProfileEditorDialogCoreAsync(XamlRoot xamlRoot, DartController ctrl, string profileId)
    {
        var isEn = ctrl.Store.GetSettings().Language == "en";
        var sub = ctrl.Store.GetSubscription(profileId, includeRaw: true);
        if (sub == null) return;

        var editor = new TextBox
        {
            Header = isEn ? "Profile Content" : "配置原文",
            AcceptsReturn = true,
            Height = 380,
            TextWrapping = TextWrapping.NoWrap,
            FontFamily = UiKit.MonoFontFamily,
            FontSize = 12,
            Text = sub.Raw ?? ""
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(editor, ScrollBarVisibility.Auto);
        ScrollViewer.SetVerticalScrollBarVisibility(editor, ScrollBarVisibility.Auto);

        var hint = new TextBlock
        {
            Text = isEn
                ? "Applied immediately upon saving; overwritten on the next remote subscription update."
                : "保存后立即应用；下次更新远程订阅时将被覆盖。",
            FontSize = 12,
            Foreground = UiKit.SubtleTextBrush(),
            TextWrapping = TextWrapping.Wrap
        };
        var err = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = false, IsOpen = false, Visibility = Visibility.Collapsed };

        var editorWidth = Math.Clamp(xamlRoot.Size.Width - 120, 440, 620);
        var stack = new StackPanel { Spacing = 10, Width = editorWidth };
        stack.Children.Add(hint);
        stack.Children.Add(editor);
        stack.Children.Add(err);

        var dlg = UiKit.CreateDialog(xamlRoot, isEn ? $"Edit Content · {sub.Name}" : $"编辑配置内容 · {sub.Name}");
        dlg.Resources["ContentDialogMaxWidth"] = 700.0;
        dlg.Content = stack;
        dlg.PrimaryButtonText = isEn ? "Save" : "保存";
        dlg.CloseButtonText = isEn ? "Close" : "关闭";
        dlg.DefaultButton = ContentDialogButton.Primary;

        dlg.PrimaryButtonClick += async (_, e) =>
        {
            var d = e.GetDeferral();
            try
            {
                var updated = await ctrl.SaveRawSubscriptionContentAsync(profileId, editor.Text);
                ctrl.RaiseToast(isEn ? $"Saved ({updated.NodeCount} nodes)" : $"已保存，解析出 {updated.NodeCount} 个节点", false);
            }
            catch (Exception ex)
            {
                e.Cancel = true;
                err.IsOpen = false;
                err.Message = ex.Message;
                err.Visibility = Visibility.Visible;
                err.IsOpen = true;
            }
            finally { d.Complete(); }
        };

        await ShowDialogSerializedAsync(dlg);
    }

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

    // 8. Route Inspector Dialog
    public static async Task ShowRouteInspectorDialogAsync(XamlRoot? xamlRoot, DartController ctrl)
    {
        var resolvedRoot = ResolveXamlRoot(xamlRoot);
        if (resolvedRoot == null || _dialogActive) return;
        _dialogActive = true;
        try
        {
            await ShowRouteInspectorDialogCoreAsync(resolvedRoot, ctrl);
        }
        finally
        {
            _dialogActive = false;
        }
    }

    private static async Task ShowRouteInspectorDialogCoreAsync(XamlRoot xamlRoot, DartController ctrl)
    {
        var isEn = ctrl.Store.GetSettings().Language == "en";
        var input = new TextBox
        {
            Text = "www.google.com",
            PlaceholderText = isEn ? "Domain or IP address" : "输入域名或 IP 地址",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetName(input, isEn ? "Target host or IP" : "目标域名或 IP");
        var runBtn = new Button { Content = isEn ? "Inspect" : "检查", MinWidth = 100, CornerRadius = new CornerRadius(6), Style = UiKit.TryGetStyle("AccentButtonStyle") };
        var outputPanel = new StackPanel { Spacing = 8, Padding = new Thickness(0, 0, 14, 0) };
        var resultScroll = new ScrollViewer
        {
            Content = outputPanel,
            MaxHeight = 360,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Visibility = Visibility.Collapsed
        };

        var routeCts = new CancellationTokenSource();
        var routeClosed = false;

        async Task RunAsync()
        {
            runBtn.IsEnabled = false;
            outputPanel.Children.Clear();
            resultScroll.Visibility = Visibility.Visible;
            try
            {
                var r = await ctrl.Toolbox.InspectRouteAsync(input.Text, routeCts.Token);
                if (routeClosed) return;
                AddKvRow(outputPanel, isEn ? "Host" : "目标主机", r.Host);
                AddKvRow(outputPanel, isEn ? "Resolved IPs" : "解析地址", r.Addresses.Count > 0 ? string.Join(", ", r.Addresses) : (r.DnsError ?? "-"));
                AddKvRow(outputPanel, isEn ? "Config Source" : "配置来源", r.Source == "live" ? (isEn ? "Live runtime" : "当前运行配置") : (isEn ? "Generated preview" : "静态生成配置"));
                AddKvRow(outputPanel, isEn ? "Matched Rule" : "命中规则", $"{r.MatchedType} {(string.IsNullOrEmpty(r.MatchedPayload) ? "" : "· " + r.MatchedPayload)}");
                AddKvRow(outputPanel, isEn ? "Policy Chain" : "策略链路", string.Join(" → ", r.Chain));
                AddKvRow(outputPanel, isEn ? "Final Outbound" : "最终出站", r.FinalOutbound);
                AddKvRow(outputPanel, isEn ? "DNS Path" : "DNS 路径", r.DnsSkipped ? (isEn ? "Skipped (IP literal)" : "无需解析") : $"{r.DnsResolver} ({r.DnsDetour})");
                AddKvRow(outputPanel, isEn ? "Confidence" : "准确度", r.Confidence);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (!routeClosed)
                    outputPanel.Children.Add(new TextBlock { Text = ex.Message, Foreground = UiKit.BrushOf(UiKit.AccessibleDangerColor()), TextWrapping = TextWrapping.Wrap });
            }
            finally { if (!routeClosed) runBtn.IsEnabled = true; }
        }
        runBtn.Click += async (_, _) => await RunAsync();

        var cmdRow = new Grid { ColumnSpacing = 8 };
        cmdRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        cmdRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(input, 0);
        Grid.SetColumn(runBtn, 1);
        cmdRow.Children.Add(input);
        cmdRow.Children.Add(runBtn);

        var contentWidth = Math.Clamp(xamlRoot.Size.Width - 120, 440, 560);
        var root = new StackPanel { Spacing = 12, Width = contentWidth };
        root.Children.Add(cmdRow);
        root.Children.Add(resultScroll);

        var dlg = UiKit.CreateDialog(xamlRoot, I18n.T("tools.route", ctrl.Store.GetSettings().Language));
        dlg.Resources["ContentDialogMaxWidth"] = 640.0;
        dlg.Content = root;
        dlg.CloseButtonText = isEn ? "Close" : "关闭";
        dlg.Closed += (_, _) =>
        {
            routeClosed = true;
            try { routeCts.Cancel(); } catch { }
        };
        await ShowDialogSerializedAsync(dlg);
    }

    // 9. One-Click Network Diagnostics Dialog
    public static async Task ShowNetworkDiagnosticsDialogAsync(XamlRoot? xamlRoot, Window ownerWindow, DartController ctrl)
    {
        var resolvedRoot = ResolveXamlRoot(xamlRoot);
        if (resolvedRoot == null || _dialogActive) return;
        _dialogActive = true;
        try
        {
            await ShowNetworkDiagnosticsDialogCoreAsync(resolvedRoot, ownerWindow, ctrl);
        }
        finally
        {
            _dialogActive = false;
        }
    }

    private static async Task ShowNetworkDiagnosticsDialogCoreAsync(XamlRoot xamlRoot, Window ownerWindow, DartController ctrl)
    {
        var isEn = ctrl.Store.GetSettings().Language == "en";
        var runBtn = new Button { Content = isEn ? "Run Diagnostics" : "开始诊断", MinWidth = 120, CornerRadius = new CornerRadius(6), Style = UiKit.TryGetStyle("AccentButtonStyle") };
        var exportBtn = new Button { Content = isEn ? "Export Report" : "导出报告", CornerRadius = new CornerRadius(6), Visibility = Visibility.Collapsed };
        var listPanel = new StackPanel { Spacing = 8 };
        NetworkDiagResult? lastResult = null;
        ProgressRing? diagSpinner = null;

        void StopDiagSpinner()
        {
            if (diagSpinner != null)
            {
                diagSpinner.IsActive = false;
                diagSpinner = null;
            }
        }

        var diagCts = new CancellationTokenSource();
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
                foreach (var c in lastResult.Checks)
                {
                    var row = new Grid { ColumnSpacing = 8 };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(132) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    var idBlock = new TextBlock { Text = c.Id, FontWeight = FontWeights.SemiBold, Foreground = UiKit.PrimaryTextBrush(), VerticalAlignment = VerticalAlignment.Center };
                    var detailBlock = new TextBlock { Text = c.Detail, FontSize = 12, Foreground = UiKit.SubtleTextBrush(), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
                    var badge = UiKit.MakeBadge(c.DurationMs > 0 ? $"{c.Status} · {c.DurationMs}ms" : c.Status, c.Status);

                    Grid.SetColumn(idBlock, 0);
                    Grid.SetColumn(detailBlock, 1);
                    Grid.SetColumn(badge, 2);
                    row.Children.Add(idBlock);
                    row.Children.Add(detailBlock);
                    row.Children.Add(badge);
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
            if (lastResult == null || !exportBtn.IsEnabled) return;
            exportBtn.IsEnabled = false;
            try
            {
                var savePath = await UiKit.PickSaveFileAsync(ownerWindow, $"dart-network-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.json", ".json", "JSON Report");
                if (!string.IsNullOrEmpty(savePath))
                {
                    var rawJson = JsonSerializer.Serialize(lastResult, DartJsonContext.Default.NetworkDiagResult);
                    var redactedJson = ctrl.Toolbox.RedactForExport(rawJson);
                    FileUtils.WriteTextAtomic(savePath, redactedJson);
                    ctrl.RaiseToast(savePath, false);
                }
            }
            catch (Exception ex) { ctrl.RaiseToast(ex.Message, true); }
            finally { exportBtn.IsEnabled = true; }
        };

        var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        bar.Children.Add(runBtn);
        bar.Children.Add(exportBtn);

        var diagWidth = Math.Clamp(xamlRoot.Size.Width - 120, 440, 560);
        var root = new StackPanel { Spacing = 10, Width = diagWidth };
        root.Children.Add(bar);
        root.Children.Add(new ScrollViewer
        {
            Content = listPanel,
            Height = 360,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        });

        _ = ExecuteDiagAsync();
        var dlg = UiKit.CreateDialog(xamlRoot, I18n.T("tools.diag", ctrl.Store.GetSettings().Language));
        dlg.Resources["ContentDialogMaxWidth"] = 640.0;
        dlg.Content = root;
        dlg.CloseButtonText = isEn ? "Close" : "关闭";
        dlg.Closed += (_, _) =>
        {
            diagClosed = true;
            StopDiagSpinner();
            try { diagCts.Cancel(); } catch { }
        };
        await ShowDialogSerializedAsync(dlg);
    }

    // 10. Config Checker Dialog (Instant Open + Properly Bounded Layout + Non-Overlapping Virtualized YAML Preview)
    public static async Task ShowConfigCheckerDialogAsync(XamlRoot? xamlRoot, DartController ctrl)
    {
        var resolvedRoot = ResolveXamlRoot(xamlRoot);
        if (resolvedRoot == null || _dialogActive) return;
        _dialogActive = true;
        try
        {
            await ShowConfigCheckerDialogCoreAsync(resolvedRoot, ctrl);
        }
        finally
        {
            _dialogActive = false;
        }
    }

    private static async Task ShowConfigCheckerDialogCoreAsync(XamlRoot xamlRoot, DartController ctrl)
    {
        var isEn = ctrl.Store.GetSettings().Language == "en";
        var contentWidth = Math.Clamp(xamlRoot.Size.Width - 120, 440, 620);
        var yamlHeight = Math.Clamp(xamlRoot.Size.Height - 420, 150, 260);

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
        var statusBadgeHost = new Border
        {
            VerticalAlignment = VerticalAlignment.Center,
            Child = UiKit.MakeBadge(isEn ? "Checking..." : "检查中...", "accent")
        };
        Grid.SetColumn(sourceTitle, 0);
        Grid.SetColumn(checkingSpinner, 1);
        Grid.SetColumn(statusBadgeHost, 2);
        headerRow.Children.Add(sourceTitle);
        headerRow.Children.Add(checkingSpinner);
        headerRow.Children.Add(statusBadgeHost);

        var metaPanel = new StackPanel { Spacing = 4 };
        var validationMsgText = new TextBlock
        {
            Text = isEn ? "Validating configuration syntax..." : "正在校验配置语法...",
            FontSize = 12,
            Foreground = UiKit.SubtleTextBrush(),
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true
        };
        var valScroll = new ScrollViewer
        {
            MaxHeight = 64,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new Border { Padding = new Thickness(0, 0, 14, 0), Child = validationMsgText }
        };

        var valRow = new Grid { ColumnSpacing = 10 };
        valRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(108) });
        valRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        valRow.Children.Add(new TextBlock { Text = isEn ? "Check Result" : "检查结果", FontSize = 12, Foreground = UiKit.SubtleTextBrush(), VerticalAlignment = VerticalAlignment.Top });
        Grid.SetColumn(valScroll, 1);
        valRow.Children.Add(valScroll);

        var summaryBox = UiKit.MakeSubPanel(new StackPanel
        {
            Spacing = 6,
            Children = { metaPanel, valRow }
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
        var copyIcon = UiKit.FluentIcon("\uE8C8", 12);
        copyIcon.VerticalAlignment = VerticalAlignment.Center;
        var copyLabel = new TextBlock
        {
            Text = isEn ? "Copy Full YAML" : "复制完整 YAML",
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        var copyYamlBtn = new Button
        {
            Height = 32,
            MinHeight = 32,
            Padding = new Thickness(12, 0, 12, 0),
            CornerRadius = new CornerRadius(6),
            VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            IsEnabled = false,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { copyIcon, copyLabel }
            }
        };
        copyYamlBtn.Click += (_, _) =>
        {
            if (string.IsNullOrEmpty(fullYaml)) return;
            var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
            dp.SetText(fullYaml);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
            ctrl.RaiseToast(isEn ? "Copied full YAML to clipboard." : "已复制完整 YAML 到剪贴板。", false);
        };
        Grid.SetColumn(copyYamlBtn, 1);
        previewHeader.Children.Add(copyYamlBtn);

        // Virtualized wrapped preview with generous right/bottom clearance so text never sits underneath scrollbars
        var previewLines = Array.Empty<string>();
        var lineFactory = new YamlPreviewLineFactory();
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
        var yamlScroll = new ScrollViewer
        {
            Height = yamlHeight,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = yamlRepeater
        };
        var yamlContainer = UiKit.MakeSubPanel(yamlScroll, new Thickness(0), 6);

        var panel = new Grid
        {
            Width = contentWidth,
            RowSpacing = 10
        };
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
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
        var dlg = UiKit.CreateDialog(xamlRoot, I18n.T("tools.config", ctrl.Store.GetSettings().Language));
        dlg.Resources["ContentDialogMaxWidth"] = 700.0;
        dlg.Content = panel;
        dlg.CloseButtonText = isEn ? "Close" : "关闭";
        dlg.Closed += (_, _) =>
        {
            checkingSpinner.IsActive = false;
            try { cts.Cancel(); } catch { }
        };

        var dq = dlg.DispatcherQueue;
        // Phase 1 (~5ms off UI thread): compile YAML & render summary + virtualized preview immediately
        // Phase 2 (off UI thread): run mihomo.exe -t without stalling dialog animation
        var bgTask = Task.Run(async () =>
        {
            try
            {
                var (profile, built) = await ctrl.BuildCurrentConfigInternalAsync().ConfigureAwait(false);
                var settings = ctrl.Store.GetSettings();
                var yaml = built.Yaml;
                var bytes = System.Text.Encoding.UTF8.GetByteCount(yaml);
                var allLines = yaml.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
                var cappedLines = allLines.Length <= 1500
                    ? allLines
                    : [.. allLines.Take(1500), isEn ? $"# ... ({allLines.Length - 1500} additional lines omitted; click Copy Full YAML for full content)" : $"# ... 其余 {allLines.Length - 1500} 行已省略，请点击「复制完整 YAML」获取完整内容"];
                var dnsMode = settings.EnableDnsOverride ? (settings.EnableTun ? "fake-ip" : "redir-host") : "system";

                dq.TryEnqueue(() =>
                {
                    if (token.IsCancellationRequested) return;
                    fullYaml = yaml;
                    copyYamlBtn.IsEnabled = true;
                    sourceTitle.Text = $"{profile.Name} ({profile.Format})";
                    metaPanel.Children.Clear();
                    AddCompactKvRow(metaPanel, isEn ? "Nodes" : "节点数量", isEn
                        ? $"{built.GeneratedNodes} / {profile.Nodes.Count} (Dropped: {built.DroppedNodes})"
                        : $"可用 {built.GeneratedNodes} / 共 {profile.Nodes.Count}（忽略 {built.DroppedNodes}）");
                    AddCompactKvRow(metaPanel, isEn ? "Rules" : "规则条数", built.GeneratedRules.ToString());
                    AddCompactKvRow(metaPanel, "DNS / TUN", $"{dnsMode} · TUN {(settings.EnableTun ? (isEn ? "ON" : "开") : (isEn ? "OFF" : "关"))}");
                    AddCompactKvRow(metaPanel, isEn ? "Size" : "文件大小", $"{I18n.FormatBytes(bytes)} · {allLines.Length} {(isEn ? "lines" : "行")}");
                    previewLines = cappedLines;
                    yamlRepeater.ItemsSource = previewLines;
                });

                var bin = ctrl.Core.ResolveBinaryPath();
                string valStatus;
                string valBadgeText;
                string valMsg;
                if (bin == null)
                {
                    valStatus = "missing";
                    valBadgeText = isEn ? "Missing Core" : "缺少内核";
                    valMsg = isEn ? "Mihomo core is not installed." : "尚未安装 Mihomo 内核。";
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
                    statusBadgeHost.Child = UiKit.MakeBadge(valBadgeText, valStatus);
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
                    statusBadgeHost.Child = UiKit.MakeBadge(isEn ? "Error" : "异常", "fail");
                    validationMsgText.Text = ex.Message;
                    validationMsgText.Foreground = UiKit.BrushOf(UiKit.AccessibleDangerColor());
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
    }

    private static void AddCompactKvRow(Panel parent, string key, string value)
    {
        var g = new Grid { ColumnSpacing = 10 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(108) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.Children.Add(new TextBlock { Text = key, FontSize = 12, Foreground = UiKit.SubtleTextBrush() });
        var v = new TextBlock { Text = value, FontSize = 12, Foreground = UiKit.PrimaryTextBrush(), TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        Grid.SetColumn(v, 1);
        g.Children.Add(v);
        parent.Children.Add(g);
    }

    private sealed partial class YamlPreviewLineFactory : IElementFactory
    {
        private readonly Stack<YamlPreviewLineControl> _pool = new();

        public UIElement GetElement(ElementFactoryGetArgs args) =>
            _pool.Count > 0 ? _pool.Pop() : new YamlPreviewLineControl();

        public void RecycleElement(ElementFactoryRecycleArgs args)
        {
            if (args.Element is YamlPreviewLineControl r)
                _pool.Push(r);
        }
    }

    private sealed partial class YamlPreviewLineControl : UserControl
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
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true
        };

        public YamlPreviewLineControl()
        {
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(_ln, 0);
            Grid.SetColumn(_code, 1);
            g.Children.Add(_ln);
            g.Children.Add(_code);
            Content = g;
        }

        public void Bind(int lineNum, string text)
        {
            _ln.Text = lineNum.ToString();
            _code.Text = text;
        }
    }

    // 11. Port Inspector Dialog
    public static async Task ShowPortInspectorDialogAsync(XamlRoot? xamlRoot, DartController ctrl)
    {
        var resolvedRoot = ResolveXamlRoot(xamlRoot);
        if (resolvedRoot == null || _dialogActive) return;
        _dialogActive = true;
        try
        {
            await ShowPortInspectorDialogCoreAsync(resolvedRoot, ctrl);
        }
        finally
        {
            _dialogActive = false;
        }
    }

    private static async Task ShowPortInspectorDialogCoreAsync(XamlRoot xamlRoot, DartController ctrl)
    {
        var s = ctrl.Store.GetSettings();
        var isEn = s.Language == "en";
        var portBox = new TextBox { Text = $"{s.MixedPort}, {s.ClashApiPort}", HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(portBox, isEn ? "Ports to inspect" : "要检查的端口号");
        var runBtn = new Button { Content = isEn ? "Inspect" : "检查", MinWidth = 100, CornerRadius = new CornerRadius(6), Style = UiKit.TryGetStyle("AccentButtonStyle") };
        var list = new StackPanel { Spacing = 8 };

        var portCts = new CancellationTokenSource();
        var portClosed = false;

        async Task RunPortsAsync()
        {
            runBtn.IsEnabled = false;
            list.Children.Clear();
            try
            {
                var rows = await ctrl.Toolbox.InspectPortsAsync(portBox.Text, portCts.Token);
                if (portClosed) return;
                foreach (var r in rows)
                {
                    var owner = r.Listening
                        ? (r.OwnerName != null ? $"{r.OwnerName} (PID {r.OwnerPid})" : (isEn ? "Listening" : "正在监听"))
                        : (isEn ? "Available" : "空闲可用");
                    var line = new Grid();
                    line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    line.Children.Add(new TextBlock { Text = $":{r.Port} ({r.Role}) — {owner}", Foreground = UiKit.PrimaryTextBrush(), VerticalAlignment = VerticalAlignment.Center });
                    var badge = UiKit.MakeBadge(r.Status, r.Status);
                    Grid.SetColumn(badge, 1);
                    line.Children.Add(badge);
                    list.Children.Add(UiKit.MakePanel(line, new Thickness(12, 8, 12, 8), 8));
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (!portClosed)
                    list.Children.Add(new TextBlock { Text = ex.Message, Foreground = UiKit.BrushOf(UiKit.AccessibleDangerColor()) });
            }
            finally { if (!portClosed) runBtn.IsEnabled = true; }
        }
        runBtn.Click += async (_, _) => await RunPortsAsync();
        _ = RunPortsAsync();

        var cmd = new Grid { ColumnSpacing = 8 };
        cmd.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        cmd.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(portBox, 0);
        Grid.SetColumn(runBtn, 1);
        cmd.Children.Add(portBox);
        cmd.Children.Add(runBtn);

        var root = new StackPanel { Spacing = 12, MinWidth = 460 };
        root.Children.Add(cmd);
        root.Children.Add(list);

        var dlg = UiKit.CreateDialog(xamlRoot, I18n.T("tools.port", s.Language));
        dlg.Content = root;
        dlg.CloseButtonText = isEn ? "Close" : "关闭";
        dlg.Closed += (_, _) =>
        {
            portClosed = true;
            try { portCts.Cancel(); } catch { }
        };
        await ShowDialogSerializedAsync(dlg);
    }

    // 12. Backup & Restore Dialog
    public static async Task ShowBackupRestoreDialogAsync(XamlRoot? xamlRoot, Window ownerWindow, DartController ctrl)
    {
        var resolvedRoot = ResolveXamlRoot(xamlRoot);
        if (resolvedRoot == null || _dialogActive) return;
        _dialogActive = true;
        try
        {
            await ShowBackupRestoreDialogCoreAsync(resolvedRoot, ownerWindow, ctrl);
        }
        finally
        {
            _dialogActive = false;
        }
    }

    private static async Task ShowBackupRestoreDialogCoreAsync(XamlRoot xamlRoot, Window ownerWindow, DartController ctrl)
    {
        var isEn = ctrl.Store.GetSettings().Language == "en";
        var exportBtn = new Button { Content = isEn ? "Export Backup" : "导出备份", MinWidth = 120, CornerRadius = new CornerRadius(6), Style = UiKit.TryGetStyle("AccentButtonStyle") };
        var selectBtn = new Button { Content = isEn ? "Select Backup File..." : "选择备份文件...", CornerRadius = new CornerRadius(6) };
        var summaryPanel = new StackPanel { Spacing = 8 };
        BackupSummary? selectedSummary = null;

        var dlg = UiKit.CreateDialog(xamlRoot, I18n.T("tools.backup", ctrl.Store.GetSettings().Language));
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

                // Immediately synchronize theme, language, smart mode, and auto-launch to restored settings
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
                    try
                    {
                        await ctrl.StartCoreAsync();
                    }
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
                if (!restoredOk)
                    e.Cancel = true;
            }
            finally { d.Complete(); }
        };

        var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        bar.Children.Add(exportBtn);
        bar.Children.Add(selectBtn);

        var root = new StackPanel { Spacing = 12, MinWidth = 460 };
        root.Children.Add(bar);
        root.Children.Add(summaryPanel);
        dlg.Content = root;

        await ShowDialogSerializedAsync(dlg);
    }

    // 13. DNS Comparison Dialog
    public static async Task ShowDnsCompareDialogAsync(XamlRoot? xamlRoot, DartController ctrl)
    {
        var resolvedRoot = ResolveXamlRoot(xamlRoot);
        if (resolvedRoot == null || _dialogActive) return;
        _dialogActive = true;
        try
        {
            await ShowDnsCompareDialogCoreAsync(resolvedRoot, ctrl);
        }
        finally
        {
            _dialogActive = false;
        }
    }

    private static async Task ShowDnsCompareDialogCoreAsync(XamlRoot xamlRoot, DartController ctrl)
    {
        var isEn = ctrl.Store.GetSettings().Language == "en";
        var hostBox = new TextBox { Text = "www.google.com", HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(hostBox, isEn ? "Domain to query" : "查询域名");
        var runBtn = new Button { Content = isEn ? "Compare" : "对比", MinWidth = 100, CornerRadius = new CornerRadius(6), Style = UiKit.TryGetStyle("AccentButtonStyle") };
        var resultsPanel = new StackPanel { Spacing = 8, Padding = new Thickness(0, 0, 14, 0) };
        var resultsScroll = new ScrollViewer
        {
            Content = resultsPanel,
            MaxHeight = 360,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Visibility = Visibility.Collapsed
        };

        var dnsCts = new CancellationTokenSource();
        var dnsClosed = false;

        async Task RunCompareAsync()
        {
            runBtn.IsEnabled = false;
            resultsPanel.Children.Clear();
            resultsScroll.Visibility = Visibility.Visible;
            try
            {
                var res = await ctrl.Toolbox.CompareDnsAsync(hostBox.Text, dnsCts.Token);
                if (dnsClosed) return;
                var assessRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                assessRow.Children.Add(new TextBlock { Text = isEn ? "Assessment:" : "污染检测：", FontWeight = FontWeights.SemiBold, Foreground = UiKit.PrimaryTextBrush(), VerticalAlignment = VerticalAlignment.Center });
                assessRow.Children.Add(UiKit.MakeBadge(res.AssessmentResult, res.AssessmentStatus));
                resultsPanel.Children.Add(assessRow);

                foreach (var p in res.Results)
                {
                    var cardStack = new StackPanel { Spacing = 4 };
                    var top = new Grid();
                    top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    top.Children.Add(new TextBlock { Text = $"{p.Id.ToUpperInvariant()} · {p.Address} ({p.Via})", FontWeight = FontWeights.SemiBold, Foreground = UiKit.PrimaryTextBrush() });
                    var b = UiKit.MakeBadge($"{p.Status} · {p.DurationMs}ms", p.Status);
                    Grid.SetColumn(b, 1);
                    top.Children.Add(b);

                    cardStack.Children.Add(top);
                    cardStack.Children.Add(new TextBlock
                    {
                        Text = p.Answers.Count > 0 ? string.Join(", ", p.Answers) : (p.Error ?? "-"),
                        FontSize = 12,
                        Foreground = UiKit.SubtleTextBrush(),
                        TextWrapping = TextWrapping.Wrap,
                        IsTextSelectionEnabled = true
                    });
                    resultsPanel.Children.Add(UiKit.MakePanel(cardStack, new Thickness(12, 8, 12, 8), 8));
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (!dnsClosed)
                    resultsPanel.Children.Add(new TextBlock { Text = ex.Message, Foreground = UiKit.BrushOf(UiKit.AccessibleDangerColor()), TextWrapping = TextWrapping.Wrap });
            }
            finally { if (!dnsClosed) runBtn.IsEnabled = true; }
        }
        runBtn.Click += async (_, _) => await RunCompareAsync();

        var cmd = new Grid { ColumnSpacing = 8 };
        cmd.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        cmd.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(hostBox, 0);
        Grid.SetColumn(runBtn, 1);
        cmd.Children.Add(hostBox);
        cmd.Children.Add(runBtn);

        var contentWidth = Math.Clamp(xamlRoot.Size.Width - 120, 440, 560);
        var root = new StackPanel { Spacing = 12, Width = contentWidth };
        root.Children.Add(cmd);
        root.Children.Add(resultsScroll);

        var dlg = UiKit.CreateDialog(xamlRoot, I18n.T("tools.dns", ctrl.Store.GetSettings().Language));
        dlg.Resources["ContentDialogMaxWidth"] = 640.0;
        dlg.Content = root;
        dlg.CloseButtonText = isEn ? "Close" : "关闭";
        dlg.Closed += (_, _) =>
        {
            dnsClosed = true;
            try { dnsCts.Cancel(); } catch { }
        };
        await ShowDialogSerializedAsync(dlg);
    }

    private static void AddKvRow(Panel parent, string key, string value)
    {
        var g = new Grid { ColumnSpacing = 12 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(152) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.Children.Add(new TextBlock { Text = key, FontSize = 12, Foreground = UiKit.SubtleTextBrush() });
        var v = new TextBlock { Text = value, FontSize = 12, Foreground = UiKit.PrimaryTextBrush(), TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        Grid.SetColumn(v, 1);
        g.Children.Add(v);
        parent.Children.Add(g);
    }
}
