using Dart.App.Helpers;
using Dart.Core.Localization;
using Dart.Core.Models;
using Dart.Core.Runtime;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Navigation;

namespace Dart.App.Views;

public sealed partial class DnsView : Page, IShellPage
{
    private static readonly (string Key, string Zh, string En)[] SrcFilterOptions =
    [
        ("", "全部来源", "All Sources"),
        ("fake-ip", "Fake-IP", "Fake-IP"),
        ("cache", "缓存命中", "Cache Hit"),
        ("upstream", "上游解析", "Upstream"),
        ("hosts", "Hosts", "Hosts"),
        ("error", "解析失败", "Error")
    ];

    private static readonly (string Key, string Zh, string En)[] TypeFilterOptions =
    [
        ("", "全部类型", "All Types"),
        ("A", "A", "A"),
        ("AAAA", "AAAA", "AAAA"),
        ("HTTPS", "HTTPS", "HTTPS"),
        ("HOST", "HOST", "HOST")
    ];

    private DartController _ctrl = null!;
    private DispatcherQueueTimer? _pollTimer;
    private bool _initialized;

    private Grid _kpiGrid = null!;
    private TextBlock[] _kpiLabels = null!;
    private TextBlock[] _kpiValues = null!;
    private Action<double> _applyKpiWidth = null!;

    private AutoSuggestBox _searchBox = null!;
    private DropDownButton _srcDropDown = null!;
    private Action<bool, string> _syncSrcDropDown = null!;
    private DropDownButton _typeDropDown = null!;
    private Action<bool, string> _syncTypeDropDown = null!;

