using System.Buffers;
using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Serialization;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using AC = Dart.Core.Models.AppConstants;
using JK = System.Text.Json.JsonValueKind;

namespace Dart.Core.Converter;

public static partial class CoreConfigBuilder {
    public const int MaxMainConfigYamlChars = 512 * 1024;
    internal static readonly FrozenSet<string> ProhibitedMainConfigKeys = WordSet(
        "external-ui external-ui-url external-ui-name external-doh-server listeners " +
        "external-controller-tls external-controller-unix external-controller-pipe geox-url");
    private static readonly FrozenSet<string> ManagedMainConfigSections = WordSet(
        "proxies proxy-groups proxy-providers rule-providers");
    private static readonly FrozenSet<string> MainConfigHandledTopKeys = WordSet(
        "mixed-port allow-lan bind-address mode log-level ipv6 find-process-mode tcp-concurrent unified-delay " +
        "keep-alive-idle keep-alive-interval geodata-mode geodata-loader geo-auto-update " +
        "external-controller secret profile sniffer tun hosts dns prepend-rules rules append-rules");
    private static readonly FrozenSet<string> MainConfigManagedTunKeys = WordSet(
        "enable device stack mtu inet4-address inet6-address auto-route strict-route " +
        "auto-detect-interface dns-hijack");
    private static readonly FrozenSet<string> AllowedMainModes = WordSet("rule global direct block");
    private static readonly FrozenSet<string> AllowedMainLogLevels = WordSet("silent error warning warn info debug trace");
    private static readonly FrozenSet<string> AllowedMainTunStacks = WordSet("smoltcp system");
    private static readonly FrozenSet<string> MainConfigDnsUrlListKeys = WordSet(
        "nameserver fallback default-nameserver direct-nameserver proxy-server-nameserver");
    private static readonly FrozenSet<string> MainConfigDnsPolicyMapKeys = WordSet(
        "nameserver-policy proxy-server-nameserver-policy");
    private static readonly string[] ExtraPortKeys = ["port", "socks-port", "redir-port", "tproxy-port"];
    private static readonly string[] DefaultDnsHijackEntries = ["any:53", "tcp://any:53"];

    // --- Persisted Main Configuration YAML (Template, Sync, Validation, Topology, Secret Harvesting, Overlay) ---
    public static string BuildMainConfigTemplate(AppSettings s) {
        ArgumentNullException.ThrowIfNull(s);
        var isEn = EqI(s.Language, "en");
        var mode = s.ClashMode is "global" or "direct" or "block" ? s.ClashMode : "rule";
        var dnsRem = CleanToken(s.DnsRemote, 256) ?? AC.DefaultDnsRemote;
        var dnsLoc = CleanToken(s.DnsLocal, 256) ?? AC.DefaultDnsLocal;
        var dnsStrat = CleanToken(s.DnsStrategy, 64) ?? "prefer_ipv4";
        var sb = new StringBuilder(2048);
        if (isEn) {
            sb.Append("# Dart persisted Main Configuration (global params, sniffer, TUN, optional DNS/hosts/rules).\n");
            sb.Append("# Nodes, policy groups, and rules are merged automatically from Node Management & Routing Rules.\n");
            sb.Append("# external-controller and secret are managed automatically by Dart on loopback.\n\n");
        } else {
            sb.Append("# Dart 持久化主配置文件（全局参数、流量嗅探、TUN 及可选自定义 DNS / Hosts / 附加规则）。\n");
            sb.Append("# 节点、策略组与分流规则会自动从“节点管理”和“分流规则”合并生成。\n");
            sb.Append("# external-controller 与 secret 由 Dart 在本地回环地址自动管理。\n\n");
        }
        var bindAddr = AC.NormalizeBindAddress(s.BindAddress);
        sb.Append(Inv,
            $"mixed-port: {s.MixedPort}\nallow-lan: {(s.AllowLan ? "true" : "false")}\nbind-address: '{bindAddr}'\nmode: {mode}\nlog-level: {AC.ToKernelLogLevel(s.LogLevel)}\n" +
            $"ipv6: {(s.EnableIpv6 ? "true" : "false")}\n{StaticCoreDefaultsYaml}\n{StaticProfileAndSnifferYaml}\n" +
            $"tun:\n  enable: {(s.EnableTun ? "true" : "false")}\n  device: {AC.TunDeviceName}\n" +
            $"  stack: {AC.NormalizeTunStack(s.TunStack)}\n  mtu: {AC.NormalizeTunMtu(s.TunMtu)}\n" +
            $"  auto-route: {(s.TunAutoRoute ? "true" : "false")}\n" +
            $"  strict-route: {(s.TunStrictRoute ? "true" : "false")}\n" +
            $"  auto-detect-interface: {(s.TunAutoDetectInterface ? "true" : "false")}\n");
        sb.Append(s.TunDnsHijack ? "  dns-hijack:\n    - 'any:53'\n    - 'tcp://any:53'\n\n" : "  dns-hijack: []\n\n");
        if (isEn) {
            sb.Append($"# Optional custom DNS (uncomment to override GUI DNS; active: remote={dnsRem}, local={dnsLoc}, strategy={dnsStrat})\n");
            sb.Append("# dns:\n#   enable: true\n#   enhanced-mode: fake-ip\n#   nameserver:\n");
            sb.Append($"#     - {dnsLoc}\n#   fallback:\n#     - {dnsRem}\n\n");
            sb.Append("# Optional custom hosts (merged over profile hosts)\n");
            sb.Append("# hosts:\n#   example.internal: 192.168.1.10\n\n");
            sb.Append("# Optional extra rules (merged into routing rules; supports PROXY/Auto/Smart/Fallback/DIRECT/REJECT)\n");
            sb.Append("# prepend-rules:\n#   - DOMAIN-SUFFIX,example.com,PROXY\n");
            sb.Append("# append-rules:\n#   - DOMAIN-SUFFIX,local.test,DIRECT\n");
        } else {
            sb.Append($"# 可选自定义 DNS（取消注释将覆盖自动分流 DNS；当前 GUI：remote={dnsRem}，local={dnsLoc}，strategy={dnsStrat}）\n");
            sb.Append("# dns:\n#   enable: true\n#   enhanced-mode: fake-ip\n#   nameserver:\n");
            sb.Append($"#     - {dnsLoc}\n#   fallback:\n#     - {dnsRem}\n\n");
            sb.Append("# 可选静态 Hosts（与订阅 Hosts 合并，此处优先）\n");
            sb.Append("# hosts:\n#   example.internal: 192.168.1.10\n\n");
            sb.Append("# 可选前置/后置规则（自动合并进分流规则；目标支持 PROXY / Auto / Smart / Fallback / DIRECT / REJECT）\n");
            sb.Append("# prepend-rules:\n#   - DOMAIN-SUFFIX,example.com,PROXY\n");
            sb.Append("# append-rules:\n#   - DOMAIN-SUFFIX,local.test,DIRECT\n");
        }
        return sb.ToString();
    }

