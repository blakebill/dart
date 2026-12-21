using System.Buffers;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dart.Core.Models;
using Dart.Core.Parsers;
using J = Dart.Core.Serialization.DartJsonContext;
using SC = System.StringComparer;
using static Dart.Core.Models.Rt;

namespace Dart.Core.Storage;

public static class BackupManifestVerifier {
    public const int SectionDigestHexLength = 20;
    public const int ManifestTokenLength = 141;
    private const int MaxAutoUpdateMins = 365 * 24 * 60;
    private static readonly SearchValues<char> HexChars = SearchValues.Create("0123456789abcdefABCDEF");
    private static readonly SearchValues<char> PayloadStemChars =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_-");
    private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

    public static bool IsExactHex(ReadOnlySpan<char> span, int length) =>
        span.Length == length && !span.ContainsAnyExcept(HexChars);

    public static bool TryParse(string? token, out BackupManifest? manifest) {
        manifest = null;
        if (string.IsNullOrWhiteSpace(token)) return false;
        var s = token.AsSpan().Trim();
        if (s.Length != ManifestTokenLength || !s.StartsWith("bm1:", StringComparison.Ordinal)) return false;
        if (!s.Slice(4, 2).SequenceEqual("s=") || s[26] != ';'
            || !s.Slice(27, 2).SequenceEqual("p=") || s[49] != ';'
            || !s.Slice(50, 2).SequenceEqual("n=") || s[72] != ';'
            || !s.Slice(73, 2).SequenceEqual("l=") || s[95] != ';'
            || !s.Slice(96, 2).SequenceEqual("r=") || s[118] != ';'
            || !s.Slice(119, 2).SequenceEqual("f="))
            return false;
        ReadOnlySpan<char> secS = s.Slice(6, 20), secP = s.Slice(29, 20), secN = s.Slice(52, 20),
            secL = s.Slice(75, 20), secR = s.Slice(98, 20), secF = s.Slice(121, 20);
        if (!IsExactHex(secS, 20) || !IsExactHex(secP, 20) || !IsExactHex(secN, 20)
            || !IsExactHex(secL, 20) || !IsExactHex(secR, 20) || !IsExactHex(secF, 20))
            return false;
        manifest = new(
            secS.ToString().ToLowerInvariant(), secP.ToString().ToLowerInvariant(),
            secN.ToString().ToLowerInvariant(), secL.ToString().ToLowerInvariant(),
            secR.ToString().ToLowerInvariant(), secF.ToString().ToLowerInvariant());
        return true;
    }

    public static List<string> GetMismatchedSections(
        BackupManifest expected, BackupManifest actual, bool payloadFilesHealthy = true) {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(actual);
        List<string> bad = [];
        if (!EqIc(expected.Settings, actual.Settings)) bad.Add("settings");
        if (!EqIc(expected.Subscriptions, actual.Subscriptions)) bad.Add("subscriptions");
        if (!EqIc(expected.CustomNodes, actual.CustomNodes)) bad.Add("customNodes");
        if (!EqIc(expected.LocalRules, actual.LocalRules)) bad.Add("localRules");
        if (!EqIc(expected.CustomRuleSets, actual.CustomRuleSets)) bad.Add("customRuleSets");
        if (!payloadFilesHealthy || !EqIc(expected.Files, actual.Files)) bad.Add("files");
        return bad;
    }

