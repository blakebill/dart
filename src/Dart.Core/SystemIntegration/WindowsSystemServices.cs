using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Net.NetworkInformation;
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

namespace Dart.Core.SystemIntegration;

public static class AdminService
{
    private static readonly bool CachedIsAdmin = ComputeIsAdministrator();

    public static bool IsAdministrator() => CachedIsAdmin;

    private static bool ComputeIsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    internal static bool TryRunElevatedProcess(string fileName, string arguments, out int? exitCode, out bool userDeclinedUac, bool hidden = true, int? waitTimeoutMs = null)
    {
        exitCode = null;
        userDeclinedUac = false;
        try
        {
            using var proc = Process.Start(new ProcessStartInfo(fileName, arguments)
            {
                Verb = "runas",
                UseShellExecute = true,
                WindowStyle = hidden ? ProcessWindowStyle.Hidden : ProcessWindowStyle.Normal
            });
            if (proc == null) return false;
            if (waitTimeoutMs is int timeoutMs)
            {
                if (!proc.WaitForExit(timeoutMs)) return false;
                exitCode = proc.ExitCode;
            }
            return true;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            userDeclinedUac = true;
            return false;
        }
    }

    public static bool LaunchElevatedHandoff(bool hidden, string? customDataDir = null)
    {
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return false;

        var sb = new StringBuilder($"--wait-pid {Environment.ProcessId}");
        if (hidden) sb.Append(" --hidden");
        if (!string.IsNullOrWhiteSpace(customDataDir))
        {
            var full = Path.GetFullPath(customDataDir);
            if (full.EndsWith('\\')) full += "\\"; // Escape trailing backslash before closing quote
            sb.Append($" --data-dir \"{full}\"");
        }
        return TryRunElevatedProcess(exePath, sb.ToString(), out _, out _, hidden: hidden);
    }

    public static void WaitForPreviousInstanceIfRequested(string[] args)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--wait-pid", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(args[i + 1], out var pid) && pid > 0)
            {
                try { using var prev = Process.GetProcessById(pid); prev.WaitForExit(10_000); } catch { }
                break;
            }
        }
    }
}

public static partial class TunAdapterService
{
    [GeneratedRegex(@"sing-tun|wintun|mihomo|clash|meta|dart", RegexOptions.IgnoreCase)]
    private static partial Regex VirtualAdapterRegex();

