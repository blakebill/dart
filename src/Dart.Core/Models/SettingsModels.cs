using System.Text.Json.Serialization;
using Dart.Core.Serialization;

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

    public AppSettings Clone()
    {
        var c = (AppSettings)MemberwiseClone();
        c.TunStack = AppConstants.NormalizeTunStack(TunStack);
        c.TunMtu = AppConstants.NormalizeTunMtu(TunMtu);
        c.CoreType = AppConstants.NormalizeCoreType(CoreType);
        c.RuleOverrides = new(RuleOverrides, StringComparer.Ordinal);
        c.RuleGroupSelections = new(RuleGroupSelections, StringComparer.Ordinal);
        c.SmartRegions = [.. SmartRegions];
        return c;
    }
}

public sealed class ProxyRegistryValue
{
    public bool Exists { get; set; }
    [JsonConverter(typeof(FlexibleStringConverter))] public string? Value { get; set; }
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
    public ManagedNodeOverride Clone() => (ManagedNodeOverride)MemberwiseClone();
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
    public int SchemaVersion { get; set; }
    public List<SubscriptionIndexEntry> Subscriptions { get; set; } = [];
    public AppSettings Settings { get; set; } = new();
    [JsonConverter(typeof(FlexibleSelectedNodeConverter))] public string? Selected { get; set; }
    public string? ActiveSub { get; set; }
    public List<CustomRuleSetIndexEntry> CustomRuleSets { get; set; } = [];
    public List<LocalRuleRecord> LocalRules { get; set; } = [];
    public List<CustomNodeRecord> CustomNodes { get; set; } = [];
    public bool LastRunning { get; set; }
    public string? OwnedSystemProxyServer { get; set; }
    public ProxyRegistrySnapshot? OwnedSystemProxyRestore { get; set; }
    public List<string>? PendingUwpLoopbackSids { get; set; }
    [JsonConverter(typeof(ManagedNodeOverrideConverter))] public ManagedNodeOverride? ManagedNodeOverride { get; set; }
    public KernelSmartCapabilityCache? KernelSmartCapabilityCache { get; set; }
    public long GeoUpdatedAt { get; set; }
    public long GeoAttemptedAt { get; set; }

    [JsonPropertyName("geoUpdatedAt_mihomo"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? LegacyGeoUpdatedAtMihomo
    {
        get => null;
        set { if (GeoUpdatedAt == 0 && value is > 0) GeoUpdatedAt = value.Value; }
    }

    [JsonPropertyName("geoAttemptedAt_mihomo"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? LegacyGeoAttemptedAtMihomo
    {
        get => null;
        set { if (GeoAttemptedAt == 0 && value is > 0) GeoAttemptedAt = value.Value; }
    }

    public string? LastSeenAppVersion { get; set; }
}
