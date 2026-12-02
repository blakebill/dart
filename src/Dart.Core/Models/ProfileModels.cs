using System.Text.Json;
using System.Text.Json.Serialization;

namespace Dart.Core.Models;

public sealed class RealityOptions
{
    public string? PublicKey { get; set; }
    public string? ShortId { get; set; }
}

public sealed class WsOptions
{
    public string Path { get; set; } = "/";
    public Dictionary<string, string>? Headers { get; set; }
}

public sealed class GrpcOptions
{
    public string ServiceName { get; set; } = "";
}

public sealed class H2Options
{
    public string Path { get; set; } = "/";
    public List<string>? Host { get; set; }
}

public sealed class ProxyNode
{
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public string Server { get; set; } = "";
    public int Port { get; set; }

    [JsonConverter(typeof(Dart.Core.Serialization.FlexibleStringConverter))]
    public string? Cipher { get; set; }

    [JsonConverter(typeof(Dart.Core.Serialization.FlexibleStringConverter))]
    public string? Password { get; set; }

    [JsonConverter(typeof(Dart.Core.Serialization.FlexibleStringConverter))]
    public string? Uuid { get; set; }
    public int? AlterId { get; set; }

    [JsonConverter(typeof(Dart.Core.Serialization.FlexibleStringConverter))]
    public string? Username { get; set; }

    [JsonConverter(typeof(Dart.Core.Serialization.FlexibleStringConverter))]
    public string? AuthStr { get; set; }

    [JsonConverter(typeof(Dart.Core.Serialization.FlexibleStringConverter))]
    public string? Flow { get; set; }

    [JsonConverter(typeof(Dart.Core.Serialization.FlexibleStringConverter))]
    public string? Network { get; set; }
    public bool? Tls { get; set; }

    [JsonConverter(typeof(Dart.Core.Serialization.FlexibleStringConverter))]
    public string? Servername { get; set; }
    public List<string>? Alpn { get; set; }

    [JsonConverter(typeof(Dart.Core.Serialization.FlexibleStringConverter))]
    public string? ClientFingerprint { get; set; }
    public bool? SkipCertVerify { get; set; }
    public bool? Udp { get; set; }

    [JsonConverter(typeof(Dart.Core.Serialization.FlexibleStringConverter))]
    public string? Plugin { get; set; }
    public Dictionary<string, JsonElement>? PluginOpts { get; set; }
    public RealityOptions? Reality { get; set; }
    public WsOptions? WsOpts { get; set; }
    public GrpcOptions? GrpcOpts { get; set; }
    public H2Options? H2Opts { get; set; }

    [JsonConverter(typeof(Dart.Core.Serialization.FlexibleStringConverter))]
    public string? Obfs { get; set; }

    [JsonConverter(typeof(Dart.Core.Serialization.FlexibleStringConverter))]
    public string? ObfsPassword { get; set; }

    [JsonConverter(typeof(Dart.Core.Serialization.FlexibleStringConverter))]
    public string? Up { get; set; }

    [JsonConverter(typeof(Dart.Core.Serialization.FlexibleStringConverter))]
    public string? Down { get; set; }

    [JsonConverter(typeof(Dart.Core.Serialization.FlexibleStringConverter))]
    public string? CongestionControl { get; set; }

    [JsonConverter(typeof(Dart.Core.Serialization.FlexibleStringConverter))]
    public string? UdpRelayMode { get; set; }

    [JsonConverter(typeof(Dart.Core.Serialization.FlexibleStringConverter))]
    public string? IdleCheck { get; set; }

    [JsonConverter(typeof(Dart.Core.Serialization.FlexibleStringConverter))]
    public string? IdleTimeout { get; set; }
    public int? MinIdleSession { get; set; }

    public string? ProviderName { get; set; }
    public Dictionary<string, JsonElement>? RawProxy { get; set; }

