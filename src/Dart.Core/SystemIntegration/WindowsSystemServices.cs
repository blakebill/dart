using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Dart.Core.Models;
using Dart.Core.Storage;
using Microsoft.Win32;
using static System.IO.Path;
using static Dart.Core.Models.AppConstants;
using static Dart.Core.Models.Rt;
using Nic = System.Net.NetworkInformation.NetworkInterface;
using Sid = System.Security.Principal.SecurityIdentifier;
using W32 = Dart.Core.SystemIntegration.Win32Native;

namespace Dart.Core.SystemIntegration;

public static class AdminService {
    private static readonly bool CachedIsAdmin = Try(static () => {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    });

    public static bool IsAdministrator() => CachedIsAdmin;

    internal static bool TryRunElevatedProcess(
        string fileName,
        string arguments,
        out int? exitCode,
        out bool userDeclinedUac,
        bool hidden = true,
        int? waitTimeoutMs = null) {
        (exitCode, userDeclinedUac) = (null, false);
        try {
            var style = hidden ? ProcessWindowStyle.Hidden : ProcessWindowStyle.Normal;
            var psi = new ProcessStartInfo(fileName, arguments) {
                Verb = "runas",
                UseShellExecute = true,
                WindowStyle = style,
                WorkingDirectory = FileUtils.ResolveSafeExternalWorkingDirectory(fileName),
            };
            using var proc = Process.Start(psi);
            if (proc == null) return false;
            if (waitTimeoutMs is int ms) {
                if (!proc.WaitForExit(ms)) return false;
                exitCode = proc.ExitCode;
            }
            return true;
        } catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) {
            userDeclinedUac = true;
            return false;
        }
    }

    internal static async Task<(bool Started, int? ExitCode, bool UserDeclinedUac)> RunElevatedProcessAsync(
        string fileName, string arguments, int timeoutMs, CancellationToken ct = default) {
        try {
            var psi = new ProcessStartInfo(fileName, arguments) {
                Verb = "runas",
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = FileUtils.ResolveSafeExternalWorkingDirectory(fileName),
            };
            using var proc = Process.Start(psi);
            if (proc == null) return (false, null, false);
            using var tc = TimeoutCts(timeoutMs, ct);
            await CA(proc.WaitForExitAsync(tc.Token));
            return (true, proc.ExitCode, false);
        } catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) {
            return (false, null, true);
        }
    }

    public static bool LaunchElevatedHandoff(bool hidden, string? customDataDir = null) {
        if (Environment.ProcessPath is not { Length: > 0 } exe || !File.Exists(exe)) return false;
        var args = $"--wait-pid {Environment.ProcessId}{(hidden ? " --hidden" : "")}";
        if (HasText(customDataDir)) {
            var full = GetFullPath(customDataDir);
            args += $" --data-dir \"{(full.EndsWith('\\') ? full + "\\" : full)}\"";
        }
        return TryRunElevatedProcess(exe, args, out _, out _, hidden: hidden);
    }

    public static void WaitForPreviousInstanceIfRequested(string[] args) {
        var i = Array.FindIndex(args, static a => a.Equals("--wait-pid", IC));
        if (i >= 0 && i + 1 < args.Length && int.TryParse(args[i + 1], out var pid) && pid > 0) {
            Try(() => {
                using var prev = Process.GetProcessById(pid);
                prev.WaitForExit(10_000);
            });
        }
    }
}

public static partial class TunAdapterService {
    [GeneratedRegex(@"fletch|sing-tun|wintun|mihomo|clash|meta|dart", RegexOptions.IgnoreCase)]
    private static partial Regex VirtualAdapterRegex();

    private sealed record SubnetCacheEntry(string Tun, string Fake, long At);
    private static SubnetCacheEntry? _subnetCache;

    static TunAdapterService() => Try(static () =>
        NetworkChange.NetworkAddressChanged += static (_, _) => Volatile.Write(ref _subnetCache, null));

    private static bool Matches(string n, string t) => n.Equals(t, IC) || n.StartsWith(t + " ", IC);

    public static bool IsDartTunAdapter(Nic nic) =>
        VirtualAdapterRegex().IsMatch(nic.Description)
        && (Matches(nic.Name, TunDeviceName) || Matches(nic.Name, TunDisplayName));

