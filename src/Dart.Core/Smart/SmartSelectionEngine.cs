using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Dart.Core.Models;
using static System.Math;
using static Dart.Core.Models.Rt;

namespace Dart.Core.Smart;

/// <summary>
/// Read-only client telemetry projection and physical network fingerprint service backed by
/// Fletch Smart v2 (<c>/proxies/{name}/smart</c> and <c>/smart/decisions</c>).
/// Automatic node selection, probing, bucketing, hysteresis, and failover live exclusively
/// inside the Fletch kernel so the client never overrides Smart v2 with stale PUT requests.
/// </summary>
public sealed partial class SmartSelectionEngine {
    private static readonly Lock NetFpLock = new();
    private static string? _cachedNetFp;
    private static long _netFpUntil;
    private static bool _netChangeSub;

    private readonly Lock _gate = new();
    private string _mode = "balanced";
    private string _activeProfileId = "";
    private SmartInspectResponse? _latestInspect;
    private Dictionary<string, SmartNodeQuality> _qualities = new(ScOrd);

    [GeneratedRegex(@"(^|[\s_-])(dart|tun\d*|meta|sing-tun|wintun)([\s_-]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex TunnelNicRegex();

    public SmartSelectionEngine(string rootDirectory) {
        // Retire legacy client-side smart-model-state.json quietly if present;
        // Smart v2 state is owned and persisted across reloads by Fletch Core.
        _ = rootDirectory;
    }

    public string CurrentMode { get { lock (_gate) return _mode; } }

    public SmartInspectResponse? LatestInspect { get { lock (_gate) return _latestInspect; } }

    public void SetMode(string mode) {
        var norm = (mode ?? "balanced").Trim().ToLowerInvariant() switch {
            "latency" => "latency",
            "stable" => "stable",
            _ => "balanced",
        };
        lock (_gate) _mode = norm;
    }

    public void ActivateContext(string activeProfileId, string testUrl, IReadOnlyList<ProxyNode> nodes) {
        _ = testUrl;
        _ = nodes;
        lock (_gate) {
            if (!Eq(_activeProfileId, activeProfileId)) {
                _activeProfileId = activeProfileId ?? "";
                _latestInspect = null;
                _qualities = new(ScOrd);
            }
        }
    }

    public void Reset() {
        lock (_gate) {
            _latestInspect = null;
            _qualities = new(ScOrd);
        }
    }

    public void Flush() { }

    /// <summary>
    /// Updates the client-side read-only quality map from Fletch's <c>GET /proxies/{name}/smart</c> snapshot.
    /// </summary>
    public void UpdateFromKernelInspect(SmartInspectResponse? inspect) {
        if (inspect == null) return;
        var next = new Dictionary<string, SmartNodeQuality>(inspect.Members.Count, ScOrd);
        foreach (var m in inspect.Members) {
            if (Blank(m.Tag)) continue;
            next[m.Tag] = MapMemberQuality(m);
        }
        lock (_gate) {
            _latestInspect = inspect;
            _qualities = next;
        }
    }

    public Dictionary<string, SmartNodeQuality> GetNodeQualities() {
        lock (_gate) return new(_qualities, ScOrd);
    }

    public static SmartNodeQuality MapMemberQuality(SmartMemberTelemetry m) {
        double? rtt = m.Samples > 0 && m.EwmaRttMs > 0 && double.IsFinite(m.EwmaRttMs)
            ? m.EwmaRttMs
            : m.UrlTestLatencyMs > 0 ? m.UrlTestLatencyMs : null;
        var displayDelay = rtt.HasValue ? (int?)Max(1, (int)Round(rtt.Value)) : null;
        string level;
        if (!m.Alive || m.ConsecutiveFails >= 2) {
            level = "poor";
        } else if (m.Samples == 0 && m.UrlTestLatencyMs <= 0) {
            level = "unknown";
        } else {
            var effRtt = rtt ?? 500.0;
            var failRate = Clamp(m.FailureRate, 0.0, 1.0);
            var jitter = Max(0.0, m.JitterMs);
            level = effRtt <= 120 && failRate <= 0.05 && jitter <= 45 ? "excellent"
                : effRtt <= 260 && failRate <= 0.15 ? "good"
                : effRtt <= 520 && failRate <= 0.35 ? "fair"
                : "poor";
        }
        return new() {
            Level = level,
            DisplayDelay = displayDelay,
            Ewma = rtt,
            FailureRate = Clamp(m.FailureRate, 0.0, 1.0),
            ThroughputKbps = Max(0.0, m.ThroughputKbps),
            JitterMs = Max(0.0, m.JitterMs),
            Alive = m.Alive,
            Samples = m.Samples,
            ConsecutiveFails = m.ConsecutiveFails,
            Cost = double.IsFinite(m.Cost) ? Max(0.0, m.Cost) : 0.0,
        };
    }

    public static string ComputeNetworkFingerprint() {
        var now = Environment.TickCount64;
        lock (NetFpLock) {
            if (_cachedNetFp != null && now < _netFpUntil) return _cachedNetFp;
            if (!_netChangeSub) {
                Try(static () => {
                    NetworkChange.NetworkAddressChanged += static (_, _) => {
                        lock (NetFpLock) _netFpUntil = 0;
                    };
                    _netChangeSub = true;
                });
            }
        }
        var fp = Try(static () => {
            List<string> parts = [];
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces()) {
                if (nic.OperationalStatus != OperationalStatus.Up
                    || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;
                if (TunnelNicRegex().IsMatch(nic.Name) || TunnelNicRegex().IsMatch(nic.Description)) continue;
                var props = nic.GetIPProperties();
                var gws = props.GatewayAddresses
                    .Where(static g => g.Address is { AddressFamily: AddressFamily.InterNetwork or AddressFamily.InterNetworkV6 }
                        && !g.Address.IsIPv6LinkLocal)
                    .Select(static g => g.Address.ToString())
                    .Distinct(ScOrd)
                    .OrderBy(static x => x, ScOrd)
                    .ToList();
                var v4 = props.UnicastAddresses
                    .Where(static u => u.Address.AddressFamily == AddressFamily.InterNetwork)
                    .Select(static u => u.Address.ToString())
                    .FirstOrDefault() ?? "";
                if (gws.Count > 0 || v4.Length > 0)
                    parts.Add($"{nic.NetworkInterfaceType}:{nic.Id}:{string.Join(',', gws)}:{v4}");
            }
            if (parts.Count == 0) return "";
            parts.Sort(ScOrd);
            return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('|', parts))))[..16];
        }, "");
        lock (NetFpLock) (_cachedNetFp, _netFpUntil) = (fp, now + 3_000);
        return fp;
    }
}