    public static BackupManifest ComputeExpectedForSnapshot(BackupData snapshot) {
        ArgumentNullException.ThrowIfNull(snapshot);
        var subs = (snapshot.Subscriptions ?? []).Where(static s => s != null).ToList();
        var effectiveActiveSub = snapshot.ActiveSub != null && subs.Any(s => Eq(s.Id, snapshot.ActiveSub))
            ? snapshot.ActiveSub : subs.FirstOrDefault()?.Id;
        var orderedSubs = subs.OrderBy(static s => s.Id ?? "", SC.Ordinal).ToList();

        var secS = HashSettings(snapshot.Settings, snapshot.Selected, null);

        List<(HydratedSubscription Sub, string Hash, int Nodes, int Provs)> subInfos = new(orderedSubs.Count);
        foreach (var sub in orderedSubs) {
            var norm = NormalizeSubscriptionPayload(
                sub.Nodes, sub.PolicyGroups, sub.ClashRules,
                sub.ClashRuleProviders, sub.ClashProxyProviders, sub.ClashHosts, sub.ClashDns);
            subInfos.Add((sub, Fingerprints.ConfigPayloadFingerprint(norm), norm.Nodes.Count, norm.ClashProxyProviders.Count));
        }

        var wp = new CanonicalWriter("p");
        wp.Str(effectiveActiveSub);
        wp.Int32(subInfos.Count);
        foreach (var (sub, hash, nCount, pCount) in subInfos)
            WriteSubscriptionMetadata(wp, sub, hash, nCount, pCount);
        var secP = wp.Finish20();

        var secN = HashCustomNodes(snapshot.CustomNodes, allowDropInvalid: true);
        var secL = HashLocalRules(snapshot.LocalRules);

        var crsList = (snapshot.CustomRuleSets ?? []).Where(static c => c != null).ToList();
        List<(HydratedCustomRuleSet Crs, int Count, string RulesSha)> crsInfos = new(crsList.Count);
        foreach (var crs in crsList) {
            var normRules = (crs.Rules ?? []).Where(static r => !string.IsNullOrWhiteSpace(r)).ToList();
            crsInfos.Add((crs, normRules.Count, HashRuleList(normRules)));
        }
        var wr = new CanonicalWriter("r");
        wr.Int32(crsInfos.Count);
        foreach (var (crs, count, rSha) in crsInfos)
            WriteCustomRuleSetEntry(wr, crs.Id, crs.Name, crs.Url, "clash", crs.Target,
                crs.Enabled, "inline", crs.AutoUpdateMinutes, count, rSha);
        var secR = wr.Finish20();

        var wf = new CanonicalWriter("f");
        wf.Int32(subInfos.Count);
        foreach (var (sub, hash, _, _) in subInfos) {
            wf.Str(sub.Id ?? "");
            wf.Str(hash);
            var hasRaw = !string.IsNullOrEmpty(sub.Raw);
            wf.Bool(hasRaw);
            wf.Str(hasRaw ? FileUtils.Sha256Hex(sub.Raw!) : "");
        }
        var orderedCrs = crsInfos.OrderBy(static c => c.Crs.Id ?? "", SC.Ordinal).ToList();
        wf.Int32(orderedCrs.Count);
        foreach (var (crs, count, rSha) in orderedCrs) {
            wf.Str(crs.Id ?? "");
            wf.Int32(count);
            wf.Str(rSha);
        }
        return new(secS, secP, secN, secL, secR, wf.Finish20());
    }