    public static string BuildMainConfigEditorText(AppSettings s) {
        ArgumentNullException.ThrowIfNull(s);
        if (string.IsNullOrWhiteSpace(s.MainConfigYaml)) return BuildMainConfigTemplate(s);
        var normalized = SubscriptionService.NormalizeEditorLineEndings(s.MainConfigYaml);
        var mode = s.ClashMode is "global" or "direct" or "block" ? s.ClashMode : "rule";
        var logLevel = AC.ToKernelLogLevel(s.LogLevel);
        var stack = AC.NormalizeTunStack(s.TunStack);
        var mtu = AC.NormalizeTunMtu(s.TunMtu).ToString(Inv);
        var mixedPort = s.MixedPort.ToString(Inv);
        var allowLan = s.AllowLan ? "true" : "false";
        var bindAddr = $"'{AC.NormalizeBindAddress(s.BindAddress)}'";
        var lines = normalized.Split('\n');
        var sb = new StringBuilder(normalized.Length + 64);
        var inTun = false;
        var tunChildIndent = -1;
        for (var i = 0; i < lines.Length; i++) {
            var line = lines[i];
            if (i > 0) sb.Append('\n');
            var span = line.AsSpan();
            var ind = 0;
            while (ind < span.Length && span[ind] == ' ') ind++;
            var body = span[ind..];
            if (body.IsEmpty || body[0] == '#') { sb.Append(line); continue; }
            if (ind == 0) {
                if (TryParseYamlKeyLine(body, out var key, out var afterColon)) {
                    var valPart = StripInlineYamlComment(afterColon, out _).Trim();
                    if (key.Equals("tun", Ci) && valPart.IsEmpty) {
                        inTun = true; tunChildIndent = -1;
                        sb.Append(line); continue;
                    }
                    inTun = false; tunChildIndent = -1;
                    var replacement = key switch {
                        _ when key.Equals("mixed-port", Ci) => mixedPort,
                        _ when key.Equals("allow-lan", Ci) => allowLan,
                        _ when key.Equals("bind-address", Ci) => bindAddr,
                        _ when key.Equals("mode", Ci) => mode,
                        _ when key.Equals("log-level", Ci) => logLevel,
                        _ when key.Equals("ipv6", Ci) => s.EnableIpv6 ? "true" : "false",
                        _ => null
                    };
                    if (replacement != null && CanRewriteScalarVal(valPart)) {
                        AppendRewrittenScalarLine(sb, span, afterColon, replacement);
                        continue;
                    }
                } else {
                    inTun = false; tunChildIndent = -1;
                }
            } else if (inTun) {
                if (tunChildIndent < 0) tunChildIndent = ind;
                if (ind == tunChildIndent && TryParseYamlKeyLine(body, out var tKey, out var afterColon)) {
                    var valPart = StripInlineYamlComment(afterColon, out _).Trim();
                    var replacement = tKey switch {
                        _ when tKey.Equals("enable", Ci) => s.EnableTun ? "true" : "false",
                        _ when tKey.Equals("stack", Ci) => stack,
                        _ when tKey.Equals("mtu", Ci) => mtu,
                        _ when tKey.Equals("auto-route", Ci) => s.TunAutoRoute ? "true" : "false",
                        _ when tKey.Equals("strict-route", Ci) => s.TunStrictRoute ? "true" : "false",
                        _ when tKey.Equals("auto-detect-interface", Ci) => s.TunAutoDetectInterface ? "true" : "false",
                        _ => null
                    };
                    if (replacement != null && CanRewriteScalarVal(valPart)) {
                        AppendRewrittenScalarLine(sb, span, afterColon, replacement);
                        continue;
                    }
                }
            }
            sb.Append(line);
        }
        return sb.ToString();
    }

