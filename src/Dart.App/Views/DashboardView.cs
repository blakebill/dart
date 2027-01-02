using Dart.App.Controls;
using Dart.App.Helpers;
using Dart.Core.Localization;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Runtime;
using Dart.Core.Smart;
using Dart.Core.Storage;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;
using static System.Math;
using static Dart.App.Helpers.UiKit;
using static Microsoft.UI.Xaml.Visibility;
using AD = Dart.App.Dialogs.AppDialogs;
using HAlign = Microsoft.UI.Xaml.HorizontalAlignment;
using VAlign = Microsoft.UI.Xaml.VerticalAlignment;

namespace Dart.App.Views;

[Bindable]
public sealed partial class DashboardView : ShellPageBase {
    private enum RecoveryActionKind { None, Recheck, RetryTx, RetryCore }
    private static readonly (string Key, string? Glyph)[] ModeSpecs =
        [("rule", "\uE8AB"), ("global", "\uE774"), ("direct", "\uE896"), ("block", "\uE733")];

    private readonly Border _statusIconBox = MakeIconChip("\uE950", AccentBlue, 38, 18, 8),
        _setupStep1Icon = MakeIconChip("\uE896", AccentBlue, 28, 13, 14),
        _setupStep2Icon = MakeIconChip("\uE753", AccentBlue, 28, 13, 14);
    private readonly TextBlock _heroHeadline = Txt(size: 18, bold: true, ellipsis: true),
        _heroSubtitle = Txt(size: 11.5, subtle: true, ellipsis: true),
        _routeLinkText = new() { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis },
        _kpiConnsText = new() { Text = "0", FontSize = 16, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
        _kpiNodesText = new() { Text = "0", FontSize = 16, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
        _heroPingText = Txt(size: 11.5), _masterPowerLabel = new() { FontSize = 13, FontWeight = FontWeights.SemiBold },
        _downSpeedVal = Txt("↓ 0 B/s", 15, bold: true, ellipsis: true), _downTotalText = Txt(size: 11, subtle: true, ellipsis: true),
        _upSpeedVal = Txt("↑ 0 B/s", 15, bold: true, ellipsis: true), _upTotalText = Txt(size: 11, subtle: true, ellipsis: true),
        _setupStep1Desc = Txt(size: 12, subtle: true, wrap: true),
        _setupInstallStatus = Txt(size: 11.5, subtle: true, wrap: true),
        _setupStep2ReadyDesc = Txt(size: 12, subtle: true, wrap: true),
        _smartTelemetryText = Txt(size: 11.5, subtle: true, ellipsis: true),
        _haloTelemetryText = Txt(size: 11.5, subtle: true, ellipsis: true);
    private readonly BadgeSlot _heroStateBadge = new(), _coreUpdateBadge = new(), _peakBadge = new(),
        _setupStep1Badge = new(), _setupStep2Badge = new(),
        _kpiQualityBadge = new() { Margin = new(0, 2, 0, 0), HorizontalAlignment = HAlign.Left };
    private readonly ProgressBar _setupInstallProgress = new() { Minimum = 0, Maximum = 100, Visibility = Collapsed };
    private readonly ProgressRing _heroPingRing = MakeProgressRing(12), _masterPowerRing = MakeProgressRing(14);
    private ProgressRing _sysProxyRing = null!, _tunRing = null!;
    private readonly FontIcon _masterPowerIcon = FluentIcon("\uE768", 12);
    private readonly InfoBar _missingCoreBar = MakeInfoBar(InfoBarSeverity.Warning),
        _startupIssueBar = MakeInfoBar(InfoBarSeverity.Warning, open: false, closable: true),
        _recoveryBar = MakeInfoBar(InfoBarSeverity.Warning), _consistencyBar = MakeInfoBar(InfoBarSeverity.Warning);
    private readonly Button _missingCoreActionBtn = MakeBtn(fontSize: 12),
        _startupPrimaryBtn = Id(MakeBtn(fontSize: 12), "DashboardStartupPrimaryButton"),
        _startupLogsBtn = Id(MakeBtn(fontSize: 12), "DashboardStartupLogsButton"),
        _recoveryDetailsBtn = Id(MakeBtn(fontSize: 12), "DashboardRecoveryDetailsButton"),
        _recoveryActionBtn = Id(MakeBtn(fontSize: 12), "DashboardRetryRecoveryButton"),
        _consistencyRetryBtn = Id(MakeBtn(fontSize: 12), "DashboardRetryApplyButton");
    private readonly ToggleSwitch _sysProxySwitch = Id(new ToggleSwitch(), "DashboardSystemProxySwitch"),
        _tunSwitch = Id(new ToggleSwitch(), "DashboardTunSwitch");
    private readonly Grid _controlsRow = new() { ColumnSpacing = 8, RowSpacing = 8 },
        _tier2Grid = new() { ColumnSpacing = 10, RowSpacing = 10 }, _tier3Grid = new() { ColumnSpacing = 10, RowSpacing = 10 };
    private readonly StackPanel _rootStack = new() { Spacing = 10 }, _activeSubBox = new() { Spacing = 6 },
        _activeSubContent = new() { Spacing = 6 }, _eventsList = new() { Spacing = 6 };
    private readonly TrafficChartControl _chart = new(60) { Height = 104 };
    private Button _coreUpdateBtn = null!, _heroPingBtn = null!, _masterPowerBtn = null!,
        _setupInstallBtn = null!, _setupAddLocalBtn = null!, _setupImportBtn = null!;
    private TextBlock _setupInstallLabel = null!, _setupImportLabel = null!;
    private ProgressRing? _setupInstallRing, _setupImportRing;
    private FontIcon? _setupInstallIcon, _setupImportIcon;
    private TextBox _setupNameInput = null!, _setupUrlInput = null!;
    private CheckBox _setupAutoStartCheck = null!;
    private StackPanel _setupCard = null!, _setupStep2FormHost = null!, _setupFormBtnsRow = null!, _setupActionBtnsRow = null!;
    private Grid _setupFormGrid = null!, _setupActionsGrid = null!;
    private HyperlinkButton _routeLinkBtn = null!, _kpiConnsLink = null!, _kpiNodesLink = null!, _setupManageCoreLink = null!;
    private SelectorBar _modeBar = null!;
    private Action<string[]?, string?> _syncModeBar = null!;
    private Grid _heroBanner = null!;
    private FrameworkElement _leftT2Header = null!, _leftT2SeriesRow = null!;
    private Border _heroContainer = null!, _modePanel = null!, _sysProxyCard = null!, _tunCard = null!, _chartSubPanel = null!,
        _kpiQualityBox = null!;
    private Border[] _tierPanels = [];
    private bool _isCompactWidth, _narrowHero, _suppressSwitchEvents, _hasInitialSyncRender,
        _isSetupInstalling, _isSetupImporting, _isSetupDropping, _setupCompact, _setupCoreInstalled;
    private int _controlsLayoutTier = -1, _maxEventRows = 4, _lastActiveSubHash, _lastActiveSubThemeKey = -1, _lastEventsHash;
    private bool _hasActiveProfileSummaryCache;
    private (long StoreEpoch, long StoreMutationVersion, long CustomNodesVersion, string? ActiveProfileId) _activeProfileSummaryCacheKey;
    private ActiveProfileSummary _cachedActiveProfileSummary;
    private double _lastHeroH, _lastSeriesH, _lastTier3H;
    private string _lastStaticStringsKey = "", _lastSessionKey = "", _lastCoreUpdateTip = "";
    private string? _lastResolvedNode, _recoveryRetryTxId;
    private TrafficSample? _deferredTrafficSample;
    private SmartInspectResponse? _smartInspect;
    private HaloHealthResponse? _haloHealth;
    private HaloPerformanceResponse? _haloPerf;
    private RecoveryActionKind _recoveryActionKind;
    private DispatcherQueueTimer? _entranceTrafficFlushTimer;

    public override string TabKey => "dashboard";
    internal bool HasRenderedInitialSyncForTest =>
        Initialized && _hasInitialSyncRender && _activeSubBox.Children.Count > 0 && _eventsList.Children.Count > 0;
    internal bool HasRenderedTrafficCurveForTest => _chart.HasRenderedNonZeroCurveForTest;
    internal bool IsDashboardLayoutUnclippedForTest =>
        _modeBar.ActualWidth > 0
        && _modeBar.ActualWidth <= _modePanel.ActualWidth - _modePanel.Padding.Left - _modePanel.Padding.Right + 1.0
        && _kpiQualityBadge.ActualWidth > 0
        && _kpiQualityBadge.ActualWidth <= _kpiQualityBox.ActualWidth - _kpiQualityBox.Padding.Left - _kpiQualityBox.Padding.Right + 1.0
        && (LastViewportWidth < 720 || _controlsLayoutTier == 0)
        && (_isCompactWidth || (_chart.Height <= 104.5 && LastViewportHeight < 612)
            || _rootStack.ActualHeight <= LastViewportHeight + 1.5);
    internal string GetDashboardLayoutDiagForTest() =>
        $"vp=({LastViewportWidth:F0}x{LastViewportHeight:F0}), rootH={_rootStack.ActualHeight:F1}, " +
        $"chartH={_chart.Height:F1}, tier={_controlsLayoutTier}, " +
        $"modeW={_modeBar.ActualWidth:F1}/{_modePanel.ActualWidth:F1}, " +
        $"qualW={_kpiQualityBadge.ActualWidth:F1}/{_kpiQualityBox.ActualWidth:F1}";
    public DashboardView() => NavigationCacheMode = NavigationCacheMode.Enabled;
    protected override void OnPageEntered(NavigationEventArgs e, bool wasInit) {
        if (!App.CurrentApp.IsUiSelfTestMode && AreAnimationsEnabled())
            _chart.SuppressScrollbarJitterUntilTick = EnteredTick + EntranceSettleWindowMs;
        if (wasInit) RenderDashboardInitialSync();
    }
    protected override void OnPageLeft() {
        _entranceTrafficFlushTimer?.Stop();
        (_deferredTrafficSample, _chart.SuppressScrollbarJitterUntilTick) = (null, 0);
    }
    protected override Task RefreshCoreAsync(CoreRuntimeStatus? s, bool f) => RefreshAsync(s, f);
    protected override void OnViewReady() {
        var s = Ctrl.Store.GetSettings();
        ResetThroughputReadouts(s.Language); ApplyStaticStrings(s);
        RenderDashboardInitialSync();
    }
    private TextBlock LocTxt(string? key, string en = "", string zh = "", bool header = false) {
        var tb = header ? MakeSectionHeader("") : Txt(size: 11.5, subtle: true, ellipsis: true);
        OnLoc((l, isEn) => tb.Text = key != null ? I18n.T(key, l) : (isEn ? en : zh)); return tb;
    }
    private HyperlinkButton NavLink(string tab, double fs, Thickness pad, bool semi = false) {
        var b = new HyperlinkButton { Padding = pad, FontSize = fs, VerticalAlignment = VAlign.Center };
        if (semi) b.FontWeight = FontWeights.SemiBold;
        b.Click += (_, _) => Shell.NavigateToTab(tab); return b;
    }
    private HyperlinkButton LocLink(string tab, string? key, string en = "", string zh = "") {
        var b = NavLink(tab, 11.5, new(6, 1, 6, 1));
        OnLoc((l, isEn) => b.Content = key != null ? I18n.T(key, l) : (isEn ? en : zh)); return b;
    }

    protected override void BuildView() {
        AutomationProperties.SetHeadingLevel(_heroHeadline, AutomationHeadingLevel.Level2);
        _masterPowerBtn = Id(new Button {
            MinWidth = 112, Height = 34, CornerRadius = new(6), VerticalAlignment = VAlign.Center,
            AccessKey = "K", Content = Align(HStack(8, _masterPowerRing, _masterPowerIcon, _masterPowerLabel), HAlign.Center)
        }, "DashboardMasterPowerButton");
        _masterPowerBtn.Click += async (_, _) => await Shell.ToggleCoreWithUiAsync();
        AttachHoverSpringScale(_masterPowerBtn, 1.045f);
        _routeLinkBtn = NavLink("nodes", 12, new(4, 1, 4, 1));
        _routeLinkBtn.Content = _routeLinkText;
        _heroPingBtn = new() {
            Padding = new(10, 3, 10, 3), CornerRadius = new(6), FontSize = 11.5,
            VerticalAlignment = VAlign.Center, Content = HStack(6, _heroPingRing, _heroPingText)
        };
        OnClickSafe(_heroPingBtn, ProbeResolvedNodeAsync, disableSelf: true, ring: _heroPingRing);
        _coreUpdateBtn = new() {
            Padding = new(0), MinWidth = 0, MinHeight = 0, BorderThickness = new(0), CornerRadius = new(4),
            Background = TransparentBrush, VerticalAlignment = VAlign.Center, Visibility = Collapsed, Content = _coreUpdateBadge
        };
        _coreUpdateBtn.Click += (_, _) => _ = OpenCoreManageAsync(); _missingCoreActionBtn.Click += (_, _) => _ = OpenCoreManageAsync();
        _missingCoreBar.ActionButton = _missingCoreActionBtn;
        _startupIssueBar.CloseButtonClick += (_, _) => {
            SetVis(_startupIssueBar, false);
            Ctrl.ClearStartupIssue();
        };
        OnClickSafe(_startupPrimaryBtn, async () => {
            if (!Ctrl.Core.IsRunning) await Shell.ToggleCoreWithUiAsync();
        }, disableSelf: true);
        _startupLogsBtn.Click += (_, _) => Shell.NavigateToTab("logs");
        var startupActions = HStack(6, _startupPrimaryBtn, _startupLogsBtn);
        (startupActions.Margin, _startupIssueBar.Content) = (new(0, 2, 0, 10), startupActions);
        OnClickSafe(_recoveryDetailsBtn, async () => {
            try { await AD.ShowPendingRecoveryDialogAsync(XamlRoot, Ctrl); } finally { if (IsPageActive) await RefreshAsync(forceImmediate: true); }
        }, disableSelf: true);
        OnClickSafe(_recoveryActionBtn, async () => {
            try {
                switch (_recoveryActionKind) {
                    case RecoveryActionKind.Recheck: await Ctrl.ReconcilePendingRecoveryAsync(); break;
                    case RecoveryActionKind.RetryTx: await Ctrl.RetryPendingRecoveryTransactionAsync(_recoveryRetryTxId); break;
                    case RecoveryActionKind.RetryCore: await Ctrl.RetryApplyPendingConfigAsync(); break;
                }
            } finally { if (IsPageActive) await RefreshAsync(forceImmediate: true); }
        }, disableSelf: true);
        var recActions = HStack(6, _recoveryDetailsBtn, _recoveryActionBtn);
        (recActions.Margin, _recoveryBar.Content) = (new(0, 2, 0, 10), recActions);
        OnClickSafe(_consistencyRetryBtn, async () => {
            await Ctrl.RetryApplyPendingConfigAsync(); await RefreshAsync(forceImmediate: true);
        }, disableSelf: true);
        _consistencyBar.ActionButton = _consistencyRetryBtn;

        var headlineRow = HTrimRow("*,Auto", 8, _heroHeadline, HStack(6, _heroStateBadge, _coreUpdateBtn));
        var outboundRow = HTrimRow("Auto,*,Auto", 4, LocTxt(null, "Outbound:", "当前选路："), _routeLinkBtn, _heroPingBtn);
        _heroBanner = Cols("Auto,1*,Auto", 12, _statusIconBox, VCenter(2, headlineRow, _heroSubtitle, outboundRow), _masterPowerBtn);
        (_modeBar, _, _syncModeBar) = CreateSelectorBar(ModeSpecs, "rule", (modeKey, idx) => _ = RunSafe(async () => {
            try { await Ctrl.SetClashModeAsync(modeKey); } catch (OperationSupersededException) { } catch (Exception ex) { Ctrl.RaiseToast(ex.Message, true); if (IsPageActive) await RefreshAsync(forceImmediate: true); }
        }, _modeBar), fontSize: 13.5, itemPadding: new(10, 5, 10, 5));
        Id(_modeBar, "DashboardModeSelectorBar");
        (_modeBar.HorizontalAlignment, _modeBar.Margin) = (HAlign.Center, new(0));
        OnLoc((_, en) => SetName(_modeBar, en ? "Routing Mode" : "代理路由模式"));
        var (sysProxyHost, sysProxyRing) = WrapBusyControl(_sysProxySwitch, 14, 6);
        var (tunHost, tunRing) = WrapBusyControl(_tunSwitch, 14, 6);
        (_sysProxyRing, _tunRing) = (sysProxyRing, tunRing);

        _modePanel = MakePanel(_modeBar, new(6, 2, 6, 2));
        _sysProxyCard = MakeSettingsCard("\uE774", "系统代理", "", sysProxyHost, out var sysTitle, out var sysDesc);
        _tunCard = MakeSettingsCard("\uEA18", "Dart TUN", "", tunHost, out var tunTitle, out var tunDesc);
        _sysProxySwitch.Toggled += async (_, _) => await RunToggleAsync(_sysProxySwitch, _sysProxyRing, sysDesc,
            want => want ? L("Enabling...", "正在启用...") : L("Disabling...", "正在关闭..."),
            async want => { await Ctrl.SetSystemProxyAsync(want); return true; },
            () => (Ctrl.Core.IsRunning && !Ctrl.Store.GetSettings().EnableTun) || _sysProxySwitch.IsOn);
        _tunSwitch.Toggled += async (_, _) => await RunToggleAsync(_tunSwitch, _tunRing, tunDesc,
            want => want ? L("Setting up TUN...", "正在配置 TUN...") : L("Stopping TUN...", "正在关闭 TUN..."),
            want => Ctrl.SetTunModeAsync(want), () => true);
        if (_sysProxyCard.Child is Grid sg) sg.ColumnDefinitions[0].MinWidth = 0;
        if (_tunCard.Child is Grid tg) tg.ColumnDefinitions[0].MinWidth = 0;
        (sysTitle.TextWrapping, sysTitle.TextTrimming) = (TextWrapping.NoWrap, TextTrimming.CharacterEllipsis);
        (tunTitle.TextWrapping, tunTitle.TextTrimming) = (TextWrapping.NoWrap, TextTrimming.CharacterEllipsis);
        (sysDesc.TextWrapping, sysDesc.TextTrimming) = (TextWrapping.NoWrap, TextTrimming.CharacterEllipsis);
        (tunDesc.TextWrapping, tunDesc.TextTrimming) = (TextWrapping.NoWrap, TextTrimming.CharacterEllipsis);
        _modePanel.MinHeight = _sysProxyCard.MinHeight = _tunCard.MinHeight = 42;
        _sysProxyCard.Padding = _tunCard.Padding = new(12, 4, 12, 4);
        OnLoc((lang, _) => (sysTitle.Text, tunTitle.Text) = (I18n.T("dash.sysProxy", lang), "Dart TUN"));
        AddTo(_controlsRow, _modePanel, _sysProxyCard, _tunCard);
        _setupCard = BuildSetupCard();
        _heroContainer = MakePanel(
            VStack(10, _heroBanner, _setupCard, _missingCoreBar, _startupIssueBar, _recoveryBar, _consistencyBar, _controlsRow), new(14, 10, 14, 10), layer: true);

        var downCard = BuildSeriesCard("\uE896", StatusGreen, _downSpeedVal, _downTotalText,
            v => { _chart.ShowDownload = v; _chart.Redraw(); }, "Show download throughput curve", "显示下载流量曲线");
        var upCard = BuildSeriesCard("\uE898", AccentBlue, _upSpeedVal, _upTotalText,
            v => { _chart.ShowUpload = v; _chart.Redraw(); }, "Show upload throughput curve", "显示上传流量曲线");
        _leftT2Header = Cols("1*,Auto", 0, LocTxt(null, "Real-Time Throughput", "实时吞吐流量", true), _peakBadge);
        _leftT2SeriesRow = Cols("1*,1*", 8, downCard, upCard);
        _chartSubPanel = MakeSubPanel(_chart, new(10, 6, 10, 6));
        var leftT2 = MakePanel(VStack(8, _leftT2Header, _leftT2SeriesRow, _chartSubPanel));
        (_kpiConnsLink, _kpiNodesLink) = (NavLink("conns", 16, new(0), true), NavLink("nodes", 16, new(0), true));
        (_kpiConnsLink.Content, _kpiNodesLink.Content) = (_kpiConnsText, _kpiNodesText);
        TextBlock connsLbl = LocTxt("dash.activeConns"), nodesLbl = LocTxt("dash.availableNodes");
        AutomationProperties.SetLabeledBy(_kpiConnsLink, connsLbl); AutomationProperties.SetLabeledBy(_kpiNodesLink, nodesLbl);
        static Border KpiBox(UIElement lbl, UIElement val) => MakeSubPanel(VStack(2, lbl, val), new(9, 6, 9, 6));
        _kpiQualityBox = KpiBox(LocTxt("dash.netQuality"), _kpiQualityBadge);
        _kpiQualityBox.MinWidth = 88;
        _smartTelemetryText.Visibility = Collapsed;
        _haloTelemetryText.Visibility = Collapsed;
        AddTo(_activeSubBox, _activeSubContent, _smartTelemetryText, _haloTelemetryText);
        var rightT2 = MakePanel(VStack(8,
            Cols("1*,Auto", 0, LocTxt("profile.active", header: true),
                LocLink("subs", "profile.manage")),
            MakeSubPanel(_activeSubBox, new(12, 8, 12, 8)),
            Cols("0.85*,1*,Auto", 8, KpiBox(connsLbl, _kpiConnsLink), KpiBox(nodesLbl, _kpiNodesLink), _kpiQualityBox)));
        var leftT3 = MakePanel(VStack(8, LocTxt("dash.quickActions", header: true), BuildQuickActionsGrid()));
        var rightT3 = MakePanel(VStack(8, Cols("*,Auto", 0, LocTxt("dash.events", header: true),
            LocLink("logs", "dash.viewLogs")), _eventsList));
        _tierPanels = [leftT2, rightT2, leftT3, rightT3];
        AddTo(_tier2Grid, leftT2, rightT2); AddTo(_tier3Grid, leftT3, rightT3);
        _heroContainer.SizeChanged += (_, e) => {
            if (Abs(e.NewSize.Height - _lastHeroH) > 0.5) { _lastHeroH = e.NewSize.Height; SyncChartHeightToViewport(); }
        };
        _leftT2SeriesRow.SizeChanged += (_, e) => {
            if (Abs(e.NewSize.Height - _lastSeriesH) > 0.5) { _lastSeriesH = e.NewSize.Height; SyncChartHeightToViewport(); }
        };
        _tier3Grid.SizeChanged += (_, e) => {
            if (Abs(e.NewSize.Height - _lastTier3H) > 0.5) { _lastTier3H = e.NewSize.Height; SyncChartHeightToViewport(); }
        };
        Content = AddTo(_rootStack, _heroContainer, _tier2Grid, _tier3Grid);
    }

    private StackPanel BuildSetupCard() {
        var title = Txt(size: 16, bold: true);
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level2);
        var subtitle = Txt(size: 12, subtle: true, wrap: true);

        var step1Title = Txt(size: 13.5, semi: true);
        _setupManageCoreLink = new() { Padding = new(4, 0, 4, 0), FontSize = 12, VerticalAlignment = VAlign.Center };
        _setupManageCoreLink.Click += (_, _) => _ = OpenCoreManageAsync();
        _setupInstallBtn = Id(CreateActionButton("\uE896", "", out _setupInstallLabel, out _setupInstallRing, out _setupInstallIcon,
            withRing: true, accent: true, bold: true, fontSize: 13, padding: new(14, 0, 14, 0)), "DashboardSetupInstallCoreButton");
        _setupInstallBtn.Click += async (_, _) => await InstallFletchInlineAsync();
        _setupInstallStatus.Visibility = Collapsed;
        var step1DescRow = HStack(6, _setupStep1Desc, _setupManageCoreLink);
        var step1Right = HStack(6, _setupStep1Badge, _setupInstallBtn);
        var step1Panel = MakeSubPanel(VStack(8,
            Cols("Auto,1*,Auto", 12, _setupStep1Icon, VCenter(2, step1Title, step1DescRow), step1Right),
            _setupInstallProgress, _setupInstallStatus), new(12, 10, 12, 10));

        var step2Title = Txt(size: 13.5, semi: true);
        _setupStep2Badge.Visibility = Collapsed;
        _setupStep2ReadyDesc.Visibility = Collapsed;
        var step2Header = Cols("Auto,1*,Auto", 12, _setupStep2Icon, VCenter(2, step2Title, _setupStep2ReadyDesc), _setupStep2Badge);

        (_setupNameInput, _setupUrlInput) = (CreateCompactTextBox(), Id(CreateCompactTextBox(), "DashboardSetupUrlInput"));
        var pasteBtn = CreateActionButton("\uE77F", "", out var pasteLbl, out _, out _, fontSize: 12.5, padding: new(12, 0, 12, 0));
        pasteBtn.Click += async (_, _) => {
            if ((await ReadClipboardTextAsync())?.Trim() is { Length: > 0 } t) _setupUrlInput.Text = t;
        };
        var openFileBtn = CreateActionButton("\uE8E5", "", out var openFileLbl, out _, out _, fontSize: 12.5, padding: new(12, 0, 12, 0));
        OnClickSafe(openFileBtn, async () => {
            if (await PickOpenFileAsync(Shell, ".yaml", ".yml", ".txt", ".conf") is { Length: > 0 } p)
                await ImportSetupLocalFileAsync(p);
        }, disableSelf: true);
        _setupFormBtnsRow = Align(HStack(8, pasteBtn, openFileBtn), HAlign.Right);
        _setupFormGrid = new() { ColumnSpacing = 8, RowSpacing = 8, Children = { _setupNameInput, _setupUrlInput, _setupFormBtnsRow } };

        var dropHintText = Txt(size: 12, subtle: true, wrap: true);
        dropHintText.TextAlignment = TextAlignment.Center;
        var dropHintBox = new Border {
            BorderBrush = DividerBrush(), BorderThickness = new(1), CornerRadius = new(6),
            Padding = new(12, 8, 12, 8), Child = dropHintText
        };

        _setupAutoStartCheck = new() { IsChecked = true, VerticalAlignment = VAlign.Center };
        _setupAutoStartCheck.Checked += (_, _) => UpdateSetupImportButtonLabel(Lang);
        _setupAutoStartCheck.Unchecked += (_, _) => UpdateSetupImportButtonLabel(Lang);

        _setupAddLocalBtn = Id(MakeBtn(fontSize: 13, padding: new(14, 0, 14, 0)), "DashboardSetupAddLocalButton");
        OnClickSafe(_setupAddLocalBtn, async () => {
            if (!await AD.ShowCustomNodeDialogAsync(XamlRoot, Ctrl)) return;
            if (_setupAutoStartCheck.IsChecked == true && !Ctrl.Core.IsRunning && Ctrl.GetStartReadiness().IsReady)
                await Ctrl.StartCoreAsync();
            if (IsPageActive) await RefreshAsync(forceImmediate: true);
        }, disableSelf: true);

        _setupImportBtn = Id(CreateActionButton("\uE710", "", out _setupImportLabel, out _setupImportRing, out _setupImportIcon,
            withRing: true, accent: true, bold: true, fontSize: 13, padding: new(14, 0, 14, 0)), "DashboardSetupImportButton");
        _setupImportBtn.Click += async (_, _) => await ImportSetupSubscriptionAsync(_setupUrlInput.Text);
        _setupActionBtnsRow = Align(HStack(8, _setupAddLocalBtn, _setupImportBtn), HAlign.Right);
        _setupActionsGrid = new() { ColumnSpacing = 8, RowSpacing = 8, Children = { _setupAutoStartCheck, _setupActionBtnsRow } };
        _setupStep2FormHost = VStack(10, _setupFormGrid, dropHintBox, _setupActionsGrid);
        var step2Panel = MakeSubPanel(VStack(10, step2Header, _setupStep2FormHost), new(12, 10, 12, 10));

        OnLoc((lang, _) => {
            title.Text = I18n.T("setup.title", lang);
            subtitle.Text = I18n.T("setup.subtitle", lang);
            step1Title.Text = I18n.T("setup.step1Title", lang);
            _setupManageCoreLink.Content = I18n.T("setup.manageCore", lang);
            _setupInstallLabel.Text = I18n.T("setup.installCore", lang);
            step2Title.Text = I18n.T("setup.step2Title", lang);
            _setupStep2ReadyDesc.Text = I18n.T("setup.step2ReadyDesc", lang);
            SetPlaceholder(_setupNameInput, I18n.T("setup.namePlaceholder", lang));
            SetPlaceholder(_setupUrlInput, I18n.T("setup.urlPlaceholder", lang));
            pasteLbl.Text = I18n.T("setup.paste", lang);
            SetTip(pasteBtn, I18n.T("setup.pasteTip", lang));
            openFileLbl.Text = I18n.T("setup.openFile", lang);
            SetTip(openFileBtn, I18n.T("setup.openFileTip", lang));
            dropHintText.Text = I18n.T("setup.dropHint", lang);
            _setupAutoStartCheck.Content = I18n.T("setup.autoStart", lang);
            _setupAddLocalBtn.Content = I18n.T("setup.addLocalNode", lang);
            UpdateSetupImportButtonLabel(lang);
        });

        var card = VStack(10, VStack(2, title, subtitle), step1Panel, step2Panel);
        card.Visibility = Collapsed; card.AllowDrop = true; card.Background = TransparentBrush;
        card.DragOver += OnSetupDragOver; card.Drop += OnSetupDrop;
        return card;
    }

    private void UpdateSetupImportButtonLabel(string lang) {
        if (_setupImportLabel == null) return;
        _setupImportLabel.Text = _isSetupImporting ? I18n.T("setup.importing", lang)
            : (_setupAutoStartCheck.IsChecked == true && _setupCoreInstalled
                ? I18n.T("setup.importAndStart", lang) : I18n.T("setup.importOnly", lang));
    }

    private void RenderSetupCard(CoreRuntimeStatus st, string lang) {
        _setupCoreInstalled = st.CoreInstalled;
        var hasProfile = !string.IsNullOrEmpty(st.ActiveProfileId);

        UpdateIconChip(_setupStep1Icon, st.CoreInstalled ? "\uE73E" : "\uE896", st.CoreInstalled ? StatusGreen : AccentBlue);
        SetText(_setupStep1Desc, I18n.T(st.CoreInstalled ? "setup.step1ReadyDesc" : "setup.step1MissingDesc", lang));
        SetVis(_setupManageCoreLink, st.CoreInstalled);
        SetVis(_setupStep1Badge, st.CoreInstalled);
        SetVis(_setupInstallBtn, !st.CoreInstalled);
        if (st.CoreInstalled) {
            var verTag = string.IsNullOrWhiteSpace(st.CoreVersion) ? "" : $" · v{st.CoreVersion}";
            _setupStep1Badge.Set($"{I18n.T("setup.ready", lang)}{verTag}", "pass");
            if (!_isSetupInstalling) {
                SetVis(_setupInstallProgress, false);
                SetVis(_setupInstallStatus, false);
            }
        }

        UpdateIconChip(_setupStep2Icon, hasProfile ? "\uE73E" : "\uE753", hasProfile ? StatusGreen : AccentBlue);
        SetVis(_setupStep2Badge, hasProfile);
        SetVis(_setupStep2ReadyDesc, hasProfile);
        SetVis(_setupStep2FormHost, !hasProfile);
        if (hasProfile) _setupStep2Badge.Set(I18n.T("setup.ready", lang), "pass");
        UpdateSetupImportButtonLabel(lang);
    }

    private async Task InstallFletchInlineAsync() {
        if (_isSetupInstalling) return;
        _isSetupInstalling = true;
        _setupInstallBtn.IsEnabled = false;
        if (_setupInstallIcon != null) SetVis(_setupInstallIcon, false);
        if (_setupInstallRing != null) SetRingActive(_setupInstallRing, true);
        _setupInstallProgress.Value = 0;
        SetVis(_setupInstallProgress, true);
        SetText(_setupInstallStatus, T("setup.installing"));
        SetVis(_setupInstallStatus, true);
        try {
            await Ctrl.InstallFletchCoreAsync((p, status) => DispatcherQueue.TryEnqueue(() => {
                if (!Initialized) return;
                _setupInstallProgress.Value = Clamp(p * 100, 0, 100);
                if (!string.IsNullOrWhiteSpace(status)) SetText(_setupInstallStatus, status);
            }));
            Ctrl.RaiseStateChanged();
            if (IsPageActive) {
                await RefreshAsync(forceImmediate: true);
                if (!Ctrl.GetStartReadiness(bypassBinaryCache: true).HasActiveProfile)
                    _setupUrlInput.Focus(FocusState.Programmatic);
            }
        } catch (OperationCanceledException) { } catch (Exception ex) {
            SetText(_setupInstallStatus, ex.Message);
            Ctrl.RaiseToast(ex.Message, true);
        } finally {
            _isSetupInstalling = false;
            _setupInstallBtn.IsEnabled = true;
            if (_setupInstallRing != null) SetRingActive(_setupInstallRing, false);
            if (_setupInstallIcon != null) SetVis(_setupInstallIcon, true);
            SetVis(_setupInstallProgress, false);
        }
    }

    private async Task ImportSetupSubscriptionAsync(string input, string? explicitName = null) {
        if (_isSetupImporting) return;
        _isSetupImporting = true;
        UpdateSetupImportButtonLabel(Lang);
        try {
            await RunSafe(async () => {
                var autoStart = _setupAutoStartCheck.IsChecked == true;
                var name = explicitName ?? _setupNameInput.Text;
                await Ctrl.AddSubscriptionAsync(name, input, autoStartIfReady: autoStart);
                _setupNameInput.Text = _setupUrlInput.Text = "";
                if (IsPageActive) await RefreshAsync(forceImmediate: true);
            }, _setupImportBtn, _setupImportRing, _setupImportIcon);
        } finally {
            _isSetupImporting = false;
            UpdateSetupImportButtonLabel(Lang);
        }
    }

    private async Task ImportSetupLocalFileAsync(string filePath) {
        try {
            var info = new FileInfo(filePath);
            if (!info.Exists) throw new FileNotFoundException(T("setup.fileMissing"), filePath);
            if (info.Length > SubscriptionService.MaxSubscriptionBytes)
                throw new InvalidDataException(T("setup.fileTooLarge"));
            var name = !string.IsNullOrWhiteSpace(_setupNameInput.Text)
                ? _setupNameInput.Text.Trim() : System.IO.Path.GetFileNameWithoutExtension(filePath);
            await ImportSetupSubscriptionAsync(await File.ReadAllTextAsync(filePath), name);
        } catch (Exception ex) { Ctrl.RaiseToast(ex.Message, true); }
    }

    private void OnSetupDragOver(object sender, DragEventArgs e) => HandleImportDragOver(e, T("setup.dropCaption"));

    private async void OnSetupDrop(object sender, DragEventArgs e) {
        if (_isSetupDropping || _isSetupImporting) return;
        _isSetupDropping = true;
        try {
            var (paths, text, badStorage) = await ExtractDropPayloadAsync(e, msg => Ctrl.RaiseToast(msg, true));
            if (badStorage) Ctrl.RaiseToast(T("setup.unsupportedDrop"), true);
            else if (paths is { Count: > 0 }) foreach (var p in paths) await ImportSetupLocalFileAsync(p);
            else if (!string.IsNullOrEmpty(text)) await ImportSetupSubscriptionAsync(text);
        } catch (Exception ex) { Ctrl.RaiseToast(ex.Message, true); } finally { _isSetupDropping = false; }
    }

    private Border BuildSeriesCard(string glyph, Color accent, TextBlock speed, TextBlock total,
        Action<bool> onToggle, string a11yEn, string a11yZh) {
        var chk = new CheckBox {
            IsChecked = true, MinWidth = 0, MinHeight = 0, Padding = new(0), VerticalAlignment = VAlign.Center,
            RenderTransformOrigin = new(0.5, 0.5), RenderTransform = new ScaleTransform { ScaleX = 0.82, ScaleY = 0.82 }
        };
        chk.Checked += (_, _) => onToggle(true); chk.Unchecked += (_, _) => onToggle(false);
        OnLoc((_, en) => SetA11y(chk, en ? a11yEn : a11yZh));
        return MakeSubPanel(Cols("Auto,1*,Auto", 8, MakeIconChip(glyph, accent, 26, 12, 5), VCenter(1, speed, total), chk),
            new(8, 4, 6, 4));
    }
    private Grid BuildQuickActionsGrid() {
        (string Glyph, Color Accent, bool Spin, string Key, string En, string Zh, Action<Button, ProgressRing?> Click)[] specs = [
            ("\uEC4A", AccentBlue, true, "dash.testAll", "Test latency for all nodes", "测试全部节点延迟",
                (b, r) => _ = RunSafe(() => Ctrl.TestAllNodesDelayAsync(), b, r)),
            ("\uE72C", AccentTeal, true, "dash.updateProfile", "Sync nodes and quota", "同步节点与流量信息", (b, r) => {
                if (Ctrl.Store.ActiveSubId is not { Length: > 0 } id) { Shell.NavigateToTab("subs"); return; }
                _ = RunSafe(() => Ctrl.RefreshSubscriptionAsync(id), b, r);
            }),
            ("\uE9D2", StatusGreen, false, "dash.diagnostics", "Check proxy connectivity", "检测代理网络状态",
                (_, _) => _ = RunSafe(() => AD.ShowNetworkDiagnosticsDialogAsync(XamlRoot, Shell, Ctrl))),
            ("\uE816", AccentIndigo, false, "dash.routeCheck", "Check domain rule match", "查询域名命中规则",
                (_, _) => _ = RunSafe(() => AD.ShowRouteInspectorDialogAsync(XamlRoot, Ctrl)))];
        var g = CreateStarGrid(2, specs.Length, 8);
        for (var i = 0; i < specs.Length; i++) {
            var s = specs[i];
            TextBlock lbl = Txt(size: 13.5, bold: true), desc = Txt(size: 11.5, subtle: true, wrap: true);
            OnLoc((lang, en) => (lbl.Text, desc.Text) = (I18n.T(s.Key, lang), en ? s.En : s.Zh));
            var ring = s.Spin ? MakeProgressRing(16) : null;
            var btn = MakeActionCardButton(s.Glyph, s.Accent, lbl, desc, !s.Spin, ring);
            btn.Click += (_, _) => s.Click(btn, ring);
            SetPos(btn, i / 2, i % 2); g.Children.Add(btn);
        }
        return g;
    }

    private Task OpenCoreManageAsync() =>
        RunSafe(async () => { await AD.ShowCoreManageDialogAsync(XamlRoot, Ctrl); await RefreshAsync(forceImmediate: true); });
    private async Task ProbeResolvedNodeAsync() {
        var st = await Ctrl.GetRuntimeStatusAsync();
        if (!IsPageActive) return;
        if (!st.Running || string.IsNullOrEmpty(st.ResolvedNode)) { Shell.NavigateToTab("nodes"); return; }
        var d = await Ctrl.Api.TestNodeDelayAsync(st.ResolvedNode, Ctrl.Store.GetSettings().TestUrl, 8000, force: true);
        if (IsPageActive && Eq(_lastResolvedNode, st.ResolvedNode))
            (_heroPingText.Text, _heroPingText.Foreground) = (d.HasValue ? $"{d.Value} ms" : T("nodes.timeout"), BrushOf(DelayColor(d)));
    }
    private async Task RunToggleAsync(ToggleSwitch sw, ProgressRing ring, TextBlock statusText,
        Func<bool, string> busyLabel, Func<bool, Task<bool>> applyAsync, Func<bool> computeEnabled) {
        if (_suppressSwitchEvents) return;
        var want = sw.IsOn;
        SetText(statusText, busyLabel(want));
        SetVis(statusText, true);
        try {
            await RunBusyControlAsync(sw, ring, async () => {
                try { if (!await applyAsync(want)) SetSwitchSuppressed(sw, !want); } catch (OperationSupersededException) { } catch (TunElevationCanceledException ex) { SetSwitchSuppressed(sw, !want); Ctrl.RaiseToast(ex.Message, false); } catch (Exception ex) {
                    Ctrl.RaiseToast(ex.Message, true);
                    if (IsPageActive) await RefreshAsync(forceImmediate: true); else SetSwitchSuppressed(sw, !want);
                }
            }, computeEnabled);
        } finally {
            SetText(statusText, "");
            SetVis(statusText, false);
        }
    }
    private void ReflowControlsRow(int tier) {
        _controlsLayoutTier = tier;
        _controlsRow.ColumnDefinitions.Clear(); _controlsRow.RowDefinitions.Clear();
        if (tier == 0) {
            _controlsRow.RowDefinitions.Add(new() { Height = GridLength.Auto });
            _controlsRow.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            _controlsRow.ColumnDefinitions.Add(new() { Width = Star() });
            _controlsRow.ColumnDefinitions.Add(new() { Width = Star() });
            SetPos(_modePanel, 0, 0); SetPos(_sysProxyCard, 0, 1); SetPos(_tunCard, 0, 2);
            return;
        }
        if (tier == 1) {
            _controlsRow.ColumnDefinitions.Add(new() { Width = Star() });
            _controlsRow.ColumnDefinitions.Add(new() { Width = Star() });
            _controlsRow.RowDefinitions.Add(new() { Height = GridLength.Auto });
            _controlsRow.RowDefinitions.Add(new() { Height = GridLength.Auto });
            SetPos(_modePanel, 0, 0, 2); SetPos(_sysProxyCard, 1, 0); SetPos(_tunCard, 1, 1);
            return;
        }
        _controlsRow.ColumnDefinitions.Add(new() { Width = Star() });
        for (var i = 0; i < 3; i++) _controlsRow.RowDefinitions.Add(new() { Height = GridLength.Auto });
        SetPos(_modePanel, 0, 0); SetPos(_sysProxyCard, 1, 0); SetPos(_tunCard, 2, 0);
    }

    private void SyncChartHeightToViewport() {
        var height = LastViewportHeight;
        if (!Initialized || height <= 0) return;
        double targetH;
        if (_isCompactWidth) {
            targetH = Clamp(height * 0.22, 104, 176);
        } else {
            var heroH = _heroContainer.ActualHeight > 0 ? _heroContainer.ActualHeight : (_controlsLayoutTier == 1 ? 204 : 154);
            var tier3H = _tier3Grid.ActualHeight > 0 ? _tier3Grid.ActualHeight : 180;
            var p = _tierPanels[0];
            var leftChromeH = _leftT2Header.ActualHeight > 0 && _leftT2SeriesRow.ActualHeight > 0
                ? p.Padding.Top + p.Padding.Bottom + p.BorderThickness.Top + p.BorderThickness.Bottom
                  + _leftT2Header.ActualHeight + _leftT2SeriesRow.ActualHeight + 16
                  + _chartSubPanel.Padding.Top + _chartSubPanel.Padding.Bottom
                  + _chartSubPanel.BorderThickness.Top + _chartSubPanel.BorderThickness.Bottom
                : 122;
            var nonChartH = heroH + leftChromeH + tier3H + _rootStack.Spacing * 2 + 4;
            targetH = Clamp(height - nonChartH, 104, 276);
        }
        if (Abs(_chart.Height - targetH) > 1.0) _chart.Height = targetH;
    }

    protected override void OnViewportHeightChanged(double height) {
        var shortH = height < 600;
        _rootStack.Spacing = _tier2Grid.RowSpacing = _tier3Grid.RowSpacing = shortH ? 10 : height > 860 ? 14 : 12;
        var pad = shortH ? new Thickness(12, 10, 12, 10) : new Thickness(14, 12, 14, 12);
        foreach (var p in _tierPanels) p.Padding = pad;
        _heroContainer.Padding = shortH ? new Thickness(14, 10, 14, 10) : new Thickness(16, 12, 16, 12);
        var prevMax = _maxEventRows; _maxEventRows = height > 920 ? 7 : height > 790 ? 5 : 4;
        if (_maxEventRows != prevMax && _hasInitialSyncRender && IsPageActive) RenderEventsList(Lang);
        SyncChartHeightToViewport();
    }
    protected override void OnResponsiveWidthChanged(double width, bool force) {
        var compact = width < 700;
        var ctrlTier = width < 460 ? 2 : width < 720 ? 1 : 0;
        var narrowHero = width < 540;
        var layoutChanged = false;
        if (force || ctrlTier != _controlsLayoutTier) { ReflowControlsRow(ctrlTier); layoutChanged = true; }
        if (force || narrowHero != _narrowHero) {
            (_narrowHero, _heroBanner.ColumnSpacing, _masterPowerBtn.MinWidth) =
                (narrowHero, narrowHero ? 8 : 12, narrowHero ? 96 : 112);
        }
        if (force || compact != _isCompactWidth) {
            _isCompactWidth = compact; layoutChanged = true;
            ReflowGrid(_tier2Grid, compact, [1.32, 1.0], [_tierPanels[0], _tierPanels[1]]);
            ReflowGrid(_tier3Grid, compact, [1.05, 1.15], [_tierPanels[2], _tierPanels[3]]);
        }
        if (force || compact != _setupCompact) {
            _setupCompact = compact;
            SetCols(_setupFormGrid, compact ? "1*,Auto" : "164,1*,Auto", compact ? 2 : 0);
            SetPos(_setupNameInput, 0, 0);
            SetPos(_setupUrlInput, compact ? 1 : 0, compact ? 0 : 1, compact ? 2 : 1);
            SetPos(_setupFormBtnsRow, 0, compact ? 1 : 2);
            SetCols(_setupActionsGrid, compact ? "1*" : "1*,Auto", compact ? 2 : 0);
            SetPos(_setupAutoStartCheck, 0, 0);
            SetPos(_setupActionBtnsRow, compact ? 1 : 0, compact ? 0 : 1);
        }
        if (layoutChanged) SyncChartHeightToViewport();
        if (force) _chart.Redraw();
    }
    public void SetPowerBusy(bool busy) {
        if (!Initialized) return;
        _masterPowerBtn.IsEnabled = !busy;
        SetVis(_masterPowerIcon, !busy); SetRingActive(_masterPowerRing, busy);
    }
    private void SetSwitchSuppressed(ToggleSwitch sw, bool isOn) {
        _suppressSwitchEvents = true;
        try { sw.IsOn = isOn; } finally { _suppressSwitchEvents = false; }
    }
    private void UpdatePeakBadge(bool en) => _peakBadge.Set(
        $"{(en ? "Peak" : "峰值")} {I18n.FormatRate((long)_chart.PeakBytesPerSec)}", _chart.PeakBytesPerSec > 1024 ? "accent" : "neutral");
    private void ResetThroughputReadouts(string lang, bool resetChart = false) {
        if (resetChart) _chart.Reset();
        SetText(_downSpeedVal, "↓ 0 B/s"); SetText(_upSpeedVal, "↑ 0 B/s");
        ApplySessionTotalsOnly(0, 0, lang);
        _peakBadge.Set(lang == "en" ? "Peak 0 B/s" : "峰值 0 B/s");
    }
    private void ApplyStaticStrings(AppSettings settings) {
        var (lang, key) = (settings.Language, $"{settings.Language}|{ThemeKey}");
        if (Eq(key, _lastStaticStringsKey)) { _syncModeBar(null, settings.ClashMode); return; }
        _lastStaticStringsKey = key;
        _syncModeBar(Array.ConvertAll(ModeSpecs, s => I18n.T("mode." + s.Key, lang)), settings.ClashMode);
        (_downSpeedVal.Foreground, _upSpeedVal.Foreground) = (BrushOf(AccessibleSuccessColor()), BrushOf(AccessibleAccentColor()));
        _chart.SetLanguage(lang);
        ApplyLoc(lang);
    }
    public void PushTraffic(TrafficSample sample, string lang) {
        if (!Initialized) return;
        var rem = EntranceSettleWindowMs - (Environment.TickCount64 - EnteredTick);
        if (IsPageActive && !App.CurrentApp.IsUiSelfTestMode && AreAnimationsEnabled() && rem > 0) {
            _chart.PushSample(sample.Up, sample.Down, redraw: false);
            _deferredTrafficSample = sample;
            if (_entranceTrafficFlushTimer == null) {
                (_entranceTrafficFlushTimer = DispatcherQueue.CreateTimer()).IsRepeating = false;
                _entranceTrafficFlushTimer.Tick += (_, _) => {
                    if (!IsPageActive || _deferredTrafficSample is not { } p) return;
                    _deferredTrafficSample = null;
                    _chart.Redraw(); ApplyTrafficReadouts(p, Lang);
                };
            }
            if (!_entranceTrafficFlushTimer.IsRunning) {
                _entranceTrafficFlushTimer.Interval = TimeSpan.FromMilliseconds(rem + 15);
                _entranceTrafficFlushTimer.Start();
            }
            return;
        }
        _deferredTrafficSample = null;
        _chart.PushSample(sample.Up, sample.Down, redraw: true);
        ApplyTrafficReadouts(sample, lang);
    }
    private void ApplySessionTotalsOnly(long totalUp, long totalDown, string lang) {
        SetText(_downTotalText, $"{I18n.T("dash.sessionDown", lang)} {I18n.FormatBytes(totalDown)}");
        SetText(_upTotalText, $"{I18n.T("dash.sessionUp", lang)} {I18n.FormatBytes(totalUp)}");
    }
    private void ApplyTrafficReadouts(TrafficSample sample, string lang) {
        var (en, downStr, upStr) = (lang == "en", I18n.FormatRate(sample.Down), I18n.FormatRate(sample.Up));
        SetText(_downSpeedVal, $"↓ {downStr}"); SetText(_upSpeedVal, $"↑ {upStr}");
        ApplySessionTotalsOnly(sample.TotalUp, sample.TotalDown, lang); UpdatePeakBadge(en);
        var summary = en ? $"Real-time throughput: download {downStr}, upload {upStr}" : $"实时吞吐图表：下载 {downStr}，上传 {upStr}";
        if (!Eq(AutomationProperties.GetName(_chart), summary)) _chart.UpdateAccessibleSummary(summary);
    }
    private static string FormatRecoveryRetryLabel(string op, bool en) => (op ?? "").Trim() switch {
        var s when EqI(s, "UpdateGeoData") => en ? "Retry GeoData" : "重试规则数据更新",
        var s when EqI(s, "UpdateCoreBinary") => en ? "Retry Core Update" : "重试内核更新",
        _ => en ? "Retry Recovery" : "重试恢复"
    };
    private void RenderDashboardInitialSync() {
        try {
            var s = Ctrl.Store.GetSettings();
            ApplyStaticStrings(s);
            var st = Ctrl.CaptureRuntimeStatusSnapshotSync();
            _smartInspect = st.Running ? Ctrl.PeekSmartInspect() : null;
            if (!st.Running) (_haloHealth, _haloPerf) = (null, null);
            RenderDashboardBody(st, st.Running ? (Ctrl.Connections.LastSnapshot?.TotalConnections ?? 0) : 0,
                Ctrl.GetCachedDisplayNodes(), s, false);
            if (st.Running) {
                var (tu, td) = Ctrl.Api.SessionTrafficTotals;
                if (Shell.LastTrafficSample is { } last)
                    ApplyTrafficReadouts(last with { TotalUp = Max(last.TotalUp, tu), TotalDown = Max(last.TotalDown, td) }, s.Language);
                else if (tu > 0 || td > 0) ApplySessionTotalsOnly(tu, td, s.Language);
            }
            _hasInitialSyncRender = true;
        } catch { }
    }
    private async Task RefreshAsync(CoreRuntimeStatus? preloadedStatus = null, bool forceImmediate = false) {
        if (!Initialized || !IsPageActive) return;
        var (seq, defer) = (++RefreshSeq, !forceImmediate && _hasInitialSyncRender && IsInEntranceSettle);
        if (!await WaitEntranceSettleAsync(seq, skip: !defer)) return;
        if (defer) preloadedStatus = null;
        SyncWidthIfChanged();
        var s = Ctrl.Store.GetSettings(); ApplyStaticStrings(s);
        CoreRuntimeStatus st;
        try { st = preloadedStatus ?? await Ctrl.GetRuntimeStatusAsync(); } catch { return; }
        if (seq != RefreshSeq || !IsPageActive) return;
        ConnectionSummaryView? connSnap = null;
        SmartInspectResponse? smartSnap = null;
        HaloHealthResponse? haloHealth = null;
        HaloPerformanceResponse? haloPerf = null;
        List<ProxyNode> allNodes;
        if (st.Running) {
            static async Task<T?> SafeGet<T>(Func<Task<T>> fn) where T : class? {
                try { return await fn(); } catch { return null; }
            }
            var hasHalo = Ctrl.GetCachedDisplayNodes().Any(static n => EqI(n.Type, "halo"));
            var connTask = SafeGet(() => Ctrl.Connections.GetSummaryAsync());
            var smartTask = SafeGet(() => Ctrl.GetSmartInspectAsync(16));
            var healthTask = hasHalo ? SafeGet(() => Ctrl.GetHaloHealthAsync()) : Task.FromResult<HaloHealthResponse?>(null);
            var perfTask = hasHalo ? SafeGet(() => Ctrl.GetHaloPerformanceAsync()) : Task.FromResult<HaloPerformanceResponse?>(null);
            var nodesTask = Ctrl.GetAllDisplayNodesAsync();
            await Task.WhenAll(connTask, smartTask, healthTask, perfTask, nodesTask);
            connSnap = connTask.Result;
            smartSnap = smartTask.Result ?? Ctrl.PeekSmartInspect();
            haloHealth = healthTask.Result;
            haloPerf = perfTask.Result;
            allNodes = nodesTask.Result;
        } else {
            allNodes = await Ctrl.GetAllDisplayNodesAsync();
        }
        if (seq != RefreshSeq || !IsPageActive) return;
        (_smartInspect, _haloHealth, _haloPerf) = st.Running ? (smartSnap, haloHealth, haloPerf) : (null, null, null);
        _entranceTrafficFlushTimer?.Stop();
        var pending = _deferredTrafficSample; _deferredTrafficSample = null;
        RenderDashboardBody(st, connSnap?.TotalConnections ?? 0, allNodes, s, true);
        if (st.Running) {
            var (tu, td) = Ctrl.Api.SessionTrafficTotals;
            if (pending is { } p)
                ApplyTrafficReadouts(p with { TotalUp = Max(p.TotalUp, tu), TotalDown = Max(p.TotalDown, td) }, s.Language);
            else if (connSnap != null) ApplySessionTotalsOnly(Max(connSnap.Up, tu), Max(connSnap.Down, td), s.Language);
        }
        _hasInitialSyncRender = true;
    }

    private void RenderDashboardBody(CoreRuntimeStatus st, int totalConns, IReadOnlyList<ProxyNode> allNodes,
        AppSettings s, bool triggerSilentCoreCheck) {
        var (lang, en) = (s.Language, s.Language == "en"); _lastResolvedNode = st.ResolvedNode;
        var sessionKey = st.Running ? $"{Ctrl.Core.ProcessId}|{st.ActiveProfileId}" : "stopped";
        if (!Eq(sessionKey, _lastSessionKey)) { _lastSessionKey = sessionKey; _chart.Reset(); }
        _chart.Redraw();
        bool isRecUnk = EqI(st.RecoveryState, "unknown"), isRecReq = EqI(st.RecoveryState, "recovery-required");
        bool isFaulted = EqI(st.RuntimeState, "faulted"), isCfgNotApp = EqI(st.ConfigApplyState, "saved-not-applied");
        bool isCfgUnk = EqI(st.ConfigApplyState, "unknown"), isCfgRec = EqI(st.ConfigApplyState, "recovery-required");
        bool isCfgSync = EqI(st.ConfigApplyState, "synced"), isFaultedOnly = isFaulted && !isRecReq && !isRecUnk;
        bool isStartupTunSkipped = EqI(st.StartupIssueState, "tun-auto-resume-skipped");
        bool isStartupCoreFailed = EqI(st.StartupIssueState, "core-start-failed");
        bool isStartupInitFailed = EqI(st.StartupIssueState, "initialization-failed");
        var hasStartupIssue = !st.Running && (isStartupTunSkipped || isStartupCoreFailed || isStartupInitFailed);
        var isPendingStart = !isFaulted && !st.Running && EqI(st.ConfigApplyState, "saved-pending-start");
        var showRecoveryBar = isRecUnk || isRecReq || (isFaultedOnly && st.PendingRecoveryCount == 0);
        var showConsistencyBar = st.CoreInstalled && (isCfgNotApp || isCfgUnk || (isCfgRec && !isFaultedOnly));
        var showWarnChip = isFaulted || (!st.Running && (isRecReq || isRecUnk || hasStartupIssue));
        UpdateIconChip(_statusIconBox, showWarnChip ? "\uE7BA" : st.Running ? (st.TunOn ? "\uEA18" : "\uE73E") : "\uE950",
            showWarnChip ? StatusYellow : !st.Running ? AccentBlue : st.TunOn ? AccentTeal : StatusGreen);

        var isReady = st.CoreInstalled && !string.IsNullOrEmpty(st.ActiveProfileId);
        var showSetup = !st.Running && !isReady;
        SetVis(_heroBanner, !showSetup);
        SetVis(_setupCard, showSetup);
        if (showSetup) RenderSetupCard(st, lang);

        var (pGlyph, pLbl) = (st.Running ? "\uE71A" : "\uE768", st.Running ? (en ? "Stop Core" : "停止内核") : (en ? "Start Core" : "启动内核"));
        if (!Eq(_masterPowerIcon.Glyph, pGlyph)) _masterPowerIcon.Glyph = pGlyph;
        SetText(_masterPowerLabel, pLbl); SetStyle(_masterPowerBtn, st.Running ? null : TryGetStyle("AccentButtonStyle"));
        SetToolTipIfChanged(_masterPowerBtn, $"{pLbl} (Alt+K)"); SetName(_masterPowerBtn, pLbl);

        var coreLbl = string.IsNullOrEmpty(st.CoreVersion) ? "Fletch" : $"Fletch v{st.CoreVersion}";
        var fgdTag = EqI(st.GeodataBackend, "fgd-mmap") ? (en ? " · Fast Rules" : " · 规则加速") : "";
        SetText(_heroHeadline, isFaulted ? (en ? "Fletch Core Recovery Needed" : "Fletch 内核需要恢复")
            : st.Running ? (en ? "Fletch Core Running" : "Fletch 内核运行中") : (en ? "Fletch Core Stopped" : "Fletch 内核已停止"));
        var (badgeText, badgeTone) = isFaulted ? (en ? "Recovery Needed" : "需要恢复", "warn")
            : isCfgNotApp ? (en ? "Saved, Not Applied" : "已保存，未生效", "warn")
            : isCfgUnk ? (en ? "State Unknown" : "状态未知", "warn")
            : isCfgRec ? (en ? "Recovery Needed" : "需要恢复", "warn")
            : !st.Running && isRecReq ? (en ? "Recovery Pending" : "待恢复", "warn")
            : !st.Running && isRecUnk ? (en ? "Recovery Unknown" : "恢复状态未知", "warn")
            : hasStartupIssue ? (isStartupTunSkipped ? (en ? "Authorization Needed" : "需要授权", "warn")
                : (en ? "Startup Failed" : "启动失败", "warn"))
            : isPendingStart ? (en ? "Pending Apply" : "待应用", "accent")
            : !st.Running ? (I18n.T("status.stopped", lang), "neutral")
            : st.TunOn ? ("Dart TUN", "teal")
            : st.SystemProxyOn ? (en ? "System Proxy" : "系统代理", "pass") : (en ? "Listening" : "本地监听", "pass");
        _heroStateBadge.Set(badgeText, badgeTone);
        var faultMsg = !string.IsNullOrWhiteSpace(st.RecoveryMessage) ? st.RecoveryMessage
            : !string.IsNullOrWhiteSpace(st.ConfigApplyMessage) ? st.ConfigApplyMessage
            : !string.IsNullOrWhiteSpace(st.ConsistencyMessage) ? st.ConsistencyMessage
            : en ? $"{coreLbl} · Core or configuration recovery needed; check logs and retry."
                 : $"{coreLbl} · 内核或配置需要恢复，请检查日志后重试。";
        var startupMsg = !string.IsNullOrWhiteSpace(st.StartupIssueMessage) ? st.StartupIssueMessage
            : isStartupTunSkipped
                ? (en ? "TUN auto-resume requires administrator authorization. Click Start Core to authorize Dart TUN."
                      : "TUN 自动恢复需要管理员授权，请点击「启动内核」以授权 Dart TUN。")
            : isStartupCoreFailed
                ? (en ? "Failed to auto-start Fletch Core during startup. Check logs and retry."
                      : "开机自动启动 Fletch 内核失败，请检查日志后重试。")
                : (en ? "Startup initialization failed. Check logs and retry."
                      : "启动初始化失败，请检查日志后重试。");
        var subText = isFaulted ? faultMsg
            : hasStartupIssue ? startupMsg
            : isPendingStart
                ? (en ? $"{coreLbl} · Saved changes pending apply on next start · Port {s.MixedPort}"
                      : $"{coreLbl} · 配置已保存（待应用），下次启动内核后生效 · 代理端口 {s.MixedPort}")
            : st.Running
                ? (en ? $"{coreLbl}{fgdTag} · Proxy {s.MixedPort} · API {s.ClashApiPort}"
                      : $"{coreLbl}{fgdTag} · 代理端口 {s.MixedPort} · 控制端口 {s.ClashApiPort}")
                : (en ? $"{coreLbl} · Proxy port {s.MixedPort} · Click Start Core to enable service"
                      : $"{coreLbl} · 代理端口 {s.MixedPort} · 点击「启动内核」以启用服务");
        SetText(_heroSubtitle, subText);
        SetToolTipIfChanged(_heroSubtitle, subText);

        var availVer = st.CoreInstalled ? Ctrl.GetAvailableCoreUpdateVersion(st.CoreVersion) : null;
        if (!string.IsNullOrEmpty(availVer)) {
            _coreUpdateBadge.Set(en ? "New Version" : "新版本", "warn");
            var tip = en ? $"New Fletch v{availVer} available (current v{st.CoreVersion}) — click to update"
                         : $"发现 Fletch 新版本 v{availVer}（当前 v{st.CoreVersion}），点击打开内核管理进行更新";
            if (!Eq(_lastCoreUpdateTip, tip)) { _lastCoreUpdateTip = tip; SetA11y(_coreUpdateBtn, tip); }
        }
        SetVis(_coreUpdateBtn, !string.IsNullOrEmpty(availVer));
        if (triggerSilentCoreCheck && !App.CurrentApp.IsUiSelfTestMode && !Ctrl.IsCustomDataDirectory && st.CoreInstalled)
            _ = Ctrl.CheckCoreUpdateSilentlyAsync();

        var cachedDelay = st.ResolvedNode != null ? Ctrl.GetEffectiveNodeDelay(st.ResolvedNode) : null;
        SetText(_routeLinkText, CleanStrategyName(st.Running ? st.ResolvedNode : st.Selected, lang));
        SetVis(_heroPingBtn, st.Running && !string.IsNullOrEmpty(st.ResolvedNode));
        if (st.Running) {
            SetText(_heroPingText, cachedDelay.HasValue ? $"{cachedDelay.Value} ms" : I18n.T("nodes.test", lang));
            _heroPingText.Foreground = cachedDelay.HasValue ? BrushOf(DelayColor(cachedDelay)) : PrimaryTextBrush();
            SetName(_heroPingBtn, en ? "Probe outbound latency" : "探测当前节点延迟");
        }
        _syncModeBar(null, st.ClashMode);
        _controlsRow.Opacity = showSetup ? 0.6 : 1.0;
        _controlsRow.IsHitTestVisible = !showSetup;
        _modeBar.IsEnabled = !showSetup;
        SetSwitchSuppressed(_sysProxySwitch, st.SystemProxyOn);
        _sysProxySwitch.IsEnabled = !showSetup && !_sysProxyRing.IsActive && ((st.Running && !s.EnableTun) || st.SystemProxyOn);
        SetToolTipIfChanged(_sysProxyCard, s.EnableTun ? (en ? "Not required while TUN mode is active" : "启用 TUN 模式时无需开启系统代理")
            : st.SystemProxyOn ? $"127.0.0.1:{s.MixedPort}"
            : (en ? "Route proxy-aware apps through local proxy" : "启用后，支持系统代理的应用将自动转发流量"));
        SetSwitchSuppressed(_tunSwitch, s.EnableTun);
        _tunSwitch.IsEnabled = !showSetup && !_tunRing.IsActive;
        SetToolTipIfChanged(_tunCard, st.TunOn ? (en ? "Dart TUN virtual adapter is active" : "Dart TUN 虚拟网卡运行中")
            : (en ? "Capture all system traffic via Dart TUN without restarting the app (UAC elevation required once)"
                  : "通过 Dart TUN 虚拟网卡接管全局流量，无需重启软件（首次开启将请求一次管理员授权）"));

        (_missingCoreBar.Message, _missingCoreActionBtn.Content, _missingCoreBar.IsOpen) =
            (I18n.T("dash.missingFletch", lang), I18n.T("setup.manageCore", lang), !showSetup && !st.CoreInstalled);
        SetVis(_missingCoreBar, !showSetup && !st.CoreInstalled);
        RenderStartupIssueBar(en, isStartupTunSkipped, isStartupCoreFailed, startupMsg, hasStartupIssue);
        RenderRecoveryBar(st, en, isRecUnk, isRecReq, isFaulted, isCfgSync, faultMsg, showRecoveryBar);
        if (showConsistencyBar) {
            _consistencyBar.Severity = isCfgRec ? InfoBarSeverity.Error : InfoBarSeverity.Warning;
            _consistencyBar.Title = isCfgNotApp ? (en ? "Saved, not yet applied" : "已保存，未生效")
                : isCfgUnk ? (en ? "Runtime state unknown" : "运行状态未知") : (en ? "Configuration recovery needed" : "配置需要恢复");
            var verNote = st.DesiredConfigVersion > st.AppliedConfigVersion && st.AppliedConfigVersion > 0
                ? (en ? $" (Applied v{st.AppliedConfigVersion}, Saved v{st.DesiredConfigVersion})"
                      : $"（生效版本 v{st.AppliedConfigVersion}，已保存 v{st.DesiredConfigVersion}）") : "";
            var fallbackMsg = isCfgNotApp
                ? (en ? "Changes were saved, but reloading the running configuration failed." : "配置已保存，但重新加载运行配置失败。")
                : isCfgUnk
                    ? (en ? "Could not confirm whether the running core applied the latest configuration."
                          : "无法确认运行内核是否已应用最新配置，请重试同步。")
                    : (en ? "Configuration apply failed and needs retry." : "配置应用失败，请重试应用。");
            var cfgMsg = !string.IsNullOrWhiteSpace(st.ConfigApplyMessage) ? st.ConfigApplyMessage : fallbackMsg;
            (_consistencyBar.Message, _consistencyRetryBtn.Content) = (cfgMsg + verNote,
                isCfgUnk ? (en ? "Retry Sync" : "重试同步") : (en ? "Retry Apply" : "重试应用"));
        }
        _consistencyBar.IsOpen = showConsistencyBar; SetVis(_consistencyBar, showConsistencyBar);
        if (!st.Running) ResetThroughputReadouts(lang, resetChart: true); else UpdatePeakBadge(en);

        RenderActiveSubSummary(st, en);
        var (reachable, total, ready) = Ctrl.GetAvailableNodesSummary(allNodes, st.Running);
        SetText(_kpiConnsText, st.Running ? totalConns.ToString() : "0");
        SetText(_kpiNodesText, ready ? $"{reachable} / {total}" : total.ToString());
        if (st.Running && !isFaulted && st.ResolvedNode != null
            && Ctrl.PeekNodeQualities()?.TryGetValue(st.ResolvedNode, out var rq) == true
            && rq.Level is not ("unknown" or "")) {
            _kpiQualityBadge.Set(SmartSelectionEngine.FormatQualityBadgeText(rq, en), rq.Level);
            var qTip = SmartSelectionEngine.FormatQualityTooltip(rq, en);
            SetToolTipIfChanged(_kpiQualityBadge, string.IsNullOrEmpty(qTip) ? null : qTip);
        } else {
            _kpiQualityBadge.Set(isFaulted ? (en ? "Recovery Needed" : "需要恢复")
                : !st.Running ? I18n.T("status.stopped", lang)
                : cachedDelay is < 200 ? (en ? "Good" : "良好")
                : cachedDelay is < 500 ? (en ? "Fair" : "一般") : (en ? "Online" : "在线"),
                isFaulted ? "warn" : !st.Running ? "neutral"
                : cachedDelay is < 200 ? "pass" : cachedDelay is < 500 ? "warn" : "accent");
            SetToolTipIfChanged(_kpiQualityBadge, null);
        }
        RenderEventsList(lang);
    }

    private void RenderStartupIssueBar(bool en, bool isTunSkipped, bool isCoreFailed, string message, bool show) {
        if (show) {
            _startupIssueBar.Severity = isTunSkipped ? InfoBarSeverity.Warning : InfoBarSeverity.Error;
            _startupIssueBar.Title = isTunSkipped
                ? (en ? "TUN auto-resume requires authorization" : "TUN 自动恢复需要授权")
                : isCoreFailed
                    ? (en ? "Core failed to start automatically" : "内核自动启动失败")
                    : (en ? "Startup initialization failed" : "启动初始化失败");
            _startupIssueBar.Message = message;
            _startupPrimaryBtn.Content = isTunSkipped ? (en ? "Start Core" : "启动内核") : (en ? "Retry Start" : "重试启动");
            _startupLogsBtn.Content = en ? "Open Logs" : "打开日志";
            SetVis(_startupPrimaryBtn, true);
            SetVis(_startupLogsBtn, !isTunSkipped);
        }
        _startupIssueBar.IsOpen = show;
        SetVis(_startupIssueBar, show);
    }

    private void RenderRecoveryBar(CoreRuntimeStatus st, bool en, bool isUnknown, bool isRequired,
        bool isFaulted, bool isConfigSynced, string faultMsg, bool show) {
        (_recoveryActionKind, _recoveryRetryTxId) = (RecoveryActionKind.None, null);
        void SetRecoveryAction(RecoveryActionKind kind, string label) {
            (_recoveryActionKind, _recoveryActionBtn.Content) = (kind, label); SetVis(_recoveryActionBtn, true);
        }
        if (show) {
            var items = st.PendingRecoveryItems ?? [];
            _recoveryDetailsBtn.Content = en ? "Details" : "查看详情";
            if (isUnknown) {
                (_recoveryBar.Severity, _recoveryBar.Title) =
                    (InfoBarSeverity.Warning, en ? "Recovery state could not be confirmed" : "恢复状态无法确认");
                _recoveryBar.Message = !string.IsNullOrWhiteSpace(st.RecoveryMessage) ? st.RecoveryMessage
                    : en ? "Unable to verify pending recovery transactions." : "无法读取或确认待恢复事务日志。";
                SetVis(_recoveryDetailsBtn, items.Count > 0);
                SetRecoveryAction(RecoveryActionKind.Recheck, en ? "Recheck" : "重新检查");
            } else if (isRequired) {
                var n = st.PendingRecoveryCount > 0 ? st.PendingRecoveryCount : items.Count;
                _recoveryBar.Severity = isFaulted ? InfoBarSeverity.Error : InfoBarSeverity.Warning;
                _recoveryBar.Title = n > 0
                    ? (st.Running && isConfigSynced
                        ? (en ? $"Current configuration applied · {n} recovery task(s) pending"
                              : $"当前配置已生效，仍有 {n} 项恢复任务未完成")
                        : (en ? $"{n} recovery task(s) pending" : $"仍有 {n} 项恢复任务未完成"))
                    : (st.Running && isConfigSynced
                        ? (en ? "Current configuration applied · Recovery required" : "当前配置已生效，仍有恢复项待处理")
                        : (en ? "Recovery required" : "需要恢复处理"));
                _recoveryBar.Message = !string.IsNullOrWhiteSpace(st.RecoveryMessage) ? st.RecoveryMessage
                    : en ? "One or more previous operations did not complete cleanly. View details or retry."
                         : "存在未完成的上次操作，请查看详情或重试恢复。";
                SetVis(_recoveryDetailsBtn, true);
                var firstRetryable = items.FirstOrDefault(static i => i.CanRetry);
                if (firstRetryable != null) {
                    _recoveryRetryTxId = firstRetryable.TransactionId;
                    SetRecoveryAction(RecoveryActionKind.RetryTx, FormatRecoveryRetryLabel(firstRetryable.OperationType, en));
                } else if (isFaulted && st.PendingRecoveryCount == 0)
                    SetRecoveryAction(RecoveryActionKind.RetryCore, en ? "Retry Apply" : "重试应用");
                else if (n == 0) SetRecoveryAction(RecoveryActionKind.Recheck, en ? "Recheck" : "重新检查");
                else SetVis(_recoveryActionBtn, false);
            } else {
                (_recoveryBar.Severity, _recoveryBar.Title, _recoveryBar.Message) =
                    (InfoBarSeverity.Error, en ? "Fletch Core recovery needed" : "Fletch 内核需要恢复", faultMsg);
                SetVis(_recoveryDetailsBtn, false);
                SetRecoveryAction(RecoveryActionKind.RetryCore, en ? "Retry Apply" : "重试应用");
            }
        }
        _recoveryBar.IsOpen = show; SetVis(_recoveryBar, show);
    }

    private void RenderActiveSubSummary(CoreRuntimeStatus st, bool en) {
        var store = Ctrl.Store;
        var summaryKey = (store.StoreEpoch, store.StoreMutationVersion, store.CustomNodesVersion, st.ActiveProfileId);
        if (!_hasActiveProfileSummaryCache || summaryKey != _activeProfileSummaryCacheKey) {
            _cachedActiveProfileSummary = store.GetActiveProfileSummary(st.ActiveProfileId);
            _activeProfileSummaryCacheKey = summaryKey;
            _hasActiveProfileSummaryCache = true;
        }
        var (activeSub, subCount, customCount) = _cachedActiveProfileSummary;
        long subUsed = (activeSub?.UserInfo?.Upload ?? 0) + (activeSub?.UserInfo?.Download ?? 0), subTotal = activeSub?.UserInfo?.Total ?? 0;
        var themeKey = ThemeKey;
        if (themeKey != _lastActiveSubThemeKey) {
            _lastActiveSubThemeKey = themeKey;
            _smartTelemetryText.Foreground = _haloTelemetryText.Foreground = SubtleTextBrush();
        }
        var localDay = DateOnly.FromDateTime(DateTime.Now);
        var hash = HashCode.Combine(HashCode.Combine(en, themeKey, localDay, customCount, subCount, activeSub?.Id),
            activeSub?.Name, activeSub?.NodeCount, subUsed, subTotal, activeSub?.UserInfo?.Expire, activeSub?.UpdatedAt);
        if (hash != _lastActiveSubHash || _activeSubContent.Children.Count == 0) {
            _lastActiveSubHash = hash;
            _activeSubContent.Children.Clear();
            var lang = en ? "en" : "zh";
            if (activeSub == null && customCount > 0) {
                AddTo(_activeSubContent, Cols("*,Auto", 8, Txt(I18n.T("profile.localOnly", lang), 14, semi: true, ellipsis: true),
                    MakeBadge(en ? $"{customCount} nodes" : $"{customCount} 节点", "indigo")),
                    Txt(en ? "Running with local nodes" : "当前使用本地节点运行", 12, subtle: true, wrap: true));
            } else if (activeSub == null) {
                _activeSubContent.Children.Add(MakeEmptyActionPanel(null,
                    subCount > 0
                        ? (en ? "No active profile. Enable a profile or add local nodes in Profiles."
                              : "当前未启用配置，请前往「配置与订阅」启用订阅或添加本地节点。")
                        : (en ? "No profiles configured yet. Add local nodes or import a subscription in Profiles."
                              : "尚未添加配置，请前往「配置与订阅」添加本地节点或导入远程订阅。"),
                    I18n.T("profile.manage", lang), () => Shell.NavigateToTab("subs"), framed: false));
            } else {
                _activeSubContent.Children.Add(Cols("*,Auto", 8, Txt(activeSub.Name, 14, semi: true, ellipsis: true),
                    HStack(6, MakeBadge(en ? $"{activeSub.NodeCount} nodes" : $"{activeSub.NodeCount} 节点", "accent"),
                        customCount > 0 ? MakeBadge(en ? $"+{customCount} local" : $"+{customCount} 本地", "indigo") : null)));
                var pct = subTotal > 0 ? Clamp((double)subUsed / subTotal, 0, 1) * 100.0 : 0.0;
                var (daysLeft, _, _, track) = BuildQuotaAndExpiryElements(activeSub.UserInfo,
                    en ? $"Subscription data usage {pct:0}%" : $"订阅流量已用 {pct:0}%");
                var exp = daysLeft is { } d ? (d < 0 ? (en ? " · Expired" : " · 已过期") : (en ? $" · {d}d left" : $" · 剩余 {d} 天")) : "";
                var synced = FormatUnixLocal(activeSub.UpdatedAt, "MM-dd HH:mm");
                var detail = track != null ? $"{I18n.FormatBytes(subUsed)} / {I18n.FormatBytes(subTotal)} ({pct:0}%){exp}"
                    : (en ? $"Last synced: {synced}" : $"上次更新：{synced}") + exp;
                var detailTb = Txt(detail, 12, subtle: true, ellipsis: true);
                SetToolTipIfChanged(detailTb, detail);
                AddTo(_activeSubContent, track, detailTb);
            }
        }
        var showTelemetry = activeSub != null || customCount > 0;
        var si = st.Running ? _smartInspect : null;
        var hh = st.Running ? _haloHealth : null;
        var hp = st.Running ? _haloPerf : null;
        UpdateKernelTelemetrySummary(showTelemetry, si, hh, hp, en);
    }
    private void UpdateKernelTelemetrySummary(bool showTelemetry, SmartInspectResponse? si, HaloHealthResponse? hh, HaloPerformanceResponse? hp, bool en) {
        var smartLine = showTelemetry ? SmartSelectionEngine.FormatDashboardSmartSummary(si, en) : null;
        var hasSmart = !string.IsNullOrEmpty(smartLine);
        if (hasSmart) {
            SetText(_smartTelemetryText, smartLine!);
            SetToolTipIfChanged(_smartTelemetryText, smartLine);
        } else {
            SetToolTipIfChanged(_smartTelemetryText, null);
        }
        SetVis(_smartTelemetryText, hasSmart);

        string? haloLine = null;
        if (showTelemetry && hh != null && (hh.ActiveQuicStreams + hh.ActiveH2Streams + hh.ActiveUdpSessions > 0
            || (hp?.QuicZeroRttAccepted ?? 0) > 0 || hh.UdpQueueDrops > 0 || !EqI(hh.Status, "ok"))) {
            var p50 = hp?.QuicDial is { EffectiveCount: > 0 } qd ? qd.P50Ms
                : hp?.H2Dial is { EffectiveCount: > 0 } h2d ? h2d.P50Ms
                : hp?.TcpSpliceDial is { EffectiveCount: > 0 } td ? td.P50Ms : 0.0;
            var zeroRtt = hp?.QuicZeroRttAccepted ?? 0;
            haloLine = $"Halo {hh.Status.ToUpperInvariant()} · QUIC {hh.ActiveQuicStreams}"
                + $" / H2 {hh.ActiveH2Streams} / UDP {hh.ActiveUdpSessions}"
                + (zeroRtt > 0 ? $" · 0-RTT {zeroRtt}" : "")
                + (p50 > 0 ? $" · p50 {p50:0}ms" : "")
                + (hh.UdpQueueDrops > 0 ? $" · drops {hh.UdpQueueDrops}" : "");
        }
        var hasHalo = !string.IsNullOrEmpty(haloLine);
        if (hasHalo) {
            SetText(_haloTelemetryText, haloLine!);
            SetToolTipIfChanged(_haloTelemetryText, haloLine);
        } else {
            SetToolTipIfChanged(_haloTelemetryText, null);
        }
        SetVis(_haloTelemetryText, hasHalo);
    }
    private void RenderEventsList(string lang) {
        var (allLogs, events) = (Ctrl.Core.GetRecentLogs(), new List<LogEntry>(_maxEventRows));
        for (var i = allLogs.Count - 1; i >= 0 && events.Count < _maxEventRows; i--)
            if (allLogs[i] is var l && (l.Line.StartsWith("[gui]", StringComparison.Ordinal) || l.Level is "warning" or "error")) events.Add(l);
        var hash = HashCode.Combine(lang, ThemeKey, _maxEventRows, events.Count,
            events.Count > 0 ? events[0].Sequence : 0L, events.Count > 0 ? events[^1].Sequence : 0L);
        if (hash == _lastEventsHash && _eventsList.Children.Count > 0) return;
        _lastEventsHash = hash; _eventsList.Children.Clear();
        if (events.Count == 0) {
            _eventsList.Children.Add(MakeSubPanel(Txt(I18n.T("dash.noEvents", lang), 12, subtle: true), new(12, 8, 12, 8)));
            return;
        }
        foreach (var ev in events) {
            var c = ev.Level == "error" ? AccessibleDangerColor() : ev.Level == "warning" ? AccessibleWarningColor() : AccessibleAccentColor();
            var dot = new Ellipse { Width = 6, Height = 6, Fill = BrushOf(c), VerticalAlignment = VAlign.Center };
            var msg = Txt(ev.Line.StartsWith("[gui]", StringComparison.Ordinal) ? ev.Line[5..].Trim() : ev.Line, 12, ellipsis: true);
            (msg.Foreground, msg.IsTextSelectionEnabled) = (ev.Level == "error" ? BrushOf(AccessibleDangerColor()) : PrimaryTextBrush(), true);
            _eventsList.Children.Add(MakeSubPanel(
                Cols("Auto,Auto,*", 8, dot, Txt(ev.Timestamp.ToString("HH:mm:ss"), 11, subtle: true, mono: true), msg), new(10, 4, 10, 4)));
        }
    }
}