    private readonly CommandBar _cmdBar = new()
    {
        DefaultLabelPosition = CommandBarDefaultLabelPosition.Right,
        Background = UiKit.BrushOf(Microsoft.UI.Colors.Transparent),
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly AppBarToggleButton _pauseCmd = new() { Icon = new SymbolIcon(Symbol.Pause), AccessKey = "U" };
    private readonly AppBarButton _resetCmd = new() { Icon = new SymbolIcon(Symbol.ClearSelection), Visibility = Visibility.Collapsed, AccessKey = "C" };
    private readonly AppBarButton _clearListCmd = new() { Icon = new SymbolIcon(Symbol.Clear), AccessKey = "L" };
    private readonly AppBarButton _clearCacheCmd = new() { Icon = new SymbolIcon(Symbol.Refresh), AccessKey = "D" };
    private readonly MenuFlyoutItem _flushDnsItem = new() { Icon = UiKit.FluentIcon("\uE72C", 14) };
    private readonly MenuFlyoutItem _flushFakeIpItem = new() { Icon = UiKit.FluentIcon("\uE74D", 14) };

    private Action<double> _applyToolbarWidth = null!;
    private readonly Border _emptyHost = new() { Visibility = Visibility.Collapsed };
    private ItemsRepeater _rowsRepeater = null!;
    private PooledElementFactory _rowFactory = null!;

    private List<DnsRecordItem> _currentFiltered = [];
    private string _srcFilter = "";
    private string _typeFilter = "";
    private bool _isActive;
    private bool _suppressFilterEvents;
    private int _refreshSeq;
    private int _lastBoundCount;
    private long _enteredTick;
    private bool _hasInitialRender;
    private double _lastViewportHeight = 680;
    private DnsRecordsSnapshot? _lastSnap;
    private string _lastRenderSig = "";

    public string TabKey => "dns";

    public DnsView()
    {
        InitializeComponent();
        SizeChanged += (_, e) => { if (_initialized) ApplyResponsiveLayout(e.NewSize.Width); };
        Unloaded += (_, _) => SetPollingActive(false);
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _isActive = true;
        _enteredTick = Environment.TickCount64;
        EnsureBuilt();
        if (!_hasInitialRender)
            RenderInitialStateSync(_ctrl.Store.CurrentLanguage);
        SetPollingActive(!App.CurrentApp.MainShell!.IsHiddenInTray);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _isActive = false;
        _hasInitialRender = false;
        SetPollingActive(false);
    }

    private void ResetViewState()
    {
        _currentFiltered = [];
        _lastSnap = null;
        _lastRenderSig = "";
        _lastBoundCount = 0;
        if (_initialized)
        {
            _rowsRepeater.ItemsSource = null;
            _rowFactory?.TrimPool();
        }
    }

    public void OnHostMetricsChanged(double viewportWidth, double viewportHeight, bool forceRelayout = false)
    {
        EnsureBuilt();
        if (viewportWidth > 0) ApplyResponsiveLayout(viewportWidth);
        if (viewportHeight > 0)
        {
            _lastViewportHeight = viewportHeight;
            _emptyHost.MinHeight = Math.Clamp(viewportHeight - 170, 96, 360);
        }
    }

    public Task RefreshPageAsync(CoreRuntimeStatus? preloadedStatus = null)
    {
        EnsureBuilt();
        return RefreshAsync();
    }

    public bool FocusSearchBox() => _initialized && _searchBox.Focus(FocusState.Keyboard);

    private void EnsureBuilt()
    {
        if (_initialized) return;
        _ctrl ??= App.CurrentApp.Controller;
        _initialized = true;

        _pollTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _pollTimer.Interval = TimeSpan.FromSeconds(2.5);
        _pollTimer.Tick += async (_, _) =>
        {
            if (_isActive && _pauseCmd.IsChecked != true && !App.CurrentApp.IsDisplayOff)
            {
                try { await RefreshAsync(); }
                catch { }
            }
        };

        (_kpiGrid, _kpiLabels, _kpiValues, _applyKpiWidth) = UiKit.CreateKpiStrip(4, wrapBelowWidth: 620);
        for (var i = 0; i < 4; i++)
        {
            _kpiValues[i].Text = "0";
            _kpiValues[i].FontSize = 16;
            _kpiValues[i].FontWeight = FontWeights.SemiBold;
        }

        _searchBox = UiKit.CreateSearchBox(I18n.T("dns.searchPlaceholder", _ctrl.Store.CurrentLanguage), 245);
        _searchBox.TextChanged += (_, _) => { if (!_suppressFilterEvents) ApplyInMemoryFilterOrRefresh(); };
        _searchBox.QuerySubmitted += (_, _) => { if (!_suppressFilterEvents) ApplyInMemoryFilterOrRefresh(); };

        (_srcDropDown, _syncSrcDropDown) = UiKit.CreateLocalizedRadioDropDown(
            "DnsSrcGroup", SrcFilterOptions, "", v => { _srcFilter = v; ApplyInMemoryFilterOrRefresh(); }, accessKey: "S");
        (_typeDropDown, _syncTypeDropDown) = UiKit.CreateLocalizedRadioDropDown(
            "DnsTypeGroup", TypeFilterOptions, "", v => { _typeFilter = v; ApplyInMemoryFilterOrRefresh(); }, accessKey: "T");

        _pauseCmd.Click += async (_, _) =>
        {
            ApplyStaticLabels(_ctrl.Store.CurrentLanguage);
            if (_pauseCmd.IsChecked != true)
                await UiKit.RunSafeAsync(_ctrl, () => RefreshAsync(forceLive: true));
        };

        _resetCmd.Click += (_, _) =>
        {
            _suppressFilterEvents = true;
            _searchBox.Text = "";
            _srcFilter = "";
            _typeFilter = "";
            _suppressFilterEvents = false;
            ApplyInMemoryFilterOrRefresh();
        };

        _clearListCmd.Click += async (_, _) =>
        {
            await UiKit.RunSafeAsync(_ctrl, async () =>
            {
                await _ctrl.Api.ClearDnsRecordsAsync();
                _ctrl.LastDnsSnapshot = null;
                await RefreshAsync(forceLive: true);
            }, _clearListCmd);
            _clearListCmd.IsEnabled = _ctrl.Core.IsRunning && (_lastSnap?.Supported ?? true);
        };

        _flushDnsItem.Click += (_, _) => _ = RunCacheFlushAsync(
            () => _ctrl.Api.FlushDnsCacheAsync(),
            "DNS cache flushed.", "已刷新内核 DNS 缓存。",
            "Active core does not support DNS cache flush.", "当前内核不支持刷新 DNS 缓存。");

        _flushFakeIpItem.Click += (_, _) => _ = RunCacheFlushAsync(
            () => _ctrl.Api.FlushFakeIpCacheAsync(),
            "Fake-IP cache pool flushed.", "已清空 Fake-IP 映射缓存池。",
            "Active core does not support Fake-IP flush.", "当前内核不支持清空 Fake-IP 缓存。");

        var cacheFlyout = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };
        cacheFlyout.Items.Add(_flushDnsItem);
        cacheFlyout.Items.Add(_flushFakeIpItem);
        _clearCacheCmd.Flyout = cacheFlyout;

        _cmdBar.PrimaryCommands.Add(_pauseCmd);
        _cmdBar.PrimaryCommands.Add(_resetCmd);
        _cmdBar.PrimaryCommands.Add(_clearListCmd);
        _cmdBar.PrimaryCommands.Add(_clearCacheCmd);

        var (toolbarGrid, applyToolbarWidth) = UiKit.CreateReflowHeaderBar(
            UiKit.HStack(8, _searchBox, _srcDropDown, _typeDropDown), _cmdBar, wrapBelowWidth: 680, columnSpacing: 8, rowSpacing: 8);
        _applyToolbarWidth = applyToolbarWidth;

        _rowFactory = new PooledElementFactory(
            () => new DnsRowControl(
                domain => _searchBox.Text = domain,
                text => UiKit.CopyTextWithToast(text, _ctrl, "Copied DNS record.", "已复制 DNS 记录。")),
            el => (el as DnsRowControl)?.Clear(),
            maxPool: 16);

        _rowsRepeater = new ItemsRepeater { Layout = new StackLayout { Spacing = 4 }, ItemTemplate = _rowFactory };
        _rowsRepeater.ElementPrepared += (_, e) =>
        {
            if (e.Element is DnsRowControl row && e.Index >= 0 && e.Index < _currentFiltered.Count)
                row.Bind(_currentFiltered[e.Index], _ctrl.Store.CurrentLanguage == "en");
        };
        _rowsRepeater.ElementClearing += (_, e) => (e.Element as DnsRowControl)?.Clear();

        Content = UiKit.VStack(8, _kpiGrid, UiKit.MakePanel(toolbarGrid, new Thickness(10, 2, 6, 2)), _emptyHost, _rowsRepeater);

        var initLang = _ctrl.Store.CurrentLanguage;
        ApplyResponsiveLayout(ActualWidth > 0 ? ActualWidth : (App.CurrentApp.MainShell?.CurrentContentViewportWidth ?? 780));
        ApplyStaticLabels(initLang);
        RenderInitialStateSync(initLang);
    }