    public static string ValidateAndApplyMainConfigToSettings(string rawYaml, AppSettings targetSettings, bool isEn) {
        ArgumentNullException.ThrowIfNull(targetSettings);
        string Err(string en, string zh) => isEn ? en : zh;
        var normalized = SubscriptionService.NormalizeEditorLineEndings(rawYaml).Trim();
        if (normalized.Length == 0)
            throw new InvalidDataException(Err("Main configuration YAML cannot be empty.", "主配置文件内容不能为空。"));
        if (normalized.Length > MaxMainConfigYamlChars)
            throw new InvalidDataException(Err(
                "Main configuration YAML exceeds the 512 KB size limit.",
                "主配置文件大小超过 512 KB 限制。"));

        using var doc = ParseMainConfigToJsonDoc(normalized, isEn);
        var rootMap = BuildValidatedRootMap(
            doc.RootElement, isEn, "main configuration", "主配置文件", rejectManagedSections: true);

        int? nextMixed = null, nextTunMtu = null;
        string? nextMode = null, nextLog = null, nextTunStack = null, nextBindAddress = null;
        bool? nextAllowLan = null, nextIpv6 = null, nextTunEn = null, nextAutoRoute = null, nextStrictRoute = null,
            nextAutoDetect = null, nextDnsHijack = null;

        if (TryGetNonNull(rootMap, "mixed-port", out var mpEl)) {
            if (!TryGetStrictInt(mpEl, out var mp) || mp is < 1 or > 65535)
                throw new InvalidDataException(Err("mixed-port must be an integer between 1 and 65535.",
                    "mixed-port 必须为 1–65535 之间的整数。"));
            if (mp == targetSettings.ClashApiPort)
                throw new InvalidDataException(Err(
                    $"mixed-port ({mp}) cannot conflict with controller API port ({targetSettings.ClashApiPort}).",
                    $"mixed-port（{mp}）不能与控制 API 端口（{targetSettings.ClashApiPort}）冲突。"));
            nextMixed = mp;
        }
        var effMixed = nextMixed ?? targetSettings.MixedPort;
        foreach (var pk in ExtraPortKeys) {
            if (!TryGetNonNull(rootMap, pk, out var pEl)) continue;
            if (!TryGetStrictInt(pEl, out var pv) || pv is < 0 or > 65535)
                throw new InvalidDataException(Err($"{pk} must be an integer between 0 and 65535.",
                    $"{pk} 必须为 0–65535 之间的整数。"));
            if (pv > 0 && (pv == targetSettings.ClashApiPort || pv == effMixed))
                throw new InvalidDataException(Err(
                    $"{pk} ({pv}) conflicts with mixed-port or controller API port.",
                    $"{pk}（{pv}）与 mixed-port 或控制 API 端口冲突。"));
        }
        if (TryGetNonNull(rootMap, "allow-lan", out var alEl)) {
            if (!TryGetStrictBool(alEl, out var al))
                throw new InvalidDataException(Err("allow-lan must be a boolean (true or false).", "allow-lan 必须为布尔值（true 或 false）。"));
            nextAllowLan = al;
        }
        if (TryGetNonNull(rootMap, "bind-address", out var baEl)) {
            if (baEl.ValueKind != JK.String || !AC.IsValidBindAddress(baEl.GetString()))
                throw new InvalidDataException(Err(
                    "bind-address must be '*' or a valid IPv4/IPv6 address (quote '*' as '*' in YAML).",
                    "bind-address 必须为 '*' 或有效的 IPv4/IPv6 地址（YAML 中请将 * 写作 '*'）。"));
            nextBindAddress = AC.NormalizeBindAddress(baEl.GetString());
        }
        if (TryGetNonNull(rootMap, "mode", out var modeEl)) {
            if (modeEl.ValueKind != JK.String || modeEl.GetString()?.Trim() is not { Length: > 0 } mv
                || !AllowedMainModes.Contains(mv))
                throw new InvalidDataException(Err("mode must be one of: rule, global, direct, block.",
                    "mode 必须为 rule、global、direct 或 block。"));
            nextMode = mv.ToLowerInvariant();
        }
        if (TryGetNonNull(rootMap, "log-level", out var logEl)) {
            if (logEl.ValueKind != JK.String || logEl.GetString()?.Trim() is not { Length: > 0 } lv
                || !AllowedMainLogLevels.Contains(lv))
                throw new InvalidDataException(Err("log-level must be one of: silent, error, warning, warn, info, debug, trace.",
                    "log-level 必须为 silent、error、warning、warn、info、debug 或 trace。"));
            nextLog = AC.NormalizeLogLevel(lv);
        }
        if (TryGetNonNull(rootMap, "ipv6", out var v6El)) {
            if (!TryGetStrictBool(v6El, out var v6))
                throw new InvalidDataException(Err("ipv6 must be a boolean (true or false).", "ipv6 必须为布尔值（true 或 false）。"));
            nextIpv6 = v6;
        }
        if (TryGetNonNull(rootMap, "tun", out var tunEl)) {
            if (tunEl.ValueKind != JK.Object)
                throw new InvalidDataException(Err("tun must be a YAML mapping.", "tun 必须是 YAML 键值映射。"));
            Dictionary<string, JsonElement> tm = new(CiCmp);
            foreach (var tp in tunEl.EnumerateObject()) tm[tp.Name.Trim()] = tp.Value;
            if (TryGetNonNull(tm, "enable", out var te)) {
                if (!TryGetStrictBool(te, out var b))
                    throw new InvalidDataException(Err("tun.enable must be a boolean.", "tun.enable 必须为布尔值。"));
                nextTunEn = b;
            }
            if (TryGetNonNull(tm, "stack", out var ts)) {
                if (ts.ValueKind != JK.String || ts.GetString()?.Trim() is not { Length: > 0 } sv)
                    throw new InvalidDataException(Err("tun.stack must be one of: smoltcp, system.",
                        "tun.stack 必须为 smoltcp 或 system。"));
                if (EqI(sv, "gvisor") || EqI(sv, "mixed"))
                    throw new InvalidDataException(Err(
                        $"tun.stack '{sv}' is not supported by Fletch; use 'smoltcp' or 'system'.",
                        $"Fletch 不支持 tun.stack「{sv}」，请使用 smoltcp 或 system。"));
                if (!AllowedMainTunStacks.Contains(sv))
                    throw new InvalidDataException(Err("tun.stack must be one of: smoltcp, system.",
                        "tun.stack 必须为 smoltcp 或 system。"));
                nextTunStack = AC.NormalizeTunStack(sv);
            }
            if (TryGetNonNull(tm, "mtu", out var tmtu)) {
                if (!TryGetStrictInt(tmtu, out var mv) || mv is < 1280 or > 9000)
                    throw new InvalidDataException(Err("tun.mtu must be an integer between 1280 and 9000.",
                        "tun.mtu 必须为 1280–9000 之间的整数。"));
                nextTunMtu = mv;
            }
            if (TryGetNonNull(tm, "auto-route", out var tar)) {
                if (!TryGetStrictBool(tar, out var b))
                    throw new InvalidDataException(Err("tun.auto-route must be a boolean.", "tun.auto-route 必须为布尔值。"));
                nextAutoRoute = b;
            }
            if (TryGetNonNull(tm, "strict-route", out var tsr)) {
                if (!TryGetStrictBool(tsr, out var b))
                    throw new InvalidDataException(Err("tun.strict-route must be a boolean.", "tun.strict-route 必须为布尔值。"));
                nextStrictRoute = b;
            }
            if (TryGetNonNull(tm, "auto-detect-interface", out var tad)) {
                if (!TryGetStrictBool(tad, out var b))
                    throw new InvalidDataException(Err(
                        "tun.auto-detect-interface must be a boolean.", "tun.auto-detect-interface 必须为布尔值。"));
                nextAutoDetect = b;
            }
            if (TryGetNonNull(tm, "dns-hijack", out var tdh)) {
                if (TryGetStrictBool(tdh, out var b)) nextDnsHijack = b;
                else if (tdh.ValueKind == JK.Array) {
                    foreach (var item in tdh.EnumerateArray())
                        if (item.ValueKind != JK.String || string.IsNullOrWhiteSpace(item.GetString()))
                            throw new InvalidDataException(Err(
                                "tun.dns-hijack entries must be non-empty strings.",
                                "tun.dns-hijack 列表项必须为非空字符串。"));
                    nextDnsHijack = tdh.GetArrayLength() > 0;
                } else {
                    throw new InvalidDataException(Err(
                        "tun.dns-hijack must be a boolean or a string list.",
                        "tun.dns-hijack 必须为布尔值或字符串列表。"));
                }
            }
        }
        ValidateRuleStringLists(rootMap, isEn);
        ValidateHostsMapping(rootMap, isEn);
        ValidateRootMappingSections(rootMap, isEn, ["dns", "sniffer", "profile"]);

        if (nextMixed.HasValue) targetSettings.MixedPort = nextMixed.Value;
        if (nextAllowLan.HasValue) targetSettings.AllowLan = nextAllowLan.Value;
        if (nextBindAddress != null) targetSettings.BindAddress = nextBindAddress;
        if (nextMode != null) targetSettings.ClashMode = nextMode;
        if (nextLog != null) targetSettings.LogLevel = nextLog;
        if (nextIpv6.HasValue) targetSettings.EnableIpv6 = nextIpv6.Value;
        if (nextTunEn.HasValue) targetSettings.EnableTun = nextTunEn.Value;
        if (nextTunStack != null) targetSettings.TunStack = nextTunStack;
        if (nextTunMtu.HasValue) targetSettings.TunMtu = nextTunMtu.Value;
        if (nextAutoRoute.HasValue) targetSettings.TunAutoRoute = nextAutoRoute.Value;
        if (nextStrictRoute.HasValue) targetSettings.TunStrictRoute = nextStrictRoute.Value;
        if (nextAutoDetect.HasValue) targetSettings.TunAutoDetectInterface = nextAutoDetect.Value;
        if (nextDnsHijack.HasValue) targetSettings.TunDnsHijack = nextDnsHijack.Value;
        targetSettings.MainConfigYaml = normalized;
        return normalized;
    }

