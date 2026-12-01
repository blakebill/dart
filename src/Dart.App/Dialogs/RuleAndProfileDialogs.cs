using System.Diagnostics;
using System.Text.Json;
using Dart.App.Helpers;
using Dart.Core.Converter;
using Dart.Core.Localization;
using Dart.Core.Models;
using Dart.Core.Parsers;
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
        modeRadios.Items.Add(new RadioButton { Content = isEn ? "Raw Rule Text" : "原生规则文本", Tag = "text" });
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
            Header = isEn ? "Rule Lines (e.g. DOMAIN-SUFFIX,openai.com,PROXY)" : "分流规则行（如 DOMAIN-SUFFIX,openai.com,PROXY）",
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

    // 4. Custom Fallback Primary & Backup Order Dialog
    public static async Task<bool> ShowFallbackConfigDialogAsync(XamlRoot? xamlRoot, DartController ctrl, string lang)
    {
        var resolvedRoot = ResolveXamlRoot(xamlRoot);
        if (resolvedRoot == null || _dialogActive) return false;
        _dialogActive = true;
        try
        {
            return await ShowFallbackConfigDialogCoreAsync(resolvedRoot, ctrl, lang);
        }
        finally
        {
            _dialogActive = false;
        }
    }

    private static async Task<bool> ShowFallbackConfigDialogCoreAsync(XamlRoot xamlRoot, DartController ctrl, string lang)
    {
        var isEn = lang == "en";
        var profile = ctrl.Store.GetSubscription(ctrl.Store.ActiveSubId);
        if (profile == null)
        {
            ctrl.RaiseToast(isEn ? "Add and select a subscription profile first." : "请先导入并启用一个订阅配置。", true);
            return false;
        }

        var activeCoreType = AppConstants.NormalizeCoreType(ctrl.Store.GetSettings().CoreType);
        var seenCandidateNames = new HashSet<string>(StringComparer.Ordinal);
        var candidates = new List<ProxyNode>();
        var candidateByName = new Dictionary<string, ProxyNode>(StringComparer.Ordinal);
        foreach (var n in profile.Nodes)
        {
            if (n == null || string.IsNullOrWhiteSpace(n.Name)) continue;
            if (PolicyGroupNormalizer.IsInfoPseudoNodeName(n.Name)) continue;
            if (!CoreConfigBuilder.IsNodeSupportedByCore(n, activeCoreType, out _)) continue;
            if (!seenCandidateNames.Add(n.Name)) continue;
            candidates.Add(n);
            candidateByName[n.Name] = n;
        }

        var hadCustom = profile.FallbackNodes is { Count: > 0 };
        var selectedNodes = new List<ProxyNode>();
        foreach (var resolvedName in CoreConfigBuilder.ResolveCustomFallbackNames(profile, activeCoreType))
        {
            if (candidateByName.TryGetValue(resolvedName, out var node))
                selectedNodes.Add(node);
        }

        var rootStack = new StackPanel { Spacing = 10, MinWidth = 460 };
        rootStack.Children.Add(new TextBlock
        {
            Text = isEn
                ? "Ordered by priority: automatically fails over down the list when the primary node becomes unavailable. Leave empty to use all available nodes."
                : "按优先级排序：主力节点不可用时自动按顺序切至备用节点；留空则恢复默认（使用全部可用节点）。",
            FontSize = 12,
            Foreground = UiKit.SubtleTextBrush(),
            TextWrapping = TextWrapping.Wrap
        });

        var selectedHeaderRow = new Grid { ColumnSpacing = 8 };
        selectedHeaderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        selectedHeaderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var selectedHeaderText = new TextBlock
        {
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = UiKit.PrimaryTextBrush(),
            VerticalAlignment = VerticalAlignment.Center
        };
        var selectedHintText = new TextBlock
        {
            FontSize = 11.5,
            Foreground = UiKit.SubtleTextBrush(),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(selectedHeaderText, 0);
        Grid.SetColumn(selectedHintText, 1);
        selectedHeaderRow.Children.Add(selectedHeaderText);
        selectedHeaderRow.Children.Add(selectedHintText);
        rootStack.Children.Add(selectedHeaderRow);

        var selectedStack = new StackPanel { Spacing = 4 };
        var selectedScroll = new ScrollViewer
        {
            MaxHeight = 190,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = selectedStack
        };
        rootStack.Children.Add(UiKit.MakePanel(selectedScroll, new Thickness(6)));

        var availHeaderRow = new Grid { ColumnSpacing = 8, Margin = new Thickness(0, 2, 0, 0) };
        availHeaderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        availHeaderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var availTitle = new TextBlock
        {
            Text = isEn ? "Add Nodes" : "添加主备节点",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = UiKit.PrimaryTextBrush(),
            VerticalAlignment = VerticalAlignment.Center
        };
        var searchBox = new TextBox
        {
            PlaceholderText = isEn ? "Filter by node name or region..." : "搜索节点名称或地区...",
            Height = 32,
            MinHeight = 32
        };
        Grid.SetColumn(availTitle, 0);
        Grid.SetColumn(searchBox, 1);
        availHeaderRow.Children.Add(availTitle);
        availHeaderRow.Children.Add(searchBox);
        rootStack.Children.Add(availHeaderRow);

        var availStack = new StackPanel { Spacing = 4 };
        var availScroll = new ScrollViewer
        {
            MaxHeight = 200,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = availStack
        };
        rootStack.Children.Add(UiKit.MakePanel(availScroll, new Thickness(6)));

        var errBar = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = false, Visibility = Visibility.Collapsed };
        rootStack.Children.Add(errBar);

        var dlg = UiKit.CreateDialog(xamlRoot, isEn ? "Configure Fallback Priority" : "配置 Fallback 主备顺序");
        dlg.Resources["ContentDialogMaxWidth"] = 560.0;
        dlg.Content = rootStack;
        dlg.PrimaryButtonText = isEn ? "Save" : "保存";
        dlg.SecondaryButtonText = isEn ? "Reset Default" : "恢复默认";
        dlg.CloseButtonText = isEn ? "Cancel" : "取消";
        dlg.DefaultButton = ContentDialogButton.Primary;

        void RefreshLists()
        {
            dlg.IsSecondaryButtonEnabled = selectedNodes.Count > 0 || hadCustom;
            selectedHeaderText.Text = isEn
                ? $"Selected Order ({selectedNodes.Count})"
                : $"已选主备顺序（{selectedNodes.Count}）";
            selectedHintText.Text = selectedNodes.Count == 1
                ? (isEn ? "Tip: add at least 1 backup node" : "提示：建议至少再加 1 个备用节点")
                : "";

            selectedStack.Children.Clear();
            if (selectedNodes.Count == 0)
            {
                selectedStack.Children.Add(new TextBlock
                {
                    Text = isEn
                        ? "Default mode: all available nodes in subscription order. Click any node below to customize."
                        : "当前为默认模式（按订阅顺序包含全部可用节点），点击下方节点即可开始定制主备顺序。",
                    FontSize = 12,
                    Foreground = UiKit.SubtleTextBrush(),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(6, 10, 6, 10)
                });
            }
            else
            {
                for (var i = 0; i < selectedNodes.Count; i++)
                {
                    var idx = i;
                    var node = selectedNodes[i];
                    var cleanName = UiKit.StripLeadingFlagRunes(node.Name);
                    var regCode = NodeRegionDetector.DetectRegion(node);

                    var row = new Grid
                    {
                        ColumnSpacing = 6,
                        Padding = new Thickness(8, 5, 6, 5)
                    };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    var roleBadge = UiKit.MakeBadge(
                        idx == 0 ? (isEn ? "Primary #1" : "主力 #1") : (isEn ? $"Backup #{idx + 1}" : $"备用 #{idx + 1}"),
                        idx == 0 ? "pass" : "neutral");
                    var regBadge = UiKit.MakeBadge(regCode == "ZZ" ? "NET" : regCode, "neutral");
                    var nameTxt = new TextBlock
                    {
                        Text = cleanName,
                        FontSize = 12.5,
                        FontWeight = idx == 0 ? FontWeights.SemiBold : FontWeights.Normal,
                        Foreground = UiKit.PrimaryTextBrush(),
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    ToolTipService.SetToolTip(nameTxt, cleanName);

                    var upBtn = new Button
                    {
                        Content = UiKit.FluentIcon("\uE74A", 11),
                        Width = 28,
                        Height = 26,
                        Padding = new Thickness(0),
                        CornerRadius = new CornerRadius(4),
                        IsEnabled = idx > 0
                    };
                    ToolTipService.SetToolTip(upBtn, isEn ? "Move up" : "上移");
                    upBtn.Click += (_, _) =>
                    {
                        if (idx <= 0 || idx >= selectedNodes.Count) return;
                        (selectedNodes[idx - 1], selectedNodes[idx]) = (selectedNodes[idx], selectedNodes[idx - 1]);
                        RefreshLists();
                    };

                    var downBtn = new Button
                    {
                        Content = UiKit.FluentIcon("\uE74B", 11),
                        Width = 28,
                        Height = 26,
                        Padding = new Thickness(0),
                        CornerRadius = new CornerRadius(4),
                        IsEnabled = idx < selectedNodes.Count - 1
                    };
                    ToolTipService.SetToolTip(downBtn, isEn ? "Move down" : "下移");
                    downBtn.Click += (_, _) =>
                    {
                        if (idx < 0 || idx >= selectedNodes.Count - 1) return;
                        (selectedNodes[idx + 1], selectedNodes[idx]) = (selectedNodes[idx], selectedNodes[idx + 1]);
                        RefreshLists();
                    };

                    var delBtn = new Button
                    {
                        Content = UiKit.FluentIcon("\uE711", 11),
                        Width = 28,
                        Height = 26,
                        Padding = new Thickness(0),
                        CornerRadius = new CornerRadius(4)
                    };
                    ToolTipService.SetToolTip(delBtn, isEn ? "Remove" : "移除");
                    delBtn.Click += (_, _) =>
                    {
                        if (idx < 0 || idx >= selectedNodes.Count) return;
                        selectedNodes.RemoveAt(idx);
                        RefreshLists();
                    };

                    var actions = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 4,
                        VerticalAlignment = VerticalAlignment.Center,
                        Children = { upBtn, downBtn, delBtn }
                    };

                    Grid.SetColumn(roleBadge, 0);
                    Grid.SetColumn(regBadge, 1);
                    Grid.SetColumn(nameTxt, 2);
                    Grid.SetColumn(actions, 3);
                    row.Children.Add(roleBadge);
                    row.Children.Add(regBadge);
                    row.Children.Add(nameTxt);
                    row.Children.Add(actions);

                    selectedStack.Children.Add(new Border
                    {
                        CornerRadius = new CornerRadius(6),
                        Background = idx == 0 ? UiKit.SelectedSurfaceBrush() : UiKit.BrushOf(Microsoft.UI.Colors.Transparent),
                        BorderThickness = new Thickness(1),
                        BorderBrush = idx == 0 ? UiKit.SelectedBorderBrush() : UiKit.DividerBrush(),
                        Child = row
                    });
                }
            }

            var selectedSet = selectedNodes.Select(n => n.Name).ToHashSet(StringComparer.Ordinal);
            var q = searchBox.Text.Trim();
            var filtered = new List<ProxyNode>();
            foreach (var n in candidates)
            {
                if (selectedSet.Contains(n.Name)) continue;
                if (!string.IsNullOrEmpty(q))
                {
                    var reg = NodeRegionDetector.DetectRegion(n);
                    if (!n.Name.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                        !reg.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                        !n.Type.Contains(q, StringComparison.OrdinalIgnoreCase))
                        continue;
                }
                filtered.Add(n);
            }

            availStack.Children.Clear();
            if (filtered.Count == 0)
            {
                availStack.Children.Add(new TextBlock
                {
                    Text = selectedSet.Count == candidates.Count && candidates.Count > 0
                        ? (isEn ? "All available nodes have been added." : "全部可用节点均已添加。")
                        : (isEn ? "No matching nodes." : "没有匹配的节点。"),
                    FontSize = 12,
                    Foreground = UiKit.SubtleTextBrush(),
                    Margin = new Thickness(6, 10, 6, 10)
                });
                return;
            }

            const int MaxVisibleCandidates = 80;
            var limit = Math.Min(filtered.Count, MaxVisibleCandidates);
            for (var i = 0; i < limit; i++)
            {
                var cand = filtered[i];
                var cleanName = UiKit.StripLeadingFlagRunes(cand.Name);
                var regCode = NodeRegionDetector.DetectRegion(cand);

                var row = new Grid { ColumnSpacing = 6 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var regBadge = UiKit.MakeBadge(regCode == "ZZ" ? "NET" : regCode, "neutral");
                var nameTxt = new TextBlock
                {
                    Text = cleanName,
                    FontSize = 12.5,
                    Foreground = UiKit.PrimaryTextBrush(),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center
                };
                var protoBadge = UiKit.MakeBadge(cand.Type.ToUpperInvariant(), "indigo");
                var addIcon = UiKit.FluentIcon("\uE710", 12);
                addIcon.Foreground = UiKit.BrushOf(UiKit.AccessibleAccentColor());

                Grid.SetColumn(regBadge, 0);
                Grid.SetColumn(nameTxt, 1);
                Grid.SetColumn(protoBadge, 2);
                Grid.SetColumn(addIcon, 3);
                row.Children.Add(regBadge);
                row.Children.Add(nameTxt);
                row.Children.Add(protoBadge);
                row.Children.Add(addIcon);

                var addBtn = new Button
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Padding = new Thickness(8, 5, 8, 5),
                    CornerRadius = new CornerRadius(6),
                    BorderThickness = new Thickness(0),
                    Background = UiKit.BrushOf(Microsoft.UI.Colors.Transparent),
                    Content = row
                };
                ToolTipService.SetToolTip(addBtn, isEn ? $"Add {cleanName}" : $"添加 {cleanName}");
                addBtn.Click += (_, _) =>
                {
                    if (selectedNodes.Count >= 64) return;
                    selectedNodes.Add(cand);
                    RefreshLists();
                };
                availStack.Children.Add(addBtn);
            }

            if (filtered.Count > MaxVisibleCandidates)
            {
                availStack.Children.Add(new TextBlock
                {
                    Text = isEn
                        ? $"Showing first {MaxVisibleCandidates} of {filtered.Count} nodes. Refine your search to see more."
                        : $"仅展示前 {MaxVisibleCandidates} / {filtered.Count} 个节点，请输入关键词缩小范围。",
                    FontSize = 11.5,
                    Foreground = UiKit.SubtleTextBrush(),
                    Margin = new Thickness(6, 4, 6, 4)
                });
            }
        }

        searchBox.TextChanged += (_, _) => RefreshLists();
        RefreshLists();

        var saved = false;
        dlg.PrimaryButtonClick += async (_, e) =>
        {
            var d = e.GetDeferral();
            try
            {
                var entries = selectedNodes
                    .Select(n => new FallbackNodeEntry
                    {
                        Name = n.Name,
                        Fingerprint = Fingerprints.NodeFingerprint(n)
                    })
                    .ToList();
                var appliedLive = await ctrl.SetActiveProfileFallbackNodesAsync(entries);
                saved = true;
                if (entries.Count == 0)
                {
                    ctrl.RaiseToast(
                        isEn ? "Reset Fallback to default (all available nodes)." : "已恢复 Fallback 默认策略（全部可用节点）。",
                        false);
                }
                else
                {
                    ctrl.RaiseToast(
                        appliedLive
                            ? (isEn ? $"Saved {entries.Count} Fallback node(s) and applied." : $"已保存 Fallback 主备顺序（{entries.Count} 个节点）并立即生效。")
                            : (isEn ? $"Saved {entries.Count} Fallback node(s); applies when Fallback is active." : $"已保存 Fallback 主备顺序（{entries.Count} 个节点），切换至 Fallback 时生效。"),
                        false);
                }
            }
            catch (Exception ex)
            {
                e.Cancel = true;
                errBar.IsOpen = false;
                errBar.Message = ex.Message;
                errBar.Visibility = Visibility.Visible;
                errBar.IsOpen = true;
            }
            finally { d.Complete(); }
        };

        dlg.SecondaryButtonClick += async (_, e) =>
        {
            var d = e.GetDeferral();
            try
            {
                await ctrl.SetActiveProfileFallbackNodesAsync(null);
                saved = true;
                ctrl.RaiseToast(
                    isEn ? "Reset Fallback to default (all available nodes)." : "已恢复 Fallback 默认策略（全部可用节点）。",
                    false);
            }
            catch (Exception ex)
            {
                e.Cancel = true;
                errBar.IsOpen = false;
                errBar.Message = ex.Message;
                errBar.Visibility = Visibility.Visible;
                errBar.IsOpen = true;
            }
            finally { d.Complete(); }
        };

        await ShowDialogSerializedAsync(dlg);
        return saved;
    }
}
