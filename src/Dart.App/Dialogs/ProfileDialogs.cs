using Dart.App.Helpers;
using Dart.Core.Converter;
using Dart.Core.Localization;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Runtime;
using Dart.Core.Serialization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using static Dart.App.Helpers.UiKit;
using static Microsoft.UI.Xaml.Visibility;
using HAlign = Microsoft.UI.Xaml.HorizontalAlignment;

namespace Dart.App.Dialogs;

public static partial class AppDialogs {
    // ==================== PROFILES, MAIN CONFIG, FALLBACK & SMART REGIONS ====================
    private sealed partial class FallbackAvailRowControl : Button {
        private readonly BadgeSlot _region = new("", "neutral"), _proto = new("", "indigo");
        private readonly TextBlock _name = Txt(size: 12.5, ellipsis: true);
        private FallbackItem _entry;
        private bool _hasEntry;
        public FallbackAvailRowControl(Action<FallbackItem> onAdd) {
            HorizontalAlignment = HorizontalContentAlignment = HAlign.Stretch;
            (Padding, CornerRadius, BorderThickness) = (new(8, 5, 8, 5), new(6), new(0));
            Background = BrushOf(Microsoft.UI.Colors.Transparent);
            var addIcon = FluentIcon("\uE710", 12); addIcon.Foreground = BrushOf(AccessibleAccentColor());
            Content = Cols("Auto,1*,Auto,Auto", 6, _region, _name, _proto, addIcon);
            Click += (_, _) => { if (_hasEntry) onAdd(_entry); };
        }
        public void Bind(FallbackItem e, bool en) {
            (_entry, _hasEntry, _name.Text) = (e, true, e.CleanName);
            _region.Set(e.Region == "ZZ" ? "NET" : e.Region, "neutral");
            _proto.Set(e.Node.Type.ToUpperInvariant(), "indigo");
            SetToolTipIfChanged(this, L(en, $"Add {e.CleanName}", $"添加 {e.CleanName}"));
        }
        public void Clear() => _hasEntry = false;
    }

    private static Task<bool> ShowModalYamlEditorCoreAsync(
        DartController ctrl, string title, string initialRaw, bool en, bool applyLiveOnSave,
        string stoppedHintEn, string stoppedHintZh, Func<string, Task<string?>> onSaveAsync,
        bool allowNonYamlSubscription = false) {
        var saveText = applyLiveOnSave ? L(en, "Save & Apply", "保存并应用") : L(en, "Save", "保存");
        var hint = applyLiveOnSave
            ? L(en, "Applied on save · Ctrl+F Find · F3 Next · Ctrl+Z Undo · Ctrl+S Save",
                "保存后立即应用 · Ctrl+F 搜索 · F3 下一处 · Ctrl+Z 撤销 · Ctrl+S 保存")
            : L(en, stoppedHintEn, stoppedHintZh);
        var ownerHwnd = App.CurrentApp.MainShell is { } sh ? WinRT.Interop.WindowNative.GetWindowHandle(sh) : 0;
        return RawProfileEditorWindow.ShowModalAsync(ownerHwnd, title, initialRaw, IsDarkTheme, en, async edited => {
            try {
                var msg = await onSaveAsync(edited);
                return string.IsNullOrEmpty(msg) ? null : new YamlDiagnostic(0, 0, msg);
            } catch (OperationSupersededException) {
                return new YamlDiagnostic(0, 0, L(en, "Save was interrupted by another operation. Click Save to try again.",
                    "保存被其他操作中断，请再次点击「保存」重试。"));
            } catch (OperationRecoveryException ex) {
                return new YamlDiagnostic(0, 0, L(en, $"Apply failed and recovery is required: {ex.Message}", $"应用配置失败且需要恢复：{ex.Message}"));
            } catch (InvalidDataException ex) {
                if (YamlEditorSupport.TryExtractDiagnostic(ex, en, out var diag)) return diag;
                return new YamlDiagnostic(0, 0, L(en, $"Validation failed (not saved): {ex.Message}", $"配置校验失败（未保存）：{ex.Message}"));
            } catch (Exception ex) {
                if (applyLiveOnSave && ctrl.ConfigApplyState == RuntimeConsistencyState.RolledBack)
                    return new YamlDiagnostic(0, 0, L(en, $"Apply failed and rolled back to previous configuration: {ex.Message}",
                        $"应用失败，已自动回滚至原配置：{ex.Message}"));
                return new YamlDiagnostic(0, 0, L(en, $"Save failed: {ex.Message}", $"保存失败：{ex.Message}"));
            }
        }, saveButtonText: saveText, footerHint: hint, allowNonYamlSubscription: allowNonYamlSubscription);
    }