    private static Dictionary<string, JsonElement> BuildValidatedRootMap(
        JsonElement root, bool isEn, string prohibitedContextEn, string prohibitedContextZh, bool rejectManagedSections) {
        string Err(string en, string zh) => isEn ? en : zh;
        Dictionary<string, JsonElement> rootMap = new(CiCmp);
        foreach (var p in root.EnumerateObject()) {
            var k = p.Name.Trim();
            if (ProhibitedMainConfigKeys.Contains(k))
                throw new InvalidDataException(Err(
                    $"Prohibited configuration key '{k}' is not allowed in {prohibitedContextEn}.",
                    $"{prohibitedContextZh}不允许使用受限配置项 “{k}”。"));
            if (rejectManagedSections && ManagedMainConfigSections.Contains(k))
                throw new InvalidDataException(Err(
                    $"Section '{k}' is managed automatically by Dart. Manage nodes and rules in Node Management or Routing Rules.",
                    $"配置段「{k}」由 Dart 自动管理，请在「节点管理」或「分流规则」页面维护。"));
            if (EqI(k, "external-controller") && p.Value.ValueKind != JK.Null) {
                if (p.Value.ValueKind != JK.String || !IsLoopbackControllerAddress(p.Value.GetString()))
                    throw new InvalidDataException(Err(
                        "external-controller must bind to a loopback address (127.0.0.1, ::1, or localhost).",
                        "external-controller 仅允许绑定到本地回环地址（127.0.0.1、::1 或 localhost）。"));
            }
            rootMap[k] = p.Value;
        }
        return rootMap;
    }

    private static void ValidateRuleStringLists(Dictionary<string, JsonElement> rootMap, bool isEn) {
        string Err(string en, string zh) => isEn ? en : zh;
        foreach (var rk in (ReadOnlySpan<string>)["prepend-rules", "rules", "append-rules"]) {
            if (!TryGetNonNull(rootMap, rk, out var rEl)) continue;
            if (rEl.ValueKind != JK.Array)
                throw new InvalidDataException(Err($"{rk} must be a YAML sequence of rule strings.",
                    $"{rk} 必须是规则字符串列表。"));
            foreach (var item in rEl.EnumerateArray())
                if (item.ValueKind != JK.String || string.IsNullOrWhiteSpace(item.GetString()))
                    throw new InvalidDataException(Err($"{rk} entries must be non-empty strings.",
                        $"{rk} 中的每一项必须为非空字符串。"));
        }
    }

    private static void ValidateHostsMapping(Dictionary<string, JsonElement> rootMap, bool isEn) {
        string Err(string en, string zh) => isEn ? en : zh;
        if (!TryGetNonNull(rootMap, "hosts", out var hEl)) return;
        if (hEl.ValueKind != JK.Object)
            throw new InvalidDataException(Err("hosts must be a YAML mapping.", "hosts 必须是 YAML 键值映射。"));
        foreach (var hp in hEl.EnumerateObject()) {
            if (string.IsNullOrWhiteSpace(hp.Name))
                throw new InvalidDataException(Err("hosts keys must be non-empty strings.", "hosts 键名不能为空。"));
            if (hp.Value.ValueKind == JK.String) {
                if (string.IsNullOrWhiteSpace(hp.Value.GetString()))
                    throw new InvalidDataException(Err(
                        $"hosts entry '{hp.Name}' cannot be empty.", $"hosts 项 “{hp.Name}” 的值不能为空。"));
            } else if (hp.Value.ValueKind == JK.Array) {
                foreach (var hi in hp.Value.EnumerateArray())
                    if (hi.ValueKind != JK.String || string.IsNullOrWhiteSpace(hi.GetString()))
                        throw new InvalidDataException(Err(
                            $"hosts entry '{hp.Name}' must contain only non-empty strings.",
                            $"hosts 项 “{hp.Name}” 的列表元素必须为非空字符串。"));
            } else {
                throw new InvalidDataException(Err(
                    $"hosts entry '{hp.Name}' must be a string or string list.",
                    $"hosts 项 “{hp.Name}” 的值必须为字符串或字符串列表。"));
            }
        }
    }

    private static void ValidateRootMappingSections(
        Dictionary<string, JsonElement> rootMap, bool isEn, ReadOnlySpan<string> sectionKeys) {
        string Err(string en, string zh) => isEn ? en : zh;
        foreach (var mk in sectionKeys) {
            if (TryGetNonNull(rootMap, mk, out var mEl) && mEl.ValueKind != JK.Object)
                throw new InvalidDataException(Err($"{mk} must be a YAML mapping.", $"{mk} 必须是 YAML 键值映射。"));
        }
    }

    public static string ComputeMainConfigTopologyKey(string? mainConfigYaml) {
        if (string.IsNullOrWhiteSpace(mainConfigYaml)) return "";
        return GetOrParseMainConfigCache(mainConfigYaml)?.TopologyKey ?? "";
    }

    private static string ComputeMainConfigTopologyKeyCore(Dictionary<string, JsonElement> map) {
        var sb = new StringBuilder(128);
        foreach (var pk in ExtraPortKeys) {
            if (TryGetNonNull(map, pk, out var pe) && TryGetStrictInt(pe, out var pv) && pv > 0)
                sb.Append(pk).Append('=').Append(pv.ToString(Inv)).Append(';');
        }
        if (TryGetNonNull(map, "interface-name", out var iface) && iface.ValueKind == JK.String
            && !string.IsNullOrWhiteSpace(iface.GetString())) {
            sb.Append("interface-name="); ModelFingerprints.AppendCanonicalJson(sb, iface); sb.Append(';');
        }
        if (TryGetNonNull(map, "routing-mark", out var rm)
            && !(rm.ValueKind == JK.Number && rm.TryGetInt32(out var rmi) && rmi == 0)
            && !(rm.ValueKind == JK.String && string.IsNullOrWhiteSpace(rm.GetString()))) {
            sb.Append("routing-mark="); ModelFingerprints.AppendCanonicalJson(sb, rm); sb.Append(';');
        }
        if (TryGetNonNull(map, "dns", out var dnsEl) && dnsEl.ValueKind == JK.Object) {
            JsonElement? listenEl = null;
            foreach (var dp in dnsEl.EnumerateObject())
                if (EqI(dp.Name.Trim(), "listen")) listenEl = dp.Value;
            if (listenEl is { ValueKind: JK.String } le && !string.IsNullOrWhiteSpace(le.GetString())) {
                sb.Append("dns.listen="); ModelFingerprints.AppendCanonicalJson(sb, le); sb.Append(';');
            }
        }
        if (TryGetNonNull(map, "tun", out var tunEl) && tunEl.ValueKind == JK.Object) {
            Dictionary<string, JsonElement> tm = new(CiCmp);
            foreach (var tp in tunEl.EnumerateObject()) tm[tp.Name.Trim()] = tp.Value;
            if (TryGetNonNull(tm, "dns-hijack", out var dh) && dh.ValueKind == JK.Array
                && ExtractNonEmptyStringList(dh) is { Count: > 0 } dhList
                && !dhList.SequenceEqual(DefaultDnsHijackEntries, OrdCmp)) {
                sb.Append("tun.dns-hijack="); ModelFingerprints.AppendCanonicalJson(sb, dh); sb.Append(';');
            }
            List<(string Key, JsonElement Val)> extras = [];
            foreach (var (tk, tv) in tm)
                if (!MainConfigManagedTunKeys.Contains(tk) && tv.ValueKind is not (JK.Null or JK.Undefined))
                    extras.Add((tk.ToLowerInvariant(), tv));
            extras.Sort(static (a, b) => string.CompareOrdinal(a.Key, b.Key));
            foreach (var (tk, tv) in extras) {
                sb.Append("tun.").Append(tk).Append('='); ModelFingerprints.AppendCanonicalJson(sb, tv); sb.Append(';');
            }
        }
        return sb.ToString();
    }