    public static BackupStoreVerificationSnapshot ComputeFromStore(AppStore store) {
        ArgumentNullException.ThrowIfNull(store);
        AppStoreIndex? idx;
        if (!File.Exists(store.ConfigPath))
            return new(null, false, false, "config.json is missing.");
        try {
            using var fs = new FileStream(store.ConfigPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            idx = JsonSerializer.Deserialize(fs, J.Default.AppStoreIndex);
        } catch (Exception ex) {
            return new(null, false, false, $"config.json read error: {ex.Message}");
        }
        if (idx == null)
            return new(null, false, false, "config.json is null or empty.");

        var subs = (idx.Subscriptions ?? []).Where(static s => s != null).ToList();
        var customNodes = (idx.CustomNodes ?? []).Where(static n => n != null).ToList();
        var localRules = (idx.LocalRules ?? []).Where(static r => r != null).ToList();
        var crsList = (idx.CustomRuleSets ?? []).Where(static c => c != null).ToList();

        var secS = HashSettings(idx.Settings, idx.Selected, idx.ManagedNodeOverride);

        var orderedSubs = subs.OrderBy(static s => s.Id ?? "", SC.Ordinal).ToList();
        var wp = new CanonicalWriter("p");
        wp.Str(idx.ActiveSub);
        wp.Int32(orderedSubs.Count);
        foreach (var sub in orderedSubs)
            WriteSubscriptionMetadata(wp, sub, (sub.ConfigHash ?? "").Trim().ToLowerInvariant(), sub.NodeCount, sub.ProviderCount);
        var secP = wp.Finish20();

        var secN = HashCustomNodes(customNodes, allowDropInvalid: false);
        var secL = HashLocalRules(localRules);

        var filesHealthy = true;
        string? filesFailDetail = null;
        void MarkUnhealthy(string detail) { filesHealthy = false; filesFailDetail ??= detail; }

        var wf = new CanonicalWriter("f");
        wf.Int32(orderedSubs.Count);
        foreach (var sub in orderedSubs) {
            var sid = sub.Id ?? "";
            if (!TryReadStrictSubscriptionPayload(store.ProfilesDirectory, sub.DataFile, out var payload, out var dataErr)) {
                MarkUnhealthy($"subscription '{sid}' DataFile: {dataErr}");
                wf.Str(sid); wf.Str($"__bad_data__:{dataErr}"); wf.Bool(false); wf.Str("");
                continue;
            }
            var norm = NormalizeSubscriptionPayload(
                payload!.Nodes, payload.PolicyGroups, payload.ClashRules,
                payload.ClashRuleProviders, payload.ClashProxyProviders, payload.ClashHosts, payload.ClashDns);
            var diskHash = Fingerprints.ConfigPayloadFingerprint(norm);
            var metaOk = norm.Nodes.Count == sub.NodeCount
                && norm.ClashProxyProviders.Count == sub.ProviderCount
                && EqIc(diskHash, (sub.ConfigHash ?? "").Trim());
            if (!metaOk) {
                MarkUnhealthy($"subscription '{sid}' DataFile disagrees with index metadata.");
                wf.Str(sid); wf.Str($"__meta_mismatch__:{diskHash}"); wf.Bool(false); wf.Str("");
                continue;
            }
            var hasRaw = false;
            var rawSha = "";
            if (sub.RawFile != null) {
                if (!TryReadStrictRawFile(store.ProfilesDirectory, sub.RawFile, out rawSha, out var rawErr)) {
                    MarkUnhealthy($"subscription '{sid}' RawFile: {rawErr}");
                    wf.Str(sid); wf.Str(diskHash); wf.Bool(false); wf.Str($"__bad_raw__:{rawErr}");
                    continue;
                }
                hasRaw = true;
            }
            wf.Str(sid); wf.Str(diskHash); wf.Bool(hasRaw); wf.Str(rawSha);
        }

        Dictionary<string, (bool Ok, int Count, string RulesSha, string? Err)> crsDisk = new(crsList.Count, SC.Ordinal);
        var wr = new CanonicalWriter("r");
        wr.Int32(crsList.Count);
        foreach (var crs in crsList) {
            var cid = crs.Id ?? "";
            if (!TryReadStrictCrsPayload(store.RemoteRulesDirectory, crs.PayloadFile, out var cPayload, out var crsErr)) {
                MarkUnhealthy($"customRuleSet '{cid}' PayloadFile: {crsErr}");
                crsDisk[cid] = (false, 0, $"__bad_crs__:{crsErr}", crsErr);
                WriteCustomRuleSetEntry(wr, cid, crs.Name, crs.Url, crs.Format, crs.Target,
                    crs.Enabled, crs.Kind, crs.AutoUpdateMinutes, crs.Count, $"__bad_crs__:{crsErr}");
                continue;
            }
            var rules = (cPayload!.Rules ?? []).Where(static r => !string.IsNullOrWhiteSpace(r)).ToList();
            var rSha = HashRuleList(rules);
            if (rules.Count != crs.Count) {
                MarkUnhealthy($"customRuleSet '{cid}' PayloadFile rule count {rules.Count} != index {crs.Count}.");
                crsDisk[cid] = (false, rules.Count, $"__crs_count_mismatch__:{rSha}", "count mismatch");
            } else {
                crsDisk[cid] = (true, rules.Count, rSha, null);
            }
            WriteCustomRuleSetEntry(wr, cid, crs.Name, crs.Url, crs.Format, crs.Target,
                crs.Enabled, crs.Kind, crs.AutoUpdateMinutes, crs.Count, rSha);
        }
        var secR = wr.Finish20();

        var orderedCrs = crsList.OrderBy(static c => c.Id ?? "", SC.Ordinal).ToList();
        wf.Int32(orderedCrs.Count);
        foreach (var crs in orderedCrs) {
            var cid = crs.Id ?? "";
            var info = crsDisk[cid];
            wf.Str(cid);
            wf.Int32(info.Count);
            wf.Str(info.RulesSha);
        }
        if (!filesHealthy) {
            wf.Str("__files_unhealthy__");
            wf.Str(filesFailDetail ?? "unhealthy");
        }
        var manifest = new BackupManifest(secS, secP, secN, secL, secR, wf.Finish20());
        var isTrulyEmpty = filesHealthy && subs.Count == 0 && customNodes.Count == 0
            && localRules.Count == 0 && crsList.Count == 0;
        return new(manifest, isTrulyEmpty, filesHealthy, filesFailDetail);
    }

    private static bool IsValidPayloadFileName(string? name, string expectedExt) {
        var dot = name?.LastIndexOf('.') ?? -1;
        if (dot is < 1 or > 180) return false;
        return name!.AsSpan(dot + 1).Equals(expectedExt, StringComparison.Ordinal)
            && !name.AsSpan(0, dot).ContainsAnyExcept(PayloadStemChars);
    }

    private static bool TryReadStrictSubscriptionPayload(
        string dir, string? fileName, out SubscriptionPayload? payload, out string? error) {
        payload = null; error = null;
        if (!IsValidPayloadFileName(fileName, "json")) { error = "invalid or missing DataFile name"; return false; }
        var path = Path.Combine(dir, fileName!);
        if (!File.Exists(path)) { error = "DataFile missing on disk"; return false; }
        try {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            payload = JsonSerializer.Deserialize(fs, J.Default.SubscriptionPayload);
            if (payload == null) { error = "DataFile deserialized to null"; return false; }
            return true;
        } catch (Exception ex) { error = ex.Message; return false; }
    }

    private static bool TryReadStrictRawFile(string dir, string? fileName, out string sha256, out string? error) {
        sha256 = ""; error = null;
        if (!IsValidPayloadFileName(fileName, "raw")) { error = "invalid RawFile name"; return false; }
        var path = Path.Combine(dir, fileName!);
        if (!File.Exists(path)) { error = "RawFile missing on disk"; return false; }
        try {
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length == 0) { error = "RawFile is empty"; return false; }
            _ = StrictUtf8.GetString(bytes);
            sha256 = FileUtils.Sha256Hex(bytes);
            return true;
        } catch (Exception ex) { error = ex.Message; return false; }
    }

