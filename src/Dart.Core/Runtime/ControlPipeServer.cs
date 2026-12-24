using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Smart;
using Jc = Dart.Core.Serialization.DartJsonContext;
using Sid = System.Security.Principal.SecurityIdentifier;
using Wks = System.Security.Principal.WellKnownSidType;
using static Dart.Core.Models.AppConstants;
using static Dart.Core.Models.ControlConstants;
using static Dart.Core.Models.Rt;

namespace Dart.Core.Runtime;

internal sealed class ControlPipeHost {
    public required Func<string> GetControlMode { get; init; }
    public required Func<CancellationToken, Task<CoreRuntimeStatus>> GetRuntimeStatusAsync { get; init; }
    public required Func<AppSettings> GetSettings { get; init; }
    public required Func<string?> GetActiveProfileName { get; init; }
    public required Func<CancellationToken, Task<List<ProxyNode>>> GetDisplayNodesAsync { get; init; }
    public required Func<string?, int?> GetEffectiveNodeDelay { get; init; }
    public required Func<Dictionary<string, SmartNodeQuality>?> PeekNodeQualities { get; init; }
    public required Func<ManagedNodeOverride?> GetNodeOverride { get; init; }
    public required Func<CancellationToken, Task<List<PolicyGroupViewItem>>> GetPolicyGroupsAsync { get; init; }
    public required Func<List<PolicyGroupViewItem>> GetCachedPolicyGroups { get; init; }
    public required Func<string, string?, string?, bool, CancellationToken, Task<RouteInspectResult>> ExplainRouteAsync { get; init; }
    public required Func<bool, CancellationToken, Task<NetworkDiagResult>> RunNetworkDiagnosticsAsync { get; init; }
    public required Func<string, CancellationToken, Task<DnsCompareResult>> CompareDnsAsync { get; init; }
    public required Func<int, CancellationToken, Task<SmartInspectResponse?>> GetSmartInspectAsync { get; init; }
    public required Func<CancellationToken, Task<ConnectionSnapshotView>> GetConnectionsSnapshotAsync { get; init; }
    public required Func<CancellationToken, Task<DnsRecordsSnapshot>> GetDnsRecordsAsync { get; init; }
    public required Func<List<LogEntry>> GetRecentLogs { get; init; }
    public required Func<List<LocalRuleRecord>> GetLocalRules { get; init; }
    public required Func<CancellationToken, Task<int>> GetActiveRuleCountAsync { get; init; }
    public required Func<(long Up, long Down)> GetSessionTrafficTotals { get; init; }
    public required Func<string, CancellationToken, Task> SelectNodeAsync { get; init; }
    public required Func<string, string, CancellationToken, Task> SelectGroupOutboundAsync { get; init; }
    public required Func<string, CancellationToken, Task> SetNodeOverrideAsync { get; init; }
    public required Func<CancellationToken, Task> ClearNodeOverrideAsync { get; init; }
    public required Func<string, CancellationToken, Task> SetClashModeAsync { get; init; }
    public required Func<bool, CancellationToken, Task> SetSystemProxyAsync { get; init; }
    public required Func<bool> CanToggleTunWithoutElevation { get; init; }
    public required Func<bool, CancellationToken, Task<bool>> SetTunModeAsync { get; init; }
    public required Func<string, string, string, CancellationToken, Task<string>> AddQuickLocalRuleAsync { get; init; }
    public required Func<LocalRuleRecord, CancellationToken, Task<LocalRuleRecord>> SaveLocalRuleAsync { get; init; }
    public required Func<string, CancellationToken, Task<bool>> RemoveLocalRuleAsync { get; init; }
    public required Func<string, int, CancellationToken, Task<int?>> TestSingleNodeDelayAsync { get; init; }
    public required Func<CancellationToken, Task<bool>> FlushDnsCacheAsync { get; init; }
    public required Func<CancellationToken, Task<bool>> FlushFakeIpCacheAsync { get; init; }
    public required Func<CancellationToken, Task> CloseAllConnectionsAsync { get; init; }
    public required Func<IReadOnlyList<string>, CancellationToken, Task<int>> CloseConnectionsManyAsync { get; init; }
    public required Func<string?, CancellationToken, Task<ProfileUpdateSummary>> RefreshSubscriptionAsync { get; init; }
    public required Func<string, string> RedactText { get; init; }
    public required Action<string> LogAudit { get; init; }
    public required Action<bool> TrimIfDeepSleep { get; init; }
}

internal sealed class ControlPipeServer(ControlPipeHost host, string? customDataDir = null) {
    private static readonly HashSet<string> AllowedRuleTypes = new(ScIc) {
        "DOMAIN", "DOMAIN-SUFFIX", "DOMAIN-KEYWORD", "IP-CIDR", "IP-CIDR6", "PROCESS-NAME", "DST-PORT"
    };
    private static readonly HashSet<string> ReadOnlyMethods = new(ScIc) {
        "ping", "get_status", "list_nodes", "list_groups", "route_explain", "diagnose_network",
        "dns_check", "get_smart_telemetry", "query_traffic_context", "list_connections",
        "list_dns_records", "list_logs", "list_rules"
    };

    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _sessionCap = new(4, 4);
    private readonly ConcurrentDictionary<long, NamedPipeServerStream> _activePipes = new();
    private readonly string? _ownerSid = Try(static () => WindowsIdentity.GetCurrent().User?.Value);
    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;
    private long _pipeSeq;
    private volatile string _mode = ModeOff;
    private volatile bool _shuttingDown;

    public string PipeName => BuildPipeName(_ownerSid ?? "", customDataDir);
    public string CurrentMode => _mode;