    private void RenderInitialStateSync(string lang)
    {
        var isEn = lang == "en";
        if (!_ctrl.Core.IsRunning)
        {
            ApplyStoppedState(isEn);
        }
        else if (_ctrl.LastDnsSnapshot is { } cached)
        {
            ApplySnapshotToUi(cached, isEn);
        }
        else
        {
            ShowEmpty(isEn
                ? "Loading live DNS query records..."
                : "正在读取实时 DNS 解析记录...");
        }
        _hasInitialRender = true;
    }

    private async Task RunCacheFlushAsync(Func<Task<bool>> flushAsync, string okEn, string okZh, string failEn, string failZh)
    {
        var isEn = _ctrl.Store.CurrentLanguage == "en";
        await UiKit.RunSafeAsync(_ctrl, async () =>
        {
            var ok = await flushAsync();
            _ctrl.RaiseToast(ok ? (isEn ? okEn : okZh) : (isEn ? failEn : failZh), !ok);
            await RefreshAsync(forceLive: true);
        }, _clearCacheCmd);
        _clearCacheCmd.IsEnabled = _ctrl.Core.IsRunning;
    }

    private void ApplyInMemoryFilterOrRefresh()
    {
        if (!_initialized || !_isActive) return;
        var lang = _ctrl.Store.CurrentLanguage;
        ApplyStaticLabels(lang);
        if (_lastSnap != null && _ctrl.Core.IsRunning)
            ApplySnapshotToUi(_lastSnap, lang == "en");
        else
            _ = RefreshAsync();
    }

    private void ApplyResponsiveLayout(double width)
    {
        _searchBox.Width = width < 680 ? 220 : (width < 920 ? 245 : 290);
        _applyKpiWidth(width);
        _applyToolbarWidth(width);
    }