    public static async Task<bool> ShowRawProfileEditorDialogAsync(XamlRoot? xamlRoot, DartController ctrl, string profileId) {
        using var g = Enter(xamlRoot, ctrl, out _, out var en); if (!g.Ok) return false;
        var loaded = await Task.Run(() => (Raw: ctrl.Store.GetSubscriptionNameAndRaw(profileId),
            Meta: ctrl.Store.GetSubscriptionMetadata(profileId)));
        if (loaded.Raw == null || loaded.Meta == null || App.CurrentApp.MainShell is { IsHiddenInTray: true }) return false;
        var (subName, raw) = loaded.Raw.Value; var expectedHash = loaded.Meta.ConfigHash;
        var isActiveAndRunning = ctrl.Core.IsRunning && Eq(ctrl.Store.ActiveSubId, profileId);
        return await ShowModalYamlEditorCoreAsync(ctrl,
            L(en, $"Edit Content · {subName}", $"编辑配置内容 · {subName}"), raw, en, isActiveAndRunning,
            "Saved to disk; takes effect when core starts or profile is activated · Ctrl+S Save",
            "仅保存到本地，内核启动或启用该配置后生效 · Ctrl+S 保存",
            async edited => {
                var willApplyLive = ctrl.Core.IsRunning && Eq(ctrl.Store.ActiveSubId, profileId);
                try {
                    var upd = await ctrl.SaveRawSubscriptionContentAsync(profileId, edited, expectedConfigHash: expectedHash);
                    var dropSuffix = upd.LastDropDiagnostics is { HasDrops: true } diag
                        ? L(en, $" Skipped {diag.SkippedCount} entry(ies) ({diag.FormatReasonSummary(true)}).",
                            $" 已跳过 {diag.SkippedCount} 条（{diag.FormatReasonSummary(false)}）。")
                        : "";
                    ctrl.RaiseToast((willApplyLive
                        ? L(en, $"Saved and applied to running core ({upd.NodeCount} nodes)",
                            $"已保存并应用到运行中的内核（{upd.NodeCount} 个节点）")
                        : !ctrl.Core.IsRunning
                            ? L(en, $"Configuration saved ({upd.NodeCount} nodes); core is stopped, takes effect on next start.",
                                $"配置已保存（{upd.NodeCount} 个节点），内核停止中，下次启动后生效。")
                            : L(en, $"Configuration saved ({upd.NodeCount} nodes); takes effect when this profile is activated.",
                                $"配置已保存（{upd.NodeCount} 个节点），启用该配置后生效。")) + dropSuffix, false);
                    return null;
                } catch (ProfileVersionConflictException ex) {
                    expectedHash = ctrl.Store.GetSubscriptionMetadata(profileId)?.ConfigHash; return ex.Message;
                }
            }, allowNonYamlSubscription: true);
    }

