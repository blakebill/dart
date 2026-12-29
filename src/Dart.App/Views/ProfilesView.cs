using Dart.App.Helpers;
using Dart.App.Services;
using Dart.Core.Converter;
using Dart.Core.Localization;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Runtime;
using Dart.Core.Storage;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using static Dart.App.Helpers.UiKit;
using AD = Dart.App.Dialogs.AppDialogs;
using HAlign = Microsoft.UI.Xaml.HorizontalAlignment;
using VAlign = Microsoft.UI.Xaml.VerticalAlignment;

namespace Dart.App.Views;

[Bindable]
public sealed partial class ProfilesView : ShellPageBase {
    private sealed record DropBannerState(
        string? ProfileId, string TitleEn, string TitleZh, string MessageEn, string MessageZh,
        NodeDropDiagnostics Diagnostics, bool OfferConfigPreview);
    private bool _compact, _isAdding, _isDropping;
    private string _activeSubTab = "local";
    private (bool En, int ThemeKey, long StoreEpoch, long CustomNodesVersion)? _lastLocalStamp;
    private int _lastLocalHash, _lastLocalNodeCount, _localRebuildCount, _lastCardsHash;
    private DropBannerState? _dropBanner;
    private Action<UIElement, int, bool> _navigateSubTab = null!;
    private Action<string[]?, string?> _syncTabBar = null!;
    private readonly HashSet<string> _updatingSubIds = new(StringComparer.Ordinal),
        _togglingNodeIds = new(StringComparer.Ordinal);
    private readonly BadgeSlot _listCountBadge = Align(new BadgeSlot(), HAlign.Left);
    private readonly StackPanel _localCardsStack = new() { Spacing = 6 }, _cardsStack = new() { Spacing = 6 };
    private readonly StackPanel _remotePane = new() { Spacing = 8 };
    private InfoBar _dropWarningBar = null!;
    private Button _addLocalBtn = null!, _dropDetailsBtn = null!;
    private TextBlock _addLocalLabel = null!, _addLabel = null!;
    private TextBox _nameInput = null!, _urlInput = null!;
    private Grid _addForm = null!;
    private StackPanel _formButtonsRow = null!;

    public override string TabKey => "subs";
    internal bool HasInheritedAccentForegroundForTest => Initialized
        && _addLocalLabel.ReadLocalValue(TextBlock.ForegroundProperty) == DependencyProperty.UnsetValue
        && _addLabel.ReadLocalValue(TextBlock.ForegroundProperty) == DependencyProperty.UnsetValue;
    internal int LastCardsHashForTest => _lastCardsHash;
    internal int LocalRebuildCountForTest => _localRebuildCount;
    internal void RefreshForTest() => Refresh();
    internal void SelectSubTabForTest(string sub) => SwitchSubTab(sub, true);
    public override bool FocusSearchBox() => Initialized && _activeSubTab == "remote" && _urlInput.Focus(FocusState.Keyboard);
    protected override void OnViewReady() => Refresh();
    protected override Task RefreshCoreAsync(CoreRuntimeStatus? s, bool f) { Refresh(); return Task.CompletedTask; }
    protected override void OnPageEntered(NavigationEventArgs e, bool wasInit) {
        if (e.Parameter is "local" or "remote") SwitchSubTab((string)e.Parameter, true); else if (wasInit) Refresh();
    }
    private void SwitchSubTab(string sub, bool suppressAnim) {
        _activeSubTab = sub == "remote" ? "remote" : "local";
        if (suppressAnim) _syncTabBar(null, _activeSubTab);
        SetVis(_addLocalBtn, _activeSubTab == "local"); Refresh();
        _navigateSubTab(_activeSubTab == "local" ? _localCardsStack : _remotePane, _activeSubTab == "remote" ? 1 : 0, suppressAnim);
    }