    private void ApplyStaticLabels(string lang)
    {
        var isEn = lang == "en";
        _kpiLabels[0].Text = isEn ? "Filtered / Records" : "筛选 / 记录数";
        _kpiLabels[1].Text = isEn ? "DNS Cache" : "DNS 缓存条目";
        _kpiLabels[2].Text = isEn ? "Fake-IP Pool" : "Fake-IP 映射池";
        _kpiLabels[3].Text = isEn ? "Queries / Cache Rate" : "累计解析 / 缓存命中";
        _kpiValues[1].Foreground = UiKit.BrushOf(UiKit.AccessibleSuccessColor());
        _kpiValues[2].Foreground = UiKit.BrushOf(UiKit.AccessibleAccentColor());

        UiKit.SetSearchPlaceholder(_searchBox, I18n.T("dns.searchPlaceholder", lang));
        _syncSrcDropDown(isEn, _srcFilter);
        UiKit.SetA11y(_srcDropDown, isEn ? "DNS source filter" : "DNS 来源筛选");
        _syncTypeDropDown(isEn, _typeFilter);
        UiKit.SetA11y(_typeDropDown, isEn ? "DNS record type filter" : "DNS 记录类型筛选");

        _pauseCmd.Label = _pauseCmd.IsChecked == true ? (isEn ? "Paused" : "已暂停") : (isEn ? "Pause" : "暂停");
        _resetCmd.Label = I18n.T("dns.reset", lang);
        _clearListCmd.Label = I18n.T("dns.clearList", lang);
        _clearCacheCmd.Label = I18n.T("dns.clearCache", lang);
        _flushDnsItem.Text = I18n.T("dns.flushDns", lang);
        _flushFakeIpItem.Text = I18n.T("dns.flushFakeIp", lang);
        ToolTipService.SetToolTip(_pauseCmd, isEn ? "Pause / resume live refresh" : "暂停 / 恢复实时刷新");
        ToolTipService.SetToolTip(_clearListCmd, isEn ? "Clear displayed DNS query history" : "清空当前显示的 DNS 查询记录");
        ToolTipService.SetToolTip(_clearCacheCmd, isEn ? "Flush DNS cache or Fake-IP mapping pool" : "刷新 DNS 缓存或清空 Fake-IP 映射池");
    }

    public void SetPollingActive(bool active)
    {
        if (!_initialized || _pollTimer == null) return;
        if (active)
        {
            _pauseCmd.IsChecked = false;
            _pollTimer.Start();
        }
        else
        {
            _refreshSeq++;
            _pollTimer.Stop();
            ResetViewState();
        }
    }

    private void ShowEmpty(string message)
    {
        _lastBoundCount = 0;
        _rowsRepeater.ItemsSource = null;
        _rowsRepeater.MinHeight = 0;
        _rowsRepeater.Visibility = Visibility.Collapsed;
        _emptyHost.Child = UiKit.MakeEmptyPanel(message);
        _emptyHost.Visibility = Visibility.Visible;
    }

    private void ApplyStoppedState(bool isEn)
    {
        for (var i = 0; i < 4; i++) _kpiValues[i].Text = "0";
        _clearCacheCmd.IsEnabled = false;
        _clearListCmd.IsEnabled = false;
        ResetViewState();
        ShowEmpty(isEn
            ? "Core is not running. Start it to inspect live DNS queries and flush DNS/Fake-IP caches."
            : "内核尚未运行，启动后可查看实时 DNS 解析记录并手动刷新 DNS / Fake-IP 缓存。");
    }

