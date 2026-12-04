using System.Collections.Frozen;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dart.Core.Converter;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Serialization;

namespace Dart.Core.Storage;

public sealed partial class AppStore
{
    public const int CurrentSchemaVersion = 4;
    private static readonly FrozenSet<string> ValidLogLevels = FrozenSet.ToFrozenSet(["silent", "error", "warn", "info", "debug", "trace"], StringComparer.Ordinal);
    private static readonly FrozenSet<string> ValidDnsStrategies = FrozenSet.ToFrozenSet(["prefer_ipv4", "prefer_ipv6", "ipv4_only", "ipv6_only"], StringComparer.Ordinal);
    private static readonly FrozenSet<string> ValidClashModes = FrozenSet.ToFrozenSet(["rule", "global", "direct", "block"], StringComparer.Ordinal);
    private static readonly FrozenSet<string> ValidSmartModes = FrozenSet.ToFrozenSet(["balanced", "latency", "stable"], StringComparer.Ordinal);
    private static readonly FrozenSet<string> ValidThemes = FrozenSet.ToFrozenSet(["dark", "light", "system"], StringComparer.Ordinal);
    private static readonly FrozenSet<string> ValidLanguages = FrozenSet.ToFrozenSet(["zh", "en"], StringComparer.Ordinal);
    private static readonly FrozenSet<string> ValidRuleOverrides = FrozenSet.ToFrozenSet(["source", "proxy", "direct", "reject"], StringComparer.Ordinal);

    private readonly Lock _gate = new();
    private AppStoreIndex _index = new() { SchemaVersion = CurrentSchemaVersion };
    private (string Id, HydratedSubscription Sub)? _cachedProfile;
    private long _customNodesVersion = 1;
    private long _storeMutationVersion = 1;

    private volatile string _curLanguage = "zh";
    private volatile string _curTheme = "system";
    private volatile string _curCoreType = AppConstants.CoreTypeFletch;
    private volatile int _curMixedPort = 7890;
    private volatile bool _curEnableTun;
    private volatile string _curClashMode = "rule";

    public string CurrentLanguage => _curLanguage;
    public string CurrentTheme => _curTheme;
    public string CurrentCoreType => _curCoreType;
    public int CurrentMixedPort => _curMixedPort;
    public bool CurrentEnableTun => _curEnableTun;
    public string CurrentClashMode => _curClashMode;
    public long CustomNodesVersion => Volatile.Read(ref _customNodesVersion);
    public long StoreMutationVersion => Volatile.Read(ref _storeMutationVersion);

    private void SyncScalarSettingsLocked()
    {
        var s = _index.Settings;
        _curLanguage = s.Language;
        _curTheme = s.Theme;
        _curCoreType = s.CoreType;
        _curMixedPort = s.MixedPort;
        _curEnableTun = s.EnableTun;
        _curClashMode = s.ClashMode;
    }

    public string RootDirectory { get; }
    public string ConfigPath => Path.Combine(RootDirectory, "config.json");
    public string ConfigBackupPath => Path.Combine(RootDirectory, "config.json.bak");
    public string ProfilesDirectory => Path.Combine(RootDirectory, "profiles");
    public string RemoteRulesDirectory => Path.Combine(RootDirectory, "remote-rules");
    public string RecoveryMarkerPath => Path.Combine(RootDirectory, ".payload-recovery-needed");
    public bool HadExistingConfigOnLoad { get; private set; }

    public AppStore(string? customDirectory = null)
    {
        RootDirectory = FileUtils.ResolveAppDataDirectory(customDirectory);
        Directory.CreateDirectory(ProfilesDirectory);
        Directory.CreateDirectory(RemoteRulesDirectory);
        LoadAndRepair();
    }

    [GeneratedRegex(@"^[A-Za-z0-9_-]{1,128}$")]
    private static partial Regex SafeIdRegex();

    [GeneratedRegex(@"^[A-Za-z0-9_-]{1,180}\.(json|raw)$")]
    private static partial Regex ValidPayloadFileRegex();

    [GeneratedRegex(@"^[A-Z]{2}$")]
    private static partial Regex RegionCodeRegex();

    [GeneratedRegex(@"^S-1-15-2-[0-9-]+$", RegexOptions.IgnoreCase)]
    private static partial Regex AppContainerSidRegex();

    public static string SafeId(string? id)
    {
        var raw = string.IsNullOrEmpty(id) ? "item" : id;
        return SafeIdRegex().IsMatch(raw) ? raw : FileUtils.Sha256Hex(raw)[..32];
    }

