using Dart.App.Helpers;
using Dart.Core.Models;
using Dart.Core.Runtime;
using Dart.Core.Storage;
using Dart.Core.SystemIntegration;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using static Dart.App.Helpers.UiKit;
using HAlign = Microsoft.UI.Xaml.HorizontalAlignment;

namespace Dart.App.Dialogs;

public static partial class AppDialogs {
    private static Grid BuildRunningProcessPicker(
        DartController ctrl, bool en, Action<string> onPick, out Action<bool> loadProcs, out Func<bool> hasItems) {
        string T(string e, string z) => en ? e : z;
        var procCombo = new ComboBox {
            HorizontalAlignment = HAlign.Stretch,
            PlaceholderText = T("Select running app...", "选择正在运行的程序...")
        };
        AutomationProperties.SetName(procCombo, T("Running application", "正在运行的应用程序"));
        var procReloadBtn = new Button { Content = FluentIcon("\uE72C", 13), Margin = new(8, 0, 8, 0) };
        SetA11y(procReloadBtn, T("Refresh running processes", "刷新运行中程序列表"));
        var procSeq = 0;
        async Task LoadAsync(bool force) {
            var seq = ++procSeq; procReloadBtn.IsEnabled = false;
            try {
                var apps = await Task.Run(() => ctrl.Processes.ListRunningApps(force)); if (seq != procSeq) return;
                procCombo.Items.Clear();
                foreach (var a in apps)
                    procCombo.Items.Add(new ComboBoxItem { Content = $"{a.Name} · {a.Executable}", Tag = a.Executable });
                if (procCombo.Items.Count > 0) procCombo.SelectedIndex = 0;
            } catch { } finally { if (seq == procSeq) procReloadBtn.IsEnabled = true; }
        }
        procReloadBtn.Click += (_, _) => _ = LoadAsync(true);
        loadProcs = force => _ = LoadAsync(force); hasItems = () => procCombo.Items.Count > 0;
        var row = Cols("1*,Auto,Auto", 0, procCombo, procReloadBtn,
            MakeBtn(T("Add", "添加"), () => { if (procCombo.SelectedItem is ComboBoxItem { Tag: string exe }) onPick(exe); }));
        row.Margin = new(0, 4, 0, 4); return row;
    }