    public static async Task<bool> ShowProfileOverrideEditorDialogAsync(XamlRoot? xamlRoot, DartController ctrl, string profileId) {
        using var g = Enter(xamlRoot, ctrl, out _, out var en); if (!g.Ok) return false;
        var loaded = await Task.Run(() => (
            Meta: ctrl.Store.GetSubscriptionMetadata(profileId),
            Initial: ctrl.GetProfileOverrideEditorContent(profileId)));
        if (loaded.Meta == null || App.CurrentApp.MainShell is { IsHiddenInTray: true }) return false;
        var subName = loaded.Meta.Name;
        var isActiveAndRunning = ctrl.Core.IsRunning && Eq(ctrl.Store.ActiveSubId, profileId);
        return await ShowModalYamlEditorCoreAsync(ctrl,
            L(en, $"Edit Override YAML · {subName}", $"编辑覆写 YAML · {subName}"), loaded.Initial, en, isActiveAndRunning,
            "Persists across subscription refreshes; takes effect when core starts or profile is activated · Ctrl+S Save",
            "订阅更新后自动保留；内核启动或启用该配置后生效 · Ctrl+S 保存",
            async edited => {
                var willApplyLive = ctrl.Core.IsRunning && Eq(ctrl.Store.ActiveSubId, profileId);
                await ctrl.SaveProfileOverrideYamlAsync(profileId, edited);
                var cleared = string.IsNullOrWhiteSpace(ctrl.Store.GetSubscriptionMetadata(profileId)?.OverrideYaml);
                ctrl.RaiseToast(cleared
                    ? (willApplyLive
                        ? L(en, "Profile override cleared and applied to running core.", "配置覆写已清除并应用到运行中的内核。")
                        : L(en, "Profile override cleared.", "配置覆写已清除。"))
                    : willApplyLive
                        ? L(en, "Profile override saved and applied to running core.", "配置覆写已保存并应用到运行中的内核。")
                        : !ctrl.Core.IsRunning
                            ? L(en, "Profile override saved; takes effect on next core start.", "配置覆写已保存，下次启动内核后生效。")
                            : L(en, "Profile override saved; takes effect when this profile is activated.", "配置覆写已保存，启用该配置后生效。"), false);
                return null;
            });
    }

    public static async Task<bool> ShowGlobalProfileMergeEditorDialogAsync(XamlRoot? xamlRoot, DartController ctrl) {
        using var g = Enter(xamlRoot, ctrl, out _, out var en); if (!g.Ok) return false;
        var initialYaml = await Task.Run(ctrl.GetGlobalProfileMergeEditorContent);
        if (App.CurrentApp.MainShell is { IsHiddenInTray: true }) return false;
        return await ShowModalYamlEditorCoreAsync(ctrl,
            L(en, "Edit Global Profile Merge · YAML", "编辑全局配置覆写 · YAML"), initialYaml, en, ctrl.Core.IsRunning,
            "Applied to all profiles before per-profile overrides · Ctrl+F Find · Ctrl+Z Undo · Ctrl+S Save",
            "应用于所有配置（先于单配置覆写生效）· Ctrl+F 搜索 · Ctrl+Z 撤销 · Ctrl+S 保存",
            async edited => {
                var willApplyLive = ctrl.Core.IsRunning;
                await ctrl.SaveGlobalProfileMergeYamlAsync(edited);
                var cleared = !ctrl.HasGlobalProfileMerge;
                ctrl.RaiseToast(cleared
                    ? (willApplyLive
                        ? L(en, "Global profile merge cleared and applied to running core.", "全局配置覆写已清除并应用到运行中的内核。")
                        : L(en, "Global profile merge cleared.", "全局配置覆写已清除。"))
                    : willApplyLive
                        ? L(en, "Global profile merge saved and applied to running core.", "全局配置覆写已保存并应用到运行中的内核。")
                        : L(en, "Global profile merge saved; takes effect on next core start.", "全局配置覆写已保存，下次启动内核后生效。"), false);
                return null;
            });
    }

    public static async Task<bool> ShowResetGlobalProfileMergeConfirmDialogAsync(XamlRoot? xamlRoot, DartController ctrl) {
        using var g = Enter(xamlRoot, ctrl, out var root, out var en); if (!g.Ok) return false;
        var errBar = MakeErrorBar();
        var msg = L(en,
            "Clear the global profile merge YAML? Per-profile overrides and raw subscriptions will remain intact.",
            "确定要清除全局配置覆写 YAML 吗？各订阅的独立覆写与原始内容将保持不变。");
        var dlg = BuildDlg(root, L(en, "Reset Global Profile Merge", "清除全局配置覆写"),
            VStack(10, Txt(msg, 13.5, wrap: true), errBar),
            pri: L(en, "Reset", "清除"), close: L(en, "Cancel", "取消"),
            minW: 400, maxW: 520, def: ContentDialogButton.Close);
        var reset = false;
        BindDeferredClick(dlg, true, async _ => {
            var willApplyLive = ctrl.Core.IsRunning;
            await ctrl.ResetGlobalProfileMergeYamlAsync();
            reset = true;
            ctrl.RaiseToast(willApplyLive
                ? L(en, "Global profile merge cleared and applied.", "已清除全局配置覆写并立即生效。")
                : L(en, "Global profile merge cleared; takes effect on next core start.",
                    "已清除全局配置覆写，下次启动内核后生效。"), false);
        }, errBar: errBar);
        await ShowDialogSerializedAsync(dlg);
        return reset;
    }