    internal static PipeSecurity BuildControlPipeSecurity(string? ownerSidStr) {
        const PipeAccessRights rw = PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize;
        const PipeAccessRights fc = PipeAccessRights.FullControl;
        var sec = new PipeSecurity();
        Sid? owner = null;
        void Add(IdentityReference s, PipeAccessRights r) => sec.AddAccessRule(new(s, r, AccessControlType.Allow));
        if (HasText(ownerSidStr)) Try(() => Add(owner = new(ownerSidStr.Trim()), rw));
        if (WindowsIdentity.GetCurrent().User is { } cur && (owner == null || !cur.Equals(owner))) Add(cur, fc);
        Add(new Sid(Wks.LocalSystemSid, null), fc);
        Add(new Sid(Wks.BuiltinAdministratorsSid, null), fc);
        return sec;
    }

    public void Reconfigure(string? rawMode) {
        var next = NormalizeMode(rawMode);
        if (_shuttingDown) next = ModeOff;
        _mode = next;
        CancellationTokenSource? toStop = null;
        lock (_gate) {
            if (next == ModeOff) {
                toStop = _loopCts;
                (_loopCts, _loopTask) = (null, null);
            } else if (_loopCts == null && HasText(_ownerSid)) {
                var cts = new CancellationTokenSource();
                _loopCts = cts;
                using (ExecutionContext.SuppressFlow())
                    _loopTask = Task.Run(() => AcceptLoopAsync(cts));
            }
        }
        if (toStop != null) {
            Try(toStop.Cancel);
            CloseActivePipes();
        }
    }

    public void EmergencyStop() {
        _shuttingDown = true;
        _mode = ModeOff;
        CancellationTokenSource? old;
        lock (_gate) (old, _loopCts, _loopTask) = (_loopCts, null, null);
        if (old != null) Try(old.Cancel);
        CloseActivePipes();
    }

    public async Task StopAsync(bool forShutdown = false) {
        if (forShutdown) _shuttingDown = true;
        _mode = ModeOff;
        CancellationTokenSource? old;
        Task? loop;
        lock (_gate) (old, loop, _loopCts, _loopTask) = (_loopCts, _loopTask, null, null);
        if (old != null) Try(old.Cancel);
        CloseActivePipes();
        if (loop != null) await CA(TryAsync(async () => await CA(loop.WaitAsync(TimeSpan.FromSeconds(2)))));
    }

    private void CloseActivePipes() {
        foreach (var kv in _activePipes)
            if (_activePipes.TryRemove(kv.Key, out var p)) Try(p.Dispose);
    }