    [JsonPropertyName("mihomoProxy")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, JsonElement>? LegacyMihomoProxy
    {
        get => null;
        set
        {
            if (RawProxy == null && value is { Count: > 0 })
                RawProxy = value;
        }
    }

    public ProxyNode Clone() => new()
    {
        Name = Name,
        Type = Type,
        Server = Server,
        Port = Port,
        Cipher = Cipher,
        Password = Password,
        Uuid = Uuid,
        AlterId = AlterId,
        Username = Username,
        AuthStr = AuthStr,
        Flow = Flow,
        Network = Network,
        Tls = Tls,
        Servername = Servername,
        Alpn = Alpn != null ? [.. Alpn] : null,
        ClientFingerprint = ClientFingerprint,
        SkipCertVerify = SkipCertVerify,
        Udp = Udp,
        Plugin = Plugin,
        PluginOpts = PluginOpts != null ? new Dictionary<string, JsonElement>(PluginOpts, StringComparer.Ordinal) : null,
        Reality = Reality != null ? new RealityOptions { PublicKey = Reality.PublicKey, ShortId = Reality.ShortId } : null,
        WsOpts = WsOpts != null ? new WsOptions { Path = WsOpts.Path, Headers = WsOpts.Headers != null ? new Dictionary<string, string>(WsOpts.Headers, StringComparer.Ordinal) : null } : null,
        GrpcOpts = GrpcOpts != null ? new GrpcOptions { ServiceName = GrpcOpts.ServiceName } : null,
        H2Opts = H2Opts != null ? new H2Options { Path = H2Opts.Path, Host = H2Opts.Host != null ? [.. H2Opts.Host] : null } : null,
        Obfs = Obfs,
        ObfsPassword = ObfsPassword,
        Up = Up,
        Down = Down,
        CongestionControl = CongestionControl,
        UdpRelayMode = UdpRelayMode,
        IdleCheck = IdleCheck,
        IdleTimeout = IdleTimeout,
        MinIdleSession = MinIdleSession,
        ProviderName = ProviderName,
        RawProxy = RawProxy != null ? new Dictionary<string, JsonElement>(RawProxy, StringComparer.Ordinal) : null
    };
}

public sealed class PolicyGroup
{
    public string Name { get; set; } = "";
    public string Type { get; set; } = "select";
    public List<string> Members { get; set; } = [];
    public List<string>? Providers { get; set; }
    public string? Default { get; set; }
    public string? Url { get; set; }
    public int? Interval { get; set; }
    public int? IdleTimeout { get; set; }
    public int? Timeout { get; set; }
    public int? Tolerance { get; set; }
    public bool? Lazy { get; set; }
    public bool? Interrupt { get; set; }
    public bool? DisableUdp { get; set; }
    public bool? IncludeAll { get; set; }
    public bool? IncludeAllProxies { get; set; }
    public bool? IncludeAllProviders { get; set; }
    public bool? Hidden { get; set; }
    public string? Filter { get; set; }
    public string? ExcludeFilter { get; set; }
    public string? ExcludeType { get; set; }
    [JsonConverter(typeof(Dart.Core.Serialization.FlexibleStringConverter))]
    public string? ExpectedStatus { get; set; }
    public string? EmptyFallback { get; set; }
    public string? Icon { get; set; }
    public int? MaxFailedTimes { get; set; }
    public string? Strategy { get; set; }

    public PolicyGroup Clone() => new()
    {
        Name = Name,
        Type = Type,
        Members = [.. Members],
        Providers = Providers != null ? [.. Providers] : null,
        Default = Default,
        Url = Url,
        Interval = Interval,
        IdleTimeout = IdleTimeout,
        Timeout = Timeout,
        Tolerance = Tolerance,
        Lazy = Lazy,
        Interrupt = Interrupt,
        DisableUdp = DisableUdp,
        IncludeAll = IncludeAll,
        IncludeAllProxies = IncludeAllProxies,
        IncludeAllProviders = IncludeAllProviders,
        Hidden = Hidden,
        Filter = Filter,
        ExcludeFilter = ExcludeFilter,
        ExcludeType = ExcludeType,
        ExpectedStatus = ExpectedStatus,
        EmptyFallback = EmptyFallback,
        Icon = Icon,
        MaxFailedTimes = MaxFailedTimes,
        Strategy = Strategy
    };
}

public sealed class RuleProviderDef
{
    public string Type { get; set; } = "http";
    public string Behavior { get; set; } = "classical";
    public string Url { get; set; } = "";
    public string Format { get; set; } = "yaml";
    public int? Interval { get; set; }
    public string? Path { get; set; }
    public string? Proxy { get; set; }