    private const int MaxHarvestedYamlSecretsCacheEntries = 32;
    private const int MaxHarvestedYamlSecretsCacheChars = 2 * 1024 * 1024;
    private sealed record HarvestedYamlSecretsEntry(string RawYaml, string[] Secrets, string[] Urls);
    private static readonly Lock _harvestedYamlSecretsCacheLock = new();
    private static readonly Dictionary<string, LinkedListNode<HarvestedYamlSecretsEntry>> _harvestedYamlSecretsCache = new(OrdCmp);
    private static readonly LinkedList<HarvestedYamlSecretsEntry> _harvestedYamlSecretsLru = new();
    private static long _harvestedYamlSecretsCacheChars;

    internal static int HarvestedYamlSecretsCacheCountForTest {
        get { lock (_harvestedYamlSecretsCacheLock) return _harvestedYamlSecretsCache.Count; }
    }

    internal static void ClearHarvestedYamlSecretsCacheForTest() {
        lock (_harvestedYamlSecretsCacheLock) {
            _harvestedYamlSecretsCache.Clear();
            _harvestedYamlSecretsLru.Clear();
            _harvestedYamlSecretsCacheChars = 0;
        }
    }

    private static bool TryGetHarvestedYamlSecretsCached(string rawYaml, out HarvestedYamlSecretsEntry entry) {
        lock (_harvestedYamlSecretsCacheLock) {
            if (_harvestedYamlSecretsCache.TryGetValue(rawYaml, out var node)) {
                if (!ReferenceEquals(node, _harvestedYamlSecretsLru.First)) {
                    _harvestedYamlSecretsLru.Remove(node);
                    _harvestedYamlSecretsLru.AddFirst(node);
                }
                entry = node.Value;
                return true;
            }
        }
        entry = null!;
        return false;
    }

    private static void PutHarvestedYamlSecretsCache(HarvestedYamlSecretsEntry entry) {
        if (entry.RawYaml.Length > MaxMainConfigYamlChars) return;
        lock (_harvestedYamlSecretsCacheLock) {
            if (_harvestedYamlSecretsCache.TryGetValue(entry.RawYaml, out var existing)) {
                existing.Value = entry;
                if (!ReferenceEquals(existing, _harvestedYamlSecretsLru.First)) {
                    _harvestedYamlSecretsLru.Remove(existing);
                    _harvestedYamlSecretsLru.AddFirst(existing);
                }
                return;
            }
            var node = _harvestedYamlSecretsLru.AddFirst(entry);
            _harvestedYamlSecretsCache[entry.RawYaml] = node;
            _harvestedYamlSecretsCacheChars += entry.RawYaml.Length;
            while (_harvestedYamlSecretsCache.Count > MaxHarvestedYamlSecretsCacheEntries
                || (_harvestedYamlSecretsCache.Count > 1 && _harvestedYamlSecretsCacheChars > MaxHarvestedYamlSecretsCacheChars)) {
                var tail = _harvestedYamlSecretsLru.Last;
                if (tail == null) break;
                _harvestedYamlSecretsLru.RemoveLast();
                _harvestedYamlSecretsCache.Remove(tail.Value.RawYaml);
                _harvestedYamlSecretsCacheChars = Math.Max(0L, _harvestedYamlSecretsCacheChars - tail.Value.RawYaml.Length);
            }
        }
    }

    private static (string[] Secrets, string[] Urls) ExtractMainConfigSecrets(JsonElement root) {
        List<string> secrets = [];
        List<string> urls = [];

        void EmitAuth(JsonElement item) {
            var raw = item.ValueKind == JK.String ? item.GetString()
                : item.ValueKind == JK.Number ? item.GetRawText() : null;
            if (string.IsNullOrWhiteSpace(raw)) return;
            var entry = raw.Trim();
            secrets.Add(entry);
            if (entry.IndexOf(':') is >= 0 and var colon && colon + 1 < entry.Length)
                secrets.Add(entry[(colon + 1)..]);
        }

        void EmitDnsUrl(JsonElement item) {
            if (item.ValueKind != JK.String || item.GetString()?.Trim() is not { Length: > 0 } raw) return;
            var (bp, _) = SplitDnsFrag(raw);
            if (bp.Contains("://", Ord) && !bp.StartsWith("dhcp://", Ci)) urls.Add(bp);
        }

        void EmitDnsUrlOrArray(JsonElement val) {
            if (val.ValueKind == JK.String) EmitDnsUrl(val);
            else if (val.ValueKind == JK.Array)
                foreach (var item in val.EnumerateArray()) EmitDnsUrl(item);
        }

        void WalkSecrets(JsonElement el, int depth) {
            if (depth > 16) return;
            if (el.ValueKind == JK.Object) {
                foreach (var p in el.EnumerateObject()) {
                    var k = p.Name.Trim();
                    if (EqI(k, "secret")) {
                        if (p.Value.ValueKind == JK.String && p.Value.GetString()?.Trim() is { Length: > 0 } sv)
                            secrets.Add(sv);
                        else if (p.Value.ValueKind == JK.Number && p.Value.GetRawText().Trim() is { Length: > 0 } nv)
                            secrets.Add(nv);
                    } else if (p.Value.ValueKind is JK.Object or JK.Array) {
                        WalkSecrets(p.Value, depth + 1);
                    }
                }
            } else if (el.ValueKind == JK.Array) {
                foreach (var item in el.EnumerateArray())
                    if (item.ValueKind is JK.Object or JK.Array) WalkSecrets(item, depth + 1);
            }
        }

        foreach (var p in root.EnumerateObject()) {
            var k = p.Name.Trim();
            if (EqI(k, "authentication")) {
                if (p.Value.ValueKind is JK.String or JK.Number) EmitAuth(p.Value);
                else if (p.Value.ValueKind == JK.Array)
                    foreach (var item in p.Value.EnumerateArray()) EmitAuth(item);
            } else if (EqI(k, "dns") && p.Value.ValueKind == JK.Object) {
                foreach (var dp in p.Value.EnumerateObject()) {
                    var dk = dp.Name.Trim();
                    if (MainConfigDnsUrlListKeys.Contains(dk)) EmitDnsUrlOrArray(dp.Value);
                    else if (MainConfigDnsPolicyMapKeys.Contains(dk) && dp.Value.ValueKind == JK.Object)
                        foreach (var mp in dp.Value.EnumerateObject()) EmitDnsUrlOrArray(mp.Value);
                }
            }
        }
        WalkSecrets(root, 0);
        return (secrets.Count == 0 ? [] : [.. secrets], urls.Count == 0 ? [] : [.. urls]);
    }