    public static async Task<bool> ShowTunBypassDialogAsync(XamlRoot? xamlRoot, DartController ctrl) {
        using var g = Enter(xamlRoot, ctrl, out var root, out var en); if (!g.Ok) return false;
        string T(string e, string z) => en ? e : z;
        var cur = ctrl.Store.GetSettings();
        var cidrBox = MakeMonoBox(T("Bypass IP / CIDR Subnets (one per line)", "绕过网段 IP / CIDR（每行一条）"),
            string.Join('\n', cur.TunBypassCidrs), "10.20.0.0/16\n192.168.50.0/24\n203.0.113.8", h: 210, wrap: true);
        var procBox = MakeMonoBox(T("Bypass Process Names or Full Paths (one per line)", "绕过进程名或完整路径（每行一条）"),
            string.Join('\n', cur.TunBypassProcesses), "WeChat.exe\nsteam.exe\nC:\\Games\\Game.exe", h: 170, wrap: true);
        var domBox = MakeMonoBox(T("Bypass Domains / Fake-IP Exemptions (one per line)", "绕过域名 / Fake-IP 豁免（每行一条）"),
            string.Join('\n', cur.TunBypassDomains), "+.corp.local\nnas.example.com\n*.stun.*.*", h: 210, wrap: true);
        var procRow = BuildRunningProcessPicker(ctrl, en,
            exe => procBox.Text = AppendLine(procBox.Text, exe), out var loadProcs, out var hasProcs);
        StackPanel Pane(string e, string z, params UIElement[] els) => VStack(8, [Txt(T(e, z), 12, subtle: true, wrap: true), .. els]);
        var cidrPane = Pane("Excludes subnets via Windows OS routes & direct rules (beats TUN even in Global mode; prefix >= /2).",
            "同时注入 Windows 系统路由与最高优先级直连规则（全局模式下也生效，掩码须 >= /2）。", cidrBox);
        var procPane = Pane("Traffic from listed executables or full paths bypasses proxy directly when TUN is enabled.",
            "开启 TUN 时，以下程序或路径发起的连接直接走直连，不经代理转发。", procRow, procBox);
        var domPane = Pane("Domains return real DNS IPs (exempt from Fake-IP) and route directly without proxy.",
            "跳过 Fake-IP 分配（返回真实 DNS 解析 IP）并直连绕过，适合内网、NAS 与联机服务。", domBox);
        var errBar = MakeErrorBar(); var body = new StackPanel { Spacing = 10 };
        AddTabbedFrame(body, [(T("Subnets (IP/CIDR)", "网段 IP/CIDR"), "\uE968"), (T("Processes", "绕过进程"), "\uE756"),
            (T("Domains / Fake-IP", "域名 / Fake-IP"), "\uE774")], cidrPane, (idx, nav) => {
                SetErrorBar(errBar, null); if (idx == 1 && !hasProcs()) loadProcs(false);
                nav(idx switch { 1 => procPane, 2 => domPane, _ => cidrPane }, idx, false);
            });
        body.Children.Add(errBar); var saved = false;
        var dlg = BuildDlg(root, T("Custom TUN Bypass", "自定义 TUN 绕过"), body, pri: T("Save", "保存"),
            sec: T("Clear All", "清空全部"), close: T("Cancel", "取消"), w: DlgW(root, 400, 500), maxW: 560);
        char[] entrySeps = ['\r', '\n', ',', ';'];
        async Task CommitAsync(List<string> cidrs, List<string> procs, List<string> doms) {
            var u = ctrl.Store.UpdateSettings(s => (s.TunBypassCidrs, s.TunBypassProcesses, s.TunBypassDomains) = (cidrs, procs, doms));
            saved = true; await ctrl.ApplySavedSettingsAsync(u.EnableTun);
            if (!IsApplyPending(ctrl)) {
                var tot = u.TunBypassCidrs.Count + u.TunBypassProcesses.Count + u.TunBypassDomains.Count;
                ctrl.RaiseToast(tot == 0 ? T("Cleared custom TUN bypass lists.", "已清空自定义 TUN 绕过列表。")
                    : T($"Saved {tot} TUN bypass item(s).", $"已保存 {tot} 项自定义 TUN 绕过规则。"), false);
            }
        }
        BindDeferredClick(dlg, true, async _ => {
            List<string> cidrs = [];
            foreach (var raw in SplitTrimmed(cidrBox.Text, entrySeps)) {
                if (!ModelNormalizers.TryNormalizeTunBypassCidr(raw, out var norm))
                    throw new ArgumentException(T($"Invalid IP or CIDR: '{raw}' (prefix must be >= /2).",
                        $"无效的 IP 或 CIDR 网段：「{raw}」（前缀掩码须 >= /2）。"));
                cidrs.Add(norm);
            }
            await CommitAsync(ModelNormalizers.NormalizeTunBypassCidrs(cidrs),
                ModelNormalizers.NormalizeTunBypassProcesses(SplitTrimmed(procBox.Text, entrySeps)),
                ModelNormalizers.NormalizeTunBypassDomains(SplitTrimmed(domBox.Text, entrySeps)));
        }, errBar: errBar);
        BindDeferredClick(dlg, false, _ => CommitAsync([], [], []), errBar: errBar);
        await ShowDialogSerializedAsync(dlg); return saved;
    }

