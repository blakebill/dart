using System.Reflection;

namespace Dart.Core.Models;

public static class AppConstants
{
    public const string AppName = "Dart Network Control";
    public const string ShortName = "Dart";
    public static string AppVersion { get; } = ResolveAppVersion();

    private static string ResolveAppVersion()
    {
        var entry = Assembly.GetEntryAssembly();
        if (entry != null &&
            string.Equals(entry.GetName().Name, ShortName, StringComparison.OrdinalIgnoreCase))
        {
            var entryVersion = TryReadAssemblyVersion(entry);
            if (entryVersion != null)
                return entryVersion;
        }

        return TryReadAssemblyVersion(typeof(AppConstants).Assembly) ?? "1.0.0";
    }

    internal static string? TryReadAssemblyVersion(Assembly assembly)
    {
        var infoVer = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var normalized = NormalizeVersionString(infoVer);
        if (normalized != null)
            return normalized;

        var fileVer = assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version;
        normalized = NormalizeVersionString(fileVer);
        if (normalized != null)
            return normalized;

        var asmVer = assembly.GetName().Version;
        if (asmVer != null)
        {
            var build = asmVer.Build >= 0 ? asmVer.Build : 0;
            return $"{asmVer.Major}.{asmVer.Minor}.{build}";
        }

        return null;
    }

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
    public static readonly string[] LegacyTunAdapterNames = ["Dart", "Dart Tunnel"];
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