    public static bool HasActiveTunInterface() => Try(static () =>
        Nic.GetAllNetworkInterfaces().Any(static n => n.OperationalStatus == OperationalStatus.Up && IsDartTunAdapter(n)));

    public static Guid ComputeDeterministicWintunGuid(string deviceName) =>
        new(MD5.HashData(Utf8.GetBytes("wintun" + deviceName)));

    public static void FlushDnsAndNotifyBrowsers(bool notifyWinInet = true) {
        Volatile.Write(ref _subnetCache, null);
        Try(static () => W32.DnsFlushResolverCache());
        if (notifyWinInet) SystemProxyService.NotifyWinInetRefresh();
    }

    internal static (string Tun, string Fake) ChooseTunSubnet(bool u18, bool u19, int u19QuadMask, bool u100_127 = false) =>
        !u18 ? ("198.18.0.1/30", "198.18.0.1/16")
        : !u19 ? ("198.19.0.1/30", "198.19.0.1/16")
        : (u19QuadMask & 1) == 0 ? ("198.19.0.1/30", "198.19.0.1/18")
        : (u19QuadMask & 2) == 0 ? ("198.19.64.1/30", "198.19.64.1/18")
        : (u19QuadMask & 4) == 0 ? ("198.19.128.1/30", "198.19.128.1/18")
        : (u19QuadMask & 8) == 0 ? ("198.19.192.1/30", "198.19.192.1/18")
        : !u100_127 ? ("100.127.0.1/30", "100.127.0.1/16")
        : ("198.19.192.1/30", "198.19.192.1/18");

