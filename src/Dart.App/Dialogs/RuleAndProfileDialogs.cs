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
            catch (OperationSupersededException) { }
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
            catch (OperationSupersededException) { }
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
}
