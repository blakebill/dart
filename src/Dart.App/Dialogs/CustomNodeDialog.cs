using System.Globalization;
using Dart.Core.Converter;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Runtime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using static System.Math;
using static Dart.App.Helpers.UiKit;
using VAlign = Microsoft.UI.Xaml.VerticalAlignment;

namespace Dart.App.Dialogs;

public static partial class AppDialogs {
    private static (string Tag, string Label)[] BuildCustomNodeDialerOptions(
        DartController ctrl, CustomNodeRecord? existing, bool en, string? preserveTag) {
        string T(string e, string z) => en ? e : z;
        List<(string Tag, string Label)> opts = [
            ("", T("None — Connect Directly", "无（直连连接该节点）")),
            (AppConstants.SmartGroup, T($"Smart Routing ({AppConstants.SmartGroup})", $"智能选路（{AppConstants.SmartGroup}）")),
            (AppConstants.AutoGroup, T($"Auto Fastest ({AppConstants.AutoGroup})", $"自动测速（{AppConstants.AutoGroup}）")),
            (AppConstants.FallbackGroup, T($"Fallback ({AppConstants.FallbackGroup})", $"故障转移（{AppConstants.FallbackGroup}）"))];
        HashSet<string> seen = new(opts.Select(static o => o.Tag), StringComparer.Ordinal);
        void Add(string tag, string lbl) { if (seen.Add(tag)) opts.Add((tag, lbl)); }
        if (ctrl.Store.GetSubscriptionPolicyGroups(ctrl.Store.ActiveSubId) is { Count: > 0 } pgs)
            foreach (var pg in pgs) if (!string.IsNullOrWhiteSpace(pg.Name) && !PolicyGroupNormalizer.IsExcludedSourcePick(pg.Name))
                Add(pg.Name, T($"Group · {StripLeadingFlagRunes(pg.Name)}", $"策略组 · {StripLeadingFlagRunes(pg.Name)}"));
        foreach (var nd in ctrl.GetCachedDisplayNodes())
            if (!string.IsNullOrWhiteSpace(nd.Name) && !PolicyGroupNormalizer.IsInfoPseudoNodeName(nd.Name)
                && ProxyProtocolCatalog.IsNodeSupported(nd, out _) && (existing == null
                    || (!Eq(nd.CustomNodeId, existing.Id) && !Eq(nd.Name, existing.Node.Name))))
                Add(nd.Name, T($"Node · {StripLeadingFlagRunes(nd.Name)}", $"节点 · {StripLeadingFlagRunes(nd.Name)}"));
        if (TrimOrNull(preserveTag) is { } keep && ProxyProtocolCatalog.NormalizeDialerTargetToken(keep) is var nk)
            Add(nk, T($"Saved · {nk}", $"已保存 · {nk}"));
        return [.. opts];
    }