    public static async Task<bool> ShowMainConfigEditorDialogAsync(XamlRoot? xamlRoot, DartController ctrl) {
        using var g = Enter(xamlRoot, ctrl, out _, out var en); if (!g.Ok) return false;
        var initialYaml = await Task.Run(ctrl.GetMainConfigEditorContent);
        if (App.CurrentApp.MainShell is { IsHiddenInTray: true }) return false;
        return await ShowModalYamlEditorCoreAsync(ctrl,
            L(en, "Edit Main Configuration · config.yaml", "编辑主配置文件 · config.yaml"), initialYaml, en, ctrl.Core.IsRunning,
            "Saved to disk; takes effect on next core start · Ctrl+F Find · Ctrl+Z Undo · Ctrl+S Save",
            "已保存到本地，下次启动内核后生效 · Ctrl+F 搜索 · Ctrl+Z 撤销 · Ctrl+S 保存",
            async edited => {
                var willApplyLive = ctrl.Core.IsRunning;
                await ctrl.SaveMainConfigYamlAsync(edited);
                ctrl.RaiseToast(willApplyLive
                    ? L(en, "Main configuration saved and applied to running core.",
                        "主配置文件已保存并应用到运行中的内核。")
                    : L(en, "Main configuration saved; takes effect on next core start.",
                        "主配置文件已保存，下次启动内核后生效。"), false);
                return null;
            });
    }

    public static async Task<bool> ShowResetMainConfigConfirmDialogAsync(XamlRoot? xamlRoot, DartController ctrl) {
        using var g = Enter(xamlRoot, ctrl, out var root, out var en); if (!g.Ok) return false;
        var errBar = MakeErrorBar();
        var msg = L(en,
            "Reset the main configuration to Dart's default generated config? Custom YAML overrides will be cleared, "
            + "while existing ports, TUN, DNS, and routing mode settings are preserved.",
            "确定要恢复主配置文件为默认生成配置吗？这将清除自定义 YAML 覆写，并保留当前的端口、TUN、DNS 与路由模式设置。");
        var dlg = BuildDlg(root, L(en, "Reset Main Configuration", "恢复默认主配置"),
            VStack(10, Txt(msg, 13.5, wrap: true), errBar),
            pri: L(en, "Reset Default", "恢复默认"), close: L(en, "Cancel", "取消"),
            minW: 400, maxW: 520, def: ContentDialogButton.Close);
        var reset = false;
        BindDeferredClick(dlg, true, async _ => {
            var willApplyLive = ctrl.Core.IsRunning;
            await ctrl.ResetMainConfigYamlAsync();
            reset = true;
            ctrl.RaiseToast(willApplyLive
                ? L(en, "Restored default main configuration and applied.", "已恢复默认主配置并立即生效。")
                : L(en, "Restored default main configuration; takes effect on next core start.",
                    "已恢复默认主配置，下次启动内核后生效。"), false);
        }, errBar: errBar);
        await ShowDialogSerializedAsync(dlg);
        return reset;
    }

