using System.Globalization;
using System.Net;
using Dart.Core.Models;

namespace Dart.Core.Runtime;

public static class ConnectionAnalytics
{
    public static string ClassifyRoute(ConnectionItem c)
    {
        if (c.CachedRouteClass != null)
            return c.CachedRouteClass;

        var result = "proxy";
        var chains = c.Chains;
        for (var i = 0; i <= chains.Count; i++)
        {
            var tok = i < chains.Count ? chains[i] : c.Rule;
            if (string.IsNullOrWhiteSpace(tok)) continue;
            var t = tok.AsSpan().Trim();
            if (t.Equals("reject", StringComparison.OrdinalIgnoreCase) ||
                t.Equals("reject-drop", StringComparison.OrdinalIgnoreCase) ||
                t.Equals("block", StringComparison.OrdinalIgnoreCase))
            {
                result = "reject";
                break;
            }
            if (t.Equals("direct", StringComparison.OrdinalIgnoreCase))
            {
                result = "direct";
                break;
            }
        }
        c.CachedRouteClass = result;
        return result;
    }

    public static string GetPrimaryOutbound(ConnectionItem c)
    {
        if (c.CachedPrimaryOutbound != null)
            return c.CachedPrimaryOutbound;

        string? resolved = null;
        if (c.Chains is { Count: > 0 })
        {
            foreach (var ch in c.Chains)
            {
                var trimmed = ch?.Trim();
                if (!string.IsNullOrEmpty(trimmed))
                {
                    resolved = trimmed;
                    break;
                }
            }
        }
        resolved ??= ClassifyRoute(c) switch
        {
            "direct" => "DIRECT",
            "reject" => "REJECT",
            _ => "-"
        };
        c.CachedPrimaryOutbound = resolved;
        return resolved;
    }

    public static string GetProcessName(ConnectionItem c)
    {
        if (!string.IsNullOrWhiteSpace(c.Metadata.Process))
            return Path.GetFileName(c.Metadata.Process.Trim());
        if (!string.IsNullOrWhiteSpace(c.Metadata.ProcessPath))
            return Path.GetFileName(c.Metadata.ProcessPath.Trim());
        return "";
    }

    public static string GetHostOrIp(ConnectionItem c) =>
        !string.IsNullOrWhiteSpace(c.Metadata.Host)
            ? c.Metadata.Host.Trim()
            : c.Metadata.DestinationIp.Trim();

    public static bool IsDomainHost(string? host, out string normalizedDomain)
    {
        normalizedDomain = "";
        if (string.IsNullOrWhiteSpace(host))
            return false;

        var trimmed = host.Trim().Trim('[', ']').Trim('.');
        if (string.IsNullOrEmpty(trimmed))
            return false;

        if (IPAddress.TryParse(trimmed, out _))
            return false;

        normalizedDomain = trimmed;
        return true;
    }

    public static bool TryNormalizeIp(string? rawIp, out IPAddress? parsed)
    {
        parsed = null;
        if (string.IsNullOrWhiteSpace(rawIp))
            return false;
        var clean = rawIp.Trim().Trim('[', ']');
        var zoneIdx = clean.IndexOf('%');
        if (zoneIdx > 0)
            clean = clean[..zoneIdx];
        return IPAddress.TryParse(clean, out parsed);
    }

    internal static long EnsureStartTicks(ConnectionItem c)
    {
        if (c.StartTicks != long.MinValue)
            return c.StartTicks;
        var parsed = ParseStartSortTicks(c.Start);
        c.StartTicks = parsed == long.MinValue ? 0L : parsed;
        return c.StartTicks;
    }

    public static long GetDurationSeconds(ConnectionItem c, DateTimeOffset nowUtc)
    {
        var startTicks = EnsureStartTicks(c);
        if (startTicks <= 0)
            return 0;
        var endTicks = c.ClosedAtUnixMs > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(c.ClosedAtUnixMs).UtcTicks
            : nowUtc.UtcTicks;
        var secs = (endTicks - startTicks) / TimeSpan.TicksPerSecond;
        return secs < 0 ? 0 : secs;
    }