    private static bool TryReadStrictCrsPayload(
        string dir, string? fileName, out CustomRuleSetPayload? payload, out string? error) {
        payload = null; error = null;
        if (!IsValidPayloadFileName(fileName, "json")) { error = "invalid or missing PayloadFile name"; return false; }
        var path = Path.Combine(dir, fileName!);
        if (!File.Exists(path)) { error = "PayloadFile missing on disk"; return false; }
        try {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            payload = JsonSerializer.Deserialize(fs, J.Default.CustomRuleSetPayload);
            if (payload == null) { error = "PayloadFile deserialized to null"; return false; }
            return true;
        } catch (Exception ex) { error = ex.Message; return false; }
    }

    private static SubscriptionPayload NormalizeSubscriptionPayload(
        List<ProxyNode>? nodes, List<PolicyGroup>? groups, List<string>? rules,
        Dictionary<string, RuleProviderDef>? ruleProvs, Dictionary<string, Dictionary<string, JsonElement>>? proxyProvs,
        Dictionary<string, List<string>>? hosts, ProfileDnsConfig? dns) {
        Dictionary<string, List<string>> cleanHosts = new(SC.Ordinal);
        if (hosts != null)
            foreach (var (k, v) in hosts)
                if (!string.IsNullOrWhiteSpace(k) && v?.Where(static x => !string.IsNullOrWhiteSpace(x))
                    .Select(static x => x.Trim()).ToList() is { Count: > 0 } c)
                    cleanHosts[k.Trim()] = c;
        return new() {
            Nodes = [.. (nodes ?? []).OfType<ProxyNode>()],
            PolicyGroups = [.. (groups ?? []).OfType<PolicyGroup>()],
            ClashRules = [.. (rules ?? []).Where(static r => !string.IsNullOrWhiteSpace(r))],
            ClashRuleProviders = ModelCloneHelpers.CloneDict(ruleProvs, static v => v),
            ClashProxyProviders = ProxyProviderValidator.NormalizeProxyProviders(proxyProvs),
            ClashHosts = cleanHosts,
            ClashDns = dns,
            DnsChecked = false,
            DnsSchemaVersion = 0
        };
    }