    public static async Task<bool> ShowProfileMetadataDialogAsync(XamlRoot? xamlRoot, DartController ctrl, SubscriptionMetadata sub) {
        using var g = Enter(xamlRoot, ctrl, out var root, out var en); if (!g.Ok) return false;
        var latest = ctrl.Store.GetSubscriptionMetadata(sub.Id); if (latest == null) return false;
        TextBox nameBox = MakeBox(L(en, "Profile Name", "配置名称"), latest.Name),
            urlBox = MakeBox(L(en, "Subscription URL", "订阅更新地址"), latest.Url);
        var autoCombo = MakeAutoUpdateCombo(en, L(en, "Auto-Update Interval", "自动更新周期"), latest.AutoUpdateMinutes, true);
        var viaProxy = MakeLabeledSwitch(I18n.T("subs.viaProxy", ctrl.Store.CurrentLanguage), latest.UpdateViaProxy, en);
        var errBar = MakeErrorBar();
        var dlg = BuildDlg(root, L(en, "Edit Subscription", "编辑配置属性"),
            VStack(12, nameBox, urlBox, autoCombo, viaProxy, errBar),
            pri: L(en, "Save", "保存"), close: L(en, "Cancel", "取消"), minW: 420);
        var saved = false;
        BindDeferredClick(dlg, true, async _ => {
            var cur = ctrl.Store.GetSubscriptionMetadata(latest.Id)
                ?? throw new KeyNotFoundException(L(en, "Subscription no longer exists.", "订阅配置已不存在。"));
            var nextName = string.IsNullOrWhiteSpace(nameBox.Text) ? cur.Name : nameBox.Text.Trim();
            await ctrl.UpdateSubscriptionMetadataAsync(latest.Id, nextName, urlBox.Text.Trim(), ParseIntTag(autoCombo), viaProxy.IsOn);
            saved = true;
        }, errBar: errBar);
        await ShowDialogSerializedAsync(dlg); return saved;
    }

