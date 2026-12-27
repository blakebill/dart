using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Dart.Core.Models;

namespace Dart.Core.SystemIntegration;

public sealed record LanAddressEntry(
    string InterfaceName,
    string InterfaceDescription,
    string Address,
    bool IsIPv6);

public static class LanAddressService {
    public static bool IsUsableLanAddress(IPAddress? address) {
        if (address == null || IPAddress.IsLoopback(address)) return false;
        if (address.AddressFamily == AddressFamily.InterNetwork) {
            Span<byte> b = stackalloc byte[4];
            if (!address.TryWriteBytes(b, out var written) || written != 4) return false;
            if (b[0] == 0) return false; // 0.0.0.0/8 unspecified
            if (b[0] == 127) return false; // 127.0.0.0/8 loopback
            if (b[0] == 169 && b[1] == 254) return false; // 169.254.0.0/16 APIPA link-local
            if (b[0] == 198 && (b[1] & 0xFE) == 18) return false; // 198.18.0.0/15 Fake-IP / benchmark range
            return true;
        }
        if (address.AddressFamily == AddressFamily.InterNetworkV6) {
            if (address.Equals(IPAddress.IPv6None) || address.Equals(IPAddress.IPv6Any)) return false;
            if (address.IsIPv6LinkLocal || address.IsIPv6Multicast || address.IsIPv6SiteLocal) return false;
            return true;
        }
        return false;
    }

    public static string NormalizeAddressText(IPAddress address) {
        if (address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId != 0)
            return new IPAddress(address.GetAddressBytes()).ToString();
        return address.ToString();
    }

    public static string FormatEndpoint(string address, int port) {
        var trimmed = address?.Trim() ?? "";
        if (IPAddress.TryParse(trimmed, out var ip)) {
            var norm = NormalizeAddressText(ip);
            return ip.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{norm}]:{port}" : $"{norm}:{port}";
        }
        return $"{trimmed}:{port}";
    }

    private static bool IsExcludedInterface(NetworkInterface ni) {
        if (ni.OperationalStatus != OperationalStatus.Up) return true;
        if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) return true;
        var name = ni.Name ?? "";
        var desc = ni.Description ?? "";
        if (name.Contains(AppConstants.TunDeviceName, StringComparison.OrdinalIgnoreCase)
            || desc.Contains("Wintun", StringComparison.OrdinalIgnoreCase)
            || desc.Contains(AppConstants.TunDeviceName, StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    public static List<LanAddressEntry> GetLocalLanAddresses() {
        List<LanAddressEntry> entries = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        try {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces()) {
                if (IsExcludedInterface(ni)) continue;
                IPInterfaceProperties props;
                try { props = ni.GetIPProperties(); } catch { continue; }
                var ifaceName = string.IsNullOrWhiteSpace(ni.Name) ? ni.Description : ni.Name;
                var ifaceDesc = ni.Description ?? "";
                foreach (var ua in props.UnicastAddresses) {
                    var ip = ua.Address;
                    if (!IsUsableLanAddress(ip)) continue;
                    var addr = NormalizeAddressText(ip);
                    if (!seen.Add(addr)) continue;
                    entries.Add(new(ifaceName, ifaceDesc, addr, ip.AddressFamily == AddressFamily.InterNetworkV6));
                }
            }
        } catch { }
        entries.Sort(static (a, b) => {
            var fam = a.IsIPv6.CompareTo(b.IsIPv6);
            if (fam != 0) return fam;
            var name = StringComparer.OrdinalIgnoreCase.Compare(a.InterfaceName, b.InterfaceName);
            return name != 0 ? name : StringComparer.Ordinal.Compare(a.Address, b.Address);
        });
        return entries;
    }
}