    private static bool IsValidPayloadFileName(string? name, string expectedExt)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (!string.Equals(Path.GetFileName(name), name, StringComparison.Ordinal)) return false;
        return ValidPayloadFileRegex().IsMatch(name) &&
               name.EndsWith("." + expectedExt, StringComparison.Ordinal);
    }

    private void LoadAndRepair()
    {
        lock (_gate)
        {
            HadExistingConfigOnLoad = File.Exists(ConfigPath) || File.Exists(ConfigBackupPath);
            AppStoreIndex? loaded = null;
            var rawPrimary = TryReadAllText(ConfigPath);
            if (rawPrimary != null)
            {
                loaded = TryDeserializeIndex(rawPrimary);
            }

            if (loaded == null)
            {
                var rawBak = TryReadAllText(ConfigBackupPath);
                if (rawBak != null)
                {
                    loaded = TryDeserializeIndex(rawBak);
                    if (loaded != null)
                    {
                        rawPrimary = rawBak;
                        FileUtils.WriteTextAtomic(ConfigPath, rawBak);
                    }
                }
            }

            var hadCorruptPrimary = false;
            if (loaded == null && (rawPrimary != null || File.Exists(ConfigBackupPath)))
            {
                hadCorruptPrimary = true;
                var corruptTag = $"corrupt-{Environment.ProcessId}-{Guid.NewGuid().ToString("N")[..8]}";
                if (File.Exists(ConfigPath))
                    FileUtils.ReplaceFile(ConfigPath, $"{ConfigPath}.{corruptTag}");
                FileUtils.WriteTextAtomic(RecoveryMarkerPath, DateTimeOffset.UtcNow.ToString("O"));
            }

            // Self-recover ONLY when primary config.json failed to load (never resurrect old corrupt backups
            // when a valid config.json intentionally has 0 subscriptions after the user deleted them).
            // Iterate ALL corrupt-* files newest-to-oldest so a freshly quarantined bad config does not
            // shadow an older valid backup.
            if (loaded == null && Directory.Exists(RootDirectory))
            {
                var corruptCandidates = Directory.EnumerateFiles(RootDirectory, "config.json.corrupt-*")
                    .Select(p => new FileInfo(p))
                    .OrderByDescending(f => f.LastWriteTimeUtc);
                foreach (var candidate in corruptCandidates)
                {
                    var recoveredRaw = TryReadAllText(candidate.FullName);
                    var recovered = recoveredRaw != null ? TryDeserializeIndex(recoveredRaw) : null;
                    if (recovered is { Subscriptions.Count: > 0 })
                    {
                        loaded = recovered;
                        rawPrimary = recoveredRaw;
                        FileUtils.TryDelete(candidate.FullName);
                        break;
                    }
                }
            }

            var preserveRecoveryState = loaded == null && (hadCorruptPrimary || File.Exists(RecoveryMarkerPath));
            _index = loaded ?? new AppStoreIndex { SchemaVersion = CurrentSchemaVersion };
            var dirty = MigrateAndRepairIndex(_index, rawPrimary);
            SyncScalarSettingsLocked();
            if (dirty || !File.Exists(ConfigPath))
                CommitIndexLocked(preserveRecoveryState);
        }
    }

    public void PruneOrphanPayloads()
    {
        lock (_gate) PruneOrphanPayloadsLocked();
    }

    private static string? TryReadAllText(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path) : null; }
        catch { return null; }
    }

    private static AppStoreIndex? TryDeserializeIndex(string json)
    {
        try { return JsonSerializer.Deserialize(json, DartJsonContext.Default.AppStoreIndex); }
        catch { return null; }
    }

    private bool MigrateAndRepairIndex(AppStoreIndex idx, string? originalRawJson)
    {
        var changed = false;
        if (idx.SchemaVersion < CurrentSchemaVersion && originalRawJson != null)
        {
            var migPath = Path.Combine(RootDirectory, "config.json.migration.bak");
            if (!File.Exists(migPath))
                FileUtils.WriteTextAtomic(migPath, originalRawJson);

            // Migrate schemaVersion < 1 legacy selected object { subId, nodeName } -> ActiveSub
            if (string.IsNullOrWhiteSpace(idx.ActiveSub))
            {
                try
                {
                    using var doc = JsonDocument.Parse(originalRawJson);
                    if (doc.RootElement.TryGetProperty("selected", out var selEl) &&
                        selEl.ValueKind == JsonValueKind.Object &&
                        selEl.TryGetProperty("subId", out var subIdEl) &&
                        subIdEl.ValueKind == JsonValueKind.String &&
                        !string.IsNullOrWhiteSpace(subIdEl.GetString()))
                    {
                        idx.ActiveSub = subIdEl.GetString()!.Trim();
                    }
                }
                catch { }
            }

            idx.SchemaVersion = CurrentSchemaVersion;
            changed = true;
        }

        idx.Settings ??= new AppSettings();
        if (RepairSettings(idx.Settings)) changed = true;

        idx.Subscriptions ??= [];
        if (idx.Subscriptions.RemoveAll(static s => s == null) > 0)
            changed = true;
        foreach (var sub in idx.Subscriptions)
        {
            if (string.IsNullOrWhiteSpace(sub.Id))
            {
                sub.Id = Guid.NewGuid().ToString();
                changed = true;
            }

            var cleanedFb = SanitizeFallbackNodes(sub.FallbackNodes);
            if (!FallbackListsEqual(sub.FallbackNodes, cleanedFb))
            {
                sub.FallbackNodes = cleanedFb;
                changed = true;
            }

            if (!IsValidPayloadFileName(sub.DataFile, "json") ||
                sub.Nodes != null || sub.PolicyGroups != null || sub.ClashRules != null ||
                sub.ClashRuleProviders != null || sub.ClashProxyProviders != null ||
                sub.ClashHosts != null || sub.ClashDns != null || sub.Raw != null)
            {
                var payload = new SubscriptionPayload
                {
                    Nodes = (sub.Nodes ?? []).Where(static n => n != null).ToList(),
                    PolicyGroups = (sub.PolicyGroups ?? []).Where(static g => g != null).ToList(),
                    ClashRules = (sub.ClashRules ?? []).Where(static r => !string.IsNullOrWhiteSpace(r)).ToList(),
                    ClashRuleProviders = SanitizeNonNullDict(sub.ClashRuleProviders),
                    ClashProxyProviders = SanitizeNonNullDict(sub.ClashProxyProviders),
                    ClashHosts = SanitizeHosts(sub.ClashHosts),
                    ClashDns = sub.ClashDns?.Clone()
                };
                var dataFile = StagePayloadBytes(ProfilesDirectory, sub.Id, null,
                    JsonSerializer.SerializeToUtf8Bytes(payload, DartJsonContext.Compact.SubscriptionPayload), "json");
                sub.DataFile = dataFile;
                if (!string.IsNullOrEmpty(sub.Raw))
                    sub.RawFile = StagePayloadText(ProfilesDirectory, sub.Id, null, sub.Raw, "raw");
                sub.NodeCount = payload.Nodes.Count;
                sub.ProviderCount = payload.ClashProxyProviders.Count;
                sub.Nodes = null;
                sub.PolicyGroups = null;
                sub.ClashRules = null;
                sub.ClashRuleProviders = null;
                sub.ClashProxyProviders = null;
                sub.ClashHosts = null;
                sub.ClashDns = null;
                sub.Raw = null;
                changed = true;
            }
        }

        idx.CustomRuleSets ??= [];
        if (idx.CustomRuleSets.RemoveAll(static c => c == null) > 0)
            changed = true;
        foreach (var crs in idx.CustomRuleSets)
        {
            if (string.IsNullOrWhiteSpace(crs.Id))
            {
                crs.Id = Guid.NewGuid().ToString();
                changed = true;
            }
            if (!IsValidPayloadFileName(crs.PayloadFile, "json") || crs.Rules != null || crs.Rule != null)
            {
                var mergedRules = crs.Rules is { Count: > 0 } ? crs.Rules : (crs.Rule ?? []);
                var payload = new CustomRuleSetPayload { Rules = mergedRules.Where(static r => !string.IsNullOrWhiteSpace(r)).ToList() };
                crs.PayloadFile = StagePayloadBytes(RemoteRulesDirectory, crs.Id, null,
                    JsonSerializer.SerializeToUtf8Bytes(payload, DartJsonContext.Compact.CustomRuleSetPayload), "json");
                crs.Count = payload.Rules.Count;
                crs.Rules = null;
                crs.Rule = null;
                changed = true;
            }
        }

        idx.LocalRules ??= [];
        if (idx.LocalRules.RemoveAll(static r => r == null) > 0)
            changed = true;

        idx.CustomNodes ??= [];
        if (idx.CustomNodes.Count > 0)
        {
            var sanitizedNodes = new List<CustomNodeRecord>(idx.CustomNodes.Count);
            var seenCustomIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var rawCn in idx.CustomNodes)
            {
                try
                {
                    var norm = ValidateAndNormalizeCustomNode(rawCn);
                    if (!seenCustomIds.Add(norm.Id))
                    {
                        norm.Id = Guid.NewGuid().ToString();
                        norm.Node.CustomNodeId = norm.Id;
                        seenCustomIds.Add(norm.Id);
                        changed = true;
                    }
                    sanitizedNodes.Add(norm);
                }
                catch
                {
                    changed = true;
                }
            }
            if (sanitizedNodes.Count != idx.CustomNodes.Count)
                changed = true;
            idx.CustomNodes = sanitizedNodes;
        }

        if (idx.OwnedSystemProxyRestore != null)
        {
            if (idx.OwnedSystemProxyRestore.Enable == null) { idx.OwnedSystemProxyRestore.Enable = new ProxyRegistryValue(); changed = true; }
            if (idx.OwnedSystemProxyRestore.Server == null) { idx.OwnedSystemProxyRestore.Server = new ProxyRegistryValue(); changed = true; }
            if (idx.OwnedSystemProxyRestore.Override == null) { idx.OwnedSystemProxyRestore.Override = new ProxyRegistryValue(); changed = true; }
        }
        if (idx.PendingUwpLoopbackSids != null)
        {
            idx.PendingUwpLoopbackSids = idx.PendingUwpLoopbackSids
                .Where(s => !string.IsNullOrWhiteSpace(s) && AppContainerSidRegex().IsMatch(s.Trim()))
                .Select(s => s.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        if (idx.ActiveSub != null && idx.Subscriptions.All(s => s.Id != idx.ActiveSub))
        {
            idx.ActiveSub = idx.Subscriptions.FirstOrDefault()?.Id;
            changed = true;
        }

        return changed;
    }

    private static bool RepairOption(FrozenSet<string> valid, ref string field, string fallback)
    {
        if (valid.Contains(field)) return false;
        field = fallback;
        return true;
    }

    public static bool RepairSettings(AppSettings s)
    {
        var changed = false;
        if (s.MixedPort is < 1 or > 65535) { s.MixedPort = 7890; changed = true; }
        if (s.ClashApiPort is < 1 or > 65535) { s.ClashApiPort = 9090; changed = true; }
        if (s.MixedPort == s.ClashApiPort) { s.MixedPort = 7890; s.ClashApiPort = 9090; changed = true; }
        var normalizedLogLevel = AppConstants.NormalizeLogLevel(s.LogLevel);
        if (!ValidLogLevels.Contains(normalizedLogLevel) || !string.Equals(s.LogLevel, normalizedLogLevel, StringComparison.Ordinal))
        {
            s.LogLevel = normalizedLogLevel;
            changed = true;
        }
        var dnsStrategy = s.DnsStrategy; if (RepairOption(ValidDnsStrategies, ref dnsStrategy, "prefer_ipv4")) { s.DnsStrategy = dnsStrategy; changed = true; }
        var lang = s.Language; if (RepairOption(ValidLanguages, ref lang, "zh")) { s.Language = lang; changed = true; }
        var theme = s.Theme; if (RepairOption(ValidThemes, ref theme, "system")) { s.Theme = theme; changed = true; }
        var clashMode = s.ClashMode; if (RepairOption(ValidClashModes, ref clashMode, "rule")) { s.ClashMode = clashMode; changed = true; }
        var smartMode = s.SmartMode; if (RepairOption(ValidSmartModes, ref smartMode, "balanced")) { s.SmartMode = smartMode; changed = true; }
        var normalizedCore = AppConstants.NormalizeCoreType(s.CoreType);
        if (!string.Equals(s.CoreType, normalizedCore, StringComparison.Ordinal)) { s.CoreType = normalizedCore; changed = true; }
        var normalizedTunStack = AppConstants.NormalizeTunStack(s.TunStack);
        if (!string.Equals(s.TunStack, normalizedTunStack, StringComparison.Ordinal)) { s.TunStack = normalizedTunStack; changed = true; }
        var normalizedTunMtu = AppConstants.NormalizeTunMtu(s.TunMtu);
        if (s.TunMtu != normalizedTunMtu) { s.TunMtu = normalizedTunMtu; changed = true; }
        if (s.CoreSource is not ("custom" or "official")) { s.CoreSource = "custom"; changed = true; }
        if (string.IsNullOrWhiteSpace(s.DnsRemote) || !IsValidDnsAddress(s.DnsRemote)) { s.DnsRemote = AppConstants.DefaultDnsRemote; changed = true; }
        if (string.IsNullOrWhiteSpace(s.DnsLocal) || !IsValidDnsAddress(s.DnsLocal)) { s.DnsLocal = AppConstants.DefaultDnsLocal; changed = true; }

        if (string.IsNullOrWhiteSpace(s.TestUrl) ||
            string.Equals(s.TestUrl.Trim(), "https://www.gstatic.com/generate_204", StringComparison.OrdinalIgnoreCase) ||
            !Uri.TryCreate(s.TestUrl.Trim(), UriKind.Absolute, out var parsedTestUri) ||
            (parsedTestUri.Scheme != Uri.UriSchemeHttp && parsedTestUri.Scheme != Uri.UriSchemeHttps))
        {
            s.TestUrl = AppConstants.DefaultTestUrl;
            changed = true;
        }

        s.RuleOverrides ??= new(StringComparer.Ordinal);
        foreach (var k in s.RuleOverrides.Keys.ToList())
        {
            if (!ValidRuleOverrides.Contains(s.RuleOverrides[k]))
            {
                s.RuleOverrides.Remove(k);
                changed = true;
            }
        }

        s.RuleGroupSelections ??= new(StringComparer.Ordinal);
        foreach (var k in s.RuleGroupSelections.Keys.ToList())
        {
            var v = s.RuleGroupSelections[k]?.Trim() ?? "";
            if (string.IsNullOrEmpty(k) || k.Length > 256 || string.IsNullOrEmpty(v) || v.Length > 256 ||
                k.IndexOfAny(['\r', '\n', ',']) >= 0 || v.IndexOfAny(['\r', '\n', ',']) >= 0)
            {
                s.RuleGroupSelections.Remove(k);
                changed = true;
            }
        }

        s.SmartRegions = NormalizeSmartRegions(s.SmartRegions);
        return changed;
    }

    public static List<string> NormalizeSmartRegions(IEnumerable<string>? regions)
    {
        if (regions == null) return [];
        return regions
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r => r.Trim().ToUpperInvariant())
            .Where(r => RegionCodeRegex().IsMatch(r))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(r => r, StringComparer.Ordinal)
            .Take(64)
            .ToList();
    }

    public static void ValidateSettingsCandidate(AppSettings s)
    {
        if (s.MixedPort is < 1 or > 65535)
            throw new ArgumentException("Mixed proxy port must be between 1 and 65535.");
        if (s.ClashApiPort is < 1 or > 65535)
            throw new ArgumentException("Clash API port must be between 1 and 65535.");
        if (s.MixedPort == s.ClashApiPort)
            throw new ArgumentException("Mixed proxy port and Clash API port cannot be identical.");
        if (!IsValidDnsAddress(s.DnsRemote))
            throw new ArgumentException("Invalid remote DNS server address.");
        if (!IsValidDnsAddress(s.DnsLocal))
            throw new ArgumentException("Invalid local DNS server address.");
        if (!Uri.TryCreate(s.TestUrl, UriKind.Absolute, out var testUri) ||
            (testUri.Scheme != Uri.UriSchemeHttp && testUri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("Latency test URL must be an http:// or https:// URL.");
        }
        RepairSettings(s);
    }

    public static bool IsValidDnsAddress(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        var s = value.Trim();
        if (s.Any(char.IsWhiteSpace)) return false;
        if (IPAddress.TryParse(s, out _)) return true;
        if (Uri.TryCreate(s, UriKind.Absolute, out var uri))
        {
            return uri.Scheme.ToLowerInvariant() is "https" or "tls" or "quic" or "h3" or "http3" or "tcp" or "udp" &&
                   !string.IsNullOrWhiteSpace(uri.Host);
        }
        return false;
    }

    private void CommitIndexLocked(bool preserveRecoveryState = false)
    {
        Interlocked.Increment(ref _storeMutationVersion);
        var json = JsonSerializer.Serialize(_index, DartJsonContext.Default.AppStoreIndex);
        FileUtils.WriteTextAtomic(ConfigPath, json);
        // Never overwrite an existing .bak or wipe .payload-recovery-needed when booting into an empty
        // recovery index after a corrupt config.json, so surviving profiles/* and remote-rules/* are not pruned.
        var keepMarker = preserveRecoveryState || (File.Exists(RecoveryMarkerPath) && _index.Subscriptions.Count == 0);
        if (!keepMarker)
        {
            try { FileUtils.WriteTextAtomic(ConfigBackupPath, json); } catch { }
            FileUtils.TryDelete(RecoveryMarkerPath);
        }
    }

    private static Dictionary<string, T> SanitizeNonNullDict<T>(Dictionary<string, T>? src) where T : class
    {
        var dst = new Dictionary<string, T>(src?.Count ?? 0, StringComparer.Ordinal);
        if (src == null) return dst;
        foreach (var (k, v) in src)
        {
            if (!string.IsNullOrWhiteSpace(k) && v != null)
                dst[k] = v;
        }
        return dst;
    }

    private static Dictionary<string, List<string>> SanitizeHosts(Dictionary<string, List<string>>? src)
    {
        var dst = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (src == null) return dst;
        foreach (var (k, v) in src)
        {
            if (string.IsNullOrWhiteSpace(k) || v == null) continue;
            var cleaned = v.Where(static x => !string.IsNullOrWhiteSpace(x)).Select(static x => x.Trim()).ToList();
            if (cleaned.Count > 0)
                dst[k.Trim()] = cleaned;
        }
        return dst;
    }

    private void PruneOrphanPayloadsLocked()
    {
        if (File.Exists(RecoveryMarkerPath)) return;

        var activeProfileFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sub in _index.Subscriptions)
        {
            if (!string.IsNullOrEmpty(sub.DataFile))
            {
                activeProfileFiles.Add(sub.DataFile);
                activeProfileFiles.Add(sub.DataFile + ".bak");
            }
            if (!string.IsNullOrEmpty(sub.RawFile))
            {
                activeProfileFiles.Add(sub.RawFile);
                activeProfileFiles.Add(sub.RawFile + ".bak");
            }
        }
        CleanupUnreferencedFiles(ProfilesDirectory, activeProfileFiles);

        var activeRuleFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var crs in _index.CustomRuleSets)
        {
            if (!string.IsNullOrEmpty(crs.PayloadFile))
            {
                activeRuleFiles.Add(crs.PayloadFile);
                activeRuleFiles.Add(crs.PayloadFile + ".bak");
            }
        }
        CleanupUnreferencedFiles(RemoteRulesDirectory, activeRuleFiles);
    }

    private static void CleanupUnreferencedFiles(string dir, HashSet<string> keep)
    {
        if (!Directory.Exists(dir)) return;
        foreach (var file in Directory.EnumerateFiles(dir))
        {
            var name = Path.GetFileName(file);
            if (!keep.Contains(name))
                FileUtils.TryDelete(file);
        }
    }

    private static string StagePayloadBytes(string dir, string id, string? currentFile, byte[] utf8Bytes, string ext, bool forceUniqueHashName = false)
    {
        Directory.CreateDirectory(dir);
        var digest = FileUtils.Sha256Hex(utf8Bytes);
        if (!forceUniqueHashName && !string.IsNullOrEmpty(currentFile))
        {
            var currentPath = Path.Combine(dir, currentFile);
            if (File.Exists(currentPath) && string.Equals(FileUtils.Sha256File(currentPath), digest, StringComparison.OrdinalIgnoreCase))
                return currentFile;
        }

        var safeId = SafeId(id);
        var targetName = (!forceUniqueHashName && string.IsNullOrEmpty(currentFile))
            ? $"{safeId}.{ext}"
            : $"{safeId}-{digest[..24]}.{ext}";
        var targetPath = Path.Combine(dir, targetName);
        FileUtils.WriteBytesAtomic(targetPath, utf8Bytes);
        return targetName;
    }

    private static string StagePayloadText(string dir, string id, string? currentFile, string content, string ext, bool forceUniqueHashName = false) =>
        StagePayloadBytes(dir, id, currentFile, Encoding.UTF8.GetBytes(content), ext, forceUniqueHashName);

    private static void RetirePayloadFile(string dir, string? oldFile, string? newFile)
    {
        if (string.IsNullOrEmpty(oldFile) || string.Equals(oldFile, newFile, StringComparison.OrdinalIgnoreCase))
            return;

        var oldPath = Path.Combine(dir, oldFile);
        if (!File.Exists(oldPath)) return;

        if (!string.IsNullOrEmpty(newFile))
        {
            var newBak = Path.Combine(dir, newFile + ".bak");
            try
            {
                File.Copy(oldPath, newBak, overwrite: true);
            }
            catch
            {
                return;
            }
        }

        FileUtils.TryDelete(oldPath);
        FileUtils.TryDelete(oldPath + ".bak");
    }

    private static string? ReadPayloadTextWithBackup(string dir, string? fileName)
    {
        if (string.IsNullOrEmpty(fileName)) return null;
        var primary = Path.Combine(dir, fileName);
        var text = TryReadAllText(primary);
        if (text != null) return text;

        var bak = primary + ".bak";
        var bakText = TryReadAllText(bak);
        if (bakText != null)
        {
            try { FileUtils.WriteTextAtomic(primary, bakText); } catch { }
        }
        return bakText;
    }

    // --- Public Accessors & Mutators ---

    public AppSettings GetSettings()
    {
        lock (_gate) return _index.Settings.Clone();
    }

    public AppSettings UpdateSettings(Action<AppSettings> mutate)
    {
        lock (_gate)
        {
            var candidate = _index.Settings.Clone();
            mutate(candidate);
            ValidateSettingsCandidate(candidate);
            _index.Settings = candidate;
            SyncScalarSettingsLocked();
            CommitIndexLocked();
            return _index.Settings.Clone();
        }
    }

    public string? ActiveSubId
    {
        get { lock (_gate) return _index.ActiveSub; }
        set
        {
            lock (_gate)
            {
                _index.ActiveSub = value;
                CommitIndexLocked();
            }
        }
    }

    public string? SelectedNode
    {
        get { lock (_gate) return _index.Selected; }
        set
        {
            lock (_gate)
            {
                _index.Selected = value;
                CommitIndexLocked();
            }
        }
    }

    public bool LastRunning
    {
        get { lock (_gate) return _index.LastRunning; }
        set
        {
            lock (_gate)
            {
                _index.LastRunning = value;
                CommitIndexLocked();
            }
        }
    }

    public (string? Server, ProxyRegistrySnapshot? Restore) GetSystemProxyOwnership()
    {
        lock (_gate) return (_index.OwnedSystemProxyServer, CloneProxySnapshot(_index.OwnedSystemProxyRestore));
    }

    private static ProxyRegistrySnapshot? CloneProxySnapshot(ProxyRegistrySnapshot? s) => s == null ? null : new ProxyRegistrySnapshot
    {
        OwnedServer = s.OwnedServer,
        Enable = new ProxyRegistryValue { Exists = s.Enable?.Exists ?? false, Value = s.Enable?.Value },
        Server = new ProxyRegistryValue { Exists = s.Server?.Exists ?? false, Value = s.Server?.Value },
        Override = new ProxyRegistryValue { Exists = s.Override?.Exists ?? false, Value = s.Override?.Value }
    };

    public void SetSystemProxyOwnership(string? server, ProxyRegistrySnapshot? restore)
    {
        lock (_gate)
        {
            _index.OwnedSystemProxyServer = server;
            _index.OwnedSystemProxyRestore = CloneProxySnapshot(restore);
            CommitIndexLocked();
        }
    }

    public List<string>? GetPendingUwpSids()
    {
        lock (_gate) return _index.PendingUwpLoopbackSids?.ToList();
    }

    public void SetPendingUwpSids(List<string>? sids)
    {
        lock (_gate)
        {
            _index.PendingUwpLoopbackSids = sids?.ToList();
            CommitIndexLocked();
        }
    }

    public ManagedNodeOverride? GetNodeOverride()
    {
        lock (_gate)
        {
            if (_index.ManagedNodeOverride == null) return null;
            return new ManagedNodeOverride
            {
                Name = _index.ManagedNodeOverride.Name,
                Group = _index.ManagedNodeOverride.Group,
                ProfileId = _index.ManagedNodeOverride.ProfileId
            };
        }
    }

    public void SetNodeOverride(ManagedNodeOverride? value)
    {
        lock (_gate)
        {
            _index.ManagedNodeOverride = value;
            CommitIndexLocked();
        }
    }

    public KernelSmartCapabilityCache? GetKernelSmartCache()
    {
        lock (_gate) return _index.KernelSmartCapabilityCache;
    }

    public void SetKernelSmartCache(KernelSmartCapabilityCache cache)
    {
        lock (_gate)
        {
            _index.KernelSmartCapabilityCache = cache;
            CommitIndexLocked();
        }
    }

    public (long UpdatedAt, long AttemptedAt) GetGeoTimestamps()
    {
        lock (_gate) return (_index.GeoUpdatedAt, _index.GeoAttemptedAt);
    }

    public void SetGeoTimestamps(long? updatedAt = null, long? attemptedAt = null)
    {
        lock (_gate)
        {
            if (updatedAt.HasValue) _index.GeoUpdatedAt = updatedAt.Value;
            if (attemptedAt.HasValue) _index.GeoAttemptedAt = attemptedAt.Value;
            CommitIndexLocked();
        }
    }

    public string? GetLastSeenAppVersion()
    {
        lock (_gate) return _index.LastSeenAppVersion;
    }

    public void SetLastSeenAppVersion(string? version)
    {
        lock (_gate)
        {
            var normalized = AppConstants.NormalizeVersionString(version);
            if (string.Equals(_index.LastSeenAppVersion, normalized, StringComparison.Ordinal))
                return;
            _index.LastSeenAppVersion = normalized;
            CommitIndexLocked();
        }
    }

    private static SubscriptionMetadata ToMetadataCopy(SubscriptionIndexEntry s, bool canRollback = false)
    {
        var meta = new SubscriptionMetadata();
        s.CopyMetadataTo(meta);
        meta.CanRollback = canRollback;
        return meta;
    }

    private static HydratedSubscription HydrateEntry(SubscriptionIndexEntry entry, SubscriptionPayload payload, string? rawText)
    {
        var h = new HydratedSubscription
        {
            Nodes = payload.Nodes,
            PolicyGroups = payload.PolicyGroups,
            ClashRules = payload.ClashRules,
            ClashRuleProviders = payload.ClashRuleProviders,
            ClashProxyProviders = payload.ClashProxyProviders,
            ClashHosts = payload.ClashHosts,
            ClashDns = payload.ClashDns,
            Raw = rawText
        };
        entry.CopyMetadataTo(h);
        h.NodeCount = payload.Nodes.Count;
        h.ProviderCount = payload.ClashProxyProviders.Count;
        return h;
    }

    public List<SubscriptionMetadata> ListSubscriptions(Func<string, bool>? canRollbackPredicate = null)
    {
        lock (_gate)
            return _index.Subscriptions.Select(s => ToMetadataCopy(s, canRollbackPredicate?.Invoke(s.Id) ?? false)).ToList();
    }

    public SubscriptionMetadata? GetSubscriptionMetadata(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        lock (_gate)
        {
            var s = _index.Subscriptions.FirstOrDefault(x => x.Id == id);
            return s == null ? null : ToMetadataCopy(s);
        }
    }

    public List<FallbackNodeEntry> GetSubscriptionFallbackNodes(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return [];
        lock (_gate)
        {
            var s = _index.Subscriptions.FirstOrDefault(x => x.Id == id);
            return CloneFallbackNodes(s?.FallbackNodes) ?? [];
        }
    }

    public void SetSubscriptionFallbackNodes(string id, IReadOnlyList<FallbackNodeEntry>? entries)
    {
        lock (_gate)
        {
            var entry = _index.Subscriptions.FirstOrDefault(s => s.Id == id)
                ?? throw new KeyNotFoundException($"Profile '{id}' not found.");
            entry.FallbackNodes = SanitizeFallbackNodes(entries);
            CommitIndexLocked();
            if (_cachedProfile.HasValue && _cachedProfile.Value.Id == id)
                _cachedProfile = null;
        }
    }

    public static List<FallbackNodeEntry>? SanitizeFallbackNodes(IEnumerable<FallbackNodeEntry>? raw)
    {
        if (raw == null) return null;
        var result = new List<FallbackNodeEntry>();
        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        var seenFps = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in raw)
        {
            if (item == null || string.IsNullOrWhiteSpace(item.Name))
                continue;
            var name = item.Name.Trim();
            if (name.Length > 512) name = name[..512];
            var fp = string.IsNullOrWhiteSpace(item.Fingerprint) ? null : item.Fingerprint.Trim();
            if (fp != null && fp.Length > 128) fp = fp[..128];
            if (!seenNames.Add(name))
                continue;
            if (fp != null && !seenFps.Add(fp))
                continue;
            result.Add(new FallbackNodeEntry { Name = name, Fingerprint = fp });
            if (result.Count >= 64)
                break;
        }
        return result.Count > 0 ? result : null;
    }

    private static List<FallbackNodeEntry>? CloneFallbackNodes(List<FallbackNodeEntry>? src) =>
        src is { Count: > 0 } ? src.Select(f => f.Clone()).ToList() : null;

    private static bool FallbackListsEqual(List<FallbackNodeEntry>? a, List<FallbackNodeEntry>? b)
    {
        var countA = a?.Count ?? 0;
        var countB = b?.Count ?? 0;
        if (countA != countB) return false;
        if (countA == 0) return (a == null) == (b == null);
        for (var i = 0; i < countA; i++)
        {
            if (a![i] == null || b![i] == null) return false;
            if (!string.Equals(a[i].Name, b[i].Name, StringComparison.Ordinal) ||
                !string.Equals(a[i].Fingerprint, b[i].Fingerprint, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    internal bool HasCachedProfile
    {
        get
        {
            lock (_gate) return _cachedProfile.HasValue;
        }
    }

    public void TrimMemoryCache()
    {
        lock (_gate)
        {
            _cachedProfile = null;
        }
    }

    private static SubscriptionPayload? ReadSubscriptionPayloadFromDisk(string dir, string? fileName)
    {
        if (string.IsNullOrEmpty(fileName)) return null;
        var primary = Path.Combine(dir, fileName);
        if (File.Exists(primary))
        {
            try
            {
                using var fs = File.OpenRead(primary);
                return JsonSerializer.Deserialize(fs, DartJsonContext.Default.SubscriptionPayload);
            }
            catch { }
        }

        var bak = primary + ".bak";
        if (File.Exists(bak))
        {
            try
            {
                using var fs = File.OpenRead(bak);
                var parsed = JsonSerializer.Deserialize(fs, DartJsonContext.Default.SubscriptionPayload);
                if (parsed != null)
                {
                    try { File.Copy(bak, primary, overwrite: true); } catch { }
                    return parsed;
                }
            }
            catch { }
        }
        return null;
    }

    public HydratedSubscription? GetSubscription(string? id, bool includeRaw = false)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        lock (_gate)
        {
            var entry = _index.Subscriptions.FirstOrDefault(s => s.Id == id);
            if (entry == null) return null;

            HydratedSubscription hydrated;
            if (!includeRaw && _cachedProfile.HasValue && _cachedProfile.Value.Id == id)
                return _cachedProfile.Value.Sub.Clone(includeRaw: false);

            var payload = ReadSubscriptionPayloadFromDisk(ProfilesDirectory, entry.DataFile);
            if (payload == null)
            {
                var rawFallback = ReadPayloadTextWithBackup(ProfilesDirectory, entry.RawFile);
                if (!string.IsNullOrEmpty(rawFallback))
                {
                    try
                    {
                        var reparsed = SubscriptionService.ParseContent(rawFallback);
                        payload = new SubscriptionPayload
                        {
                            Nodes = reparsed.Nodes,
                            PolicyGroups = reparsed.PolicyGroups,
                            ClashRules = reparsed.ClashRules,
                            ClashRuleProviders = reparsed.ClashRuleProviders,
                            ClashProxyProviders = reparsed.ClashProxyProviders,
                            ClashHosts = reparsed.ClashHosts,
                            ClashDns = reparsed.ClashDns
                        };
                    }
                    catch { }
                }
            }
            payload ??= new SubscriptionPayload();
            payload.Nodes = (payload.Nodes ?? []).Where(static n => n != null).ToList();
            payload.PolicyGroups = (payload.PolicyGroups ?? []).Where(static g => g != null).ToList();
            payload.ClashRules = (payload.ClashRules ?? []).Where(static r => !string.IsNullOrWhiteSpace(r)).ToList();
            payload.ClashRuleProviders = SanitizeNonNullDict(payload.ClashRuleProviders);
            payload.ClashProxyProviders = SanitizeNonNullDict(payload.ClashProxyProviders);
            payload.ClashHosts = SanitizeHosts(payload.ClashHosts);

            var payloadNeedsSave = false;
            // Lazy legacy raw migration
            if (!string.IsNullOrEmpty(payload.Raw) && string.IsNullOrEmpty(entry.RawFile))
            {
                entry.RawFile = StagePayloadText(ProfilesDirectory, entry.Id, null, payload.Raw, "raw");
                var legacyRaw = payload.Raw;
                payload.Raw = null;
                payloadNeedsSave = true;
                if (includeRaw) payload.Raw = legacyRaw;
            }

            string? rawText = includeRaw ? (ReadPayloadTextWithBackup(ProfilesDirectory, entry.RawFile) ?? payload.Raw ?? "") : null;

            // Lazily hydrate ClashHosts / ClashDns once from persisted .raw YAML for legacy profiles; persist DnsChecked so future cold loads skip .raw
            if (!payload.DnsChecked &&
                string.Equals(entry.Format, "clash", StringComparison.OrdinalIgnoreCase) &&
                payload.ClashDns == null &&
                payload.ClashHosts.Count == 0 &&
                (!string.IsNullOrEmpty(entry.RawFile) || !string.IsNullOrEmpty(rawText)))
            {
                var rawForDns = rawText ?? ReadPayloadTextWithBackup(ProfilesDirectory, entry.RawFile);
                if (!string.IsNullOrEmpty(rawForDns))
                {
                    var (parsedHosts, parsedDns) = ClashYamlParser.ParseHostsAndDns(rawForDns);
                    if (parsedHosts.Count > 0) payload.ClashHosts = parsedHosts;
                    if (parsedDns != null) payload.ClashDns = parsedDns;
                }
                payload.DnsChecked = true;
                payloadNeedsSave = true;
            }

            if (payloadNeedsSave)
            {
                var savedRaw = payload.Raw;
                payload.Raw = null;
                var oldDataFile = entry.DataFile;
                entry.DataFile = StagePayloadBytes(ProfilesDirectory, entry.Id, oldDataFile,
                    JsonSerializer.SerializeToUtf8Bytes(payload, DartJsonContext.Compact.SubscriptionPayload), "json");
                CommitIndexLocked();
                RetirePayloadFile(ProfilesDirectory, oldDataFile, entry.DataFile);
                payload.Raw = savedRaw;
            }

            hydrated = HydrateEntry(entry, payload, rawText);

            if (!includeRaw)
                _cachedProfile = (id, hydrated.Clone(includeRaw: false));

            return hydrated;
        }
    }

    public HydratedSubscription SaveSubscription(HydratedSubscription sub, bool makeActiveIfNone = true)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(sub.Id))
                sub.Id = Guid.NewGuid().ToString();

            sub.AutoUpdateMinutes = Math.Clamp(sub.AutoUpdateMinutes, 0, 365 * 24 * 60);
            sub.NodeCount = sub.Nodes.Count;
            sub.ProviderCount = sub.ClashProxyProviders.Count;
            sub.ConfigHash = Fingerprints.ConfigFingerprint(sub);
            if (sub.UpdatedAt <= 0)
                sub.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            var existing = _index.Subscriptions.FirstOrDefault(s => s.Id == sub.Id);
            var oldDataFile = existing?.DataFile;
            var oldRawFile = existing?.RawFile;

            var hasDnsChecked = sub.ClashDns != null || sub.ClashHosts.Count > 0 ||
                !string.Equals(sub.Format, "clash", StringComparison.OrdinalIgnoreCase);
            var payload = sub.ToPayload(raw: null, dnsChecked: hasDnsChecked);
            payload.ClashHosts = SanitizeHosts(sub.ClashHosts);
            payload.ClashDns = sub.ClashDns?.Clone();
            var newDataFile = StagePayloadBytes(ProfilesDirectory, sub.Id, oldDataFile,
                JsonSerializer.SerializeToUtf8Bytes(payload, DartJsonContext.Compact.SubscriptionPayload), "json");

            string? newRawFile = oldRawFile;
            if (sub.Raw != null)
            {
                newRawFile = string.IsNullOrEmpty(sub.Raw)
                    ? null
                    : StagePayloadText(ProfilesDirectory, sub.Id, oldRawFile, sub.Raw, "raw");
            }

            if (existing == null)
            {
                existing = new SubscriptionIndexEntry { Id = sub.Id };
                _index.Subscriptions.Add(existing);
            }

            var incomingFallback = SanitizeFallbackNodes(sub.FallbackNodes);
            var preservedFallback = incomingFallback ?? SanitizeFallbackNodes(existing.FallbackNodes);
            sub.CopyMetadataTo(existing);
            existing.Name = string.IsNullOrWhiteSpace(sub.Name) ? "Profile" : sub.Name.Trim();
            existing.Url = sub.Url?.Trim() ?? "";
            existing.FallbackNodes = preservedFallback;
            existing.DataFile = newDataFile;
            existing.RawFile = newRawFile;

            if (makeActiveIfNone && string.IsNullOrEmpty(_index.ActiveSub))
                _index.ActiveSub = existing.Id;

            CommitIndexLocked();
            RetirePayloadFile(ProfilesDirectory, oldDataFile, newDataFile);
            if (sub.Raw != null)
                RetirePayloadFile(ProfilesDirectory, oldRawFile, newRawFile);

            var savedHydrated = HydrateEntry(existing, payload, sub.Raw);
            _cachedProfile = (existing.Id, savedHydrated.Clone(includeRaw: false));
            return savedHydrated.Clone(includeRaw: sub.Raw != null);
        }
    }

    public void UpdateSubscriptionMetadata(string id, Action<SubscriptionIndexEntry> mutate)
    {
        lock (_gate)
        {
            var entry = _index.Subscriptions.FirstOrDefault(s => s.Id == id)
                ?? throw new KeyNotFoundException($"Profile '{id}' not found.");
            mutate(entry);
            entry.AutoUpdateMinutes = Math.Clamp(entry.AutoUpdateMinutes, 0, 365 * 24 * 60);
            CommitIndexLocked();
            if (_cachedProfile.HasValue && _cachedProfile.Value.Id == id)
                _cachedProfile = null;
        }
    }

    public bool RemoveSubscription(string id)
    {
        lock (_gate)
        {
            var entry = _index.Subscriptions.FirstOrDefault(s => s.Id == id);
            if (entry == null) return false;

            _index.Subscriptions.Remove(entry);
            if (_index.ActiveSub == id)
                _index.ActiveSub = _index.Subscriptions.FirstOrDefault()?.Id;
            if (_index.ManagedNodeOverride?.ProfileId == id)
                _index.ManagedNodeOverride = null;

            CommitIndexLocked();
            if (!string.IsNullOrEmpty(entry.DataFile))
            {
                FileUtils.TryDelete(Path.Combine(ProfilesDirectory, entry.DataFile));
                FileUtils.TryDelete(Path.Combine(ProfilesDirectory, entry.DataFile + ".bak"));
            }
            if (!string.IsNullOrEmpty(entry.RawFile))
            {
                FileUtils.TryDelete(Path.Combine(ProfilesDirectory, entry.RawFile));
                FileUtils.TryDelete(Path.Combine(ProfilesDirectory, entry.RawFile + ".bak"));
            }
            if (_cachedProfile.HasValue && _cachedProfile.Value.Id == id)
                _cachedProfile = null;
            return true;
        }
    }

    // --- Custom Rule Sets ---

    private static void CopyCrsMetadata(CustomRuleSetMetadata src, CustomRuleSetMetadata dst)
    {
        dst.Id = src.Id;
        dst.Name = src.Name;
        dst.Url = src.Url;
        dst.Format = src.Format;
        dst.Target = src.Target;
        dst.Enabled = src.Enabled;
        dst.Kind = src.Kind;
        dst.Count = src.Count;
        dst.Error = src.Error;
        dst.AutoUpdateMinutes = src.AutoUpdateMinutes;
        dst.AutoUpdateLastAttemptAt = src.AutoUpdateLastAttemptAt;
        dst.UpdatedAt = src.UpdatedAt;
    }

    public List<CustomRuleSetMetadata> ListCustomRuleSets()
    {
        lock (_gate)
        {
            return _index.CustomRuleSets.Select(c =>
            {
                var m = new CustomRuleSetMetadata();
                CopyCrsMetadata(c, m);
                return m;
            }).ToList();
        }
    }

    public HydratedCustomRuleSet? GetCustomRuleSet(string id)
    {
        lock (_gate)
        {
            var entry = _index.CustomRuleSets.FirstOrDefault(c => c.Id == id);
            if (entry == null) return null;
            var json = ReadPayloadTextWithBackup(RemoteRulesDirectory, entry.PayloadFile);
            CustomRuleSetPayload? payload = null;
            if (json != null)
            {
                try { payload = JsonSerializer.Deserialize(json, DartJsonContext.Default.CustomRuleSetPayload); }
                catch { payload = new CustomRuleSetPayload(); }
            }
            var rules = payload?.Rules is { Count: > 0 } ? payload.Rules : (payload?.Rule ?? []);
            var h = new HydratedCustomRuleSet { Rules = rules };
            CopyCrsMetadata(entry, h);
            h.Count = rules.Count;
            return h;
        }
    }

    public List<HydratedCustomRuleSet> GetAllHydratedCustomRuleSets(bool enabledOnly = false)
    {
        List<string> ids;
        lock (_gate) ids = _index.CustomRuleSets.Where(c => !enabledOnly || c.Enabled).Select(c => c.Id).ToList();
        var list = new List<HydratedCustomRuleSet>(ids.Count);
        foreach (var id in ids)
        {
            var item = GetCustomRuleSet(id);
            if (item != null) list.Add(item);
        }
        return list;
    }

    public HydratedCustomRuleSet SaveCustomRuleSet(HydratedCustomRuleSet crs)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(crs.Id))
                crs.Id = Guid.NewGuid().ToString();

            crs.Target = LocalRulesEngine.NormalizeTarget(crs.Target);
            crs.Count = crs.Rules.Count;
            if (crs.UpdatedAt <= 0)
                crs.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            var existing = _index.CustomRuleSets.FirstOrDefault(c => c.Id == crs.Id);
            var oldPayloadFile = existing?.PayloadFile;
            var newPayloadFile = StagePayloadBytes(RemoteRulesDirectory, crs.Id, oldPayloadFile,
                JsonSerializer.SerializeToUtf8Bytes(new CustomRuleSetPayload { Rules = crs.Rules }, DartJsonContext.Compact.CustomRuleSetPayload), "json");

            if (existing == null)
            {
                existing = new CustomRuleSetIndexEntry { Id = crs.Id };
                _index.CustomRuleSets.Add(existing);
            }

            CopyCrsMetadata(crs, existing);
            existing.Name = string.IsNullOrWhiteSpace(crs.Name) ? "Rule Set" : crs.Name.Trim();
            existing.Url = crs.Url.Trim();
            existing.Format = "clash";
            existing.Kind = "inline";
            existing.AutoUpdateMinutes = Math.Clamp(crs.AutoUpdateMinutes, 0, 365 * 24 * 60);
            existing.PayloadFile = newPayloadFile;

            CommitIndexLocked();
            RetirePayloadFile(RemoteRulesDirectory, oldPayloadFile, newPayloadFile);
            var result = new HydratedCustomRuleSet { Rules = [.. crs.Rules] };
            CopyCrsMetadata(existing, result);
            result.Count = crs.Rules.Count;
            return result;
        }
    }

    public bool RemoveCustomRuleSet(string id)
    {
        lock (_gate)
        {
            var entry = _index.CustomRuleSets.FirstOrDefault(c => c.Id == id);
            if (entry == null) return false;
            _index.CustomRuleSets.Remove(entry);
            CommitIndexLocked();
            if (!string.IsNullOrEmpty(entry.PayloadFile))
            {
                FileUtils.TryDelete(Path.Combine(RemoteRulesDirectory, entry.PayloadFile));
                FileUtils.TryDelete(Path.Combine(RemoteRulesDirectory, entry.PayloadFile + ".bak"));
            }
            return true;
        }
    }

    // --- Local Rules ---

    public List<LocalRuleRecord> ListLocalRules()
    {
        lock (_gate)
        {
            return _index.LocalRules.Select(r => new LocalRuleRecord
            {
                Id = r.Id,
                Name = r.Name,
                Mode = r.Mode,
                MatchType = r.MatchType,
                Values = [.. r.Values],
                Target = r.Target,
                Rules = [.. r.Rules],
                Enabled = r.Enabled
            }).ToList();
        }
    }

    public LocalRuleRecord SaveLocalRule(LocalRuleRecord input)
    {
        var normalized = LocalRulesEngine.ValidateAndNormalize(input);
        lock (_gate)
        {
            var idx = _index.LocalRules.FindIndex(r => r.Id == normalized.Id);
            if (idx >= 0)
                _index.LocalRules[idx] = normalized;
            else
                _index.LocalRules.Add(normalized);
            CommitIndexLocked();
            return normalized;
        }
    }

    public bool RemoveLocalRule(string id)
    {
        lock (_gate)
        {
            var removed = _index.LocalRules.RemoveAll(r => r.Id == id) > 0;
            if (removed) CommitIndexLocked();
            return removed;
        }
    }

    // --- Standalone Custom Nodes ---

    public static CustomNodeRecord ValidateAndNormalizeCustomNode(CustomNodeRecord? input)
    {
        if (input?.Node == null) throw new ArgumentException("Custom node payload is missing.");

        var node = input.Node.Clone();
        var server = (node.Server ?? "").Trim();
        if (string.IsNullOrEmpty(server) || server.Length > 255 || server.Any(static c => char.IsWhiteSpace(c) || char.IsControl(c)))
            throw new ArgumentException("Server address must be a valid hostname or IP.");
        if (node.Port is < 1 or > 65535)
            throw new ArgumentException("Port must be between 1 and 65535.");

        var normType = CoreConfigBuilder.NormalizeProxyType(node);
        if (string.IsNullOrEmpty(normType) || !CoreConfigBuilder.SupportedMihomoProxyTypes.Contains(normType) ||
            normType is "direct" or "reject" or "reject-drop" or "dns")
            throw new ArgumentException($"Unsupported proxy protocol: '{node.Type}'.");

        var rawName = (node.Name ?? "").Replace('\r', ' ').Replace('\n', ' ').Replace(',', ' ').Trim();
        if (string.IsNullOrEmpty(rawName)) throw new ArgumentException("Node name is required.");
        if (rawName.Length > 128) rawName = rawName[..128].Trim();
        if (CoreConfigBuilder.ReservedNodeNamesIgnoreCase.Contains(rawName)) rawName += " Node";

        var id = string.IsNullOrWhiteSpace(input.Id) ? Guid.NewGuid().ToString() : input.Id.Trim();
        if (id.Length > 256) throw new ArgumentException("Custom node ID is invalid.");

        node.Type = normType;
        node.Server = server;
        node.Name = rawName;
        node.CustomNodeId = id;

        return new CustomNodeRecord
        {
            Id = id,
            Enabled = input.Enabled,
            UpdatedAt = input.UpdatedAt > 0 ? input.UpdatedAt : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Node = node
        };
    }

    public bool HasEnabledCustomNodes() { lock (_gate) { return _index.CustomNodes.Any(static c => c.Enabled); } }
    public List<CustomNodeRecord> ListCustomNodes() { lock (_gate) { return _index.CustomNodes.Select(static c => c.Clone()).ToList(); } }

    public CustomNodeRecord? GetCustomNode(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        lock (_gate) { return _index.CustomNodes.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.Ordinal))?.Clone(); }
    }

    private (HashSet<string> Used, Dictionary<string, int> NextSuffix) BeginCustomNodeNamesLocked(string? excludeId = null, int extraCap = 0)
    {
        var used = new HashSet<string>(_index.CustomNodes.Count + extraCap, StringComparer.Ordinal);
        foreach (var c in _index.CustomNodes)
            if (excludeId == null || !string.Equals(c.Id, excludeId, StringComparison.Ordinal))
                used.Add(c.Node.Name);
        return (used, new Dictionary<string, int>(StringComparer.Ordinal));
    }

    private void CommitCustomNodesLocked()
    {
        Interlocked.Increment(ref _customNodesVersion);
        CommitIndexLocked();
    }

    public CustomNodeRecord SaveCustomNode(CustomNodeRecord input)
    {
        var normalized = ValidateAndNormalizeCustomNode(input);
        normalized.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (_gate)
        {
            var idx = _index.CustomNodes.FindIndex(c => string.Equals(c.Id, normalized.Id, StringComparison.Ordinal));
            if (idx < 0 && _index.CustomNodes.Count >= 2000)
                throw new InvalidOperationException("Custom node limit reached (2,000).");

            var (usedNames, nextSuffix) = BeginCustomNodeNamesLocked(normalized.Id);
            if (usedNames.Contains(normalized.Node.Name))
                normalized.Node.Name = CoreConfigBuilder.AllocateUniqueNodeName(normalized.Node.Name, usedNames, nextSuffix);

            if (idx >= 0) _index.CustomNodes[idx] = normalized;
            else _index.CustomNodes.Add(normalized);

            CommitCustomNodesLocked();
            return normalized.Clone();
        }
    }

    public List<CustomNodeRecord> SaveCustomNodesBatch(IEnumerable<ProxyNode> nodes)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var validated = nodes
            .Where(static n => n != null)
            .Select(n => ValidateAndNormalizeCustomNode(new CustomNodeRecord { Id = Guid.NewGuid().ToString(), Enabled = true, UpdatedAt = now, Node = n }))
            .ToList();
        if (validated.Count == 0) return [];

        lock (_gate)
        {
            if (_index.CustomNodes.Count + validated.Count > 2000)
                throw new InvalidOperationException("Custom node limit reached (2,000).");

            var (usedNames, nextSuffix) = BeginCustomNodeNamesLocked(extraCap: validated.Count);
            foreach (var rec in validated)
                rec.Node.Name = CoreConfigBuilder.AllocateUniqueNodeName(rec.Node.Name, usedNames, nextSuffix);

            _index.CustomNodes.AddRange(validated);
            CommitCustomNodesLocked();
            return validated.Select(static r => r.Clone()).ToList();
        }
    }

    public bool RemoveCustomNode(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        lock (_gate)
        {
            var removed = _index.CustomNodes.RemoveAll(c => string.Equals(c.Id, id, StringComparison.Ordinal)) > 0;
            if (removed) CommitCustomNodesLocked();
            return removed;
        }
    }

    // --- Full Snapshot Export / Atomic Replace (for Backup & Restore) ---

    public BackupData ExportSnapshot()
    {
        lock (_gate)
        {
            var subs = new List<HydratedSubscription>(_index.Subscriptions.Count);
            foreach (var s in _index.Subscriptions)
            {
                var h = GetSubscription(s.Id, includeRaw: true);
                if (h != null) subs.Add(h);
            }

            var crsList = new List<HydratedCustomRuleSet>(_index.CustomRuleSets.Count);
            foreach (var c in _index.CustomRuleSets)
            {
                var h = GetCustomRuleSet(c.Id);
                if (h != null) crsList.Add(h);
            }

            return new BackupData
            {
                Settings = _index.Settings.Clone(),
                Subscriptions = subs,
                ActiveSub = _index.ActiveSub,
                Selected = _index.Selected,
                CustomRuleSets = crsList,
                LocalRules = ListLocalRules(),
                CustomNodes = ListCustomNodes()
            };
        }
    }

    public void ReplaceSnapshot(BackupData snapshot)
    {
        lock (_gate)
        {
            var nextSettings = snapshot.Settings.Clone();
            RepairSettings(nextSettings);

            var nextSubs = new List<SubscriptionIndexEntry>(snapshot.Subscriptions.Count);
            foreach (var sub in snapshot.Subscriptions)
            {
                var hasDnsChecked = sub.ClashDns != null || sub.ClashHosts.Count > 0 ||
                !string.Equals(sub.Format, "clash", StringComparison.OrdinalIgnoreCase);
            var payload = sub.ToPayload(raw: null, dnsChecked: hasDnsChecked);
                payload.ClashHosts = SanitizeHosts(sub.ClashHosts);
                payload.ClashDns = sub.ClashDns?.Clone();
                var dataFile = StagePayloadBytes(ProfilesDirectory, sub.Id, null,
                    JsonSerializer.SerializeToUtf8Bytes(payload, DartJsonContext.Compact.SubscriptionPayload), "json", forceUniqueHashName: true);
                var rawFile = string.IsNullOrEmpty(sub.Raw)
                    ? null
                    : StagePayloadText(ProfilesDirectory, sub.Id, null, sub.Raw, "raw", forceUniqueHashName: true);

                var entry = new SubscriptionIndexEntry { DataFile = dataFile, RawFile = rawFile };
                sub.CopyMetadataTo(entry);
                entry.UpdatedAt = sub.UpdatedAt > 0 ? sub.UpdatedAt : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                entry.ConfigHash = Fingerprints.ConfigFingerprint(sub);
                entry.NodeCount = sub.Nodes.Count;
                entry.ProviderCount = sub.ClashProxyProviders.Count;
                entry.FallbackNodes = SanitizeFallbackNodes(sub.FallbackNodes);
                nextSubs.Add(entry);
            }

            var nextCrs = new List<CustomRuleSetIndexEntry>(snapshot.CustomRuleSets.Count);
            foreach (var crs in snapshot.CustomRuleSets)
            {
                var payloadFile = StagePayloadBytes(RemoteRulesDirectory, crs.Id, null,
                    JsonSerializer.SerializeToUtf8Bytes(new CustomRuleSetPayload { Rules = crs.Rules }, DartJsonContext.Compact.CustomRuleSetPayload), "json", forceUniqueHashName: true);
                var entry = new CustomRuleSetIndexEntry { PayloadFile = payloadFile };
                CopyCrsMetadata(crs, entry);
                entry.Format = "clash";
                entry.Target = LocalRulesEngine.NormalizeTarget(crs.Target);
                entry.Kind = "inline";
                entry.Count = crs.Rules.Count;
                entry.UpdatedAt = crs.UpdatedAt > 0 ? crs.UpdatedAt : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                nextCrs.Add(entry);
            }

            _index.Settings = nextSettings;
            SyncScalarSettingsLocked();
            _index.Subscriptions = nextSubs;
            _index.ActiveSub = snapshot.ActiveSub != null && nextSubs.Any(s => s.Id == snapshot.ActiveSub)
                ? snapshot.ActiveSub
                : nextSubs.FirstOrDefault()?.Id;
            _index.Selected = snapshot.Selected;
            _index.CustomRuleSets = nextCrs;
            _index.LocalRules = snapshot.LocalRules.Select(LocalRulesEngine.ValidateAndNormalize).ToList();
            _index.CustomNodes = (snapshot.CustomNodes ?? []).Select(ValidateAndNormalizeCustomNode).ToList();
            Interlocked.Increment(ref _customNodesVersion);
            _index.ManagedNodeOverride = null;
            _cachedProfile = null;

            CommitIndexLocked();
            PruneOrphanPayloadsLocked();
        }
    }
}
