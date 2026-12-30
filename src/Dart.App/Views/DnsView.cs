using Dart.App.Helpers;
using Dart.Core.Models;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using static System.Math;
using static Dart.App.Helpers.UiKit;
using static Microsoft.UI.Xaml.Visibility;
using HAlign = Microsoft.UI.Xaml.HorizontalAlignment;

namespace Dart.App.Views;

[Bindable]
public sealed partial class DnsView : LivePollingPageBase {
    private static readonly (string Key, string Zh, string En)[] SrcOpts = [
        ("", "全部来源", "All Sources"), ("fake-ip", "Fake-IP", "Fake-IP"), ("cache", "缓存命中", "Cache Hit"),
        ("upstream", "上游解析", "Upstream"), ("hosts", "Hosts", "Hosts"), ("error", "解析失败", "Error")];
    private static readonly (string Key, string Zh, string En)[] TypeOpts = [
        ("", "全部类型", "All Types"), ("A", "A", "A"), ("AAAA", "AAAA", "AAAA"), ("HTTPS", "HTTPS", "HTTPS"), ("HOST", "HOST", "HOST")];

    private readonly AppBarButton _clearListCmd = MakeAppBarBtn(new SymbolIcon(Symbol.Clear), "L"),
        _clearCacheCmd = MakeAppBarBtn(new SymbolIcon(Symbol.Refresh), "D", id: "DnsClearCacheButton");
    private readonly Border _emptyHost = new() { Visibility = Collapsed };
    private readonly List<DnsRecordItem> _filterScratch = [];
    private Grid _leftFilters = null!;
    private ItemsRepeater _rowsRepeater = null!;
    private PooledElementFactory _rowFactory = null!;
    private IReadOnlyList<DnsRecordItem> _filtered = [];
    private string _srcFilter = "", _typeFilter = "", _lastLabelsKey = "", _stoppedRenderKey = "";
    private int _boundCount, _lastSigHash;
    private bool _hasSig;
    private DnsRecordsSnapshot? _lastSnap;

    public override string TabKey => "dns";
    protected override TimeSpan BasePollInterval => TimeSpan.FromSeconds(2.5);
    protected override bool HasCachedSnapshot => _lastSnap != null;
    protected override void OnViewportHeightChanged(double h) => _emptyHost.MinHeight = Clamp(h - 170, 96, 360);
    protected override void OnResponsiveWidthChanged(double w, bool force) {
        var narrow = w > 0 && w < 680;
        _leftFilters.ColumnDefinitions[0].Width = narrow ? Star() : GridLength.Auto;
        (SearchBox.Width, SearchBox.MinWidth, SearchBox.HorizontalAlignment) = narrow
            ? (double.NaN, 110, HAlign.Stretch) : (w < 920 ? 245 : 290, 0, HAlign.Left);
    }
    protected override void OnPollingStopped(bool clearCache) { _stoppedRenderKey = ""; ResetViewState(); }
    protected override void ReapplyCachedSnapshot(bool en) { if (_lastSnap != null) ApplySnapshotToUi(_lastSnap, en); }
    private void ShowEmpty(string msg) =>
        SyncRepeaterWithEmpty(_rowsRepeater, _emptyHost, 0, ref _boundCount, 0, msg, static (_, _) => { });