    public static (string TunInet4Cidr, string FakeIpRange) ResolveAvailableTunSubnet() {
        var now = Environment.TickCount64;
        var cached = Volatile.Read(ref _subnetCache);
        if (cached != null && now - cached.At < 2_000) return (cached.Tun, cached.Fake);
        bool u18 = false, u19 = false, u100_127 = false;
        var u19QuadMask = 0;
        Try(() => {
            Span<byte> b = stackalloc byte[4];
            foreach (var nic in Nic.GetAllNetworkInterfaces()) {
                if (nic.OperationalStatus != OperationalStatus.Up || IsDartTunAdapter(nic)) continue;
                foreach (var ua in nic.GetIPProperties().UnicastAddresses) {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork
                        || !ua.Address.TryWriteBytes(b, out var w)
                        || w != 4)
                        continue;
                    if (b[0] == 198) {
                        if (b[1] == 18) u18 = true;
                        else if (b[1] == 19) {
                            u19 = true;
                            u19QuadMask |= 1 << (b[2] >> 6);
                        }
                    } else if (b[0] == 100 && b[1] == 127) {
                        u100_127 = true;
                    }
                }
            }
        });
        var res = ChooseTunSubnet(u18, u19, u19QuadMask, u100_127);
        Volatile.Write(ref _subnetCache, new SubnetCacheEntry(res.Tun, res.Fake, now));
        return res;
    }

    public static Task CleanupBrokenDartTunAdaptersAsync() =>
        !AdminService.IsAdministrator()
            ? Task.CompletedTask
            : TryAsync(async () => {
                var active = Nic.GetAllNetworkInterfaces()
                    .Where(static n => n.OperationalStatus == OperationalStatus.Up && HasText(n.Id))
                    .Select(static n => n.Id.Trim())
                    .ToHashSet(ScIc);
                var guid = "{" + ComputeDeterministicWintunGuid(TunDeviceName).ToString().ToUpperInvariant() + "}";
                var id = $@"SWD\Wintun\{guid}";
                using var k = !active.Contains(guid)
                    ? Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{id}", false)
                    : null;
                if (k != null) await CA(RunHiddenToolAsync(Combine(Environment.SystemDirectory, "pnputil.exe"), ["/remove-device", id], 5000));
            });

    private static async Task RunHiddenToolAsync(string fileName, IReadOnlyList<string> args, int timeoutMs) {
        try { await CA(RunCapturedProcessAsync(fileName, args, timeoutMs)); } catch (OperationCanceledException) { }
    }

    internal static async Task<(int ExitCode, string StdOut, string StdErr)> RunCapturedProcessAsync(
        string fileName, IReadOnlyList<string> args, int timeoutMs, CancellationToken ct = default,
        string? workingDirectory = null, nint jobHandle = 0, ProcessStartInfo? customPsi = null) {
        using var cts = TimeoutCts(timeoutMs, ct);
        ProcessStartInfo psi;
        if (customPsi != null) {
            psi = customPsi;
        } else {
            psi = new ProcessStartInfo {
                FileName = fileName,
                WorkingDirectory = workingDirectory ?? FileUtils.ResolveSafeExternalWorkingDirectory(),
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
        }
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {GetFileName(fileName)}.");
        if (jobHandle != 0) Try(() => Win32Native.AssignProcessToJobObject(jobHandle, proc.Handle));
        try {
            var (oT, eT) = (proc.StandardOutput.ReadToEndAsync(cts.Token), proc.StandardError.ReadToEndAsync(cts.Token));
            await CA(Task.WhenAll(oT, eT, proc.WaitForExitAsync(cts.Token)));
            return (proc.ExitCode, oT.Result, eT.Result);
        } catch (OperationCanceledException) {
            Try(() => { if (!proc.HasExited) proc.Kill(true); });
            throw;
        }
    }

    internal static unsafe bool PrefixMatches(in W32.IP_ADDRESS_PREFIX pfx, ReadOnlySpan<byte> target, ushort af) {
        if (pfx.Prefix.Family != af) return false;
        int len = pfx.PrefixLength, max = target.Length * 8;
        if (len > max) return false;
        if (len == 0) return true;
        int fb = len / 8, rb = len % 8;
        fixed (byte* v4 = pfx.Prefix.Ipv4Addr, v6 = pfx.Prefix.Ipv6Addr) {
            var src = new ReadOnlySpan<byte>(af == W32.AF_INET6 ? v6 : v4, target.Length);
            for (var i = 0; i < fb; i++) {
                if (src[i] != target[i]) return false;
            }
            if (rb > 0) {
                var mask = (byte)(0xFF << (8 - rb));
                if ((src[fb] & mask) != (target[fb] & mask)) return false;
            }
        }
        return true;
    }

    internal static bool TrySelectBestNonTunRoute(
        ReadOnlySpan<W32.MIB_IPFORWARD_ROW2> rows,
        IReadOnlySet<uint> tunIndices,
        IPAddress targetIp,
        int targetPrefix,
        out W32.MIB_IPFORWARD_ROW2 best) {
        best = default;
        var v6 = targetIp.AddressFamily == AddressFamily.InterNetworkV6;
        var af = (ushort)(v6 ? W32.AF_INET6 : W32.AF_INET);
        Span<byte> bytes = stackalloc byte[v6 ? 16 : 4];
        if (!targetIp.TryWriteBytes(bytes, out _)) return false;
        var found = false;
        foreach (ref readonly var r in rows) {
            if (r.Loopback != 0
                || tunIndices.Contains(r.InterfaceIndex)
                || r.DestinationPrefix.PrefixLength > targetPrefix
                || !PrefixMatches(in r.DestinationPrefix, bytes, af))
                continue;
            if (!found
                || r.DestinationPrefix.PrefixLength > best.DestinationPrefix.PrefixLength
                || (r.DestinationPrefix.PrefixLength == best.DestinationPrefix.PrefixLength && r.Metric < best.Metric)) {
                best = r;
                found = true;
            }
        }
        return found;
    }

    internal static unsafe List<W32.MIB_IPFORWARD_ROW2> ApplyBypassRoutes(IReadOnlyList<string>? cidrs) {
        List<W32.MIB_IPFORWARD_ROW2> added = [];
        if (cidrs is not { Count: > 0 }) return added;
        HashSet<uint> tunIdx = [];
        Try(() => {
            foreach (var nic in Nic.GetAllNetworkInterfaces()) {
                if (!IsDartTunAdapter(nic)) continue;
                var props = nic.GetIPProperties();
                Try(() => { if (props.GetIPv4Properties() is { Index: > 0 } p4) tunIdx.Add((uint)p4.Index); });
                Try(() => { if (props.GetIPv6Properties() is { Index: > 0 } p6) tunIdx.Add((uint)p6.Index); });
            }
        });
        if (W32.GetIpForwardTable2((ushort)W32.AF_UNSPEC, out var tbl) != 0 || tbl == 0) return added;
        try {
            var rows = new ReadOnlySpan<W32.MIB_IPFORWARD_ROW2>((void*)(tbl + 8), (int)*(uint*)tbl);
            Span<byte> addrBuf = stackalloc byte[16];
            foreach (var raw in cidrs) {
                if (!ModelNormalizers.TryNormalizeTunBypassCidr(raw, out var norm)) continue;
                var sl = norm.IndexOf('/');
                if (!IPAddress.TryParse(norm.AsSpan(0, sl), out var ip)
                    || !int.TryParse(norm.AsSpan(sl + 1), out var pre)
                    || !TrySelectBestNonTunRoute(rows, tunIdx, ip, pre, out var parent))
                    continue;
                W32.InitializeIpForwardEntry(out var row);
                (row.InterfaceLuid, row.InterfaceIndex, row.NextHop, row.Metric, row.Protocol) =
                    (parent.InterfaceLuid, parent.InterfaceIndex, parent.NextHop, 0u, W32.MIB_IPPROTO_NETMGMT);
                var v6 = ip.AddressFamily == AddressFamily.InterNetworkV6;
                row.DestinationPrefix.Prefix.Family = (ushort)(v6 ? W32.AF_INET6 : W32.AF_INET);
                row.DestinationPrefix.PrefixLength = (byte)pre;
                var b = addrBuf[..(v6 ? 16 : 4)];
                ip.TryWriteBytes(b, out _);
                if (v6) {
                    for (var i = 0; i < 16; i++) row.DestinationPrefix.Prefix.Ipv6Addr[i] = b[i];
                } else {
                    for (var i = 0; i < 4; i++) row.DestinationPrefix.Prefix.Ipv4Addr[i] = b[i];
                }
                if (W32.CreateIpForwardEntry2(ref row) == 0) added.Add(row);
            }
        } finally {
            W32.FreeMibTable(tbl);
        }
        return added;
    }

    internal static unsafe int ReadSystemIpv4RouteCountForTest() {
        if (W32.GetIpForwardTable2((ushort)W32.AF_INET, out var tbl) != 0 || tbl == 0) return -1;
        try {
            return (int)*(uint*)tbl;
        } finally {
            W32.FreeMibTable(tbl);
        }
    }

    internal static unsafe W32.MIB_IPFORWARD_ROW2 MakeSyntheticIpv4RouteForTest(
        uint ifIdx, IPAddress ip, byte pfx, uint metric, byte loopback = 0) {
        W32.MIB_IPFORWARD_ROW2 r = new() {
            InterfaceIndex = ifIdx,
            InterfaceLuid = ifIdx,
            Metric = metric,
            Loopback = loopback,
        };
        r.DestinationPrefix.Prefix.Family = (ushort)W32.AF_INET;
        r.DestinationPrefix.PrefixLength = pfx;
        Span<byte> b = stackalloc byte[4];
        ip.TryWriteBytes(b, out _);
        for (var i = 0; i < 4; i++) r.DestinationPrefix.Prefix.Ipv4Addr[i] = b[i];
        return r;
    }

    internal static void RemoveBypassRoutes(IReadOnlyList<W32.MIB_IPFORWARD_ROW2>? routes) {
        if (routes is not { Count: > 0 }) return;
        for (var i = routes.Count - 1; i >= 0; i--) {
            var r = routes[i];
            Try(() => W32.DeleteIpForwardEntry2(ref r));
        }
    }
}