    public static void HarvestMainConfigSecrets(
        string? mainConfigYaml, Action<string?> addSecret, Action<string?> addUrl) {
        if (string.IsNullOrWhiteSpace(mainConfigYaml)) return;
        if (!TryGetHarvestedYamlSecretsCached(mainConfigYaml, out var entry)) {
            if (Volatile.Read(ref _cachedMainConfig) is { } cachedMain && Eq(cachedMain.RawYaml, mainConfigYaml)) {
                var (secrets, urls) = ExtractMainConfigSecrets(cachedMain.Overlay.Root);
                entry = new HarvestedYamlSecretsEntry(mainConfigYaml, secrets, urls);
            } else {
                using var doc = TryParseMainConfigToJsonDoc(mainConfigYaml);
                if (doc == null || doc.RootElement.ValueKind != JK.Object) {
                    entry = new HarvestedYamlSecretsEntry(mainConfigYaml, [], []);
                } else {
                    var (secrets, urls) = ExtractMainConfigSecrets(doc.RootElement);
                    entry = new HarvestedYamlSecretsEntry(mainConfigYaml, secrets, urls);
                }
            }
            PutHarvestedYamlSecretsCache(entry);
        }
        if (addSecret != null) foreach (var s in entry.Secrets) addSecret(s);
        if (addUrl != null) foreach (var u in entry.Urls) addUrl(u);
    }

    // --- Main Config Parsing & Merge Internals ---
    private sealed record ParsedMainConfigCache(string RawYaml, MainConfigOverlay Overlay, string TopologyKey);
    private static ParsedMainConfigCache? _cachedMainConfig;

    private sealed class MainConfigOverlay(
        JsonDocument doc, Dictionary<string, JsonElement> topMap, List<(string Key, JsonElement Val)> topOrdered) {
        public JsonElement Root => doc.RootElement;
        public Dictionary<string, JsonElement> TopLevel { get; } = topMap;
        public List<(string Key, JsonElement Val)> TopLevelOrdered { get; } = topOrdered;
        public JsonElement? Profile { get; init; }
        public JsonElement? Sniffer { get; init; }
        public JsonElement? Dns { get; init; }
        public List<string>? CustomDnsHijack { get; init; }
        public List<(string Key, JsonElement Val)>? ExtraTunProps { get; init; }
        public Dictionary<string, List<string>>? Hosts { get; init; }
        public List<string>? PrependRules { get; init; }
        public List<string>? AppendRules { get; init; }
    }

    private static ParsedMainConfigCache? GetOrParseMainConfigCache(string yaml) {
        var cached = Volatile.Read(ref _cachedMainConfig);
        if (cached != null && Eq(cached.RawYaml, yaml)) return cached;
        var doc = TryParseMainConfigToJsonDoc(yaml);
        if (doc == null) return null;
        try {
            var ordered = DedupeJsonProps(doc.RootElement);
            Dictionary<string, JsonElement> map = new(ordered.Count, CiCmp);
            foreach (var (k, v) in ordered) map[k.Trim()] = v;
            JsonElement? profile = TryGetObj(map, "profile"), sniffer = TryGetObj(map, "sniffer"), dns = TryGetObj(map, "dns");
            List<string>? customHijack = null;
            List<(string Key, JsonElement Val)>? extraTun = null;
            if (TryGetObj(map, "tun") is { } tunEl) {
                foreach (var (tk, tv) in DedupeJsonProps(tunEl)) {
                    var normKey = tk.Trim();
                    if (EqI(normKey, "dns-hijack")) {
                        if (tv.ValueKind == JK.Array && ExtractNonEmptyStringList(tv) is { Count: > 0 } dh) customHijack = dh;
                    } else if (!MainConfigManagedTunKeys.Contains(normKey)) {
                        (extraTun ??= []).Add((normKey, tv));
                    }
                }
            }
            Dictionary<string, List<string>>? hosts = null;
            if (TryGetObj(map, "hosts") is { } hEl) {
                hosts = new(CiCmp);
                foreach (var (hk, hv) in DedupeJsonProps(hEl)) {
                    if (CleanToken(hk, 512) is not { } ck) continue;
                    if (hv.ValueKind == JK.String && CleanToken(hv.GetString(), 1024) is { } sv) hosts[ck] = [sv];
                    else if (hv.ValueKind == JK.Array && ExtractNonEmptyStringList(hv) is { Count: > 0 } lv) hosts[ck] = lv;
                }
            }
            List<string>? prep = null, app = null;
            if (TryGetNonNull(map, "prepend-rules", out var prEl) && prEl.ValueKind == JK.Array)
                prep = ExtractNonEmptyStringList(prEl);
            if (TryGetNonNull(map, "rules", out var rlEl) && rlEl.ValueKind == JK.Array
                && ExtractNonEmptyStringList(rlEl) is { Count: > 0 } rl) {
                prep ??= [];
                prep.AddRange(rl);
            }
            if (TryGetNonNull(map, "append-rules", out var apEl) && apEl.ValueKind == JK.Array)
                app = ExtractNonEmptyStringList(apEl);
            var overlay = new MainConfigOverlay(doc, map, ordered) {
                Profile = profile, Sniffer = sniffer, Dns = dns, CustomDnsHijack = customHijack,
                ExtraTunProps = extraTun, Hosts = hosts is { Count: > 0 } ? hosts : null,
                PrependRules = prep is { Count: > 0 } ? prep : null, AppendRules = app is { Count: > 0 } ? app : null
            };
            var topoKey = ComputeMainConfigTopologyKeyCore(map);
            var entry = new ParsedMainConfigCache(yaml, overlay, topoKey);
            Volatile.Write(ref _cachedMainConfig, entry);
            return entry;
        } catch {
            doc.Dispose();
            return null;
        }
    }