    private void ApplySnapshotToUi(DnsRecordsSnapshot snap, bool isEn)
    {
        _clearCacheCmd.IsEnabled = true;
        _clearListCmd.IsEnabled = snap.Supported;

        if (!snap.Supported)
        {
            for (var i = 0; i < 4; i++) _kpiValues[i].Text = "—";
            _currentFiltered = [];
            ShowEmpty(isEn
                ? "The active core (Mihomo) does not expose live DNS query history, but you can still use the Clear Cache menu above. Switch to Fletch Core for full real-time DNS records."
                : "当前运行的 Mihomo 内核不支持导出实时 DNS 查询记录，但仍可使用上方「清理缓存」菜单；切换至 Fletch 专属内核可查看完整实时 DNS 记录。");
            return;
        }

        var q = _searchBox.Text.Trim();
        var topId = snap.Records.Count > 0 ? snap.Records[0].Id : 0;
        var sig = $"{isEn}|{UiKit.IsDarkTheme}|{UiKit.IsHighContrast}|{q}|{_srcFilter}|{_typeFilter}|{snap.Records.Count}|{topId}|{snap.CacheCount}|{snap.FakeIpCount}|{snap.TotalQueries}|{snap.CacheHits}";
        if (sig == _lastRenderSig)
            return;
        _lastRenderSig = sig;
        _lastSnap = snap;

        var hasFilter = !string.IsNullOrEmpty(q) || !string.IsNullOrEmpty(_srcFilter) || !string.IsNullOrEmpty(_typeFilter);
        _currentFiltered = snap.Records.Where(r => DnsRecordItem.MatchesFilter(r, q, _srcFilter, _typeFilter)).ToList();
        _resetCmd.Visibility = hasFilter ? Visibility.Visible : Visibility.Collapsed;

        _kpiValues[0].Text = $"{_currentFiltered.Count} / {snap.Records.Count}";
        _kpiValues[1].Text = snap.CacheCount.ToString();
        _kpiValues[2].Text = snap.FakeIpEnabled ? snap.FakeIpCount.ToString() : (isEn ? "Off" : "未启用");

        var realQueries = Math.Max(0, snap.TotalQueries - snap.FakeIpHits);
        var hitPct = realQueries > 0 ? (int)Math.Round(snap.CacheHits * 100.0 / realQueries) : 0;
        _kpiValues[3].Text = realQueries > 0 ? $"{snap.TotalQueries} · {hitPct}%" : snap.TotalQueries.ToString();

        if (_currentFiltered.Count == 0)
        {
            ShowEmpty(snap.Records.Count == 0
                ? (isEn ? "No DNS queries recorded yet." : "暂无 DNS 解析记录，访问网页后将自动显示。")
                : (isEn ? "No DNS records match the current filter." : "未找到匹配当前筛选条件的 DNS 记录。"));
            return;
        }

        _emptyHost.Visibility = Visibility.Collapsed;
        _rowsRepeater.MinHeight = Math.Min(_currentFiltered.Count * 52.0, Math.Max(160.0, _lastViewportHeight - 170.0));
        _rowsRepeater.Visibility = Visibility.Visible;
        UiKit.SyncRepeater(_rowsRepeater, _currentFiltered.Count, ref _lastBoundCount, (el, idx) =>
        {
            if (el is DnsRowControl row && idx < _currentFiltered.Count)
                row.Bind(_currentFiltered[idx], isEn);
        });
    }

    public async Task RefreshAsync(bool forceLive = false)
    {
        if (!_initialized || !_isActive) return;
        var seq = ++_refreshSeq;
        if (!forceLive && _hasInitialRender && UiKit.AreAnimationsEnabled())
        {
            var rem = 380 - (Environment.TickCount64 - _enteredTick);
            if (rem > 0)
            {
                await Task.Delay((int)rem);
                if (seq != _refreshSeq || !_isActive) return;
            }
        }
        var lang = _ctrl.Store.CurrentLanguage;
        var isEn = lang == "en";
        ApplyStaticLabels(lang);

        if (!_ctrl.Core.IsRunning)
        {
            ApplyStoppedState(isEn);
            return;
        }

        if (_pauseCmd.IsChecked == true && !forceLive)
        {
            if (_lastSnap != null)
                ApplySnapshotToUi(_lastSnap, isEn);
            return;
        }

        DnsRecordsSnapshot snap;
        try { snap = await _ctrl.Api.GetDnsRecordsAsync(); }
        catch { return; }
        _ctrl.LastDnsSnapshot = snap;
        if (seq != _refreshSeq || !_isActive) return;

        if (_pollTimer != null)
            _pollTimer.Interval = TimeSpan.FromSeconds(App.CurrentApp.IsLowPowerState ? 5.0 : 2.5);

        ApplySnapshotToUi(snap, isEn);
    }

    private sealed partial class DnsRowControl : Grid
    {
        private readonly BadgeSlot _srcBadge = new();
        private readonly BadgeSlot _typeBadge = new();
        private readonly HyperlinkButton _domainBtn = new() { Padding = new Thickness(0), FontSize = 13, FontWeight = FontWeights.SemiBold };
        private readonly TextBlock _metaText = UiKit.Txt(size: 11.5, subtle: true, ellipsis: true);
        private readonly TextBlock _answerText = UiKit.Txt(size: 12, mono: true, ellipsis: true);
        private readonly TextBlock _latencyText = UiKit.Txt(size: 11, subtle: true, mono: true);
        private readonly Button _copyBtn;