    private static string HashSettings(AppSettings? rawSettings, string? selectedNode, ManagedNodeOverride? nodeOverride) {
        var s = (rawSettings ?? new AppSettings()).Clone();
        AppStore.RepairSettings(s);
        var w = new CanonicalWriter("s");
        w.Int32(s.MixedPort); w.Int32(s.ClashApiPort); w.Bool(s.EnableTun);
        w.Bool(s.TunStrictRoute); w.Bool(s.TunAutoRoute); w.Bool(s.TunAutoDetectInterface);
        w.Bool(s.TunDnsHijack); w.Str(s.TunDnsMode); w.Bool(s.TunBypassLan);
        w.Str(s.TunStack); w.Int32(s.TunMtu);
        w.StrList(s.TunBypassCidrs); w.StrList(s.TunBypassProcesses); w.StrList(s.TunBypassDomains);
        w.Str(s.LogLevel); w.Bool(s.AutoSetSystemProxy); w.Bool(s.AutoLaunch); w.Bool(s.SilentStart);
        w.Bool(s.Notifications); w.Bool(s.EnableIpv6); w.Bool(s.BlockQuic);
        w.Bool(s.UseProfileDns); w.Bool(s.EnableDnsOverride);
        w.Str(s.DnsRemote); w.Str(s.DnsLocal); w.Str(s.DnsStrategy);
        w.Str(s.Language); w.Str(s.Theme); w.Str(s.ClashMode);
        w.Bool(s.UseBuiltinRules); w.Str(s.TestUrl); w.Str(s.SmartMode);
        w.StrList(s.SmartRegions); w.StrDict(s.RuleOverrides); w.StrDict(s.RuleGroupSelections);
        w.Str(selectedNode);
        if (nodeOverride != null && (HasText(nodeOverride.Name) || HasText(nodeOverride.ProfileId))) {
            w.Bool(true);
            w.Str(nodeOverride.Name?.Trim() ?? "");
            w.Str(nodeOverride.ProfileId?.Trim() ?? "");
            w.Str(HasText(nodeOverride.Group) ? nodeOverride.Group.Trim() : AppConstants.SmartGroup);
        } else w.Bool(false);
        return w.Finish20();
    }

    private static void WriteSubscriptionMetadata(
        CanonicalWriter w, SubscriptionMetadata sub, string configHash, int nodeCount, int providerCount) {
        w.Str(sub.Id ?? ""); w.Str(sub.Name ?? ""); w.Str(sub.Url ?? "");
        w.Int32(sub.AutoUpdateMinutes); w.Bool(sub.UpdateViaProxy); w.Str(sub.Format ?? "");
        w.Str(configHash); w.Int32(nodeCount); w.Int32(providerCount);
        var fb = AppStore.SanitizeFallbackNodes(sub.FallbackNodes);
        w.Int32(fb?.Count ?? 0);
        if (fb != null) foreach (var f in fb) { w.Str(f.Name); w.Str(f.Fingerprint); }
        if (sub.UserInfo is { } u) {
            w.Bool(true); w.NullableInt64(u.Upload); w.NullableInt64(u.Download);
            w.NullableInt64(u.Total); w.NullableInt64(u.Expire);
        } else w.Bool(false);
    }

    private static string HashCustomNodes(IEnumerable<CustomNodeRecord>? rawNodes, bool allowDropInvalid) {
        var w = new CanonicalWriter("n");
        if (allowDropInvalid) {
            var norm = AppStore.SanitizeCustomNodes(rawNodes);
            w.Int32(norm.Count);
            foreach (var c in norm) {
                w.Str(c.Id); w.Bool(c.Enabled); w.Str(c.Node.Name); w.Str(Fingerprints.NodeFingerprint(c.Node));
            }
            return w.Finish20();
        }
        var items = (rawNodes ?? []).Where(static c => c != null).ToList();
        w.Int32(items.Count);
        foreach (var item in items) {
            try {
                var c = AppStore.ValidateAndNormalizeCustomNode(item);
                w.Str(c.Id); w.Bool(c.Enabled); w.Str(c.Node.Name); w.Str(Fingerprints.NodeFingerprint(c.Node));
            } catch {
                w.Str("__invalid_custom_node__"); w.Str(item.Id); w.Bool(item.Enabled); w.Str(item.Node?.Name);
            }
        }
        return w.Finish20();
    }