    public static async Task<bool> ShowFallbackConfigDialogAsync(XamlRoot? xamlRoot, DartController ctrl, string lang) {
        using var g = Enter(xamlRoot, out var root); if (!g.Ok) return false;
        var en = IsEnLang(lang); string T(string e, string z) => en ? e : z;
        var profile = ctrl.GetEffectiveActiveProfile();
        if (profile == null || string.IsNullOrWhiteSpace(ctrl.Store.ActiveSubId)) {
            ctrl.RaiseToast(T("Add and select a subscription profile first.", "请先导入并启用一个订阅配置。"), true); return false;
        }
        var byName = new Dictionary<string, FallbackItem>(StringComparer.Ordinal);
        List<FallbackItem> candidates = [], selectedNodes = [], filtered = [];
        foreach (var n in profile.Nodes) {
            if (n == null || string.IsNullOrWhiteSpace(n.Name) || PolicyGroupNormalizer.IsInfoPseudoNodeName(n.Name)
                || !ProxyProtocolCatalog.IsNodeSupported(n, out _) || byName.ContainsKey(n.Name)) continue;
            candidates.Add(byName[n.Name] = new(n, StripLeadingFlagRunes(n.Name), NodeRegionDetector.DetectRegion(n)));
        }
        var hadCustom = profile.FallbackNodes is { Count: > 0 };
        foreach (var name in CoreConfigBuilder.ResolveCustomFallbackNames(profile))
            if (byName.TryGetValue(name, out var entry)) selectedNodes.Add(entry);
        var selectedSet = new HashSet<string>(selectedNodes.Select(static s => s.Node.Name), StringComparer.Ordinal);
        TextBlock selHeader = Txt(size: 13, semi: true), selHint = Txt(size: 11.5, subtle: true), availEmpty = Txt(size: 12, subtle: true);
        (availEmpty.Margin, availEmpty.Visibility) = (new(6, 10, 6, 10), Collapsed);
        var selectedStack = new StackPanel { Spacing = 4 };
        var searchBox = CreateCompactTextBox(); searchBox.PlaceholderText = T("Filter by node name or region...", "搜索节点名称或地区...");
        var boundCount = -1; Action? renderSelRef = null, renderAvailRef = null;
        var (availRepeater, availFactory) = CreatePooledRepeater(() => new FallbackAvailRowControl(cand => {
            if (selectedNodes.Count >= 64 || !selectedSet.Add(cand.Node.Name)) return;
            selectedNodes.Add(cand);
            renderSelRef?.Invoke(); renderAvailRef?.Invoke();
        }), (r, i) => { if ((uint)i < (uint)filtered.Count) r.Bind(filtered[i], en); }, r => r.Clear(), spacing: 2, maxPool: 16);
        var errBar = MakeErrorBar();
        var availHeader = Cols("Auto,1*", 8, Txt(T("Add Nodes", "添加主备节点"), 13, semi: true), searchBox);
        availHeader.Margin = new(0, 2, 0, 0);
        var dlg = BuildDlg(root, T("Configure Fallback Priority", "配置 Fallback 主备顺序"), VStack(10,
            Txt(T("Ordered by priority: fails over down the list when primary is unavailable. Leave empty to use all nodes.",
                "按优先级排序：主力节点不可用时自动按顺序切至备用节点；留空则恢复默认（使用全部可用节点）。"), 12, subtle: true, wrap: true),
            Cols("1*,Auto", 8, selHeader, selHint), MakePanel(MakeDialogScroll(selectedStack, maxH: 190), new(6)), availHeader,
            MakePanel(new Grid { Children = { MakeDialogScroll(availRepeater, maxH: 200), availEmpty } }, new(6)), errBar),
            pri: T("Save", "保存"), sec: T("Reset Default", "恢复默认"), close: T("Cancel", "取消"), minW: 460, maxW: 560);
        dlg.Closed += (_, _) => availFactory.TrimPool();
        void RenderAvailable() {
            var q = searchBox.Text.Trim(); filtered.Clear();
            static bool Has(string s, string q) => s.Contains(q, StringComparison.OrdinalIgnoreCase);
            foreach (var c in candidates)
                if (!selectedSet.Contains(c.Node.Name)
                    && (q.Length == 0 || Has(c.Node.Name, q) || Has(c.Region, q) || Has(c.Node.Type, q))) filtered.Add(c);
            availEmpty.Text = selectedSet.Count == candidates.Count && candidates.Count > 0
                ? T("All available nodes have been added.", "全部可用节点均已添加。") : T("No matching nodes.", "没有匹配的节点。");
            SetVisAll((availEmpty, filtered.Count == 0), (availRepeater, filtered.Count > 0));
            SyncRepeater(availRepeater, filtered.Count, ref boundCount,
                (el, i) => { if (el is FallbackAvailRowControl r && (uint)i < (uint)filtered.Count) r.Bind(filtered[i], en); });
        }
        void RenderSelected() {
            dlg.IsSecondaryButtonEnabled = selectedNodes.Count > 0 || hadCustom;
            selHeader.Text = T($"Selected Order ({selectedNodes.Count})", $"已选主备顺序（{selectedNodes.Count}）");
            selHint.Text = selectedNodes.Count == 1 ? T("Tip: add at least 1 backup node", "提示：建议至少再加 1 个备用节点") : "";
            selectedStack.Children.Clear();
            if (selectedNodes.Count == 0) {
                var em = Txt(T("Default mode: all available nodes in subscription order. Click any node below to customize.",
                    "当前为默认模式（按订阅顺序包含全部可用节点），点击下方节点即可开始定制主备顺序。"), 12, subtle: true, wrap: true);
                em.Margin = new(6, 10, 6, 10);
                selectedStack.Children.Add(em); return;
            }
            void Swap(int a, int b) { (selectedNodes[a], selectedNodes[b]) = (selectedNodes[b], selectedNodes[a]); RenderSelected(); }
            for (var i = 0; i < selectedNodes.Count; i++) {
                int idx = i; var item = selectedNodes[i];
                var row = Cols("Auto,Auto,1*,Auto", 6,
                    MakeBadge(idx == 0 ? T("Primary #1", "主力 #1") : T($"Backup #{idx + 1}", $"备用 #{idx + 1}"),
                        idx == 0 ? "pass" : "neutral"),
                    MakeBadge(item.Region == "ZZ" ? "NET" : item.Region, "neutral"),
                    MakeTipTxt(item.CleanName, 12.5, semi: idx == 0),
                    HStack(4, MakeSmallIconBtn("\uE74A", T("Move up", "上移"), idx > 0, () => Swap(idx - 1, idx)),
                        MakeSmallIconBtn("\uE74B", T("Move down", "下移"), idx < selectedNodes.Count - 1, () => Swap(idx, idx + 1)),
                        MakeSmallIconBtn("\uE711", T("Remove", "移除"), true, () => {
                            selectedSet.Remove(selectedNodes[idx].Node.Name); selectedNodes.RemoveAt(idx);
                            RenderSelected(); RenderAvailable();
                        })));
                row.Padding = new(8, 5, 6, 5);
                selectedStack.Children.Add(new Border {
                    CornerRadius = new(6), BorderThickness = new(1), Child = row,
                    Background = idx == 0 ? SelectedSurfaceBrush() : BrushOf(Microsoft.UI.Colors.Transparent),
                    BorderBrush = idx == 0 ? SelectedBorderBrush() : DividerBrush()
                });
            }
        }
        (renderSelRef, renderAvailRef) = (RenderSelected, RenderAvailable);
        searchBox.TextChanged += (_, _) => RenderAvailable();
        RenderSelected(); RenderAvailable();
        var saved = false;
        async Task CommitAsync(List<FallbackNodeEntry>? entries) {
            var live = await ctrl.SetActiveProfileFallbackNodesAsync(entries);
            saved = true; var n = entries?.Count ?? 0;
            ctrl.RaiseToast(n == 0 ? T("Reset Fallback to default (all available nodes).", "已恢复 Fallback 默认策略（全部可用节点）。")
                : live ? T($"Saved {n} Fallback node(s) and applied.", $"已保存 Fallback 主备顺序（{n} 个节点）并立即生效。")
                       : T($"Saved {n} Fallback node(s); applies when Fallback is active.",
                           $"已保存 Fallback 主备顺序（{n} 个节点），切换至 Fallback 时生效。"), false);
        }
        BindDeferredClick(dlg, true, _ => CommitAsync([.. selectedNodes.Select(static n =>
            new FallbackNodeEntry { Name = n.Node.Name, Fingerprint = ModelFingerprints.NodeFingerprint(n.Node) })]), errBar: errBar);
        BindDeferredClick(dlg, false, _ => CommitAsync(null), errBar: errBar);
        await ShowDialogSerializedAsync(dlg); return saved;
    }