    public static string FormatDuration(long seconds)
    {
        if (seconds < 0) seconds = 0;
        if (seconds < 60) return $"{seconds}s";
        if (seconds < 3600) return $"{seconds / 60}m {seconds % 60:00}s";
        var hours = seconds / 3600;
        var mins = (seconds % 3600) / 60;
        return $"{hours}h {mins:00}m";
    }

    public static bool MatchesFilters(
        ConnectionItem c,
        string query,
        string netFilter,
        string routeFilter,
        string outboundFilter)
    {
        if (!string.IsNullOrEmpty(netFilter) &&
            !string.Equals(c.Metadata.Network, netFilter, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(routeFilter) && ClassifyRoute(c) != routeFilter)
            return false;

        if (!string.IsNullOrEmpty(outboundFilter))
        {
            var matchedOutbound = false;
            if (c.Chains.Count > 0)
            {
                foreach (var ch in c.Chains)
                {
                    if (string.Equals(ch?.Trim(), outboundFilter, StringComparison.OrdinalIgnoreCase))
                    {
                        matchedOutbound = true;
                        break;
                    }
                }
            }
            else if (string.Equals(GetPrimaryOutbound(c), outboundFilter, StringComparison.OrdinalIgnoreCase))
            {
                matchedOutbound = true;
            }
            if (!matchedOutbound)
                return false;
        }

        if (!string.IsNullOrEmpty(query))
        {
            var matchedQuery =
                c.Metadata.Host.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                c.Metadata.DestinationIp.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                c.Metadata.DestinationPort.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                c.Metadata.SourceIp.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                c.Metadata.Process.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                c.Metadata.ProcessPath.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                c.Rule.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                c.RulePayload.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                c.Chains.Any(ch => ch.Contains(query, StringComparison.OrdinalIgnoreCase));
            if (!matchedQuery)
                return false;
        }

        return true;
    }

    public static List<ConnectionItem> SortConnections(
        IEnumerable<ConnectionItem> items,
        string sortBy,
        bool descending,
        DateTimeOffset nowUtc)
    {
        var list = items is List<ConnectionItem> existing ? [.. existing] : items.ToList();
        for (var i = 0; i < list.Count; i++)
            EnsureStartTicks(list[i]);

        list.Sort((a, b) =>
        {
            var cmp = sortBy switch
            {
                "downRate" => a.DownloadRate.CompareTo(b.DownloadRate),
                "upRate" => a.UploadRate.CompareTo(b.UploadRate),
                "downTotal" => a.Download.CompareTo(b.Download),
                "upTotal" => a.Upload.CompareTo(b.Upload),
                "duration" => GetDurationSeconds(a, nowUtc).CompareTo(GetDurationSeconds(b, nowUtc)),
                _ => CompareTime(a, b)
            };

            if (cmp != 0)
                return descending ? -cmp : cmp;

            // Deterministic tie-breakers
            var totalCmp = (a.Download + a.Upload).CompareTo(b.Download + b.Upload);
            if (totalCmp != 0)
                return descending ? -totalCmp : totalCmp;

            var startCmp = CompareStartTimestamp(a, b);
            if (startCmp != 0)
                return -startCmp;

            return string.CompareOrdinal(b.Id, a.Id);
        });
        return list;
    }

    internal static long ParseStartSortTicks(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return long.MinValue;
        return DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto)
            ? dto.UtcTicks
            : long.MinValue;
    }

    private static int CompareStartTimestamp(ConnectionItem a, ConnectionItem b)
    {
        var aTicks = EnsureStartTicks(a);
        var bTicks = EnsureStartTicks(b);
        if (aTicks > 0 && bTicks > 0)
        {
            var tickCmp = aTicks.CompareTo(bTicks);
            if (tickCmp != 0)
                return tickCmp;
        }
        return string.CompareOrdinal(a.Start ?? "", b.Start ?? "");
    }

