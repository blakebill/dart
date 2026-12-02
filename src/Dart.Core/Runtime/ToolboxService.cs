using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dart.Core.Converter;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Serialization;
using Dart.Core.Storage;
using Dart.Core.SystemIntegration;

namespace Dart.Core.Runtime;

public sealed partial class ToolboxService
{
    private static readonly HttpClient DirectProbeClient = new(new SocketsHttpHandler
    {
        UseProxy = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        ConnectTimeout = TimeSpan.FromSeconds(5)
    })
    {
        Timeout = TimeSpan.FromSeconds(8)
    };

    private readonly AppStore _store;
    private readonly CoreManager _core;
    private readonly ClashApiClient _api;
    private readonly Func<Task<(HydratedSubscription Profile, BuiltCoreConfig Built)>> _buildCurrentConfig;

    [GeneratedRegex(@"line\s+(\d+)(?:,\s*column\s+(\d+))?", RegexOptions.IgnoreCase)]
    private static partial Regex YamlLineRegex();

    [GeneratedRegex(@"\b[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\b", RegexOptions.IgnoreCase)]
    private static partial Regex UuidRegex();

    [GeneratedRegex(@"\b(authorization|password|passwd|secret|token|private[-_]?key|client[-_]?secret)\b(\s*[:=]\s*)([^\s,;""']+)", RegexOptions.IgnoreCase)]
    private static partial Regex InlineSecretKeyRegex();

    [GeneratedRegex(@"(?:https?|socks5?|ss|trojan|vmess|vless|hysteria2?|hy2|tuic|anytls)://[^\s""'<>]+", RegexOptions.IgnoreCase)]
    private static partial Regex UrlRedactRegex();

    public ToolboxService(
        AppStore store,
        CoreManager core,
        ClashApiClient api,
        Func<Task<(HydratedSubscription Profile, BuiltCoreConfig Built)>> buildCurrentConfig)
    {
        _store = store;
        _core = core;
        _api = api;
        _buildCurrentConfig = buildCurrentConfig;
    }

    // --- Tool 1: Route Inspector ---

    public async Task<RouteInspectResult> InspectRouteAsync(string rawTarget, CancellationToken ct = default)
    {
        var (host, port, ipVer) = NormalizeTarget(rawTarget);
        var addresses = new List<string>();
        string? dnsError = null;

        if (ipVer.HasValue)
        {
            addresses.Add(host);
        }
        else
        {
            try
            {
                using var dnsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                dnsCts.CancelAfter(5000);
                var resolved = await Dns.GetHostAddressesAsync(host, dnsCts.Token).ConfigureAwait(false);
                addresses = resolved.Select(a => a.ToString()).Distinct(StringComparer.Ordinal).ToList();
            }
            catch (Exception ex)
            {
                dnsError = ex.Message;
            }
        }

        var settings = _store.GetSettings();
        var live = _core.IsRunning;
        var mode = settings.ClashMode;
        List<(string Type, string Payload, string Target)> rules;

        if (live)
        {
            try
            {
                var cfg = await _api.GetConfigsAsync(4000, ct).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(cfg?.Mode)) mode = cfg.Mode.ToLowerInvariant();
            }
            catch { }

            var liveRules = await _api.GetLiveRulesAsync(ct).ConfigureAwait(false);
            if (liveRules.Count > 0)
            {
                rules = liveRules.Select(r => (r.Type.ToUpperInvariant(), r.Payload, r.Proxy)).ToList();
            }
            else
            {
                rules = await BuildGeneratedRuleTuplesAsync().ConfigureAwait(false);
                live = false;
            }
        }
        else
        {
            rules = await BuildGeneratedRuleTuplesAsync().ConfigureAwait(false);
        }

        var unresolved = new List<string>();
        (string Type, string Payload, string Target) matched = ("MATCH", "", AppConstants.ProxyGroup);

        if (mode == "direct") matched = ("MODE", "direct", "DIRECT");
        else if (mode == "global") matched = ("MODE", "global", AppConstants.ProxyGroup);
        else if (mode == "block") matched = ("MODE", "block", "REJECT");
        else
        {
            foreach (var r in rules)
            {
                var eval = EvaluateSingleRule(r.Type, r.Payload, host, port, addresses);
                if (eval == true)
                {
                    matched = r;
                    break;
                }
                if (eval == null && unresolved.Count < 8)
                    unresolved.Add($"{r.Type},{r.Payload}");
            }
        }

        var chain = new List<string> { matched.Target };
        if (_core.IsRunning)
        {
            var cur = matched.Target;
            for (var hop = 0; hop < 8; hop++)
            {
                if (cur is "DIRECT" or "REJECT") break;
                var grp = await _api.GetProxyGroupAsync(cur, ct).ConfigureAwait(false);
                if (string.IsNullOrEmpty(grp?.Now) || grp.Now == cur) break;
                chain.Add(grp.Now);
                cur = grp.Now;
            }
        }

        var finalOutbound = chain[^1];
        var dnsSkipped = ipVer.HasValue;
        var dnsResolver = dnsSkipped ? "" : (finalOutbound == "DIRECT"
            ? (settings.EnableTun || settings.EnableDnsOverride ? settings.DnsLocal : $"system, {settings.DnsLocal}")
            : settings.DnsRemote);
        var dnsDetour = dnsSkipped ? "" : (finalOutbound != "DIRECT" ? AppConstants.ProxyGroup : "DIRECT");

