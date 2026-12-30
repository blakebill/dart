using System.Collections.Frozen;
using System.Runtime.CompilerServices;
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

internal sealed class ParsedProfileMergeLayer {
    public List<ProxyNode>? ReplaceProxies { get; init; }
    public List<ProxyNode>? PrependProxies { get; init; }
    public List<ProxyNode>? AppendProxies { get; init; }
    public List<PolicyGroup>? ReplaceProxyGroups { get; init; }
    public List<PolicyGroup>? PrependProxyGroups { get; init; }
    public List<PolicyGroup>? AppendProxyGroups { get; init; }
    public List<string>? ReplaceRules { get; init; }
    public List<string>? PrependRules { get; init; }
    public List<string>? AppendRules { get; init; }
    public Dictionary<string, List<string>>? Hosts { get; init; }
    public JsonElement? Dns { get; init; }
    public JsonElement? Sniffer { get; init; }
    public JsonElement? ProxyProviders { get; init; }
    public JsonElement? RuleProviders { get; init; }
}

public static partial class CoreConfigBuilder {
    private sealed record CachedProfileMergeLayer(string RawYaml, ParsedProfileMergeLayer? Layer);
    private static CachedProfileMergeLayer? _cachedGlobalProfileMerge;
    private static CachedProfileMergeLayer? _cachedProfileOverrideMerge;
    private static readonly ConditionalWeakTable<JsonDocument, ParsedProfileMergeLayer> PreParsedProfileMergeLayers = new();