    public static async Task ShowLanAddressesDialogAsync(XamlRoot? xamlRoot, DartController ctrl) {
        using var g = Enter(xamlRoot, ctrl, out var root, out var en); if (!g.Ok) return;
        string T(string e, string z) => en ? e : z;
        var s = ctrl.Store.GetSettings();
        var port = s.MixedPort;
        var bind = AppConstants.NormalizeBindAddress(s.BindAddress);

        var noticeBar = MakeInfoBar(s.AllowLan ? InfoBarSeverity.Warning : InfoBarSeverity.Informational, open: true, closable: false);
        noticeBar.Title = s.AllowLan
            ? T("LAN Sharing Active — Security & Firewall Notice", "局域网共享已开启 — 安全与防火墙提示")
            : T("Allow LAN is Disabled", "局域网共享未开启");
        noticeBar.Message = s.AllowLan
            ? T($"Listening on {bind}:{port}. Use on trusted networks only. If other devices cannot connect, allow inbound port {port} in Windows Defender Firewall.",
                $"当前监听 {bind}:{port}。仅限受信任的局域网使用；若其他设备无法连接，请在 Windows Defender 防火墙中放行入站端口 {port}。")
            : T($"Currently bound to 127.0.0.1:{port} only. Enable Allow LAN so other devices can connect to the endpoints below.",
                $"当前仅监听本机 127.0.0.1:{port}。开启「允许局域网连接」后，局域网设备即可通过以下地址连接。");

        var listHost = new StackPanel { Spacing = 6 };
        var countTxt = Txt("", 12, subtle: true);
        var filterMode = "all";
        List<LanAddressEntry> cached = [];

        void RenderList() {
            listHost.Children.Clear();
            var filtered = filterMode switch {
                "ipv4" => cached.Where(static x => !x.IsIPv6).ToList(),
                "ipv6" => cached.Where(static x => x.IsIPv6).ToList(),
                _ => cached
            };
            countTxt.Text = T($"{filtered.Count} endpoint(s) · Mixed Port {port}", $"共 {filtered.Count} 个可用地址 · 混合端口 {port}");
            if (filtered.Count == 0) {
                listHost.Children.Add(MakeSubPanel(Txt(
                    T("No active non-loopback LAN addresses found. Check your network connection and click Refresh.",
                      "未检测到可用的非回环局域网地址。请检查网络连接后点击刷新。"),
                    12, subtle: true, wrap: true)));
                return;
            }
            foreach (var entry in filtered) {
                var ep = LanAddressService.FormatEndpoint(entry.Address, port);
                var copyBtn = UiKit.MakeBtn(T("Copy", "复制"), fontSize: 12, padding: new(10, 0, 10, 0));
                SetA11y(copyBtn, T($"Copy {ep}", $"复制 {ep}"));
                copyBtn.Click += (_, _) => CopyTextWithToast(ep, ctrl, $"Copied {ep}", $"已复制 {ep}");
                var row = Cols("1*,Auto", 10,
                    VStack(2,
                        HStack(6, Txt(entry.InterfaceName, 12.5, semi: true, ellipsis: true),
                            MakeBadge(entry.IsIPv6 ? "IPv6" : "IPv4", entry.IsIPv6 ? "neutral" : "accent")),
                        Txt(ep, 12.5, mono: true, subtle: true)),
                    copyBtn);
                listHost.Children.Add(MakeSubPanel(row, new(10, 8, 10, 8)));
            }
        }

        var refreshBtn = new Button { Content = FluentIcon("\uE72C", 13) };
        SetA11y(refreshBtn, T("Refresh network interfaces", "刷新本机网卡地址"));
        var loadSeq = 0;
        async Task ReloadAsync() {
            var seq = ++loadSeq;
            refreshBtn.IsEnabled = false;
            try {
                var found = await Task.Run(LanAddressService.GetLocalLanAddresses);
                if (seq != loadSeq) return;
                cached = found;
                RenderList();
            } finally {
                if (seq == loadSeq) refreshBtn.IsEnabled = true;
            }
        }
        refreshBtn.Click += (_, _) => _ = ReloadAsync();

        var filterCombo = MakeTagCombo(null, [
            ("all", T("All (IPv4 + IPv6)", "全部 (IPv4 + IPv6)")),
            ("ipv4", "IPv4"),
            ("ipv6", "IPv6")
        ], "all");
        filterCombo.Width = 170;
        AutomationProperties.SetName(filterCombo, T("IP protocol filter", "IP 协议筛选"));
        filterCombo.SelectionChanged += (_, _) => {
            filterMode = SelectedComboTag(filterCombo, "all");
            RenderList();
        };

        var toolbar = Cols("1*,Auto,Auto", 8, countTxt, filterCombo, refreshBtn);
        var body = VStack(10, noticeBar, toolbar, MakeDialogScroll(listHost, maxH: 340));
        var dlg = BuildDlg(root, T("LAN Proxy Addresses", "局域网代理地址"), body,
            close: T("Close", "关闭"), w: DlgW(root, 440, 540), maxW: 580);
        _ = ReloadAsync();
        await ShowDialogSerializedAsync(dlg);
    }