    protected override void BuildView() {
        static TransitionCollection RepoTrans() => AreAnimationsEnabled() ? new() { new RepositionThemeTransition() } : new();
        (_localCardsStack.ChildrenTransitions, _cardsStack.ChildrenTransitions) = (RepoTrans(), RepoTrans());
        var defaultToRemote = Ctrl.Store.ListCustomNodes().Count == 0 && Ctrl.Store.ListSubscriptions().Count == 0;
        _activeSubTab = defaultToRemote ? "remote" : "local";
        var (tabBar, _, syncTabBar) = CreateSelectorBar([("local", "\uE774"), ("remote", "\uE753")], _activeSubTab,
            (k, _) => SwitchSubTab(k, false));
        _syncTabBar = syncTabBar; Id(tabBar, "ProfilesSubTabBar");
        var pad = new Thickness(12, 0, 12, 0);
        Button Act(string g, string ak, out TextBlock lbl, bool accent = false) =>
            CreateActionButton(g, "", out lbl, out _, out _, accent: accent, accessKey: ak, bold: accent, fontSize: 13, padding: pad);
        _addLocalBtn = Id(Act("\uE710", "N", out _addLocalLabel, true), "ProfilesAddLocalNodeButton");
        OnClickSafe(_addLocalBtn, async () => {
            var prevCustomDiag = Ctrl.LastCustomImportDiagnostics;
            if (await AD.ShowCustomNodeDialogAsync(XamlRoot, Ctrl)) {
                if (Ctrl.LastCustomImportDiagnostics is { HasDrops: true } customDiag && !ReferenceEquals(customDiag, prevCustomDiag)) {
                    ShowDropBanner(new(null,
                        "Imported local nodes with skipped entries",
                        "已导入本地节点，部分条目已跳过",
                        $"Skipped {customDiag.SkippedCount} entry(ies) ({customDiag.FormatReasonSummary(true)}).",
                        $"已跳过 {customDiag.SkippedCount} 条无效或暂不支持的条目（{customDiag.FormatReasonSummary(false)}）。",
                        customDiag, OfferConfigPreview: false));
                }
                Refresh();
            }
        });
        _dropWarningBar = MakeInfoBar(InfoBarSeverity.Warning, closable: true);
        _dropDetailsBtn = MakeBtn("", 12);
        OnClickSafe(_dropDetailsBtn, async () => {
            if (_dropBanner is { } b)
                await AD.ShowDropDiagnosticsDialogAsync(XamlRoot, Ctrl, L(b.TitleEn, b.TitleZh), b.Diagnostics, b.OfferConfigPreview);
        });
        _dropWarningBar.ActionButton = _dropDetailsBtn;
        _dropWarningBar.Closed += (_, _) => { _dropBanner = null; SetVis(_dropWarningBar, false); };
        var (topHeader, applyHeaderW) = CreateReflowCommandHeader(
            tabBar, _listCountBadge, _addLocalBtn, 680);
        OnWidth(applyHeaderW);
        TextBlock addTitle = MakeSectionHeader(""), addDesc = Txt(size: 12, subtle: true, wrap: true);
        var heroTop = Cols("Auto,*", 10, MakeIconChip("\uE8B7", AccentBlue, 32, 15, 6), VStack(2, addTitle, addDesc));
        (_nameInput, _urlInput) = (CreateCompactTextBox(), Id(CreateCompactTextBox(), "ProfilesUrlInput"));
        var pasteBtn = Act("\uE77F", "V", out var pasteLbl);
        pasteBtn.Click += async (_, _) => { if ((await ReadClipboardTextAsync())?.Trim() is { Length: > 0 } t) _urlInput.Text = t; };
        var openFileBtn = Act("\uE8E5", "O", out var openFileLbl);
        OnClickSafe(openFileBtn, async () => {
            if (await PickOpenFileAsync(Shell, ".yaml", ".yml", ".txt", ".conf") is { Length: > 0 } p) await ImportLocalFileAsync(p);
        }, disableSelf: true);
        var scanQrBtn = Id(Act("\uED14", "Q", out var scanQrLbl), "ProfilesScanScreenQrButton");
        OnClickSafe(scanQrBtn, ScanScreenQrAsync, disableSelf: true);
        var qrImageBtn = Id(Act("\uEB9F", "I", out var qrImageLbl), "ProfilesImportQrImageButton");
        OnClickSafe(qrImageBtn, PickAndImportQrImageAsync, disableSelf: true);
        var addBtn = Id(CreateActionButton("\uE710", "", out _addLabel, out var addRing, out var addIcon,
            withRing: true, accent: true, accessKey: "A", bold: true, fontSize: 13, padding: new(14, 0, 14, 0)), "ProfilesImportButton");
        addBtn.MinWidth = 88;
        addBtn.Click += async (_, _) => {
            if (_isAdding || _isDropping) return;
            (_isAdding, _addLabel.Text) = (true, T("subs.fetching"));
            await RunSafe(async () => {
                var saved = await Ctrl.AddSubscriptionAsync(_nameInput.Text, _urlInput.Text);
                _nameInput.Text = _urlInput.Text = "";
                HandleImportResult(saved, showCleanToast: false);
                Refresh();
            }, addBtn, addRing, addIcon);
            (_isAdding, _addLabel.Text) = (false, T("subs.addBtn"));
        };
        OnLoc((_, en) => {
            _addLocalLabel.Text = en ? "Add Node" : "添加节点";
            SetA11y(_addLocalBtn, _addLocalLabel.Text, en ? "Add local node (Alt+N)" : "添加本地节点 (Alt+N)");
            addTitle.Text = en ? "Import Remote Subscription" : "导入远程订阅";
            addDesc.Text = en ? "Paste a subscription URL, scan or import a QR code, open a local file, or drop a profile/image here"
                              : "支持粘贴订阅链接、扫描或导入二维码、选择本地文件，或直接拖放配置文件与二维码图片至此";
            SetPlaceholder(_nameInput, T("subs.namePlaceholder")); SetPlaceholder(_urlInput, T("subs.urlPlaceholder"));
            (pasteLbl.Text, openFileLbl.Text) = (en ? "Paste" : "粘贴", en ? "Open File" : "打开文件");
            (scanQrLbl.Text, qrImageLbl.Text) = (en ? "Scan Screen QR" : "扫屏二维码", en ? "Import QR Image" : "导入二维码");
            SetTip(pasteBtn, en ? "Paste from clipboard (Alt+V)" : "从剪贴板粘贴 (Alt+V)");
            SetTip(openFileBtn, en ? "Import local YAML/text profile (Alt+O)" : "导入本地 YAML / 文本配置 (Alt+O)");
            SetA11y(scanQrBtn, scanQrLbl.Text, en ? "Scan QR code from screen (Alt+Q)" : "扫描屏幕上的二维码 (Alt+Q)");
            SetA11y(qrImageBtn, qrImageLbl.Text,
                en ? "Import QR code from PNG/JPG/BMP image (Alt+I)" : "从 PNG / JPG / BMP 图片导入二维码 (Alt+I)");
            _addLabel.Text = _isAdding ? T("subs.fetching") : T("subs.addBtn");
            SetTip(addBtn, $"{T("subs.addBtn")} (Alt+A)");
            RenderDropBanner(en);
        });
        _formButtonsRow = Align(HStack(6, pasteBtn, openFileBtn, scanQrBtn, qrImageBtn, addBtn), HAlign.Right);
        _addForm = new() { ColumnSpacing = 8, RowSpacing = 8, Children = { _nameInput, _urlInput, _formButtonsRow } };
        AddTo(_remotePane, MakePanel(VStack(8, heroTop, _addForm), new(14, 10, 14, 10), layer: true), _cardsStack);
        var (subTabFrame, nav) = CreateSubTabFrame(defaultToRemote ? _remotePane : _localCardsStack, defaultToRemote ? 1 : 0);
        _navigateSubTab = nav;
        var root = VStack(8, MakePanel(topHeader, new(10, 4, 10, 4)), _dropWarningBar, subTabFrame);
        root.AllowDrop = true; root.Background = TransparentBrush;
        root.DragOver += OnRootDragOver; root.Drop += OnRootDrop;
        Content = root;
    }