    public static async Task<bool> ShowCustomNodeDialogAsync(
        XamlRoot? xamlRoot, DartController ctrl, CustomNodeRecord? existing = null) {
        using var g = Enter(xamlRoot, ctrl, out var root, out var en); if (!g.Ok) return false;
        bool isEdit = existing != null, saved = false; string T(string e, string z) => en ? e : z;
        TextBox Box(string e, string z, string? ph = null, string? v = null) => MakeBox(T(e, z), v, ph);
        TextBox nameBox = Box("Node Name", "节点名称"),
            serverBox = Box("Server Address", "服务器地址（IP 或域名）", "1.2.3.4 / node.example.com"),
            portBox = Box("Port", "端口", "1080", "1080"), userBox = Box("Username (optional)", "用户名（可选）"),
            passBox = Box("Password", "密码"), uuidBox = MakeBox("UUID", ph: "xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx"),
            obfsPassBox = Box("Salamander Obfs Password (optional)", "Salamander 混淆密码（可选）"),
            haloPathBox = Box("Disguise Path (optional)", "伪装路径 Path（可选）",
                T("Blank = key-derived polymorphic (Recommended)", "留空按密钥派生多态路径（推荐）")),
            haloHostBox = Box("H2 Host (optional, with path)", "H2 Host（可选，配路径生效）", "cdn.example.com"),
            portHopBox = Box("QUIC Port Hop (s, 0 = off)", "QUIC 端口跳跃（秒，0 关闭）", "45"),
            pathBox = Box("WS Path / gRPC ServiceName", "WS 路径 / gRPC 服务名", "/ws"),
            flowBox = Box("Flow (optional)", "流控 Flow（可选）", "xtls-rprx-vision"),
            realityPkBox = MakeBox("REALITY Public Key (optional)"), realitySidBox = MakeBox("REALITY Short ID (optional)"),
            sniBox = Box("SNI / ServerName (optional)", "SNI 伪装域名（可选）"),
            alpnBox = Box("ALPN (optional, comma-sep)", "ALPN（可选，逗号分隔）");
        var genKeyBtn = MakeBtn(T("Generate Key", "随机生成密钥"), () => passBox.Text = CoreConfigBuilder.GenerateHaloKey());
        (genKeyBtn.Margin, genKeyBtn.VerticalAlignment) = (new(8, 0, 0, 0), VAlign.Bottom);
        var passRow = Cols("1*,Auto", 0, passBox, genKeyBtn);
        ComboBox protoCombo = MakeTagCombo(T("Protocol", "代理协议"), ProtoOptions, "socks5"),
            dialerCombo = MakeTagCombo(T("Transit / Dialer Proxy (Chained, optional)", "前置代理 / 链式跳板（可选，用于落地机 / 住宅 IP）"),
                BuildCustomNodeDialerOptions(ctrl, existing, en, existing?.Node.DialerProxy), ""),
            cipherCombo = MakeTagCombo(T("Encryption Cipher", "加密方式"), SsCipherOptions, "aes-256-gcm", editable: true),
            haloFlowCombo = MakeTagCombo(T("Flow Policy (flow)", "流策略 (flow)"), [
                ("auto", T("Auto (Default)", "自动默认 (auto)")),
                ("halo-splice", T("SPLICE — TCP Splice Fallback (halo-splice)", "SPLICE · TCP 裸拼接兜底 (halo-splice)")),
                ("halo-cdn", T("CDN — Over CDN (halo-cdn)", "CDN · 过 CDN 模式 (halo-cdn)"))], "auto"),
            haloNetCombo = MakeTagCombo(T("Transport Mode (network)", "传输模式 (network)"), [
                ("auto", T("AUTO — Dual-Stack (QUIC + Fallback)", "AUTO · 自动双栈 (auto)")),
                ("quic", T("QUIC — QUIC / H3 Only (quic)", "QUIC · 纯 QUIC (quic)")),
                ("h2", T("H2 — HTTP/2 (h2)", "H2 · HTTP/2 (h2)")),
                ("tcp", T("TCP — TLS 1.3 Splice (tcp)", "TCP · 纯 TCP 裸拼接 (tcp)"))], "auto"),
            haloUdpModeCombo = MakeTagCombo(T("UDP Relay Mode (udp-relay-mode)", "UDP 转发模式 (udp-relay-mode)"), [
                ("auto", T("Auto (Follow Transport)", "自动默认 (auto · 跟随传输模式)")),
                ("stream", T("UDP-STREAM — Stream over H2/TCP (stream)", "UDP-STREAM · 可靠流 (stream)")),
                ("quic", T("UDP-QUIC — Raw QUIC Datagram (quic)", "UDP-QUIC · 原生数据报 (quic)"))], "auto"),
            netCombo = MakeTagCombo(T("Transport", "传输协议"), NetOptions, "tcp"),
            packetEncCombo = MakeTagCombo(T("UDP Packet Encoding", "UDP 包编码（可选）"),
                [("default", T("Default", "默认")), ("xudp", "XUDP (xudp)"), ("none", T("None (none)", "不编码 (none)"))], "default"),
            fpCombo = MakeTagCombo(T("uTLS Fingerprint (optional)", "uTLS 客户端指纹（可选）"),
                [("default", T("Default / Auto (Chrome on Reality)", "默认 / 自动（Reality 默认 Chrome）")), .. FpTail], "default");
        ToggleSwitch tlsSwitch = MakeLabeledSwitch(T("Enable TLS / HTTPS", "启用 TLS / HTTPS"), false, en),
            skipCertSwitch = MakeLabeledSwitch(T("Skip Cert Verify", "跳过证书验证"), false, en, "Yes", "No", "跳过", "严格"),
            udpSwitch = MakeLabeledSwitch(T("UDP Relay", "允许 UDP 转发"), true, en);
        Grid sniAlpnGrid = Cols("1.5*,1*", 8, sniBox, alpnBox), haloModeGrid = Cols("1*,1*", 8, haloNetCombo, haloFlowCombo),
            haloH2Grid = Cols("1.35*,1*", 8, haloPathBox, haloHostBox), quicObfsGrid = Cols("1*,1.15*", 8, portHopBox, obfsPassBox),
            transportGrid = Cols("1*,1.4*", 8, netCombo, pathBox), vlessFlowGrid = Cols("1.35*,1*", 8, flowBox, packetEncCombo),
            realityGrid = Cols("1.6*,1*", 8, realityPkBox, realitySidBox);
        string savedHaloNet = "auto", savedHaloFlow = "auto", savedHaloUdp = "auto";
        bool syncingHalo = false, wasHaloCdn = false, wasNetLockedFlow = false, wasStreamLockedUdp = false, populating = false;
        void SetHaloCombo(ComboBox cb, string tag, bool enabled) {
            var prev = syncingHalo; syncingHalo = true;
            try { cb.IsEnabled = enabled; SelectComboTag(cb, tag); } finally { syncingHalo = prev; }
        }
        void SetHaloSpliceAllowed(bool ok) {
            foreach (var it in haloFlowCombo.Items.OfType<ComboBoxItem>())
                if (Eq(it.Tag as string, "halo-splice")) it.IsEnabled = ok;
        }
        void SyncHaloHostEnabled() => haloHostBox.IsEnabled = haloPathBox.Text.Trim() is { Length: > 0 } hp && hp != "/";
        void UpdateVis() {
            if (populating) return;
            string p = SelectedComboTag(protoCombo, "socks5"), net = SelectedComboTag(netCombo, "tcp");
            bool isSH = p is "socks5" or "http", isVless = p == "vless", isHalo = p == "halo",
                hasTr = p is "vless" or "vmess" or "trojan", hasOptTls = p is "http" or "vless" or "vmess",
                showTls = p is "trojan" or "halo" or "hysteria2" or "anytls" or "tuic"
                    || (hasOptTls && tlsSwitch.IsOn) || (isVless && !string.IsNullOrWhiteSpace(realityPkBox.Text));
            string curFlow = "auto", curNet = "auto";
            if (isHalo) {
                (curFlow, curNet) = (SelectedComboTag(haloFlowCombo, "auto"), SelectedComboTag(haloNetCombo, "auto"));
                if (curFlow == "halo-cdn") {
                    if (!wasHaloCdn) { if (haloNetCombo.IsEnabled) savedHaloNet = curNet; wasHaloCdn = true; }
                    SetHaloSpliceAllowed(true); (wasNetLockedFlow, haloFlowCombo.IsEnabled) = (false, true);
                    SetHaloCombo(haloNetCombo, "h2", false); curNet = "h2";
                } else {
                    if (wasHaloCdn) { (wasHaloCdn, curNet) = (false, savedHaloNet); SetHaloCombo(haloNetCombo, curNet, true); } else haloNetCombo.IsEnabled = true;
                    if (curNet is "quic" or "tcp") {
                        if (!wasNetLockedFlow) { if (haloFlowCombo.IsEnabled) savedHaloFlow = curFlow; wasNetLockedFlow = true; }
                        SetHaloSpliceAllowed(true);
                        SetHaloCombo(haloFlowCombo, "auto", false); curFlow = "auto";
                    } else if (curNet == "h2") {
                        wasNetLockedFlow = false; SetHaloSpliceAllowed(false);
                        if (curFlow == "halo-splice") curFlow = "auto";
                        SetHaloCombo(haloFlowCombo, curFlow, true);
                    } else {
                        SetHaloSpliceAllowed(true);
                        if (wasNetLockedFlow) {
                            (wasNetLockedFlow, curFlow) = (false, savedHaloFlow); SetHaloCombo(haloFlowCombo, curFlow, true);
                        } else haloFlowCombo.IsEnabled = true;
                    }
                }
                var lockUdp = curFlow == "halo-cdn" || curNet is "h2" or "tcp";
                if (lockUdp) {
                    if (!wasStreamLockedUdp) {
                        if (haloUdpModeCombo.IsEnabled) savedHaloUdp = SelectedComboTag(haloUdpModeCombo, "auto");
                        wasStreamLockedUdp = true;
                    }
                    SetHaloCombo(haloUdpModeCombo, "auto", false);
                } else if (wasStreamLockedUdp) {
                    wasStreamLockedUdp = false; SetHaloCombo(haloUdpModeCombo, savedHaloUdp, udpSwitch.IsOn);
                } else haloUdpModeCombo.IsEnabled = udpSwitch.IsOn;
            }
            bool haloQuic = isHalo && curFlow != "halo-cdn" && (curNet is not ("h2" or "tcp")
                    || (udpSwitch.IsOn && SelectedComboTag(haloUdpModeCombo, "auto") == "quic")),
                showQuicObfs = p == "hysteria2" || haloQuic, showAlpn = showTls && p != "http";
            (portBox.PlaceholderText, sniBox.PlaceholderText, alpnBox.PlaceholderText) = (isSH ? "1080" : "443",
                isHalo ? T("Blank = use server address", "留空默认取服务器地址") : "example.com",
                p is "halo" or "hysteria2" or "tuic" ? "h3" : "h2, http/1.1");
            passBox.Header = isSH ? T("Password (optional)", "密码（可选）") : T("Password", "密码");
            pathBox.Header = net == "grpc" ? T("gRPC Service Name", "gRPC 服务名")
                : net == "h2" ? T("HTTP/2 Path", "HTTP/2 路径") : T("WebSocket Path", "WebSocket 路径");
            Grid.SetColumnSpan(sniBox, showAlpn ? 1 : 2); Grid.SetColumnSpan(netCombo, net == "tcp" ? 2 : 1);
            Grid.SetColumn(obfsPassBox, haloQuic ? 1 : 0); Grid.SetColumnSpan(obfsPassBox, haloQuic ? 1 : 2);
            SyncHaloHostEnabled();
            SetVisAll((userBox, isSH), (passRow, p is not ("vless" or "vmess")), (genKeyBtn, isHalo),
                (uuidBox, p is "vless" or "vmess" or "tuic"), (cipherCombo, p == "ss"),
                (sniAlpnGrid, showTls), (sniBox, showTls), (alpnBox, showAlpn), (haloModeGrid, isHalo),
                (haloUdpModeCombo, isHalo), (haloH2Grid, isHalo), (quicObfsGrid, showQuicObfs), (portHopBox, haloQuic),
                (obfsPassBox, showQuicObfs), (transportGrid, hasTr), (pathBox, hasTr && net != "tcp"),
                (vlessFlowGrid, isVless), (realityGrid, isVless), (tlsSwitch, hasOptTls),
                (fpCombo, showTls && p is "vless" or "vmess" or "trojan" or "anytls"), (skipCertSwitch, showTls),
                (udpSwitch, p != "http"));
        }
        void PopulateFromNode(ProxyNode n, bool useName) {
            populating = true;
            try {
                if (useName && !string.IsNullOrWhiteSpace(n.Name)) nameBox.Text = n.Name;
                var np = ProxyProtocolCatalog.NormalizeProxyType(n); SelectComboTag(protoCombo, np);
                (serverBox.Text, portBox.Text, userBox.Text, passBox.Text, uuidBox.Text) =
                    (n.Server ?? "", n.Port > 0 ? n.Port.ToString() : "", n.Username ?? "", n.Password ?? "", n.Uuid ?? "");
                if (!string.IsNullOrWhiteSpace(n.Cipher)) SelectComboTag(cipherCombo, n.Cipher);
                var net = string.IsNullOrWhiteSpace(n.Network) ? "tcp" : n.Network.Trim().ToLowerInvariant();
                SelectComboTag(netCombo, net is "ws" or "grpc" or "h2" ? net : "tcp");
                var hf = ProxyProtocolCatalog.NormalizeHaloFlow(n.Flow); var hn = ProxyProtocolCatalog.NormalizeHaloNetwork(n.Network, hf);
                var hu = np == "halo" ? ProxyProtocolCatalog.ExtractHaloUdpRelayMode(n) : "auto";
                var isCdn = np == "halo" && hf == "halo-cdn";
                var netLocksFlow = np == "halo" && !isCdn && hn is "quic" or "tcp";
                var effFlow = netLocksFlow || (hn == "h2" && hf == "halo-splice") ? "auto" : hf;
                var locksUdp = np == "halo" && (isCdn || hn is "h2" or "tcp");
                (savedHaloNet, savedHaloFlow, savedHaloUdp) =
                    (isCdn ? "auto" : hn, effFlow == "halo-cdn" ? "auto" : effFlow, locksUdp ? "auto" : hu);
                (wasHaloCdn, wasNetLockedFlow, wasStreamLockedUdp) = (isCdn, netLocksFlow, locksUdp);
                SetHaloSpliceAllowed(hn != "h2" || isCdn); SetHaloCombo(haloNetCombo, hn, !isCdn);
                SetHaloCombo(haloFlowCombo, effFlow, !netLocksFlow);
                SetHaloCombo(haloUdpModeCombo, locksUdp ? "auto" : hu, !locksUdp && (n.Udp ?? true));
                var hp = np == "halo" && n.H2Opts?.Path?.Trim() is { Length: > 0 } p0 && p0 != "/" ? p0 : "";
                (haloPathBox.Text, haloHostBox.Text, portHopBox.Text) = (hp,
                    hp.Length > 0 && n.H2Opts?.Host is { Count: > 0 } hh ? string.Join(", ", hh) : "",
                    np == "halo" && n.PortHopInterval is >= 0 and var phi ? phi.ToString(CultureInfo.InvariantCulture) : "");
                (obfsPassBox.Text, flowBox.Text, pathBox.Text) = (n.ObfsPassword ?? "", np == "vless" ? n.Flow ?? "" : "",
                    net == "grpc" ? (n.GrpcOpts?.ServiceName ?? "") : net == "h2" ? (n.H2Opts?.Path ?? "") : (n.WsOpts?.Path ?? ""));
                (packetEncCombo.SelectedIndex, fpCombo.SelectedIndex) = (0, 0);
                SelectComboTag(packetEncCombo, ProxyProtocolCatalog.NormalizePacketEncodingValue(n.PacketEncoding) ?? "default");
                SelectComboTag(fpCombo, TrimOrNull(n.ClientFingerprint)?.ToLowerInvariant() ?? "default");
                (realityPkBox.Text, realitySidBox.Text, sniBox.Text, alpnBox.Text) = (n.Reality?.PublicKey ?? "",
                    n.Reality?.ShortId ?? "", n.Servername ?? "", n.Alpn is { Count: > 0 } al ? string.Join(", ", al) : "");
                (tlsSwitch.IsOn, skipCertSwitch.IsOn, udpSwitch.IsOn) = (n.Tls == true, n.SkipCertVerify == true, n.Udp ?? true);
                if (ProxyProtocolCatalog.ExtractDialerProxy(n) is { } dp) {
                    var normDp = ProxyProtocolCatalog.NormalizeDialerTargetToken(dp);
                    if (!dialerCombo.Items.OfType<ComboBoxItem>().Any(it => Eq(it.Tag as string, normDp)))
                        dialerCombo.Items.Add(new ComboBoxItem { Content = T($"Link · {normDp}", $"链接指定 · {normDp}"), Tag = normDp });
                    SelectComboTag(dialerCombo, normDp);
                } else SelectComboTag(dialerCombo, "");
            } finally { populating = false; }
            UpdateVis();
        }
        protoCombo.SelectionChanged += (_, _) => {
            if (!populating && !isEdit && portBox.Text.Trim() is "" or "1080" or "443")
                portBox.Text = SelectedComboTag(protoCombo, "socks5") is "socks5" or "http" ? "1080" : "443";
            UpdateVis();
        };
        netCombo.SelectionChanged += (_, _) => UpdateVis();
        void BindHaloSel(ComboBox cb, Action<string> save) => cb.SelectionChanged += (_, _) => {
            if (syncingHalo) return;
            if (cb.IsEnabled) save(SelectedComboTag(cb, "auto")); UpdateVis();
        };
        BindHaloSel(haloFlowCombo, f => { if (f != "halo-cdn") savedHaloFlow = f; });
        BindHaloSel(haloNetCombo, n => savedHaloNet = n);
        BindHaloSel(haloUdpModeCombo, u => savedHaloUdp = u);
        haloPathBox.TextChanged += (_, _) => SyncHaloHostEnabled();
        tlsSwitch.Toggled += (_, _) => UpdateVis(); udpSwitch.Toggled += (_, _) => UpdateVis();
        realityPkBox.TextChanged += (_, _) => UpdateVis();
        var errBar = MakeErrorBar();
        var formStack = VStack(10, isEdit ? null : MakeClipBtn(T("Fill from Clipboard", "从剪贴板识别填入"), async () => {
            if (await ReadClipboardTextAsync() is not { Length: > 0 } clip) return;
            if (ShareLinkParser.ParseCustomNodeBatchInput(clip, "socks5") is { Count: > 0 } parsed) {
                SetErrorBar(errBar, null);
                PopulateFromNode(parsed[0], clip.Contains('#') || clip.Contains("name:", StringComparison.OrdinalIgnoreCase));
            } else SetErrorBar(errBar, T("Clipboard does not contain a recognized proxy link or host:port.",
                "剪贴板中未识别到有效的节点链接或代理地址。"));
        }), Cols("1.45*,1*", 8, nameBox, protoCombo), Cols("3*,1.15*", 8, serverBox, portBox), cipherCombo, uuidBox, userBox,
            passRow, sniAlpnGrid, haloModeGrid, haloUdpModeCombo, haloH2Grid, quicObfsGrid, transportGrid, vlessFlowGrid,
            realityGrid, dialerCombo, HStack(16, tlsSwitch, skipCertSwitch, udpSwitch), fpCombo);
        formStack.Padding = new(0, 0, 10, 0); var formScroll = MakeDialogScroll(formStack);
        if (existing?.Node is { } existingNode) PopulateFromNode(existingNode, true); else UpdateVis();
        ComboBox? batchProtoCombo = null, batchDialerCombo = null;
        TextBox? batchBox = null; Grid? batchPane = null;
        var isBatchMode = false; var body = new StackPanel { Spacing = 10 };
        var dlg = BuildDlg(root, isEdit ? T("Edit Local Node", "编辑本地节点") : T("Add Local Node", "添加本地节点"), body,
            pri: isEdit ? T("Save", "保存") : T("Add", "添加"), close: T("Cancel", "取消"), w: DlgW(root, 380, 500), maxW: 560);
        void SyncFormHeights(double rootH) {
            var maxH = formScroll.MaxHeight = Clamp(rootH - (isEdit ? 216.0 : 272.0), 220.0, 560.0);
            if (batchPane != null) batchPane.Height = Clamp(maxH, 260.0, 440.0);
        }
        using var heightSync = BindRootHeightSync(dlg, root, SyncFormHeights);
        Grid EnsureBatchPane() {
            if (batchPane != null) return batchPane;
            batchProtoCombo = MakeTagCombo(T("Default protocol for bare host:port lines", "纯 host:port 格式默认协议"),
                [("socks5", "SOCKS5"), ("http", "HTTP")], "socks5");
            batchDialerCombo = MakeTagCombo(T("Transit Proxy for Imported Nodes (optional)", "统一挂载前置代理（可选）"),
                BuildCustomNodeDialerOptions(ctrl, existing, en, null), "");
            batchBox = MakeMonoBox(T("Share Links, Proxy Strings, or YAML proxies:", "分享链接、代理串或 YAML 节点列表（支持省略 proxies:）"),
                null, "halo://...\nvless://...\nss://...\n- name: HALO\n  type: halo\n  server: 1.2.3.4\n  port: 443", autoScroll: true);
            var pasteBtn = MakeClipBtn(T("Paste from Clipboard", "粘贴剪贴板"), async () => { if (await ReadClipboardTextAsync() is { Length: > 0 } clip) batchBox.Text = AppendLine(batchBox.Text, clip.Trim()); });
            batchPane = new Grid {
                RowSpacing = 10, Children = { Cols("1*,1.15*", 8, batchProtoCombo, batchDialerCombo), pasteBtn, batchBox },
                RowDefinitions = { new() { Height = GridLength.Auto }, new() { Height = GridLength.Auto }, new() { Height = Star() } }
            };
            Grid.SetRow(pasteBtn, 1); Grid.SetRow(batchBox, 2);
            SyncFormHeights(root.Size.Height); return batchPane;
        }
        if (!isEdit) AddTabbedFrame(body, [(T("Manual Form", "手动填写"), "\uE70F"), (T("Link / Batch Import", "链接 / 批量导入"), "\uE71B")],
            formScroll, (idx, nav) => {
                isBatchMode = idx == 1; nav(isBatchMode ? EnsureBatchPane() : formScroll, idx, false);
                dlg.PrimaryButtonText = isBatchMode ? T("Import", "导入") : T("Add", "添加"); SetErrorBar(errBar, null);
            });
        else body.Children.Add(formScroll);
        body.Children.Add(errBar);
        BindDeferredClick(dlg, true, async _ => {
            if (isBatchMode) {
                var defProto = batchProtoCombo != null ? SelectedComboTag(batchProtoCombo, "socks5") : "socks5";
                var batchDialer = batchDialerCombo != null ? TrimOrNull(SelectedComboTag(batchDialerCombo, "")) : null;
                var batchRes = await ctrl.ImportCustomNodesWithDiagnosticsAsync(batchBox?.Text ?? "", defProto, batchDialer); saved = true;
                if (!IsApplyPending(ctrl)) {
                    if (batchRes.Diagnostics.HasDrops) {
                        var reasons = batchRes.Diagnostics.FormatReasonSummary(en);
                        ctrl.RaiseToast(T(
                            $"Imported {batchRes.Imported.Count} local node(s); skipped {batchRes.Diagnostics.SkippedCount} ({reasons}).",
                            $"已导入 {batchRes.Imported.Count} 个本地节点，跳过 {batchRes.Diagnostics.SkippedCount} 条（{reasons}）。"), false);
                    } else {
                        ctrl.RaiseToast(T($"Imported {batchRes.Imported.Count} local node(s).", $"已导入 {batchRes.Imported.Count} 个本地节点。"), false);
                    }
                }
                return;
            }
            string name = RequireTrimmed(nameBox, en, "Please enter a node name.", "请填写节点名称。"),
                p = SelectedComboTag(protoCombo, "socks5"),
                server = RequireTrimmed(serverBox, en, "Please enter a server address.", "请填写服务器地址。");
            if (!int.TryParse(portBox.Text.Trim(), out var port) || port is < 1 or > 65535)
                throw new ArgumentException(T("Port must be between 1 and 65535.", "端口必须在 1 到 65535 之间。"));
            bool isHalo = p == "halo", hasTr = p is "vless" or "vmess" or "trojan";
            string? hFlow = isHalo ? SelectedComboTag(haloFlowCombo, "auto") : null,
                hNet = isHalo ? (hFlow == "halo-cdn" ? "h2" : SelectedComboTag(haloNetCombo, "auto")) : null,
                hUdp = isHalo ? (hFlow == "halo-cdn" || hNet is "h2" or "tcp" ? "auto" : SelectedComboTag(haloUdpModeCombo, "auto")) : null;
            if (isHalo && (hNet is "quic" or "tcp" || (hNet == "h2" && hFlow == "halo-splice"))) hFlow = "auto";
            var haloQuic = isHalo && (hNet is not ("h2" or "tcp") || (udpSwitch.IsOn && hUdp == "quic"));
            int? portHop = null;
            if (haloQuic && TrimOrNull(portHopBox.Text) is { } phiRaw)
                portHop = int.TryParse(phiRaw, NumberStyles.None, CultureInfo.InvariantCulture, out var phiVal) && phiVal >= 0 ? phiVal
                    : throw new ArgumentException(T("Port hop interval must be a non-negative integer (0 to disable).",
                        "端口跳跃间隔必须为非负整数（填 0 关闭）。"));
            string? rpk = p == "vless" ? TrimOrNull(realityPkBox.Text) : null, rsid = p == "vless" ? TrimOrNull(realitySidBox.Text) : null,
                obfs = p == "hysteria2" || haloQuic ? TrimOrNull(obfsPassBox.Text) : null,
                hPath = isHalo && TrimOrNull(haloPathBox.Text) is { } rhp && rhp != "/" ? rhp : null;
            var reality = rpk != null || rsid != null ? new RealityOptions { PublicKey = rpk, ShortId = rsid } : null;
            bool? tls = p is "trojan" or "hysteria2" or "anytls" or "tuic" ? true
                : p is "http" or "vless" or "vmess" ? tlsSwitch.IsOn || reality != null : null;
            var hasTlsOpts = tls == true || isHalo;
            string? net = isHalo ? hNet : hasTr ? SelectedComboTag(netCombo, "tcp") : null; var path = pathBox.Text.Trim();
            var sameEx = existing?.Node is { } ex && ProxyProtocolCatalog.NormalizeProxyType(ex) == p ? ex : null;
            var preservedPluginOpts = p == "ss" && sameEx?.PluginOpts is { Count: > 0 } po
                ? po.ToDictionary(static kv => kv.Key, static kv => kv.Value.Clone(), StringComparer.Ordinal) : null;
            var preservedWsHeaders = net == "ws" && sameEx?.WsOpts?.Headers is { Count: > 0 } wh
                ? new Dictionary<string, string>(wh, StringComparer.Ordinal) : null;
            var preservedH2Hosts = net == "h2" && !isHalo && sameEx?.H2Opts?.Host is { Count: > 0 } hh
                ? new List<string>(hh) : null;
            var node = new ProxyNode {
                Name = name, Type = p, Server = server, Port = port, RawProxy = null,
                Uuid = p is "vless" or "vmess" or "tuic" ? RequireTrimmed(uuidBox, en, "Please enter a UUID.", "请填写 UUID。") : null,
                Username = p is "socks5" or "http" ? TrimOrNull(userBox.Text) : null,
                Password = p switch {
                    "socks5" or "http" => string.IsNullOrWhiteSpace(passBox.Text) ? null : passBox.Text,
                    "ss" => RequireTrimmed(passBox, en, "Please enter the Shadowsocks password.", "请填写 Shadowsocks 密码。"),
                    "trojan" or "halo" or "hysteria2" or "anytls" => RequireTrimmed(passBox, en, "Please enter a password.", "请填写密码。"),
                    "tuic" => passBox.Text.Trim(),
                    _ => null
                },
                Cipher = p == "ss" ? SelectedComboTag(cipherCombo, "aes-256-gcm")
                    : p == "vmess" ? (!string.IsNullOrWhiteSpace(sameEx?.Cipher) ? sameEx.Cipher : "auto") : null,
                AlterId = p == "vmess" ? (sameEx?.AlterId ?? 0) : null,
                Plugin = p == "ss" ? sameEx?.Plugin : null,
                PluginOpts = preservedPluginOpts,
                Flow = isHalo ? hFlow : p == "vless" ? TrimOrNull(flowBox.Text) : null,
                PacketEncoding = p == "vless" ? OptTag(packetEncCombo) : null, PortHopInterval = portHop,
                Reality = reality, Obfs = obfs != null ? "salamander" : null, ObfsPassword = obfs,
                Up = p == "hysteria2" ? sameEx?.Up : null, Down = p == "hysteria2" ? sameEx?.Down : null,
                CongestionControl = p == "tuic" ? sameEx?.CongestionControl : null,
                UdpRelayMode = isHalo ? hUdp : p == "tuic" ? sameEx?.UdpRelayMode : null,
                MinIdleSession = p == "anytls" ? sameEx?.MinIdleSession : null,
                IdleCheck = p == "anytls" ? sameEx?.IdleCheck : null, IdleTimeout = p == "anytls" ? sameEx?.IdleTimeout : null,
                Tls = tls, Udp = p != "http" ? udpSwitch.IsOn : null, Network = net,
                WsOpts = net == "ws" ? new() { Path = path.Length == 0 ? "/" : path, Headers = preservedWsHeaders } : null,
                GrpcOpts = net == "grpc" && path.Length > 0 ? new() { ServiceName = path } : null,
                H2Opts = isHalo ? (hPath != null ? new() { Path = hPath, Host = SplitCsvList(haloHostBox.Text) } : null)
                    : net == "h2" ? new() { Path = path.Length == 0 ? "/" : path, Host = preservedH2Hosts } : null,
                Alpn = hasTlsOpts && p != "http" ? SplitCsvList(alpnBox.Text) : null, Servername = hasTlsOpts ? TrimOrNull(sniBox.Text) : null,
                SkipCertVerify = hasTlsOpts && skipCertSwitch.IsOn ? true : null,
                ClientFingerprint = tls == true && p is "vless" or "vmess" or "trojan" or "anytls" ? OptTag(fpCombo) : null,
                DialerProxy = TrimOrNull(SelectedComboTag(dialerCombo, ""))
            };
            var latestEnabled = existing != null ? ctrl.Store.GetCustomNode(existing.Id)?.Enabled ?? existing.Enabled : true;
            var res = await ctrl.SaveCustomNodeAsync(new() { Id = existing?.Id ?? "", Enabled = latestEnabled, Node = node });
            saved = true;
            if (!IsApplyPending(ctrl))
                ctrl.RaiseToast(isEdit ? T($"Updated local node '{res.Node.Name}'.", $"已更新本地节点「{res.Node.Name}」。")
                    : T($"Added local node '{res.Node.Name}'.", $"已添加本地节点「{res.Node.Name}」。"), false);
        }, errBar: errBar);
        await ShowDialogSerializedAsync(dlg); return saved;
    }

}