        return new RouteInspectResult
        {
            Input = rawTarget.Trim(),
            Host = host,
            Port = port,
            IpVersion = ipVer,
            Addresses = addresses,
            DnsError = dnsError,
            Source = live ? "live" : "generated",
            MatchedType = matched.Type,
            MatchedPayload = matched.Payload,
            Policy = matched.Target,
            Chain = chain,
            FinalOutbound = finalOutbound,
            DnsResolver = dnsResolver,
            DnsDetour = dnsDetour,
            DnsSkipped = dnsSkipped,
            Confidence = unresolved.Count == 0 && dnsError == null ? "exact" : "estimated",
            UnresolvedRules = unresolved
        };
    }

    private async Task<List<(string Type, string Payload, string Target)>> BuildGeneratedRuleTuplesAsync()
    {
        var (_, built) = await _buildCurrentConfig().ConfigureAwait(false);
        var parsed = ClashYamlParser.Parse(built.Yaml);
        var tuples = new List<(string, string, string)>();
        foreach (var line in parsed.Rules)
        {
            if (!CoreConfigBuilder.TrySplitClashRule(line, out var type, out var payload, out var target, out _))
                continue;
            if (type == "MATCH")
                tuples.Add(("MATCH", "", target));
            else
                tuples.Add((type, payload, target));
        }
        return tuples;
    }

    private static bool? EvaluateSingleRule(string rawType, string payload, string host, int? port, List<string> addresses)
    {
        var type = rawType.Replace("-", "", StringComparison.Ordinal).ToUpperInvariant();
        switch (type)
        {
            case "MATCH" or "FINAL":
                return true;
            case "DOMAIN":
                return string.Equals(host, payload, StringComparison.OrdinalIgnoreCase);
            case "DOMAINSUFFIX":
                var sfx = payload.TrimStart('.', '+');
                return string.Equals(host, sfx, StringComparison.OrdinalIgnoreCase) ||
                       host.EndsWith("." + sfx, StringComparison.OrdinalIgnoreCase);
            case "DOMAINKEYWORD":
                return host.Contains(payload, StringComparison.OrdinalIgnoreCase);
            case "DSTPORT":
                return port.HasValue && MatchesPortSpec(payload, port.Value);
            case "IPCIDR" or "IPCIDR6":
                if (addresses.Count == 0) return null;
                var cleanCidr = payload.Split(',')[0].Trim();
                if (!TryParseMaskedNetwork(cleanCidr, out var net)) return false;
                foreach (var addrStr in addresses)
                {
                    if (IPAddress.TryParse(addrStr, out var ip) && net.Contains(ip))
                        return true;
                }
                return false;
            case "GEOIP" or "GEOSITE" or "RULESET" or "DOMAINREGEX" or "DOMAINWILDCARD" or "LOGICAL" or "AND" or "OR" or "NOT":
                return null;
            default:
                return false;
        }
    }

    internal static bool MatchesPortSpec(string payload, int port)
    {
        if (string.IsNullOrWhiteSpace(payload) || port is < 1 or > 65535)
            return false;
        foreach (var part in payload.Split(['/', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var dash = part.IndexOf('-');
            if (dash > 0 && dash < part.Length - 1)
            {
                if (int.TryParse(part[..dash], NumberStyles.None, CultureInfo.InvariantCulture, out var start) &&
                    int.TryParse(part[(dash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var end) &&
                    start <= end && port >= start && port <= end)
                {
                    return true;
                }
            }
            else if (int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var exact) && exact == port)
            {
                return true;
            }
        }
        return false;
    }

    private static bool TryParseMaskedNetwork(string raw, out IPNetwork network)
    {
        if (IPNetwork.TryParse(raw, out network))
            return true;
        network = default;
        var slash = raw.IndexOf('/');
        if (slash <= 0 || slash >= raw.Length - 1) return false;
        if (!IPAddress.TryParse(raw[..slash], out var ip)) return false;
        if (!int.TryParse(raw[(slash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var prefix)) return false;
        var bytes = ip.GetAddressBytes();
        var maxBits = bytes.Length * 8;
        if (prefix < 0 || prefix > maxBits) return false;
        var fullBytes = prefix / 8;
        var remBits = prefix % 8;
        if (fullBytes < bytes.Length)
        {
            if (remBits > 0)
            {
                bytes[fullBytes] &= (byte)(0xFF << (8 - remBits));
                fullBytes++;
            }
            for (var i = fullBytes; i < bytes.Length; i++)
                bytes[i] = 0;
        }
        network = new IPNetwork(new IPAddress(bytes), prefix);
        return true;
    }

    private static (string Host, int? Port, int? IpVersion) NormalizeTarget(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new ArgumentException("Please enter a domain, IP address, or URL.");
        var s = raw.Trim();

        if (s.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(s, UriKind.Absolute, out var uri))
                throw new ArgumentException("Invalid URL.");
            var cleanHost = uri.Host.Trim('[', ']');
            var ipV = IPAddress.TryParse(cleanHost, out var uIp) ? (uIp.AddressFamily == AddressFamily.InterNetworkV6 ? 6 : 4) : (int?)null;
            return (cleanHost, uri.Port > 0 ? uri.Port : null, ipV);
        }

        if (IPAddress.TryParse(s, out var directIp))
            return (directIp.ToString(), null, directIp.AddressFamily == AddressFamily.InterNetworkV6 ? 6 : 4);

        var colon = s.LastIndexOf(':');
        if (colon > 0 && int.TryParse(s[(colon + 1)..], out var parsedPort) && parsedPort is >= 1 and <= 65535)
        {
            var h = s[..colon].Trim('[', ']');
            var ipV = IPAddress.TryParse(h, out var pIp) ? (pIp.AddressFamily == AddressFamily.InterNetworkV6 ? 6 : 4) : (int?)null;
            return (h, parsedPort, ipV);
        }

        return (s, null, null);
    }

    // --- Tool 2: Port Inspector ---

    public async Task<List<PortInspectItem>> InspectPortsAsync(string rawPorts, CancellationToken ct = default)
    {
        var ports = ParsePortList(rawPorts);
        var settings = _store.GetSettings();
        var running = _core.IsRunning;
        var corePid = _core.ProcessId;
        var listeners = QueryTcpListenersByPort();

        var tasks = ports.Select(async port =>
        {
            var sw = Stopwatch.StartNew();
            var listening = await CoreManager.IsPortOpenAsync(port, 1500).ConfigureAwait(false);
            sw.Stop();

            var role = port == settings.MixedPort ? "mixed"
                : port == settings.ClashApiPort ? "clash-api"
                : "custom";
            var expected = running && role != "custom";

            int? ownerPid = null;
            string? ownerName = null;
            if (listeners.TryGetValue(port, out var pid))
            {
                ownerPid = pid;
                try
                {
                    using var p = Process.GetProcessById(pid);
                    ownerName = p.ProcessName;
                }
                catch { ownerName = $"PID {pid}"; }
            }

            var ours = ownerPid.HasValue && corePid.HasValue && ownerPid.Value == corePid.Value;
            var conflict = listening && !ours && (expected || role != "custom");
            var status = conflict || (expected && !listening) ? "fail"
                : (listening && !expected) ? "warn"
                : "pass";

            return new PortInspectItem
            {
                Port = port,
                Role = role,
                Listening = listening,
                Expected = expected,
                Ours = ours,
                Conflict = conflict,
                OwnerPid = ownerPid,
                OwnerName = ownerName,
                DurationMs = sw.ElapsedMilliseconds,
                Status = status
            };
        });

        return (await Task.WhenAll(tasks).ConfigureAwait(false)).ToList();
    }

    private static List<int> ParsePortList(string raw)
    {
        var list = new List<int>();
        foreach (var tok in (raw ?? "").Split([',', ' ', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!int.TryParse(tok, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
                throw new ArgumentException($"Invalid port number: {tok}");
            if (!list.Contains(port))
                list.Add(port);
        }
        if (list.Count is < 1 or > 20)
            throw new ArgumentException("Specify between 1 and 20 ports.");
        return list;
    }

    private static Dictionary<int, int> QueryTcpListenersByPort()
    {
        var map = new Dictionary<int, int>();
        QueryTcpListenersFamily(Win32Native.AF_INET, map);
        QueryTcpListenersFamily(Win32Native.AF_INET6, map);
        return map;
    }

    private static unsafe void QueryTcpListenersFamily(int af, Dictionary<int, int> map)
    {
        var size = 0;
        var res = Win32Native.GetExtendedTcpTable(0, ref size, false, af, Win32Native.TCP_TABLE_OWNER_PID_LISTENER, 0);
        if (res != Win32Native.ERROR_INSUFFICIENT_BUFFER && res != 0) return;
        if (size <= 0) return;

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var buf = Marshal.AllocHGlobal(size);
            try
            {
                res = Win32Native.GetExtendedTcpTable(buf, ref size, false, af, Win32Native.TCP_TABLE_OWNER_PID_LISTENER, 0);
                if (res == Win32Native.ERROR_INSUFFICIENT_BUFFER)
                    continue;
                if (res != 0)
                    return;

                var numEntries = Marshal.ReadInt32(buf);
                var ptr = buf + 4;
                if (af == Win32Native.AF_INET)
                {
                    var rowSize = System.Runtime.CompilerServices.Unsafe.SizeOf<Win32Native.MIB_TCPROW_OWNER_PID>();
                    for (var i = 0; i < numEntries; i++)
                    {
                        Win32Native.MIB_TCPROW_OWNER_PID row;
                        unsafe { row = System.Runtime.CompilerServices.Unsafe.ReadUnaligned<Win32Native.MIB_TCPROW_OWNER_PID>((void*)(ptr + i * rowSize)); }
                        if (row.dwState != Win32Native.MIB_TCP_STATE_LISTEN) continue;
                        var port = ((int)(row.dwLocalPort & 0xFF) << 8) | (int)((row.dwLocalPort >> 8) & 0xFF);
                        var isLoopbackOrAny = row.dwLocalAddr == 0 || row.dwLocalAddr == 0x0100007F;
                        if (isLoopbackOrAny) map[port] = (int)row.dwOwningPid;
                        else map.TryAdd(port, (int)row.dwOwningPid);
                    }
                }
                else
                {
                    var rowSize = System.Runtime.CompilerServices.Unsafe.SizeOf<Win32Native.MIB_TCP6ROW_OWNER_PID>();
                    for (var i = 0; i < numEntries; i++)
                    {
                        Win32Native.MIB_TCP6ROW_OWNER_PID row;
                        unsafe { row = System.Runtime.CompilerServices.Unsafe.ReadUnaligned<Win32Native.MIB_TCP6ROW_OWNER_PID>((void*)(ptr + i * rowSize)); }
                        if (row.dwState != Win32Native.MIB_TCP_STATE_LISTEN) continue;
                        var port = ((int)(row.dwLocalPort & 0xFF) << 8) | (int)((row.dwLocalPort >> 8) & 0xFF);
                        map.TryAdd(port, (int)row.dwOwningPid);
                    }
                }
                return;
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }
    }

    // --- Tool 3: DNS Comparison & Poisoning Detector ---

    public async Task<DnsCompareResult> CompareDnsAsync(string rawHost, CancellationToken ct = default)
    {
        var (host, _, ipVer) = NormalizeTarget(rawHost);
        if (ipVer.HasValue)
            throw new ArgumentException("Enter a domain name rather than an IP literal.");

        var settings = _store.GetSettings();
        var proxyPort = _core.IsRunning ? settings.MixedPort : 0;

        var sysTask = ProbeSystemDnsAsync(host, ct);
        var localTask = ProbeWireDnsAsync("local", settings.DnsLocal, host, proxyPort: 0, ct);
        var remoteTask = ProbeWireDnsAsync("remote", settings.DnsRemote, host, proxyPort, ct);

        await Task.WhenAll(sysTask, localTask, remoteTask).ConfigureAwait(false);
        var results = new List<DnsProbeItem> { sysTask.Result, localTask.Result, remoteTask.Result };

        var (status, code, values) = AssessDnsAnomalies(results);
        return new DnsCompareResult
        {
            Host = host,
            Results = results,
            AssessmentStatus = status,
            AssessmentResult = code,
            AssessmentValues = values
        };
    }

    private static async Task<DnsProbeItem> ProbeSystemDnsAsync(string host, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(6000);
            var addrs = await Dns.GetHostAddressesAsync(host, cts.Token).ConfigureAwait(false);
            sw.Stop();
            return new DnsProbeItem
            {
                Id = "system",
                Address = "System DNS",
                Via = "system",
                Status = "pass",
                Answers = addrs.Select(a => a.ToString()).Distinct(StringComparer.Ordinal).ToList(),
                DurationMs = sw.ElapsedMilliseconds
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new DnsProbeItem
            {
                Id = "system",
                Address = "System DNS",
                Via = "system",
                Status = "fail",
                DurationMs = sw.ElapsedMilliseconds,
                Error = ex.Message
            };
        }
    }

    private static async Task<DnsProbeItem> ProbeWireDnsAsync(
        string id,
        string serverSpec,
        string domain,
        int proxyPort,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var via = proxyPort > 0 ? "proxy" : "direct";
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(7000);

            var qA = BuildDnsWireQuery(domain, qtype: 1);
            var qAAAA = BuildDnsWireQuery(domain, qtype: 28);

            var t1 = SendDnsWireSafeAsync(serverSpec, qA, proxyPort, cts.Token);
            var t2 = SendDnsWireSafeAsync(serverSpec, qAAAA, proxyPort, cts.Token);
            await Task.WhenAll(t1, t2).ConfigureAwait(false);

            var (resA, errA) = t1.Result;
            var (resAAAA, errAAAA) = t2.Result;
            if (resA == null && resAAAA == null)
                throw errA ?? errAAAA ?? new IOException("DNS query failed.");

            var answers = (resA != null ? ParseDnsWireAnswers(resA) : Enumerable.Empty<string>())
                .Concat(resAAAA != null ? ParseDnsWireAnswers(resAAAA) : Enumerable.Empty<string>())
                .Distinct(StringComparer.Ordinal)
                .ToList();
            sw.Stop();

            return new DnsProbeItem
            {
                Id = id,
                Address = serverSpec,
                Via = via,
                Status = answers.Count > 0 ? "pass" : "fail",
                Answers = answers,
                DurationMs = sw.ElapsedMilliseconds,
                Error = answers.Count == 0 ? "No A/AAAA records returned." : null
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new DnsProbeItem
            {
                Id = id,
                Address = serverSpec,
                Via = via,
                Status = "fail",
                DurationMs = sw.ElapsedMilliseconds,
                Error = ex.Message
            };
        }
    }

    private static async Task<(byte[]? Data, Exception? Error)> SendDnsWireSafeAsync(string serverSpec, byte[] wireQuery, int proxyPort, CancellationToken ct)
    {
        try
        {
            return (await SendDnsWireAsync(serverSpec, wireQuery, proxyPort, ct).ConfigureAwait(false), null);
        }
        catch (Exception ex)
        {
            return (null, ex);
        }
    }

    internal static async Task<byte[]> SendDnsWireAsync(string serverSpec, byte[] wireQuery, int proxyPort, CancellationToken ct)
    {
        var spec = serverSpec.Trim();
        var hashIdx = spec.IndexOf('#');
        if (hashIdx >= 0)
            spec = spec[..hashIdx].Trim();
        if (string.IsNullOrWhiteSpace(spec))
            throw new ArgumentException("DNS server specification is empty.");

        if (spec.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            spec.StartsWith("h3://", StringComparison.OrdinalIgnoreCase) ||
            spec.StartsWith("http3://", StringComparison.OrdinalIgnoreCase))
        {
            var httpsUrl = "https://" + spec[(spec.IndexOf("://", StringComparison.Ordinal) + 3)..];
            var b64Url = Convert.ToBase64String(wireQuery).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            var sep = httpsUrl.Contains('?') ? '&' : '?';

            HttpClient client;
            HttpClient? owned = null;
            if (proxyPort > 0)
            {
                var handler = new SocketsHttpHandler
                {
                    UseProxy = true,
                    Proxy = new WebProxy($"http://127.0.0.1:{proxyPort}"),
                    ConnectTimeout = TimeSpan.FromSeconds(5)
                };
                owned = new HttpClient(handler, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(7) };
                client = owned;
            }
            else
            {
                client = DirectProbeClient;
            }
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{httpsUrl}{sep}dns={b64Url}");
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/dns-message"));
                using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                return await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                owned?.Dispose();
            }
        }

        string host;
        int port;
        var useTls = false;
        var useUdp = true;

        if (spec.Contains("://", StringComparison.Ordinal))
        {
            var u = new Uri(spec);
            if (u.Scheme.Equals("quic", StringComparison.OrdinalIgnoreCase))
                throw new NotSupportedException("DNS-over-QUIC (quic://) direct comparison probe is not supported.");
            host = u.Host.Trim('[', ']');
            useTls = u.Scheme.Equals("tls", StringComparison.OrdinalIgnoreCase);
            useUdp = u.Scheme.Equals("udp", StringComparison.OrdinalIgnoreCase) && proxyPort <= 0;
            port = u.Port > 0 ? u.Port : (useTls ? 853 : 53);
        }
        else
        {
            ParseBareDnsHostPort(spec, out host, out port);
            useUdp = proxyPort <= 0;
        }

        if (useUdp)
        {
            var family = IPAddress.TryParse(host, out var udpIp) ? udpIp.AddressFamily : AddressFamily.InterNetwork;
            using var udp = new UdpClient(family);
            await udp.SendAsync(wireQuery, host, port, ct).ConfigureAwait(false);
            var res = await udp.ReceiveAsync(ct).ConfigureAwait(false);
            // If DNS response is truncated (TC=1), transparently retry over TCP per RFC 1035
            if (res.Buffer.Length < 12 || (res.Buffer[2] & 0x02) == 0)
                return res.Buffer;
        }

        using var tcp = new TcpClient();
        if (proxyPort > 0)
        {
            await tcp.ConnectAsync("127.0.0.1", proxyPort, ct).ConfigureAwait(false);
            var ns = tcp.GetStream();
            var connectHost = host.Contains(':') ? $"[{host}]" : host;
            var connectReq = Encoding.ASCII.GetBytes($"CONNECT {connectHost}:{port} HTTP/1.1\r\nHost: {connectHost}:{port}\r\n\r\n");
            await ns.WriteAsync(connectReq, ct).ConfigureAwait(false);
            var statusLine = await ReadHttpConnectResponseHeadersAsync(ns, ct).ConfigureAwait(false);
            if (!IsHttp200StatusLine(statusLine))
                throw new IOException($"Proxy CONNECT failed: {statusLine}");
        }
        else
        {
            await tcp.ConnectAsync(host, port, ct).ConfigureAwait(false);
        }

        Stream transport = tcp.GetStream();
        if (useTls)
        {
            var ssl = new SslStream(transport, leaveInnerStreamOpen: false);
            try
            {
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, ct).ConfigureAwait(false);
            }
            catch
            {
                await ssl.DisposeAsync().ConfigureAwait(false);
                throw;
            }
            transport = ssl;
        }

        await using (transport)
        {
            var framed = new byte[wireQuery.Length + 2];
            BinaryPrimitives.WriteUInt16BigEndian(framed.AsSpan(0, 2), (ushort)wireQuery.Length);
            Buffer.BlockCopy(wireQuery, 0, framed, 2, wireQuery.Length);
            await transport.WriteAsync(framed, ct).ConfigureAwait(false);

            var lenBuf = new byte[2];
            await transport.ReadExactlyAsync(lenBuf, ct).ConfigureAwait(false);
            var respLen = BinaryPrimitives.ReadUInt16BigEndian(lenBuf);
            var respBuf = new byte[respLen];
            await transport.ReadExactlyAsync(respBuf, ct).ConfigureAwait(false);
            return respBuf;
        }
    }

    private static byte[] BuildDnsWireQuery(string domain, ushort qtype)
    {
        var asciiDomain = new IdnMapping().GetAscii(domain.Trim().TrimEnd('.'));
        using var ms = new MemoryStream(64);
        Span<byte> header = stackalloc byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(header[0..2], (ushort)RandomNumberGenerator.GetInt32(1, 65535));
        BinaryPrimitives.WriteUInt16BigEndian(header[2..4], 0x0100); // RD=1
        BinaryPrimitives.WriteUInt16BigEndian(header[4..6], 1);      // QDCOUNT=1
        ms.Write(header);

        foreach (var label in asciiDomain.Split('.'))
        {
            var bytes = Encoding.ASCII.GetBytes(label);
            if (bytes.Length is 0 or > 63)
                throw new ArgumentException($"Invalid DNS label in domain: {domain}");
            ms.WriteByte((byte)bytes.Length);
            ms.Write(bytes);
        }
        ms.WriteByte(0);

        Span<byte> tail = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(tail[0..2], qtype);
        BinaryPrimitives.WriteUInt16BigEndian(tail[2..4], 1); // IN
        ms.Write(tail);
        return ms.ToArray();
    }

    private static List<string> ParseDnsWireAnswers(ReadOnlySpan<byte> msg)
    {
        var list = new List<string>();
        if (msg.Length < 12) return list;
        var qdCount = BinaryPrimitives.ReadUInt16BigEndian(msg[4..6]);
        var anCount = BinaryPrimitives.ReadUInt16BigEndian(msg[6..8]);
        var offset = 12;

        for (var q = 0; q < qdCount; q++)
        {
            if (!SkipDnsName(msg, ref offset) || offset + 4 > msg.Length) return list;
            offset += 4;
        }

        for (var a = 0; a < anCount; a++)
        {
            if (!SkipDnsName(msg, ref offset) || offset + 10 > msg.Length) break;
            var rtype = BinaryPrimitives.ReadUInt16BigEndian(msg.Slice(offset, 2));
            var rdLen = BinaryPrimitives.ReadUInt16BigEndian(msg.Slice(offset + 8, 2));
            offset += 10;
            if (offset + rdLen > msg.Length) break;

            if (rtype == 1 && rdLen == 4)
                list.Add(new IPAddress(msg.Slice(offset, 4)).ToString());
            else if (rtype == 28 && rdLen == 16)
                list.Add(new IPAddress(msg.Slice(offset, 16)).ToString());

            offset += rdLen;
        }
        return list;
    }

    private static bool SkipDnsName(ReadOnlySpan<byte> msg, ref int offset)
    {
        var jumps = 0;
        while (offset < msg.Length && jumps++ < 64)
        {
            var len = msg[offset];
            if (len == 0) { offset++; return true; }
            if ((len & 0xC0) == 0xC0)
            {
                if (offset + 1 >= msg.Length) return false;
                offset += 2;
                return true;
            }
            offset += 1 + len;
        }
        return false;
    }

    private static async Task<string> ReadHttpConnectResponseHeadersAsync(Stream stream, CancellationToken ct)
    {
        var headerBytes = new List<byte>(256);
        var one = new byte[1];
        while (headerBytes.Count < 16_384)
        {
            var read = await stream.ReadAsync(one, ct).ConfigureAwait(false);
            if (read == 0)
                throw new IOException("Proxy closed connection before completing CONNECT response.");
            headerBytes.Add(one[0]);
            var n = headerBytes.Count;
            if (n >= 4 &&
                headerBytes[n - 4] == '\r' && headerBytes[n - 3] == '\n' &&
                headerBytes[n - 2] == '\r' && headerBytes[n - 1] == '\n')
            {
                var text = Encoding.ASCII.GetString(CollectionsMarshal.AsSpan(headerBytes));
                var crlf = text.IndexOf("\r\n", StringComparison.Ordinal);
                return crlf >= 0 ? text[..crlf] : text;
            }
        }
        throw new IOException("Proxy CONNECT response headers exceeded 16 KB.");
    }

    internal static bool IsHttp200StatusLine(string statusLine)
    {
        if (string.IsNullOrWhiteSpace(statusLine) || !statusLine.StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase))
            return false;
        var sp = statusLine.IndexOf(' ');
        if (sp < 0) return false;
        var rest = statusLine[(sp + 1)..].TrimStart();
        if (rest.Length < 3 || !rest.StartsWith("200", StringComparison.Ordinal))
            return false;
        return rest.Length == 3 || rest[3] == ' ' || rest[3] == '\t';
    }

    internal static (string Status, string Code, List<string> Values) AssessDnsAnomalies(List<DnsProbeItem> items)
    {
        var suspicious = new List<string>();
        foreach (var item in items.Where(x => x.Status == "pass"))
        {
            if (IsExpectedTunFakeIpItem(item))
                continue;
            foreach (var ans in item.Answers)
            {
                if (IPAddress.TryParse(ans, out var ip) && IsPrivateOrReservedIp(ip))
                    suspicious.Add($"{item.Id}:{ans}");
            }
        }
        if (suspicious.Count > 0)
            return ("warn", "suspicious-private", suspicious);

        var passed = items
            .Where(x => x.Status == "pass" && x.Answers.Count > 0 && !IsExpectedTunFakeIpItem(x))
            .ToList();
        if (passed.Count < 2)
            return ("skip", "inconclusive", []);

        var remote = passed.FirstOrDefault(x => x.Id == "remote") ?? passed[^1];
        var remoteSet = remote.Answers.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var divergent = new List<string>();
        foreach (var other in passed.Where(x => x.Id != remote.Id))
        {
            if (!other.Answers.Any(remoteSet.Contains))
                divergent.Add(other.Id);
        }

        return divergent.Count > 0
            ? ("warn", "divergent", divergent)
            : ("pass", "no-anomaly", []);
    }

    private static bool IsExpectedTunFakeIpItem(DnsProbeItem item) =>
        string.Equals(item.Id, "system", StringComparison.OrdinalIgnoreCase) &&
        item.Answers.Count > 0 &&
        item.Answers.All(ans => IPAddress.TryParse(ans, out var ip) && IsTunFakeIp(ip));

    internal static bool IsTunFakeIp(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = ip.GetAddressBytes();
        return b[0] == 198 && b[1] is 18 or 19;
    }

    private static bool IsPrivateOrReservedIp(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) || ip.IsIPv6LinkLocal)
            return true;
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] is 0 or 10 or 127 ||
                   (b[0] == 172 && b[1] is >= 16 and <= 31) ||
                   (b[0] == 192 && b[1] == 168) ||
                   (b[0] == 169 && b[1] == 254) ||
                   b[0] >= 224;
        }
        var b6 = ip.GetAddressBytes();
        return (b6[0] & 0xFE) == 0xFC;
    }

    // --- Tool 4: One-Click Network Diagnostics ---

    public async Task<NetworkDiagResult> RunNetworkDiagnosticsAsync(bool systemProxyEnabled, CancellationToken ct = default)
    {
        var settings = _store.GetSettings();
        var activeCore = AppConstants.NormalizeCoreType(settings.CoreType);
        var coreDisplay = AppConstants.CoreDisplayName(activeCore);
        var isFletch = activeCore == AppConstants.CoreTypeFletch;
        var checks = new List<NetworkDiagCheck>();

        var bin = _core.ResolveBinaryPath();
        checks.Add(new NetworkDiagCheck
        {
            Id = "coreInstalled",
            Status = bin != null ? "pass" : "fail",
            Detail = bin != null ? $"{coreDisplay} ({bin})" : $"{coreDisplay} binary missing"
        });

        var running = _core.IsRunning;
        checks.Add(new NetworkDiagCheck
        {
            Id = "coreRunning",
            Status = running ? "pass" : "warn",
            Detail = running ? $"{coreDisplay} PID {_core.ProcessId}" : $"{coreDisplay} stopped"
        });

        var sw = Stopwatch.StartNew();
        var mixedOpen = await CoreManager.IsPortOpenAsync(settings.MixedPort, 800).ConfigureAwait(false);
        checks.Add(new NetworkDiagCheck
        {
            Id = "mixedPort",
            Status = running ? (mixedOpen ? "pass" : "fail") : (mixedOpen ? "warn" : "skip"),
            Detail = $"127.0.0.1:{settings.MixedPort} ({(mixedOpen ? "open" : "closed")})",
            DurationMs = sw.ElapsedMilliseconds
        });

        sw.Restart();
        var apiOpen = await CoreManager.IsPortOpenAsync(settings.ClashApiPort, 800).ConfigureAwait(false);
        checks.Add(new NetworkDiagCheck
        {
            Id = "apiPort",
            Status = running ? (apiOpen ? "pass" : "fail") : (apiOpen ? "warn" : "skip"),
            Detail = $"127.0.0.1:{settings.ClashApiPort} ({(apiOpen ? "open" : "closed")})",
            DurationMs = sw.ElapsedMilliseconds
        });

        FletchInfoResponse? fletchInfo = null;
        sw.Restart();
        if (running)
        {
            try
            {
                var ver = await _api.GetVersionAsync(ct).ConfigureAwait(false);
                if (isFletch)
                {
                    try { fletchInfo = await _api.GetFletchInfoAsync(ct).ConfigureAwait(false); } catch { }
                }
                var apiDetail = fletchInfo != null
                    ? $"Fletch v{fletchInfo.Version ?? ver?.Version ?? "0.1.0"}"
                    : (ver?.Version != null ? $"{coreDisplay} v{ver.Version}" : $"{coreDisplay} Authenticated");
                checks.Add(new NetworkDiagCheck
                {
                    Id = "clashApi",
                    Status = "pass",
                    Detail = apiDetail,
                    DurationMs = sw.ElapsedMilliseconds
                });
            }
            catch (Exception ex)
            {
                checks.Add(new NetworkDiagCheck
                {
                    Id = "clashApi",
                    Status = "fail",
                    Detail = ex.Message,
                    DurationMs = sw.ElapsedMilliseconds
                });
            }
        }
        else
        {
            checks.Add(new NetworkDiagCheck { Id = "clashApi", Status = "skip", Detail = $"{coreDisplay} stopped" });
        }

        if (isFletch)
        {
            if (running && fletchInfo != null)
            {
                var backend = fletchInfo.GeodataBackend ?? "none";
                var isMmap = string.Equals(backend, "fgd-mmap", StringComparison.OrdinalIgnoreCase);
                checks.Add(new NetworkDiagCheck
                {
                    Id = "geodataBackend",
                    Status = isMmap ? "pass" : "warn",
                    Detail = isMmap
                        ? $"Fast Rule Index ({fletchInfo.FgdGeositeCategories} GeoSite / {fletchInfo.FgdGeoipCategories} GeoIP)"
                        : $"{backend} (rebuild fletch.fgd for faster startup & lower memory)"
                });
            }
            else if (FileUtils.TryReadFletchGeoHeader(_core.FletchGeoDataPath, out var gsCount, out var giCount, out _))
            {
                var stale = _core.IsFletchGeoDataStaleOrMissing();
                checks.Add(new NetworkDiagCheck
                {
                    Id = "geodataBackend",
                    Status = stale ? "warn" : "pass",
                    Detail = stale
                        ? $"fletch.fgd stale ({gsCount} GeoSite / {giCount} GeoIP)"
                        : $"fletch.fgd ready ({gsCount} GeoSite / {giCount} GeoIP)"
                });
            }
            else
            {
                checks.Add(new NetworkDiagCheck
                {
                    Id = "geodataBackend",
                    Status = "warn",
                    Detail = "fletch.fgd not compiled"
                });
            }
        }

        var regActive = SystemProxyService.IsProxyActiveFor(settings.MixedPort);
        checks.Add(new NetworkDiagCheck
        {
            Id = "systemProxy",
            Status = systemProxyEnabled == regActive ? "pass" : "warn",
            Detail = regActive ? $"127.0.0.1:{settings.MixedPort}" : "Disabled"
        });

        var hasTun = false;
        if (!settings.EnableTun)
        {
            checks.Add(new NetworkDiagCheck { Id = "tun", Status = "skip", Detail = "TUN disabled" });
        }
        else
        {
            hasTun = TunAdapterService.HasActiveTunInterface();
            checks.Add(new NetworkDiagCheck
            {
                Id = "tun",
                Status = hasTun ? "pass" : "fail",
                Detail = hasTun ? "Adapter active" : "Adapter not detected"
            });
        }

        var dnsProbe = await ProbeSystemDnsAsync("www.gstatic.com", ct).ConfigureAwait(false);
        checks.Add(new NetworkDiagCheck
        {
            Id = "dns",
            Status = dnsProbe.Status,
            Detail = dnsProbe.Status == "pass" ? string.Join(", ", dnsProbe.Answers.Take(3)) : (dnsProbe.Error ?? "Failed"),
            DurationMs = dnsProbe.DurationMs
        });

        var (directIp, directMs, directErr) = await ProbeEgressIpAsync(proxyPort: 0, ct).ConfigureAwait(false);
        checks.Add(new NetworkDiagCheck
        {
            Id = "directIp",
            Status = directIp != null ? "pass" : "warn",
            Detail = directIp ?? directErr ?? "Unavailable",
            DurationMs = directMs
        });

        if (running)
        {
            var (proxyIp, proxyMs, proxyErr) = await ProbeEgressIpAsync(settings.MixedPort, ct).ConfigureAwait(false);
            checks.Add(new NetworkDiagCheck
            {
                Id = "proxyIp",
                Status = proxyIp != null ? "pass" : "fail",
                Detail = proxyIp ?? proxyErr ?? "Unavailable",
                DurationMs = proxyMs
            });

            if (directIp != null && proxyIp != null)
            {
                var same = string.Equals(directIp, proxyIp, StringComparison.OrdinalIgnoreCase);
                var tunActive = settings.EnableTun && hasTun;
                checks.Add(new NetworkDiagCheck
                {
                    Id = "egressCompare",
                    Status = same && !tunActive ? "warn" : "pass",
                    Detail = same && tunActive ? $"{directIp} → {proxyIp} (TUN)" : $"{directIp} → {proxyIp}"
                });
            }
            else
            {
                checks.Add(new NetworkDiagCheck { Id = "egressCompare", Status = "skip", Detail = "Incomplete egress IP data" });
            }
        }
        else
        {
            checks.Add(new NetworkDiagCheck { Id = "proxyIp", Status = "skip", Detail = "Core stopped" });
            checks.Add(new NetworkDiagCheck { Id = "egressCompare", Status = "skip", Detail = "Core stopped" });
        }

        return new NetworkDiagResult
        {
            GeneratedAt = DateTimeOffset.UtcNow.ToString("O"),
            CoreType = AppConstants.NormalizeCoreType(_store.GetSettings().CoreType),
            Checks = checks,
            PassCount = checks.Count(c => c.Status == "pass"),
            WarnCount = checks.Count(c => c.Status == "warn"),
            FailCount = checks.Count(c => c.Status == "fail"),
            SkipCount = checks.Count(c => c.Status == "skip")
        };
    }

    private static async Task<(string? Ip, long DurationMs, string? Error)> ProbeEgressIpAsync(int proxyPort, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            HttpClient client;
            HttpClient? owned = null;
            if (proxyPort > 0)
            {
                var handler = new SocketsHttpHandler
                {
                    UseProxy = true,
                    Proxy = new WebProxy($"http://127.0.0.1:{proxyPort}"),
                    ConnectTimeout = TimeSpan.FromSeconds(5)
                };
                owned = new HttpClient(handler, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(8) };
                client = owned;
            }
            else
            {
                client = DirectProbeClient;
            }
            try
            {
                var json = await client.GetStringAsync("https://api.ipify.org?format=json", ct).ConfigureAwait(false);
                var dto = JsonSerializer.Deserialize(json, DartJsonContext.Default.IpifyResponseDto);
                sw.Stop();
                return (dto?.Ip, sw.ElapsedMilliseconds, null);
            }
            finally
            {
                owned?.Dispose();
            }
        }
        catch (Exception ex)
        {
            sw.Stop();
            return (null, sw.ElapsedMilliseconds, ex.Message);
        }
    }

    // --- Tool 5: Mihomo Config Validator ---

    public async Task<ConfigCheckResult> CheckConfigAsync(CancellationToken ct = default)
    {
        const int maxPreviewChars = 180 * 1024;
        var (profile, built) = await _buildCurrentConfig().ConfigureAwait(false);
        var fullProfile = _store.GetSubscription(profile.Id, includeRaw: true) ?? profile;
        var rawSource = fullProfile.Raw ?? "";

        var settings = _store.GetSettings();
        var activeCore = AppConstants.NormalizeCoreType(settings.CoreType);
        var coreDisplay = AppConstants.CoreDisplayName(activeCore);
        var bin = _core.ResolveBinaryPath();
        string valStatus;
        string valMessage;
        int? errLine = null, errCol = null;

        if (bin == null)
        {
            valStatus = "missing";
            valMessage = $"{coreDisplay} binary is not installed.";
        }
        else
        {
            var (ok, output) = await _core.ValidateConfigYamlAsync(built.Yaml, ct).ConfigureAwait(false);
            valStatus = ok ? "pass" : "fail";
            valMessage = string.IsNullOrWhiteSpace(output) ? (ok ? "Configuration test passed." : "Configuration test failed.") : output;
            if (!ok)
            {
                var m = YamlLineRegex().Match(valMessage);
                if (m.Success)
                {
                    if (int.TryParse(m.Groups[1].Value, out var ln)) errLine = ln;
                    if (int.TryParse(m.Groups[2].Value, out var col)) errCol = col;
                }
            }
        }

        return new ConfigCheckResult
        {
            CoreType = activeCore,
            SourceName = fullProfile.Name,
            SourceFormat = fullProfile.Format,
            SourceNodes = fullProfile.Nodes.Count,
            SourceRules = fullProfile.ClashRules.Count,
            SourcePreview = rawSource.Length <= maxPreviewChars ? rawSource : rawSource[..maxPreviewChars],
            SourceTruncated = rawSource.Length > maxPreviewChars,
            Installed = bin != null,
            ValidationStatus = valStatus,
            ValidationMessage = valMessage,
            ErrorLine = errLine,
            ErrorColumn = errCol,
            GeneratedNodes = built.GeneratedNodes,
            DroppedNodes = built.DroppedNodes,
            IncompatibleNodes = built.IncompatibleNodes,
            IncompatibleReasons = [.. built.IncompatibleReasons],
            GeneratedRules = built.GeneratedRules,
            TunEnabled = settings.EnableTun,
            DnsMode = settings.EnableDnsOverride ? (settings.EnableTun ? "fake-ip" : "redir-host (override)") : "redir-host",
            Bytes = Encoding.UTF8.GetByteCount(built.Yaml),
            Lines = built.Yaml.Count(c => c == '\n') + 1,
            GeneratedPreview = built.Yaml.Length <= maxPreviewChars ? built.Yaml : built.Yaml[..maxPreviewChars],
            GeneratedTruncated = built.Yaml.Length > maxPreviewChars
        };
    }

    // --- Tool 6: Redacted Diagnostic Bundle ---

    public async Task<string> ExportDiagnosticBundleAsync(string destinationPath, bool systemProxyOn, CancellationToken ct = default)
    {
        var secrets = HarvestSecrets();
        var diag = await RunNetworkDiagnosticsAsync(systemProxyOn, ct).ConfigureAwait(false);
        var ver = await _core.GetCoreVersionAsync(ct).ConfigureAwait(false);
        var settings = _store.GetSettings();
        var activeCore = AppConstants.NormalizeCoreType(settings.CoreType);
        var coreDisplay = AppConstants.CoreDisplayName(activeCore);
        var activeSub = _store.GetSubscriptionMetadata(_store.ActiveSubId);
        FletchInfoResponse? fletchInfo = null;
        if (activeCore == AppConstants.CoreTypeFletch && _core.IsRunning)
        {
            try { fletchInfo = await _api.GetFletchInfoAsync(ct).ConfigureAwait(false); } catch { }
        }

        foreach (var check in diag.Checks)
            check.Detail = RedactText(check.Detail, secrets);

        var redactedLogs = _core.GetRecentLogs()
            .Select(l => new LogEntry
            {
                Sequence = l.Sequence,
                Timestamp = l.Timestamp,
                Level = l.Level,
                Line = RedactText(l.Line, secrets)
            })
            .ToList();

        using var utf8Ms = new MemoryStream();
        await using (var writer = new Utf8JsonWriter(utf8Ms, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteString("kind", "dart-diagnostic-bundle");
            writer.WriteNumber("schemaVersion", 1);
            writer.WriteString("generatedAt", DateTimeOffset.UtcNow.ToString("O"));

            writer.WriteStartObject("application");
            writer.WriteString("version", AppConstants.AppVersion);
            writer.WriteString("runtime", RuntimeInformation.FrameworkDescription);
            writer.WriteString("platform", "win32");
            writer.WriteString("arch", RuntimeInformation.OSArchitecture.ToString());
            writer.WriteString("osRelease", Environment.OSVersion.VersionString);
            writer.WriteNumber("workingSetBytes", Environment.WorkingSet);
            writer.WriteEndObject();

            writer.WriteStartObject("runtime");
            writer.WriteString("core", coreDisplay);
            writer.WriteString("coreType", activeCore);
            writer.WriteString("coreVersion", ver ?? "missing");
            writer.WriteBoolean("running", _core.IsRunning);
            writer.WriteBoolean("systemProxy", systemProxyOn);
            if (fletchInfo != null)
            {
                writer.WriteString("geodataBackend", fletchInfo.GeodataBackend ?? "none");
                writer.WriteNumber("fgdGeositeCategories", fletchInfo.FgdGeositeCategories);
                writer.WriteNumber("fgdGeoipCategories", fletchInfo.FgdGeoipCategories);
            }
            writer.WriteNumber("profileCount", _store.ListSubscriptions().Count);
            if (activeSub != null)
            {
                writer.WriteStartObject("activeProfile");
                writer.WriteString("format", activeSub.Format);
                writer.WriteNumber("nodeCount", activeSub.NodeCount);
                writer.WriteNumber("providerCount", activeSub.ProviderCount);
                writer.WriteEndObject();
            }
            writer.WriteEndObject();

            writer.WriteStartObject("settings");
            writer.WriteString("coreType", activeCore);
            writer.WriteNumber("mixedPort", settings.MixedPort);
            writer.WriteNumber("clashApiPort", settings.ClashApiPort);
            writer.WriteString("logLevel", settings.LogLevel);
            writer.WriteBoolean("enableTun", settings.EnableTun);
            writer.WriteBoolean("systemProxyOnStart", settings.AutoSetSystemProxy);
            writer.WriteBoolean("enableIpv6", settings.EnableIpv6);
            writer.WriteBoolean("enableDnsOverride", settings.EnableDnsOverride);
            writer.WriteString("dnsStrategy", settings.DnsStrategy);
            writer.WriteString("clashMode", settings.ClashMode);
            writer.WriteString("smartMode", settings.SmartMode);
            writer.WriteNumber("smartRegionCount", settings.SmartRegions.Count);
            writer.WriteBoolean("useBuiltinRules", settings.UseBuiltinRules);
            writer.WriteString("theme", settings.Theme);
            writer.WriteString("language", settings.Language);
            writer.WriteEndObject();

            writer.WritePropertyName("network");
            JsonSerializer.Serialize(writer, diag, DartJsonContext.Default.NetworkDiagResult);

            writer.WriteStartArray("logs");
            foreach (var l in redactedLogs)
            {
                writer.WriteStartObject();
                writer.WriteNumber("sequence", l.Sequence);
                writer.WriteString("line", l.Line);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();

            writer.WriteStartObject("privacy");
            writer.WriteBoolean("subscriptionUrlsRemoved", true);
            writer.WriteBoolean("credentialsRemoved", true);
            writer.WriteBoolean("generatedProxyDefinitionsIncluded", false);
            writer.WriteEndObject();

            writer.WriteEndObject();
        }

        FileUtils.WriteBytesAtomic(destinationPath, utf8Ms.ToArray());
        return destinationPath;
    }

    public string RedactForExport(string? text) => RedactText(text, HarvestSecrets());

    internal static void ParseBareDnsHostPort(string spec, out string host, out int port)
    {
        port = 53;
        if (spec.StartsWith('['))
        {
            var close = spec.IndexOf(']');
            if (close > 1)
            {
                host = spec[1..close];
                if (close + 2 < spec.Length && spec[close + 1] == ':' &&
                    int.TryParse(spec[(close + 2)..], NumberStyles.None, CultureInfo.InvariantCulture, out var p) &&
                    p is >= 1 and <= 65535)
                {
                    port = p;
                }
                return;
            }
        }

        var firstColon = spec.IndexOf(':');
        if (firstColon > 0 && spec.LastIndexOf(':') == firstColon)
        {
            if (int.TryParse(spec[(firstColon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var p) &&
                p is >= 1 and <= 65535)
            {
                host = spec[..firstColon];
                port = p;
                return;
            }
        }

        host = spec.Trim('[', ']');
    }

    internal List<string> HarvestSecrets()
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        void AddSecret(string? val, bool priority = false)
        {
            if (string.IsNullOrWhiteSpace(val)) return;
            var trimmed = val.Trim();
            if (trimmed.Length < 4) return;
            if (!priority && set.Count >= 4000) return;
            set.Add(trimmed);
        }

        void AddUrlWithTokens(string? rawUrl)
        {
            if (string.IsNullOrWhiteSpace(rawUrl)) return;
            AddSecret(rawUrl, priority: true);
            if (Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var u))
            {
                if (!string.IsNullOrEmpty(u.UserInfo))
                    AddSecret(u.UserInfo, priority: true);
                if (!string.IsNullOrEmpty(u.Query))
                    AddSecret(u.Query.TrimStart('?'), priority: true);
                // Redact path-embedded subscription tokens (e.g. /api/v1/<token>)
                foreach (var seg in u.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (seg.Length >= 8 && !seg.Equals("download", StringComparison.OrdinalIgnoreCase) &&
                        !seg.Equals("subscribe", StringComparison.OrdinalIgnoreCase))
                    {
                        AddSecret(seg, priority: true);
                    }
                }
            }
        }

        AddSecret(_core.ClashApiSecret, priority: true);
        AddSecret(_store.RootDirectory, priority: true);
        AddSecret(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), priority: true);
        AddSecret(Environment.UserName, priority: true);

        foreach (var crs in _store.ListCustomRuleSets())
            AddUrlWithTokens(crs.Url);

        // Pass 1: Always collect ALL subscription and provider URLs/tokens before per-node credentials
        // so large node lists in an earlier profile can never crowd out later profiles' URL tokens.
        var metas = _store.ListSubscriptions();
        var loadedSubs = new List<HydratedSubscription>(metas.Count);
        foreach (var meta in metas)
        {
            AddUrlWithTokens(meta.Url);
            var full = _store.GetSubscription(meta.Id);
            if (full == null) continue;
            loadedSubs.Add(full);
            foreach (var rp in full.ClashRuleProviders.Values)
                AddUrlWithTokens(rp.Url);
            foreach (var pp in full.ClashProxyProviders.Values)
            {
                if (pp.TryGetValue("url", out var urlEl) && urlEl.ValueKind == JsonValueKind.String)
                    AddUrlWithTokens(urlEl.GetString());
            }
        }

        // Pass 2: Collect per-node credentials up to the safety cap
        foreach (var full in loadedSubs)
        {
            foreach (var n in full.Nodes)
            {
                if (set.Count >= 4000) break;
                AddSecret(n.Password);
                AddSecret(n.Uuid);
                AddSecret(n.AuthStr);
                AddSecret(n.Username);
                AddSecret(n.ObfsPassword);
                AddSecret(n.Server);
            }
        }

        return set.OrderByDescending(s => s.Length).ToList();
    }

    public static string RedactText(string? text, IReadOnlyList<string> secrets)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var s = text;
        foreach (var sec in secrets)
            s = s.Replace(sec, "<redacted>", StringComparison.OrdinalIgnoreCase);

        s = UuidRegex().Replace(s, "<uuid>");
        s = InlineSecretKeyRegex().Replace(s, "$1$2<redacted>");
        s = UrlRedactRegex().Replace(s, m =>
        {
            var raw = m.Value;
            var schemeEnd = raw.IndexOf("://", StringComparison.Ordinal);
            var scheme = raw[..schemeEnd].ToLowerInvariant();
            if (scheme is "ss" or "trojan" or "vmess" or "vless" or "hysteria" or "hysteria2" or "hy2" or "tuic" or "anytls")
                return $"{scheme}://<redacted>";
            if (Uri.TryCreate(raw, UriKind.Absolute, out var u))
            {
                var q = string.IsNullOrEmpty(u.Query) ? "" : "?<redacted>";
                return $"{u.Scheme}://{u.Host}{u.AbsolutePath}{q}";
            }
            return "<redacted-url>";
        });
        return s;
    }
}