    public static async Task ShowSmartRegionsDialogAsync(XamlRoot? xamlRoot, DartController ctrl) {
        using var g = Enter(xamlRoot, out var root); if (!g.Ok) return;
        var s = ctrl.Store.GetSettings(); var en = IsEnLang(s.Language);
        var regions = NodeRegionDetector.SummarizeRegions(await ctrl.GetAllDisplayNodesAsync(), s.Language);
        var selected = s.SmartRegions.ToHashSet(StringComparer.Ordinal);
        List<CheckBox> checks = []; var list = new StackPanel { Spacing = 8 };
        if (regions.Count == 0)
            list.Children.Add(Txt(L(en, "No nodes available to classify by region.", "当前配置暂无可识别地区的节点。"), 12, subtle: true));
        foreach (var r in regions) {
            var cb = MakeCheck($"{r.Label} ({r.Count})", selected.Count == 0 || selected.Contains(r.Code));
            cb.Tag = r.Code; checks.Add(cb);
            list.Children.Add(cb);
        }
        var errBar = MakeErrorBar();
        var dlg = BuildDlg(root, L(en, "Smart Candidate Regions", "Smart 候选地区范围"),
            VStack(12, HStack(8, MakeBtn(L(en, "Select All", "全选"), () => checks.ForEach(c => c.IsChecked = true)),
                MakeBtn(L(en, "Clear", "清除"), () => checks.ForEach(c => c.IsChecked = false))),
                MakeDialogScroll(list, maxH: 360), errBar),
            pri: L(en, "Apply", "应用"), close: L(en, "Cancel", "取消"), minW: 400);
        BindDeferredClick(dlg, true, async _ => {
            if (checks.Count == 0) return;
            var picked = checks.Where(c => c.IsChecked == true).Select(c => (string)c.Tag).ToList();
            if (picked.Count == 0) throw new ArgumentException(L(en, "Select at least one region.", "请至少选择一个地区。"));
            ctrl.Store.UpdateSettings(x => x.SmartRegions = picked.Count == checks.Count ? [] : picked);
            await ctrl.ApplySavedSettingsAsync(true);
        }, errBar: errBar);
        await ShowDialogSerializedAsync(dlg);
    }

}
