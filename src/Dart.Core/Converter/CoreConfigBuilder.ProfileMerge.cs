using System.Collections.Frozen;
using System.Text;
using System.Text.Json;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Serialization;
using AC = Dart.Core.Models.AppConstants;
using JK = System.Text.Json.JsonValueKind;

namespace Dart.Core.Converter;

public sealed class ProfileMergeOverlay {
    public JsonElement? Dns { get; init; }
    public JsonElement? Sniffer { get; init; }
    public Dictionary<string, List<string>>? Hosts { get; init; }
    public List<string>? PrependRules { get; init; }
    public List<string>? AppendRules { get; init; }
    public HashSet<string>? OverrideGroupNames { get; init; }
}

public static partial class CoreConfigBuilder {
    private static readonly FrozenSet<string> AllowedOverrideGroupTypes = WordSet(
        "select selector url-test urltest fallback load-balance relay");
    private static readonly FrozenSet<string> BuiltinRuleTargets = WordSet(
        $"DIRECT REJECT REJECT-DROP BLOCK {AC.ProxyGroup} {AC.GlobalGroup} {AC.AutoGroup} {AC.SmartGroup} {AC.FallbackGroup}");

    public static string BuildProfileOverrideTemplate(bool isEn, bool isGlobal) {
        var sb = new StringBuilder(1536);
        if (isEn) {
            sb.Append(isGlobal
                ? "# Dart Global Profile Merge Override (YAML)\n# Applied to every profile before per-profile overrides. Persists across subscription updates.\n"
                : "# Dart Profile Merge Override (YAML)\n# Applied non-destructively over this profile and global overrides. Persists across subscription updates.\n");
            sb.Append("# Leave empty or all-commented to clear this override.\n\n");
            sb.Append("# Prepend / append routing rules (evaluated in order; profile prepend > global prepend > base > global append > profile append)\n");
            sb.Append("# prepend-rules:\n#   - DOMAIN-SUFFIX,example.com,PROXY\n# append-rules:\n#   - DOMAIN-SUFFIX,local.test,DIRECT\n\n");
            sb.Append("# Prepend / append custom proxies\n");
            sb.Append("# prepend-proxies:\n#   - name: Custom-SOCKS\n#     type: socks5\n#     server: 127.0.0.1\n#     port: 1080\n\n");
            sb.Append("# Prepend / append custom proxy groups\n");
            sb.Append("# prepend-proxy-groups:\n#   - name: Custom-Group\n#     type: select\n#     proxies:\n#       - Auto\n#       - DIRECT\n\n");
            sb.Append("# Recursive map merge overrides for dns, hosts, sniffer, rule-providers, and proxy-providers\n");
            sb.Append("# hosts:\n#   service.internal: 192.168.1.10\n\n");
            sb.Append("# dns:\n#   nameserver:\n#     - https://dns.alidns.com/dns-query\n#   nameserver-policy:\n#     '+.corp.internal': 10.0.0.53\n\n");
            sb.Append("# sniffer:\n#   override-destination: true\n\n");
            sb.Append("# rule-providers:\n#   custom-rules:\n#     type: http\n#     behavior: classical\n#     url: https://example.com/rules.yaml\n#     interval: 86400\n\n");
            sb.Append("# proxy-providers:\n#   custom-provider:\n#     type: http\n#     url: https://example.com/proxies.yaml\n#     interval: 3600\n");
        } else {
            sb.Append(isGlobal
                ? "# Dart 全局配置覆写（Merge YAML）\n# 按顺序应用于所有订阅配置（全局覆写先于单配置覆写生效），订阅自动/手动更新后不会丢失。\n"
                : "# Dart 单配置覆写（Merge YAML）\n# 无损叠加在订阅原始内容与全局覆写之上，订阅自动/手动更新后保持生效。\n");
            sb.Append("# 清空内容或全部注释即可移除此覆写。\n\n");
            sb.Append("# 前置 / 后置分流规则（优先级：单配置前置 > 全局前置 > 订阅原规则 > 全局后置 > 单配置后置）\n");
            sb.Append("# prepend-rules:\n#   - DOMAIN-SUFFIX,example.com,PROXY\n# append-rules:\n#   - DOMAIN-SUFFIX,local.test,DIRECT\n\n");
            sb.Append("# 前置 / 后置自定义节点\n");
            sb.Append("# prepend-proxies:\n#   - name: Custom-SOCKS\n#     type: socks5\n#     server: 127.0.0.1\n#     port: 1080\n\n");
            sb.Append("# 前置 / 后置自定义策略组\n");
            sb.Append("# prepend-proxy-groups:\n#   - name: Custom-Group\n#     type: select\n#     proxies:\n#       - Auto\n#       - DIRECT\n\n");
            sb.Append("# 递归合并覆写（支持 dns、hosts、sniffer、rule-providers、proxy-providers）\n");
            sb.Append("# hosts:\n#   service.internal: 192.168.1.10\n\n");
            sb.Append("# dns:\n#   nameserver:\n#     - https://dns.alidns.com/dns-query\n#   nameserver-policy:\n#     '+.corp.internal': 10.0.0.53\n\n");
            sb.Append("# sniffer:\n#   override-destination: true\n\n");
            sb.Append("# rule-providers:\n#   custom-rules:\n#     type: http\n#     behavior: classical\n#     url: https://example.com/rules.yaml\n#     interval: 86400\n\n");
            sb.Append("# proxy-providers:\n#   custom-provider:\n#     type: http\n#     url: https://example.com/proxies.yaml\n#     interval: 3600\n");
        }
        return sb.ToString();
    }