public static class AutoLaunchService {
    internal const string RunSubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    internal const string RunValueName = "DartNetworkControl";

    public static async Task<bool> ApplyAsync(bool enable, bool silent, bool interactive) {
        if (Environment.ProcessPath is not { Length: > 0 } exe) return false;
        if (!enable) return EditRunKey(null) & await CA(DeleteTaskAsync(interactive));
        if (await CA(TryRegisterTaskAsync(exe, silent, false, interactive))) {
            EditRunKey(null);
            return true;
        }
        return !await CA(Task.Run(static () => TaskSchedulerCom.TaskExists(AutoStartTaskName)))
            && EditRunKey(silent ? $"\"{exe}\" --hidden" : $"\"{exe}\"");
    }

    public static Task ReconcileOnBootAsync(bool enable, bool silent) =>
        TryAsync(() => ApplyAsync(enable, silent, false));

    public static string BuildTaskXml(string exePath, bool silent, bool elevated) {
        var raw = Try(static () => {
            using var id = WindowsIdentity.GetCurrent();
            return id.User?.Value ?? "";
        }, "");
        var dom = Blank(Environment.UserDomainName) ? Environment.MachineName : Environment.UserDomainName;
        var uid = SecurityElement.Escape(Blank(raw) ? $"{dom}\\{Environment.UserName}" : raw);
        var tr = exePath.Trim().Trim('"');
        var exe = SecurityElement.Escape(tr.Contains(' ') ? $"\"{tr}\"" : tr);
        var lvl = elevated ? "HighestAvailable" : "LeastPrivilege";
        var argsXml = silent ? "<Arguments>--hidden</Arguments>" : "";
        return $"""
            <?xml version="1.0" encoding="UTF-16"?><Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
            <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>{uid}</UserId></LogonTrigger></Triggers>
            <Principals><Principal id="Author"><UserId>{uid}</UserId><LogonType>InteractiveToken</LogonType>
            <RunLevel>{lvl}</RunLevel></Principal></Principals>
            <Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
            <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
            <AllowHardTerminate>false</AllowHardTerminate><StartWhenAvailable>true</StartWhenAvailable>
            <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable><AllowStartOnDemand>true</AllowStartOnDemand>
            <Enabled>true</Enabled><Hidden>false</Hidden>
            <IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings>
            <ExecutionTimeLimit>PT0S</ExecutionTimeLimit><Priority>4</Priority></Settings>
            <Actions Context="Author"><Exec><Command>{exe}</Command>{argsXml}</Exec></Actions></Task>
            """;
    }