    public RuleProviderDef Clone() => new()
    {
        Type = Type,
        Behavior = Behavior,
        Url = Url,
        Format = Format,
        Interval = Interval,
        Path = Path,
        Proxy = Proxy
    };
}

public sealed class ProfileDnsFallbackFilter
{
    public bool? Geoip { get; set; }
    public string? GeoipCode { get; set; }
    public List<string> Geosite { get; set; } = [];
    public List<string> IpCidr { get; set; } = [];
    public List<string> Domain { get; set; } = [];

    public ProfileDnsFallbackFilter Clone() => new()
    {
        Geoip = Geoip,
        GeoipCode = GeoipCode,
        Geosite = [.. (Geosite ?? [])],
        IpCidr = [.. (IpCidr ?? [])],
        Domain = [.. (Domain ?? [])]
    };
}

public sealed class ProfileDnsConfig
{
    public string? Listen { get; set; }
    public bool? RespectRules { get; set; }
    public bool? PreferH3 { get; set; }
    public bool? DirectNameserverFollowPolicy { get; set; }
    public string? FakeIpFilterMode { get; set; }
    public List<string> DefaultNameserver { get; set; } = [];
    public List<string> Nameserver { get; set; } = [];
    public List<string> ProxyServerNameserver { get; set; } = [];
    public List<string> DirectNameserver { get; set; } = [];
    public List<string> Fallback { get; set; } = [];
    public Dictionary<string, List<string>> NameserverPolicy { get; set; } = new(StringComparer.Ordinal);
    public List<string> FakeIpFilter { get; set; } = [];
    public ProfileDnsFallbackFilter? FallbackFilter { get; set; }

    [JsonIgnore]
    public bool HasAnyEffectiveEntries =>
        (Nameserver is { Count: > 0 }) ||
        (NameserverPolicy is { Count: > 0 }) ||
        (FakeIpFilter is { Count: > 0 }) ||
        (DefaultNameserver is { Count: > 0 }) ||
        (DirectNameserver is { Count: > 0 }) ||
        (ProxyServerNameserver is { Count: > 0 }) ||
        (Fallback is { Count: > 0 });

    public ProfileDnsConfig Clone()
    {
        var policyCopy = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (NameserverPolicy != null)
        {
            foreach (var (k, v) in NameserverPolicy)
            {
                if (!string.IsNullOrWhiteSpace(k) && v is { Count: > 0 })
                    policyCopy[k] = [.. v];
            }
        }
        return new ProfileDnsConfig
        {
            Listen = Listen,
            RespectRules = RespectRules,
            PreferH3 = PreferH3,
            DirectNameserverFollowPolicy = DirectNameserverFollowPolicy,
            FakeIpFilterMode = FakeIpFilterMode,
            DefaultNameserver = [.. (DefaultNameserver ?? [])],
            Nameserver = [.. (Nameserver ?? [])],
            ProxyServerNameserver = [.. (ProxyServerNameserver ?? [])],
            DirectNameserver = [.. (DirectNameserver ?? [])],
            Fallback = [.. (Fallback ?? [])],
            NameserverPolicy = policyCopy,
            FakeIpFilter = [.. (FakeIpFilter ?? [])],
            FallbackFilter = FallbackFilter?.Clone()
        };
    }
}

public sealed class SubscriptionUserInfo
{
    public long? Upload { get; set; }
    public long? Download { get; set; }
    public long? Total { get; set; }
    public long? Expire { get; set; }

    public SubscriptionUserInfo Clone() => new()
    {
        Upload = Upload,
        Download = Download,
        Total = Total,
        Expire = Expire
    };
}

public sealed class FallbackNodeEntry
{
    public string Name { get; set; } = "";
    public string? Fingerprint { get; set; }