    public static bool IsDartTunAdapter(NetworkInterface nic)
    {
        if (!VirtualAdapterRegex().IsMatch(nic.Description)) return false;
        if (string.Equals(nic.Name, AppConstants.TunDeviceName, StringComparison.OrdinalIgnoreCase) ||
            nic.Name.StartsWith(AppConstants.TunDeviceName + " ", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(nic.Name, AppConstants.TunDisplayName, StringComparison.OrdinalIgnoreCase) ||
            nic.Name.StartsWith(AppConstants.TunDisplayName + " ", StringComparison.OrdinalIgnoreCase))
            return true;
        return AppConstants.LegacyTunAdapterNames.Any(legacy => string.Equals(nic.Name, legacy, StringComparison.OrdinalIgnoreCase));
    }

    public static bool HasActiveTunInterface()
    {
        try { return NetworkInterface.GetAllNetworkInterfaces().Any(nic => nic.OperationalStatus == OperationalStatus.Up && IsDartTunAdapter(nic)); }
        catch { return false; }
    }

    /// <summary>Picks a conflict-free RFC 2544 TUN IPv4 /30 address and aligned Fake-IP /16 range.</summary>
    public static (string TunInet4Cidr, string FakeIpRange) ResolveAvailableTunSubnet()
    {
        var usedPrefixes = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || IsDartTunAdapter(nic)) continue;
                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
                    var b = ua.Address.GetAddressBytes();
                    if (b.Length == 4) { usedPrefixes.Add($"{b[0]}.{b[1]}.{b[2]}"); usedPrefixes.Add($"{b[0]}.{b[1]}"); }
                }
            }
        }
        catch { }

        if (!usedPrefixes.Contains("198.18.0") && !usedPrefixes.Contains("198.18")) return ("198.18.0.1/30", "198.18.0.1/16");
        if (!usedPrefixes.Contains("198.19.0") && !usedPrefixes.Contains("198.19")) return ("198.19.0.1/30", "198.19.0.1/16");
        foreach (var third in (ReadOnlySpan<int>)[4, 8, 16, 32, 64])
            if (!usedPrefixes.Contains($"198.19.{third}")) return ($"198.19.{third}.1/30", "198.19.0.1/16");
        return ("198.19.128.1/30", "198.19.0.1/16");
    }

    /// <summary>Computes the deterministic Wintun software device GUID generated by sing-tun: <c>MD5("wintun" + deviceName)</c>.</summary>
    public static Guid ComputeDeterministicWintunGuid(string deviceName) =>
        new(MD5.HashData(Encoding.UTF8.GetBytes("wintun" + deviceName)));

    /// <summary>Removes wedged/disconnected Dart-only Wintun device nodes during <c>DartTunService</c> install.</summary>
    public static async Task CleanupBrokenDartTunAdaptersAsync()
    {
        if (!AdminService.IsAdministrator()) return;
        try
        {
            var activeGuids = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up)
                .Select(n => n.Id?.Trim() ?? "")
                .Where(id => id.Length > 0)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var name in AppConstants.LegacyTunAdapterNames.Prepend(AppConstants.TunDeviceName).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var guidStr = "{" + ComputeDeterministicWintunGuid(name).ToString().ToUpperInvariant() + "}";
                if (activeGuids.Contains(guidStr)) continue;
                var instanceId = $@"SWD\Wintun\{guidStr}";
                using var enumKey = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{instanceId}", writable: false);
                if (enumKey != null) await RunToolWithCodeAsync("pnputil.exe", $"/remove-device \"{instanceId}\"", 5000).ConfigureAwait(false);
            }
        }
        catch { }
    }

    internal static async Task<(int ExitCode, string Output)> RunToolWithCodeAsync(string fileName, string arguments, int timeoutMs)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        using var proc = Process.Start(new ProcessStartInfo(fileName, arguments)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        });
        if (proc == null) return (-1, "");
        try
        {
            var outTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
            var errTask = proc.StandardError.ReadToEndAsync(cts.Token);
            await Task.WhenAll(outTask, errTask, proc.WaitForExitAsync(cts.Token)).ConfigureAwait(false);
            return (proc.ExitCode, outTask.Result);
        }
        catch (OperationCanceledException)
        {
            try { if (!proc.HasExited) proc.Kill(); } catch { }
            return (-1, "");
        }
    }
}

public static class AutoLaunchService
{
    internal const string RunSubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    internal const string RunValueName = "DartNetworkControl";