    private static async Task<bool> TryRegisterTaskAsync(string exePath, bool silent, bool elevated, bool interactive) {
        if (await CA(Task.Run(() => TaskMatchesCurrent(AutoStartTaskName, exePath, silent, elevated)))) return true;
        var isAdmin = AdminService.IsAdministrator();
        if (elevated && !isAdmin && !interactive) return false;
        return await CA(TryAsync(async () => {
            var xml = BuildTaskXml(exePath, silent, elevated);
            if (elevated && !isAdmin) return RunSchtasksReg(xml);
            var hr = await CA(Task.Run(() => TaskSchedulerCom.RegisterTask(AutoStartTaskName, xml)));
            return hr >= 0 || (hr == W32.E_ACCESSDENIED && interactive && !isAdmin && RunSchtasksReg(xml));
        }));
    }

    internal static bool TaskMatchesCurrent(string taskName, string exePath, bool silent, bool elevated) => Try(() => {
        if (!TaskSchedulerCom.TryGetTaskXml(taskName, out var xml)) return false;
        var doc = XDocument.Parse(xml);
        var ns = doc.Root?.Name.Namespace ?? XNamespace.None;
        string? El(string n, string? c = null) =>
            (c == null ? doc.Descendants(ns + n) : doc.Descendants(ns + n).Elements(ns + c)).FirstOrDefault()?.Value;
        if (EqIc(El("LogonTrigger", "Enabled"), "false") || EqIc(El("Settings", "Enabled"), "false")) return false;
        var lvl = El("RunLevel")?.Trim();
        var actualLvl = string.IsNullOrEmpty(lvl) ? "LeastPrivilege" : lvl;
        return (El("Command")?.Trim().Trim('"') ?? "").Equals(exePath, IC)
            && (El("Arguments")?.Trim() ?? "").Equals(silent ? "--hidden" : "", Ord)
            && actualLvl.Equals(elevated ? "HighestAvailable" : "LeastPrivilege", IC);
    });

    private static async Task<bool> DeleteTaskAsync(bool interactive) {
        var hr = await CA(Task.Run(static () => TaskSchedulerCom.DeleteTask(AutoStartTaskName)));
        return hr >= 0
            || hr is W32.HRESULT_FILE_NOT_FOUND or W32.HRESULT_PATH_NOT_FOUND
            || (hr == W32.E_ACCESSDENIED
                && interactive
                && !AdminService.IsAdministrator()
                && RunSchtasks($"/delete /tn \"{AutoStartTaskName}\" /f"));
    }

