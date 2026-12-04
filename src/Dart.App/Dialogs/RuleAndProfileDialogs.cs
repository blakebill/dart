using Dart.Core.Localization;
using Dart.App.Helpers;
using Dart.Core.Converter;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Runtime;
using Dart.Core.Storage;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace Dart.App.Dialogs;

public static partial class AppDialogs
{
    private static ComboBox CreateRuleTargetCombo(bool isEn, string currentTarget, bool includeEnglishParen)
    {
        var combo = new ComboBox { Header = isEn ? "Target" : "目标策略", HorizontalAlignment = HorizontalAlignment.Stretch };
        combo.Items.Add(new ComboBoxItem { Content = isEn ? "Proxy" : (includeEnglishParen ? "代理 (Proxy)" : "代理"), Tag = "proxy" });
        combo.Items.Add(new ComboBoxItem { Content = isEn ? (includeEnglishParen ? "Direct (DIRECT)" : "Direct") : (includeEnglishParen ? "直连 (DIRECT)" : "直连"), Tag = "direct" });
        combo.Items.Add(new ComboBoxItem { Content = isEn ? (includeEnglishParen ? "Reject (REJECT)" : "Reject") : (includeEnglishParen ? "拒绝 (REJECT)" : "拒绝"), Tag = "reject" });
        combo.SelectedIndex = currentTarget switch { "direct" => 1, "reject" => 2, _ => 0 };
        return combo;
    }

    private static Button MakeSmallIconButton(string glyph, string tooltip, bool isEnabled, Action onClick)
    {
        var btn = new Button
        {
            Content = UiKit.FluentIcon(glyph, 11),
            Width = 28,
            Height = 26,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            IsEnabled = isEnabled
        };
        ToolTipService.SetToolTip(btn, tooltip);
        btn.Click += (_, _) => onClick();
        return btn;
    }