    public FallbackNodeEntry Clone() => new()
    {
        Name = Name,
        Fingerprint = Fingerprint
    };
}

public class SubscriptionMetadata
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public string Format { get; set; } = "clash";
    public int AutoUpdateMinutes { get; set; }
    public bool UpdateViaProxy { get; set; }
    public long AutoUpdateLastAttemptAt { get; set; }
    public SubscriptionUserInfo? UserInfo { get; set; }
    public long UpdatedAt { get; set; }
    public string ConfigHash { get; set; } = "";
    public int NodeCount { get; set; }
    public int ProviderCount { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<FallbackNodeEntry>? FallbackNodes { get; set; }

    [JsonIgnore]
    public bool CanRollback { get; set; }
}

public sealed class SubscriptionIndexEntry : SubscriptionMetadata
{
    public string? DataFile { get; set; }
    public string? RawFile { get; set; }

    // Legacy inline migration fields
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ProxyNode>? Nodes { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<PolicyGroup>? PolicyGroups { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(Dart.Core.Serialization.StringListLenientConverter))]
    public List<string>? ClashRules { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, RuleProviderDef>? ClashRuleProviders { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, Dictionary<string, JsonElement>>? ClashProxyProviders { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, List<string>>? ClashHosts { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProfileDnsConfig? ClashDns { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Raw { get; set; }
}

public sealed class SubscriptionPayload
{
    public List<ProxyNode> Nodes { get; set; } = [];
    public List<PolicyGroup> PolicyGroups { get; set; } = [];

    [JsonConverter(typeof(Dart.Core.Serialization.StringListLenientConverter))]
    public List<string> ClashRules { get; set; } = [];
    public Dictionary<string, RuleProviderDef> ClashRuleProviders { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, Dictionary<string, JsonElement>> ClashProxyProviders { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, List<string>> ClashHosts { get; set; } = new(StringComparer.Ordinal);
    public ProfileDnsConfig? ClashDns { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Raw { get; set; }
}

public sealed class HydratedSubscription : SubscriptionMetadata
{
    public List<ProxyNode> Nodes { get; set; } = [];
    public List<PolicyGroup> PolicyGroups { get; set; } = [];

    [JsonConverter(typeof(Dart.Core.Serialization.StringListLenientConverter))]
    public List<string> ClashRules { get; set; } = [];
    public Dictionary<string, RuleProviderDef> ClashRuleProviders { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, Dictionary<string, JsonElement>> ClashProxyProviders { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, List<string>> ClashHosts { get; set; } = new(StringComparer.Ordinal);
    public ProfileDnsConfig? ClashDns { get; set; }
    public string? Raw { get; set; }

    public HydratedSubscription Clone(bool includeRaw)
    {
        var srcProviders = ClashProxyProviders ?? new(StringComparer.Ordinal);
        var copyProviders = new Dictionary<string, Dictionary<string, JsonElement>>(srcProviders.Count, StringComparer.Ordinal);
        foreach (var (k, v) in srcProviders)
        {
            if (!string.IsNullOrWhiteSpace(k) && v != null)
                copyProviders[k] = new Dictionary<string, JsonElement>(v, StringComparer.Ordinal);
        }

        var srcRuleProviders = ClashRuleProviders ?? new(StringComparer.Ordinal);
        var copyRuleProviders = new Dictionary<string, RuleProviderDef>(srcRuleProviders.Count, StringComparer.Ordinal);
        foreach (var (k, v) in srcRuleProviders)
        {
            if (!string.IsNullOrWhiteSpace(k) && v != null)
                copyRuleProviders[k] = v.Clone();
        }

        var srcHosts = ClashHosts ?? new(StringComparer.Ordinal);
        var copyHosts = new Dictionary<string, List<string>>(srcHosts.Count, StringComparer.Ordinal);
        foreach (var (k, v) in srcHosts)
        {
            if (!string.IsNullOrWhiteSpace(k) && v is { Count: > 0 })
                copyHosts[k] = [.. v];
        }

        var nodes = (Nodes ?? []).Where(static n => n != null).Select(n => n.Clone()).ToList();
        var groups = (PolicyGroups ?? []).Where(static g => g != null).Select(g => g.Clone()).ToList();
        var rules = (ClashRules ?? []).Where(static r => !string.IsNullOrWhiteSpace(r)).ToList();

        return new HydratedSubscription
        {
            Id = Id,
            Name = Name,
            Url = Url,
            Format = Format,
            AutoUpdateMinutes = AutoUpdateMinutes,
            UpdateViaProxy = UpdateViaProxy,
            AutoUpdateLastAttemptAt = AutoUpdateLastAttemptAt,
            UserInfo = UserInfo?.Clone(),
            UpdatedAt = UpdatedAt,
            ConfigHash = ConfigHash,
            NodeCount = NodeCount,
            ProviderCount = ProviderCount,
            FallbackNodes = FallbackNodes is { Count: > 0 }
                ? FallbackNodes.Where(static f => f != null && !string.IsNullOrWhiteSpace(f.Name)).Select(f => f.Clone()).ToList()
                : null,
            CanRollback = CanRollback,
            Nodes = nodes,
            PolicyGroups = groups,
            ClashRules = rules,
            ClashRuleProviders = copyRuleProviders,
            ClashProxyProviders = copyProviders,
            ClashHosts = copyHosts,
            ClashDns = ClashDns?.Clone(),
            Raw = includeRaw ? Raw : null
        };
    }
}

public class CustomRuleSetMetadata
{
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
}

public sealed class CustomRuleSetIndexEntry : CustomRuleSetMetadata
{
    public string? PayloadFile { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(Dart.Core.Serialization.StringListLenientConverter))]
    public List<string>? Rules { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(Dart.Core.Serialization.StringListLenientConverter))]
    public List<string>? Rule { get; set; }
}

public sealed class CustomRuleSetPayload
{
    [JsonConverter(typeof(Dart.Core.Serialization.StringListLenientConverter))]
    public List<string> Rules { get; set; } = [];

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(Dart.Core.Serialization.StringListLenientConverter))]
    public List<string>? Rule { get; set; }
}

public sealed class HydratedCustomRuleSet : CustomRuleSetMetadata
{
    [JsonConverter(typeof(Dart.Core.Serialization.StringListLenientConverter))]
    public List<string> Rules { get; set; } = [];
}

public sealed class LocalRuleRecord
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Mode { get; set; } = "structured";
    public string MatchType { get; set; } = "domain_suffix";
    public List<string> Values { get; set; } = [];
    public string Target { get; set; } = "proxy";
    public List<string> Rules { get; set; } = [];
    public bool Enabled { get; set; } = true;
}

public sealed class ProfileHistoryEnvelope
{
    public int Version { get; set; } = 1;
    public long SavedAt { get; set; }
    public HydratedSubscription Profile { get; set; } = new();
}

public sealed class ProfileUpdateSummary
{
    public bool Changed { get; set; }
    public int NodesBefore { get; set; }
    public int NodesAfter { get; set; }
    public int NodesAdded { get; set; }
    public int NodesRemoved { get; set; }
    public int NodesChanged { get; set; }
    public int GroupsBefore { get; set; }
    public int GroupsAfter { get; set; }
    public int RulesBefore { get; set; }
    public int RulesAfter { get; set; }
    public int ProvidersBefore { get; set; }
    public int ProvidersAfter { get; set; }
}

public sealed class BackupDocument
{
    public string Kind { get; set; } = "dart-network-control-backup";
    public int SchemaVersion { get; set; } = 1;
    public string AppVersion { get; set; } = AppConstants.AppVersion;
    public string CreatedAt { get; set; } = "";
    public BackupData Data { get; set; } = new();
}

public sealed class BackupData
{
    public AppSettings Settings { get; set; } = new();
    public List<HydratedSubscription> Subscriptions { get; set; } = [];
    public string? ActiveSub { get; set; }

    [JsonConverter(typeof(Dart.Core.Serialization.FlexibleSelectedNodeConverter))]
    public string? Selected { get; set; }

    public List<HydratedCustomRuleSet> CustomRuleSets { get; set; } = [];
    public List<LocalRuleRecord> LocalRules { get; set; } = [];
}

public sealed class BackupSummary
{
    public string Token { get; set; } = "";
    public string FileName { get; set; } = "";
    public string FilePath { get; set; } = "";
    public string AppVersion { get; set; } = "";
    public string CreatedAt { get; set; } = "";
    public int Configs { get; set; }
    public int Nodes { get; set; }
    public int Providers { get; set; }
    public int RemoteRules { get; set; }
    public int LocalRules { get; set; }
    public string CoreType { get; set; } = AppConstants.CoreTypeFletch;
}
