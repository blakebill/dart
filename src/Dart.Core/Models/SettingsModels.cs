using System.Text.Json.Serialization;

namespace Dart.Core.Models;

public sealed class AppSettings
{
    public int MixedPort { get; set; } = 7890;
    public int ClashApiPort { get; set; } = 9090;
    public bool EnableTun { get; set; }
    public bool TunStrictRoute { get; set; } = true;
    public string TunStack { get; set; } = AppConstants.DefaultTunStack;
    public int TunMtu { get; set; } = AppConstants.DefaultTunMtu;
    public string LogLevel { get; set; } = "info";
    public bool AutoSetSystemProxy { get; set; } = true;
    public bool AutoLaunch { get; set; }
    public bool SilentStart { get; set; }
    public bool Notifications { get; set; } = true;
    public bool EnableIpv6 { get; set; }
    public bool BlockQuic { get; set; } = true;
    public bool UseProfileDns { get; set; } = true;
    public bool EnableDnsOverride { get; set; }
    public string DnsRemote { get; set; } = AppConstants.DefaultDnsRemote;
    public string DnsLocal { get; set; } = AppConstants.DefaultDnsLocal;
    public string DnsStrategy { get; set; } = "prefer_ipv4";
    public bool DnsHideFakeIp { get; set; }
    public string Language { get; set; } = "zh";
    public string Theme { get; set; } = "system";
    public string ClashMode { get; set; } = "rule";
    public string CoreType { get; set; } = AppConstants.CoreTypeFletch;
    public string CoreSource { get; set; } = "custom";
    public bool UseBuiltinRules { get; set; }
    public Dictionary<string, string> RuleOverrides { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> RuleGroupSelections { get; set; } = new(StringComparer.Ordinal);
    public string TestUrl { get; set; } = AppConstants.DefaultTestUrl;
    public string SmartMode { get; set; } = "balanced";
    public List<string> SmartRegions { get; set; } = [];

    public AppSettings Clone() => new()
    {
        MixedPort = MixedPort,
        ClashApiPort = ClashApiPort,
        EnableTun = EnableTun,
        TunStrictRoute = TunStrictRoute,
        TunStack = AppConstants.NormalizeTunStack(TunStack),
        TunMtu = AppConstants.NormalizeTunMtu(TunMtu),
        LogLevel = LogLevel,
        AutoSetSystemProxy = AutoSetSystemProxy,
        AutoLaunch = AutoLaunch,
        SilentStart = SilentStart,
        Notifications = Notifications,
        EnableIpv6 = EnableIpv6,
        BlockQuic = BlockQuic,
        UseProfileDns = UseProfileDns,
        EnableDnsOverride = EnableDnsOverride,
        DnsRemote = DnsRemote,
        DnsLocal = DnsLocal,
        DnsStrategy = DnsStrategy,
        DnsHideFakeIp = DnsHideFakeIp,
        Language = Language,
        Theme = Theme,
        ClashMode = ClashMode,
        CoreType = AppConstants.NormalizeCoreType(CoreType),
        CoreSource = CoreSource,
        UseBuiltinRules = UseBuiltinRules,
        RuleOverrides = new Dictionary<string, string>(RuleOverrides, StringComparer.Ordinal),
        RuleGroupSelections = new Dictionary<string, string>(RuleGroupSelections, StringComparer.Ordinal),
        TestUrl = TestUrl,
        SmartMode = SmartMode,
        SmartRegions = [.. SmartRegions]
    };
}

public sealed class ProxyRegistryValue
{
    public bool Exists { get; set; }

    [JsonConverter(typeof(Dart.Core.Serialization.FlexibleStringConverter))]
    public string? Value { get; set; }
}

public sealed class ProxyRegistrySnapshot
{
    public string? OwnedServer { get; set; }
    public ProxyRegistryValue Enable { get; set; } = new();
    public ProxyRegistryValue Server { get; set; } = new();
    public ProxyRegistryValue Override { get; set; } = new();
}

public sealed class ManagedNodeOverride
{
    public string Name { get; set; } = "";
    public string Group { get; set; } = AppConstants.SmartGroup;
    public string ProfileId { get; set; } = "";
}

public sealed class KernelSmartCapabilityCache
{
    public int Schema { get; set; } = 1;
    public string Key { get; set; } = "";
    public string CoreType { get; set; } = AppConstants.CoreTypeFletch;
    public string? Version { get; set; }
    public bool KernelSmart { get; set; }
    public bool KernelSmartMode { get; set; }
}

public sealed class ActiveSessionInfo
{
    public int Pid { get; set; }
    public long StartedAt { get; set; }
    public string Version { get; set; } = AppConstants.AppVersion;
    public string CoreType { get; set; } = AppConstants.CoreTypeFletch;
}

public sealed class AppStoreIndex
{
    public int SchemaVersion { get; set; } = 0;
    public List<SubscriptionIndexEntry> Subscriptions { get; set; } = [];
    public AppSettings Settings { get; set; } = new();

    [JsonConverter(typeof(Dart.Core.Serialization.FlexibleSelectedNodeConverter))]
    public string? Selected { get; set; }

    public string? ActiveSub { get; set; }
    public List<CustomRuleSetIndexEntry> CustomRuleSets { get; set; } = [];
    public List<LocalRuleRecord> LocalRules { get; set; } = [];
    public bool LastRunning { get; set; }
    public string? OwnedSystemProxyServer { get; set; }
    public ProxyRegistrySnapshot? OwnedSystemProxyRestore { get; set; }
    public List<string>? PendingUwpLoopbackSids { get; set; }

    [JsonConverter(typeof(Dart.Core.Serialization.ManagedNodeOverrideConverter))]
    public ManagedNodeOverride? ManagedNodeOverride { get; set; }
    public KernelSmartCapabilityCache? KernelSmartCapabilityCache { get; set; }

    public long GeoUpdatedAt { get; set; }
    public long GeoAttemptedAt { get; set; }

    [JsonPropertyName("geoUpdatedAt_mihomo")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? LegacyGeoUpdatedAtMihomo
    {
        get => null;
        set
        {
            if (GeoUpdatedAt == 0 && value is > 0)
                GeoUpdatedAt = value.Value;
        }
    }

    [JsonPropertyName("geoAttemptedAt_mihomo")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? LegacyGeoAttemptedAtMihomo
    {
        get => null;
        set
        {
            if (GeoAttemptedAt == 0 && value is > 0)
                GeoAttemptedAt = value.Value;
        }
    }

    public string? LastSeenAppVersion { get; set; }
}