    protected override void OnResponsiveWidthChanged(double width, bool force) {
        var compact = width < 920;
        if (!force && compact == _compact) return;
        _compact = compact;
        SetCols(_addForm, compact ? "160,1*" : "176,1*,Auto", compact ? 2 : 0);
        SetPos(_nameInput, 0, 0); SetPos(_urlInput, 0, 1);
        SetPos(_formButtonsRow, compact ? 1 : 0, compact ? 0 : 2, compact ? 2 : 1);
    }
    private void OnRootDragOver(object sender, DragEventArgs e) {
        var ok = e.DataView.Contains(StandardDataFormats.StorageItems)
            || e.DataView.Contains(StandardDataFormats.Text) || e.DataView.Contains(StandardDataFormats.WebLink);
        e.AcceptedOperation = ok ? DataPackageOperation.Copy : DataPackageOperation.None;
        if (!ok) return;
        e.DragUIOverride.Caption = L("Drop to import Clash YAML, subscription, or QR image", "拖放导入 Clash YAML、订阅或二维码图片");
        e.DragUIOverride.IsCaptionVisible = e.DragUIOverride.IsGlyphVisible = true;
    }
    private async void OnRootDrop(object sender, DragEventArgs e) {
        if (_isDropping || _isAdding) return;
        (_isDropping, var def) = (true, e.GetDeferral());
        (List<string>? paths, string? text, var badStorage) = (null, null, false);
        try {
            if (e.DataView.Contains(StandardDataFormats.StorageItems)) {
                paths = [.. (await e.DataView.GetStorageItemsAsync()).OfType<StorageFile>()
                    .Where(static f => f.Path.Length > 0).Select(static f => f.Path)];
                badStorage = paths.Count == 0;
            } else if (e.DataView.Contains(StandardDataFormats.WebLink)) text = (await e.DataView.GetWebLinkAsync())?.ToString();
            else if (e.DataView.Contains(StandardDataFormats.Text)) text = (await e.DataView.GetTextAsync())?.Trim();
        } catch (Exception ex) { Ctrl.RaiseToast(ex.Message, true); } finally { def.Complete(); }
        try {
            if (badStorage) Toast("Unsupported file dropped.", "不支持所拖放的项目类型。", true);
            else if (paths is { Count: > 0 }) {
                var importedProfileFile = false;
                foreach (var p in paths)
                    if (QrCodeCaptureService.IsSupportedImageFile(p)) await ImportQrImageFileAsync(p);
                    else { await ImportLocalFileAsync(p); importedProfileFile = true; }
                if (importedProfileFile && _activeSubTab != "remote") SwitchSubTab("remote", false);
            } else if (!string.IsNullOrEmpty(text)) {
                var saved = await Ctrl.AddSubscriptionAsync(_nameInput.Text, text);
                _nameInput.Text = "";
                HandleImportResult(saved, showCleanToast: false);
                if (_activeSubTab != "remote") SwitchSubTab("remote", false); else Refresh();
            }
        } catch (Exception ex) { Ctrl.RaiseToast(ex.Message, true); } finally { _isDropping = false; }
    }
    private async Task ScanScreenQrAsync() {
        if (_isAdding || _isDropping) return;
        _isAdding = true;
        try {
            var decoded = await QrCodeCaptureService.CaptureScreenAndDecodeAsync(Shell);
            await ImportDecodedQrPayloadAsync(decoded, fromScreen: true);
        } finally { _isAdding = false; }
    }
    private async Task PickAndImportQrImageAsync() {
        if (_isAdding || _isDropping) return;
        if (await PickOpenFileAsync(Shell, ".png", ".jpg", ".jpeg", ".bmp") is not { Length: > 0 } path) return;
        _isAdding = true;
        try { await ImportQrImageFileAsync(path); } finally { _isAdding = false; }
    }
    private async Task ImportQrImageFileAsync(string filePath) {
        try {
            var decoded = await QrCodeCaptureService.DecodeImageFileAsync(filePath);
            await ImportDecodedQrPayloadAsync(decoded, fromScreen: false);
        } catch (Exception ex) { Ctrl.RaiseToast(ex.Message, true); }
    }
    private async Task ImportDecodedQrPayloadAsync(string? decodedText, bool fromScreen) {
        var kind = QrCodeCodec.ClassifyPayload(decodedText, out var normalized);
        switch (kind) {
            case QrPayloadKind.None:
                Toast(fromScreen ? "No QR code found on screen." : "No QR code found in the selected image.",
                    fromScreen ? "未在屏幕上识别到二维码。" : "未在所选图片中识别到二维码。", true);
                return;
            case QrPayloadKind.SubscriptionUrl:
                var saved = await Ctrl.AddSubscriptionAsync(_nameInput.Text, normalized);
                _nameInput.Text = ""; Refresh();
                Toast($"Imported subscription '{saved.Name}' ({saved.NodeCount} nodes) from QR code.",
                    $"已从二维码导入订阅「{saved.Name}」（{saved.NodeCount} 个节点）。");
                return;
            case QrPayloadKind.CustomNodes:
                var imported = await Ctrl.ImportCustomNodesAsync(normalized);
                Refresh();
                Toast($"Imported {imported.Count} local node(s) from QR code.",
                    $"已从二维码导入 {imported.Count} 个本地节点。");
                return;
            default:
                Toast("Decoded QR code is not a valid proxy share link or subscription URL.",
                    "识别到的二维码不是有效的节点分享链接或订阅地址。", true);
                return;
        }
    }
    private async Task ImportLocalFileAsync(string filePath) {
        try {
            var info = new FileInfo(filePath);
            if (!info.Exists) throw new FileNotFoundException(L("Selected file does not exist.", "所选文件不存在。"), filePath);
            if (info.Length > SubscriptionService.MaxSubscriptionBytes)
                throw new InvalidDataException(L("Profile file exceeds the 32 MB limit.", "配置文件超过 32 MB 大小限制。"));
            var name = !string.IsNullOrWhiteSpace(_nameInput.Text) ? _nameInput.Text.Trim() : Path.GetFileNameWithoutExtension(filePath);
            var saved = await Ctrl.AddSubscriptionAsync(name, await File.ReadAllTextAsync(filePath));
            _nameInput.Text = "";
            HandleImportResult(saved, showCleanToast: true);
            Refresh();
        } catch (Exception ex) { Ctrl.RaiseToast(ex.Message, true); }
    }