    private static bool RunSchtasksReg(string xml) {
        var tmp = Combine(GetTempPath(), $"dart-autostart-{Environment.ProcessId}-{Guid.NewGuid():N}.xml");
        try {
            File.WriteAllText(tmp, xml, new UnicodeEncoding(false, true));
            return RunSchtasks($"/create /tn \"{AutoStartTaskName}\" /xml \"{tmp}\" /f");
        } catch {
            return false;
        } finally {
            FileUtils.TryDelete(tmp);
        }
    }

    private static bool RunSchtasks(string args) => Try(() => AdminService.TryRunElevatedProcess(
        Combine(Environment.SystemDirectory, "schtasks.exe"), args, out var c, out _, waitTimeoutMs: 10_000) && c == 0);

    private static bool EditRunKey(string? value) => Try(() => {
        using var k = Registry.CurrentUser.OpenSubKey(RunSubKey, true)
            ?? (value != null ? Registry.CurrentUser.CreateSubKey(RunSubKey, true) : null);
        if (value != null) k?.SetValue(RunValueName, value, RegistryValueKind.String);
        else k?.DeleteValue(RunValueName, false);
        return true;
    });
}

public sealed partial class UwpLoopbackService {
    private const string MappingsSubKey = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppContainer\Mappings";
    private readonly record struct UwpMeta(string? DisplayName, string? Moniker, string? PackageFullName);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private List<UwpAppItem>? _cached;
    private long _cachedAt;

    internal static Regex ValidSidRegex() => ModelNormalizers.ValidAppContainerSidRegex();

    public void TrimCache() {
        if (!_gate.Wait(0)) return;
        try {
            _cached = null;
        } finally {
            _gate.Release();
        }
    }

    private static string? PtrStr(nint p) => p != 0 ? Marshal.PtrToStringUni(p) : null;

    private static bool IsUsable(string? s) =>
        HasText(s) && !s.TrimStart().StartsWith('@') && !s.TrimStart().StartsWith("ms-resource:", IC);

    private static UwpAppItem Clone(UwpAppItem x) => new() {
        Sid = x.Sid,
        Name = x.Name,
        Moniker = x.Moniker,
        PackageFullName = x.PackageFullName,
        IsSystem = x.IsSystem,
        Exempt = x.Exempt,
    };

    private async Task<T> WithGateAsync<T>(Func<Task<T>> body) {
        await CA(_gate.WaitAsync());
        try {
            return await CA(body());
        } finally {
            _gate.Release();
        }
    }

    public static string DeriveSidFromFamilyName(string packageFamilyName) {
        Span<byte> h = stackalloc byte[32];
        SHA256.HashData(Encoding.Unicode.GetBytes(packageFamilyName.Trim().ToLowerInvariant()), h);
        var parts = new uint[7];
        for (var i = 0; i < 7; i++) parts[i] = BinaryPrimitives.ReadUInt32LittleEndian(h.Slice(i * 4, 4));
        return "S-1-15-2-" + string.Join('-', parts);
    }

    public Task<List<UwpAppItem>> ListAppsAsync(bool force = false) => WithGateAsync(() => {
        var now = NowMs();
        if (!force && _cached != null && now - _cachedAt < 300_000)
            return Task.FromResult<List<UwpAppItem>>([.. _cached.Select(Clone)]);
        Dictionary<string, UwpMeta> merged = new(ScIc);
        EnumFirewall(merged);
        EnumRegistry(merged);
        var exempt = QueryExemptSidsNative();
        foreach (var sid in exempt) merged.TryAdd(sid, default);
        var items = new List<UwpAppItem>(merged.Count);
        foreach (var (sid, m) in merged) {
            var fb = (m.PackageFullName ?? m.Moniker ?? "").Split('_')[0];
            var name = IsUsable(m.DisplayName) ? m.DisplayName!.Trim() : fb.Length > 0 ? fb : sid;
            items.Add(new() {
                Sid = sid,
                Name = name,
                Moniker = m.Moniker,
                PackageFullName = m.PackageFullName,
                IsSystem = IsSystemAppContainer(name, $"{m.Moniker} {m.PackageFullName}"),
                Exempt = exempt.Contains(sid),
            });
        }
        foreach (var dup in items.GroupBy(static x => x.Name, ScIc).Where(static g => g.Count() > 1)) {
            foreach (var it in dup) {
                var tail = it.PackageFullName ?? it.Moniker ?? ("…" + it.Sid.Split('-').LastOrDefault());
                it.Name = $"{it.Name} ({(tail.Length > 48 ? tail[..47] + "…" : tail)})";
            }
        }
        items.Sort(static (a, b) => StringComparer.CurrentCultureIgnoreCase.Compare(a.Name, b.Name));
        (_cached, _cachedAt) = (items, now);
        return Task.FromResult<List<UwpAppItem>>([.. items.Select(Clone)]);
    });