    protected override void BuildView() {
        InitPollingScaffolding(T("dns.searchPlaceholder"), 245, ApplyFilterOrRefresh, () => _srcFilter = _typeFilter = "");
        Id(SearchBox, "DnsSearchBox"); Id(PauseCmd, "DnsPauseButton");
        var (srcDrop, syncSrc) = CreateLocalizedRadioDropDown("DnsSrcGroup", SrcOpts, "",
            v => { _srcFilter = v; ApplyFilterOrRefresh(); }, accessKey: "S");
        var (typeDrop, syncType) = CreateLocalizedRadioDropDown("DnsTypeGroup", TypeOpts, "",
            v => { _typeFilter = v; ApplyFilterOrRefresh(); }, accessKey: "T");
        _clearListCmd.Click += async (_, _) => {
            await RunSafe(async () => {
                await Ctrl.Api.ClearDnsRecordsAsync();
                Ctrl.LastDnsSnapshot = null;
                await RefreshLiveAsync(true);
            }, _clearListCmd);
            _clearListCmd.IsEnabled = Ctrl.Core.IsRunning && (_lastSnap?.Supported ?? true);
        };
        var flushDns = MakeMenuItem("", "\uE72C", () => _ = FlushAsync(() => Ctrl.Api.FlushDnsCacheAsync(),
            "DNS cache flushed.", "已刷新内核 DNS 缓存。", "DNS cache flush unsupported.", "当前内核不支持刷新 DNS 缓存。"));
        var flushFakeIp = MakeMenuItem("", "\uE74D", () => _ = FlushAsync(() => Ctrl.Api.FlushFakeIpCacheAsync(),
            "Fake-IP cache flushed.", "已清空 Fake-IP 映射缓存池。", "Fake-IP flush unsupported.", "当前内核不支持清空 Fake-IP 缓存。"));
        _clearCacheCmd.Flyout = MakeFlyout(FlyoutPlacementMode.BottomEdgeAlignedRight, flushDns, flushFakeIp);
        OnLoc((_, en) => {
            syncSrc(en, _srcFilter); SetA11y(srcDrop, en ? "DNS source filter" : "DNS 来源筛选");
            syncType(en, _typeFilter); SetA11y(typeDrop, en ? "DNS record type filter" : "DNS 记录类型筛选");
            (flushDns.Text, flushFakeIp.Text) = (T("dns.flushDns"), T("dns.flushFakeIp"));
        });
        _leftFilters = Cols("Auto,Auto,Auto", 6, SearchBox, srcDrop, typeDrop);
        var (toolbar, applyW) = CreateReflowHeaderBar(_leftFilters,
            CreateCommandBar(PauseCmd, ResetCmd, _clearListCmd, _clearCacheCmd), 680, 8, 8);
        OnWidth(applyW);
        (_rowsRepeater, _rowFactory) = CreatePooledRepeater(
            () => new DnsRowControl(d => SearchBox.Text = d, t => CopyWithToast(t, "Copied DNS record.", "已复制 DNS 记录。")),
            (row, idx) => { if (idx >= 0 && idx < _filtered.Count) row.Bind(_filtered[idx], IsEn); }, r => r.Clear(), 4, 16);
        Content = VStack(8, KpiGrid, MakePanel(toolbar, new(10, 5, 6, 5)), PollErrorBar, _emptyHost, _rowsRepeater);
    }
    private void ResetViewState() {
        (_filtered, _lastSnap, _hasSig, _boundCount) = ([], null, false, 0);
        _filterScratch.Clear();
        if (Initialized) { _rowsRepeater.ItemsSource = null; _rowFactory?.TrimPool(); }
    }
    protected override void RenderInitialStateSync(string lang) {
        var en = lang == "en";
        if (!Ctrl.Core.IsRunning) ApplyStoppedState(en);
        else if (Ctrl.LastDnsSnapshot is { } c) ApplySnapshotToUi(c, en);
        else { _stoppedRenderKey = ""; ShowEmpty(en ? "Loading live DNS query records..." : "正在读取实时 DNS 解析记录..."); }
        HasInitialRender = true;
    }
    private async Task FlushAsync(Func<Task<bool>> fn, string okEn, string okZh, string failEn, string failZh) {
        await RunSafe(async () => {
            var ok = await fn();
            Toast(ok ? okEn : failEn, ok ? okZh : failZh, !ok);
            await RefreshLiveAsync(true);
        }, _clearCacheCmd);
        _clearCacheCmd.IsEnabled = Ctrl.Core.IsRunning;
    }
    private void ApplyFilterOrRefresh() {
        SearchDebouncer?.Cancel();
        if (!Initialized || !IsPageActive) return;
        ApplyStaticLabels(Lang);
        if (_lastSnap != null && Ctrl.Core.IsRunning) ApplySnapshotToUi(_lastSnap, IsEn);
        else _ = RefreshLiveAsync(false);
    }
    protected override void ApplyStaticLabels(string lang) {
        var key = $"{lang}|{ThemeKey}|{_srcFilter}|{_typeFilter}|{PauseCmd.IsChecked == true}";
        if (Eq(key, _lastLabelsKey)) return;
        (_lastLabelsKey, var en) = (key, lang == "en");
        string[] kpi = en ? ["Filtered / Records", "DNS Cache", "Fake-IP Pool", "Queries / Cache Rate"]
                          : ["筛选 / 记录数", "DNS 缓存条目", "Fake-IP 映射池", "累计解析 / 缓存命中"];
        for (var i = 0; i < 4; i++) KpiLabels[i].Text = kpi[i];
        (KpiValues[1].Foreground, KpiValues[2].Foreground) = (BrushOf(AccessibleSuccessColor()), BrushOf(AccessibleAccentColor()));
        SetSearchPlaceholder(SearchBox, T("dns.searchPlaceholder")); ApplyLoc(lang);
        SyncPauseCommandLabel(en);
        (ResetCmd.Label, _clearListCmd.Label, _clearCacheCmd.Label) = (T("dns.reset"), T("dns.clearList"), T("dns.clearCache"));
        SetTip(PauseCmd, en ? "Pause / resume live refresh" : "暂停 / 恢复实时刷新");
        SetTip(_clearListCmd, en ? "Clear displayed DNS query history" : "清空当前显示的 DNS 查询记录");
        SetTip(_clearCacheCmd, en ? "Flush DNS cache or Fake-IP mapping pool" : "刷新 DNS 缓存或清空 Fake-IP 映射池");
    }
    protected override bool RenderEmptyPollError(bool en, string errorMessage, string retryLabel, Action onRetry) {
        _stoppedRenderKey = "";
        (_boundCount, _rowsRepeater.ItemsSource, _rowsRepeater.MinHeight, _rowsRepeater.Visibility) = (0, null, 0, Collapsed);
        _emptyHost.Child = MakeEmptyActionPanel(
            en ? "Unable to load live DNS records" : "无法读取实时 DNS 记录",
            errorMessage, retryLabel, onRetry);
        SetVis(_emptyHost, true);
        return true;
    }
    protected override void ApplyStoppedState(bool en) {
        ClearPollingError(clearLastSuccess: true);
        var stoppedKey = $"{en}|{ThemeKey}";
        if (Eq(_stoppedRenderKey, stoppedKey)) return;
        _stoppedRenderKey = stoppedKey;
        for (var i = 0; i < 4; i++) SetText(KpiValues[i], "0");
        _clearCacheCmd.IsEnabled = _clearListCmd.IsEnabled = false;
        ResetViewState();
        ShowEmpty(en ? "Core is not running. Start it to inspect live DNS queries and flush caches."
                     : "内核尚未运行，启动后可查看实时 DNS 解析记录并手动刷新 DNS / Fake-IP 缓存。");
    }
    private void ApplySnapshotToUi(DnsRecordsSnapshot snap, bool en) {
        _stoppedRenderKey = "";
        (_clearCacheCmd.IsEnabled, _clearListCmd.IsEnabled) = (true, snap.Supported);
        if (!snap.Supported) {
            (_hasSig, _lastSnap, ResetCmd.Visibility, _filtered) = (false, snap, Collapsed, []);
            for (var i = 0; i < 4; i++) SetText(KpiValues[i], "—");
            ShowEmpty(en ? "Live DNS history requires a newer core version." : "当前内核版本暂不支持导出实时 DNS 记录，请更新内核。");
            return;
        }
        var q = SearchBox.Text.Trim();
        var hash = HashCode.Combine(HashCode.Combine(en, ThemeKey, q, _srcFilter, _typeFilter, snap.Records.Count),
            snap.Records.Count > 0 ? snap.Records[0].Id : 0L, snap.CacheCount, snap.FakeIpCount,
            snap.TotalQueries, snap.CacheHits, snap.FakeIpEnabled, snap.FakeIpHits);
        if (_hasSig && hash == _lastSigHash) return;
        (_hasSig, _lastSigHash, _lastSnap) = (true, hash, snap);
        var hasFilter = q.Length > 0 || _srcFilter.Length > 0 || _typeFilter.Length > 0;
        if (!hasFilter) _filtered = snap.Records;
        else {
            _filterScratch.Clear();
            foreach (var r in snap.Records) if (DnsRecordItem.MatchesFilter(r, q, _srcFilter, _typeFilter)) _filterScratch.Add(r);
            _filtered = _filterScratch;
        }
        SetVis(ResetCmd, hasFilter); SetText(KpiValues[0], $"{_filtered.Count} / {snap.Records.Count}");
        SetText(KpiValues[1], snap.CacheCount.ToString());
        SetText(KpiValues[2], snap.FakeIpEnabled ? snap.FakeIpCount.ToString() : (en ? "Off" : "未启用"));
        var realQ = Max(0, snap.TotalQueries - snap.FakeIpHits);
        SetText(KpiValues[3], realQ > 0 ? $"{snap.TotalQueries} · {(int)Round(snap.CacheHits * 100.0 / realQ)}%" : snap.TotalQueries.ToString());
        var emptyMsg = snap.Records.Count == 0 ? (en ? "No DNS queries recorded yet." : "暂无 DNS 解析记录，访问网页后将自动显示。")
                                               : (en ? "No DNS records match the current filter." : "未找到匹配当前筛选条件的 DNS 记录。");
        SyncRepeaterWithEmpty(_rowsRepeater, _emptyHost, _filtered.Count, ref _boundCount,
            Min(_filtered.Count * 52.0, Max(160.0, LastViewportHeight - 170.0)), emptyMsg,
            (el, idx) => { if (el is DnsRowControl row && idx < _filtered.Count) row.Bind(_filtered[idx], en); });
    }
    protected override async Task FetchAndApplyLiveAsync(int seq, bool en) {
        var snap = await Ctrl.Api.GetDnsRecordsAsync();
        Ctrl.LastDnsSnapshot = snap;
        if (seq != RefreshSeq || !IsPageActive) return;
        AdjustPollInterval(2.5); ApplySnapshotToUi(snap, en);
    }