    internal static void ClearProfileMergeLayerCachesForTest() {
        Volatile.Write(ref _cachedGlobalProfileMerge, null);
        Volatile.Write(ref _cachedProfileOverrideMerge, null);
    }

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
            var layer = ValidateAndCompileProfileMergeLayer(doc.RootElement, isEn);
            PreParsedProfileMergeLayers.AddOrUpdate(doc, layer);
            return (normalized, doc);
        } catch {
            doc.Dispose();
            throw;
        }
    }

    private static ParsedProfileMergeLayer? GetOrParseProfileMergeLayer(
        ref CachedProfileMergeLayer? cacheSlot, string rawYaml, bool isEn,
        string sizeLimitEn, string sizeLimitZh, string labelEn, string labelZh) {
        var cached = Volatile.Read(ref cacheSlot);
        if (cached != null && Eq(cached.RawYaml, rawYaml)) return cached.Layer;

        var normalized = SubscriptionService.NormalizeEditorLineEndings(rawYaml).Trim();
        if (normalized.Length == 0) {
            Volatile.Write(ref cacheSlot, new CachedProfileMergeLayer(rawYaml, null));
            return null;
        }
        string Err(string en, string zh) => isEn ? en : zh;
        if (normalized.Length > MaxMainConfigYamlChars)
            throw new InvalidDataException(Err(sizeLimitEn, sizeLimitZh));

        ParsedProfileMergeLayer? layer;
        using (var doc = ParseRestrictedYamlToJsonDoc(normalized, isEn, labelEn, labelZh, allowEmptyDocument: true)) {
            layer = doc != null ? ValidateAndCompileProfileMergeLayer(doc.RootElement, isEn) : null;
        }
        Volatile.Write(ref cacheSlot, new CachedProfileMergeLayer(rawYaml, layer));
        return layer;
    }

    private static ParsedProfileMergeLayer ResolvePreParsedProfileMergeLayer(JsonDocument doc) =>
        PreParsedProfileMergeLayers.TryGetValue(doc, out var compiled)
            ? compiled
            : CompileUnvalidatedProfileMergeLayer(doc.RootElement);

    private static ParsedProfileMergeLayer ValidateAndCompileProfileMergeLayer(JsonElement root, bool isEn) {
        string Err(string en, string zh) => isEn ? en : zh;
        var rootMap = BuildValidatedRootMap(
            root, isEn, "override YAML", "覆写配置", rejectManagedSections: false);

        ValidateRuleStringLists(rootMap, isEn);

        List<ProxyNode>? prependProxies = null;
        List<ProxyNode>? replaceProxies = null;
        List<ProxyNode>? appendProxies = null;
        foreach (var pk in (ReadOnlySpan<string>)["prepend-proxies", "proxies", "append-proxies"]) {
            if (!TryGetNonNull(rootMap, pk, out var pEl)) continue;
            if (pEl.ValueKind != JK.Array)
                throw new InvalidDataException(Err($"{pk} must be a YAML sequence of proxy mappings.",
                    $"{pk} 必须是节点映射对象列表。"));
            List<ProxyNode> list = new(pEl.GetArrayLength());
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
                list.Add(DetachProxyNodeJson(hydrated));
            }
            if (pk == "proxies") replaceProxies = list;
            else if (pk == "prepend-proxies" && list.Count > 0) prependProxies = list;
            else if (pk == "append-proxies" && list.Count > 0) appendProxies = list;
        }

        List<PolicyGroup>? prependGroups = null;
        List<PolicyGroup>? replaceGroups = null;
        List<PolicyGroup>? appendGroups = null;
        foreach (var gk in (ReadOnlySpan<string>)["prepend-proxy-groups", "proxy-groups", "append-proxy-groups"]) {
            if (!TryGetNonNull(rootMap, gk, out var gEl)) continue;
            if (gEl.ValueKind != JK.Array)
                throw new InvalidDataException(Err($"{gk} must be a YAML sequence of proxy-group mappings.",
                    $"{gk} 必须是策略组映射对象列表。"));
            List<PolicyGroup> list = new(gEl.GetArrayLength());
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
                var group = ClashYamlParser.ParsePolicyGroupFromElement(item);
                if (!string.IsNullOrWhiteSpace(group.Name)) list.Add(group);
            }
            if (gk == "proxy-groups") replaceGroups = list;
            else if (gk == "prepend-proxy-groups" && list.Count > 0) prependGroups = list;
            else if (gk == "append-proxy-groups" && list.Count > 0) appendGroups = list;
        }

        ValidateHostsMapping(rootMap, isEn);
        ValidateRootMappingSections(rootMap, isEn, ["dns", "sniffer"]);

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

        return BuildCompiledLayerFromMap(rootMap, replaceProxies, prependProxies, appendProxies, replaceGroups, prependGroups, appendGroups);
    }

    private static ParsedProfileMergeLayer CompileUnvalidatedProfileMergeLayer(JsonElement root) {
        Dictionary<string, JsonElement> map = new(CiCmp);
        foreach (var (k, v) in DedupeJsonProps(root)) map[k.Trim()] = v;

        List<ProxyNode>? replaceProxies = TryGetNonNull(map, "proxies", out var repProxEl) && repProxEl.ValueKind == JK.Array
            ? ParseOverrideProxies(repProxEl) : null;
        List<ProxyNode>? prependProxies = TryGetNonNull(map, "prepend-proxies", out var preProxEl) && preProxEl.ValueKind == JK.Array
            && ParseOverrideProxies(preProxEl) is { Count: > 0 } preP ? preP : null;
        List<ProxyNode>? appendProxies = TryGetNonNull(map, "append-proxies", out var appProxEl) && appProxEl.ValueKind == JK.Array
            && ParseOverrideProxies(appProxEl) is { Count: > 0 } appP ? appP : null;

        List<PolicyGroup>? replaceGroups = TryGetNonNull(map, "proxy-groups", out var repGrpEl) && repGrpEl.ValueKind == JK.Array
            ? ParseOverrideGroups(repGrpEl) : null;
        List<PolicyGroup>? prependGroups = TryGetNonNull(map, "prepend-proxy-groups", out var preGrpEl) && preGrpEl.ValueKind == JK.Array
            && ParseOverrideGroups(preGrpEl) is { Count: > 0 } preG ? preG : null;
        List<PolicyGroup>? appendGroups = TryGetNonNull(map, "append-proxy-groups", out var appGrpEl) && appGrpEl.ValueKind == JK.Array
            && ParseOverrideGroups(appGrpEl) is { Count: > 0 } appG ? appG : null;

        return BuildCompiledLayerFromMap(map, replaceProxies, prependProxies, appendProxies, replaceGroups, prependGroups, appendGroups);
    }

    private static ParsedProfileMergeLayer BuildCompiledLayerFromMap(
        Dictionary<string, JsonElement> map,
        List<ProxyNode>? replaceProxies, List<ProxyNode>? prependProxies, List<ProxyNode>? appendProxies,
        List<PolicyGroup>? replaceGroups, List<PolicyGroup>? prependGroups, List<PolicyGroup>? appendGroups) {
        List<string>? replaceRules = TryGetNonNull(map, "rules", out var repRulesEl) && repRulesEl.ValueKind == JK.Array
            ? ExtractNonEmptyStringList(repRulesEl) : null;
        List<string>? prependRules = TryGetNonNull(map, "prepend-rules", out var preRulesEl) && preRulesEl.ValueKind == JK.Array
            && ExtractNonEmptyStringList(preRulesEl) is { Count: > 0 } preR ? preR : null;
        List<string>? appendRules = TryGetNonNull(map, "append-rules", out var appRulesEl) && appRulesEl.ValueKind == JK.Array
            && ExtractNonEmptyStringList(appRulesEl) is { Count: > 0 } appR ? appR : null;

        Dictionary<string, List<string>>? hosts = null;
        if (TryGetObj(map, "hosts") is { } hEl) {
            foreach (var (hk, hv) in DedupeJsonProps(hEl)) {
                if (CleanToken(hk, 512) is not { } ck) continue;
                List<string>? vals = hv.ValueKind == JK.String && CleanToken(hv.GetString(), 1024) is { } sv ? [sv]
                    : hv.ValueKind == JK.Array && ExtractNonEmptyStringList(hv) is { Count: > 0 } lv ? lv : null;
                if (vals == null) continue;
                (hosts ??= new(CiCmp))[ck] = vals;
            }
        }

        return new ParsedProfileMergeLayer {
            ReplaceProxies = replaceProxies,
            PrependProxies = prependProxies,
            AppendProxies = appendProxies,
            ReplaceProxyGroups = replaceGroups,
            PrependProxyGroups = prependGroups,
            AppendProxyGroups = appendGroups,
            ReplaceRules = replaceRules,
            PrependRules = prependRules,
            AppendRules = appendRules,
            Hosts = hosts,
            Dns = TryGetObj(map, "dns")?.Clone(),
            Sniffer = TryGetObj(map, "sniffer")?.Clone(),
            ProxyProviders = TryGetObj(map, "proxy-providers")?.Clone(),
            RuleProviders = TryGetObj(map, "rule-providers")?.Clone()
        };
    }

    public static (HydratedSubscription Profile, ProfileMergeOverlay? Overlay) ApplyProfileMergeLayers(
        HydratedSubscription baseProfile, string? globalMergeYaml, string? profileOverrideYaml,
        bool isEn = true, bool strictReferenceValidation = false,
        JsonDocument? preParsedGlobalDoc = null, JsonDocument? preParsedProfileDoc = null) {
        ArgumentNullException.ThrowIfNull(baseProfile);
        var hasGlobal = preParsedGlobalDoc != null || !string.IsNullOrWhiteSpace(globalMergeYaml);
        var hasProfile = preParsedProfileDoc != null || !string.IsNullOrWhiteSpace(profileOverrideYaml);
        if (!hasGlobal && !hasProfile) return (baseProfile, null);

        ParsedProfileMergeLayer? globalLayer = preParsedGlobalDoc != null
            ? ResolvePreParsedProfileMergeLayer(preParsedGlobalDoc)
            : !string.IsNullOrWhiteSpace(globalMergeYaml)
                ? GetOrParseProfileMergeLayer(
                    ref _cachedGlobalProfileMerge, globalMergeYaml, isEn,
                    "Global profile merge YAML exceeds the 512 KB size limit.",
                    "全局配置覆写 YAML 大小超过 512 KB 限制。",
                    "global profile merge YAML", "全局配置覆写")
                : null;
        ParsedProfileMergeLayer? profileLayer = preParsedProfileDoc != null
            ? ResolvePreParsedProfileMergeLayer(preParsedProfileDoc)
            : !string.IsNullOrWhiteSpace(profileOverrideYaml)
                ? GetOrParseProfileMergeLayer(
                    ref _cachedProfileOverrideMerge, profileOverrideYaml, isEn,
                    "Profile override YAML exceeds the 512 KB size limit.",
                    "单配置覆写 YAML 大小超过 512 KB 限制。",
                    "profile override YAML", "单配置覆写")
                : null;
        if (globalLayer == null && profileLayer == null) return (baseProfile, null);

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

        void ApplyLayer(ParsedProfileMergeLayer layer) {
            // 1. Proxies: proxies (replace), prepend-proxies, append-proxies
            if (layer.ReplaceProxies != null) {
                merged.Nodes = CloneProxyNodes(layer.ReplaceProxies);
            }
            if (layer.PrependProxies is { Count: > 0 } preRaw) {
                var pre = CloneProxyNodes(preRaw);
                HashSet<string> names = new(pre.Select(static n => n.Name), OrdCmp);
                merged.Nodes = [.. pre, .. merged.Nodes.Where(n => !names.Contains(n.Name))];
            }
            if (layer.AppendProxies is { Count: > 0 } appRaw) {
                var app = CloneProxyNodes(appRaw);
                HashSet<string> names = new(app.Select(static n => n.Name), OrdCmp);
                merged.Nodes = [.. merged.Nodes.Where(n => !names.Contains(n.Name)), .. app];
            }

            // 2. Proxy providers (recursive map merge)
            if (layer.ProxyProviders is { } ppEl) {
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
            if (layer.ReplaceProxyGroups != null) {
                var rep = ClonePolicyGroups(layer.ReplaceProxyGroups);
                merged.PolicyGroups = rep;
                foreach (var g in rep) { overrideGroupNames.Add(g.Name); addedGroupsForValidation.Add(g); }
            }
            if (layer.PrependProxyGroups is { Count: > 0 } preGrpRaw) {
                var pre = ClonePolicyGroups(preGrpRaw);
                HashSet<string> names = new(pre.Select(static g => g.Name), OrdCmp);
                merged.PolicyGroups = [.. pre, .. merged.PolicyGroups.Where(g => !names.Contains(g.Name))];
                foreach (var g in pre) { overrideGroupNames.Add(g.Name); addedGroupsForValidation.Add(g); }
            }
            if (layer.AppendProxyGroups is { Count: > 0 } appGrpRaw) {
                var app = ClonePolicyGroups(appGrpRaw);
                HashSet<string> names = new(app.Select(static g => g.Name), OrdCmp);
                merged.PolicyGroups = [.. merged.PolicyGroups.Where(g => !names.Contains(g.Name)), .. app];
                foreach (var g in app) { overrideGroupNames.Add(g.Name); addedGroupsForValidation.Add(g); }
            }

            // 4. Rule providers (recursive map merge)
            if (layer.RuleProviders is { } rpEl) {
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
            if (layer.ReplaceRules != null) {
                merged.ClashRules = [.. layer.ReplaceRules];
                addedRulesForValidation.AddRange(layer.ReplaceRules);
            }
            if (layer.PrependRules is { Count: > 0 } preRules) {
                merged.ClashRules = [.. preRules, .. merged.ClashRules];
                overridePrependRules = [.. preRules, .. overridePrependRules];
                addedRulesForValidation.AddRange(preRules);
            }
            if (layer.AppendRules is { Count: > 0 } appRules) {
                merged.ClashRules = [.. merged.ClashRules, .. appRules];
                overrideAppendRules.AddRange(appRules);
                addedRulesForValidation.AddRange(appRules);
            }

            // 6. Hosts (recursive / key-level map merge)
            if (layer.Hosts is { Count: > 0 } hosts) {
                if (!hostsCloned) {
                    merged.ClashHosts = ModelCloneHelpers.CloneStringListDict(merged.ClashHosts);
                    hostsCloned = true;
                }
                overrideHosts ??= new(CiCmp);
                foreach (var (ck, vals) in hosts) {
                    overrideHosts[ck] = [.. vals];
                    merged.ClashHosts[ck] = [.. vals];
                }
            }

            // 7. DNS (recursive map merge)
            if (layer.Dns is { } dnsEl) {
                mergedDns = mergedDns.HasValue ? DeepMergeJsonObjects(mergedDns.Value, dnsEl) : dnsEl;
            }

            // 8. Sniffer (recursive map merge)
            if (layer.Sniffer is { } snifferEl) {
                mergedSniffer = mergedSniffer.HasValue
                    ? DeepMergeJsonObjects(mergedSniffer.Value, snifferEl)
                    : snifferEl;
            }
        }

        if (globalLayer != null) ApplyLayer(globalLayer);
        if (profileLayer != null) ApplyLayer(profileLayer);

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
    }

    private static ProxyNode DetachProxyNodeJson(ProxyNode node) {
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
        return node;
    }

    private static List<ProxyNode> CloneProxyNodes(List<ProxyNode> source) {
        List<ProxyNode> list = new(source.Count);
        foreach (var n in source) list.Add(n.Clone());
        return list;
    }

    private static List<PolicyGroup> ClonePolicyGroups(List<PolicyGroup> source) {
        List<PolicyGroup> list = new(source.Count);
        foreach (var g in source) list.Add(g.Clone());
        return list;
    }

    private static List<ProxyNode> ParseOverrideProxies(JsonElement arr) {
        List<ProxyNode> list = new(arr.GetArrayLength());
        foreach (var item in arr.EnumerateArray()) {
            if (item.ValueKind != JK.Object) continue;
            if (ClashYamlParser.HydrateProxyNode(item, null) is { } node && !string.IsNullOrWhiteSpace(node.Name)) {
                list.Add(DetachProxyNodeJson(node));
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