    public Task ApplyExemptionsAsync(IEnumerable<string> sids) {
        var parsed = ParseValidAppContainerSids(sids);
        return WithGateAsync(async () => {
            if (!QueryExemptSidsNative().SetEquals(parsed.Select(static x => x.Sid))) {
                try {
                    await CA(Task.Run(() => ApplyExemptionsNative(parsed)));
                } finally {
                    _cached = null;
                }
            }
            return 0;
        });
    }

    internal static List<(string Sid, byte[] BinarySid)> ParseValidAppContainerSids(IEnumerable<string> sids) {
        HashSet<string> seen = new(ScIc);
        List<(string Sid, byte[] BinarySid)> res = [];
        foreach (var raw in sids) {
            var t = raw?.Trim() ?? "";
            if (t.Length == 0 || !ValidSidRegex().IsMatch(t) || !seen.Add(t)) continue;
            Try(() => {
                var sid = new Sid(t);
                if (!sid.Value.Equals(t, IC)) return;
                var bytes = new byte[sid.BinaryLength];
                sid.GetBinaryForm(bytes, 0);
                res.Add((sid.Value, bytes));
            });
        }
        return res;
    }

    private static unsafe void ApplyExemptionsNative(IReadOnlyList<(string Sid, byte[] BinarySid)> entries) {
        nint buf = 0;
        try {
            if (entries.Count > 0) {
                var hdr = entries.Count * sizeof(W32.SID_AND_ATTRIBUTES);
                var total = hdr + entries.Sum(static e => e.BinarySid.Length);
                var arr = (W32.SID_AND_ATTRIBUTES*)(buf = Marshal.AllocHGlobal(total));
                var cur = buf + hdr;
                for (var i = 0; i < entries.Count; i++) {
                    var bin = entries[i].BinarySid;
                    Marshal.Copy(bin, 0, cur, bin.Length);
                    arr[i] = new() { Sid = cur, Attributes = 0 };
                    cur += bin.Length;
                }
            }
            var res = W32.NetworkIsolationSetAppContainerConfig((uint)entries.Count, buf);
            if (res != 0) throw new Win32Exception((int)res, $"NetworkIsolationSetAppContainerConfig failed with error {res}.");
        } finally {
            if (buf != 0) Marshal.FreeHGlobal(buf);
        }
    }

    private static bool TryReadSid(nint ptr, out string sid) {
        sid = "";
        if (ptr == 0) return false;
        try {
            sid = new Sid(ptr).Value;
            return ValidSidRegex().IsMatch(sid);
        } catch {
            return false;
        }
    }

    private static unsafe void EnumFirewall(Dictionary<string, UwpMeta> map) {
        nint p = 0;
        try {
            if (W32.NetworkIsolationEnumAppContainers(0, out var cnt, out p) != 0 || p == 0 || cnt == 0) return;
            var stride = Unsafe.SizeOf<W32.INET_FIREWALL_APP_CONTAINER>();
            for (var i = 0; i < cnt; i++) {
                var ac = Unsafe.ReadUnaligned<W32.INET_FIREWALL_APP_CONTAINER>((void*)(p + i * stride));
                if (TryReadSid(ac.appContainerSid, out var sid))
                    Merge(map, sid, PtrStr(ac.displayName), PtrStr(ac.appContainerName), PtrStr(ac.packageFullName));
            }
        } catch {
        } finally {
            if (p != 0) W32.NetworkIsolationFreeAppContainers(p);
        }
    }

    private static void EnumRegistry(Dictionary<string, UwpMeta> map) => Try(() => {
        using var root = Registry.CurrentUser.OpenSubKey(MappingsSubKey, false);
        if (root == null) return;
        foreach (var sub in root.GetSubKeyNames()) {
            if (!ValidSidRegex().IsMatch(sub)) continue;
            using var k = root.OpenSubKey(sub, false);
            if (k != null) Merge(map, sub, k.GetValue("DisplayName") as string, k.GetValue("Moniker") as string, null);
        }
    });