    private sealed partial class DnsRowControl : Grid {
        private readonly BadgeSlot _srcBadge = new(), _typeBadge = new();
        private readonly HyperlinkButton _domainBtn = new() { Padding = new(0), FontSize = 13, FontWeight = FontWeights.SemiBold };
        private readonly TextBlock _domainText = new() {
            FontSize = 13, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis
        },
            _meta = Txt(size: 11.5, subtle: true, ellipsis: true),
            _answer = Align(Txt(size: 12, mono: true, ellipsis: true), HAlign.Right),
            _latency = Align(Txt(size: 11, subtle: true, mono: true), HAlign.Right);
        private readonly Button _copyBtn = MakeIconButton("\uE8C8", out _, 11, 28);
        private DnsRecordItem? _item;
        private (long Id, bool En, int Theme) _boundKey = (-1, false, -1);
        private static string FmtAns(IReadOnlyList<string> a, bool en) => a.Count > 0 ? string.Join(", ", a) : (en ? "(empty)" : "无记录");

        public DnsRowControl(Action<string> onFilterDomain, Action<string> onCopy) {
            StyleCardPanel(this, new(10, 6, 10, 6), 6);
            _domainBtn.Content = _domainText;
            _domainBtn.Click += (_, _) => { if (_item is { Domain.Length: > 0 } it) onFilterDomain(it.Domain); };
            _copyBtn.Click += (_, _) => { if (_item is { } it) onCopy($"{it.Domain} ({it.Qtype}) -> {FmtAns(it.Answers, _boundKey.En)}"); };
            InitCols(this, "1.3*,1*,Auto", 12,
                VStack(2, HTrimRow("Auto,*", 6, HStack(6, _srcBadge, _typeBadge), _domainBtn), _meta),
                Align(VCenter(2, _answer, _latency), HAlign.Right), _copyBtn);
        }
        public void Bind(DnsRecordItem item, bool en) {
            var key = (item.Id, en, ThemeKey);
            if (_boundKey == key && ReferenceEquals(_item, item)) return;
            (_item, _boundKey) = (item, key);
            var (lbl, tone) = item.Source.Trim().ToLowerInvariant() switch {
                "fake-ip" or "fakeip" => ("FAKE-IP", "teal"),
                "suppressed" => (en ? "SKIP" : "已拦截", "neutral"),
                "cache" => ("CACHE", "pass"),
                "hosts" => ("HOSTS", "indigo"),
                "direct" => ("DIRECT", "pass"),
                "proxy-server" or "proxy-policy" => ("NODE", "accent"),
                "policy" => ("POLICY", "accent"),
                "fallback" => ("FALLBACK", "warn"),
                "system" => ("SYSTEM", "neutral"),
                "error" => ("ERROR", "fail"),
                _ => ("DNS", "accent")
            };
            _srcBadge.Set(lbl, tone);
            var qt = string.IsNullOrWhiteSpace(item.Qtype) ? "A" : item.Qtype.ToUpperInvariant();
            _typeBadge.Set(qt, qt switch { "AAAA" => "teal", "HTTPS" or "SVCB" => "warn", "HOST" => "neutral", _ => "indigo" });
            SetText(_domainText, item.Domain);
            var t = DateTimeOffset.TryParse(item.Time, out var dto) ? dto.ToLocalTime().ToString("HH:mm:ss") : item.Time;
            SetText(_meta, string.IsNullOrEmpty(item.Upstream) ? t : $"{t} · {item.Upstream}"); SetText(_answer, FmtAns(item.Answers, en));
            var lat = item.LatencyMs <= 0 ? "< 1 ms" : $"{item.LatencyMs} ms";
            SetText(_latency, item.Cached ? (en ? $"{lat} · Cached" : $"{lat} · 缓存") : lat);
            SetA11y(_copyBtn, en ? $"Copy {item.Domain}" : $"复制 {item.Domain} 解析记录");
        }
        public void Clear() { _item = null; _boundKey = (-1, false, -1); }
    }
}