    public static async Task<bool> ApplyAsync(bool enable, bool silent, bool elevatedForTun, bool interactive)
    {
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath)) return false;

        if (!enable)
        {
            var regOk = RemoveRegistryRun();
            var taskOk = await DeleteScheduledTaskAsync(interactive).ConfigureAwait(false);
            return regOk && taskOk;
        }

        if (await TryRegisterScheduledTaskAsync(exePath, silent, elevatedForTun, interactive).ConfigureAwait(false))
        {
            RemoveRegistryRun();
            return true;
        }

        return !elevatedForTun && !await ScheduledTaskExistsAsync().ConfigureAwait(false) && SetRegistryRun(exePath, silent);
    }

    public static async Task ReconcileOnBootAsync(bool enable, bool silent, bool elevatedForTun)
    {
        try { await ApplyAsync(enable, silent, elevatedForTun, interactive: false).ConfigureAwait(false); } catch { }
    }

    public static string BuildTaskXml(string exePath, bool silent, bool elevated)
    {
        string rawUserId;
        try { using var identity = WindowsIdentity.GetCurrent(); rawUserId = identity.User?.Value ?? ""; }
        catch { rawUserId = ""; }
        if (string.IsNullOrWhiteSpace(rawUserId))
        {
            var domain = string.IsNullOrWhiteSpace(Environment.UserDomainName) ? Environment.MachineName : Environment.UserDomainName;
            rawUserId = $"{domain}\\{Environment.UserName}";
        }
        var userId = SecurityElement.Escape(rawUserId);
        var trimmedExe = exePath.Trim().Trim('"');
        var escapedExe = SecurityElement.Escape(trimmedExe.Contains(' ') ? $"\"{trimmedExe}\"" : trimmedExe);
        var runLevel = elevated ? "HighestAvailable" : "LeastPrivilege";
        var argsTag = silent ? "<Arguments>--hidden</Arguments>" : "";

        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <Triggers>
                <LogonTrigger>
                  <Enabled>true</Enabled>
                  <UserId>{userId}</UserId>
                </LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{userId}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>{runLevel}</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>false</AllowHardTerminate>
                <StartWhenAvailable>true</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <IdleSettings>
                  <StopOnIdleEnd>false</StopOnIdleEnd>
                  <RestartOnIdle>false</RestartOnIdle>
                </IdleSettings>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>false</Hidden>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>4</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{escapedExe}</Command>
                  {argsTag}
                </Exec>
              </Actions>
            </Task>
            """;
    }

    private static async Task<bool> TryRegisterScheduledTaskAsync(string exePath, bool silent, bool elevated, bool interactive)
    {
        if (await TaskMatchesCurrentAsync(exePath, silent, elevated).ConfigureAwait(false)) return true;
        if (elevated && !AdminService.IsAdministrator() && !interactive) return false;
        try
        {
            var xml = BuildTaskXml(exePath, silent, elevated);
            if (elevated && !AdminService.IsAdministrator()) return RunElevatedSchtasksRegister(xml);

            var hr = await Task.Run(() => TaskSchedulerCom.RegisterTask(AppConstants.AutoStartTaskName, xml)).ConfigureAwait(false);
            if (hr >= 0) return true;
            // Older Dart builds registered \Dart-AutoStart with HighestAvailable, causing E_ACCESSDENIED when unelevated
            return hr == Win32Native.E_ACCESSDENIED && interactive && !AdminService.IsAdministrator() && RunElevatedSchtasksRegister(xml);
        }
        catch { return false; }
    }

    /// <summary>Migrates any existing legacy <c>HighestAvailable</c> or stale-path <c>\Dart-AutoStart</c> task to <paramref name="exePath"/> with <c>LeastPrivilege</c>.</summary>
    public static void TryMigrateExistingTaskForInstalledExe(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return;
        try
        {
            if (!TryReadRegisteredTaskInfo(AppConstants.AutoStartTaskName, out var cmd, out var args, out var runLevel, out _)) return;
            if (string.Equals(cmd, exePath, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(runLevel, "LeastPrivilege", StringComparison.OrdinalIgnoreCase)) return;

            var updatedXml = BuildTaskXml(exePath, args.Contains("--hidden", StringComparison.OrdinalIgnoreCase), elevated: false);
            if (TaskSchedulerCom.RegisterTask(AppConstants.AutoStartTaskName, updatedXml) >= 0) RemoveRegistryRun();
        }
        catch { }
    }

    private static Task<bool> TaskMatchesCurrentAsync(string exePath, bool silent, bool elevated) =>
        Task.Run(() => TaskMatchesCurrent(AppConstants.AutoStartTaskName, exePath, silent, elevated));

    internal static bool TaskMatchesCurrent(string taskName, string exePath, bool silent, bool elevated)
    {
        try
        {
            if (!TryReadRegisteredTaskInfo(taskName, out var cmd, out var args, out var runLevel, out var enabled) || !enabled)
                return false;
            return string.Equals(cmd, exePath, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(args, silent ? "--hidden" : "", StringComparison.Ordinal) &&
                   string.Equals(runLevel, elevated ? "HighestAvailable" : "LeastPrivilege", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static bool TryReadRegisteredTaskInfo(string taskName, out string cmd, out string args, out string runLevel, out bool enabled)
    {
        cmd = args = runLevel = "";
        enabled = false;
        if (!TaskSchedulerCom.TryGetTaskXml(taskName, out var xmlText)) return false;

        var doc = XDocument.Parse(xmlText);
        var ns = doc.Root?.Name.Namespace ?? XNamespace.None;
        var triggerEnabled = doc.Descendants(ns + "LogonTrigger").Elements(ns + "Enabled").FirstOrDefault()?.Value;
        var settingsEnabled = doc.Descendants(ns + "Settings").Elements(ns + "Enabled").FirstOrDefault()?.Value;
        enabled = !string.Equals(triggerEnabled, "false", StringComparison.OrdinalIgnoreCase) &&
                  !string.Equals(settingsEnabled, "false", StringComparison.OrdinalIgnoreCase);
        cmd = doc.Descendants(ns + "Command").FirstOrDefault()?.Value?.Trim().Trim('"') ?? "";
        args = doc.Descendants(ns + "Arguments").FirstOrDefault()?.Value?.Trim() ?? "";
        var level = doc.Descendants(ns + "RunLevel").FirstOrDefault()?.Value?.Trim();
        runLevel = string.IsNullOrEmpty(level) ? "LeastPrivilege" : level;
        return true;
    }

    private static Task<bool> ScheduledTaskExistsAsync() =>
        Task.Run(() => TaskSchedulerCom.TaskExists(AppConstants.AutoStartTaskName));

    private static async Task<bool> DeleteScheduledTaskAsync(bool interactive)
    {
        var hr = await Task.Run(() => TaskSchedulerCom.DeleteTask(AppConstants.AutoStartTaskName)).ConfigureAwait(false);
        if (hr >= 0 || hr is Win32Native.HRESULT_FILE_NOT_FOUND or Win32Native.HRESULT_PATH_NOT_FOUND) return true;
        return hr == Win32Native.E_ACCESSDENIED && interactive && !AdminService.IsAdministrator() &&
               RunElevatedSchtasks($"/delete /tn \"{AppConstants.AutoStartTaskName}\" /f");
    }

    private static bool RunElevatedSchtasksRegister(string xml)
    {
        var tempXml = Path.Combine(Path.GetTempPath(), $"dart-autostart-{Environment.ProcessId}-{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(tempXml, xml, new UnicodeEncoding(bigEndian: false, byteOrderMark: true));
            return RunElevatedSchtasks($"/create /tn \"{AppConstants.AutoStartTaskName}\" /xml \"{tempXml}\" /f");
        }
        catch { return false; }
        finally { FileUtils.TryDelete(tempXml); }
    }

    private static bool RunElevatedSchtasks(string args)
    {
        try { return AdminService.TryRunElevatedProcess("schtasks.exe", args, out var exitCode, out _, waitTimeoutMs: 10_000) && exitCode == 0; }
        catch { return false; }
    }

    private static bool SetRegistryRun(string exePath, bool silent)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunSubKey, writable: true)
                ?? Registry.CurrentUser.CreateSubKey(RunSubKey, writable: true);
            key.SetValue(RunValueName, silent ? $"\"{exePath}\" --hidden" : $"\"{exePath}\"", RegistryValueKind.String);
            return true;
        }
        catch { return false; }
    }

    private static bool RemoveRegistryRun()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunSubKey, writable: true);
            key?.DeleteValue(RunValueName, throwOnMissingValue: false);
            return true;
        }
        catch { return false; }
    }
}

public sealed partial class UwpLoopbackService
{
    private const string MappingsSubKey = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppContainer\Mappings";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private List<UwpAppItem>? _cached;
    private long _cachedAt;

    [GeneratedRegex(@"^S-1-15-2-[0-9-]+$", RegexOptions.IgnoreCase)]
    internal static partial Regex ValidSidRegex();

    public static string DeriveSidFromFamilyName(string packageFamilyName)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.Unicode.GetBytes(packageFamilyName.Trim().ToLowerInvariant()), hash);
        var parts = new uint[7];
        for (var i = 0; i < 7; i++) parts[i] = BinaryPrimitives.ReadUInt32LittleEndian(hash.Slice(i * 4, 4));
        return "S-1-15-2-" + string.Join('-', parts);
    }

    public async Task<List<UwpAppItem>> ListAppsAsync(bool force = false)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (!force && _cached != null && now - _cachedAt < 300_000) return _cached.Select(CloneItem).ToList();

            var merged = new Dictionary<string, (string? DisplayName, string? Moniker, string? PackageFullName)>(StringComparer.OrdinalIgnoreCase);
            EnumerateFirewallContainers(merged);
            EnumerateRegistryMappings(merged);

            var exemptSet = QueryExemptSidsNative();
            foreach (var sid in exemptSet) merged.TryAdd(sid, (null, null, null));

            var items = new List<UwpAppItem>(merged.Count);
            foreach (var (sid, meta) in merged)
            {
                var display = IsUsableDisplayName(meta.DisplayName) ? meta.DisplayName!.Trim() : null;
                var fallbackPkg = (meta.PackageFullName ?? meta.Moniker ?? "").Split('_')[0];
                var name = !string.IsNullOrEmpty(display) ? display : (!string.IsNullOrEmpty(fallbackPkg) ? fallbackPkg : sid);
                items.Add(new UwpAppItem
                {
                    Sid = sid,
                    Name = name,
                    Moniker = meta.Moniker,
                    PackageFullName = meta.PackageFullName,
                    IsSystem = IsSystemAppContainer(name, $"{meta.Moniker} {meta.PackageFullName}"),
                    Exempt = exemptSet.Contains(sid)
                });
            }

            foreach (var dupGroup in items.GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
                foreach (var item in dupGroup)
                {
                    var tail = item.PackageFullName ?? item.Moniker ?? ("…" + item.Sid.Split('-').LastOrDefault());
                    if (tail.Length > 48) tail = tail[..47] + "…";
                    item.Name = $"{item.Name} ({tail})";
                }

            items.Sort((a, b) => StringComparer.CurrentCultureIgnoreCase.Compare(a.Name, b.Name));
            _cached = items;
            _cachedAt = now;
            return items.Select(CloneItem).ToList();
        }
        finally { _gate.Release(); }
    }

    public async Task ApplyExemptionsAsync(IEnumerable<string> sids)
    {
        var parsed = ParseValidAppContainerSids(sids);
        var validNext = parsed.Select(x => x.Sid).ToList();

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (QueryExemptSidsNative().SetEquals(validNext)) return;
            try { await Task.Run(() => ApplyExemptionsNative(parsed)).ConfigureAwait(false); }
            finally { _cached = null; }
        }
        finally { _gate.Release(); }
    }

    internal static List<(string Sid, byte[] BinarySid)> ParseValidAppContainerSids(IEnumerable<string> sids)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<(string Sid, byte[] BinarySid)>();
        foreach (var raw in sids)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var trimmed = raw.Trim();
            if (!ValidSidRegex().IsMatch(trimmed) || !seen.Add(trimmed)) continue;
            try
            {
                var sid = new SecurityIdentifier(trimmed);
                if (!string.Equals(sid.Value, trimmed, StringComparison.OrdinalIgnoreCase)) continue;
                var bytes = new byte[sid.BinaryLength];
                sid.GetBinaryForm(bytes, 0);
                result.Add((sid.Value, bytes));
            }
            catch { }
        }
        return result;
    }

    private static unsafe void ApplyExemptionsNative(IReadOnlyList<(string Sid, byte[] BinarySid)> entries)
    {
        if (entries.Count == 0)
        {
            var clearRes = Win32Native.NetworkIsolationSetAppContainerConfig(0, 0);
            if (clearRes != 0) throw new Win32Exception((int)clearRes, $"NetworkIsolationSetAppContainerConfig failed with error {clearRes}.");
            return;
        }

        nint arrayPtr = 0;
        var sidPtrs = new List<nint>(entries.Count);
        try
        {
            arrayPtr = Marshal.AllocHGlobal(entries.Count * sizeof(Win32Native.SID_AND_ATTRIBUTES));
            var arr = (Win32Native.SID_AND_ATTRIBUTES*)arrayPtr;
            for (var i = 0; i < entries.Count; i++)
            {
                var bin = entries[i].BinarySid;
                var sidPtr = Marshal.AllocHGlobal(bin.Length);
                sidPtrs.Add(sidPtr);
                Marshal.Copy(bin, 0, sidPtr, bin.Length);
                arr[i] = new Win32Native.SID_AND_ATTRIBUTES { Sid = sidPtr, Attributes = 0 };
            }
            var res = Win32Native.NetworkIsolationSetAppContainerConfig((uint)entries.Count, arrayPtr);
            if (res != 0) throw new Win32Exception((int)res, $"NetworkIsolationSetAppContainerConfig failed with error {res}.");
        }
        finally
        {
            foreach (var ptr in sidPtrs) Marshal.FreeHGlobal(ptr);
            if (arrayPtr != 0) Marshal.FreeHGlobal(arrayPtr);
        }
    }

    public void TrimCache()
    {
        if (!_gate.Wait(0)) return;
        try { _cached = null; }
        finally { _gate.Release(); }
    }

    private static unsafe void EnumerateFirewallContainers(Dictionary<string, (string? DisplayName, string? Moniker, string? PackageFullName)> map)
    {
        nint pContainers = 0;
        try
        {
            // Pass flags = 0 (do NOT pass NETISO_FLAG_FORCE_COMPUTE_BINARIES, which walks all disk binaries across 300+ packages and stalls 1-2.5s)
            var res = Win32Native.NetworkIsolationEnumAppContainers(0, out var count, out pContainers);
            if (res != 0 || pContainers == 0 || count == 0) return;

            var stride = Unsafe.SizeOf<Win32Native.INET_FIREWALL_APP_CONTAINER>();
            for (var i = 0; i < count; i++)
            {
                var ac = Unsafe.ReadUnaligned<Win32Native.INET_FIREWALL_APP_CONTAINER>((void*)(pContainers + i * stride));
                if (ac.appContainerSid == 0) continue;
                string sid;
                try { sid = new SecurityIdentifier(ac.appContainerSid).Value; } catch { continue; }
                if (!ValidSidRegex().IsMatch(sid)) continue;

                MergeContainer(map, sid,
                    ac.displayName != 0 ? Marshal.PtrToStringUni(ac.displayName) : null,
                    ac.appContainerName != 0 ? Marshal.PtrToStringUni(ac.appContainerName) : null,
                    ac.packageFullName != 0 ? Marshal.PtrToStringUni(ac.packageFullName) : null);
            }
        }
        catch { }
        finally { if (pContainers != 0) Win32Native.NetworkIsolationFreeAppContainers(pContainers); }
    }

    private static void EnumerateRegistryMappings(Dictionary<string, (string? DisplayName, string? Moniker, string? PackageFullName)> map)
    {
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(MappingsSubKey, writable: false);
            if (root == null) return;
            foreach (var subName in root.GetSubKeyNames())
            {
                if (!ValidSidRegex().IsMatch(subName)) continue;
                using var sub = root.OpenSubKey(subName, writable: false);
                if (sub != null) MergeContainer(map, subName, sub.GetValue("DisplayName") as string, sub.GetValue("Moniker") as string, null);
            }
        }
        catch { }
    }

    private static void MergeContainer(Dictionary<string, (string? DisplayName, string? Moniker, string? PackageFullName)> map, string sid, string? display, string? moniker, string? pkgFull)
    {
        map.TryGetValue(sid, out var cur);
        map[sid] = (
            IsUsableDisplayName(cur.DisplayName) ? cur.DisplayName : (IsUsableDisplayName(display) ? display : cur.DisplayName),
            !string.IsNullOrWhiteSpace(cur.Moniker) ? cur.Moniker : moniker,
            !string.IsNullOrWhiteSpace(cur.PackageFullName) ? cur.PackageFullName : pkgFull);
    }

    private static bool IsUsableDisplayName(string? s) =>
        !string.IsNullOrWhiteSpace(s) && !s.TrimStart().StartsWith('@') && !s.TrimStart().StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase);

    internal static bool IsSystemAppContainer(string name, string combinedMeta)
    {
        if (combinedMeta.Contains("cw5n1h2txyewy", StringComparison.OrdinalIgnoreCase) ||
            combinedMeta.Contains("cr.sb.", StringComparison.OrdinalIgnoreCase) ||
            combinedMeta.Contains("Microsoft.Win32WebViewHost", StringComparison.OrdinalIgnoreCase) ||
            combinedMeta.Contains("Windows.CBSPreview", StringComparison.OrdinalIgnoreCase))
            return true;

        var trimmed = name.Trim();
        return Guid.TryParse(trimmed, out _) ||
               trimmed.StartsWith("S-1-15-2-", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Contains("Chrome Sandbox", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Contains("Edge Sandbox", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Equals("CapturePicker", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Equals("LockApp", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Equals("BioEnrollment", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Equals("NcsiUwpApp", StringComparison.OrdinalIgnoreCase);
    }

    internal static unsafe HashSet<string> QueryExemptSidsNative()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        nint pSids = 0;
        uint count = 0;
        try
        {
            if (Win32Native.NetworkIsolationGetAppContainerConfig(out count, out pSids) == 0 && pSids != 0 && count > 0)
            {
                var arr = (Win32Native.SID_AND_ATTRIBUTES*)pSids;
                for (var i = 0; i < count; i++)
                {
                    if (arr[i].Sid == 0) continue;
                    try
                    {
                        var sidStr = new SecurityIdentifier(arr[i].Sid).Value;
                        if (ValidSidRegex().IsMatch(sidStr)) set.Add(sidStr);
                    }
                    catch { }
                }
            }
        }
        catch { }
        finally
        {
            if (pSids != 0)
            {
                var heap = Win32Native.GetProcessHeap();
                var arr = (Win32Native.SID_AND_ATTRIBUTES*)pSids;
                for (var i = 0; i < count; i++)
                    if (arr[i].Sid != 0) Win32Native.HeapFree(heap, 0, arr[i].Sid);
                Win32Native.HeapFree(heap, 0, pSids);
            }
        }
        return set;
    }

    private static UwpAppItem CloneItem(UwpAppItem x) => new() { Sid = x.Sid, Name = x.Name, Moniker = x.Moniker, PackageFullName = x.PackageFullName, IsSystem = x.IsSystem, Exempt = x.Exempt };
}

public sealed class ProcessDiscoveryService
{
    private readonly Lock _gate = new();
    private List<RunningAppItem>? _cached;
    private long _cachedAt;

    public List<RunningAppItem> ListRunningApps(bool force = false)
    {
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (!force && _cached != null && now - _cachedAt < 5_000) return [.. _cached];

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var rows = new List<RunningAppItem>(128);
            EnumerateToolhelpProcessNames(seen, rows);

            rows.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
            if (rows.Count > 400) rows.RemoveRange(400, rows.Count - 400);
            _cached = rows;
            _cachedAt = now;
            return [.. rows];
        }
    }

    private static unsafe void EnumerateToolhelpProcessNames(HashSet<string> seen, List<RunningAppItem> rows)
    {
        var snap = Win32Native.CreateToolhelp32Snapshot(Win32Native.TH32CS_SNAPPROCESS, 0);
        if (snap == 0 || snap == Win32Native.INVALID_HANDLE_VALUE) return;
        try
        {
            var entry = new Win32Native.PROCESSENTRY32W { dwSize = (uint)Unsafe.SizeOf<Win32Native.PROCESSENTRY32W>() };
            if (!Win32Native.Process32FirstW(snap, ref entry)) return;

            do
            {
                var nameSpan = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(entry.szExeFile).Trim();
                if (nameSpan.IsEmpty || nameSpan.Length > 250) continue;
                var hasControl = false;
                foreach (var ch in nameSpan) if (char.IsControl(ch)) { hasControl = true; break; }
                if (hasControl) continue;

                var rawName = nameSpan.ToString();
                var exe = rawName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? rawName : rawName + ".exe";
                if (!seen.Add(exe)) continue;
                rows.Add(new RunningAppItem { Name = Path.GetFileNameWithoutExtension(exe), Executable = exe });
            }
            while (Win32Native.Process32NextW(snap, ref entry));
        }
        finally { Win32Native.CloseHandle(snap); }
    }
}