    private static MainConfigOverlay? TryParseMainConfigOverlay(string yaml) =>
        GetOrParseMainConfigCache(yaml)?.Overlay;

    private static void WriteMainConfigHeaderAndCustomKeys(
        YamlWriter w, AppSettings s, string mode, bool ipv6, bool hasProc, string apiSecret, MainConfigOverlay ov) {
        var bindAddr = AC.NormalizeBindAddress(s.BindAddress);
        w.Raw(string.Create(Inv,
            $"mixed-port: {s.MixedPort}\nallow-lan: {(s.AllowLan ? "true" : "false")}\nbind-address: '{bindAddr}'\nmode: {mode}\n" +
            $"log-level: {AC.ToKernelLogLevel(s.LogLevel)}\nipv6: {(ipv6 ? "true" : "false")}\n"));
        if (TryGetNonNull(ov.TopLevel, "find-process-mode", out var fpm)) {
            if (fpm.ValueKind == JK.False) w.Raw("find-process-mode: 'off'\n");
            else w.JsonProp("find-process-mode", fpm);
        } else {
            w.Raw($"find-process-mode: {(hasProc ? "strict" : "'off'")}\n");
        }
        static void EmitDef(YamlWriter writer, Dictionary<string, JsonElement> map, string key, string fallback) {
            if (TryGetNonNull(map, key, out var el)) writer.JsonProp(key, el);
            else writer.Raw(fallback);
        }
        EmitDef(w, ov.TopLevel, "tcp-concurrent", "tcp-concurrent: true\n");
        EmitDef(w, ov.TopLevel, "unified-delay", "unified-delay: true\n");
        EmitDef(w, ov.TopLevel, "keep-alive-idle", "keep-alive-idle: 15\n");
        EmitDef(w, ov.TopLevel, "keep-alive-interval", "keep-alive-interval: 15\n");
        EmitDef(w, ov.TopLevel, "geodata-mode", "geodata-mode: true\n");
        EmitDef(w, ov.TopLevel, "geodata-loader", "geodata-loader: memconservative\n");
        EmitDef(w, ov.TopLevel, "geo-auto-update", "geo-auto-update: false\n");
        w.Prop("external-controller", $"127.0.0.1:{s.ClashApiPort}");
        w.Opt("secret", apiSecret);
        foreach (var (k, v) in ov.TopLevelOrdered) {
            var trimmed = k.Trim();
            if (trimmed.Length == 0 || MainConfigHandledTopKeys.Contains(trimmed)
                || ProhibitedMainConfigKeys.Contains(trimmed) || ManagedMainConfigSections.Contains(trimmed))
                continue;
            w.JsonProp(trimmed, v);
        }
    }

    private static IReadOnlyDictionary<string, List<string>>? MergeMainConfigHosts(
        IReadOnlyDictionary<string, List<string>>? profileHosts, Dictionary<string, List<string>>? mainHosts) {
        if (mainHosts is not { Count: > 0 }) return profileHosts;
        if (profileHosts is not { Count: > 0 }) return mainHosts;
        Dictionary<string, List<string>> merged = new(profileHosts.Count + mainHosts.Count, CiCmp);
        foreach (var (k, v) in profileHosts) merged[k] = v;
        foreach (var (k, v) in mainHosts) merged[k] = v;
        return merged;
    }

    private static JsonDocument? TryParseMainConfigToJsonDoc(string yaml) {
        try { return ParseMainConfigToJsonDoc(yaml, true); } catch { return null; }
    }

    private static JsonDocument ParseMainConfigToJsonDoc(string yaml, bool isEn) =>
        ParseRestrictedYamlToJsonDoc(yaml, isEn, "main configuration", "主配置文件", allowEmptyDocument: false)!;

    private static readonly AsyncLocal<Action<string>?> _restrictedYamlParseObserver = new();
    internal static Action<string>? RestrictedYamlParseObserverForTest {
        get => _restrictedYamlParseObserver.Value;
        set => _restrictedYamlParseObserver.Value = value;
    }

    internal static JsonDocument? ParseRestrictedYamlToJsonDoc(
        string yaml, bool isEn, string contextEn, string contextZh, bool allowEmptyDocument) {
        _restrictedYamlParseObserver.Value?.Invoke(contextEn);
        string Err(string en, string zh) => isEn ? en : zh;
        using var reader = new StringReader(yaml);
        var p = new Parser(reader);
        var budget = 200_000;
        bool Next(bool required = true) {
            while (p.MoveNext()) {
                if (p.Current is Comment) continue;
                if (p.Current is AnchorAlias)
                    throw new InvalidDataException(Err(
                        $"YAML aliases (*alias) are not permitted in {contextEn}.",
                        $"{contextZh}不允许使用 YAML 别名（*alias）。"));
                if (p.Current is NodeEvent ne && !ne.Anchor.IsEmpty)
                    throw new InvalidDataException(Err(
                        $"YAML anchors (&anchor) are not permitted in {contextEn}.",
                        $"{contextZh}不允许使用 YAML 锚点（&anchor）。"));
                return true;
            }
            if (required) throw new InvalidDataException(Err("Unexpected end of YAML document.", "YAML 文档意外结束。"));
            return false;
        }
        void WriteVal(Utf8JsonWriter w, int depth) {
            if (--budget < 0) throw new InvalidDataException(Err("YAML document is too large.", "YAML 文档节点数过多。"));
            if (depth > 24) throw new InvalidDataException(Err("YAML nesting exceeds maximum depth.", "YAML 嵌套层级过深。"));
            switch (p.Current) {
                case Scalar s:
                    ClashYamlParser.WriteScalarSpan(w, s.Value.AsSpan(), s.Style);
                    break;
                case SequenceStart:
                    w.WriteStartArray();
                    while (Next() && p.Current is not SequenceEnd) WriteVal(w, depth + 1);
                    w.WriteEndArray();
                    break;
                case MappingStart:
                    w.WriteStartObject();
                    while (Next() && p.Current is not MappingEnd) {
                        if (p.Current is not Scalar ks)
                            throw new InvalidDataException(Err("YAML mapping keys must be scalars.", "YAML 映射键必须为标量。"));
                        var k = ks.Value;
                        if (k == "<<")
                            throw new InvalidDataException(Err(
                                $"YAML merge keys (<<) are not permitted in {contextEn}.",
                                $"{contextZh}不允许使用 YAML 合并键（<<）。"));
                        if (string.IsNullOrWhiteSpace(k) || k is "__proto__" or "prototype" or "constructor")
                            throw new InvalidDataException(Err($"Invalid YAML key '{k}'.", $"无效的 YAML 键名 “{k}”。"));
                        Next();
                        w.WritePropertyName(k);
                        WriteVal(w, depth + 1);
                    }
                    w.WriteEndObject();
                    break;
                default:
                    throw new InvalidDataException(Err("Unsupported YAML structure.", "不支持的 YAML 结构。"));
            }
        }
        try {
            if (!Next(false) || p.Current is not StreamStart)
                throw new InvalidDataException(Err($"Invalid YAML stream in {contextEn}.", $"{contextZh}不是有效的 YAML 文档。"));
            if (!Next(false) || p.Current is StreamEnd) {
                if (allowEmptyDocument) return null;
                throw new InvalidDataException(Err(
                    $"Main configuration must be a valid YAML mapping.",
                    $"主配置必须是有效的 YAML 键值映射。"));
            }
            if (p.Current is not DocumentStart)
                throw new InvalidDataException(Err(
                    $"Root of {contextEn} must be a valid YAML mapping.",
                    $"{contextZh}必须是有效的 YAML 键值映射。"));
            if (!Next(false))
                throw new InvalidDataException(Err("Unexpected end of YAML document.", "YAML 文档意外结束。"));
            if (p.Current is Scalar emptyScalar && string.IsNullOrEmpty(emptyScalar.Value) && allowEmptyDocument) {
                if (!Next(false) || p.Current is not DocumentEnd || !Next(false) || p.Current is not StreamEnd)
                    throw new InvalidDataException(Err("Invalid YAML document structure.", "无效的 YAML 文档结构。"));
                return null;
            }
            if (p.Current is not MappingStart)
                throw new InvalidDataException(Err(
                    $"Root of {contextEn} must be a YAML mapping (key: value).",
                    $"{contextZh}根节点必须是 YAML 键值映射（key: value）。"));
            using var buf = new PooledBufferWriter<byte>(Math.Clamp(yaml.Length, 512, 65536));
            using (var w = new Utf8JsonWriter(buf)) WriteVal(w, 0);
            if (!Next(false) || p.Current is not DocumentEnd)
                throw new InvalidDataException(Err("Invalid YAML document structure.", "无效的 YAML 文档结构。"));
            if (!Next(false) || p.Current is not StreamEnd)
                throw new InvalidDataException(Err(
                    $"Multiple YAML documents (---) are not permitted in {contextEn}.",
                    $"{contextZh}不允许包含多个 YAML 文档（---）。"));
            return JsonDocument.Parse(buf.WrittenSpan.ToArray());
        } catch (InvalidDataException) { throw; } catch (YamlException ex) {
            throw YamlEditorSupport.CreateSyntaxException(YamlEditorSupport.FromYamlException(ex, isEn), isEn, ex);
        }
    }