    private void ShowDropBanner(DropBannerState? state) {
        _dropBanner = state;
        RenderDropBanner(IsEn);
    }

    private void ClearDropBanner(string? profileId = null) {
        if (profileId == null || string.Equals(_dropBanner?.ProfileId, profileId, StringComparison.Ordinal)) {
            _dropBanner = null;
            RenderDropBanner(IsEn);
        }
    }

    private void RenderDropBanner(bool en) {
        if (_dropWarningBar == null) return;
        if (_dropBanner == null) {
            _dropWarningBar.IsOpen = false;
            SetVis(_dropWarningBar, false);
            return;
        }
        _dropWarningBar.Title = en ? _dropBanner.TitleEn : _dropBanner.TitleZh;
        _dropWarningBar.Message = en ? _dropBanner.MessageEn : _dropBanner.MessageZh;
        _dropDetailsBtn.Content = en ? "View Details" : "查看详情";
        _dropWarningBar.IsOpen = true;
        SetVis(_dropWarningBar, true);
    }

    private void HandleImportResult(HydratedSubscription saved, bool showCleanToast) {
        if (saved.LastDropDiagnostics is { HasDrops: true } diag) {
            ShowDropBanner(new(saved.Id,
                $"Imported '{saved.Name}' with skipped entries",
                $"已导入「{saved.Name}」，部分条目已跳过",
                $"Kept {saved.NodeCount} node(s), skipped {diag.SkippedCount} ({diag.FormatReasonSummary(true)}).",
                $"已保留 {saved.NodeCount} 个节点，跳过 {diag.SkippedCount} 条（{diag.FormatReasonSummary(false)}）。",
                diag, OfferConfigPreview: false));
            if (showCleanToast) {
                Toast($"Imported '{saved.Name}' ({saved.NodeCount} nodes; {diag.SkippedCount} skipped).",
                    $"已导入本地配置「{saved.Name}」（{saved.NodeCount} 个节点，跳过 {diag.SkippedCount} 条）。");
            }
            return;
        }
        ClearDropBanner(saved.Id);
        if (showCleanToast)
            Toast($"Imported '{saved.Name}' ({saved.NodeCount} nodes).", $"已导入本地配置「{saved.Name}」（{saved.NodeCount} 个节点）。");
    }

    private void HandleRawSaveOutcome(string subId, string subName) {
        if (Ctrl.GetProfileDropDiagnostics(subId) is { HasDrops: true } diag) {
            ShowDropBanner(new(subId,
                $"Saved '{subName}' with skipped entries",
                $"已保存「{subName}」，部分条目已跳过",
                $"Skipped {diag.SkippedCount} entry(ies) ({diag.FormatReasonSummary(true)}).",
                $"已跳过 {diag.SkippedCount} 条（{diag.FormatReasonSummary(false)}）。",
                diag, OfferConfigPreview: subId == Ctrl.Store.ActiveSubId));
        } else {
            ClearDropBanner(subId);
        }
    }

