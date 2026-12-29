using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AC = Dart.Core.Models.AppConstants;
using FS = Dart.Core.Models.FlexibleStringConverter;
using JC = System.Text.Json.Serialization.JsonConverterAttribute;
using JI = System.Text.Json.Serialization.JsonIgnoreAttribute;
using JIC = System.Text.Json.Serialization.JsonIgnoreCondition;
using JPN = System.Text.Json.Serialization.JsonPropertyNameAttribute;
using SC = System.StringComparer;
using SL = Dart.Core.Models.StringListLenientConverter;

namespace Dart.Core.Models;

public static partial class AppConstants {
    public const string AppName = "Dart Network Control";
    public const string ShortName = "Dart";
    public const string GitHubRepo = "blakebill/dart";
    public const string HomepageUrl = "https://github.com/blakebill/dart";
    public const string FletchCoreRepo = "blakebill/fletch";
    public const string CoreTypeFletch = "fletch";
    public const string FletchBinaryName = "fletch.exe";
    public const string FletchGeoDataFileName = "fletch.fgd";
    public const string FletchGeoDataArchiveName = "fletch.fgd.zst";
    public const string FletchGeoDataRepo = "blakebill/fletch-rules";
    public const string ProxyGroup = "🚀 Proxy";
    public const string AutoGroup = "♻️ Auto";
    public const string SmartGroup = "🧠 Smart";
    public const string FallbackGroup = "🛟 Fallback";
    public const string GlobalGroup = "GLOBAL";
    public const string DefaultTestUrl = "http://www.gstatic.com/generate_204";
    public const string SmartSecondaryTestUrl = "http://cp.cloudflare.com/generate_204";
    public const string DefaultDnsRemote = "https://1.1.1.1/dns-query";
    public const string DefaultDnsLocal = "https://223.5.5.5/dns-query";
    public const string TunDeviceName = "Dart TUN";
    public const string TunDisplayName = "Dart TUN";
    public const string DefaultTunStack = "smoltcp";
    public const string DefaultBindAddress = "*";
    public const string AutoStartTaskName = "Dart-AutoStart";
    public const string SingleInstanceMutexName = @"Local\DartNetworkControl_SingleInstance_Mutex";
    public const string ShowWindowEventName = @"Local\DartNetworkControl_ShowWindow_Event";
    public const string DefaultProxyBypass =
        "localhost;127.*;10.*;172.16.*;172.17.*;172.18.*;172.19.*;172.20.*;172.21.*;172.22.*;" +
        "172.23.*;172.24.*;172.25.*;172.26.*;172.27.*;172.28.*;172.29.*;172.30.*;172.31.*;192.168.*;169.254.*;<local>";
    public const int DefaultTunMtu = 1500;
    public const int MaxAutoUpdateMinutes = 365 * 24 * 60;
    public const string CustomOnlyProfileId = "__custom__";

    public static string AppVersion { get; } = NormalizeVersionString(DartBuildInfo.Version) ?? "3.4.0";
    public static readonly string[] ReservedGroupNames =
        [ProxyGroup, AutoGroup, SmartGroup, FallbackGroup, "direct", "DIRECT", "REJECT", "REJECT-DROP", GlobalGroup];
    public static readonly string[] ReservedNodeNames = [.. ReservedGroupNames, "PASS", "COMPATIBLE"];
    public static readonly string[] LoopbackAndLinkLocalRules = [
        "IP-CIDR,127.0.0.0/8,DIRECT,no-resolve", "IP-CIDR,169.254.0.0/16,DIRECT,no-resolve",
        "IP-CIDR6,fe80::/10,DIRECT,no-resolve", "IP-CIDR6,::1/128,DIRECT,no-resolve"
    ];
    public static readonly string[] PrivateLanRules = [
        .."127.0.0.0/8 10.0.0.0/8 172.16.0.0/12 192.168.0.0/16 169.254.0.0/16 100.64.0.0/10 224.0.0.0/4".Split(' ')
            .Select(static c => $"IP-CIDR,{c},DIRECT,no-resolve"),
        .."fc00::/7 fe80::/10 ff00::/8 ::1/128".Split(' ').Select(static c => $"IP-CIDR6,{c},DIRECT,no-resolve")
    ];

    internal static string? NormalizeVersionString(string? raw) {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        if (s.IndexOf('+') is >= 0 and var plus) s = s[..plus].Trim();
        if (s is ['v' or 'V', ..]) s = s[1..].Trim();
        return s.Length == 0 ? null : s.IndexOf('-') < 0 && s.AsSpan().Count('.') == 3
            && Version.TryParse(s, out var v) && v.Revision == 0 ? $"{v.Major}.{v.Minor}.{v.Build}" : s;
    }
    public static string NormalizeLogLevel(string? raw) => (raw?.Trim().ToLowerInvariant()) switch {
        "silent" or "off" => "silent",
        "error" or "fatal" => "error",
        "warn" or "warning" => "warn",
        "debug" => "debug",
        "trace" => "trace",
        _ => "info"
    };
    public static string ToKernelLogLevel(string? raw) => NormalizeLogLevel(raw) is var l && l == "warn" ? "warning" : l;
    public static string NormalizeTunStack(string? raw) =>
        string.Equals(raw?.Trim(), "system", StringComparison.OrdinalIgnoreCase) ? "system" : DefaultTunStack;
    public static string NormalizeTunDnsMode(string? raw) =>
        string.Equals(raw?.Trim(), "redir-host", StringComparison.OrdinalIgnoreCase) ? "redir-host" : "fake-ip";
    public static int NormalizeTunMtu(int raw) => raw is >= 1280 and <= 9000 ? raw : DefaultTunMtu;
    public static bool IsValidBindAddress(string? raw) {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var s = raw.Trim();
        if (s == DefaultBindAddress) return true;
        return !s.Any(char.IsWhiteSpace) && !s.Contains('%')
            && (s.Contains('.') || s.Contains(':')) && IPAddress.TryParse(s, out _);
    }
    public static string NormalizeBindAddress(string? raw) {
        if (string.IsNullOrWhiteSpace(raw)) return DefaultBindAddress;
        var s = raw.Trim();
        if (s == DefaultBindAddress) return DefaultBindAddress;
        return !s.Any(char.IsWhiteSpace) && !s.Contains('%')
            && (s.Contains('.') || s.Contains(':')) && IPAddress.TryParse(s, out var ip)
            ? ip.ToString() : DefaultBindAddress;
    }
    [GeneratedRegex(@"^v?(\d+)\.(\d+)\.(\d+)(?:-(.+))?$")] private static partial Regex SemverTagRegex();
    [GeneratedRegex(@"^dart\.(\d+)$", RegexOptions.IgnoreCase)] private static partial Regex DartSuffixRegex();
    internal static (int Maj, int Min, int Pat, int Rank, int Rev, string Suf)? ParseTag(string? raw) {
        if (Rt.Blank(raw) || SemverTagRegex().Match(raw.Trim()) is not { Success: true } m
            || !int.TryParse(m.Groups[1].Value, out var a) || !int.TryParse(m.Groups[2].Value, out var b)
            || !int.TryParse(m.Groups[3].Value, out var c)) return null;
        var suf = m.Groups[4].Value;
        return suf.Length == 0 ? (a, b, c, 1, 0, "")
            : DartSuffixRegex().Match(suf) is { Success: true } dm && int.TryParse(dm.Groups[1].Value, out var rev)
                ? (a, b, c, 2, rev, suf) : (a, b, c, 0, 0, suf);
    }
    public static int CompareVersionTags(string? leftRaw, string? rightRaw) {
        var (l, r) = (ParseTag(leftRaw), ParseTag(rightRaw));
        if (l == null || r == null) return Rt.ScIc.Compare(leftRaw ?? "", rightRaw ?? "");
        return (l.Value.Maj, l.Value.Min, l.Value.Pat, l.Value.Rank, l.Value.Rev)
            .CompareTo((r.Value.Maj, r.Value.Min, r.Value.Pat, r.Value.Rank, r.Value.Rev)) is not 0 and var c
            ? c : Rt.ScIc.Compare(l.Value.Suf, r.Value.Suf);
    }
    public static int? ParseDurationSeconds(string? raw) {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.AsSpan().Trim();
        var i = 0;
        while (i < s.Length && char.IsAsciiDigit(s[i])) i++;
        if (i == 0) return null;
        if (i < s.Length && s[i] == '.') {
            var fs = ++i;
            while (i < s.Length && char.IsAsciiDigit(s[i])) i++;
            if (i == fs) return null;
        }
        if (!double.TryParse(s[..i], NumberStyles.Float, CultureInfo.InvariantCulture, out var val) || val <= 0) return null;
        var u = s[i..].TrimStart();
        var scale = u.IsEmpty || u.Equals("s", Rt.IC) ? 1.0 : u.Equals("ms", Rt.IC) ? 0.001
            : u.Equals("m", Rt.IC) ? 60.0 : u.Equals("h", Rt.IC) ? 3600.0 : u.Equals("d", Rt.IC) ? 86400.0 : -1.0;
        return scale < 0 ? null : (int)Math.Min(int.MaxValue, Math.Max(1.0, Math.Round(val * scale)));
    }
}