    public static async Task ShowLocalRuleDialogAsync(XamlRoot? xamlRoot, DartController ctrl, LocalRuleRecord? existing = null) {
        using var g = Enter(xamlRoot, ctrl, out var root, out var en); if (!g.Ok) return;
        var initial = existing != null ? ctrl.Store.ListLocalRules().FirstOrDefault(x => Eq(x.Id, existing.Id)) : null;
        if (existing != null && initial == null) return;
        string T(string e, string z) => en ? e : z;
        var nameBox = MakeBox(T("Rule Name", "规则名称"), initial?.Name, T("e.g. Direct Games / Proxy Apps", "例如：游戏直连 / 指定应用代理"));
        var modeRadios = new RadioButtons {
            Header = T("Editor Mode", "编辑模式"), MaxColumns = 2,
            SelectedIndex = initial?.Mode == "text" ? 1 : 0,
            Items = { new RadioButton { Content = T("Structured Rule", "结构化向导"), Tag = "structured" },
                      new RadioButton { Content = T("Raw Rule Text", "原生规则文本"), Tag = "text" } }
        };
        var typeCombo = MakeTagCombo(T("Match Type", "匹配类型"), [
            ("domain_suffix", "DOMAIN-SUFFIX"), ("domain", "DOMAIN"), ("domain_keyword", "DOMAIN-KEYWORD"),
            ("ip_cidr", "IP-CIDR"), ("ip_asn", "IP-ASN"), ("process_name", "PROCESS-NAME")
        ], initial?.MatchType ?? "domain_suffix");
        var targetCombo = CreateRuleTargetCombo(en, initial?.Target ?? "proxy", paren: true);
        var valuesBox = MakeMonoBox(T("Entries (one per line)", "匹配内容（每行一条）"),
            initial != null ? string.Join('\n', initial.Values) : null, h: 160, wrap: true);
        var procRow = BuildRunningProcessPicker(ctrl, en, exe => valuesBox.Text = AppendLine(valuesBox.Text, exe),
            out var loadProcs, out var hasProcs);
        var structuredPanel = VStack(12, typeCombo, targetCombo, procRow, valuesBox);
        var textRulesBox = MakeMonoBox(T("Rule Lines (e.g. DOMAIN-SUFFIX,openai.com,PROXY)",
            "分流规则行（如 DOMAIN-SUFFIX,openai.com,PROXY）"), initial != null ? string.Join('\n', initial.Rules) : null, h: 232);
        void SyncPane() {
            bool isText = (modeRadios.SelectedItem as RadioButton)?.Tag as string == "text",
                isProc = !isText && SelectedComboTag(typeCombo) == "process_name";
            SetVisAll((structuredPanel, !isText), (textRulesBox, isText), (procRow, isProc));
            if (isProc && !hasProcs()) loadProcs(false);
        }
        modeRadios.SelectionChanged += (_, _) => SyncPane();
        typeCombo.SelectionChanged += (_, _) => SyncPane(); SyncPane();
        var errBar = MakeErrorBar();
        var body = VStack(12, nameBox, modeRadios, structuredPanel, textRulesBox, errBar); body.MinWidth = 460;
        var dlg = BuildDlg(root, initial == null ? T("Add Local Rule", "添加本地规则") : T("Edit Local Rule", "编辑本地规则"),
            MakeDialogScroll(body, maxH: 520), pri: T("Save", "保存"), close: T("Close", "关闭"));
        BindDeferredClick(dlg, true, async _ => {
            var vals = SplitTrimmed(valuesBox.Text, ['\r', '\n', ',']);
            var enabled = initial == null || (ctrl.Store.ListLocalRules().FirstOrDefault(x => Eq(x.Id, initial.Id))?.Enabled ?? initial.Enabled);
            await ctrl.SaveLocalRuleAsync(new() {
                Id = initial?.Id ?? Guid.NewGuid().ToString(), Name = nameBox.Text,
                Mode = (modeRadios.SelectedItem as RadioButton)?.Tag as string ?? "structured",
                MatchType = SelectedComboTag(typeCombo, "domain_suffix"), Target = SelectedComboTag(targetCombo, "proxy"),
                Values = [.. vals], Rules = [.. textRulesBox.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)],
                Enabled = enabled
            });
        }, errBar: errBar);
        await ShowDialogSerializedAsync(dlg);
    }

    public static async Task ShowRemoteRuleDialogAsync(XamlRoot? xamlRoot, DartController ctrl, CustomRuleSetMetadata meta) {
        using var g = Enter(xamlRoot, ctrl, out var root, out var en);
        if (!g.Ok || ctrl.Store.GetCustomRuleSet(meta.Id) is not { } full) return;
        var crsId = full.Id;
        TextBox nameBox = MakeBox(L(en, "Name", "名称"), full.Name), urlBox = MakeBox("URL", full.Url);
        ComboBox targetCombo = CreateRuleTargetCombo(en, full.Target, false),
            autoCombo = MakeAutoUpdateCombo(en, L(en, "Auto-update", "自动更新间隔"), full.AutoUpdateMinutes, false);
        var enabledCheck = MakeCheck(L(en, "Enabled", "启用规则集"), full.Enabled); var errBar = MakeErrorBar();
        var dlg = BuildDlg(root, L(en, "Edit Remote Rule-Set", "编辑远程规则集"),
            VStack(12, nameBox, urlBox, targetCombo, autoCombo, enabledCheck, errBar),
            pri: L(en, "Save", "保存"), sec: L(en, "Refresh Now", "立即刷新"), close: L(en, "Close", "关闭"), minW: 420);
        async Task SaveEditsAsync() {
            var latest = ctrl.Store.GetCustomRuleSet(crsId)
                ?? throw new KeyNotFoundException(L(en, "Remote rule-set no longer exists.", "远程规则集已不存在。"));
            (latest.Name, latest.Url, latest.Target) = (nameBox.Text.Trim(), urlBox.Text.Trim(), SelectedComboTag(targetCombo, "proxy"));
            (latest.AutoUpdateMinutes, latest.Enabled) = (ParseIntTag(autoCombo), enabledCheck.IsChecked == true);
            await ctrl.SaveRemoteRuleSetAsync(latest);
        }
        BindDeferredClick(dlg, true, _ => SaveEditsAsync(), errBar: errBar);
        BindDeferredClick(dlg, false, async _ => {
            await SaveEditsAsync(); await ctrl.RefreshRemoteRuleSetAsync(crsId);
        }, errBar: errBar);
        await ShowDialogSerializedAsync(dlg);
    }

}