    public static string? ValidateProfileMergeYaml(string? rawYaml, bool isEn) {
        var (normalized, doc) = ParseAndValidateProfileMergeYaml(rawYaml, isEn);
        using (doc) return normalized;
    }

    internal static (string? Normalized, JsonDocument? Document) ParseAndValidateProfileMergeYaml(
        string? rawYaml, bool isEn,
        string? sizeLimitEn = null, string? sizeLimitZh = null,
        string? labelEn = null, string? labelZh = null) {
        if (string.IsNullOrWhiteSpace(rawYaml)) return (null, null);
        var normalized = SubscriptionService.NormalizeEditorLineEndings(rawYaml).Trim();
        if (normalized.Length == 0) return (null, null);
        string Err(string en, string zh) => isEn ? en : zh;
        if (normalized.Length > MaxMainConfigYamlChars)
            throw new InvalidDataException(Err(
                sizeLimitEn ?? "Override YAML exceeds the 512 KB size limit.",
                sizeLimitZh ?? "覆写 YAML 大小超过 512 KB 限制。"));

        var doc = ParseRestrictedYamlToJsonDoc(
            normalized, isEn, labelEn ?? "override configuration", labelZh ?? "覆写配置", allowEmptyDocument: true);
        if (doc == null) return (null, null);

        try {
            ValidateProfileMergeRootElement(doc.RootElement, isEn);
            return (normalized, doc);
        } catch {
            doc.Dispose();
            throw;
        }
    }