    private static void Merge(Dictionary<string, UwpMeta> map, string sid, string? d, string? m, string? pkg) {
        map.TryGetValue(sid, out var c);
        map[sid] = new(
            IsUsable(c.DisplayName) ? c.DisplayName : IsUsable(d) ? d : c.DisplayName,
            HasText(c.Moniker) ? c.Moniker : m,
            HasText(c.PackageFullName) ? c.PackageFullName : pkg);
    }

    internal static bool IsSystemAppContainer(string name, string combinedMeta) {
        ReadOnlySpan<string> metaTokens = ["cw5n1h2txyewy", "cr.sb.", "Microsoft.Win32WebViewHost", "Windows.CBSPreview"];
        foreach (var tok in metaTokens) {
            if (combinedMeta.Contains(tok, IC)) return true;
        }
        var t = name.Trim();
        if (Guid.TryParse(t, out _)
            || t.StartsWith("S-1-15-2-", IC)
            || t.Contains("Chrome Sandbox", IC)
            || t.Contains("Edge Sandbox", IC))
            return true;
        ReadOnlySpan<string> exactNames = ["CapturePicker", "LockApp", "BioEnrollment", "NcsiUwpApp"];
        foreach (var ex in exactNames) {
            if (t.Equals(ex, IC)) return true;
        }
        return false;
    }

    internal static unsafe HashSet<string> QueryExemptSidsNative() {
        HashSet<string> set = new(ScIc);
        nint pSids = 0;
        uint count = 0;
        try {
            if (W32.NetworkIsolationGetAppContainerConfig(out count, out pSids) == 0 && pSids != 0 && count > 0) {
                for (var i = 0; i < count; i++) {
                    if (TryReadSid(((W32.SID_AND_ATTRIBUTES*)pSids)[i].Sid, out var s)) set.Add(s);
                }
            }
        } catch {
        } finally {
            if (pSids != 0) {
                var heap = W32.GetProcessHeap();
                var arr = (W32.SID_AND_ATTRIBUTES*)pSids;
                for (var i = 0; i < count; i++) {
                    if (arr[i].Sid != 0) W32.HeapFree(heap, 0, arr[i].Sid);
                }
                W32.HeapFree(heap, 0, pSids);
            }
        }
        return set;
    }
}

public sealed class ProcessDiscoveryService {
    private readonly Lock _gate = new();
    private List<RunningAppItem>? _cached;
    private long _cachedAt;

    public List<RunningAppItem> ListRunningApps(bool force = false) {
        lock (_gate) {
            var now = NowMs();
            if (!force && _cached != null && now - _cachedAt < 5_000) return [.. _cached];
            var rows = new List<RunningAppItem>(128);
            EnumProcs(new(ScIc), rows);
            rows.Sort(static (a, b) => ScIc.Compare(a.Name, b.Name));
            if (rows.Count > 400) rows.RemoveRange(400, rows.Count - 400);
            (_cached, _cachedAt) = (rows, now);
            return [.. rows];
        }
    }

    private static unsafe void EnumProcs(HashSet<string> seen, List<RunningAppItem> rows) {
        var snap = W32.CreateToolhelp32Snapshot(W32.TH32CS_SNAPPROCESS, 0);
        if (snap == 0 || snap == W32.INVALID_HANDLE_VALUE) return;
        try {
            var e = new W32.PROCESSENTRY32W { dwSize = (uint)Unsafe.SizeOf<W32.PROCESSENTRY32W>() };
            if (!W32.Process32FirstW(snap, ref e)) return;
            do {
                var span = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(e.szExeFile).Trim();
                if (span.IsEmpty || span.Length > 250 || ContainsControl(span)) continue;
                var raw = span.ToString();
                var exe = raw.EndsWith(".exe", IC) ? raw : raw + ".exe";
                if (seen.Add(exe)) rows.Add(new() { Name = GetFileNameWithoutExtension(exe), Executable = exe });
            } while (W32.Process32NextW(snap, ref e));
        } finally {
            W32.CloseHandle(snap);
        }
    }

    private static bool ContainsControl(ReadOnlySpan<char> s) {
        foreach (var c in s) {
            if (char.IsControl(c)) return true;
        }
        return false;
    }
}
