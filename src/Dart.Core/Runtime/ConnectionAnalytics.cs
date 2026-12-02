using System.Globalization;
using System.Net;
using Dart.Core.Models;

namespace Dart.Core.Runtime;

public static class ConnectionAnalytics
{
    public static string ClassifyRoute(ConnectionItem c)
    {
        foreach (var tok in c.Chains.Append(c.Rule))
        {
            var t = tok.Trim().ToLowerInvariant();
            if (t is "reject" or "reject-drop" or "block") return "reject";
            if (t == "direct") return "direct";
        }
        return "proxy";
    }

    public static string GetPrimaryOutbound(ConnectionItem c)
    {
        if (c.Chains is { Count: > 0 })
        {
            foreach (var ch in c.Chains)
            {
                var trimmed = ch?.Trim();
                if (!string.IsNullOrEmpty(trimmed))
                    return trimmed;
            }
        }
        return ClassifyRoute(c) switch
        {
            "direct" => "DIRECT",
            "reject" => "REJECT",
            _ => "-"
        };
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

    public static long GetDurationSeconds(ConnectionItem c, DateTimeOffset nowUtc)
    {
        if (string.IsNullOrWhiteSpace(c.Start))
            return 0;
        if (!DateTimeOffset.TryParse(c.Start, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var start))
            return 0;
        var end = c.ClosedAtUnixMs > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(c.ClosedAtUnixMs)
            : nowUtc;
        var secs = (long)(end - start).TotalSeconds;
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
        var list = items.ToList();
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

            var startCmp = CompareStartTimestamp(a.Start, b.Start);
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

    private static int CompareStartTimestamp(string? aStart, string? bStart)
    {
        var aTicks = ParseStartSortTicks(aStart);
        var bTicks = ParseStartSortTicks(bStart);
        if (aTicks != long.MinValue && bTicks != long.MinValue)
        {
            var tickCmp = aTicks.CompareTo(bTicks);
            if (tickCmp != 0)
                return tickCmp;
        }
        return string.CompareOrdinal(aStart ?? "", bStart ?? "");
    }

    private static int CompareTime(ConnectionItem a, ConnectionItem b)
    {
        var startCmp = CompareStartTimestamp(a.Start, b.Start);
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
        string outboundFilter)
    {
        var combined = new List<ConnectionItem>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var c in activeRows)
        {
            if (string.IsNullOrEmpty(c.Id) || seenIds.Add(c.Id))
                combined.Add(c);
        }

        if (includeClosed)
        {
            foreach (var c in closedRows)
            {
                if (string.IsNullOrEmpty(c.Id) || seenIds.Add(c.Id))
                    combined.Add(c);
            }
        }

        var buckets = new Dictionary<string, ConnectionGroupStat>(StringComparer.OrdinalIgnoreCase);
        long grandTotalBytes = 0;

        foreach (var c in combined)
        {
            if (!MatchesFilters(c, query, netFilter, routeFilter, outboundFilter))
                continue;

            var key = groupBy switch
            {
                "host" => GetHostOrIp(c),
                "rule" => c.Rule.Trim(),
                "process" => GetProcessName(c),
                _ => GetPrimaryOutbound(c)
            };

            var bucketKey = key ?? "";
            if (!buckets.TryGetValue(bucketKey, out var stat))
            {
                stat = new ConnectionGroupStat
                {
                    Key = bucketKey,
                    DisplayName = bucketKey
                };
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

        var totalConns = buckets.Values.Sum(s => s.ConnectionCount);
        var result = buckets.Values
            .OrderByDescending(s => s.Download + s.Upload)
            .ThenByDescending(s => s.DownloadRate + s.UploadRate)
            .ThenByDescending(s => s.ConnectionCount)
            .ThenBy(s => s.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var stat in result)
        {
            stat.TrafficShare = grandTotalBytes > 0
                ? (double)(stat.Download + stat.Upload) / grandTotalBytes
                : (totalConns > 0 ? (double)stat.ConnectionCount / totalConns : 0.0);
        }

        return result;
    }
}
