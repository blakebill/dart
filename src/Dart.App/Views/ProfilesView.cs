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
    private (string Lang, int ThemeKey)? _lastSubsLocaleTheme;
    private (bool En, int ThemeKey)? _lastLocalLocaleTheme;
    private int _lastLocalNodeCount, _localRebuildCount, _lastCardsHash;
    private int _lastSubsStructHash, _remoteRebuildCount, _remoteInPlaceUpdateCount;
    private int _lastLocalStructHash, _localInPlaceUpdateCount, _localShareLinkCheckCount;
    private bool _subsShowingEmpty, _localShowingEmpty;
    private readonly List<SubscriptionCardSlot> _subSlots = [];
    private readonly Dictionary<string, SubscriptionCardSlot> _subSlotById = new(StringComparer.Ordinal);
    private readonly List<LocalNodeCardSlot> _localSlots = [];
    private readonly Dictionary<string, LocalNodeCardSlot> _localSlotById = new(StringComparer.Ordinal);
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
    internal int RemoteRebuildCountForTest => _remoteRebuildCount;
    internal int RemoteInPlaceUpdateCountForTest => _remoteInPlaceUpdateCount;
    internal int LocalRebuildCountForTest => _localRebuildCount;
    internal int LocalInPlaceUpdateCountForTest => _localInPlaceUpdateCount;
    internal int LocalShareLinkCheckCountForTest => _localShareLinkCheckCount;
    internal UIElement? GetRemoteCardForTest(int index) =>
        (uint)index < (uint)_cardsStack.Children.Count ? _cardsStack.Children[index] : null;
    internal UIElement? GetLocalCardForTest(int index) =>
        (uint)index < (uint)_localCardsStack.Children.Count ? _localCardsStack.Children[index] : null;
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
    private void OnRootDragOver(object sender, DragEventArgs e) =>
        HandleImportDragOver(e, L("Drop to import Clash YAML, subscription, or QR image", "拖放导入 Clash YAML、订阅或二维码图片"));
    private async void OnRootDrop(object sender, DragEventArgs e) {
        if (_isDropping || _isAdding) return;
        _isDropping = true;
        try {
            var (paths, text, badStorage) = await ExtractDropPayloadAsync(e, msg => Ctrl.RaiseToast(msg, true));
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
        var localeTheme = (lang, ThemeKey);
        var structHash = ProfilesRenderHelper.ComputeSubscriptionsStructuralHash(subs, lang, ThemeKey);
        var aggHc = new HashCode();
        aggHc.Add(structHash);
        var dropDiags = subs.Count > 0 ? new NodeDropDiagnostics?[subs.Count] : [];
        var stateHashes = subs.Count > 0 ? new int[subs.Count] : [];
        for (var i = 0; i < subs.Count; i++) {
            var s = subs[i];
            var diag = Ctrl.GetProfileDropDiagnostics(s.Id);
            dropDiags[i] = diag;
            var sh = ProfilesRenderHelper.ComputeSubscriptionStateHash(
                s, Eq(s.Id, activeId), _updatingSubIds.Contains(s.Id), diag);
            stateHashes[i] = sh;
            aggHc.Add(sh);
        }
        var nextCardsHash = aggHc.ToHashCode();
        var localeChanged = _lastSubsLocaleTheme != localeTheme;
        if (!localeChanged && nextCardsHash == _lastCardsHash && _cardsStack.Children.Count > 0)
            return;
        _lastCardsHash = nextCardsHash;

        if (subs.Count == 0) {
            if (localeChanged || !_subsShowingEmpty || _cardsStack.Children.Count == 0) {
                if (localeChanged && _lastSubsLocaleTheme.HasValue) _remoteRebuildCount++;
                _cardsStack.Children.Clear();
                _subSlots.Clear();
                _subSlotById.Clear();
                _cardsStack.Children.Add(MakeEmptyPanel(
                    en ? "No remote subscriptions saved yet. Import a subscription URL or drop a file above."
                       : "暂无远程订阅，请在上方导入订阅链接或拖放本地文件。"));
                _subsShowingEmpty = true;
                _lastSubsLocaleTheme = localeTheme;
                _lastSubsStructHash = structHash;
            }
            return;
        }

        if (localeChanged || _cardsStack.Children.Count == 0) {
            if (_lastSubsLocaleTheme.HasValue && !_subsShowingEmpty) _remoteRebuildCount++;
            _cardsStack.Children.Clear();
            _subSlots.Clear();
            _subSlotById.Clear();
            _subsShowingEmpty = false;
            for (var i = 0; i < subs.Count; i++) {
                var s = subs[i];
                var slot = new SubscriptionCardSlot(this, s, Eq(s.Id, activeId), _updatingSubIds.Contains(s.Id),
                    dropDiags[i], stateHashes[i], lang, en);
                _subSlots.Add(slot);
                _subSlotById[s.Id] = slot;
                _cardsStack.Children.Add(slot.Root);
            }
            _lastSubsLocaleTheme = localeTheme;
            _lastSubsStructHash = structHash;
            return;
        }

        if (_subsShowingEmpty) {
            _cardsStack.Children.Clear();
            _subsShowingEmpty = false;
        }

        if (structHash == _lastSubsStructHash && _subSlots.Count == subs.Count && MatchesSubOrder(subs)) {
            for (var i = 0; i < subs.Count; i++) {
                var s = subs[i];
                if (_subSlots[i].SyncIfDirty(s, Eq(s.Id, activeId), _updatingSubIds.Contains(s.Id),
                    dropDiags[i], stateHashes[i]))
                    _remoteInPlaceUpdateCount++;
            }
            return;
        }

        var idxById = new Dictionary<string, int>(subs.Count, StringComparer.Ordinal);
        for (var i = 0; i < subs.Count; i++) idxById[subs[i].Id] = i;
        ProfilesRenderHelper.ReconcileKeyedSlots(
            subs, _subSlots, _subSlotById,
            static s => s.Id, static slot => slot.Id,
            s => {
                var idx = idxById[s.Id];
                return new SubscriptionCardSlot(this, s, Eq(s.Id, activeId), _updatingSubIds.Contains(s.Id),
                    dropDiags[idx], stateHashes[idx], lang, en);
            },
            (index, slot) => _cardsStack.Children.Insert(index, slot.Root),
            index => _cardsStack.Children.RemoveAt(index),
            (fromIdx, toIdx) => {
                var el = _cardsStack.Children[fromIdx];
                _cardsStack.Children.RemoveAt(fromIdx);
                _cardsStack.Children.Insert(toIdx, el);
            },
            (slot, s) => {
                var idx = idxById[s.Id];
                if (slot.SyncIfDirty(s, Eq(s.Id, activeId), _updatingSubIds.Contains(s.Id),
                    dropDiags[idx], stateHashes[idx]))
                    _remoteInPlaceUpdateCount++;
            });
        _lastSubsStructHash = structHash;
    }

    private bool MatchesSubOrder(IReadOnlyList<SubscriptionMetadata> subs) {
        for (var i = 0; i < subs.Count; i++)
            if (!Eq(_subSlots[i].Id, subs[i].Id)) return false;
        return true;
    }

    private bool MatchesLocalOrder(IReadOnlyList<CustomNodeRecord> nodes) {
        for (var i = 0; i < nodes.Count; i++)
            if (!Eq(_localSlots[i].Id, nodes[i].Id)) return false;
        return true;
    }

    private bool CheckCanBuildShareLink(ProxyNode node) {
        _localShareLinkCheckCount++;
        return ShareLinkParser.TryBuildShareLink(node, out _);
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
        var localeTheme = (en, ThemeKey);
        var structHash = ProfilesRenderHelper.ComputeLocalNodesStructuralHash(nodes, en, ThemeKey);
        var localeChanged = _lastLocalLocaleTheme != localeTheme;

        if (nodes.Count == 0) {
            if (localeChanged || !_localShowingEmpty || _localCardsStack.Children.Count == 0) {
                if (localeChanged && _lastLocalLocaleTheme.HasValue) _localRebuildCount++;
                _localCardsStack.Children.Clear();
                _localSlots.Clear();
                _localSlotById.Clear();
                _localCardsStack.Children.Add(MakeEmptyPanel(
                    en ? "No local nodes yet. Click Add Node above to add manually or import links."
                       : "暂无本地节点，点击右上角「添加节点」可手动填写或批量导入。"));
                _localShowingEmpty = true;
                _lastLocalLocaleTheme = localeTheme;
                _lastLocalStructHash = structHash;
            }
            return;
        }

        if (localeChanged || _localCardsStack.Children.Count == 0) {
            if (_lastLocalLocaleTheme.HasValue) _localRebuildCount++;
            _localCardsStack.Children.Clear();
            _localSlots.Clear();
            _localSlotById.Clear();
            _localShowingEmpty = false;
            for (var i = 0; i < nodes.Count; i++) {
                var rec = nodes[i];
                var contentHash = ProfilesRenderHelper.ComputeLocalNodeContentHash(rec.Node);
                var stateHash = ProfilesRenderHelper.ComputeLocalNodeStateHash(rec, contentHash);
                var slot = new LocalNodeCardSlot(this, rec, contentHash, stateHash, en);
                _localSlots.Add(slot);
                _localSlotById[rec.Id] = slot;
                _localCardsStack.Children.Add(slot.Root);
            }
            _lastLocalLocaleTheme = localeTheme;
            _lastLocalStructHash = structHash;
            return;
        }

        if (_localShowingEmpty) {
            _localCardsStack.Children.Clear();
            _localShowingEmpty = false;
        }

        if (structHash == _lastLocalStructHash && _localSlots.Count == nodes.Count && MatchesLocalOrder(nodes)) {
            for (var i = 0; i < nodes.Count; i++) {
                var rec = nodes[i];
                var contentHash = ProfilesRenderHelper.ComputeLocalNodeContentHash(rec.Node);
                var stateHash = ProfilesRenderHelper.ComputeLocalNodeStateHash(rec, contentHash);
                if (_localSlots[i].SyncIfDirty(rec, contentHash, stateHash))
                    _localInPlaceUpdateCount++;
            }
            return;
        }

        ProfilesRenderHelper.ReconcileKeyedSlots(
            nodes, _localSlots, _localSlotById,
            static r => r.Id, static slot => slot.Id,
            rec => {
                var contentHash = ProfilesRenderHelper.ComputeLocalNodeContentHash(rec.Node);
                var stateHash = ProfilesRenderHelper.ComputeLocalNodeStateHash(rec, contentHash);
                return new LocalNodeCardSlot(this, rec, contentHash, stateHash, en);
            },
            (index, slot) => _localCardsStack.Children.Insert(index, slot.Root),
            index => _localCardsStack.Children.RemoveAt(index),
            (fromIdx, toIdx) => {
                var el = _localCardsStack.Children[fromIdx];
                _localCardsStack.Children.RemoveAt(fromIdx);
                _localCardsStack.Children.Insert(toIdx, el);
            },
            (slot, rec) => {
                var contentHash = ProfilesRenderHelper.ComputeLocalNodeContentHash(rec.Node);
                var stateHash = ProfilesRenderHelper.ComputeLocalNodeStateHash(rec, contentHash);
                if (slot.SyncIfDirty(rec, contentHash, stateHash))
                    _localInPlaceUpdateCount++;
            });
        _lastLocalStructHash = structHash;
    }

    private sealed class SubscriptionCardSlot {
        private readonly string _lang;
        private readonly bool _en;
        private readonly Border _chip;
        private readonly TextBlock _titleText, _metaText, _actionLabel, _splitLabel;
        private readonly BadgeSlot _activeBadge, _nodesBadge, _dropBadge, _providersBadge, _overrideBadge, _autoBadge, _expiryBadge;
        private readonly Grid _quotaTrack;
        private readonly ColumnDefinition _quotaFill, _quotaRest;
        private readonly Button _actionBtn, _openPageBtn;
        private readonly SplitButton _splitBtn;
        private readonly ProgressRing _updRing;
        private readonly FontIcon _updIcon;
        private readonly MenuFlyoutItem _openPageItem, _dropDiagItem, _rollbackItem;
        private string _subName = "", _quotaA11y = "", _splitA11y = "";
        private string? _webPageUrl;
        private bool _isActive;
        private NodeDropDiagnostics? _dropDiag;
        private int _lastStateHash;

        public string Id { get; }
        public Border Root { get; }

        public SubscriptionCardSlot(
            ProfilesView owner, SubscriptionMetadata sub, bool isActive, bool isUpdating,
            NodeDropDiagnostics? dropDiag, int stateHash, string lang, bool en) {
            (Id, _lang, _en) = (sub.Id, lang, en);
            _chip = MakeIconChip(isActive ? "\uE73E" : "\uE8B7", isActive ? StatusGreen : AccentBlue, 32, 15, 6);
            _activeBadge = new BadgeSlot(I18n.T("subs.active", lang), "pass") { Visibility = Visibility.Collapsed };
            _nodesBadge = new BadgeSlot();
            _dropBadge = new BadgeSlot { Visibility = Visibility.Collapsed };
            _providersBadge = new BadgeSlot { Visibility = Visibility.Collapsed };
            _overrideBadge = new BadgeSlot(en ? "Override" : "已覆写", "accent") { Visibility = Visibility.Collapsed };
            _autoBadge = new BadgeSlot { Visibility = Visibility.Collapsed };
            _expiryBadge = new BadgeSlot { Visibility = Visibility.Collapsed };
            var subBadges = HStack(6, _activeBadge, _nodesBadge, _dropBadge, _providersBadge, _overrideBadge, _autoBadge, _expiryBadge);
            _titleText = Txt("", 14.5, bold: true, ellipsis: true);
            var titleRow = HTrimRow("*,Auto", 8, _titleText, subBadges);
            _metaText = Txt("", 12, subtle: true, ellipsis: true);
            (_quotaTrack, _quotaFill, _quotaRest, _) = CreateProportionalTrack(BrushOf(AccessibleAccentColor()), 5, 2.5);
            _quotaTrack.HorizontalAlignment = HAlign.Stretch;
            _quotaTrack.MaxWidth = 400;
            _quotaTrack.Visibility = Visibility.Collapsed;
            var mid = VCenter(4, titleRow, _metaText, _quotaTrack);

            _actionBtn = CreateActionButton(null, "", out _actionLabel, out var actionRing, out _,
                withRing: true, accent: !isActive, fontSize: 13, padding: new(14, 0, 14, 0));
            _actionBtn.MinWidth = 76;
            owner.OnClickSafe(_actionBtn, async () => {
                if (!_isActive) {
                    var actRes = await owner.Ctrl.ActivateSubscriptionWithResultAsync(Id);
                    owner.HandleActivationResult(Id, _subName, actRes);
                    owner.Refresh();
                    return;
                }
                var hadLocal = owner.Ctrl.Store.HasEnabledCustomNodes();
                await owner.Ctrl.DeactivateSubscriptionAsync(); owner.Refresh();
                owner.Toast(hadLocal ? "Subscription disabled; now using local nodes with built-in rules."
                                     : "Subscription disabled and core stopped.",
                            hadLocal ? "已停用远程订阅，当前仅使用本地节点与内置规则。"
                                     : "已停用远程订阅（当前无启用的本地节点，已停止内核）。");
            }, ring: actionRing);

            _openPageBtn = MakeBtn(padding: new(8, 0, 8, 0));
            _openPageBtn.Height = 32;
            _openPageBtn.MinHeight = 32;
            _openPageBtn.Content = FluentIcon("\uE8A7", 13);
            _openPageBtn.Visibility = Visibility.Collapsed;
            _openPageBtn.Click += (_, _) => {
                if (!string.IsNullOrWhiteSpace(_webPageUrl)) TryOpenShellTarget(_webPageUrl);
            };

            _openPageItem = MakeMenuItem(I18n.T("subs.openPage", lang), "\uE8A7", () => {
                if (!string.IsNullOrWhiteSpace(_webPageUrl)) TryOpenShellTarget(_webPageUrl);
            });
            _dropDiagItem = MakeAsyncMenuItem("", "\uE7BA", owner.Ctrl, async () => {
                if (_dropDiag is { HasDrops: true } diag) {
                    await AD.ShowDropDiagnosticsDialogAsync(owner.XamlRoot, owner.Ctrl,
                        _en ? $"Skipped Entries · {_subName}" : $"跳过明细 · {_subName}", diag, _isActive);
                }
            });
            _rollbackItem = MakeAsyncMenuItem(I18n.T("subs.rollback", lang), "\uE7A7", owner.Ctrl, async () => {
                if (owner.Ctrl.Store.GetSubscriptionMetadata(Id) is not { } latest) { owner.Refresh(); return; }
                var ok = await AD.ShowDeleteConfirmDialogAsync(owner.XamlRoot,
                    _en ? "Rollback Profile Content" : "回滚订阅内容",
                    _en ? $"Rollback content and nodes of '{latest.Name}' to the previous version? "
                            + "Profile name, URL, and update preferences will be preserved."
                        : $"确定将订阅「{latest.Name}」的节点和配置内容回滚到上一版本吗？配置名称、订阅地址和更新偏好将保持不变。",
                    I18n.T("subs.rollback", _lang), _en ? "Cancel" : "取消");
                if (!ok) return;
                await owner.Ctrl.RollbackSubscriptionAsync(Id); owner.Refresh();
                owner.Toast($"Rolled back content of '{latest.Name}' (name, URL, and update preferences preserved).",
                    $"已回滚「{latest.Name}」的配置内容（名称、订阅地址与更新偏好保持不变）。");
            });

            var menu = MakeFlyout(FlyoutPlacementMode.BottomEdgeAlignedRight,
                MakeAsyncMenuItem(I18n.T("subs.edit", lang), "\uE70F", owner.Ctrl, async () => {
                    if (owner.Ctrl.Store.GetSubscriptionMetadata(Id) is not { } latest) { owner.Refresh(); return; }
                    if (await AD.ShowProfileMetadataDialogAsync(owner.XamlRoot, owner.Ctrl, latest)) owner.Refresh();
                }),
                MakeAsyncMenuItem(I18n.T("subs.editRaw", lang), "\uE943", owner.Ctrl, async () => {
                    if (owner.Ctrl.Store.GetSubscriptionMetadata(Id) == null) { owner.Refresh(); return; }
                    if (await AD.ShowRawProfileEditorDialogAsync(owner.XamlRoot, owner.Ctrl, Id)) {
                        owner.HandleRawSaveOutcome(Id, _subName);
                        owner.Refresh();
                    }
                }),
                MakeAsyncMenuItem(I18n.T("subs.editOverride", lang), "\uE71D", owner.Ctrl, async () => {
                    if (owner.Ctrl.Store.GetSubscriptionMetadata(Id) == null) { owner.Refresh(); return; }
                    if (await AD.ShowProfileOverrideEditorDialogAsync(owner.XamlRoot, owner.Ctrl, Id)) owner.Refresh();
                }),
                _openPageItem,
                _dropDiagItem,
                _rollbackItem,
                new MenuFlyoutSeparator(),
                MakeAsyncMenuItem(I18n.T("subs.delete", lang), "\uE74D", owner.Ctrl, async () => {
                    if (owner.Ctrl.Store.GetSubscriptionMetadata(Id) is not { } latest) { owner.Refresh(); return; }
                    await owner.DeleteSubscriptionAsync(latest, _en);
                }, danger: true));

            _updRing = MakeProgressRing(14, isUpdating);
            _updIcon = Align(FluentIcon("\uE72C", 13), v: VAlign.Center);
            _splitLabel = Txt("", 13);
            _splitBtn = new SplitButton {
                Height = 32, MinHeight = 32, CornerRadius = new(6), VerticalAlignment = VAlign.Center,
                Flyout = menu, Content = HStack(6, _updRing, _updIcon, _splitLabel)
            };
            _splitBtn.Click += async (_, _) => await owner.OnSubscriptionPrimaryActionAsync(Id, _splitBtn, _updRing, _updIcon);
            Root = MakePanel(Cols("Auto,*,Auto", 12, _chip, mid, HStack(8, _openPageBtn, _actionBtn, _splitBtn)), new(12, 8, 12, 8));
            Apply(sub, isActive, isUpdating, dropDiag, stateHash);
        }

        public bool SyncIfDirty(
            SubscriptionMetadata sub, bool isActive, bool isUpdating, NodeDropDiagnostics? dropDiag, int stateHash) {
            if (stateHash == _lastStateHash) return false;
            Apply(sub, isActive, isUpdating, dropDiag, stateHash);
            return true;
        }

        private void Apply(
            SubscriptionMetadata sub, bool isActive, bool isUpdating, NodeDropDiagnostics? dropDiag, int stateHash) {
            (_lastStateHash, _isActive, _subName, _webPageUrl, _dropDiag) =
                (stateHash, isActive, sub.Name, sub.WebPageUrl, dropDiag);

            UpdateIconChip(_chip, isActive ? "\uE73E" : "\uE8B7", isActive ? StatusGreen : AccentBlue);
            if (isActive) {
                (Root.Background, Root.BorderBrush) = (SelectedSurfaceBrush(), SelectedBorderBrush());
                Root.BorderThickness = new(IsHighContrast ? 2 : 1);
            } else {
                (Root.Background, Root.BorderBrush, Root.BorderThickness) = (Pal[1], Pal[3], new(1));
            }

            SetText(_titleText, sub.Name);
            _activeBadge.SetVisible(isActive);
            _nodesBadge.Set(_en ? $"{sub.NodeCount} nodes" : $"{sub.NodeCount} 节点", "accent");
            if (dropDiag is { HasDrops: true }) {
                _dropBadge.Set(_en ? $"{dropDiag.SkippedCount} skipped" : $"跳过 {dropDiag.SkippedCount}", "warn");
                SetToolTipIfChanged(_dropBadge, dropDiag.FormatReasonSummary(_en));
                _dropBadge.SetVisible(true);
            } else {
                _dropBadge.SetVisible(false);
            }
            if (sub.ProviderCount > 0) {
                _providersBadge.Set(_en ? $"{sub.ProviderCount} providers" : $"{sub.ProviderCount} 代理集", "teal");
                _providersBadge.SetVisible(true);
            } else {
                _providersBadge.SetVisible(false);
            }
            _overrideBadge.SetVisible(!string.IsNullOrWhiteSpace(sub.OverrideYaml));
            if (sub.AutoUpdateMinutes > 0) {
                _autoBadge.Set(_en ? $"Auto {sub.AutoUpdateMinutes}m" : "自动更新", "indigo");
                _autoBadge.SetVisible(true);
            } else {
                _autoBadge.SetVisible(false);
            }

            int? daysLeft = sub.UserInfo?.Expire is > 0 && TryParseUnixTimestamp(sub.UserInfo.Expire.Value, out var utc)
                ? (int)Math.Ceiling((utc.ToLocalTime() - DateTimeOffset.Now).TotalDays) : null;
            if (daysLeft is { } d) {
                _expiryBadge.Set(d < 0 ? (_en ? "Expired" : "已过期") : (_en ? $"{d}d left" : $"剩余 {d} 天"),
                    d < 0 ? "fail" : d <= 7 ? "warn" : "neutral");
                _expiryBadge.SetVisible(true);
            } else {
                _expiryBadge.SetVisible(false);
            }

            long used = (sub.UserInfo?.Upload ?? 0) + (sub.UserInfo?.Download ?? 0), total = sub.UserInfo?.Total ?? 0;
            var quota = total > 0 ? $"  ·  {I18n.FormatBytes(used)} / {I18n.FormatBytes(total)}" : "";
            SetText(_metaText, $"{(_en ? "Updated " : "更新于 ")}{FormatUnixLocal(sub.UpdatedAt)}{quota}");
            if (total > 0) {
                SetVis(_quotaTrack, true);
                SetProportionalTrack(_quotaFill, _quotaRest, Math.Clamp((double)used / total, 0, 1));
                SetA11yNameCached(_quotaTrack, $"{sub.Name} {(_en ? "quota usage" : "流量使用率")}", ref _quotaA11y);
            } else {
                SetVis(_quotaTrack, false);
            }

            SetText(_actionLabel, I18n.T(isActive ? "subs.disable" : "subs.enable", _lang));
            var wantAccent = !isActive;
            SetStyle(_actionBtn, wantAccent ? TryGetStyle("AccentButtonStyle") : null);
            if (wantAccent) {
                if (_actionLabel.ReadLocalValue(TextBlock.ForegroundProperty) != DependencyProperty.UnsetValue)
                    _actionLabel.ClearValue(TextBlock.ForegroundProperty);
            } else {
                _actionLabel.Foreground = Pal[6];
            }

            var hasWebPage = !string.IsNullOrWhiteSpace(sub.WebPageUrl);
            SetVis(_openPageBtn, hasWebPage);
            SetVis(_openPageItem, hasWebPage);
            if (hasWebPage) {
                var openPageLabel = I18n.T("subs.openPage", _lang);
                SetA11y(_openPageBtn, $"{openPageLabel} {sub.Name}", openPageLabel);
            }

            if (dropDiag is { HasDrops: true }) {
                _dropDiagItem.Text = _en ? $"Skipped Details ({dropDiag.SkippedCount})" : $"跳过详情（{dropDiag.SkippedCount}）";
                SetVis(_dropDiagItem, true);
            } else {
                SetVis(_dropDiagItem, false);
            }
            SetVis(_rollbackItem, sub.CanRollback);

            var hasUrl = !string.IsNullOrWhiteSpace(sub.Url);
            SetRingActive(_updRing, isUpdating);
            _updIcon.Glyph = hasUrl ? "\uE72C" : "\uE943";
            SetVis(_updIcon, !isUpdating);
            var splitLbl = hasUrl ? I18n.T("subs.update", _lang) : "YAML";
            SetText(_splitLabel, splitLbl);
            _splitBtn.IsEnabled = !isUpdating;
            SetA11yNameCached(_splitBtn, $"{splitLbl} {sub.Name}", ref _splitA11y);
        }
    }

    private sealed class LocalNodeCardSlot {
        private readonly ProfilesView _owner;
        private readonly bool _en;
        private readonly Border _chip;
        private readonly TextBlock _titleText, _subLine;
        private readonly BadgeSlot _typeBadge, _tlsBadge, _dialerBadge, _disabledBadge;
        private readonly StackPanel _haloBadgesPanel;
        private readonly List<BadgeSlot> _haloBadges = [];
        private readonly ToggleSwitch _toggle;
        private readonly Action<bool> _setToggleOn;
        private readonly Button _copyBtn, _qrBtn, _editBtn, _delBtn;
        private bool _hasContent, _canShare;
        private int _lastContentHash, _lastStateHash;

        public string Id { get; }
        public Border Root { get; }

        public LocalNodeCardSlot(ProfilesView owner, CustomNodeRecord rec, int contentHash, int stateHash, bool en) {
            (_owner, Id, _en) = (owner, rec.Id, en);
            _chip = MakeIconChip("\uE774", rec.Enabled ? AccentIndigo : MutedGray, 32, 15, 6);
            _typeBadge = new BadgeSlot();
            _tlsBadge = new BadgeSlot { Visibility = Visibility.Collapsed };
            _haloBadgesPanel = HStack(6);
            _haloBadgesPanel.Visibility = Visibility.Collapsed;
            _dialerBadge = new BadgeSlot { Visibility = Visibility.Collapsed };
            _disabledBadge = new BadgeSlot(en ? "Disabled" : "已停用") { Visibility = Visibility.Collapsed };
            var badgesRow = HStack(6, _typeBadge, _tlsBadge, _haloBadgesPanel, _dialerBadge, _disabledBadge);
            _titleText = Txt("", 14, bold: true, ellipsis: true);
            _subLine = Txt("", 12, subtle: true, mono: true, ellipsis: true);
            var mid = VCenter(3, HTrimRow("*,Auto", 8, _titleText, badgesRow), _subLine);

            _toggle = CreateGuardedToggle(rec.Enabled, "", owner._togglingNodeIds, Id,
                () => owner.Ctrl.Store.GetCustomNode(Id)?.Enabled, async want => {
                    var cur = owner.Ctrl.Store.GetCustomNode(Id);
                    if (cur == null || cur.Enabled == want) return;
                    cur.Enabled = want; await owner.Ctrl.SaveCustomNodeAsync(cur);
                }, owner.Ctrl, out _setToggleOn, onFinally: owner.Refresh, syncInFinally: true);

            _copyBtn = MakeIconButton("\uE71B", out _, 13);
            _copyBtn.Visibility = Visibility.Collapsed;
            _copyBtn.Click += (_, _) => {
                if (owner.Ctrl.Store.GetCustomNode(Id) is not { } latest) { owner.Refresh(); return; }
                TryCopyNodeShareLink(latest.Node, owner.Ctrl);
            };

            _qrBtn = MakeIconButton("\uED14", out _, 13);
            _qrBtn.Visibility = Visibility.Collapsed;
            owner.OnClickSafe(_qrBtn, async () => {
                if (owner.Ctrl.Store.GetCustomNode(Id) is not { } latest) { owner.Refresh(); return; }
                await AD.ShowNodeQrCodeDialogAsync(owner.XamlRoot, owner.Ctrl, latest.Node);
            });

            _editBtn = MakeIconButton("\uE70F", out _, 13);
            owner.OnClickSafe(_editBtn, async () => {
                if (owner.Ctrl.Store.GetCustomNode(Id) is not { } latest) { owner.Refresh(); return; }
                if (await AD.ShowCustomNodeDialogAsync(owner.XamlRoot, owner.Ctrl, latest)) owner.Refresh();
            });

            _delBtn = MakeIconButton("\uE74D", out var delIcon, 13);
            delIcon.Foreground = BrushOf(AccessibleDangerColor());
            owner.OnClickSafe(_delBtn, async () => {
                if (owner.Ctrl.Store.GetCustomNode(Id) is not { } latest) { owner.Refresh(); return; }
                var nodeName = latest.Node.Name;
                if (!await ConfirmDeleteAsync(owner.XamlRoot, _en, "Delete Local Node", "删除本地节点",
                    $"Delete local node '{nodeName}'?", $"确定要删除本地节点「{nodeName}」吗？删除后无法恢复。")) return;
                if (await owner.Ctrl.RemoveCustomNodeAsync(Id)) {
                    owner.Toast($"Removed local node '{nodeName}'.", $"已删除本地节点「{nodeName}」。"); owner.Refresh();
                }
            });

            Root = MakePanel(Cols("Auto,*,Auto", 12, _chip, mid, HStack(6, _toggle, _copyBtn, _qrBtn, _editBtn, _delBtn)), new(12, 8, 12, 8));
            Apply(rec, contentHash, stateHash);
        }

        public bool SyncIfDirty(CustomNodeRecord rec, int contentHash, int stateHash) {
            if (_hasContent && stateHash == _lastStateHash) return false;
            Apply(rec, contentHash, stateHash);
            return true;
        }

        private void Apply(CustomNodeRecord rec, int contentHash, int stateHash) {
            _lastStateHash = stateHash;
            Root.Opacity = rec.Enabled ? 1.0 : 0.65;
            UpdateIconChip(_chip, "\uE774", rec.Enabled ? AccentIndigo : MutedGray);
            _disabledBadge.SetVisible(!rec.Enabled);
            _setToggleOn(rec.Enabled);

            if (_hasContent && contentHash == _lastContentHash) return;
            _hasContent = true;
            _lastContentHash = contentHash;

            var n = rec.Node;
            var (dp, isHalo) = (ProxyProtocolCatalog.ExtractDialerProxy(n), EqI(n.Type, "halo"));
            var haloTags = isHalo ? CoreConfigBuilder.GetHaloFeatureTags(n) : [];
            _typeBadge.Set(n.Type.ToUpperInvariant(), "indigo");
            if (!isHalo && n.Tls == true) {
                _tlsBadge.Set(n.Reality != null ? "REALITY" : "TLS", "teal");
                _tlsBadge.SetVisible(true);
            } else {
                _tlsBadge.SetVisible(false);
            }
            if (haloTags.Length > 0) {
                SetVis(_haloBadgesPanel, true);
                for (var i = 0; i < haloTags.Length; i++) {
                    BadgeSlot slot;
                    if (i < _haloBadges.Count) {
                        slot = _haloBadges[i];
                    } else {
                        slot = new BadgeSlot();
                        _haloBadges.Add(slot);
                        _haloBadgesPanel.Children.Add(slot);
                    }
                    slot.Set(haloTags[i], "teal");
                    slot.SetVisible(true);
                }
                for (var i = haloTags.Length; i < _haloBadges.Count; i++) _haloBadges[i].SetVisible(false);
            } else {
                SetVis(_haloBadgesPanel, false);
            }
            if (dp != null) {
                _dialerBadge.Set(_en ? $"Via {StripLeadingFlagRunes(dp)}" : $"前置: {StripLeadingFlagRunes(dp)}", "teal");
                _dialerBadge.SetVisible(true);
            } else {
                _dialerBadge.SetVisible(false);
            }

            SetText(_titleText, n.Name);
            var feat = isHalo ? $"  ·  {string.Join(" · ", haloTags)}"
                : !string.IsNullOrWhiteSpace(n.Network) && !EqI(n.Network, "tcp") ? $"  ·  {n.Network}" : "";
            var sni = !string.IsNullOrWhiteSpace(n.Servername) ? $"  ·  {n.Servername}" : "";
            SetText(_subLine, $"{n.Server}:{n.Port}{feat}{sni}");

            _canShare = _owner.CheckCanBuildShareLink(n);
            SetVis(_copyBtn, _canShare);
            SetVis(_qrBtn, _canShare);
            SetA11y(_toggle, _en ? $"Enable {n.Name}" : $"启用 {n.Name}");
            if (_canShare) {
                SetA11y(_copyBtn, _en ? $"Copy share link for {n.Name}" : $"复制 {n.Name} 分享链接", _en ? "Copy Share Link" : "复制分享链接");
                SetA11y(_qrBtn, _en ? $"Show QR code for {n.Name}" : $"显示 {n.Name} 二维码", _en ? "Show QR Code" : "显示二维码");
            }
            SetA11y(_editBtn, _en ? $"Edit {n.Name}" : $"编辑 {n.Name}", _en ? "Edit" : "编辑");
            SetA11y(_delBtn, _en ? $"Delete {n.Name}" : $"删除 {n.Name}", _en ? "Delete" : "删除");
        }
    }
}