internal static class Rt {
    public const StringComparison IC = StringComparison.OrdinalIgnoreCase;
    public const StringComparison Ord = StringComparison.Ordinal;
    public static readonly StringComparer ScIc = StringComparer.OrdinalIgnoreCase;
    public static readonly StringComparer ScOrd = StringComparer.Ordinal;
    public static readonly UTF8Encoding Utf8NoBom = new(false);
    public static readonly Encoding Utf8 = Encoding.UTF8;
    public static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public static bool HasText([NotNullWhen(true)] string? s) => !string.IsNullOrWhiteSpace(s);
    public static bool Blank([NotNullWhen(false)] string? s) => string.IsNullOrWhiteSpace(s);
    public static bool EqIc(string? a, string? b) => string.Equals(a, b, IC);
    public static bool Eq(string? a, string? b) => string.Equals(a, b, Ord);
    public static void Try(Action a) { try { a(); } catch { } }
    public static T Try<T>(Func<T> a, T fb = default!) { try { return a(); } catch { return fb; } }
    public static async Task TryAsync(Func<Task> a) { try { await CA(a()); } catch { } }
    public static async Task<T?> TryAsync<T>(Func<Task<T>> a) { try { return await CA(a()); } catch { return default; } }
    public static ConfiguredTaskAwaitable CA(Task t) => t.ConfigureAwait(false);
    public static ConfiguredTaskAwaitable<T> CA<T>(Task<T> t) => t.ConfigureAwait(false);
    public static ConfiguredValueTaskAwaitable CA(ValueTask t) => t.ConfigureAwait(false);
    public static ConfiguredValueTaskAwaitable<T> CA<T>(ValueTask<T> t) => t.ConfigureAwait(false);
    public static CancellationTokenSource TimeoutCts(int ms, CancellationToken ct = default) {
        var c = CancellationTokenSource.CreateLinkedTokenSource(ct);
        c.CancelAfter(ms);
        return c;
    }
    public static CancellationTokenSource CreateRecoveryCts(int timeoutMs = 15_000) => new(timeoutMs);
    public static async Task<bool> DelaySafeAsync(int ms, CancellationToken ct) {
        if (ct.IsCancellationRequested) return false;
        await Task.Delay(Math.Max(1, ms), ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        return !ct.IsCancellationRequested;
    }
}

internal static class ModelCloneHelpers {
    public static Dictionary<string, T> CloneDict<T>(Dictionary<string, T>? src, Func<T, T> cloneVal) where T : class {
        Dictionary<string, T> dst = new(src?.Count ?? 0, SC.Ordinal);
        if (src != null) foreach (var (k, v) in src) if (!string.IsNullOrWhiteSpace(k) && v != null) dst[k] = cloneVal(v);
        return dst;
    }
    public static Dictionary<string, List<string>> CloneStringListDict(Dictionary<string, List<string>>? src) =>
        CloneDict(src, static v => [.. v]).Where(static kv => kv.Value.Count > 0)
            .ToDictionary(static kv => kv.Key, static kv => kv.Value, SC.Ordinal);
}

public sealed class AppSettings {
    public int MixedPort { get; set; } = 7890;
    public int ClashApiPort { get; set; } = 9090;
    public bool AllowLan { get; set; }
    public string BindAddress { get; set; } = AC.DefaultBindAddress;
    public bool EnableTun { get; set; }
    public bool TunStrictRoute { get; set; } = true;
    public bool TunAutoRoute { get; set; } = true;
    public bool TunAutoDetectInterface { get; set; } = true;
    public bool TunDnsHijack { get; set; } = true;
    public string TunDnsMode { get; set; } = "fake-ip";
    public bool TunBypassLan { get; set; } = true;
    public string TunStack { get; set; } = AC.DefaultTunStack;
    public int TunMtu { get; set; } = AC.DefaultTunMtu;
    public List<string> TunBypassCidrs { get; set; } = [];
    public List<string> TunBypassProcesses { get; set; } = [];
    public List<string> TunBypassDomains { get; set; } = [];
    public string LogLevel { get; set; } = "info";
    public bool AutoSetSystemProxy { get; set; } = true;
    public bool UseDefaultSystemProxyBypass { get; set; } = true;
    public List<string> SystemProxyBypass { get; set; } = [];
    public bool AutoLaunch { get; set; }
    public bool SilentStart { get; set; }
    public bool Notifications { get; set; } = true;
    public bool EnableIpv6 { get; set; }
    public bool BlockQuic { get; set; } = true;
    public bool UseProfileDns { get; set; } = true;
    public bool EnableDnsOverride { get; set; }
    public string DnsRemote { get; set; } = AC.DefaultDnsRemote;
    public string DnsLocal { get; set; } = AC.DefaultDnsLocal;
    public string DnsStrategy { get; set; } = "prefer_ipv4";
    public string Language { get; set; } = "zh";
    public string Theme { get; set; } = "system";
    public string ClashMode { get; set; } = "rule";
    public bool UseBuiltinRules { get; set; }
    public string TestUrl { get; set; } = AC.DefaultTestUrl;
    public string SmartMode { get; set; } = "balanced";
    public List<string> SmartRegions { get; set; } = [];
    public Dictionary<string, string> RuleOverrides { get; set; } = new(SC.Ordinal);
    public Dictionary<string, string> RuleGroupSelections { get; set; } = new(SC.Ordinal);
    public string ControlMode { get; set; } = ControlConstants.DefaultMode;
    [JI(Condition = JIC.WhenWritingNull)] public string? MainConfigYaml { get; set; }
    [JI(Condition = JIC.WhenWritingNull)] public string? GlobalProfileMergeYaml { get; set; }
    public AppSettings Clone() {
        var c = (AppSettings)MemberwiseClone();
        (c.BindAddress, c.TunStack, c.TunMtu, c.TunDnsMode, c.ControlMode) = (AC.NormalizeBindAddress(BindAddress),
            AC.NormalizeTunStack(TunStack), AC.NormalizeTunMtu(TunMtu), AC.NormalizeTunDnsMode(TunDnsMode),
            ControlConstants.NormalizeMode(ControlMode));
        (c.TunBypassCidrs, c.TunBypassProcesses, c.TunBypassDomains, c.SystemProxyBypass, c.SmartRegions) =
            ([.. TunBypassCidrs], [.. TunBypassProcesses], [.. TunBypassDomains], [.. SystemProxyBypass ?? []], [.. SmartRegions]);
        (c.RuleOverrides, c.RuleGroupSelections) = (new(RuleOverrides, SC.Ordinal), new(RuleGroupSelections, SC.Ordinal));
        return c;
    }
}

public sealed class ProxyRegistryValue {
    public bool Exists { get; set; }
    [JC(typeof(FS))] public string? Value { get; set; }
}
public sealed class ProxyRegistrySnapshot {
    public string? OwnedServer { get; set; }
    public ProxyRegistryValue Enable { get; set; } = new();
    public ProxyRegistryValue Server { get; set; } = new();
    public ProxyRegistryValue Override { get; set; } = new();
}
public sealed class ManagedNodeOverride {
    public string Name { get; set; } = "";
    public string ProfileId { get; set; } = "";
    public string Group { get; set; } = AC.SmartGroup;
    public ManagedNodeOverride Clone() => (ManagedNodeOverride)MemberwiseClone();
}
public sealed class ActiveSessionInfo {
    public int Pid { get; set; }
    public long StartedAt { get; set; }
    public string Version { get; set; } = AC.AppVersion;
}

public sealed class AppStoreIndex {
    public int SchemaVersion { get; set; }
    public List<SubscriptionIndexEntry> Subscriptions { get; set; } = [];
    public AppSettings Settings { get; set; } = new();
    [JC(typeof(FS))] public string? Selected { get; set; }
    public string? ActiveSub { get; set; }
    public List<CustomRuleSetIndexEntry> CustomRuleSets { get; set; } = [];
    public List<LocalRuleRecord> LocalRules { get; set; } = [];
    public List<CustomNodeRecord> CustomNodes { get; set; } = [];
    public bool LastRunning { get; set; }
    public string? OwnedSystemProxyServer { get; set; }
    public ProxyRegistrySnapshot? OwnedSystemProxyRestore { get; set; }
    public List<string>? PendingUwpLoopbackSids { get; set; }
    public ManagedNodeOverride? ManagedNodeOverride { get; set; }
    public string? LastSeenAppVersion { get; set; }
    public long GeoUpdatedAt { get; set; }
    public long GeoAttemptedAt { get; set; }
    public long NextObjectGeneration { get; set; } = 1;
    public long SettingsRevision { get; set; } = 1;
    public long SelectionRevision { get; set; } = 1;
    public long LocalRulesRevision { get; set; } = 1;
    [JPN("geoUpdatedAt_mihomo"), JI(Condition = JIC.WhenWritingNull)]
    public long? LegacyGeoUpdatedAtMihomo { get => null; set { if (GeoUpdatedAt == 0 && value is > 0) GeoUpdatedAt = value.Value; } }
    [JPN("geoAttemptedAt_mihomo"), JI(Condition = JIC.WhenWritingNull)]
    public long? LegacyGeoAttemptedAtMihomo { get => null; set { if (GeoAttemptedAt == 0 && value is > 0) GeoAttemptedAt = value.Value; } }
}

public sealed class RealityOptions {
    public string? PublicKey { get; set; }
    public string? ShortId { get; set; }
}
public sealed class WsOptions {
    public string Path { get; set; } = "/";
    public Dictionary<string, string>? Headers { get; set; }
}
public sealed class GrpcOptions {
    public string ServiceName { get; set; } = "";
}
public sealed class H2Options {
    public string Path { get; set; } = "/";
    public List<string>? Host { get; set; }
}

public sealed class ProxyNode {
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public string Server { get; set; } = "";
    public int Port { get; set; }
    public int? AlterId { get; set; }
    public bool? Tls { get; set; }
    public bool? Udp { get; set; }
    public bool? SkipCertVerify { get; set; }
    public int? MinIdleSession { get; set; }
    public int? PortHopInterval { get; set; }
    public string? ProviderName { get; set; }
    [JC(typeof(FS))] public string? Cipher { get; set; }
    [JC(typeof(FS))] public string? Password { get; set; }
    [JC(typeof(FS))] public string? Uuid { get; set; }
    [JC(typeof(FS))] public string? Username { get; set; }
    [JC(typeof(FS))] public string? AuthStr { get; set; }
    [JC(typeof(FS))] public string? Flow { get; set; }
    [JC(typeof(FS))] public string? Network { get; set; }
    [JC(typeof(FS))] public string? Plugin { get; set; }
    [JC(typeof(FS))] public string? Obfs { get; set; }
    [JC(typeof(FS))] public string? Up { get; set; }
    [JC(typeof(FS))] public string? Down { get; set; }
    [JC(typeof(FS))] public string? IdleCheck { get; set; }
    [JC(typeof(FS))] public string? PacketEncoding { get; set; }
    [JC(typeof(FS))] public string? Servername { get; set; }
    [JC(typeof(FS))] public string? ClientFingerprint { get; set; }
    [JC(typeof(FS))] public string? ObfsPassword { get; set; }
    [JC(typeof(FS))] public string? CongestionControl { get; set; }
    [JC(typeof(FS))] public string? UdpRelayMode { get; set; }
    [JC(typeof(FS))] public string? IdleTimeout { get; set; }
    [JC(typeof(FS))] public string? DialerProxy { get; set; }
    public List<string>? Alpn { get; set; }
    public Dictionary<string, JsonElement>? PluginOpts { get; set; }
    public RealityOptions? Reality { get; set; }
    public WsOptions? WsOpts { get; set; }
    public GrpcOptions? GrpcOpts { get; set; }
    public H2Options? H2Opts { get; set; }
    public Dictionary<string, JsonElement>? RawProxy { get; set; }
    [JI] public string? CustomNodeId { get; set; }
    [JPN("mihomoProxy"), JI(Condition = JIC.WhenWritingNull)]
    public Dictionary<string, JsonElement>? LegacyMihomoProxy {
        get => null;
        set { if (RawProxy == null && value is { Count: > 0 }) RawProxy = value; }
    }
    public ProxyNode Clone() {
        var c = (ProxyNode)MemberwiseClone();
        c.Alpn = Alpn != null ? [.. Alpn] : null;
        c.PluginOpts = PluginOpts != null ? new(PluginOpts, SC.Ordinal) : null;
        c.Reality = Reality != null ? new() { PublicKey = Reality.PublicKey, ShortId = Reality.ShortId } : null;
        c.WsOpts = WsOpts == null ? null
            : new() { Path = WsOpts.Path, Headers = WsOpts.Headers != null ? new(WsOpts.Headers, SC.Ordinal) : null };
        c.GrpcOpts = GrpcOpts != null ? new() { ServiceName = GrpcOpts.ServiceName } : null;
        c.H2Opts = H2Opts != null
            ? new() { Path = H2Opts.Path, Host = H2Opts.Host != null ? [.. H2Opts.Host] : null } : null;
        c.RawProxy = RawProxy != null ? new(RawProxy, SC.Ordinal) : null;
        return c;
    }
}

public sealed class CustomNodeRecord {
    public string Id { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public long UpdatedAt { get; set; }
    public ProxyNode Node { get; set; } = new();
    public CustomNodeRecord Clone() {
        var c = (CustomNodeRecord)MemberwiseClone();
        c.Node = Node.Clone();
        c.Node.CustomNodeId = Id;
        return c;
    }
}

public sealed class PolicyGroup {
    public string Name { get; set; } = "";
    public string Type { get; set; } = "select";
    public List<string> Members { get; set; } = [];
    public List<string>? Providers { get; set; }
    public string? Default { get; set; }
    public string? Url { get; set; }
    public int? Interval { get; set; }
    public int? Timeout { get; set; }
    public int? Tolerance { get; set; }
    public bool? Lazy { get; set; }
    public bool? DisableUdp { get; set; }
    public bool? Hidden { get; set; }
    public bool? IncludeAll { get; set; }
    public bool? IncludeAllProxies { get; set; }
    public bool? IncludeAllProviders { get; set; }
    public string? Filter { get; set; }
    public string? ExcludeFilter { get; set; }
    public string? ExcludeType { get; set; }
    [JC(typeof(FS))] public string? ExpectedStatus { get; set; }
    public string? EmptyFallback { get; set; }
    public string? Icon { get; set; }
    public int? MaxFailedTimes { get; set; }
    public string? Strategy { get; set; }
    public PolicyGroup Clone() {
        var c = (PolicyGroup)MemberwiseClone();
        c.Members = [.. Members];
        c.Providers = Providers != null ? [.. Providers] : null;
        return c;
    }
}

public sealed class RuleProviderDef {
    public string Type { get; set; } = "http";
    public string Behavior { get; set; } = "classical";
    public string Url { get; set; } = "";
    public string Format { get; set; } = "yaml";
    public int? Interval { get; set; }
    public string? Path { get; set; }
    public string? Proxy { get; set; }
    public RuleProviderDef Clone() => (RuleProviderDef)MemberwiseClone();
}

public sealed class ProfileDnsConfig {
    public string? Listen { get; set; }
    public List<string> DefaultNameserver { get; set; } = [];
    public List<string> Nameserver { get; set; } = [];
    public List<string> ProxyServerNameserver { get; set; } = [];
    public List<string> DirectNameserver { get; set; } = [];
    public List<string> Fallback { get; set; } = [];
    public List<string> FakeIpFilter { get; set; } = [];
    public Dictionary<string, List<string>> NameserverPolicy { get; set; } = new(SC.Ordinal);
    public Dictionary<string, List<string>> ProxyServerNameserverPolicy { get; set; } = new(SC.Ordinal);
    [JI]
    public bool HasAnyEffectiveEntries => Nameserver is { Count: > 0 } || NameserverPolicy is { Count: > 0 }
        || ProxyServerNameserverPolicy is { Count: > 0 } || FakeIpFilter is { Count: > 0 }
        || DefaultNameserver is { Count: > 0 } || DirectNameserver is { Count: > 0 }
        || ProxyServerNameserver is { Count: > 0 } || Fallback is { Count: > 0 };
    public ProfileDnsConfig Clone() {
        var c = (ProfileDnsConfig)MemberwiseClone();
        (c.DefaultNameserver, c.Nameserver, c.ProxyServerNameserver, c.DirectNameserver, c.Fallback, c.FakeIpFilter) =
            ([.. (DefaultNameserver ?? [])], [.. (Nameserver ?? [])], [.. (ProxyServerNameserver ?? [])],
             [.. (DirectNameserver ?? [])], [.. (Fallback ?? [])], [.. (FakeIpFilter ?? [])]);
        c.NameserverPolicy = ModelCloneHelpers.CloneStringListDict(NameserverPolicy);
        c.ProxyServerNameserverPolicy = ModelCloneHelpers.CloneStringListDict(ProxyServerNameserverPolicy);
        return c;
    }
}

public sealed class SubscriptionUserInfo {
    public long? Upload { get; set; }
    public long? Download { get; set; }
    public long? Total { get; set; }
    public long? Expire { get; set; }
    public SubscriptionUserInfo Clone() => (SubscriptionUserInfo)MemberwiseClone();
}
public sealed class FallbackNodeEntry {
    public string Name { get; set; } = "";
    public string? Fingerprint { get; set; }
    public FallbackNodeEntry Clone() => (FallbackNodeEntry)MemberwiseClone();
}

public class SubscriptionMetadata {
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public string Format { get; set; } = "clash";
    [JI(Condition = JIC.WhenWritingNull)] public string? PreferredUserAgent { get; set; }
    public int AutoUpdateMinutes { get; set; }
    public bool UpdateViaProxy { get; set; }
    public long AutoUpdateLastAttemptAt { get; set; }
    public long UpdatedAt { get; set; }
    public SubscriptionUserInfo? UserInfo { get; set; }
    public string ConfigHash { get; set; } = "";
    public int NodeCount { get; set; }
    public int ProviderCount { get; set; }
    public long ObjectGeneration { get; set; } = 1;
    public long MetadataRevision { get; set; } = 1;
    public long SourceRevision { get; set; } = 1;
    public long ContentRevision { get; set; } = 1;
    [JI(Condition = JIC.WhenWritingNull)] public string? WebPageUrl { get; set; }
    [JI(Condition = JIC.WhenWritingNull)] public List<FallbackNodeEntry>? FallbackNodes { get; set; }
    [JI(Condition = JIC.WhenWritingNull)] public string? OverrideYaml { get; set; }
    [JI] public bool CanRollback { get; set; }
    public void CopyMetadataTo(SubscriptionMetadata d) {
        (d.Id, d.Name, d.Url, d.Format, d.PreferredUserAgent, d.AutoUpdateMinutes, d.UpdateViaProxy) =
            (Id, Name, Url, Format, PreferredUserAgent, AutoUpdateMinutes, UpdateViaProxy);
        (d.AutoUpdateLastAttemptAt, d.UserInfo, d.UpdatedAt, d.ConfigHash, d.WebPageUrl) =
            (AutoUpdateLastAttemptAt, UserInfo?.Clone(), UpdatedAt, ConfigHash, WebPageUrl);
        (d.NodeCount, d.ProviderCount, d.CanRollback) = (NodeCount, ProviderCount, CanRollback);
        (d.ObjectGeneration, d.MetadataRevision, d.SourceRevision, d.ContentRevision) =
            (ObjectGeneration, MetadataRevision, SourceRevision, ContentRevision);
        d.FallbackNodes = FallbackNodes is { Count: > 0 }
            ? [.. FallbackNodes.Where(static f => f != null && !string.IsNullOrWhiteSpace(f.Name)).Select(static f => f.Clone())]
            : null;
        d.OverrideYaml = OverrideYaml;
    }
}
public sealed class SubscriptionIndexEntry : SubscriptionMetadata {
    public string? DataFile { get; set; }
    public string? RawFile { get; set; }
}

public sealed class SubscriptionPayload {
    public const int CurrentDnsSchemaVersion = 2;
    public List<ProxyNode> Nodes { get; set; } = [];
    public List<PolicyGroup> PolicyGroups { get; set; } = [];
    [JC(typeof(SL))] public List<string> ClashRules { get; set; } = [];
    public Dictionary<string, RuleProviderDef> ClashRuleProviders { get; set; } = new(SC.Ordinal);
    public Dictionary<string, Dictionary<string, JsonElement>> ClashProxyProviders { get; set; } = new(SC.Ordinal);
    public Dictionary<string, List<string>> ClashHosts { get; set; } = new(SC.Ordinal);
    public ProfileDnsConfig? ClashDns { get; set; }
    [JI(Condition = JIC.WhenWritingDefault)] public bool DnsChecked { get; set; }
    [JI(Condition = JIC.WhenWritingDefault)] public int DnsSchemaVersion { get; set; }
}

public sealed class HydratedSubscription : SubscriptionMetadata {
    public List<ProxyNode> Nodes { get; set; } = [];
    public List<PolicyGroup> PolicyGroups { get; set; } = [];
    [JC(typeof(SL))] public List<string> ClashRules { get; set; } = [];
    public Dictionary<string, RuleProviderDef> ClashRuleProviders { get; set; } = new(SC.Ordinal);
    public Dictionary<string, Dictionary<string, JsonElement>> ClashProxyProviders { get; set; } = new(SC.Ordinal);
    public Dictionary<string, List<string>> ClashHosts { get; set; } = new(SC.Ordinal);
    public ProfileDnsConfig? ClashDns { get; set; }
    public string? Raw { get; set; }
    [JI] public NodeDropDiagnostics? LastDropDiagnostics { get; set; }
    public SubscriptionPayload ToPayload(bool dnsChecked = true) => new() {
        Nodes = Nodes ?? [], PolicyGroups = PolicyGroups ?? [], ClashRules = ClashRules ?? [],
        ClashRuleProviders = ClashRuleProviders ?? new(SC.Ordinal), ClashProxyProviders = ClashProxyProviders ?? new(SC.Ordinal),
        ClashHosts = ClashHosts ?? new(SC.Ordinal), ClashDns = ClashDns, DnsChecked = dnsChecked,
        DnsSchemaVersion = dnsChecked ? SubscriptionPayload.CurrentDnsSchemaVersion : 0
    };
    public HydratedSubscription Clone(bool includeRaw) {
        HydratedSubscription c = new() {
            Nodes = [.. (Nodes ?? []).OfType<ProxyNode>().Select(static n => n.Clone())],
            PolicyGroups = [.. (PolicyGroups ?? []).OfType<PolicyGroup>().Select(static g => g.Clone())],
            ClashRules = [.. (ClashRules ?? []).Where(static r => !string.IsNullOrWhiteSpace(r))],
            ClashRuleProviders = ModelCloneHelpers.CloneDict(ClashRuleProviders, static v => v.Clone()),
            ClashProxyProviders = ModelCloneHelpers.CloneDict(ClashProxyProviders, static v => new(v, SC.Ordinal)),
            ClashHosts = ModelCloneHelpers.CloneStringListDict(ClashHosts),
            ClashDns = ClashDns?.Clone(), Raw = includeRaw ? Raw : null
        };
        CopyMetadataTo(c);
        return c;
    }
    internal HydratedSubscription ShallowCopy(bool includeRaw = false) {
        HydratedSubscription c = new() {
            Nodes = Nodes ?? [],
            PolicyGroups = PolicyGroups ?? [],
            ClashRules = ClashRules ?? [],
            ClashRuleProviders = ClashRuleProviders ?? new(SC.Ordinal),
            ClashProxyProviders = ClashProxyProviders ?? new(SC.Ordinal),
            ClashHosts = ClashHosts ?? new(SC.Ordinal),
            ClashDns = ClashDns,
            Raw = includeRaw ? Raw : null
        };
        CopyMetadataTo(c);
        return c;
    }
}

public class CustomRuleSetMetadata {
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public string Format { get; set; } = "clash";
    public string Target { get; set; } = "proxy";
    public bool Enabled { get; set; } = true;
    public string Kind { get; set; } = "inline";
    public int Count { get; set; }
    public string? Error { get; set; }
    public int AutoUpdateMinutes { get; set; }
    public long AutoUpdateLastAttemptAt { get; set; }
    public long UpdatedAt { get; set; }
    public long ObjectGeneration { get; set; } = 1;
    public long MetadataRevision { get; set; } = 1;
    public long SourceRevision { get; set; } = 1;
    public long ContentRevision { get; set; } = 1;
    public void CopyMetadataTo(CustomRuleSetMetadata d) {
        (d.Id, d.Name, d.Url, d.Format, d.Target, d.Enabled, d.Kind) = (Id, Name, Url, Format, Target, Enabled, Kind);
        (d.Count, d.Error, d.AutoUpdateMinutes, d.AutoUpdateLastAttemptAt, d.UpdatedAt) =
            (Count, Error, AutoUpdateMinutes, AutoUpdateLastAttemptAt, UpdatedAt);
        (d.ObjectGeneration, d.MetadataRevision, d.SourceRevision, d.ContentRevision) =
            (ObjectGeneration, MetadataRevision, SourceRevision, ContentRevision);
    }
}
public sealed class CustomRuleSetIndexEntry : CustomRuleSetMetadata { public string? PayloadFile { get; set; } }
public sealed class CustomRuleSetPayload { [JC(typeof(SL))] public List<string> Rules { get; set; } = []; }
public sealed class HydratedCustomRuleSet : CustomRuleSetMetadata { [JC(typeof(SL))] public List<string> Rules { get; set; } = []; }
public sealed record EnabledRuleSetStamp(string Id, long ObjectGeneration, long ContentRevision, string Target);

public sealed class LocalRuleRecord {
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Mode { get; set; } = "structured";
    public string MatchType { get; set; } = "domain_suffix";
    public List<string> Values { get; set; } = [];
    public string Target { get; set; } = "proxy";
    public List<string> Rules { get; set; } = [];
    public bool Enabled { get; set; } = true;
    public LocalRuleRecord Clone() {
        var c = (LocalRuleRecord)MemberwiseClone();
        (c.Values, c.Rules) = ([.. Values], [.. Rules]);
        return c;
    }
}

public sealed class ProfileHistoryEnvelope {
    public int Version { get; set; } = 1;
    public long SavedAt { get; set; }
    public HydratedSubscription Profile { get; set; } = new();
}
public sealed class ProfileUpdateSummary {
    public bool Changed { get; set; }
    public int NodesAfter { get; set; }
    public int NodesAdded { get; set; }
    public int NodesRemoved { get; set; }
    public NodeDropDiagnostics? DropDiagnostics { get; set; }
}
public sealed class BackupDocument {
    public string Kind { get; set; } = "dart-network-control-backup";
    public int SchemaVersion { get; set; } = 1;
    public string AppVersion { get; set; } = "";
    public string CreatedAt { get; set; } = "";
    public BackupData Data { get; set; } = new();
}
public sealed class BackupData {
    private string? _activeSub;
    [JI] internal bool ActiveSubSpecified { get; private set; }
    public AppSettings Settings { get; set; } = new();
    [JI(Condition = JIC.Never)]
    public string? ActiveSub {
        get => _activeSub;
        set { _activeSub = value; ActiveSubSpecified = true; }
    }
    public List<HydratedSubscription> Subscriptions { get; set; } = [];
    [JC(typeof(FS))] public string? Selected { get; set; }
    public List<HydratedCustomRuleSet> CustomRuleSets { get; set; } = [];
    public List<LocalRuleRecord> LocalRules { get; set; } = [];
    public List<CustomNodeRecord> CustomNodes { get; set; } = [];
}
public sealed class BackupSummary {
    public string Token { get; set; } = "";
    public string FileName { get; set; } = "";
    public string FilePath { get; set; } = "";
    public string AppVersion { get; set; } = "";
    public string CreatedAt { get; set; } = "";
    public int Configs { get; set; }
    public int Nodes { get; set; }
    public int CustomNodes { get; set; }
    public int Providers { get; set; }
    public int RemoteRules { get; set; }
    public int LocalRules { get; set; }
}
public sealed record BackupManifest(
    string Settings, string Subscriptions, string CustomNodes,
    string LocalRules, string CustomRuleSets, string Files) {
    public const string FormatVersion = "bm1";
    public string ToToken() =>
        $"{FormatVersion}:s={Settings};p={Subscriptions};n={CustomNodes};l={LocalRules};r={CustomRuleSets};f={Files}";
}
public sealed record BackupStoreVerificationSnapshot(
    BackupManifest? Manifest, bool IsStoreTrulyEmpty, bool PayloadFilesHealthy, string? FilesFailureDetail = null) {
    public string? ManifestToken => Manifest?.ToToken();
}

public readonly record struct CoreStartReadiness(
    bool CoreInstalled,
    bool HasActiveProfile,
    bool HasSubscriptions,
    bool HasEnabledCustomNodes) {
    public bool IsReady => CoreInstalled && HasActiveProfile;
}

public enum StartupIssueKind {
    None,
    TunAutoResumeSkipped,
    CoreStartFailed,
    InitializationFailed
}

public sealed class CoreRuntimeStatus {
    public bool Running { get; set; }
    public bool SystemProxyOn { get; set; }
    public bool TunOn { get; set; }
    public bool CoreInstalled { get; set; }
    public string? CoreVersion { get; set; }
    public string? CoreBinaryPath { get; set; }
    public bool KernelSmart { get; set; }
    public bool KernelSmartMode { get; set; }
    public bool TunStrictRouteSupported { get; set; } = true;
    public bool TunAutoDetectInterfaceSupported { get; set; } = true;
    public bool ProxyIpVersionSupported { get; set; } = true;
    public string? GeodataBackend { get; set; }
    public int FgdGeositeCategories { get; set; }
    public int FgdGeoipCategories { get; set; }
    public bool GeodataDegraded { get; set; }
    public int GeodataDegradedRules { get; set; }
    public int GeodataDegradedDnsPolicies { get; set; }
    public string ClashMode { get; set; } = "rule";
    public string? Selected { get; set; }
    public string? ResolvedNode { get; set; }
    public string? AutoNow { get; set; }
    public string? SmartNow { get; set; }
    public string? FallbackNow { get; set; }
    public string? ActiveProfileId { get; set; }
    public ManagedNodeOverride? NodeOverride { get; set; }
    public string RuntimeState { get; set; } = "stopped";
    public string ConsistencyState { get; set; } = "synced";
    public long CoreGeneration { get; set; }
    public string? AppliedProfileId { get; set; }
    public string? AppliedConfigHash { get; set; }
    public string? AppliedClashMode { get; set; }
    public string? AppliedSelectedNode { get; set; }
    public string? ConsistencyMessage { get; set; }
    public long DesiredConfigVersion { get; set; }
    public long AppliedConfigVersion { get; set; }
    public bool HasUnappliedChanges { get; set; }
    public string ConfigApplyState { get; set; } = "synced";
    public string? ConfigApplyMessage { get; set; }
    public string RecoveryState { get; set; } = "healthy";
    public int PendingRecoveryCount { get; set; }
    public string? RecoveryMessage { get; set; }
    public List<PendingRecoveryItem> PendingRecoveryItems { get; set; } = [];
    public string StartupIssueState { get; set; } = "none";
    public string? StartupIssueMessage { get; set; }
}
public sealed class PendingRecoveryItem {
    public string TransactionId { get; set; } = "";
    public string OperationType { get; set; } = "";
    public string Phase { get; set; } = "";
    public string? ResourceId { get; set; }
    public string? Reason { get; set; }
    public bool CanRetry { get; set; }
}
public sealed class PendingTransactionRecord {
    public string TransactionId { get; set; } = "";
    public string OperationType { get; set; } = "";
    public string? ResourceId { get; set; }
    public string? PreviousValue { get; set; }
    public string? TargetValue { get; set; }
    public string Phase { get; set; } = "";
    public string? PreviousRevision { get; set; }
    public string? TargetRevision { get; set; }
    public string? FailureReason { get; set; }
    public bool RequiresActiveProfile { get; set; }
    public List<string> ProtectedFiles { get; set; } = [];
    public long CreatedAtUnixMs { get; set; }
    public int RetryCount { get; set; }
    public PendingTransactionRecord Clone() {
        var c = (PendingTransactionRecord)MemberwiseClone();
        c.ProtectedFiles = [.. (ProtectedFiles ?? [])];
        return c;
    }
}
public sealed class PendingTransactionJournal {
    public int Version { get; set; } = 1;
    public List<PendingTransactionRecord> Records { get; set; } = [];
}
public readonly record struct TrafficSample(long Up, long Down, long TotalUp = 0, long TotalDown = 0);
public sealed class LogEntry {
    public long Sequence { get; set; }
    public DateTimeOffset Timestamp { get; set; }
    public string Level { get; set; } = "info";
    public string Line { get; set; } = "";
}

public sealed class ConnectionMetadata {
    public string Host { get; set; } = "";
    [JPN("destinationIP")] public string DestinationIp { get; set; } = "";
    [JC(typeof(FS))] public string DestinationPort { get => field ?? ""; set => field = value ?? ""; } = "";
    [JPN("sourceIP")] public string SourceIp { get; set; } = "";
    [JC(typeof(FS))] public string SourcePort { get => field ?? ""; set => field = value ?? ""; } = "";
    public string Type { get; set; } = "";
    public string Network { get; set; } = "tcp";
    public string Process { get; set; } = "";
    public string ProcessPath { get; set; } = "";
}
public sealed class ConnectionItem {
    public string Id { get; set; } = "";
    public string Start { get; set; } = "";
    public long Upload { get; set; }
    public long Download { get; set; }
    public string Rule { get; set; } = "";
    public string RulePayload { get; set; } = "";
    public List<string> Chains { get; set; } = [];
    public ConnectionMetadata Metadata { get; set; } = new();
    [JI] public long UploadRate { get; set; }
    [JI] public long DownloadRate { get; set; }
    [JI] public long ClosedAtUnixMs { get; set; }
    [JI] public long StartTicks { get; set; } = long.MinValue;
    [JI] internal string? CachedProcessName;
    [JI] internal string? CachedHostOrIp;
    [JI] internal string? CachedRoute;
    [JI] internal string? CachedOutbound;
}
public sealed class ConnectionsResponse {
    public long UploadTotal { get; set; }
    public long DownloadTotal { get; set; }
    public List<ConnectionItem>? Connections { get; set; }
}
public sealed class ConnectionsSummaryResponse {
    public long UploadTotal { get; set; }
    public long DownloadTotal { get; set; }
    public int ActiveConnections { get; set; }
}
public sealed class ConnectionSummaryView {
    public int TotalConnections { get; set; }
    public long Up { get; set; }
    public long Down { get; set; }
}
public sealed class ConnectionSnapshotView {
    public long Sequence { get; set; }
    public int TotalConnections { get; set; }
    public long Up { get; set; }
    public long Down { get; set; }
    public long TotalUpRate { get; set; }
    public long TotalDownRate { get; set; }
    public List<ConnectionItem> Rows { get; set; } = [];
    public List<ConnectionItem> ClosedRows { get; set; } = [];
}
public sealed class ConnectionGroupStat {
    public string Key { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public int ConnectionCount { get; set; }
    public int ActiveCount { get; set; }
    public long Download { get; set; }
    public long Upload { get; set; }
    public long DownloadRate { get; set; }
    public long UploadRate { get; set; }
    public double TrafficShare { get; set; }
}

public sealed class ClashProxyState {
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public string? Now { get; set; }
    public List<string>? All { get; set; }
}
public sealed class ClashProxiesResponse { public Dictionary<string, ClashProxyState>? Proxies { get; set; } }
public sealed class ClashDelayResponse { public int Delay { get; set; } }
public sealed class ClashTunState { public bool Enable { get; set; } }
public sealed class ClashRulesResponse { public List<ClashRuleItem>? Rules { get; set; } }
public sealed class ClashVersionResponse { public string? Version { get; set; } }
public sealed class ClashConfigsResponse {
    public string? Mode { get; set; }
    [JPN("log-level")] public string? LogLevel { get; set; }
    [JPN("allow-lan")] public bool? AllowLan { get; set; }
    [JPN("bind-address")] public string? BindAddress { get; set; }
    public ClashTunState? Tun { get; set; }
}
public sealed class ClashRuleItem {
    public string Type { get; set; } = "";
    public string Payload { get; set; } = "";
    public string Proxy { get; set; } = "";
}
public sealed class FletchInfoResponse {
    public string? Engine { get; set; }
    public string? Version { get; set; }
    public bool Smart { get; set; }
    public int TunMtu { get; set; }
    public bool Mrs { get; set; }
    public bool Fgd { get; set; }
    public bool TunStrictRoute { get; set; }
    public bool TunAutoDetectInterface { get; set; }
    public bool ProxyIpVersion { get; set; }
    public string? GeodataBackend { get; set; }
    public int FgdGeositeCategories { get; set; }
    public int FgdGeoipCategories { get; set; }
    public bool FgdHasAsn { get; set; }
    public long FgdAsnRanges { get; set; }
    public bool GeodataDegraded { get; set; }
    public int GeodataDegradedRules { get; set; }
    public int GeodataDegradedDnsPolicies { get; set; }
    public FletchGeodataDependencies? GeodataDependencies { get; set; }
}

public sealed class FletchGeodataDependencies {
    public int GeositeRules { get; set; }
    public int GeoipRules { get; set; }
    public int AsnRules { get; set; }
    public int DnsNameserverPolicyGeosite { get; set; }
    public bool DnsFallbackFilterGeoip { get; set; }
    public int DnsFakeIpFilterGeosite { get; set; }
}

public sealed record FletchCapabilities(
    bool TunStrictRoute = true,
    bool TunAutoDetectInterface = true,
    bool ProxyIpVersion = true) {
    public static FletchCapabilities AllSupported { get; } = new(true, true, true);
    public static FletchCapabilities None { get; } = new(false, false, false);
    public static FletchCapabilities FromInfo(FletchInfoResponse? info) => info == null
        ? None
        : new(info.TunStrictRoute, info.TunAutoDetectInterface, info.ProxyIpVersion);
}

public sealed class DnsRecordItem {
    public long Id { get; set; }
    public string Time { get; set; } = "";
    public string Domain { get; set; } = "";
    public string Qtype { get; set; } = "";
    public string Source { get; set; } = "";
    public List<string> Answers { get; set; } = [];
    public string Upstream { get; set; } = "";
    public long LatencyMs { get; set; }
    public bool Cached { get; set; }
    public static string ClassifySource(string? raw) => (raw?.Trim().ToLowerInvariant()) switch {
        "fake-ip" or "fakeip" or "suppressed" => "fake-ip",
        "cache" => "cache",
        "hosts" => "hosts",
        "error" => "error",
        _ => "upstream"
    };
    public static bool MatchesFilter(DnsRecordItem r, string q, string src, string qt) {
        if ((!string.IsNullOrEmpty(src) && ClassifySource(r.Source) != src)
            || (!string.IsNullOrEmpty(qt) && !string.Equals(r.Qtype, qt, StringComparison.OrdinalIgnoreCase))) return false;
        if (string.IsNullOrEmpty(q)) return true;
        bool Has(string? v) => v?.Contains(q, StringComparison.OrdinalIgnoreCase) == true;
        return Has(r.Domain) || Has(r.Qtype) || Has(r.Source) || Has(r.Upstream) || r.Answers?.Any(Has) == true;
    }
}
public sealed class DnsRecordsSnapshot {
    [JI] public bool Supported { get; set; } = true;
    public bool FakeIpEnabled { get; set; }
    public int CacheCount { get; set; }
    public int FakeIpCount { get; set; }
    public long TotalQueries { get; set; }
    public long CacheHits { get; set; }
    public long FakeIpHits { get; set; }
    public long ErrorCount { get; set; }
    public List<DnsRecordItem> Records { get; set; } = [];
}
public sealed class FletchGeodataInspectResult {
    [JPN("file_size")] public long FileSize { get; set; }
    [JPN("crc32_ok")] public bool Crc32Ok { get; set; }
    [JPN("geosite_categories")] public int GeositeCategories { get; set; }
    [JPN("geoip_categories")] public int GeoipCategories { get; set; }
    [JPN("has_asn")] public bool HasAsn { get; set; }
    [JPN("asn_ranges")] public long AsnRanges { get; set; }
}
public sealed class DialFeedbackEvent {
    public long Sequence { get; set; }
    public string Group { get; set; } = "";
    public string Proxy { get; set; } = "";
    public string Phase { get; set; } = "tcp";
    public bool Success { get; set; }
    public string? ErrorClass { get; set; }
    public double? DurationMs { get; set; }
    public long Timestamp { get; set; }
}
public sealed class DialFeedbackResponse {
    public long Sequence { get; set; }
    public List<DialFeedbackEvent>? Events { get; set; }
}
public sealed class RunningAppItem {
    public string Name { get; set; } = "";
    public string Executable { get; set; } = "";
}
public sealed class NodeRegionSummary {
    public string Code { get; set; } = "ZZ";
    public string Label { get; set; } = "";
    public int Count { get; set; }
}
public sealed class SmartNodeQuality {
    public string Level { get; set; } = "unknown";
    public int? Score { get; set; }
    public int? DisplayDelay { get; set; }
    public double? Ewma { get; set; }
    public double FailureRate { get; set; }
    public double ThroughputKbps { get; set; }
    public double JitterMs { get; set; }
    public bool Alive { get; set; } = true;
    public int Samples { get; set; }
    public int ConsecutiveFails { get; set; }
    public double Cost { get; set; }
}
public sealed class FletchRouteExplainRequest {
    public string Host { get; set; } = "";
    [JPN("dst_ip")] public string? DstIp { get; set; }
    public int? Port { get; set; }
    public string Network { get; set; } = "tcp";
    [JPN("process_name")] public string? ProcessName { get; set; }
    [JPN("resolve_dns")] public bool ResolveDns { get; set; } = true;
}
public sealed class FletchRouteExplainResponse {
    [JPN("matched_rule")] public string? MatchedRule { get; set; }
    [JPN("rule_type")] public string? RuleType { get; set; }
    public string? Payload { get; set; }
    public List<string>? Chain { get; set; }
    [JPN("final_outbound")] public string? FinalOutbound { get; set; }
    [JPN("resolved_ips")] public List<string>? ResolvedIps { get; set; }
    [JPN("dns_upstream")] public string? DnsUpstream { get; set; }
    public string? Confidence { get; set; }
}
public sealed class SmartMemberTelemetry {
    public string Tag { get; set; } = "";
    public bool Alive { get; set; } = true;
    public double EwmaRttMs { get; set; }
    public double ThroughputKbps { get; set; }
    public double JitterMs { get; set; }
    public double FailureRate { get; set; }
    public int ConsecutiveFails { get; set; }
    public double Cost { get; set; }
    public int Samples { get; set; }
    public int UrlTestLatencyMs { get; set; }
}
public sealed class SmartBucketBinding {
    public string Network { get; set; } = "tcp";
    public string Bucket { get; set; } = "";
    public string Selected { get; set; } = "";
    public long TtlRemainingMs { get; set; }
}
public sealed class SmartDecisionEntry {
    public long Sequence { get; set; }
    public long Timestamp { get; set; }
    public string Group { get; set; } = "";
    public string Bucket { get; set; } = "";
    public string RawHost { get; set; } = "";
    public string Network { get; set; } = "tcp";
    public string Selected { get; set; } = "";
    public string? Previous { get; set; }
    public string Reason { get; set; } = "";
    public double? RttMs { get; set; }
    public double? ThroughputKbps { get; set; }
}
public sealed class SmartInspectResponse {
    public string Group { get; set; } = "";
    public string Mode { get; set; } = "balanced";
    public string Preferred { get; set; } = "";
    public long EgressGeneration { get; set; }
    public List<SmartMemberTelemetry> Members { get; set; } = [];
    public List<SmartBucketBinding> Buckets { get; set; } = [];
    public List<SmartDecisionEntry> Decisions { get; set; } = [];
}
public sealed class SmartGroupSummary {
    public string Name { get; set; } = "";
    public string Now { get; set; } = "";
}
public sealed class SmartDecisionsResponse {
    public List<SmartGroupSummary> Groups { get; set; } = [];
    public List<SmartDecisionEntry> Decisions { get; set; } = [];
}
public sealed class HaloHealthResponse {
    public string Status { get; set; } = "ok";
    public long ConfigGeneration { get; set; }
    public long EgressGeneration { get; set; }
    public bool TunActive { get; set; }
    public long ActiveQuicStreams { get; set; }
    public long ActiveH2Streams { get; set; }
    public long ActiveUdpSessions { get; set; }
    public long UdpQueueDrops { get; set; }
}
public sealed class HaloStreamsMetrics {
    public long Framed { get; set; }
    public long PassthroughSwitches { get; set; }
    public long RawSpliceSwitches { get; set; }
    public long FastStreams { get; set; }
    public long IllegalFrameRejects { get; set; }
}
public sealed class HaloBytesMetrics {
    public long Framed { get; set; }
    public long Passthrough { get; set; }
    public long RawSplice { get; set; }
    public long FastStream { get; set; }
    public long WireOverhead { get; set; }
    public double WireToPayloadRatio { get; set; } = 1.0;
}
public sealed class HaloStatsResponse {
    public string Protocol { get; set; } = "halo-v1";
    public HaloStreamsMetrics? Streams { get; set; }
    public HaloBytesMetrics? Bytes { get; set; }
}
public sealed class HaloCarrierTelemetry {
    public string Carrier { get; set; } = "";
    public long Dials { get; set; }
    public long Ok { get; set; }
    public long PoolHits { get; set; }
    public long ActiveStreams { get; set; }
}
public sealed class HaloCarriersResponse {
    public long TotalDials { get; set; }
    public List<HaloCarrierTelemetry> Carriers { get; set; } = [];
}
public sealed class HaloLatencyBucketStats {
    public long Count { get; set; }
    public long Samples { get; set; }
    public double AvgMs { get; set; }
    public double P50Ms { get; set; }
    public double P95Ms { get; set; }
    public double P99Ms { get; set; }
    public double P999Ms { get; set; }
    public double MaxMs { get; set; }
    [JI] public long EffectiveCount => Samples > 0 ? Samples : Count;
}
public sealed class HaloPerformanceResponse {
    public HaloLatencyBucketStats? QuicDial { get; set; }
    public HaloLatencyBucketStats? H2Dial { get; set; }
    public HaloLatencyBucketStats? TcpSpliceDial { get; set; }
    public HaloLatencyBucketStats? ServerAuth { get; set; }
    public long QuicZeroRttAccepted { get; set; }
}
public sealed class PolicyGroupViewItem {
    public string Name { get; set; } = "";
    public string Type { get; set; } = "select";
    public string OverrideMode { get; set; } = "source";
    public bool Selectable { get; set; }
    public string CurrentOutbound { get; set; } = "";
    public List<string> Choices { get; set; } = [];
}
public sealed class GeoDataFileInfo {
    public string Name { get; set; } = "";
    public long Size { get; set; }
    public long? UpdatedAt { get; set; }
    public string Status { get; set; } = "missing";
    public int GeositeCategories { get; set; }
    public int GeoipCategories { get; set; }
    public bool HasAsn { get; set; }
}
public sealed class UwpAppItem {
    public string Sid { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Moniker { get; set; }
    public string? PackageFullName { get; set; }
    public bool IsSystem { get; set; }
    public bool Exempt { get; set; }
}

public sealed class RouteInspectResult {
    public string Input { get; set; } = "";
    public string Host { get; set; } = "";
    public int? Port { get; set; }
    public List<string> Addresses { get; set; } = [];
    public string? DnsError { get; set; }
    public string Source { get; set; } = "generated";
    public string MatchedType { get; set; } = "MATCH";
    public string MatchedPayload { get; set; } = "";
    public List<string> Chain { get; set; } = [];
    public string FinalOutbound { get; set; } = "";
    public string DnsResolver { get; set; } = "";
    public string DnsDetour { get; set; } = "";
    public bool DnsSkipped { get; set; }
    public string Confidence { get; set; } = "exact";
    public bool FakeIpFiltered { get; set; }
    public string? SmartMode { get; set; }
    public string? SmartBucket { get; set; }
    public string? SmartReason { get; set; }
    public int? SmartScore { get; set; }
    public string? SmartQualityLevel { get; set; }
    public double? SmartEwmaRttMs { get; set; }
    public double? SmartJitterMs { get; set; }
}
public sealed class PortInspectItem {
    public int Port { get; set; }
    public string Role { get; set; } = "custom";
    public bool Listening { get; set; }
    public int? OwnerPid { get; set; }
    public string? OwnerName { get; set; }
    public long DurationMs { get; set; }
    public string Status { get; set; } = "pass";
}
public sealed class DnsProbeItem {
    public string Id { get; set; } = "";
    public string Address { get; set; } = "";
    public string Via { get; set; } = "direct";
    public string Status { get; set; } = "pass";
    public List<string> Answers { get; set; } = [];
    public long DurationMs { get; set; }
    public string? Error { get; set; }
}
public sealed class DnsCompareResult {
    public string Host { get; set; } = "";
    public List<DnsProbeItem> Results { get; set; } = [];
    public string AssessmentStatus { get; set; } = "pass";
    public string AssessmentResult { get; set; } = "no-anomaly";
}
public sealed class NetworkDiagCheck {
    public string Id { get; set; } = "";
    public string Status { get; set; } = "pass";
    public string Detail { get; set; } = "";
    public long DurationMs { get; set; }
}
public sealed class NetworkDiagResult {
    public string GeneratedAt { get; set; } = "";
    public int PassCount { get; set; }
    public List<NetworkDiagCheck> Checks { get; set; } = [];
    public int WarnCount { get; set; }
    public int FailCount { get; set; }
    public int SkipCount { get; set; }
}
public sealed class ConfigCheckResult {
    public string ValidationStatus { get; set; } = "pass";
    public int GeneratedNodes { get; set; }
    public string ValidationMessage { get; set; } = "";
    public int DroppedNodes { get; set; }
    public int IncompatibleNodes { get; set; }
    public List<string> IncompatibleReasons { get; set; } = [];
    public int GeneratedRules { get; set; }
}
public sealed class UpdateCheckInfo {
    public bool HasUpdate { get; set; }
    public string? LatestVersion { get; set; }
    public string CurrentVersion { get; set; } = AppConstants.AppVersion;
    public string? DownloadUrl { get; set; }
    public string? Sha256 { get; set; }
    public long? AssetSize { get; set; }
    public string? ReleasePageUrl { get; set; }
}
public sealed class GitHubReleaseDto {
    [JPN("tag_name")] public string? TagName { get; set; }
    [JPN("html_url")] public string? HtmlUrl { get; set; }
    [JPN("assets")] public List<GitHubAssetDto>? Assets { get; set; }
}
public sealed class GitHubAssetDto {
    [JPN("name")] public string? Name { get; set; }
    [JPN("size")] public long Size { get; set; }
    [JPN("digest")] public string? Digest { get; set; }
    [JPN("browser_download_url")] public string? BrowserDownloadUrl { get; set; }
}
public sealed class IpifyResponseDto { [JPN("ip")] public string? Ip { get; set; } }
public sealed class UiSelfTestCheckResult {
    public string Name { get; set; } = "";
    public bool Passed { get; set; }
    public double DurationMs { get; set; }
    public string Detail { get; set; } = "";
}
public sealed class UiSelfTestReport {
    public bool Passed { get; set; }
    public string AppVersion { get; set; } = "";
    public bool IsNativeAot { get; set; }
    public string RuntimeDescription { get; set; } = "";
    public double TotalDurationMs { get; set; }
    public int UnhandledExceptionCount { get; set; }
    public List<string> UnhandledExceptions { get; set; } = [];
    public Dictionary<string, double> MetricsMs { get; set; } = [];
    public List<UiSelfTestCheckResult> Checks { get; set; } = [];
}
public sealed class TunHelperStartRequest {
    public string BinPath { get; set; } = "";
    public string ConfigYamlPath { get; set; } = "";
    public string CoreDataDirectory { get; set; } = "";
    public string RuntimeDirectory { get; set; } = "";
    public bool EnableTun { get; set; } = true;
    public List<string> BypassCidrs { get; set; } = [];
}