        private string _boundDomain = "";
        private string _boundCopyText = "";

        public DnsRowControl(Action<string> onFilterDomain, Action<string> onCopyRecord)
        {
            UiKit.StyleCardPanel(this, new Thickness(10, 6, 10, 6), 6);
            ColumnSpacing = 12;
            _answerText.HorizontalAlignment = HorizontalAlignment.Right;
            _latencyText.HorizontalAlignment = HorizontalAlignment.Right;

            _domainBtn.Click += (_, _) => { if (!string.IsNullOrEmpty(_boundDomain)) onFilterDomain(_boundDomain); };
            _copyBtn = new Button
            {
                Content = UiKit.FluentIcon("\uE8C8", 11),
                Padding = new Thickness(8, 6, 8, 6),
                CornerRadius = new CornerRadius(6),
                VerticalAlignment = VerticalAlignment.Center
            };
            _copyBtn.Click += (_, _) => { if (!string.IsNullOrEmpty(_boundCopyText)) onCopyRecord(_boundCopyText); };

            var leftStack = UiKit.VStack(2, UiKit.HStack(6, _srcBadge, _typeBadge, _domainBtn), _metaText);
            var rightStack = UiKit.VStack(2, _answerText, _latencyText);
            rightStack.HorizontalAlignment = HorizontalAlignment.Right;
            rightStack.VerticalAlignment = VerticalAlignment.Center;

            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.3, GridUnitType.Star) });
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            SetColumn(leftStack, 0);
            SetColumn(rightStack, 1);
            SetColumn(_copyBtn, 2);
            Children.Add(leftStack);
            Children.Add(rightStack);
            Children.Add(_copyBtn);
        }

        public void Bind(DnsRecordItem item, bool isEn)
        {
            _boundDomain = item.Domain;
            var ansSummary = item.Answers.Count > 0 ? string.Join(", ", item.Answers) : (isEn ? "(empty)" : "无记录");
            _boundCopyText = $"{item.Domain} ({item.Qtype}) -> {ansSummary}";

            var (srcLabel, srcTone) = item.Source.Trim().ToLowerInvariant() switch
            {
                "fake-ip" or "fakeip" => ("FAKE-IP", "teal"),
                "suppressed" => (isEn ? "SKIP" : "已拦截", "neutral"),
                "cache" => ("CACHE", "pass"),
                "hosts" => ("HOSTS", "indigo"),
                "direct" => ("DIRECT", "pass"),
                "proxy-server" => ("NODE", "accent"),
                "policy" => ("POLICY", "accent"),
                "fallback" => ("FALLBACK", "warn"),
                "system" => ("SYSTEM", "neutral"),
                "error" => ("ERROR", "fail"),
                _ => ("DNS", "accent")
            };
            _srcBadge.Set(srcLabel, srcTone);

            var qt = string.IsNullOrWhiteSpace(item.Qtype) ? "A" : item.Qtype.ToUpperInvariant();
            _typeBadge.Set(qt, qt switch { "AAAA" => "teal", "HTTPS" or "SVCB" => "warn", "HOST" => "neutral", _ => "indigo" });

            _domainBtn.Content = item.Domain;
            var timeText = DateTimeOffset.TryParse(item.Time, out var dto) ? dto.ToLocalTime().ToString("HH:mm:ss") : item.Time;
            _metaText.Text = string.IsNullOrEmpty(item.Upstream) ? timeText : $"{timeText} · {item.Upstream}";
            _answerText.Text = ansSummary;
            var latText = item.LatencyMs <= 0 ? "< 1 ms" : $"{item.LatencyMs} ms";
            _latencyText.Text = item.Cached ? (isEn ? $"{latText} · Cached" : $"{latText} · 缓存") : latText;

            UiKit.SetA11y(_copyBtn, isEn ? $"Copy {item.Domain}" : $"复制 {item.Domain} 解析记录");
        }

        public void Clear()
        {
            _boundDomain = "";
            _boundCopyText = "";
        }
    }
}