    // 1. Local Rule & App Routing Dialog
    public static Task ShowLocalRuleDialogAsync(XamlRoot? xamlRoot, DartController ctrl, LocalRuleRecord? existing = null) =>
        RunDialogAsync(xamlRoot, async root =>
        {
            var isEn = ctrl.Store.CurrentLanguage == "en";

            var nameBox = new TextBox
            {
                Header = isEn ? "Rule Name" : "规则名称",
                Text = existing?.Name ?? "",
                PlaceholderText = isEn ? "e.g. Direct Games / Proxy Apps" : "例如：游戏直连 / 指定应用代理"
            };

            var modeRadios = new RadioButtons { Header = isEn ? "Editor Mode" : "编辑模式", MaxColumns = 2 };
            modeRadios.Items.Add(new RadioButton { Content = isEn ? "Structured Rule" : "结构化向导", Tag = "structured" });
            modeRadios.Items.Add(new RadioButton { Content = isEn ? "Raw Rule Text" : "原生规则文本", Tag = "text" });
            modeRadios.SelectedIndex = existing?.Mode == "text" ? 1 : 0;

            var typeCombo = new ComboBox { Header = isEn ? "Match Type" : "匹配类型", HorizontalAlignment = HorizontalAlignment.Stretch };
            (string Key, string Label)[] matchTypes =
            [
                ("domain_suffix", "DOMAIN-SUFFIX"),
                ("domain", "DOMAIN"),
                ("domain_keyword", "DOMAIN-KEYWORD"),
                ("ip_cidr", "IP-CIDR"),
                ("ip_asn", "IP-ASN"),
                ("process_name", "PROCESS-NAME")
            ];
            foreach (var (k, lbl) in matchTypes)
                typeCombo.Items.Add(new ComboBoxItem { Content = lbl, Tag = k });
            typeCombo.SelectedIndex = Math.Max(0, Array.FindIndex(matchTypes, m => m.Key == (existing?.MatchType ?? "domain_suffix")));

            var targetCombo = CreateRuleTargetCombo(isEn, existing?.Target ?? "proxy", includeEnglishParen: true);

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
                    if (seq == procLoadSeq) procReloadBtn.IsEnabled = true;
                }
            }
            procReloadBtn.Click += (_, _) => _ = LoadProcsAsync(true);
            procAddBtn.Click += (_, _) =>
            {
                if (procCombo.SelectedItem is ComboBoxItem { Tag: string exe })
                    valuesBox.Text = string.IsNullOrWhiteSpace(valuesBox.Text) ? exe : $"{valuesBox.Text.TrimEnd()}\n{exe}";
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

            var structuredPanel = new StackPanel { Spacing = 12, Children = { typeCombo, targetCombo, procRow, valuesBox } };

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

            var errBar = MakeErrorBar();
            var body = new StackPanel { Spacing = 12, MinWidth = 460, Children = { nameBox, modeRadios, structuredPanel, textRulesBox, errBar } };

            var dlg = UiKit.CreateDialog(root, existing == null
                ? (isEn ? "Add Local Rule" : "添加本地规则")
                : (isEn ? "Edit Local Rule" : "编辑本地规则"));
            dlg.Content = MakeDialogScroll(body, maxHeight: 520);
            dlg.PrimaryButtonText = isEn ? "Save" : "保存";
            dlg.CloseButtonText = isEn ? "Close" : "关闭";
            dlg.DefaultButton = ContentDialogButton.Primary;

            dlg.PrimaryButtonClick += async (_, e) =>
            {
                var deferral = e.GetDeferral();
                try
                {
                    var rec = new LocalRuleRecord
                    {
                        Id = existing?.Id ?? Guid.NewGuid().ToString(),
                        Name = nameBox.Text,
                        Mode = (modeRadios.SelectedItem as RadioButton)?.Tag as string ?? "structured",
                        MatchType = (typeCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "domain_suffix",
                        Target = (targetCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "proxy",
                        Values = valuesBox.Text.Split(['\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(),
                        Rules = textRulesBox.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).ToList(),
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
                    ShowDialogError(errBar, ex.Message);
                }
                finally { deferral.Complete(); }
            };

            await ShowDialogSerializedAsync(dlg);
        });

    // 2. Remote Rule-Set Edit Dialog
    public static Task ShowRemoteRuleDialogAsync(XamlRoot? xamlRoot, DartController ctrl, CustomRuleSetMetadata meta) =>
        RunDialogAsync(xamlRoot, async root =>
        {
            var isEn = ctrl.Store.CurrentLanguage == "en";
            var full = ctrl.Store.GetCustomRuleSet(meta.Id);
            if (full == null) return;

            var nameBox = new TextBox { Header = isEn ? "Name" : "名称", Text = full.Name };
            var urlBox = new TextBox { Header = "URL", Text = full.Url };
            var targetCombo = CreateRuleTargetCombo(isEn, full.Target, includeEnglishParen: false);

            var autoCombo = new ComboBox { Header = isEn ? "Auto-update" : "自动更新间隔", HorizontalAlignment = HorizontalAlignment.Stretch };
            int[] mins = [0, 60, 360, 720, 1440, 4320, 10080];
            string[] labels = isEn
                ? ["Off", "1 h", "6 h", "12 h", "24 h", "3 d", "7 d"]
                : ["关闭", "1 小时", "6 小时", "12 小时", "24 小时", "3 天", "7 天"];
            for (var i = 0; i < mins.Length; i++)
                autoCombo.Items.Add(new ComboBoxItem { Content = labels[i], Tag = mins[i] });
            autoCombo.SelectedIndex = Math.Max(0, Array.IndexOf(mins, full.AutoUpdateMinutes));

            var enabledCheck = new CheckBox { Content = isEn ? "Enabled" : "启用规则集", IsChecked = full.Enabled };

            var dlg = UiKit.CreateDialog(root, isEn ? "Edit Remote Rule-Set" : "编辑远程规则集");
            dlg.Content = new StackPanel { Spacing = 12, MinWidth = 420, Children = { nameBox, urlBox, targetCombo, autoCombo, enabledCheck } };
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
        });

    // 3. Raw Profile Editor Dialog
    public static Task ShowRawProfileEditorDialogAsync(XamlRoot? xamlRoot, DartController ctrl, string profileId) =>
        RunDialogAsync(xamlRoot, async root =>
        {
            var isEn = ctrl.Store.CurrentLanguage == "en";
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
            var err = MakeErrorBar();

            var dlg = UiKit.CreateDialog(root, isEn ? $"Edit Content · {sub.Name}" : $"编辑配置内容 · {sub.Name}");
            dlg.Resources["ContentDialogMaxWidth"] = 700.0;
            dlg.Content = new StackPanel { Spacing = 10, Width = Math.Clamp(root.Size.Width - 120, 440, 620), Children = { hint, editor, err } };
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
                    ShowDialogError(err, ex.Message);
                }
                finally { d.Complete(); }
            };

            await ShowDialogSerializedAsync(dlg);
        });

    // 3b. Edit Subscription Metadata Dialog
    public static Task<bool> ShowProfileMetadataDialogAsync(XamlRoot? xamlRoot, DartController ctrl, SubscriptionMetadata sub) =>
        RunDialogAsync(xamlRoot, false, async root =>
        {
            var lang = ctrl.Store.CurrentLanguage;
            var isEn = lang == "en";
            var nameBox = new TextBox { Header = isEn ? "Profile Name" : "配置名称", Text = sub.Name };
            var urlBox = new TextBox { Header = isEn ? "Subscription URL" : "订阅更新地址", Text = sub.Url };
            var autoCombo = new ComboBox { Header = isEn ? "Auto-Update Interval" : "自动更新周期", HorizontalAlignment = HorizontalAlignment.Stretch };
            (int Mins, string Zh, string En)[] intervals =
                [(0, "关闭", "Off"), (30, "30 分钟", "30 min"), (60, "1 小时", "1 h"), (180, "3 小时", "3 h"), (360, "6 小时", "6 h"), (720, "12 小时", "12 h"), (1440, "24 小时", "24 h")];
            var selIdx = 0;
            for (var i = 0; i < intervals.Length; i++)
            {
                autoCombo.Items.Add(new ComboBoxItem { Content = isEn ? intervals[i].En : intervals[i].Zh, Tag = intervals[i].Mins });
                if (intervals[i].Mins == sub.AutoUpdateMinutes) selIdx = i;
            }
            autoCombo.SelectedIndex = selIdx;

            var viaProxySwitch = new ToggleSwitch
            {
                Header = I18n.T("subs.viaProxy", lang),
                OnContent = isEn ? "On" : "开启",
                OffContent = isEn ? "Off" : "关闭",
                IsOn = sub.UpdateViaProxy
            };

            var dlg = UiKit.CreateDialog(root, isEn ? "Edit Subscription" : "编辑配置属性");
            dlg.Content = UiKit.VStack(12, nameBox, urlBox, autoCombo, viaProxySwitch);
            ((StackPanel)dlg.Content).MinWidth = 420;
            dlg.PrimaryButtonText = isEn ? "Save" : "保存";
            dlg.CloseButtonText = isEn ? "Cancel" : "取消";
            dlg.DefaultButton = ContentDialogButton.Primary;
            if (await ShowDialogSerializedAsync(dlg) != ContentDialogResult.Primary) return false;

            ctrl.Store.UpdateSubscriptionMetadata(sub.Id, e =>
            {
                e.Name = string.IsNullOrWhiteSpace(nameBox.Text) ? e.Name : nameBox.Text.Trim();
                e.Url = urlBox.Text.Trim();
                e.AutoUpdateMinutes = (autoCombo.SelectedItem as ComboBoxItem)?.Tag is int m ? m : 0;
                e.UpdateViaProxy = viaProxySwitch.IsOn;
            });
            ctrl.RaiseStateChanged();
            return true;
        });

    // 4. Custom Fallback Primary & Backup Order Dialog
    public static Task<bool> ShowFallbackConfigDialogAsync(XamlRoot? xamlRoot, DartController ctrl, string lang) =>
        RunDialogAsync(xamlRoot, false, async root =>
        {
            var isEn = lang == "en";
            var profile = ctrl.GetEffectiveActiveProfile();
            if (profile == null || string.IsNullOrWhiteSpace(ctrl.Store.ActiveSubId))
            {
                ctrl.RaiseToast(isEn ? "Add and select a subscription profile first." : "请先导入并启用一个订阅配置。", true);
                return false;
            }

            var activeCoreType = ctrl.Store.CurrentCoreType;
            var seenCandidateNames = new HashSet<string>(StringComparer.Ordinal);
            var candidates = new List<(ProxyNode Node, string CleanName, string Region)>();
            var candidateByName = new Dictionary<string, (ProxyNode Node, string CleanName, string Region)>(StringComparer.Ordinal);
            foreach (var n in profile.Nodes)
            {
                if (n == null || string.IsNullOrWhiteSpace(n.Name)) continue;
                if (PolicyGroupNormalizer.IsInfoPseudoNodeName(n.Name)) continue;
                if (!CoreConfigBuilder.IsNodeSupportedByCore(n, activeCoreType, out _)) continue;
                if (!seenCandidateNames.Add(n.Name)) continue;
                var entry = (n, UiKit.StripLeadingFlagRunes(n.Name), NodeRegionDetector.DetectRegion(n));
                candidates.Add(entry);
                candidateByName[n.Name] = entry;
            }

            var hadCustom = profile.FallbackNodes is { Count: > 0 };
            var selectedNodes = new List<(ProxyNode Node, string CleanName, string Region)>();
            foreach (var resolvedName in CoreConfigBuilder.ResolveCustomFallbackNames(profile, activeCoreType))
            {
                if (candidateByName.TryGetValue(resolvedName, out var entry))
                    selectedNodes.Add(entry);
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
            var selectedHeaderText = new TextBlock { FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = UiKit.PrimaryTextBrush(), VerticalAlignment = VerticalAlignment.Center };
            var selectedHintText = new TextBlock { FontSize = 11.5, Foreground = UiKit.SubtleTextBrush(), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(selectedHeaderText, 0);
            Grid.SetColumn(selectedHintText, 1);
            selectedHeaderRow.Children.Add(selectedHeaderText);
            selectedHeaderRow.Children.Add(selectedHintText);
            rootStack.Children.Add(selectedHeaderRow);

            var selectedStack = new StackPanel { Spacing = 4 };
            rootStack.Children.Add(UiKit.MakePanel(MakeDialogScroll(selectedStack, maxHeight: 190), new Thickness(6)));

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
            rootStack.Children.Add(UiKit.MakePanel(MakeDialogScroll(availStack, maxHeight: 200), new Thickness(6)));

            var errBar = MakeErrorBar();
            rootStack.Children.Add(errBar);

            var dlg = UiKit.CreateDialog(root, isEn ? "Configure Fallback Priority" : "配置 Fallback 主备顺序");
            dlg.Resources["ContentDialogMaxWidth"] = 560.0;
            dlg.Content = rootStack;
            dlg.PrimaryButtonText = isEn ? "Save" : "保存";
            dlg.SecondaryButtonText = isEn ? "Reset Default" : "恢复默认";
            dlg.CloseButtonText = isEn ? "Cancel" : "取消";
            dlg.DefaultButton = ContentDialogButton.Primary;

            var selectedSet = new HashSet<string>(StringComparer.Ordinal);
            foreach (var s in selectedNodes) selectedSet.Add(s.Node.Name);

            void RenderAvailable()
            {
                var q = searchBox.Text.Trim();
                var filtered = new List<(ProxyNode Node, string CleanName, string Region)>();
                foreach (var c in candidates)
                {
                    if (selectedSet.Contains(c.Node.Name)) continue;
                    if (!string.IsNullOrEmpty(q) &&
                        !c.Node.Name.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                        !c.Region.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                        !c.Node.Type.Contains(q, StringComparison.OrdinalIgnoreCase))
                        continue;
                    filtered.Add(c);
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
                    var row = new Grid { ColumnSpacing = 6 };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    var regBadge = UiKit.MakeBadge(cand.Region == "ZZ" ? "NET" : cand.Region, "neutral");
                    var nameTxt = new TextBlock
                    {
                        Text = cand.CleanName,
                        FontSize = 12.5,
                        Foreground = UiKit.PrimaryTextBrush(),
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    var protoBadge = UiKit.MakeBadge(cand.Node.Type.ToUpperInvariant(), "indigo");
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
                    ToolTipService.SetToolTip(addBtn, isEn ? $"Add {cand.CleanName}" : $"添加 {cand.CleanName}");
                    addBtn.Click += (_, _) =>
                    {
                        if (selectedNodes.Count >= 64) return;
                        selectedNodes.Add(cand);
                        selectedSet.Add(cand.Node.Name);
                        RenderSelected();
                        RenderAvailable();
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

            void RenderSelected()
            {
                dlg.IsSecondaryButtonEnabled = selectedNodes.Count > 0 || hadCustom;
                selectedHeaderText.Text = isEn ? $"Selected Order ({selectedNodes.Count})" : $"已选主备顺序（{selectedNodes.Count}）";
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
                    return;
                }

                for (var i = 0; i < selectedNodes.Count; i++)
                {
                    var idx = i;
                    var item = selectedNodes[i];
                    var row = new Grid { ColumnSpacing = 6, Padding = new Thickness(8, 5, 6, 5) };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    var roleBadge = UiKit.MakeBadge(
                        idx == 0 ? (isEn ? "Primary #1" : "主力 #1") : (isEn ? $"Backup #{idx + 1}" : $"备用 #{idx + 1}"),
                        idx == 0 ? "pass" : "neutral");
                    var regBadge = UiKit.MakeBadge(item.Region == "ZZ" ? "NET" : item.Region, "neutral");
                    var nameTxt = new TextBlock
                    {
                        Text = item.CleanName,
                        FontSize = 12.5,
                        FontWeight = idx == 0 ? FontWeights.SemiBold : FontWeights.Normal,
                        Foreground = UiKit.PrimaryTextBrush(),
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    ToolTipService.SetToolTip(nameTxt, item.CleanName);

                    var upBtn = MakeSmallIconButton("\uE74A", isEn ? "Move up" : "上移", idx > 0, () =>
                    {
                        if (idx <= 0 || idx >= selectedNodes.Count) return;
                        (selectedNodes[idx - 1], selectedNodes[idx]) = (selectedNodes[idx], selectedNodes[idx - 1]);
                        RenderSelected();
                    });
                    var downBtn = MakeSmallIconButton("\uE74B", isEn ? "Move down" : "下移", idx < selectedNodes.Count - 1, () =>
                    {
                        if (idx < 0 || idx >= selectedNodes.Count - 1) return;
                        (selectedNodes[idx + 1], selectedNodes[idx]) = (selectedNodes[idx], selectedNodes[idx + 1]);
                        RenderSelected();
                    });
                    var delBtn = MakeSmallIconButton("\uE711", isEn ? "Remove" : "移除", true, () =>
                    {
                        if (idx < 0 || idx >= selectedNodes.Count) return;
                        selectedSet.Remove(selectedNodes[idx].Node.Name);
                        selectedNodes.RemoveAt(idx);
                        RenderSelected();
                        RenderAvailable();
                    });

                    var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center, Children = { upBtn, downBtn, delBtn } };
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

            searchBox.TextChanged += (_, _) => RenderAvailable();
            RenderSelected();
            RenderAvailable();

            var saved = false;
            dlg.PrimaryButtonClick += async (_, e) =>
            {
                var d = e.GetDeferral();
                try
                {
                    var entries = selectedNodes
                        .Select(n => new FallbackNodeEntry { Name = n.Node.Name, Fingerprint = Fingerprints.NodeFingerprint(n.Node) })
                        .ToList();
                    var appliedLive = await ctrl.SetActiveProfileFallbackNodesAsync(entries);
                    saved = true;
                    ctrl.RaiseToast(entries.Count == 0
                        ? (isEn ? "Reset Fallback to default (all available nodes)." : "已恢复 Fallback 默认策略（全部可用节点）。")
                        : (appliedLive
                            ? (isEn ? $"Saved {entries.Count} Fallback node(s) and applied." : $"已保存 Fallback 主备顺序（{entries.Count} 个节点）并立即生效。")
                            : (isEn ? $"Saved {entries.Count} Fallback node(s); applies when Fallback is active." : $"已保存 Fallback 主备顺序（{entries.Count} 个节点），切换至 Fallback 时生效。")),
                        false);
                }
                catch (Exception ex)
                {
                    e.Cancel = true;
                    ShowDialogError(errBar, ex.Message);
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
                    ctrl.RaiseToast(isEn ? "Reset Fallback to default (all available nodes)." : "已恢复 Fallback 默认策略（全部可用节点）。", false);
                }
                catch (Exception ex)
                {
                    e.Cancel = true;
                    ShowDialogError(errBar, ex.Message);
                }
                finally { d.Complete(); }
            };

            await ShowDialogSerializedAsync(dlg);
            return saved;
        });

    // 5. Add / Edit Standalone Custom Node Dialog (Manual Form + Batch Link/Proxy Import)
    public static Task<bool> ShowCustomNodeDialogAsync(
        XamlRoot? xamlRoot,
        DartController ctrl,
        CustomNodeRecord? existing = null) =>
        RunDialogAsync(xamlRoot, false, async root =>
        {
            var isEn = string.Equals(ctrl.Store.CurrentLanguage, "en", StringComparison.OrdinalIgnoreCase);
            var isEdit = existing != null;
            var saved = false;
            var activeCore = AppConstants.NormalizeCoreType(ctrl.Store.CurrentCoreType);

            (string Key, string Label)[] protoOptions =
            [
                ("socks5", "SOCKS5"), ("http", "HTTP / HTTPS"), ("ss", "Shadowsocks (SS)"),
                ("vless", "VLESS"), ("vmess", "VMess"), ("trojan", "Trojan"),
                ("hysteria2", "Hysteria2"), ("anytls", "AnyTLS"), ("tuic", "TUIC v5")
            ];
            (string Key, string Label)[] ssCiphers =
            [
                ("2022-blake3-aes-128-gcm", "2022-blake3-aes-128-gcm"),
                ("2022-blake3-aes-256-gcm", "2022-blake3-aes-256-gcm"),
                ("2022-blake3-chacha20-poly1305", "2022-blake3-chacha20-poly1305"),
                ("aes-256-gcm", "aes-256-gcm"),
                ("aes-128-gcm", "aes-128-gcm"),
                ("chacha20-ietf-poly1305", "chacha20-ietf-poly1305")
            ];
            (string Key, string Label)[] netOptions = [("tcp", "TCP"), ("ws", "WebSocket (ws)"), ("grpc", "gRPC")];

            static TextBox Box(string hdr, string val = "", string ph = "") => new() { Header = hdr, Text = val, PlaceholderText = ph };
            static string? TrimOrNull(TextBox b) => string.IsNullOrWhiteSpace(b.Text) ? null : b.Text.Trim();
            static void SetVis(UIElement el, bool vis) => el.Visibility = vis ? Visibility.Visible : Visibility.Collapsed;
            static string SelectedTag(ComboBox cb, string fallback) => (cb.SelectedItem as ComboBoxItem)?.Tag as string ?? fallback;
            ToggleSwitch MakeSwitch(string hdr, bool isOn, string onZh = "开启", string offZh = "关闭", string onEn = "On", string offEn = "Off") =>
                new() { Header = hdr, IsOn = isOn, MinWidth = 0, OnContent = isEn ? onEn : onZh, OffContent = isEn ? offEn : offZh };
            static ComboBox MakeCombo(string hdr, (string Key, string Label)[] opts, string initKey, bool allowCustom = false)
            {
                var cb = new ComboBox { Header = hdr, HorizontalAlignment = HorizontalAlignment.Stretch };
                var sel = -1;
                for (var i = 0; i < opts.Length; i++)
                {
                    cb.Items.Add(new ComboBoxItem { Content = opts[i].Label, Tag = opts[i].Key });
                    if (sel < 0 && string.Equals(opts[i].Key, initKey, StringComparison.OrdinalIgnoreCase)) sel = i;
                }
                if (sel < 0 && allowCustom && !string.IsNullOrWhiteSpace(initKey))
                {
                    cb.Items.Add(new ComboBoxItem { Content = initKey, Tag = initKey });
                    sel = cb.Items.Count - 1;
                }
                cb.SelectedIndex = Math.Max(0, sel);
                return cb;
            }
            static void SelectComboTag(ComboBox cb, string key, bool allowCustom = false, bool fallbackFirst = false)
            {
                for (var i = 0; i < cb.Items.Count; i++)
                {
                    if (cb.Items[i] is ComboBoxItem ci && string.Equals(ci.Tag as string, key, StringComparison.OrdinalIgnoreCase))
                    {
                        cb.SelectedIndex = i;
                        return;
                    }
                }
                if (allowCustom && !string.IsNullOrWhiteSpace(key))
                {
                    cb.Items.Add(new ComboBoxItem { Content = key, Tag = key });
                    cb.SelectedIndex = cb.Items.Count - 1;
                }
                else if (fallbackFirst && cb.Items.Count > 0) cb.SelectedIndex = 0;
            }
            static async Task<string?> ReadClipAsync()
            {
                try
                {
                    var pkg = Clipboard.GetContent();
                    return pkg.Contains(StandardDataFormats.Text) && (await pkg.GetTextAsync()) is { Length: > 0 } t ? t : null;
                }
                catch { return null; }
            }

            var en = existing?.Node;
            var initNet = string.IsNullOrWhiteSpace(en?.Network) ? "tcp" : en!.Network!.ToLowerInvariant();
            var nameBox = Box(isEn ? "Node Name" : "节点名称", en?.Name ?? "");
            var protoCombo = MakeCombo(isEn ? "Protocol" : "代理协议", protoOptions, en != null ? CoreConfigBuilder.NormalizeProxyType(en) : "socks5");
            var serverBox = Box(isEn ? "Server Address" : "服务器地址（IP 或域名）", en?.Server ?? "", "1.2.3.4 / node.example.com");
            var portBox = Box(isEn ? "Port" : "端口", en is { Port: > 0 } ? en.Port.ToString() : "1080", "1080");
            var hostPortGrid = UiKit.Cols("3*,1.2*", 8, serverBox, portBox);

            var userBox = Box(isEn ? "Username (optional)" : "用户名（可选）", en?.Username ?? "");
            var passBox = Box(isEn ? "Password" : "密码", en?.Password ?? "");
            var uuidBox = Box("UUID", en?.Uuid ?? "", "xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx");
            var cipherCombo = MakeCombo(isEn ? "Encryption Cipher" : "加密方式", ssCiphers, string.IsNullOrWhiteSpace(en?.Cipher) ? "aes-256-gcm" : en!.Cipher!, allowCustom: true);
            var obfsPassBox = Box(isEn ? "Salamander Obfs Password (optional)" : "Salamander 混淆密码（可选）", en?.ObfsPassword ?? "");

            var netCombo = MakeCombo(isEn ? "Transport" : "传输协议", netOptions, initNet);
            var pathBox = Box(isEn ? "WS Path / gRPC ServiceName" : "WS 路径 / gRPC 服务名", initNet == "grpc" ? (en?.GrpcOpts?.ServiceName ?? "") : (en?.WsOpts?.Path ?? ""), "/ws");
            var transportGrid = UiKit.Cols("1*,1.4*", 8, netCombo, pathBox);

            var flowBox = Box(isEn ? "Flow (optional)" : "流控 Flow（可选）", en?.Flow ?? "", "xtls-rprx-vision");
            var realityPkBox = Box("REALITY Public Key (optional)", en?.Reality?.PublicKey ?? "");
            var realitySidBox = Box("REALITY Short ID (optional)", en?.Reality?.ShortId ?? "");
            var realityGrid = UiKit.Cols("1.6*,1*", 8, realityPkBox, realitySidBox);

            var tlsSwitch = MakeSwitch(isEn ? "Enable TLS / HTTPS" : "启用 TLS / HTTPS", en?.Tls == true);
            var sniBox = Box(isEn ? "SNI / ServerName (optional)" : "SNI 伪装域名（可选）", en?.Servername ?? "");
            var skipCertSwitch = MakeSwitch(isEn ? "Skip Cert Verify" : "跳过证书验证", en?.SkipCertVerify == true, "跳过", "严格", "Yes", "No");
            var udpSwitch = MakeSwitch(isEn ? "UDP Relay" : "允许 UDP 转发", en?.Udp ?? true);
            var switchesRow = UiKit.HStack(16, tlsSwitch, skipCertSwitch, udpSwitch);

            var compatHint = new TextBlock
            {
                FontSize = 11.5,
                Foreground = UiKit.BrushOf(UiKit.AccessibleWarningColor()),
                TextWrapping = TextWrapping.Wrap,
                Visibility = Visibility.Collapsed
            };

            void UpdateFormVisibility()
            {
                var p = SelectedTag(protoCombo, "socks5");
                var isSocksHttp = p is "socks5" or "http";
                var isVless = p == "vless";
                var hasTransport = p is "vless" or "vmess" or "trojan";
                var hasOptionalTls = p is "http" or "vless" or "vmess";
                var showTlsFields = p is "trojan" or "hysteria2" or "anytls" or "tuic" || (hasOptionalTls && tlsSwitch.IsOn);

                SetVis(userBox, isSocksHttp);
                SetVis(passBox, p is not ("vless" or "vmess"));
                passBox.Header = isSocksHttp ? (isEn ? "Password (optional)" : "密码（可选）") : (isEn ? "Password" : "密码");
                SetVis(uuidBox, p is "vless" or "vmess" or "tuic");
                SetVis(cipherCombo, p == "ss");
                SetVis(obfsPassBox, p == "hysteria2");
                SetVis(transportGrid, hasTransport);
                var net = SelectedTag(netCombo, "tcp");
                SetVis(pathBox, hasTransport && net != "tcp");
                pathBox.Header = net == "grpc" ? (isEn ? "gRPC Service Name" : "gRPC 服务名") : (isEn ? "WebSocket Path" : "WebSocket 路径");
                SetVis(flowBox, isVless);
                SetVis(realityGrid, isVless);
                SetVis(tlsSwitch, hasOptionalTls);
                SetVis(sniBox, showTlsFields);
                SetVis(skipCertSwitch, showTlsFields);
                SetVis(udpSwitch, p != "http");

                var showCompat = activeCore == AppConstants.CoreTypeFletch && isVless &&
                    (!string.IsNullOrWhiteSpace(flowBox.Text) || !string.IsNullOrWhiteSpace(realityPkBox.Text));
                if (showCompat)
                    compatHint.Text = isEn ? "Note: VLESS Reality / Vision is only active when using the Mihomo core." : "提示：VLESS Reality / Vision 仅在切换至 Mihomo 内核后生效。";
                SetVis(compatHint, showCompat);
            }

            void PopulateFormFromNode(ProxyNode n, bool useNodeName)
            {
                if (useNodeName && !string.IsNullOrWhiteSpace(n.Name)) nameBox.Text = n.Name;
                SelectComboTag(protoCombo, CoreConfigBuilder.NormalizeProxyType(n));
                serverBox.Text = n.Server ?? "";
                portBox.Text = n.Port > 0 ? n.Port.ToString() : "";
                userBox.Text = n.Username ?? "";
                passBox.Text = n.Password ?? "";
                uuidBox.Text = n.Uuid ?? "";
                if (!string.IsNullOrWhiteSpace(n.Cipher)) SelectComboTag(cipherCombo, n.Cipher, allowCustom: true);
                obfsPassBox.Text = n.ObfsPassword ?? "";
                var net = string.IsNullOrWhiteSpace(n.Network) ? "tcp" : n.Network.ToLowerInvariant();
                SelectComboTag(netCombo, net, fallbackFirst: true);
                pathBox.Text = net == "grpc" ? (n.GrpcOpts?.ServiceName ?? "") : (n.WsOpts?.Path ?? "");
                flowBox.Text = n.Flow ?? "";
                realityPkBox.Text = n.Reality?.PublicKey ?? "";
                realitySidBox.Text = n.Reality?.ShortId ?? "";
                tlsSwitch.IsOn = n.Tls == true;
                sniBox.Text = n.Servername ?? "";
                skipCertSwitch.IsOn = n.SkipCertVerify == true;
                udpSwitch.IsOn = n.Udp ?? true;
                UpdateFormVisibility();
            }

            protoCombo.SelectionChanged += (_, _) => UpdateFormVisibility();
            netCombo.SelectionChanged += (_, _) => UpdateFormVisibility();
            tlsSwitch.Toggled += (_, _) => UpdateFormVisibility();
            flowBox.TextChanged += (_, _) => UpdateFormVisibility();
            realityPkBox.TextChanged += (_, _) => UpdateFormVisibility();

            var fillClipBtn = new Button
            {
                Content = UiKit.HStack(6, UiKit.FluentIcon("\uE77F", 13), UiKit.Txt(isEn ? "Fill from Clipboard" : "从剪贴板识别填入", 12)),
                CornerRadius = new CornerRadius(6),
                HorizontalAlignment = HorizontalAlignment.Left
            };
            var formStack = UiKit.VStack(10,
                nameBox, protoCombo, hostPortGrid, cipherCombo, uuidBox, userBox, passBox, obfsPassBox,
                transportGrid, flowBox, realityGrid, switchesRow, sniBox, compatHint);
            if (!isEdit) formStack.Children.Insert(0, fillClipBtn);
            UpdateFormVisibility();

            // Lazy-built Batch / Share-Link Import Pane (only created when switching to batch tab)
            ComboBox? batchProtoCombo = null;
            TextBox? batchBox = null;
            Grid? batchPane = null;

            var errBar = MakeErrorBar();
            void ClearErr() { errBar.IsOpen = false; errBar.Visibility = Visibility.Collapsed; }
            fillClipBtn.Click += async (_, _) =>
            {
                if (await ReadClipAsync() is not { } clip) return;
                var parsed = ShareLinkParser.ParseCustomNodeBatchInput(clip, "socks5");
                if (parsed.Count > 0)
                {
                    ClearErr();
                    var hasExplicitName = clip.Contains('#') || clip.Contains("name:", StringComparison.OrdinalIgnoreCase);
                    PopulateFormFromNode(parsed[0], hasExplicitName);
                }
                else ShowDialogError(errBar, isEn ? "Clipboard does not contain a recognized proxy link or host:port." : "剪贴板中未识别到有效的节点链接或代理地址。");
            };

            var isBatchMode = false;
            var body = new StackPanel { Spacing = 10, Width = Math.Clamp(root.Size.Width - 120, 360, 456) };
            var dlg = UiKit.CreateDialog(root, isEdit ? (isEn ? "Edit Local Node" : "编辑本地节点") : (isEn ? "Add Local Node" : "添加本地节点"));
            dlg.Resources["ContentDialogMaxWidth"] = 548.0;
            dlg.PrimaryButtonText = isEdit ? (isEn ? "Save" : "保存") : (isEn ? "Add" : "添加");
            dlg.CloseButtonText = isEn ? "Cancel" : "取消";
            dlg.DefaultButton = ContentDialogButton.Primary;

            Grid EnsureBatchPane()
            {
                if (batchPane != null) return batchPane;
                batchProtoCombo = MakeCombo(
                    isEn ? "Default protocol for bare host:port:user:pass lines" : "纯 host:port:user:pass 格式的默认协议",
                    [("socks5", "SOCKS5"), ("http", "HTTP")], "socks5");
                batchBox = new TextBox
                {
                    Header = isEn ? "Share Links, Proxy Strings, or YAML proxies:" : "分享链接、代理串或 YAML 节点列表（每行一条）",
                    PlaceholderText = "socks5://user:pass@1.2.3.4:1080\nhttp://user:pass@1.2.3.4:8080\n1.2.3.4:1080:user:pass\nvless://...\nss://...\nhy2://...",
                    AcceptsReturn = true, MinHeight = 180, VerticalAlignment = VerticalAlignment.Stretch,
                    TextWrapping = TextWrapping.NoWrap, FontFamily = UiKit.MonoFontFamily, FontSize = 12
                };
                ScrollViewer.SetHorizontalScrollBarVisibility(batchBox, ScrollBarVisibility.Auto);
                ScrollViewer.SetVerticalScrollBarVisibility(batchBox, ScrollBarVisibility.Auto);
                var batchPasteBtn = new Button
                {
                    Content = UiKit.HStack(6, UiKit.FluentIcon("\uE77F", 13), UiKit.Txt(isEn ? "Paste from Clipboard" : "粘贴剪贴板", 12)),
                    CornerRadius = new CornerRadius(6)
                };
                batchPasteBtn.Click += async (_, _) =>
                {
                    if (await ReadClipAsync() is { } clip)
                        batchBox.Text = string.IsNullOrWhiteSpace(batchBox.Text) ? clip.Trim() : $"{batchBox.Text.TrimEnd()}\n{clip.Trim()}";
                };
                batchPane = new Grid { RowSpacing = 10 };
                batchPane.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                batchPane.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                batchPane.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                Grid.SetRow(batchProtoCombo, 0);
                Grid.SetRow(batchPasteBtn, 1);
                Grid.SetRow(batchBox, 2);
                batchPane.Children.Add(batchProtoCombo);
                batchPane.Children.Add(batchPasteBtn);
                batchPane.Children.Add(batchBox);
                return batchPane;
            }

            if (!isEdit)
            {
                var (paneFrame, navPane) = UiKit.CreateSubTabFrame(formStack, 0);
                var (modeBar, _, _, _) = CreateDialogSelectorBar(
                    [(isEn ? "Manual Form" : "手动填写", "\uE70F"),
                     (isEn ? "Link / Batch Import" : "链接 / 批量导入", "\uE71B")],
                    idx =>
                    {
                        var prevFormH = !isBatchMode ? formStack.ActualHeight : 0;
                        isBatchMode = idx == 1;
                        if (isBatchMode)
                        {
                            var pane = EnsureBatchPane();
                            if (prevFormH > 220) pane.Height = prevFormH;
                            navPane(pane, idx, false);
                        }
                        else
                        {
                            navPane(formStack, idx, false);
                        }
                        dlg.PrimaryButtonText = isBatchMode ? (isEn ? "Import" : "导入") : (isEn ? "Add" : "添加");
                        ClearErr();
                    });
                body.Children.Add(modeBar);
                body.Children.Add(paneFrame);
            }
            else
            {
                body.Children.Add(formStack);
            }

            body.Children.Add(errBar);
            dlg.Content = body;

            dlg.PrimaryButtonClick += async (_, e) =>
            {
                var d = e.GetDeferral();
                try
                {
                    ClearErr();
                    if (isBatchMode)
                    {
                        var imported = await ctrl.ImportCustomNodesAsync(batchBox?.Text ?? "", batchProtoCombo != null ? SelectedTag(batchProtoCombo, "socks5") : "socks5");
                        saved = true;
                        ctrl.RaiseToast(isEn ? $"Imported {imported.Count} local node(s)." : $"已导入 {imported.Count} 个本地节点。", false);
                        return;
                    }

                    var name = nameBox.Text.Trim();
                    if (string.IsNullOrEmpty(name))
                        throw new ArgumentException(isEn ? "Please enter a node name." : "请填写节点名称。");

                    var p = SelectedTag(protoCombo, "socks5");
                    var server = serverBox.Text.Trim();
                    if (string.IsNullOrEmpty(server))
                        throw new ArgumentException(isEn ? "Please enter a server address." : "请填写服务器地址。");
                    if (!int.TryParse(portBox.Text.Trim(), out var port) || port is < 1 or > 65535)
                        throw new ArgumentException(isEn ? "Port must be between 1 and 65535." : "端口必须在 1 到 65535 之间。");

                    var node = new ProxyNode { Name = name, Type = p, Server = server, Port = port, RawProxy = null };
                    switch (p)
                    {
                        case "socks5" or "http":
                            node.Username = TrimOrNull(userBox);
                            node.Password = string.IsNullOrWhiteSpace(passBox.Text) ? null : passBox.Text;
                            if (p == "socks5") node.Udp = udpSwitch.IsOn; else node.Tls = tlsSwitch.IsOn;
                            break;
                        case "ss":
                            node.Cipher = SelectedTag(cipherCombo, "aes-256-gcm");
                            node.Password = passBox.Text.Trim();
                            if (string.IsNullOrEmpty(node.Password))
                                throw new ArgumentException(isEn ? "Please enter the Shadowsocks password." : "请填写 Shadowsocks 密码。");
                            node.Udp = udpSwitch.IsOn;
                            break;
                        case "vless" or "vmess":
                            node.Uuid = uuidBox.Text.Trim();
                            if (string.IsNullOrEmpty(node.Uuid))
                                throw new ArgumentException(isEn ? "Please enter a UUID." : "请填写 UUID。");
                            if (p == "vmess") { node.Cipher = "auto"; node.AlterId = 0; }
                            else
                            {
                                node.Flow = TrimOrNull(flowBox);
                                var rpk = TrimOrNull(realityPkBox);
                                var rsid = TrimOrNull(realitySidBox);
                                if (rpk != null || rsid != null) node.Reality = new RealityOptions { PublicKey = rpk, ShortId = rsid };
                            }
                            node.Tls = tlsSwitch.IsOn || node.Reality != null;
                            node.Udp = udpSwitch.IsOn;
                            break;
                        case "trojan" or "hysteria2" or "anytls":
                            node.Password = passBox.Text.Trim();
                            if (string.IsNullOrEmpty(node.Password))
                                throw new ArgumentException(isEn ? "Please enter a password." : "请填写密码。");
                            node.Tls = true;
                            node.Udp = udpSwitch.IsOn;
                            if (p == "hysteria2" && TrimOrNull(obfsPassBox) is { } obfs) { node.Obfs = "salamander"; node.ObfsPassword = obfs; }
                            break;
                        case "tuic":
                            node.Uuid = uuidBox.Text.Trim();
                            node.Password = passBox.Text.Trim();
                            if (string.IsNullOrEmpty(node.Uuid))
                                throw new ArgumentException(isEn ? "Please enter a UUID." : "请填写 UUID。");
                            node.Tls = true;
                            node.Udp = udpSwitch.IsOn;
                            break;
                    }

                    if (p is "vless" or "vmess" or "trojan")
                    {
                        var net = SelectedTag(netCombo, "tcp");
                        node.Network = net;
                        var path = pathBox.Text.Trim();
                        if (net == "ws") node.WsOpts = new WsOptions { Path = string.IsNullOrEmpty(path) ? "/" : path };
                        else if (net == "grpc" && !string.IsNullOrEmpty(path)) node.GrpcOpts = new GrpcOptions { ServiceName = path };
                    }
                    if (node.Tls == true)
                    {
                        node.Servername = TrimOrNull(sniBox);
                        node.SkipCertVerify = skipCertSwitch.IsOn ? true : null;
                    }

                    var res = await ctrl.SaveCustomNodeAsync(new CustomNodeRecord { Id = existing?.Id ?? "", Enabled = existing?.Enabled ?? true, Node = node });
                    saved = true;
                    ctrl.RaiseToast(isEdit
                        ? (isEn ? $"Updated local node '{res.Node.Name}'." : $"已更新本地节点「{res.Node.Name}」。")
                        : (isEn ? $"Added local node '{res.Node.Name}'." : $"已添加本地节点「{res.Node.Name}」。"), false);
                }
                catch (Exception ex) { e.Cancel = true; ShowDialogError(errBar, ex.Message); }
                finally { d.Complete(); }
            };

            await ShowDialogSerializedAsync(dlg);
            return saved;
        });
}