    private static async Task<bool> WaitBackoffAsync(int delayMs, CancellationToken ct) {
        if (ct.IsCancellationRequested) return false;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(Math.Max(1, delayMs)));
        using var reg = ct.Register(static s => Try(((PeriodicTimer)s!).Dispose), timer);
        return await CA(timer.WaitForNextTickAsync()) && !ct.IsCancellationRequested;
    }

    private async Task AcceptLoopAsync(CancellationTokenSource loopCts) {
        var ct = loopCts.Token;
        var pipeName = PipeName;
        var bindFailures = 0;
        try {
            while (!ct.IsCancellationRequested && !_shuttingDown) {
                NamedPipeServerStream? server = null;
                try {
                    await CA(_sessionCap.WaitAsync(ct));
                } catch (OperationCanceledException) { break; }
                try {
                    server = NamedPipeServerStreamAcl.Create(
                        pipeName, PipeDirection.InOut, 8, PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous, 8192, 65536, BuildControlPipeSecurity(_ownerSid));
                    await CA(server.WaitForConnectionAsync(ct));
                    bindFailures = 0;
                    var id = Interlocked.Increment(ref _pipeSeq);
                    _activePipes[id] = server;
                    var owned = server;
                    server = null;
                    _ = Task.Run(async () => {
                        try {
                            await CA(ServeStreamAsync(owned, () => VerifyPipeClientSid(owned), ct));
                        } finally {
                            _activePipes.TryRemove(id, out _);
                            Try(() => { if (owned.IsConnected) owned.Disconnect(); });
                            Try(owned.Dispose);
                            _sessionCap.Release();
                        }
                    });
                } catch (OperationCanceledException) {
                    Try(() => server?.Dispose());
                    _sessionCap.Release();
                    break;
                } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                    Try(() => server?.Dispose());
                    _sessionCap.Release();
                    if (++bindFailures >= 10) break;
                    if (!await CA(WaitBackoffAsync(Math.Min(2000, 200 * bindFailures), ct))) break;
                } catch {
                    Try(() => server?.Dispose());
                    _sessionCap.Release();
                    if (!await CA(WaitBackoffAsync(500, ct))) break;
                }
            }
        } finally {
            Try(loopCts.Dispose);
        }
    }

    private bool VerifyPipeClientSid(NamedPipeServerStream pipe) {
        if (Blank(_ownerSid)) return false;
        var ok = false;
        Try(() => pipe.RunAsClient(() => {
            using var id = WindowsIdentity.GetCurrent();
            ok = EqIc(id.User?.Value, _ownerSid)
                || new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }));
        return ok;
    }

    internal async Task ServeStreamAsync(Stream stream, Func<bool>? verifyCaller, CancellationToken ct) {
        var verified = verifyCaller == null;
        try {
            while (!ct.IsCancellationRequested && !_shuttingDown) {
                var (eof, tooLarge, lineBytes) = await CA(ReadLineBoundedAsync(stream, MaxPipeFrameBytes, ct));
                if (eof) break;
                if (tooLarge) {
                    await CA(WriteResponseAsync(stream, Fail("", "frame_too_large", "Request exceeds 64 KB limit."), ct));
                    break;
                }
                if (lineBytes.Length == 0) continue;
                if (!verified) {
                    verified = verifyCaller!();
                    if (!verified) {
                        await CA(WriteResponseAsync(stream, Fail("", "unauthorized", "Caller SID is not authorized."), ct));
                        break;
                    }
                }
                ControlRpcRequest? req;
                try { req = JsonSerializer.Deserialize(lineBytes, Jc.Default.ControlRpcRequest); }
                catch (Exception ex) {
                    await CA(WriteResponseAsync(stream, Fail("", "invalid_json", $"Malformed JSON request: {ex.Message}"), ct));
                    continue;
                }
                if (req == null || Blank(req.Method)) {
                    await CA(WriteResponseAsync(stream, Fail(req?.Id ?? "", "invalid_request", "Missing RPC method."), ct));
                    continue;
                }
                using var reqCts = TimeoutCts(30_000, ct);
                var resp = await CA(DispatchRequestAsync(req, reqCts.Token));
                if (_shuttingDown) resp.ShuttingDown = true;
                await CA(WriteResponseAsync(stream, resp, ct));
                if (resp.ShuttingDown) break;
            }
        } catch (OperationCanceledException) { }
        catch (IOException) { }
        finally { host.TrimIfDeepSleep(true); }
    }

    private static async Task<(bool Eof, bool TooLarge, byte[] Line)> ReadLineBoundedAsync(
        Stream stream, int maxBytes, CancellationToken ct) {
        using var ms = new MemoryStream(256);
        var buf = new byte[1];
        while (true) {
            var n = await CA(stream.ReadAsync(buf.AsMemory(0, 1), ct));
            if (n == 0) return ms.Length == 0 ? (true, false, []) : (false, false, TrimCr(ms.ToArray()));
            if (buf[0] == (byte)'\n') return (false, false, TrimCr(ms.ToArray()));
            if (ms.Length >= maxBytes) return (false, true, []);
            ms.WriteByte(buf[0]);
        }
    }

    private static byte[] TrimCr(byte[] b) => b.Length > 0 && b[^1] == (byte)'\r' ? b[..^1] : b;

    private static async Task WriteResponseAsync(Stream stream, ControlRpcResponse resp, CancellationToken ct) {
        var json = JsonSerializer.SerializeToUtf8Bytes(resp, Jc.Compact.ControlRpcResponse);
        var framed = new byte[json.Length + 1];
        json.CopyTo(framed, 0);
        framed[^1] = (byte)'\n';
        await CA(stream.WriteAsync(framed, ct));
        await CA(stream.FlushAsync(ct));
    }

    private static ControlRpcResponse Ok(string id, ControlRpcResultData data) =>
        new() { Id = id, Ok = true, Data = data };
    private static ControlRpcResponse Fail(string id, string code, string message, ControlRpcResultData? data = null) =>
        new() { Id = id, Ok = false, ErrorCode = code, Error = message, Data = data };

    internal async Task<ControlRpcResponse> DispatchRequestAsync(ControlRpcRequest req, CancellationToken ct) {
        var id = req.Id ?? "";
        var method = (req.Method ?? "").Trim().ToLowerInvariant();
        if (_shuttingDown) return new() { Id = id, Ok = false, ShuttingDown = true, ErrorCode = "shutting_down", Error = "Dart is shutting down." };
        var mode = NormalizeMode(host.GetControlMode());
        if (mode == ModeOff) return Fail(id, "control_disabled", "CLI/MCP control interface is disabled in Dart.");
        var isReadOnly = ReadOnlyMethods.Contains(method);
        if (!isReadOnly && mode != ModeReadWrite) {
            return Fail(id, "permission_denied",
                "Write control is disabled. Enable 'Read & Routing Control' in Dart -> Tools -> CLI & MCP.");
        }
        var p = req.Params ?? new ControlRpcParams();
        try {
            return method switch {
                "ping" => Ok(id, new() { Message = "pong" }),
                "get_status" => await CA(HandleGetStatusAsync(id, ct)),
                "list_nodes" => await CA(HandleListNodesAsync(id, p, ct)),
                "list_groups" => await CA(HandleListGroupsAsync(id, ct)),
                "route_explain" => await CA(HandleRouteExplainAsync(id, p, ct)),
                "diagnose_network" => await CA(HandleDiagnoseAsync(id, ct)),
                "dns_check" => await CA(HandleDnsCheckAsync(id, p, ct)),
                "get_smart_telemetry" => await CA(HandleSmartTelemetryAsync(id, p, ct)),
                "query_traffic_context" => await CA(HandleTrafficContextAsync(id, p, true, true, true, ct)),
                "list_connections" => await CA(HandleTrafficContextAsync(id, p, true, false, false, ct)),
                "list_dns_records" => await CA(HandleTrafficContextAsync(id, p, false, true, false, ct)),
                "list_logs" => await CA(HandleTrafficContextAsync(id, p, false, false, true, ct)),
                "list_rules" => await CA(HandleListRulesAsync(id, p, ct)),
                "select_node" => await CA(HandleSelectNodeAsync(id, p, ct)),
                "switch_mode" => await CA(HandleSwitchModeAsync(id, p, ct)),
                "set_system_proxy" => await CA(HandleSetSystemProxyAsync(id, p, ct)),
                "toggle_tun" => await CA(HandleToggleTunAsync(id, p, ct)),
                "manage_rule" => await CA(HandleManageRuleAsync(id, p, ct)),
                "test_nodes" => await CA(HandleTestNodesAsync(id, p, ct)),
                "flush_runtime" => await CA(HandleFlushRuntimeAsync(id, p, ct)),
                "refresh_subscription" => await CA(HandleRefreshSubscriptionAsync(id, p, ct)),
                _ => Fail(id, "unknown_method", $"Unknown control method '{req.Method}'.")
            };
        } catch (ArgumentException ex) {
            return Fail(id, "invalid_params", host.RedactText(ex.Message));
        } catch (InvalidOperationException ex) {
            return Fail(id, "invalid_state", host.RedactText(ex.Message));
        } catch (KeyNotFoundException ex) {
            return Fail(id, "not_found", host.RedactText(ex.Message));
        } catch (OperationCanceledException) {
            return Fail(id, "cancelled", "Operation timed out or was cancelled.");
        } catch (Exception ex) {
            return Fail(id, "internal_error", host.RedactText(ex.Message));
        }
    }

    private async Task<ControlRpcResponse> HandleGetStatusAsync(string id, CancellationToken ct) {
        var st = await CA(host.GetRuntimeStatusAsync(ct));
        var s = host.GetSettings();
        var nodes = await CA(host.GetDisplayNodesAsync(ct));
        var qualities = host.PeekNodeQualities();
        var reachable = 0;
        if (st.Running) {
            foreach (var n in nodes) {
                var d = host.GetEffectiveNodeDelay(n.Name);
                if (d is > 0 || (qualities?.TryGetValue(n.Name, out var q) == true && q.Alive && q.Samples > 0)) reachable++;
            }
        }
        var (up, down) = host.GetSessionTrafficTotals();
        var activeConns = 0;
        if (st.Running) {
            var snap = await CA(TryAsync(() => host.GetConnectionsSnapshotAsync(ct)));
            activeConns = snap?.TotalConnections ?? 0;
        }
        return Ok(id, new() {
            Status = new() {
                AppVersion = AppVersion, CoreVersion = st.CoreVersion, Running = st.Running, RuntimeState = st.RuntimeState,
                ClashMode = st.ClashMode, SystemProxyOn = st.SystemProxyOn, TunOn = st.TunOn,
                TunReadyWithoutUac = host.CanToggleTunWithoutElevation(), ActiveProfileId = st.ActiveProfileId,
                ActiveProfileName = host.GetActiveProfileName(), Selected = st.Selected ?? "", ResolvedNode = st.ResolvedNode,
                AutoNow = st.AutoNow, SmartNow = st.SmartNow, SmartMode = s.SmartMode, MixedPort = s.MixedPort,
                ControlMode = NormalizeMode(s.ControlMode), ReachableNodes = reachable, TotalNodes = nodes.Count,
                ActiveConnections = activeConns, SessionUploadBytes = up, SessionDownloadBytes = down,
                ConsistencyState = st.ConsistencyState
            }
        });
    }

    private async Task<ControlRpcResponse> HandleListNodesAsync(string id, ControlRpcParams p, CancellationToken ct) {
        var st = await CA(host.GetRuntimeStatusAsync(ct));
        var nodes = await CA(host.GetDisplayNodesAsync(ct));
        var qualities = host.PeekNodeQualities();
        var pin = host.GetNodeOverride();
        var q = p.Query?.Trim();
        var reg = p.Region?.Trim();
        var limit = Math.Clamp(p.Limit ?? 100, 1, 500);
        List<ControlNodeItemDto> items = [];
        foreach (var n in nodes) {
            var rCode = NodeRegionDetector.DetectRegion(n);
            if (HasText(reg) && !EqIc(rCode, reg)
                && !NodeRegionDetector.GetRegionLabel(rCode, "en").Contains(reg, IC)
                && !NodeRegionDetector.GetRegionLabel(rCode, "zh").Contains(reg, IC))
                continue;
            if (HasText(q) && !n.Name.Contains(q, IC) && !n.Type.Contains(q, IC)) continue;
            SmartNodeQuality? sq = null;
            qualities?.TryGetValue(n.Name, out sq);
            items.Add(new() {
                Name = n.Name, Protocol = n.Type, Region = rCode, DelayMs = host.GetEffectiveNodeDelay(n.Name),
                SmartScore = sq?.Score, QualityLevel = sq?.Level,
                EwmaRttMs = sq?.Ewma is > 0 ? Math.Round(sq.Ewma.Value, 1) : null,
                Alive = sq?.Alive ?? true, IsCustom = HasText(n.CustomNodeId)
            });
            if (items.Count >= limit) break;
        }
        return Ok(id, new() {
            NodeList = new() {
                Selected = st.Selected ?? "", SmartNow = st.SmartNow, AutoNow = st.AutoNow,
                PinnedNode = pin?.Name, PinnedGroup = pin?.Group, TotalCount = nodes.Count, Nodes = items
            }
        });
    }

    private async Task<ControlRpcResponse> HandleListGroupsAsync(string id, CancellationToken ct) {
        var groups = await CA(host.GetPolicyGroupsAsync(ct));
        return Ok(id, new() {
            Groups = [.. groups.Select(static g => new ControlPolicyGroupDto {
                Name = g.Name, Type = g.Type, OverrideMode = g.OverrideMode, Selectable = g.Selectable,
                CurrentOutbound = g.CurrentOutbound, Choices = [.. g.Choices]
            })]
        });
    }

    private async Task<ControlRpcResponse> HandleRouteExplainAsync(string id, ControlRpcParams p, CancellationToken ct) {
        if (Blank(p.Target)) throw new ArgumentException("Target domain or IP is required.");
        var net = Blank(p.Network) ? "tcp" : p.Network.Trim().ToLowerInvariant();
        if (net is not ("tcp" or "udp")) throw new ArgumentException("Network must be 'tcp' or 'udp'.");
        var rawTarget = p.Port is >= 1 and <= 65535 && !p.Target.Contains(':')
            ? $"{p.Target.Trim()}:{p.Port.Value}" : p.Target.Trim();
        var r = await CA(host.ExplainRouteAsync(rawTarget, net, p.ProcessName, p.ResolveDns ?? true, ct));
        var ruleText = HasText(r.MatchedPayload) ? $"{r.MatchedType},{r.MatchedPayload},{r.Chain.FirstOrDefault() ?? r.FinalOutbound}"
            : $"{r.MatchedType},{r.Chain.FirstOrDefault() ?? r.FinalOutbound}";
        return Ok(id, new() {
            Route = new() {
                Input = r.Input, Host = r.Host, Port = r.Port, Network = net, ProcessName = p.ProcessName?.Trim(),
                ResolvedIps = [.. r.Addresses], FakeIpFiltered = r.FakeIpFiltered,
                DnsError = r.DnsError != null ? host.RedactText(r.DnsError) : null,
                Source = r.Source, MatchedType = r.MatchedType, MatchedPayload = r.MatchedPayload,
                MatchedRuleText = ruleText, Chain = [.. r.Chain], FinalOutbound = r.FinalOutbound,
                DnsResolver = r.DnsResolver, DnsDetour = r.DnsDetour, DnsSkipped = r.DnsSkipped,
                Confidence = r.Confidence, SmartMode = r.SmartMode, SmartBucket = r.SmartBucket,
                SmartReason = r.SmartReason, SmartScore = r.SmartScore, SmartQualityLevel = r.SmartQualityLevel,
                SmartEwmaRttMs = r.SmartEwmaRttMs, SmartJitterMs = r.SmartJitterMs
            }
        });
    }

    private async Task<ControlRpcResponse> HandleDiagnoseAsync(string id, CancellationToken ct) {
        var st = await CA(host.GetRuntimeStatusAsync(ct));
        var d = await CA(host.RunNetworkDiagnosticsAsync(st.SystemProxyOn, ct));
        return Ok(id, new() {
            Diagnostics = new() {
                GeneratedAt = d.GeneratedAt, PassCount = d.PassCount, WarnCount = d.WarnCount, FailCount = d.FailCount,
                Checks = [.. d.Checks.Select(c => new ControlDiagCheckDto {
                    Id = c.Id, Status = c.Status, Detail = host.RedactText(c.Detail), DurationMs = c.DurationMs
                })]
            }
        });
    }

    private async Task<ControlRpcResponse> HandleDnsCheckAsync(string id, ControlRpcParams p, CancellationToken ct) {
        if (Blank(p.Target)) throw new ArgumentException("Target domain is required.");
        var r = await CA(host.CompareDnsAsync(p.Target.Trim(), ct));
        return Ok(id, new() {
            DnsCompare = new() {
                Host = r.Host, AssessmentStatus = r.AssessmentStatus, AssessmentResult = r.AssessmentResult,
                Probes = [.. r.Results.Select(x => new ControlDnsProbeDto {
                    Id = x.Id, Address = x.Address, Via = x.Via, Status = x.Status, Answers = [.. x.Answers],
                    DurationMs = x.DurationMs, Error = x.Error != null ? host.RedactText(x.Error) : null
                })]
            }
        });
    }

    private async Task<ControlRpcResponse> HandleSmartTelemetryAsync(string id, ControlRpcParams p, CancellationToken ct) {
        var limit = Math.Clamp(p.Limit ?? 24, 1, 64);
        var snap = await CA(host.GetSmartInspectAsync(limit, ct));
        var s = host.GetSettings();
        if (snap == null) {
            return Ok(id, new() {
                Smart = new() { Mode = s.SmartMode, Summary = "Smart telemetry unavailable (core stopped or not yet sampled)." }
            });
        }
        return Ok(id, new() {
            Smart = new() {
                Mode = snap.Mode, Preferred = snap.Preferred,
                Summary = SmartSelectionEngine.FormatDashboardSmartSummary(snap, isEn: true),
                Buckets = [.. snap.Buckets.Take(limit).Select(static b => new ControlSmartBucketDto {
                    Network = b.Network, Bucket = b.Bucket, Selected = b.Selected, TtlRemainingMs = b.TtlRemainingMs
                })],
                Decisions = [.. snap.Decisions.Take(limit).Select(static d => new ControlSmartDecisionDto {
                    Sequence = d.Sequence, Bucket = d.Bucket, Selected = d.Selected, Previous = d.Previous,
                    Reason = SmartSelectionEngine.FormatDecisionReason(d.Reason, isEn: true), RttMs = d.RttMs
                })]
            }
        });
    }

    private async Task<ControlRpcResponse> HandleTrafficContextAsync(
        string id, ControlRpcParams p, bool incConns, bool incDns, bool incLogs, CancellationToken ct) {
        var limit = Math.Clamp(p.Limit ?? 30, 1, 100);
        var q = p.Query?.Trim() ?? "";
        var ctx = new ControlTrafficContextDto();
        if (incConns) {
            var snap = await CA(TryAsync(() => host.GetConnectionsSnapshotAsync(ct)));
            if (snap != null) {
                (ctx.ActiveConnections, ctx.UploadTotal, ctx.DownloadTotal, ctx.UploadRate, ctx.DownloadRate) =
                    (snap.TotalConnections, snap.Up, snap.Down, snap.TotalUpRate, snap.TotalDownRate);
                foreach (var c in snap.Rows) {
                    var hostOrIp = HasText(c.Metadata.Host) ? c.Metadata.Host : c.Metadata.DestinationIp;
                    var proc = c.Metadata.Process ?? "";
                    if (HasText(q) && !hostOrIp.Contains(q, IC) && !proc.Contains(q, IC)
                        && !c.Rule.Contains(q, IC) && !c.RulePayload.Contains(q, IC)
                        && !c.Chains.Any(ch => ch.Contains(q, IC))) continue;
                    ctx.Connections.Add(new() {
                        Id = c.Id, Network = c.Metadata.Network, Host = c.Metadata.Host,
                        DestinationIp = c.Metadata.DestinationIp, DestinationPort = c.Metadata.DestinationPort,
                        ProcessName = proc, Rule = HasText(c.RulePayload) ? $"{c.Rule}:{c.RulePayload}" : c.Rule,
                        Outbound = c.Chains.FirstOrDefault() ?? "", Chain = [.. c.Chains],
                        UploadBytes = c.Upload, DownloadBytes = c.Download
                    });
                    if (ctx.Connections.Count >= limit) break;
                }
            }
        }
        if (incDns) {
            var dns = await CA(TryAsync(() => host.GetDnsRecordsAsync(ct)));
            if (dns?.Records is { Count: > 0 } recs) {
                for (var i = recs.Count - 1; i >= 0 && ctx.DnsRecords.Count < limit; i--) {
                    var r = recs[i];
                    if (HasText(q) && !DnsRecordItem.MatchesFilter(r, q, "", "")) continue;
                    ctx.DnsRecords.Add(new() {
                        Time = r.Time, Domain = r.Domain, Qtype = r.Qtype, Source = r.Source,
                        Answers = [.. r.Answers], Upstream = r.Upstream, LatencyMs = r.LatencyMs, Cached = r.Cached
                    });
                }
            }
        }
        if (incLogs) {
            var logs = host.GetRecentLogs();
            for (var i = logs.Count - 1; i >= 0 && ctx.Logs.Count < limit; i--) {
                var l = logs[i];
                var redacted = host.RedactText(l.Line);
                if (HasText(q) && !redacted.Contains(q, IC) && !l.Level.Contains(q, IC)) continue;
                ctx.Logs.Add(new() {
                    Time = l.Timestamp.ToLocalTime().ToString("HH:mm:ss"),
                    Level = l.Level, Source = "core", Message = redacted
                });
            }
        }
        return Ok(id, new() { TrafficContext = ctx });
    }

    private static string FormatLocalRuleValue(LocalRuleRecord r) =>
        EqIc(r.Mode, "raw") ? string.Join("; ", r.Rules.Take(3)) : string.Join(", ", r.Values.Take(5));

    private static string FormatLocalRuleType(LocalRuleRecord r) =>
        EqIc(r.Mode, "raw") ? "RAW" : (LocalRulesEngine.StructuredMatchTypes.GetValueOrDefault(r.MatchType) ?? r.MatchType);

    private async Task<ControlRpcResponse> HandleListRulesAsync(string id, ControlRpcParams p, CancellationToken ct) {
        var q = p.Query?.Trim() ?? "";
        var limit = Math.Clamp(p.Limit ?? 100, 1, 500);
        var activeCount = await CA(host.GetActiveRuleCountAsync(ct));
        List<ControlLocalRuleDto> list = [];
        foreach (var r in host.GetLocalRules()) {
            var (rType, rVal) = (FormatLocalRuleType(r), FormatLocalRuleValue(r));
            if (HasText(q) && !rVal.Contains(q, IC) && !rType.Contains(q, IC) && !r.Target.Contains(q, IC) && !r.Name.Contains(q, IC))
                continue;
            list.Add(new() { Id = r.Id, Type = rType, Value = rVal, Target = r.Target, Enabled = r.Enabled });
            if (list.Count >= limit) break;
        }
        return Ok(id, new() { Rules = new() { ActiveRuleCount = activeCount, LocalRules = list } });
    }

    private async Task<ControlRpcResponse> HandleSelectNodeAsync(string id, ControlRpcParams p, CancellationToken ct) {
        var dry = p.DryRun == true;
        var st = await CA(host.GetRuntimeStatusAsync(ct));
        if (p.Pin == false && Blank(p.Node)) {
            var curPin = host.GetNodeOverride();
            var before = curPin != null ? $"{curPin.Group} -> {curPin.Name}" : "none";
            if (!dry) {
                await CA(host.ClearNodeOverrideAsync(ct));
                host.LogAudit("[Control] Cleared force node pin.");
            }
            return Ok(id, new() {
                Mutation = new() {
                    Applied = !dry, DryRun = dry, Operation = "unpin_node",
                    Summary = dry ? $"Would clear node pin ({before})." : "Cleared node pin.",
                    Before = before, After = "none"
                }
            });
        }
        var target = p.Node?.Trim();
        if (Blank(target)) throw new ArgumentException("Target node or group name is required.");
        var canonical = target.ToLowerInvariant() switch {
            "auto" => AutoGroup, "smart" => SmartGroup, "fallback" => FallbackGroup, "direct" => "DIRECT", "reject" => "REJECT",
            _ => target
        };
        if (HasText(p.Group) && !Eq(p.Group.Trim(), ProxyGroup)) {
            var grpName = p.Group.Trim();
            var groups = await CA(host.GetPolicyGroupsAsync(ct));
            var grp = groups.FirstOrDefault(g => Eq(g.Name, grpName))
                ?? throw new KeyNotFoundException($"Policy group '{grpName}' not found.");
            if (!grp.Selectable) throw new InvalidOperationException($"Policy group '{grpName}' is not selectable.");
            if (!grp.Choices.Contains(canonical, ScOrd))
                throw new KeyNotFoundException($"Outbound '{canonical}' is not a valid member of group '{grpName}'.");
            if (!dry) {
                await CA(host.SelectGroupOutboundAsync(grpName, canonical, ct));
                host.LogAudit($"[Control] Group '{grpName}' -> '{canonical}'.");
            }
            return Ok(id, new() {
                Mutation = new() {
                    Applied = !dry, DryRun = dry, Operation = "select_group_outbound",
                    Summary = dry ? $"Would set group '{grpName}' to '{canonical}'." : $"Set group '{grpName}' to '{canonical}'.",
                    Before = grp.CurrentOutbound, After = canonical
                }
            });
        }
        var nodes = await CA(host.GetDisplayNodesAsync(ct));
        var isBuiltIn = canonical is AutoGroup or SmartGroup or FallbackGroup or "DIRECT" or "REJECT";
        if (!isBuiltIn && !nodes.Any(n => Eq(n.Name, canonical)))
            throw new KeyNotFoundException($"Node '{canonical}' not found in the active profile.");
        if (p.Pin == true) {
            if (isBuiltIn) throw new ArgumentException("Pinning requires a concrete proxy node name, not a strategy group.");
            if (!dry) {
                await CA(host.SetNodeOverrideAsync(canonical, ct));
                host.LogAudit($"[Control] Pinned Smart/Auto node to '{canonical}'.");
            }
            return Ok(id, new() {
                Mutation = new() {
                    Applied = !dry, DryRun = dry, Operation = "pin_node",
                    Summary = dry ? $"Would pin active strategy group to '{canonical}'." : $"Pinned active strategy group to '{canonical}'.",
                    Before = host.GetNodeOverride()?.Name ?? st.ResolvedNode, After = canonical
                }
            });
        }
        if (!dry) {
            await CA(host.SelectNodeAsync(canonical, ct));
            host.LogAudit($"[Control] Selected outbound '{canonical}'.");
        }
        return Ok(id, new() {
            Mutation = new() {
                Applied = !dry, DryRun = dry, Operation = "select_node",
                Summary = dry ? $"Would select '{canonical}' on {ProxyGroup}." : $"Selected '{canonical}' on {ProxyGroup}.",
                Before = st.Selected, After = canonical
            }
        });
    }

    private async Task<ControlRpcResponse> HandleSwitchModeAsync(string id, ControlRpcParams p, CancellationToken ct) {
        var next = (p.Mode ?? "").Trim().ToLowerInvariant();
        if (next is not ("rule" or "global" or "direct" or "block"))
            throw new ArgumentException("Mode must be one of: rule, global, direct, block.");
        var prev = host.GetSettings().ClashMode;
        var dry = p.DryRun == true;
        if (!dry) {
            await CA(host.SetClashModeAsync(next, ct));
            host.LogAudit($"[Control] Mode switched: {prev} -> {next}.");
        }
        return Ok(id, new() {
            Mutation = new() {
                Applied = !dry, DryRun = dry, Operation = "switch_mode",
                Summary = dry ? $"Would switch mode from '{prev}' to '{next}'." : $"Switched mode from '{prev}' to '{next}'.",
                Before = prev, After = next
            }
        });
    }

    private async Task<ControlRpcResponse> HandleSetSystemProxyAsync(string id, ControlRpcParams p, CancellationToken ct) {
        if (!p.Enable.HasValue) throw new ArgumentException("Parameter 'enable' (true/false) is required.");
        var st = await CA(host.GetRuntimeStatusAsync(ct));
        var enable = p.Enable.Value;
        if (enable && !st.Running) throw new InvalidOperationException("Start the core before enabling System Proxy.");
        if (enable && st.TunOn) throw new InvalidOperationException("Disable TUN mode before enabling System Proxy.");
        var dry = p.DryRun == true;
        if (!dry) {
            await CA(host.SetSystemProxyAsync(enable, ct));
            host.LogAudit($"[Control] System proxy -> {(enable ? "on" : "off")}.");
        }
        return Ok(id, new() {
            Mutation = new() {
                Applied = !dry, DryRun = dry, Operation = "set_system_proxy",
                Summary = dry ? $"Would turn System Proxy {(enable ? "on" : "off")}." : $"System Proxy turned {(enable ? "on" : "off")}.",
                Before = st.SystemProxyOn ? "on" : "off", After = enable ? "on" : "off"
            }
        });
    }

    private async Task<ControlRpcResponse> HandleToggleTunAsync(string id, ControlRpcParams p, CancellationToken ct) {
        if (!p.Enable.HasValue) throw new ArgumentException("Parameter 'enable' (true/false) is required.");
        var enable = p.Enable.Value;
        var prev = host.GetSettings().EnableTun;
        var dry = p.DryRun == true;
        if (enable && !host.CanToggleTunWithoutElevation()) {
            return Fail(id, "elevation_required",
                "Dart TUN requires one-time administrator authorization in the Dart GUI before it can be toggled via CLI/MCP.",
                new() {
                    Mutation = new() {
                        Applied = false, DryRun = dry, Operation = "toggle_tun", RequiresGuiElevation = true,
                        Before = prev ? "on" : "off", After = "on", Summary = "One-time GUI UAC authorization required."
                    }
                });
        }
        if (!dry) {
            await CA(host.SetTunModeAsync(enable, ct));
            host.LogAudit($"[Control] TUN mode -> {(enable ? "on" : "off")}.");
        }
        return Ok(id, new() {
            Mutation = new() {
                Applied = !dry, DryRun = dry, Operation = "toggle_tun",
                Summary = dry ? $"Would turn TUN {(enable ? "on" : "off")}." : $"TUN mode turned {(enable ? "on" : "off")}.",
                Before = prev ? "on" : "off", After = enable ? "on" : "off"
            }
        });
    }

    private async Task<ControlRpcResponse> HandleManageRuleAsync(string id, ControlRpcParams p, CancellationToken ct) {
        var action = (p.Action ?? "").Trim().ToLowerInvariant();
        var dry = p.DryRun == true;
        if (action == "remove") {
            var ruleId = p.RuleId?.Trim();
            if (Blank(ruleId)) throw new ArgumentException("Parameter 'ruleId' is required for remove.");
            var existing = host.GetLocalRules().FirstOrDefault(r => Eq(r.Id, ruleId))
                ?? throw new KeyNotFoundException($"Local rule '{ruleId}' not found.");
            var desc = $"{FormatLocalRuleType(existing)},{FormatLocalRuleValue(existing)},{existing.Target}";
            if (!dry) {
                await CA(host.RemoveLocalRuleAsync(ruleId, ct));
                host.LogAudit($"[Control] Removed local rule {desc}.");
            }
            return Ok(id, new() {
                Mutation = new() {
                    Applied = !dry, DryRun = dry, Operation = "remove_rule",
                    Summary = dry ? $"Would remove local rule '{desc}'." : $"Removed local rule '{desc}'.",
                    Before = desc, After = null
                }
            });
        }
        if (action != "add") throw new ArgumentException("Action must be 'add' or 'remove'.");
        var rType = (p.RuleType ?? "").Trim().ToUpperInvariant();
        if (!AllowedRuleTypes.Contains(rType))
            throw new ArgumentException("RuleType must be DOMAIN, DOMAIN-SUFFIX, DOMAIN-KEYWORD, IP-CIDR, IP-CIDR6, PROCESS-NAME, or DST-PORT.");
        var val = (p.Value ?? "").Trim();
        if (Blank(val) || val.IndexOfAny(['\r', '\n', ',']) >= 0) throw new ArgumentException("Invalid rule match value.");
        var rawOut = (p.Outbound ?? "Proxy").Trim();
        var target = rawOut.ToLowerInvariant() switch {
            "proxy" or "🚀 proxy" => ProxyGroup,
            "direct" => "DIRECT",
            "reject" => "REJECT",
            _ => rawOut
        };
        var isBuiltinTarget = target is ProxyGroup or "DIRECT" or "REJECT";
        if (!isBuiltinTarget && !host.GetCachedPolicyGroups().Any(g => Eq(g.Name, target)))
            throw new ArgumentException($"Outbound '{rawOut}' must be Proxy, DIRECT, REJECT, or an existing policy group.");
        var ruleLine = $"{rType},{val},{target}";
        if (!dry) {
            var quickType = rType switch {
                "DOMAIN-SUFFIX" => "domain_suffix",
                "IP-CIDR" or "IP-CIDR6" => "ip_cidr",
                "PROCESS-NAME" => "process_name",
                _ => null
            };
            var quickTarget = target == "DIRECT" ? "direct" : target == "REJECT" ? "reject" : "proxy";
            if (isBuiltinTarget && quickType != null)
                await CA(host.AddQuickLocalRuleAsync(quickType, val, quickTarget, ct));
            else
                await CA(host.SaveLocalRuleAsync(new LocalRuleRecord {
                    Id = Guid.NewGuid().ToString(), Name = $"Control · {rType} {val}", Mode = "raw",
                    Target = quickTarget, Rules = [ruleLine], Enabled = true
                }, ct));
            host.LogAudit($"[Control] Added local rule {ruleLine}.");
        }
        return Ok(id, new() {
            Mutation = new() {
                Applied = !dry, DryRun = dry, Operation = "add_rule",
                Summary = dry ? $"Would add local rule '{ruleLine}'." : $"Added local rule '{ruleLine}'.",
                After = ruleLine
            }
        });
    }

    private async Task<ControlRpcResponse> HandleTestNodesAsync(string id, ControlRpcParams p, CancellationToken ct) {
        var st = await CA(host.GetRuntimeStatusAsync(ct));
        if (!st.Running) throw new InvalidOperationException("Start the core before testing node latency.");
        var nodes = await CA(host.GetDisplayNodesAsync(ct));
        var limit = Math.Clamp(p.Limit ?? 10, 1, 20);
        var candidates = new List<string>(limit);
        if (HasText(p.Node)) {
            var exact = nodes.FirstOrDefault(n => Eq(n.Name, p.Node.Trim()))
                ?? throw new KeyNotFoundException($"Node '{p.Node.Trim()}' not found.");
            candidates.Add(exact.Name);
        } else {
            var reg = p.Region?.Trim();
            foreach (var n in nodes) {
                if (PolicyGroupNormalizer.IsInfoPseudoNodeName(n.Name)) continue;
                if (HasText(reg)) {
                    var rc = NodeRegionDetector.DetectRegion(n);
                    if (!EqIc(rc, reg)
                        && !NodeRegionDetector.GetRegionLabel(rc, "en").Contains(reg, IC)
                        && !NodeRegionDetector.GetRegionLabel(rc, "zh").Contains(reg, IC)) continue;
                }
                candidates.Add(n.Name);
                if (candidates.Count >= limit) break;
            }
        }
        var res = await CA(RuntimeService.RunBoundedAsync(candidates, 6, ct, async name =>
            (Name: name, Delay: await CA(host.TestSingleNodeDelayAsync(name, 6000, ct)))));
        var map = new Dictionary<string, int?>(res.Length, ScOrd);
        var okCount = 0;
        foreach (var (name, delay) in res) {
            map[name] = delay;
            if (delay is > 0) okCount++;
        }
        host.LogAudit($"[Control] Tested {map.Count} node(s): {okCount} reachable.");
        return Ok(id, new() { DelayTest = new() { TestedCount = map.Count, ReachableCount = okCount, Delays = map } });
    }

    private async Task<ControlRpcResponse> HandleFlushRuntimeAsync(string id, ControlRpcParams p, CancellationToken ct) {
        var st = await CA(host.GetRuntimeStatusAsync(ct));
        if (!st.Running) throw new InvalidOperationException("Core is not running.");
        var action = (p.Action ?? "dns").Trim().ToLowerInvariant();
        if (action is not ("dns" or "fakeip" or "connections" or "all"))
            throw new ArgumentException("Action must be one of: dns, fakeip, connections, all.");
        var dry = p.DryRun == true;
        var q = p.Query?.Trim() ?? "";
        List<string> done = [];
        if (action is "dns" or "all") {
            if (!dry) await CA(host.FlushDnsCacheAsync(ct));
            done.Add("dns");
        }
        if (action is "fakeip" or "all") {
            if (!dry) await CA(host.FlushFakeIpCacheAsync(ct));
            done.Add("fakeip");
        }
        if (action is "connections" or "all") {
            if (HasText(q)) {
                var snap = await CA(host.GetConnectionsSnapshotAsync(ct));
                var ids = snap.Rows.Where(c =>
                    c.Metadata.Host.Contains(q, IC) || c.Metadata.DestinationIp.Contains(q, IC)
                    || (c.Metadata.Process?.Contains(q, IC) == true)).Select(static c => c.Id).ToList();
                if (!dry && ids.Count > 0) await CA(host.CloseConnectionsManyAsync(ids, ct));
                done.Add($"connections({ids.Count} matched)");
            } else {
                if (!dry) await CA(host.CloseAllConnectionsAsync(ct));
                done.Add("connections(all)");
            }
        }
        var summary = (dry ? "Would flush: " : "Flushed: ") + string.Join(", ", done);
        if (!dry) host.LogAudit($"[Control] {summary}.");
        return Ok(id, new() { Mutation = new() { Applied = !dry, DryRun = dry, Operation = "flush_runtime", Summary = summary } });
    }

    private async Task<ControlRpcResponse> HandleRefreshSubscriptionAsync(string id, ControlRpcParams p, CancellationToken ct) {
        var dry = p.DryRun == true;
        var subId = HasText(p.SubscriptionId) ? p.SubscriptionId.Trim() : null;
        if (dry) {
            return Ok(id, new() {
                Mutation = new() {
                    Applied = false, DryRun = true, Operation = "refresh_subscription",
                    Summary = $"Would refresh subscription '{subId ?? "active"}'."
                }
            });
        }
        var sum = await CA(host.RefreshSubscriptionAsync(subId, ct));
        var msg = $"Refreshed subscription: {sum.NodesAfter} nodes (+{sum.NodesAdded}/-{sum.NodesRemoved}).";
        host.LogAudit($"[Control] {msg}");
        return Ok(id, new() { Mutation = new() { Applied = true, DryRun = false, Operation = "refresh_subscription", Summary = msg } });
    }
}