    private static void ValidateProfileMergeRootElement(JsonElement root, bool isEn) {
        string Err(string en, string zh) => isEn ? en : zh;
        Dictionary<string, JsonElement> rootMap = new(CiCmp);
        foreach (var p in root.EnumerateObject()) {
            var k = p.Name.Trim();
            if (ProhibitedMainConfigKeys.Contains(k))
                throw new InvalidDataException(Err(
                    $"Prohibited configuration key '{k}' is not allowed in override YAML.",
                    $"覆写配置不允许使用受限配置项 “{k}”。"));
            if (EqI(k, "external-controller") && p.Value.ValueKind != JK.Null) {
                if (p.Value.ValueKind != JK.String || !IsLoopbackControllerAddress(p.Value.GetString()))
                    throw new InvalidDataException(Err(
                        "external-controller must bind to a loopback address (127.0.0.1, ::1, or localhost).",
                        "external-controller 仅允许绑定到本地回环地址（127.0.0.1、::1 或 localhost）。"));
            }
            rootMap[k] = p.Value;
        }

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

        foreach (var pk in (ReadOnlySpan<string>)["prepend-proxies", "proxies", "append-proxies"]) {
            if (!TryGetNonNull(rootMap, pk, out var pEl)) continue;
            if (pEl.ValueKind != JK.Array)
                throw new InvalidDataException(Err($"{pk} must be a YAML sequence of proxy mappings.",
                    $"{pk} 必须是节点映射对象列表。"));
            var idx = 0;
            foreach (var item in pEl.EnumerateArray()) {
                idx++;
                if (item.ValueKind != JK.Object)
                    throw new InvalidDataException(Err($"{pk}[{idx}] must be a YAML mapping.",
                        $"{pk}[{idx}] 必须是 YAML 键值映射。"));
                var hydrated = ClashYamlParser.HydrateProxyNode(item, null);
                if (hydrated == null || string.IsNullOrWhiteSpace(hydrated.Name))
                    throw new InvalidDataException(Err(
                        $"{pk}[{idx}] must define a valid proxy with name, type, server, and port (1-65535).",
                        $"{pk}[{idx}] 必须包含有效的 name、type、server 与 port（1–65535）。"));
            }
        }

        foreach (var gk in (ReadOnlySpan<string>)["prepend-proxy-groups", "proxy-groups", "append-proxy-groups"]) {
            if (!TryGetNonNull(rootMap, gk, out var gEl)) continue;
            if (gEl.ValueKind != JK.Array)
                throw new InvalidDataException(Err($"{gk} must be a YAML sequence of proxy-group mappings.",
                    $"{gk} 必须是策略组映射对象列表。"));
            var idx = 0;
            foreach (var item in gEl.EnumerateArray()) {
                idx++;
                if (item.ValueKind != JK.Object)
                    throw new InvalidDataException(Err($"{gk}[{idx}] must be a YAML mapping.",
                        $"{gk}[{idx}] 必须是 YAML 键值映射。"));
                var name = ClashYamlParser.JStr(item, "name").Trim();
                if (string.IsNullOrWhiteSpace(name))
                    throw new InvalidDataException(Err($"{gk}[{idx}] must define a non-empty 'name'.",
                        $"{gk}[{idx}] 必须定义非空的 name 字段。"));
                var rawType = ClashYamlParser.JStr(item, "type").Trim();
                if (string.IsNullOrWhiteSpace(rawType) || !AllowedOverrideGroupTypes.Contains(rawType))
                    throw new InvalidDataException(Err(
                        $"{gk} '{name}' has unsupported type '{rawType}'. Allowed: select, url-test, fallback, load-balance, relay.",
                        $"{gk}「{name}」的类型 “{rawType}” 不受支持（仅支持 select、url-test、fallback、load-balance、relay）。"));
                if (item.TryGetProperty("proxies", out var prEl) && prEl.ValueKind is not (JK.Null or JK.Undefined)) {
                    if (prEl.ValueKind != JK.Array)
                        throw new InvalidDataException(Err($"{gk} '{name}'.proxies must be a YAML sequence of strings.",
                            $"{gk}「{name}」的 proxies 必须是字符串列表。"));
                    foreach (var m in prEl.EnumerateArray())
                        if (m.ValueKind != JK.String || string.IsNullOrWhiteSpace(m.GetString()))
                            throw new InvalidDataException(Err($"{gk} '{name}'.proxies entries must be non-empty strings.",
                                $"{gk}「{name}」的 proxies 列表项必须为非空字符串。"));
                }
                if (item.TryGetProperty("use", out var useEl) && useEl.ValueKind is not (JK.Null or JK.Undefined)) {
                    if (useEl.ValueKind != JK.Array)
                        throw new InvalidDataException(Err($"{gk} '{name}'.use must be a YAML sequence of provider names.",
                            $"{gk}「{name}」的 use 必须是代理集名称列表。"));
                    foreach (var u in useEl.EnumerateArray())
                        if (u.ValueKind != JK.String || string.IsNullOrWhiteSpace(u.GetString()))
                            throw new InvalidDataException(Err($"{gk} '{name}'.use entries must be non-empty strings.",
                                $"{gk}「{name}」的 use 列表项必须为非空字符串。"));
                }
            }
        }

        if (TryGetNonNull(rootMap, "hosts", out var hEl)) {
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

        foreach (var mk in (ReadOnlySpan<string>)["dns", "sniffer"]) {
            if (TryGetNonNull(rootMap, mk, out var mEl) && mEl.ValueKind != JK.Object)
                throw new InvalidDataException(Err($"{mk} must be a YAML mapping.", $"{mk} 必须是 YAML 键值映射。"));
        }

        foreach (var pk in (ReadOnlySpan<string>)["rule-providers", "proxy-providers"]) {
            if (!TryGetNonNull(rootMap, pk, out var pEl)) continue;
            if (pEl.ValueKind != JK.Object)
                throw new InvalidDataException(Err($"{pk} must be a YAML mapping.", $"{pk} 必须是 YAML 键值映射。"));
            foreach (var pp in pEl.EnumerateObject())
                if (string.IsNullOrWhiteSpace(pp.Name) || pp.Value.ValueKind != JK.Object)
                    throw new InvalidDataException(Err(
                        $"{pk} entry '{pp.Name}' must be a YAML mapping.",
                        $"{pk} 项 “{pp.Name}” 必须是 YAML 键值映射。"));
        }
    }

    public static (HydratedSubscription Profile, ProfileMergeOverlay? Overlay) ApplyProfileMergeLayers(
        HydratedSubscription baseProfile, string? globalMergeYaml, string? profileOverrideYaml,
        bool isEn = true, bool strictReferenceValidation = false,
        JsonDocument? preParsedGlobalDoc = null, JsonDocument? preParsedProfileDoc = null) {
        ArgumentNullException.ThrowIfNull(baseProfile);
        var hasGlobal = preParsedGlobalDoc != null || !string.IsNullOrWhiteSpace(globalMergeYaml);
        var hasProfile = preParsedProfileDoc != null || !string.IsNullOrWhiteSpace(profileOverrideYaml);
        if (!hasGlobal && !hasProfile) return (baseProfile, null);

        JsonDocument? ownedGlobalDoc = null;
        JsonDocument? ownedProfileDoc = null;
        try {
            var globalDoc = preParsedGlobalDoc;
            if (globalDoc == null && !string.IsNullOrWhiteSpace(globalMergeYaml)) {
                (_, ownedGlobalDoc) = ParseAndValidateProfileMergeYaml(
                    globalMergeYaml, isEn,
                    "Global profile merge YAML exceeds the 512 KB size limit.",
                    "全局配置覆写 YAML 大小超过 512 KB 限制。",
                    "global profile merge YAML", "全局配置覆写");
                globalDoc = ownedGlobalDoc;
            }
            var profileDoc = preParsedProfileDoc;
            if (profileDoc == null && !string.IsNullOrWhiteSpace(profileOverrideYaml)) {
                (_, ownedProfileDoc) = ParseAndValidateProfileMergeYaml(
                    profileOverrideYaml, isEn,
                    "Profile override YAML exceeds the 512 KB size limit.",
                    "单配置覆写 YAML 大小超过 512 KB 限制。",
                    "profile override YAML", "单配置覆写");
                profileDoc = ownedProfileDoc;
            }
            if (globalDoc == null && profileDoc == null) return (baseProfile, null);

            var merged = baseProfile.ShallowCopy(includeRaw: false);
            var proxyProvidersCloned = false;
            var ruleProvidersCloned = false;
            var hostsCloned = false;
            JsonElement? mergedDns = null;
            JsonElement? mergedSniffer = null;
            Dictionary<string, List<string>>? overrideHosts = null;
            List<string> overridePrependRules = [];
            List<string> overrideAppendRules = [];
            HashSet<string> overrideGroupNames = new(OrdCmp);
            List<string> addedRulesForValidation = [];
            List<PolicyGroup> addedGroupsForValidation = [];

            void ApplyLayer(JsonElement root) {
                Dictionary<string, JsonElement> map = new(CiCmp);
                foreach (var (k, v) in DedupeJsonProps(root)) map[k.Trim()] = v;

                // 1. Proxies: proxies (replace), prepend-proxies, append-proxies
                if (TryGetNonNull(map, "proxies", out var repProxEl) && repProxEl.ValueKind == JK.Array) {
                    merged.Nodes = ParseOverrideProxies(repProxEl);
                }
                if (TryGetNonNull(map, "prepend-proxies", out var preProxEl) && preProxEl.ValueKind == JK.Array) {
                    var pre = ParseOverrideProxies(preProxEl);
                    if (pre.Count > 0) {
                        HashSet<string> names = new(pre.Select(static n => n.Name), OrdCmp);
                        merged.Nodes = [.. pre, .. merged.Nodes.Where(n => !names.Contains(n.Name))];
                    }
                }
                if (TryGetNonNull(map, "append-proxies", out var appProxEl) && appProxEl.ValueKind == JK.Array) {
                    var app = ParseOverrideProxies(appProxEl);
                    if (app.Count > 0) {
                        HashSet<string> names = new(app.Select(static n => n.Name), OrdCmp);
                        merged.Nodes = [.. merged.Nodes.Where(n => !names.Contains(n.Name)), .. app];
                    }
                }

                // 2. Proxy providers (recursive map merge)
                if (TryGetObj(map, "proxy-providers") is { } ppEl) {
                    if (!proxyProvidersCloned) {
                        merged.ClashProxyProviders = ModelCloneHelpers.CloneDict(merged.ClashProxyProviders, static v => new(v, OrdCmp));
                        proxyProvidersCloned = true;
                    }
                    foreach (var (pk, pv) in DedupeJsonProps(ppEl)) {
                        var name = pk.Trim();
                        if (string.IsNullOrWhiteSpace(name) || pv.ValueKind != JK.Object) continue;
                        if (merged.ClashProxyProviders.TryGetValue(name, out var existingDict)) {
                            merged.ClashProxyProviders[name] = DeepMergeJsonDict(existingDict, pv);
                        } else {
                            merged.ClashProxyProviders[name] = CloneObjectToDict(pv);
                        }
                    }
                    merged.ClashProxyProviders = ProxyProviderValidator.NormalizeProxyProviders(merged.ClashProxyProviders);
                }

                // 3. Proxy groups: proxy-groups (replace), prepend-proxy-groups, append-proxy-groups
                if (TryGetNonNull(map, "proxy-groups", out var repGrpEl) && repGrpEl.ValueKind == JK.Array) {
                    var rep = ParseOverrideGroups(repGrpEl);
                    merged.PolicyGroups = rep;
                    foreach (var g in rep) { overrideGroupNames.Add(g.Name); addedGroupsForValidation.Add(g); }
                }
                if (TryGetNonNull(map, "prepend-proxy-groups", out var preGrpEl) && preGrpEl.ValueKind == JK.Array) {
                    var pre = ParseOverrideGroups(preGrpEl);
                    if (pre.Count > 0) {
                        HashSet<string> names = new(pre.Select(static g => g.Name), OrdCmp);
                        merged.PolicyGroups = [.. pre, .. merged.PolicyGroups.Where(g => !names.Contains(g.Name))];
                        foreach (var g in pre) { overrideGroupNames.Add(g.Name); addedGroupsForValidation.Add(g); }
                    }
                }
                if (TryGetNonNull(map, "append-proxy-groups", out var appGrpEl) && appGrpEl.ValueKind == JK.Array) {
                    var app = ParseOverrideGroups(appGrpEl);
                    if (app.Count > 0) {
                        HashSet<string> names = new(app.Select(static g => g.Name), OrdCmp);
                        merged.PolicyGroups = [.. merged.PolicyGroups.Where(g => !names.Contains(g.Name)), .. app];
                        foreach (var g in app) { overrideGroupNames.Add(g.Name); addedGroupsForValidation.Add(g); }
                    }
                }

                // 4. Rule providers (recursive map merge)
                if (TryGetObj(map, "rule-providers") is { } rpEl) {
                    if (!ruleProvidersCloned) {
                        merged.ClashRuleProviders = ModelCloneHelpers.CloneDict(merged.ClashRuleProviders, static v => v.Clone());
                        ruleProvidersCloned = true;
                    }
                    foreach (var (rk, rv) in DedupeJsonProps(rpEl)) {
                        var name = rk.Trim();
                        if (string.IsNullOrWhiteSpace(name) || rv.ValueKind != JK.Object) continue;
                        merged.ClashRuleProviders.TryGetValue(name, out var existing);
                        merged.ClashRuleProviders[name] = ClashYamlParser.ParseRuleProviderFromElement(rv, existing);
                    }
                }

                // 5. Rules: rules (replace), prepend-rules, append-rules
                if (TryGetNonNull(map, "rules", out var repRulesEl) && repRulesEl.ValueKind == JK.Array) {
                    var rep = ExtractNonEmptyStringList(repRulesEl);
                    merged.ClashRules = [.. rep];
                    addedRulesForValidation.AddRange(rep);
                }
                if (TryGetNonNull(map, "prepend-rules", out var preRulesEl) && preRulesEl.ValueKind == JK.Array) {
                    var pre = ExtractNonEmptyStringList(preRulesEl);
                    if (pre.Count > 0) {
                        merged.ClashRules = [.. pre, .. merged.ClashRules];
                        overridePrependRules = [.. pre, .. overridePrependRules];
                        addedRulesForValidation.AddRange(pre);
                    }
                }
                if (TryGetNonNull(map, "append-rules", out var appRulesEl) && appRulesEl.ValueKind == JK.Array) {
                    var app = ExtractNonEmptyStringList(appRulesEl);
                    if (app.Count > 0) {
                        merged.ClashRules = [.. merged.ClashRules, .. app];
                        overrideAppendRules.AddRange(app);
                        addedRulesForValidation.AddRange(app);
                    }
                }

                // 6. Hosts (recursive / key-level map merge)
                if (TryGetObj(map, "hosts") is { } hEl) {
                    if (!hostsCloned) {
                        merged.ClashHosts = ModelCloneHelpers.CloneStringListDict(merged.ClashHosts);
                        hostsCloned = true;
                    }
                    overrideHosts ??= new(CiCmp);
                    foreach (var (hk, hv) in DedupeJsonProps(hEl)) {
                        if (CleanToken(hk, 512) is not { } ck) continue;
                        List<string>? vals = hv.ValueKind == JK.String && CleanToken(hv.GetString(), 1024) is { } sv ? [sv]
                            : hv.ValueKind == JK.Array && ExtractNonEmptyStringList(hv) is { Count: > 0 } lv ? lv : null;
                        if (vals == null) continue;
                        overrideHosts[ck] = vals;
                        merged.ClashHosts[ck] = vals;
                    }
                }

                // 7. DNS (recursive map merge)
                if (TryGetObj(map, "dns") is { } dnsEl) {
                    mergedDns = mergedDns.HasValue ? DeepMergeJsonObjects(mergedDns.Value, dnsEl) : dnsEl.Clone();
                }

                // 8. Sniffer (recursive map merge)
                if (TryGetObj(map, "sniffer") is { } snifferEl) {
                    mergedSniffer = mergedSniffer.HasValue
                        ? DeepMergeJsonObjects(mergedSniffer.Value, snifferEl)
                        : snifferEl.Clone();
                }
            }

            if (globalDoc != null) ApplyLayer(globalDoc.RootElement);
            if (profileDoc != null) ApplyLayer(profileDoc.RootElement);

            if (strictReferenceValidation) {
                ValidateMergedOverrideReferences(merged, addedRulesForValidation, addedGroupsForValidation, isEn);
            }

            var overlay = new ProfileMergeOverlay {
                Dns = mergedDns,
                Sniffer = mergedSniffer,
                Hosts = overrideHosts is { Count: > 0 } ? overrideHosts : null,
                PrependRules = overridePrependRules.Count > 0 ? overridePrependRules : null,
                AppendRules = overrideAppendRules.Count > 0 ? overrideAppendRules : null,
                OverrideGroupNames = overrideGroupNames.Count > 0 ? overrideGroupNames : null
            };
            return (merged, overlay);
        } finally {
            ownedGlobalDoc?.Dispose();
            ownedProfileDoc?.Dispose();
        }
    }

    private static List<ProxyNode> ParseOverrideProxies(JsonElement arr) {
        List<ProxyNode> list = new(arr.GetArrayLength());
        foreach (var item in arr.EnumerateArray()) {
            if (item.ValueKind != JK.Object) continue;
            if (ClashYamlParser.HydrateProxyNode(item, null) is { } node && !string.IsNullOrWhiteSpace(node.Name)) {
                if (node.RawProxy != null) {
                    Dictionary<string, JsonElement> cloned = new(node.RawProxy.Count, OrdCmp);
                    foreach (var (k, v) in node.RawProxy) cloned[k] = v.Clone();
                    node.RawProxy = cloned;
                }
                if (node.PluginOpts != null) {
                    Dictionary<string, JsonElement> cloned = new(node.PluginOpts.Count, OrdCmp);
                    foreach (var (k, v) in node.PluginOpts) cloned[k] = v.Clone();
                    node.PluginOpts = cloned;
                }
                list.Add(node);
            }
        }
        return list;
    }

    private static List<PolicyGroup> ParseOverrideGroups(JsonElement arr) {
        List<PolicyGroup> list = new(arr.GetArrayLength());
        foreach (var item in arr.EnumerateArray()) {
            if (item.ValueKind != JK.Object) continue;
            var g = ClashYamlParser.ParsePolicyGroupFromElement(item);
            if (!string.IsNullOrWhiteSpace(g.Name)) list.Add(g);
        }
        return list;
    }

    private static void ValidateMergedOverrideReferences(
        HydratedSubscription merged, List<string> addedRules, List<PolicyGroup> addedGroups, bool isEn) {
        string Err(string en, string zh) => isEn ? en : zh;
        HashSet<string> validTargets = new(BuiltinRuleTargets, CiCmp);
        foreach (var n in merged.Nodes) if (!string.IsNullOrWhiteSpace(n?.Name)) validTargets.Add(n.Name);
        foreach (var g in merged.PolicyGroups) if (!string.IsNullOrWhiteSpace(g?.Name)) validTargets.Add(g.Name);
        HashSet<string> validRuleProvs = new(merged.ClashRuleProviders.Keys, OrdCmp);
        HashSet<string> validProxyProvs = new(merged.ClashProxyProviders.Keys, OrdCmp);

        foreach (var g in addedGroups) {
            foreach (var m in g.Members) {
                var trimmed = m.Trim();
                if (trimmed.Length > 0 && !validTargets.Contains(trimmed))
                    throw new InvalidDataException(Err(
                        $"Proxy group '{g.Name}' references unknown proxy or group '{trimmed}'.",
                        $"策略组「{g.Name}」引用了不存在的节点或策略组 “{trimmed}”。"));
            }
            if (g.Providers != null) {
                foreach (var p in g.Providers) {
                    var trimmed = p.Trim();
                    if (trimmed.Length > 0 && !validProxyProvs.Contains(trimmed))
                        throw new InvalidDataException(Err(
                            $"Proxy group '{g.Name}' references unknown proxy-provider '{trimmed}'.",
                            $"策略组「{g.Name}」引用了不存在的代理集 “{trimmed}”。"));
                }
            }
            var hasDynamic = g.IncludeAll == true || g.IncludeAllProxies == true || g.IncludeAllProviders == true;
            if (!hasDynamic && g.Members.Count == 0 && (g.Providers == null || g.Providers.Count == 0))
                throw new InvalidDataException(Err(
                    $"Proxy group '{g.Name}' must define at least one proxy, provider, or include-all option.",
                    $"策略组「{g.Name}」至少需要包含一个节点、代理集或 include-all 选项。"));
        }

        foreach (var rawRule in addedRules) {
            if (!ProxyProtocolCatalog.TrySplitClashRule(rawRule, out var type, out var payload, out var target, out _))
                throw new InvalidDataException(Err(
                    $"Invalid rule syntax: '{rawRule}'.",
                    $"无效的规则语法：“{rawRule}”。"));
            var trimmedTarget = target.Trim();
            if (trimmedTarget.Length == 0 || !validTargets.Contains(trimmedTarget))
                throw new InvalidDataException(Err(
                    $"Rule '{rawRule}' references unknown proxy or proxy-group '{trimmedTarget}'.",
                    $"规则 “{rawRule}” 引用了不存在的节点或策略组 “{trimmedTarget}”。"));
            if (EqI(type, "RULE-SET") && !validRuleProvs.Contains(payload.Trim()))
                throw new InvalidDataException(Err(
                    $"Rule '{rawRule}' references unknown rule-provider '{payload.Trim()}'.",
                    $"规则 “{rawRule}” 引用了不存在的规则集 “{payload.Trim()}”。"));
        }
    }

    internal static JsonElement DeepMergeJsonObjects(JsonElement baseObj, JsonElement overrideObj) {
        using var buf = new PooledBufferWriter<byte>(2048);
        using (var w = new Utf8JsonWriter(buf)) {
            WriteMergedJsonObject(w, baseObj, overrideObj, 0);
        }
        using var doc = JsonDocument.Parse(buf.WrittenMemory);
        return doc.RootElement.Clone();
    }

    private static void WriteMergedJsonObject(Utf8JsonWriter w, JsonElement baseObj, JsonElement overrideObj, int depth) {
        if (depth > 24) {
            overrideObj.WriteTo(w);
            return;
        }
        var baseProps = DedupeJsonProps(baseObj);
        var ovProps = DedupeJsonProps(overrideObj);
        Dictionary<string, JsonElement> ovMap = new(ovProps.Count, CiCmp);
        foreach (var (k, v) in ovProps) ovMap[k] = v;
        HashSet<string> emitted = new(baseProps.Count + ovProps.Count, CiCmp);

        w.WriteStartObject();
        foreach (var (bk, bv) in baseProps) {
            emitted.Add(bk);
            w.WritePropertyName(bk);
            if (ovMap.TryGetValue(bk, out var ov)) {
                if (bv.ValueKind == JK.Object && ov.ValueKind == JK.Object)
                    WriteMergedJsonObject(w, bv, ov, depth + 1);
                else
                    ov.WriteTo(w);
            } else {
                bv.WriteTo(w);
            }
        }
        foreach (var (ok, ov) in ovProps) {
            if (!emitted.Add(ok)) continue;
            w.WritePropertyName(ok);
            ov.WriteTo(w);
        }
        w.WriteEndObject();
    }

    private static Dictionary<string, JsonElement> CloneObjectToDict(JsonElement obj) {
        Dictionary<string, JsonElement> dict = new(OrdCmp);
        foreach (var (k, v) in DedupeJsonProps(obj)) dict[k] = v.Clone();
        return dict;
    }

    private static Dictionary<string, JsonElement> DeepMergeJsonDict(
        Dictionary<string, JsonElement> baseDict, JsonElement overrideObj) {
        using var buf = new PooledBufferWriter<byte>(1024);
        using (var w = new Utf8JsonWriter(buf)) {
            w.WriteStartObject();
            foreach (var (k, v) in baseDict) {
                w.WritePropertyName(k);
                v.WriteTo(w);
            }
            w.WriteEndObject();
        }
        using var baseDoc = JsonDocument.Parse(buf.WrittenMemory);
        var mergedEl = DeepMergeJsonObjects(baseDoc.RootElement, overrideObj);
        return CloneObjectToDict(mergedEl);
    }
}
