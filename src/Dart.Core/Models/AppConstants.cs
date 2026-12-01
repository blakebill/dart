namespace Dart.Core.Models;

public static class AppConstants
{
    public const string AppName = "Dart Network Control";
    public const string ShortName = "Dart";
    public static string AppVersion { get; } = NormalizeVersionString(DartBuildInfo.Version) ?? "1.2.0";

    internal static string? NormalizeVersionString(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var s = raw.Trim();
        var plusIdx = s.IndexOf('+');
        if (plusIdx >= 0)
            s = s[..plusIdx].Trim();

        if (s.StartsWith('v') || s.StartsWith('V'))
            s = s[1..].Trim();

        if (string.IsNullOrEmpty(s))
            return null;

        if (s.IndexOf('-') < 0 && s.Count(c => c == '.') == 3 && Version.TryParse(s, out var parsed) && parsed.Revision == 0)
            return $"{parsed.Major}.{parsed.Minor}.{parsed.Build}";

        return s;
    }
    public const string GitHubRepo = "blakebill/dart";
    public const string CustomMihomoRepo = "blakebill/mihomo";
    public const string OfficialMihomoRepo = "MetaCubeX/mihomo";
    public const string CoreTypeMihomo = "mihomo";
    public const string CoreTypeFletch = "fletch";
    public const string MihomoBinaryName = "mihomo.exe";
    public const string FletchBinaryName = "fletch.exe";
    public const string FletchGeoDataFileName = "fletch.fgd";
    public const string FletchGeoDataArchiveName = "fletch.fgd.zst";
    public const string FletchGeoDataRepo = "blakebill/fletch-rules";

    public static string NormalizeCoreType(string? raw)
    {
        var s = raw?.Trim();
        if (string.Equals(s, CoreTypeMihomo, StringComparison.OrdinalIgnoreCase))
        {
            return CoreTypeMihomo;
        }
        return CoreTypeFletch;
    }

    public static string CoreDisplayName(string? coreType) =>
        NormalizeCoreType(coreType) == CoreTypeFletch ? "Fletch" : "Mihomo";

    public static string NormalizeLogLevel(string? raw)
    {
        return (raw?.Trim().ToLowerInvariant()) switch
        {
            "silent" or "off" => "silent",
            "error" or "fatal" => "error",
            "warn" or "warning" => "warn",
            "info" => "info",
            "debug" => "debug",
            "trace" => "trace",
            _ => "info"
        };
    }

    public static string ToKernelLogLevel(string? raw, string? coreType)
    {
        var norm = NormalizeLogLevel(raw);
        return norm switch
        {
            "warn" => "warning",
            "trace" => NormalizeCoreType(coreType) == CoreTypeFletch ? "trace" : "debug",
            _ => norm
        };
    }
    public const string GeoDataRepo = "MetaCubeX/meta-rules-dat";
    public const string ZashboardDownloadUrl = "https://github.com/Zephyruso/zashboard/releases/latest/download/dist.zip";
    public const string HomepageUrl = "https://github.com/blakebill/dart";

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
    public const string DefaultTunStack = "gvisor";
    public const int DefaultTunMtu = 1500;
    public static readonly string[] LegacyTunAdapterNames = ["Dart", "Dart Tunnel"];

    public static string NormalizeTunStack(string? raw) =>
        string.Equals(raw?.Trim(), "system", StringComparison.OrdinalIgnoreCase) ? "system" : DefaultTunStack;

    public static int NormalizeTunMtu(int raw) => raw == 9000 ? 9000 : DefaultTunMtu;
    public const string AutoStartTaskName = "Dart-AutoStart";
    public const string SingleInstanceMutexName = @"Local\DartNetworkControl_SingleInstance_Mutex";
    public const string ShowWindowEventName = @"Local\DartNetworkControl_ShowWindow_Event";

    public const string DefaultProxyBypass =
        "localhost;127.*;10.*;172.16.*;172.17.*;172.18.*;172.19.*;172.20.*;172.21.*;172.22.*;172.23.*;172.24.*;172.25.*;172.26.*;172.27.*;172.28.*;172.29.*;172.30.*;172.31.*;192.168.*;169.254.*;<local>";

    public static readonly string[] ReservedGroupNames =
    [
        ProxyGroup,
        AutoGroup,
        SmartGroup,
        FallbackGroup,
        "direct",
        "DIRECT",
        "REJECT",
        "REJECT-DROP",
        GlobalGroup
    ];

    public static readonly string[] ReservedNodeNames =
    [
        ProxyGroup,
        AutoGroup,
        SmartGroup,
        FallbackGroup,
        "direct",
        "DIRECT",
        "REJECT",
        "REJECT-DROP",
        "PASS",
        "COMPATIBLE",
        GlobalGroup
    ];

    public static readonly string[] PrivateLanRules =
    [
        "IP-CIDR,127.0.0.0/8,DIRECT,no-resolve",
        "IP-CIDR,10.0.0.0/8,DIRECT,no-resolve",
        "IP-CIDR,172.16.0.0/12,DIRECT,no-resolve",
        "IP-CIDR,192.168.0.0/16,DIRECT,no-resolve",
        "IP-CIDR,169.254.0.0/16,DIRECT,no-resolve",
        "IP-CIDR6,fc00::/7,DIRECT,no-resolve",
        "IP-CIDR6,fe80::/10,DIRECT,no-resolve",
        "IP-CIDR6,::1/128,DIRECT,no-resolve"
    ];
}