    private static string HashLocalRules(IEnumerable<LocalRuleRecord>? rawRules) {
        var items = (rawRules ?? []).Where(static r => r != null).ToList();
        var w = new CanonicalWriter("l");
        w.Int32(items.Count);
        foreach (var item in items) {
            try {
                var r = LocalRulesEngine.ValidateAndNormalize(item);
                w.Str(r.Id); w.Str(r.Name); w.Str(r.Mode); w.Str(r.MatchType); w.Str(r.Target);
                w.Bool(r.Enabled); w.StrList(r.Values); w.StrList(r.Rules);
            } catch {
                w.Str("__invalid_local_rule__"); w.Str(item.Id); w.Str(item.Name); w.Str(item.Mode);
                w.Str(item.MatchType); w.Str(item.Target); w.Bool(item.Enabled);
                w.StrList(item.Values ?? []); w.StrList(item.Rules ?? []);
            }
        }
        return w.Finish20();
    }

    private static void WriteCustomRuleSetEntry(
        CanonicalWriter w, string? id, string? name, string? url, string? format, string? target,
        bool enabled, string? kind, int autoUpdateMinutes, int count, string rulesSha) {
        w.Str(id ?? ""); w.Str(name ?? ""); w.Str(url ?? ""); w.Str(format ?? "");
        w.Str(LocalRulesEngine.NormalizeTarget(target)); w.Bool(enabled); w.Str(kind ?? "");
        w.Int32(Math.Clamp(autoUpdateMinutes, 0, MaxAutoUpdateMins)); w.Int32(count); w.Str(rulesSha);
    }

    private static string HashRuleList(IReadOnlyList<string> rules) {
        var w = new CanonicalWriter("rules");
        w.StrList(rules);
        return w.Finish64();
    }

    private sealed class CanonicalWriter {
        private readonly ArrayBufferWriter<byte> _buf = new(512);
        public CanonicalWriter(string tag) { Str(BackupManifest.FormatVersion); Str(tag); }
        public void Bool(bool v) => _buf.Write(v ? "B1;"u8 : "B0;"u8);
        public void Int32(int v) {
            var sp = _buf.GetSpan(16); sp[0] = (byte)'I';
            Utf8Formatter.TryFormat(v, sp[1..], out var w); sp[1 + w] = (byte)';'; _buf.Advance(w + 2);
        }
        public void Int64(long v) {
            var sp = _buf.GetSpan(24); sp[0] = (byte)'L';
            Utf8Formatter.TryFormat(v, sp[1..], out var w); sp[1 + w] = (byte)';'; _buf.Advance(w + 2);
        }
        public void NullableInt64(long? v) { if (v.HasValue) Int64(v.Value); else _buf.Write("N;"u8); }
        public void Str(string? s) {
            if (s == null) { _buf.Write("N;"u8); return; }
            var len = Encoding.UTF8.GetByteCount(s);
            var sp = _buf.GetSpan(16); sp[0] = (byte)'S';
            Utf8Formatter.TryFormat(len, sp[1..], out var w); sp[1 + w] = (byte)':'; _buf.Advance(w + 2);
            if (len > 0) { Encoding.UTF8.GetBytes(s, _buf.GetSpan(len)); _buf.Advance(len); }
            _buf.Write(";"u8);
        }
        public void StrList(IReadOnlyList<string>? list) {
            if (list == null) { _buf.Write("AN;"u8); return; }
            Int32(list.Count);
            foreach (var item in list) Str(item);
        }
        public void StrDict(IReadOnlyDictionary<string, string>? dict) {
            if (dict == null) { _buf.Write("MN;"u8); return; }
            var keys = dict.Keys.OrderBy(static k => k, SC.Ordinal).ToList();
            Int32(keys.Count);
            foreach (var k in keys) { Str(k); Str(dict[k]); }
        }
        public string Finish64() => Convert.ToHexStringLower(SHA256.HashData(_buf.WrittenSpan));
        public string Finish20() => Finish64()[..SectionDigestHexLength];
    }
}