    private void HandleActivationResult(string subId, string subName, ProfileActivationResult res) {
        if (!res.HasDrops) {
            ClearDropBanner(subId);
            return;
        }
        var diag = res.DropDiagnostics ?? new NodeDropDiagnostics { Source = "activation" };
        var count = Math.Max(res.DroppedNodes, res.IncompatibleNodes);
        var reasonEn = res.IncompatibleReasons.Count > 0
            ? CoreConfigBuilder.FormatCompatibilityReasonSummary(res.IncompatibleReasons, true)
            : diag.FormatReasonSummary(true);
        var reasonZh = res.IncompatibleReasons.Count > 0
            ? CoreConfigBuilder.FormatCompatibilityReasonSummary(res.IncompatibleReasons, false)
            : diag.FormatReasonSummary(false);
        ShowDropBanner(new(subId,
            $"Activated '{subName}' with compatibility filter",
            $"已启用「{subName}」（部分节点已过滤）",
            $"Fletch Core skipped {count} incompatible node(s) ({reasonEn}).",
            $"Fletch 内核已自动跳过 {count} 个不兼容节点（{reasonZh}）。",
            diag, OfferConfigPreview: true));
    }

    private void Refresh() {
        if (!Initialized) return;
        var (lang, activeId, en) = (Lang, Ctrl.Store.ActiveSubId ?? "", IsEn);
        _syncTabBar([en ? "Local Nodes" : "本地节点", en ? "Remote Subscriptions" : "远程订阅"], _activeSubTab);
        SetVis(_addLocalBtn, _activeSubTab == "local"); ApplyLoc(lang);
        if (_activeSubTab == "local") {
            RenderLocalNodes(en);
            _listCountBadge.Set(en ? $"{_lastLocalNodeCount} nodes" : $"{_lastLocalNodeCount} 个节点", "indigo");
            return;
        }
        var subs = Ctrl.Store.ListSubscriptions(id => Ctrl.History.Has(id));
        _listCountBadge.Set(en ? $"{subs.Count} subscriptions" : $"{subs.Count} 个订阅", "accent");
        var hc = new HashCode();
        hc.Add(HashCode.Combine(lang, ThemeKey, activeId));
        foreach (var s in subs) {
            var dropDiag = Ctrl.GetProfileDropDiagnostics(s.Id);
            hc.Add(HashCode.Combine(s.Id, s.Name, s.Url, s.NodeCount, s.ProviderCount, s.AutoUpdateMinutes, s.UpdatedAt, s.CanRollback));
            hc.Add(HashCode.Combine(s.MetadataRevision, s.ContentRevision, s.UpdateViaProxy, s.ConfigHash, _updatingSubIds.Contains(s.Id), !string.IsNullOrWhiteSpace(s.OverrideYaml), s.WebPageUrl));
            hc.Add(HashCode.Combine(s.UserInfo?.Upload, s.UserInfo?.Download, s.UserInfo?.Total, s.UserInfo?.Expire,
                dropDiag?.SkippedCount ?? 0, dropDiag?.Source ?? ""));
        }
        SyncStaticList(_cardsStack, subs, hc.ToHashCode(), ref _lastCardsHash,
            en ? "No remote subscriptions saved yet. Import a subscription URL or drop a file above."
               : "暂无远程订阅，请在上方导入订阅链接或拖放本地文件。", sub => BuildSubscriptionCard(sub, activeId, lang, en));
    }
    private UIElement BuildSubscriptionCard(SubscriptionMetadata sub, string activeId, string lang, bool en) {
        var (isActive, subId) = (sub.Id == activeId, sub.Id);
        var dropDiag = Ctrl.GetProfileDropDiagnostics(subId);
        var chip = MakeIconChip(isActive ? "\uE73E" : "\uE8B7", isActive ? StatusGreen : AccentBlue, 32, 15, 6);
        var (daysLeft, used, total, track) = BuildQuotaAndExpiryElements(sub.UserInfo, $"{sub.Name} {(en ? "quota usage" : "流量使用率")}", 400);
        FrameworkElement? dropBadge = null;
        if (dropDiag is { HasDrops: true }) {
            dropBadge = MakeBadge(en ? $"{dropDiag.SkippedCount} skipped" : $"跳过 {dropDiag.SkippedCount}", "warn");
            SetTip(dropBadge, dropDiag.FormatReasonSummary(en));
        }
        var subBadges = HStack(6, isActive ? MakeBadge(I18n.T("subs.active", lang), "pass") : null,
            MakeBadge(en ? $"{sub.NodeCount} nodes" : $"{sub.NodeCount} 节点", "accent"),
            dropBadge,
            sub.ProviderCount > 0 ? MakeBadge(en ? $"{sub.ProviderCount} providers" : $"{sub.ProviderCount} 代理集", "teal") : null,
            !string.IsNullOrWhiteSpace(sub.OverrideYaml) ? MakeBadge(en ? "Override" : "已覆写", "accent") : null,
            sub.AutoUpdateMinutes > 0 ? MakeBadge(en ? $"Auto {sub.AutoUpdateMinutes}m" : "自动更新", "indigo") : null,
            daysLeft is { } d ? MakeBadge(d < 0 ? (en ? "Expired" : "已过期") : (en ? $"{d}d left" : $"剩余 {d} 天"),
                d < 0 ? "fail" : d <= 7 ? "warn" : "neutral") : null);
        var titleRow = HTrimRow("*,Auto", 8, Txt(sub.Name, 14.5, bold: true, ellipsis: true), subBadges);
        var quota = total > 0 ? $"  ·  {I18n.FormatBytes(used)} / {I18n.FormatBytes(total)}" : "";
        var mid = VCenter(4, titleRow, Txt($"{(en ? "Updated " : "更新于 ")}{FormatUnixLocal(sub.UpdatedAt)}{quota}", 12,
            subtle: true, ellipsis: true), track);
        var actionBtn = CreateActionButton(null, I18n.T(isActive ? "subs.disable" : "subs.enable", lang),
            out _, out var actionRing, out _, withRing: true, accent: !isActive, fontSize: 13, padding: new(14, 0, 14, 0));
        actionBtn.MinWidth = 76;
        OnClickSafe(actionBtn, async () => {
            if (!isActive) {
                var actRes = await Ctrl.ActivateSubscriptionWithResultAsync(subId);
                HandleActivationResult(subId, sub.Name, actRes);
                Refresh();
                return;
            }
            var hadLocal = Ctrl.Store.HasEnabledCustomNodes();
            await Ctrl.DeactivateSubscriptionAsync(); Refresh();
            Toast(hadLocal ? "Subscription disabled; now using local nodes with built-in rules."
                           : "Subscription disabled and core stopped.",
                  hadLocal ? "已停用远程订阅，当前仅使用本地节点与内置规则。"
                           : "已停用远程订阅（当前无启用的本地节点，已停止内核）。");
        }, ring: actionRing);
        var webPageUrl = sub.WebPageUrl;
        var hasWebPage = !string.IsNullOrWhiteSpace(webPageUrl);
        var openPageLabel = hasWebPage ? I18n.T("subs.openPage", lang) : "";
        Button? openPageBtn = null;
        if (hasWebPage) {
            openPageBtn = MakeBtn(padding: new(8, 0, 8, 0));
            openPageBtn.Height = 32;
            openPageBtn.MinHeight = 32;
            openPageBtn.Content = FluentIcon("\uE8A7", 13);
            SetA11y(openPageBtn, $"{openPageLabel} {sub.Name}", openPageLabel);
            openPageBtn.Click += (_, _) => TryOpenShellTarget(webPageUrl);
        }
        var menu = MakeFlyout(FlyoutPlacementMode.BottomEdgeAlignedRight,
            MakeAsyncMenuItem(I18n.T("subs.edit", lang), "\uE70F", Ctrl, async () => {
                if (Ctrl.Store.GetSubscriptionMetadata(subId) is not { } latest) { Refresh(); return; }
                if (await AD.ShowProfileMetadataDialogAsync(XamlRoot, Ctrl, latest)) Refresh();
            }),
            MakeAsyncMenuItem(I18n.T("subs.editRaw", lang), "\uE943", Ctrl, async () => {
                if (Ctrl.Store.GetSubscriptionMetadata(subId) == null) { Refresh(); return; }
                if (await AD.ShowRawProfileEditorDialogAsync(XamlRoot, Ctrl, subId)) {
                    HandleRawSaveOutcome(subId, sub.Name);
                    Refresh();
                }
            }),
            MakeAsyncMenuItem(I18n.T("subs.editOverride", lang), "\uE71D", Ctrl, async () => {
                if (Ctrl.Store.GetSubscriptionMetadata(subId) == null) { Refresh(); return; }
                if (await AD.ShowProfileOverrideEditorDialogAsync(XamlRoot, Ctrl, subId)) Refresh();
            }),
            hasWebPage ? MakeMenuItem(openPageLabel, "\uE8A7", () => TryOpenShellTarget(webPageUrl)) : null,
            dropDiag is { HasDrops: true } ? MakeAsyncMenuItem(
                en ? $"Skipped Details ({dropDiag.SkippedCount})" : $"跳过详情（{dropDiag.SkippedCount}）", "\uE7BA", Ctrl, async () => {
                    await AD.ShowDropDiagnosticsDialogAsync(XamlRoot, Ctrl,
                        en ? $"Skipped Entries · {sub.Name}" : $"跳过明细 · {sub.Name}", dropDiag, isActive);
                }) : null,
            sub.CanRollback ? MakeAsyncMenuItem(I18n.T("subs.rollback", lang), "\uE7A7", Ctrl, async () => {
                if (Ctrl.Store.GetSubscriptionMetadata(subId) is not { } latest) { Refresh(); return; }
                var ok = await AD.ShowDeleteConfirmDialogAsync(XamlRoot,
                    en ? "Rollback Profile Content" : "回滚订阅内容",
                    en ? $"Rollback content and nodes of '{latest.Name}' to the previous version? "
                            + "Profile name, URL, and update preferences will be preserved."
                       : $"确定将订阅「{latest.Name}」的节点和配置内容回滚到上一版本吗？配置名称、订阅地址和更新偏好将保持不变。",
                    I18n.T("subs.rollback", lang), en ? "Cancel" : "取消");
                if (!ok) return;
                await Ctrl.RollbackSubscriptionAsync(subId); Refresh();
                Toast($"Rolled back content of '{latest.Name}' (name, URL, and update preferences preserved).",
                    $"已回滚「{latest.Name}」的配置内容（名称、订阅地址与更新偏好保持不变）。");
            }) : null,
            new MenuFlyoutSeparator(),
            MakeAsyncMenuItem(I18n.T("subs.delete", lang), "\uE74D", Ctrl, async () => {
                if (Ctrl.Store.GetSubscriptionMetadata(subId) is not { } latest) { Refresh(); return; }
                await DeleteSubscriptionAsync(latest, en);
            }, danger: true));
        bool hasUrl = !string.IsNullOrWhiteSpace(sub.Url), updating = _updatingSubIds.Contains(subId);
        var (updRing, updIcon) = (MakeProgressRing(14, updating), Align(FluentIcon(hasUrl ? "\uE72C" : "\uE943", 13), v: VAlign.Center));
        SetVis(updIcon, !updating);
        var splitLbl = hasUrl ? I18n.T("subs.update", lang) : "YAML";
        var splitBtn = new SplitButton {
            Height = 32, MinHeight = 32, CornerRadius = new(6), VerticalAlignment = VAlign.Center,
            IsEnabled = !updating, Flyout = menu, Content = HStack(6, updRing, updIcon, Txt(splitLbl, 13))
        };
        SetName(splitBtn, $"{splitLbl} {sub.Name}");
        splitBtn.Click += async (_, _) => await OnSubscriptionPrimaryActionAsync(subId, splitBtn, updRing, updIcon);
        var card = MakePanel(Cols("Auto,*,Auto", 12, chip, mid, HStack(8, openPageBtn, actionBtn, splitBtn)), new(12, 8, 12, 8));
        if (isActive) {
            (card.Background, card.BorderBrush) = (SelectedSurfaceBrush(), SelectedBorderBrush());
            if (IsHighContrast) card.BorderThickness = new(2);
        }
        return card;
    }