    private static int CompareTime(ConnectionItem a, ConnectionItem b)
    {
        var startCmp = CompareStartTimestamp(a, b);
        if (startCmp != 0)
            return startCmp;

        if (a.ClosedAtUnixMs > 0 && b.ClosedAtUnixMs > 0)
            return a.ClosedAtUnixMs.CompareTo(b.ClosedAtUnixMs);

        // When timestamps tie, treat active connections (ClosedAtUnixMs == 0) as newer than closed ones
        if (a.ClosedAtUnixMs != b.ClosedAtUnixMs)
            return a.ClosedAtUnixMs == 0 ? 1 : -1;

        return 0;
    }

    public static List<(string Name, int Count)> CollectDistinctOutbounds(IEnumerable<ConnectionItem> items)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var canonical = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in items)
        {
            var outbound = GetPrimaryOutbound(c);
            if (string.IsNullOrWhiteSpace(outbound) || outbound == "-")
                continue;
            counts[outbound] = counts.GetValueOrDefault(outbound) + 1;
            canonical.TryAdd(outbound, outbound);
        }

        return counts
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => canonical[kv.Key], StringComparer.OrdinalIgnoreCase)
            .Select(kv => (canonical[kv.Key], kv.Value))
            .ToList();
    }

    public static List<ConnectionGroupStat> Aggregate(
        IEnumerable<ConnectionItem> activeRows,
        IEnumerable<ConnectionItem> closedRows,
        bool includeClosed,
        string groupBy,
        string query,
        string netFilter,
        string routeFilter,
        string outboundFilter) =>
        AggregateWithCounts(activeRows, closedRows, includeClosed, groupBy, query, netFilter, routeFilter, outboundFilter).Groups;

    public static (List<ConnectionGroupStat> Groups, int MatchedCount, int TcpCount, int UdpCount) AggregateWithCounts(
        IEnumerable<ConnectionItem> activeRows,
        IEnumerable<ConnectionItem> closedRows,
        bool includeClosed,
        string groupBy,
        string query,
        string netFilter,
        string routeFilter,
        string outboundFilter)
    {
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var buckets = new Dictionary<string, ConnectionGroupStat>(StringComparer.OrdinalIgnoreCase);
        long grandTotalBytes = 0;
        var matchedCount = 0;
        var tcpCount = 0;
        var udpCount = 0;

        void ProcessRow(ConnectionItem c)
        {
            if (!string.IsNullOrEmpty(c.Id) && !seenIds.Add(c.Id))
                return;
            if (!MatchesFilters(c, query, netFilter, routeFilter, outboundFilter))
                return;

            matchedCount++;
            if (string.Equals(c.Metadata.Network, "tcp", StringComparison.OrdinalIgnoreCase)) tcpCount++;
            else if (string.Equals(c.Metadata.Network, "udp", StringComparison.OrdinalIgnoreCase)) udpCount++;

            var bucketKey = (groupBy switch
            {
                "host" => GetHostOrIp(c),
                "rule" => c.Rule.Trim(),
                "process" => GetProcessName(c),
                _ => GetPrimaryOutbound(c)
            }) ?? "";

            if (!buckets.TryGetValue(bucketKey, out var stat))
            {
                stat = new ConnectionGroupStat { Key = bucketKey, DisplayName = bucketKey };
                buckets[bucketKey] = stat;
            }

            stat.ConnectionCount++;
            if (c.ClosedAtUnixMs == 0)
            {
                stat.ActiveCount++;
                stat.DownloadRate += c.DownloadRate;
                stat.UploadRate += c.UploadRate;
            }
            stat.Download += c.Download;
            stat.Upload += c.Upload;
            grandTotalBytes += c.Download + c.Upload;
        }

        foreach (var c in activeRows) ProcessRow(c);
        if (includeClosed)
            foreach (var c in closedRows) ProcessRow(c);

        var result = buckets.Values
            .OrderByDescending(static s => s.Download + s.Upload)
            .ThenByDescending(static s => s.DownloadRate + s.UploadRate)
            .ThenByDescending(static s => s.ConnectionCount)
            .ThenBy(static s => s.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var stat in result)
        {
            stat.TrafficShare = grandTotalBytes > 0
                ? (double)(stat.Download + stat.Upload) / grandTotalBytes
                : (matchedCount > 0 ? (double)stat.ConnectionCount / matchedCount : 0.0);
        }

        return (result, matchedCount, tcpCount, udpCount);
    }
}