    internal static bool IsLoopbackControllerAddress(string? raw) {
        if (string.IsNullOrWhiteSpace(raw)) return true;
        var s = raw.Trim();
        string host;
        ReadOnlySpan<char> portSpan;
        if (s.StartsWith('[')) {
            var close = s.IndexOf(']');
            if (close <= 1 || close + 2 >= s.Length || s[close + 1] != ':') return false;
            host = s[1..close];
            portSpan = s.AsSpan(close + 2);
        } else {
            var colon = s.LastIndexOf(':');
            if (colon <= 0 || colon + 1 >= s.Length) return false;
            host = s[..colon];
            portSpan = s.AsSpan(colon + 1);
        }
        return int.TryParse(portSpan, NumberStyles.None, Inv, out var port) && port is >= 1 and <= 65535
            && (EqI(host, "127.0.0.1") || EqI(host, "::1") || EqI(host, "localhost"));
    }

    private static bool TryGetNonNull(Dictionary<string, JsonElement> map, string key, out JsonElement el) =>
        map.TryGetValue(key, out el) && el.ValueKind is not (JK.Null or JK.Undefined);
    private static JsonElement? TryGetObj(Dictionary<string, JsonElement> map, string key) =>
        TryGetNonNull(map, key, out var el) && el.ValueKind == JK.Object ? el : null;
    private static bool TryGetStrictInt(JsonElement el, out int val) {
        if (el.ValueKind == JK.Number && el.TryGetInt32(out val)) return true;
        val = 0; return false;
    }
    private static bool TryGetStrictBool(JsonElement el, out bool val) {
        if (el.ValueKind == JK.True) { val = true; return true; }
        if (el.ValueKind == JK.False) { val = false; return true; }
        val = false; return false;
    }
    private static List<string> ExtractNonEmptyStringList(JsonElement arr) {
        List<string> list = new(arr.GetArrayLength());
        foreach (var item in arr.EnumerateArray())
            if (item.ValueKind == JK.String && CleanToken(item.GetString(), 1024) is { } s) list.Add(s);
        return list;
    }

    private static bool TryParseYamlKeyLine(ReadOnlySpan<char> body, out ReadOnlySpan<char> key, out ReadOnlySpan<char> afterColon) {
        key = afterColon = default;
        if (body.IsEmpty || body[0] == '-') return false;
        int i = 0, ks = 0, kl = 0;
        if (body[0] is '\'' or '"') {
            var q = body[0]; i = 1; ks = 1;
            while (i < body.Length && body[i] != q) i++;
            if (i >= body.Length) return false;
            kl = i++ - ks;
        } else {
            while (i < body.Length && body[i] != ':') i++;
            if (i >= body.Length) return false;
            kl = i;
            while (kl > 0 && body[kl - 1] is ' ' or '\t') kl--;
        }
        while (i < body.Length && body[i] is ' ' or '\t') i++;
        if (kl <= 0 || i >= body.Length || body[i] != ':' || (i + 1 < body.Length && body[i + 1] is not (' ' or '\t')))
            return false;
        key = body.Slice(ks, kl);
        afterColon = body[(i + 1)..];
        return true;
    }

    private static ReadOnlySpan<char> StripInlineYamlComment(ReadOnlySpan<char> afterColon, out ReadOnlySpan<char> comment) {
        comment = default;
        char q = '\0';
        for (var i = 0; i < afterColon.Length; i++) {
            var c = afterColon[i];
            if (q != '\0') { if (c == q) q = '\0'; else if (q == '"' && c == '\\') i++; continue; }
            if (c is '\'' or '"') { q = c; continue; }
            if (c == '#' && (i == 0 || afterColon[i - 1] is ' ' or '\t')) {
                var cs = i;
                while (cs > 0 && afterColon[cs - 1] is ' ' or '\t') cs--;
                comment = afterColon[cs..];
                return afterColon[..cs];
            }
        }
        return afterColon;
    }

    private static bool CanRewriteScalarVal(ReadOnlySpan<char> valPart) =>
        valPart.IsEmpty || valPart[0] is not ('{' or '[' or '|' or '>' or '&' or '*');

    private static void AppendRewrittenScalarLine(
        StringBuilder sb, ReadOnlySpan<char> line, ReadOnlySpan<char> afterColon, string newValue) {
        var colonEnd = line.Length - afterColon.Length;
        _ = StripInlineYamlComment(afterColon, out var comment);
        sb.Append(line[..colonEnd]).Append(' ').Append(newValue);
        if (!comment.IsEmpty) sb.Append(comment);
    }
}