    private async Task OnSubscriptionPrimaryActionAsync(string subId, Control btn, ProgressRing ring, FontIcon icon) {
        if (Ctrl.Store.GetSubscriptionMetadata(subId) is not { } latest) { Refresh(); return; }
        if (string.IsNullOrWhiteSpace(latest.Url)) {
            await RunSafe(async () => {
                if (await AD.ShowRawProfileEditorDialogAsync(XamlRoot, Ctrl, subId)) {
                    HandleRawSaveOutcome(subId, latest.Name);
                    Refresh();
                }
            });
            return;
        }
        if (!_updatingSubIds.Add(subId)) return;
        await RunSafe(async () => {
            var sum = await Ctrl.RefreshSubscriptionAsync(subId);
            if (sum.DropDiagnostics is { HasDrops: true } diag) {
                ShowDropBanner(new(subId,
                    $"Refreshed '{latest.Name}' with skipped entries",
                    $"已更新「{latest.Name}」，部分条目已跳过",
                    $"Updated to {sum.NodesAfter} node(s) (+{sum.NodesAdded}/-{sum.NodesRemoved}); skipped {diag.SkippedCount} ({diag.FormatReasonSummary(true)}).",
                    $"已更新为 {sum.NodesAfter} 个节点（+{sum.NodesAdded} / -{sum.NodesRemoved}），跳过 {diag.SkippedCount} 条（{diag.FormatReasonSummary(false)}）。",
                    diag, OfferConfigPreview: subId == Ctrl.Store.ActiveSubId));
                Toast($"Updated ({sum.NodesAfter} nodes, +{sum.NodesAdded}/-{sum.NodesRemoved}; {diag.SkippedCount} skipped)",
                    $"已更新（共 {sum.NodesAfter} 个节点，+{sum.NodesAdded} / -{sum.NodesRemoved}，跳过 {diag.SkippedCount} 条）");
            } else {
                ClearDropBanner(subId);
                Toast($"Updated ({sum.NodesAfter} nodes, +{sum.NodesAdded}/-{sum.NodesRemoved})",
                    $"已更新（共 {sum.NodesAfter} 个节点，+{sum.NodesAdded} / -{sum.NodesRemoved}）");
            }
        }, btn, ring, icon);
        _updatingSubIds.Remove(subId); Refresh();
    }
    private async Task DeleteSubscriptionAsync(SubscriptionMetadata sub, bool en) {
        var activeCore = Ctrl.Store.ActiveSubId == sub.Id && Ctrl.Core.IsRunning;
        var msgEn = activeCore ? $"Delete active subscription '{sub.Name}'? The core will switch or stop."
            : $"Delete subscription '{sub.Name}'? This cannot be undone.";
        var msgZh = activeCore ? $"确定删除使用中的订阅「{sub.Name}」吗？删除后内核将自动切换或停止。"
            : $"确定要删除订阅「{sub.Name}」吗？删除后无法恢复。";
        if (!await ConfirmDeleteAsync(XamlRoot, en, "Delete Subscription", "删除订阅配置", msgEn, msgZh)) return;
        await Ctrl.RemoveSubscriptionAsync(sub.Id); Refresh();
    }
    private void RenderLocalNodes(bool en) {
        var stamp = (En: en, ThemeKey, Ctrl.Store.StoreEpoch, Ctrl.Store.CustomNodesVersion);
        if (_lastLocalStamp == stamp && _localCardsStack.Children.Count > 0) return;
        var nodes = Ctrl.Store.ListCustomNodes();
        _lastLocalNodeCount = nodes.Count;
        _lastLocalStamp = stamp;
        _localRebuildCount++;
        var sig = HashCode.Combine(stamp.En, stamp.ThemeKey, stamp.StoreEpoch, stamp.CustomNodesVersion);
        if (sig == _lastLocalHash) _lastLocalHash = unchecked(sig ^ 1);
        SyncStaticList(_localCardsStack, nodes, sig, ref _lastLocalHash,
            en ? "No local nodes yet. Click Add Node above to add manually or import links."
               : "暂无本地节点，点击右上角「添加节点」可手动填写或批量导入。", rec => BuildLocalNodeCard(rec, en));
    }
    private UIElement BuildLocalNodeCard(CustomNodeRecord rec, bool en) {
        var (recId, n) = (rec.Id, rec.Node);
        var chip = MakeIconChip("\uE774", rec.Enabled ? AccentIndigo : MutedGray, 32, 15, 6);
        var (dp, isHalo) = (ProxyProtocolCatalog.ExtractDialerProxy(n), EqI(n.Type, "halo"));
        var haloTags = isHalo ? CoreConfigBuilder.GetHaloFeatureTags(n) : [];
        var badgeKids = new List<UIElement?>(haloTags.Length + 4) {
            MakeBadge(n.Type.ToUpperInvariant(), "indigo"),
            !isHalo && n.Tls == true ? MakeBadge(n.Reality != null ? "REALITY" : "TLS", "teal") : null };
        foreach (var ht in haloTags) badgeKids.Add(MakeBadge(ht, "teal"));
        if (dp != null) badgeKids.Add(MakeBadge(en ? $"Via {StripLeadingFlagRunes(dp)}" : $"前置: {StripLeadingFlagRunes(dp)}", "teal"));
        if (!rec.Enabled) badgeKids.Add(MakeBadge(en ? "Disabled" : "已停用"));
        var feat = isHalo ? $"  ·  {string.Join(" · ", haloTags)}"
            : !string.IsNullOrWhiteSpace(n.Network) && !EqI(n.Network, "tcp") ? $"  ·  {n.Network}" : "";
        var sni = !string.IsNullOrWhiteSpace(n.Servername) ? $"  ·  {n.Servername}" : "";
        var subLine = Txt($"{n.Server}:{n.Port}{feat}{sni}", 12, subtle: true, mono: true, ellipsis: true);
        var mid = VCenter(3, HTrimRow("*,Auto", 8, Txt(n.Name, 14, bold: true, ellipsis: true), HStack(6, badgeKids.ToArray())), subLine);
        var toggle = CreateGuardedToggle(rec.Enabled, en ? $"Enable {n.Name}" : $"启用 {n.Name}", _togglingNodeIds, recId,
            () => Ctrl.Store.GetCustomNode(recId)?.Enabled, async want => {
                var cur = Ctrl.Store.GetCustomNode(recId);
                if (cur == null || cur.Enabled == want) return;
                cur.Enabled = want; await Ctrl.SaveCustomNodeAsync(cur);
            }, Ctrl, onFinally: Refresh, syncInFinally: true);
        Button? copyBtn = null, qrBtn = null;
        if (ShareLinkParser.TryBuildShareLink(n, out _)) {
            copyBtn = MakeIconButton("\uE71B", out _, 13);
            SetA11y(copyBtn, en ? $"Copy share link for {n.Name}" : $"复制 {n.Name} 分享链接", en ? "Copy Share Link" : "复制分享链接");
            copyBtn.Click += (_, _) => {
                if (Ctrl.Store.GetCustomNode(recId) is not { } latest) { Refresh(); return; }
                TryCopyNodeShareLink(latest.Node, Ctrl);
            };
            qrBtn = MakeIconButton("\uED14", out _, 13);
            SetA11y(qrBtn, en ? $"Show QR code for {n.Name}" : $"显示 {n.Name} 二维码", en ? "Show QR Code" : "显示二维码");
            OnClickSafe(qrBtn, async () => {
                if (Ctrl.Store.GetCustomNode(recId) is not { } latest) { Refresh(); return; }
                await AD.ShowNodeQrCodeDialogAsync(XamlRoot, Ctrl, latest.Node);
            });
        }
        var editBtn = MakeIconButton("\uE70F", out _, 13);
        SetA11y(editBtn, en ? $"Edit {n.Name}" : $"编辑 {n.Name}", en ? "Edit" : "编辑");
        OnClickSafe(editBtn, async () => {
            if (Ctrl.Store.GetCustomNode(recId) is not { } latest) { Refresh(); return; }
            if (await AD.ShowCustomNodeDialogAsync(XamlRoot, Ctrl, latest)) Refresh();
        });
        var delBtn = MakeIconButton("\uE74D", out var delIcon, 13);
        delIcon.Foreground = BrushOf(AccessibleDangerColor());
        SetA11y(delBtn, en ? $"Delete {n.Name}" : $"删除 {n.Name}", en ? "Delete" : "删除");
        OnClickSafe(delBtn, async () => {
            if (Ctrl.Store.GetCustomNode(recId) is not { } latest) { Refresh(); return; }
            var nodeName = latest.Node.Name;
            if (!await ConfirmDeleteAsync(XamlRoot, en, "Delete Local Node", "删除本地节点",
                $"Delete local node '{nodeName}'?", $"确定要删除本地节点「{nodeName}」吗？删除后无法恢复。")) return;
            if (await Ctrl.RemoveCustomNodeAsync(recId)) {
                Toast($"Removed local node '{nodeName}'.", $"已删除本地节点「{nodeName}」。"); Refresh();
            }
        });
        var card = MakePanel(Cols("Auto,*,Auto", 12, chip, mid, HStack(6, toggle, copyBtn, qrBtn, editBtn, delBtn)), new(12, 8, 12, 8));
        if (!rec.Enabled) card.Opacity = 0.65; return card;
    }
}
