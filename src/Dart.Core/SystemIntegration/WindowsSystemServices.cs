using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Net.NetworkInformation;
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
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static bool LaunchElevatedHandoff(bool hidden, string? customDataDir = null)
    {
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            return false;

        var sb = new StringBuilder($"--wait-pid {Environment.ProcessId}");
        if (hidden)
            sb.Append(" --hidden");
        if (!string.IsNullOrWhiteSpace(customDataDir))
        {
            var full = Path.GetFullPath(customDataDir);
            // Preserve root backslash (e.g. D:\) and escape trailing backslash before closing quote
            if (full.EndsWith('\\'))
                full += "\\";
            sb.Append($" --data-dir \"{full}\"");
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = sb.ToString(),
                Verb = "runas",
                UseShellExecute = true,
                WindowStyle = hidden ? ProcessWindowStyle.Hidden : ProcessWindowStyle.Normal
            };
            using var proc = Process.Start(psi);
            return proc != null;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // User declined UAC prompt
            return false;
        }
    }

    public static void WaitForPreviousInstanceIfRequested(string[] args)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--wait-pid", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(args[i + 1], out var pid) && pid > 0)
            {
                try
                {
                    using var prev = Process.GetProcessById(pid);
                    prev.WaitForExit(10_000);
                }
                catch
                {
                    // Previous instance already exited
                }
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
        if (!VirtualAdapterRegex().IsMatch(nic.Description))
            return false;
        if (string.Equals(nic.Name, AppConstants.TunDeviceName, StringComparison.OrdinalIgnoreCase) ||
            nic.Name.StartsWith(AppConstants.TunDeviceName + " ", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(nic.Name, AppConstants.TunDisplayName, StringComparison.OrdinalIgnoreCase) ||
            nic.Name.StartsWith(AppConstants.TunDisplayName + " ", StringComparison.OrdinalIgnoreCase))
            return true;
        foreach (var legacy in AppConstants.LegacyTunAdapterNames)
        {
            if (string.Equals(nic.Name, legacy, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static bool HasActiveTunInterface()
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (IsDartTunAdapter(nic))
                    return true;
            }
        }
        catch
        {
            // Ignore enumeration failure
        }
        return false;
    }

    /// <summary>
    /// Picks a conflict-free RFC 2544 TUN IPv4 /30 address and aligned Fake-IP /16 range.
    /// Avoids colliding with another active VPN/Wintun adapter already holding 198.18.0.1/30.
    /// </summary>
    public static (string TunInet4Cidr, string FakeIpRange) ResolveAvailableTunSubnet()
    {
        var usedPrefixes = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (IsDartTunAdapter(nic)) continue;
                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
                    var b = ua.Address.GetAddressBytes();
                    if (b.Length == 4)
                    {
                        usedPrefixes.Add($"{b[0]}.{b[1]}.{b[2]}");
                        usedPrefixes.Add($"{b[0]}.{b[1]}");
                    }
                }
            }
        }
        catch { }

        if (!usedPrefixes.Contains("198.18.0") && !usedPrefixes.Contains("198.18"))
            return ("198.18.0.1/30", "198.18.0.1/16");

        if (!usedPrefixes.Contains("198.19.0") && !usedPrefixes.Contains("198.19"))
            return ("198.19.0.1/30", "198.19.0.1/16");

        foreach (var third in new[] { 4, 8, 16, 32, 64 })
        {
            if (!usedPrefixes.Contains($"198.19.{third}"))
                return ($"198.19.{third}.1/30", "198.19.0.1/16");
        }
        return ("198.19.128.1/30", "198.19.0.1/16");
    }

    /// <summary>
    /// Computes the deterministic Wintun software device GUID generated by sing-tun:
    /// <c>MD5("wintun" + deviceName)</c>.
    /// </summary>
    public static Guid ComputeDeterministicWintunGuid(string deviceName)
    {
        var hash = MD5.HashData(Encoding.UTF8.GetBytes("wintun" + deviceName));
        return new Guid(hash);
    }

    /// <summary>
    /// One-time cleanup called during <c>DartTunService</c> installation to remove any previously
    /// wedged/disconnected Dart-only Wintun device nodes (e.g. Problem 0x1F from earlier user-Admin runs).
    /// Strictly targets Dart's deterministic GUIDs and never touches FlClash/WireGuard/Tailscale adapters.
    /// </summary>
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

            var dartNames = new List<string> { AppConstants.TunDeviceName };
            dartNames.AddRange(AppConstants.LegacyTunAdapterNames);

            foreach (var name in dartNames.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var guidStr = "{" + ComputeDeterministicWintunGuid(name).ToString().ToUpperInvariant() + "}";
                if (activeGuids.Contains(guidStr))
                    continue;

                var instanceId = $@"SWD\Wintun\{guidStr}";
                using var enumKey = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{instanceId}", writable: false);
                if (enumKey != null)
                {
                    await RunToolWithCodeAsync("pnputil.exe", $"/remove-device \"{instanceId}\"", 5000).ConfigureAwait(false);
                }
            }
        }
        catch
        {
            // Non-fatal
        }
    }

    public static async Task CleanupStaleAdaptersAsync()
    {
        if (!AdminService.IsAdministrator()) return;
        try
        {
            // Scope cleanup strictly to Dart's own Wintun adapter(s) by exact NetCfgInstanceId -> PnP DeviceInstanceId.
            // Never match generic "Wintun Userspace Tunnel" descriptions (which would delete WireGuard/Tailscale adapters).
            var nics = NetworkInterface.GetAllNetworkInterfaces()
                .Where(IsDartTunAdapter)
                .ToList();

            if (nics.Count == 0) return;

            var targetGuids = nics
                .Select(n => n.Id?.Trim() ?? "")
                .Where(id => id.Length > 0)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var instanceIds = ResolveAdapterDeviceInstanceIds(targetGuids);
            foreach (var instanceId in instanceIds)
            {
                await RunToolWithCodeAsync("pnputil.exe", $"/remove-device \"{instanceId}\"", 5000).ConfigureAwait(false);
            }
        }
        catch
        {
            // Non-fatal
        }
    }

    private static List<string> ResolveAdapterDeviceInstanceIds(HashSet<string> targetNetCfgGuids)
    {
        var result = new List<string>();
        if (targetNetCfgGuids.Count == 0) return result;
        const string NetClassKey = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}";
        try
        {
            using var classKey = Registry.LocalMachine.OpenSubKey(NetClassKey, writable: false);
            if (classKey == null) return result;
            foreach (var subName in classKey.GetSubKeyNames())
            {
                using var sub = classKey.OpenSubKey(subName, writable: false);
                if (sub == null) continue;
                var netCfgId = sub.GetValue("NetCfgInstanceId") as string;
                if (string.IsNullOrWhiteSpace(netCfgId) || !targetNetCfgGuids.Contains(netCfgId.Trim()))
                    continue;
                var devId = sub.GetValue("DeviceInstanceID") as string;
                if (!string.IsNullOrWhiteSpace(devId) &&
                    (devId.StartsWith(@"SWD\", StringComparison.OrdinalIgnoreCase) ||
                     devId.StartsWith(@"ROOT\", StringComparison.OrdinalIgnoreCase)))
                {
                    result.Add(devId.Trim());
                }
            }
        }
        catch { }
        return result;
    }

    public static async Task RenameAdapterDisplayAsync(CancellationToken ct = default)
    {
        if (!AdminService.IsAdministrator()) return;
        if (string.Equals(AppConstants.TunDeviceName, AppConstants.TunDisplayName, StringComparison.OrdinalIgnoreCase))
            return;
        for (var attempt = 0; attempt < 12 && !ct.IsCancellationRequested; attempt++)
        {
            try
            {
                var nics = NetworkInterface.GetAllNetworkInterfaces();
                if (nics.Any(n => string.Equals(n.Name, AppConstants.TunDisplayName, StringComparison.OrdinalIgnoreCase)))
                    return;

                var dartNic = nics.FirstOrDefault(n =>
                    string.Equals(n.Name, AppConstants.TunDeviceName, StringComparison.OrdinalIgnoreCase) &&
                    VirtualAdapterRegex().IsMatch(n.Description));

                if (dartNic != null)
                {
                    await RunToolWithCodeAsync("netsh.exe",
                        $"interface set interface name=\"{AppConstants.TunDeviceName}\" newname=\"{AppConstants.TunDisplayName}\"",
                        4000).ConfigureAwait(false);
                    return;
                }
            }
            catch
            {
                // Retry
            }
            await Task.Delay(250, ct).ConfigureAwait(false);
        }
    }

    internal static async Task<string> RunToolAsync(string fileName, string arguments, int timeoutMs)
    {
        var (_, output) = await RunToolWithCodeAsync(fileName, arguments, timeoutMs).ConfigureAwait(false);
        return output;
    }

    internal static async Task<(int ExitCode, string Output)> RunToolWithCodeAsync(string fileName, string arguments, int timeoutMs)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var proc = Process.Start(psi);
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
    private const string RunSubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "DartNetworkControl";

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

        if (!elevatedForTun && !await ScheduledTaskExistsAsync().ConfigureAwait(false))
        {
            return SetRegistryRun(exePath, silent);
        }

        return false;
    }

    public static async Task ReconcileOnBootAsync(bool enable, bool silent, bool elevatedForTun)
    {
        try
        {
            await ApplyAsync(enable, silent, elevatedForTun, interactive: false).ConfigureAwait(false);
        }
        catch
        {
            // Non-interactive boot reconciliation never blocks startup
        }
    }

    public static string BuildTaskXml(string exePath, bool silent, bool elevated)
    {
        string rawUserId;
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            rawUserId = identity.User?.Value ?? "";
        }
        catch
        {
            rawUserId = "";
        }
        if (string.IsNullOrWhiteSpace(rawUserId))
        {
            var domain = Environment.UserDomainName;
            if (string.IsNullOrWhiteSpace(domain)) domain = Environment.MachineName;
            rawUserId = $"{domain}\\{Environment.UserName}";
        }
        var userId = SecurityElement.Escape(rawUserId);
        var trimmedExe = exePath.Trim().Trim('"');
        var cmdText = trimmedExe.Contains(' ') ? $"\"{trimmedExe}\"" : trimmedExe;
        var escapedExe = SecurityElement.Escape(cmdText);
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
        if (await TaskMatchesCurrentAsync(exePath, silent, elevated).ConfigureAwait(false))
            return true;

        if (elevated && !AdminService.IsAdministrator() && !interactive)
            return false;

        try
        {
            var xml = BuildTaskXml(exePath, silent, elevated);

            if (elevated && !AdminService.IsAdministrator())
                return RunElevatedSchtasksRegister(xml);

            // Fast native Task Scheduler 2.0 COM path (in-process, zero child processes, zero temp files)
            var hr = await Task.Run(() => TaskSchedulerCom.RegisterTask(AppConstants.AutoStartTaskName, xml)).ConfigureAwait(false);
            if (hr >= 0)
                return true;

            // If an older Dart build registered \Dart-AutoStart with HighestAvailable, unelevated
            // registration returns E_ACCESSDENIED; elevate once when user interactively toggles.
            if (hr == Win32Native.E_ACCESSDENIED && interactive && !AdminService.IsAdministrator())
                return RunElevatedSchtasksRegister(xml);
            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Called while elevated (e.g. during one-time DartTunService installation) to migrate any existing
    /// legacy <c>HighestAvailable</c> or stale-path <c>\Dart-AutoStart</c> task to <paramref name="exePath"/>
    /// with <c>LeastPrivilege</c>. Does nothing if the task does not exist.
    /// </summary>
    public static void TryMigrateExistingTaskForInstalledExe(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return;
        try
        {
            if (!TaskSchedulerCom.TryGetTaskXml(AppConstants.AutoStartTaskName, out var xmlText))
                return;

            var doc = XDocument.Parse(xmlText);
            var ns = doc.Root?.Name.Namespace ?? XNamespace.None;
            var cmd = doc.Descendants(ns + "Command").FirstOrDefault()?.Value?.Trim().Trim('"') ?? "";
            var args = doc.Descendants(ns + "Arguments").FirstOrDefault()?.Value?.Trim() ?? "";
            var runLevel = doc.Descendants(ns + "RunLevel").FirstOrDefault()?.Value?.Trim();
            if (string.IsNullOrEmpty(runLevel)) runLevel = "LeastPrivilege";
            var silent = args.Contains("--hidden", StringComparison.OrdinalIgnoreCase);

            if (string.Equals(cmd, exePath, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(runLevel, "LeastPrivilege", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var updatedXml = BuildTaskXml(exePath, silent, elevated: false);
            if (TaskSchedulerCom.RegisterTask(AppConstants.AutoStartTaskName, updatedXml) >= 0)
                RemoveRegistryRun();
        }
        catch { }
    }

    private static Task<bool> TaskMatchesCurrentAsync(string exePath, bool silent, bool elevated) =>
        Task.Run(() => TaskMatchesCurrent(AppConstants.AutoStartTaskName, exePath, silent, elevated));

    internal static bool TaskMatchesCurrent(string taskName, string exePath, bool silent, bool elevated)
    {
        try
        {
            if (!TaskSchedulerCom.TryGetTaskXml(taskName, out var xmlText))
                return false;

            var doc = XDocument.Parse(xmlText);
            var ns = doc.Root?.Name.Namespace ?? XNamespace.None;
            var triggerEnabled = doc.Descendants(ns + "LogonTrigger").Elements(ns + "Enabled").FirstOrDefault()?.Value;
            if (string.Equals(triggerEnabled, "false", StringComparison.OrdinalIgnoreCase)) return false;
            var settingsEnabled = doc.Descendants(ns + "Settings").Elements(ns + "Enabled").FirstOrDefault()?.Value;
            if (string.Equals(settingsEnabled, "false", StringComparison.OrdinalIgnoreCase)) return false;

            var cmd = doc.Descendants(ns + "Command").FirstOrDefault()?.Value?.Trim().Trim('"') ?? "";
            if (!string.Equals(cmd, exePath, StringComparison.OrdinalIgnoreCase)) return false;

            var args = doc.Descendants(ns + "Arguments").FirstOrDefault()?.Value?.Trim() ?? "";
            var expectedArgs = silent ? "--hidden" : "";
            if (!string.Equals(args, expectedArgs, StringComparison.Ordinal)) return false;

            var runLevel = doc.Descendants(ns + "RunLevel").FirstOrDefault()?.Value?.Trim();
            if (string.IsNullOrEmpty(runLevel)) runLevel = "LeastPrivilege";
            var expectedLevel = elevated ? "HighestAvailable" : "LeastPrivilege";
            return string.Equals(runLevel, expectedLevel, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static Task<bool> ScheduledTaskExistsAsync() =>
        Task.Run(() => TaskSchedulerCom.TaskExists(AppConstants.AutoStartTaskName));

    private static async Task<bool> DeleteScheduledTaskAsync(bool interactive)
    {
        var hr = await Task.Run(() => TaskSchedulerCom.DeleteTask(AppConstants.AutoStartTaskName)).ConfigureAwait(false);
        if (hr >= 0 || hr is Win32Native.HRESULT_FILE_NOT_FOUND or Win32Native.HRESULT_PATH_NOT_FOUND)
            return true;

        if (hr == Win32Native.E_ACCESSDENIED && interactive && !AdminService.IsAdministrator())
            return RunElevatedSchtasks($"/delete /tn \"{AppConstants.AutoStartTaskName}\" /f");

        return false;
    }

    private static bool RunElevatedSchtasksRegister(string xml)
    {
        var tempXml = Path.Combine(Path.GetTempPath(), $"dart-autostart-{Environment.ProcessId}-{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(tempXml, xml, new UnicodeEncoding(bigEndian: false, byteOrderMark: true));
            return RunElevatedSchtasks($"/create /tn \"{AppConstants.AutoStartTaskName}\" /xml \"{tempXml}\" /f");
        }
        catch
        {
            return false;
        }
        finally
        {
            FileUtils.TryDelete(tempXml);
        }
    }

    private static bool RunElevatedSchtasks(string args)
    {
        try
        {
            var psi = new ProcessStartInfo("schtasks.exe", args)
            {
                Verb = "runas",
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using var proc = Process.Start(psi);
            if (proc == null) return false;
            if (!proc.WaitForExit(10_000))
                return false;
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool SetRegistryRun(string exePath, bool silent)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunSubKey, writable: true)
                ?? Registry.CurrentUser.CreateSubKey(RunSubKey, writable: true);
            var val = silent ? $"\"{exePath}\" --hidden" : $"\"{exePath}\"";
            key.SetValue(RunValueName, val, RegistryValueKind.String);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool RemoveRegistryRun()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunSubKey, writable: true);
            key?.DeleteValue(RunValueName, throwOnMissingValue: false);
            return true;
        }
        catch
        {
            return false;
        }
    }
}

public sealed partial class UwpLoopbackService
{
    private const string MappingsSubKey = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppContainer\Mappings";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private List<UwpAppItem>? _cached;
    private long _cachedAt;

    [GeneratedRegex(@"^S-1-15-2-[0-9-]+$", RegexOptions.IgnoreCase)]
    private static partial Regex ValidSidRegex();

    public static string DeriveSidFromFamilyName(string packageFamilyName)
    {
        var lower = packageFamilyName.Trim().ToLowerInvariant();
        var bytes = Encoding.Unicode.GetBytes(lower);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(bytes, hash);

        var parts = new uint[7];
        for (var i = 0; i < 7; i++)
            parts[i] = BinaryPrimitives.ReadUInt32LittleEndian(hash.Slice(i * 4, 4));
        return "S-1-15-2-" + string.Join('-', parts);
    }

    public async Task<List<UwpAppItem>> ListAppsAsync(bool force = false)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (!force && _cached != null && now - _cachedAt < 300_000)
                return _cached.Select(CloneItem).ToList();

            var merged = new Dictionary<string, (string? DisplayName, string? Moniker, string? PackageFullName)>(StringComparer.OrdinalIgnoreCase);

            // Source 1: FirewallAPI NetworkIsolationEnumAppContainers
            EnumerateFirewallContainers(merged);

            // Source 2: HKCU AppContainer Mappings
            EnumerateRegistryMappings(merged);

            // Source 3: Currently exempted SIDs via FirewallAPI NetworkIsolationGetAppContainerConfig
            var exemptSet = QueryExemptSidsNative();
            foreach (var sid in exemptSet)
            {
                if (!merged.ContainsKey(sid))
                    merged[sid] = (null, null, null);
            }

            var items = new List<UwpAppItem>(merged.Count);
            foreach (var (sid, meta) in merged)
            {
                var display = IsUsableDisplayName(meta.DisplayName) ? meta.DisplayName!.Trim() : null;
                var fallbackPkg = (meta.PackageFullName ?? meta.Moniker ?? "").Split('_')[0];
                var name = !string.IsNullOrEmpty(display)
                    ? display
                    : (!string.IsNullOrEmpty(fallbackPkg) ? fallbackPkg : sid);

                var combinedMeta = $"{meta.Moniker} {meta.PackageFullName}";
                var isSystem = IsSystemAppContainer(name, combinedMeta);

                items.Add(new UwpAppItem
                {
                    Sid = sid,
                    Name = name,
                    Moniker = meta.Moniker,
                    PackageFullName = meta.PackageFullName,
                    IsSystem = isSystem,
                    Exempt = exemptSet.Contains(sid)
                });
            }

            // Disambiguate duplicate names
            foreach (var dupGroup in items.GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            {
                foreach (var item in dupGroup)
                {
                    var tail = item.PackageFullName ?? item.Moniker ?? ("…" + item.Sid.Split('-').LastOrDefault());
                    if (tail.Length > 48) tail = tail[..47] + "…";
                    item.Name = $"{item.Name} ({tail})";
                }
            }

            items.Sort((a, b) => StringComparer.CurrentCultureIgnoreCase.Compare(a.Name, b.Name));
            _cached = items;
            _cachedAt = now;
            return items.Select(CloneItem).ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ApplyExemptionsAsync(IEnumerable<string> sids)
    {
        var parsed = ParseValidAppContainerSids(sids);
        var validNext = parsed.Select(x => x.Sid).ToList();

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var previous = QueryExemptSidsNative();
            if (previous.SetEquals(validNext)) return;

            try
            {
                await Task.Run(() => ApplyExemptionsNative(parsed)).ConfigureAwait(false);
            }
            finally
            {
                _cached = null;
            }
        }
        finally
        {
            _gate.Release();
        }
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
                if (!string.Equals(sid.Value, trimmed, StringComparison.OrdinalIgnoreCase))
                    continue;
                var bytes = new byte[sid.BinaryLength];
                sid.GetBinaryForm(bytes, 0);
                result.Add((sid.Value, bytes));
            }
            catch
            {
                // Skip malformed SID (e.g. sub-authority overflow)
            }
        }
        return result;
    }

    private static unsafe void ApplyExemptionsNative(IReadOnlyList<(string Sid, byte[] BinarySid)> entries)
    {
        if (entries.Count == 0)
        {
            var clearRes = Win32Native.NetworkIsolationSetAppContainerConfig(0, 0);
            if (clearRes != 0)
                throw new Win32Exception((int)clearRes, $"NetworkIsolationSetAppContainerConfig failed with error {clearRes}.");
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
                arr[i] = new Win32Native.SID_AND_ATTRIBUTES
                {
                    Sid = sidPtr,
                    Attributes = 0
                };
            }

            var res = Win32Native.NetworkIsolationSetAppContainerConfig((uint)entries.Count, arrayPtr);
            if (res != 0)
                throw new Win32Exception((int)res, $"NetworkIsolationSetAppContainerConfig failed with error {res}.");
        }
        finally
        {
            foreach (var ptr in sidPtrs)
                Marshal.FreeHGlobal(ptr);
            if (arrayPtr != 0)
                Marshal.FreeHGlobal(arrayPtr);
        }
    }

    public void TrimCache()
    {
        if (_gate.Wait(0))
        {
            try { _cached = null; }
            finally { _gate.Release(); }
        }
    }

    private static void EnumerateFirewallContainers(Dictionary<string, (string? DisplayName, string? Moniker, string? PackageFullName)> map)
    {
        nint pContainers = 0;
        try
        {
            // Pass flags = 0 (do NOT pass NETISO_FLAG_FORCE_COMPUTE_BINARIES, which walks all disk binaries across 300+ packages and stalls 1-2.5s)
            var res = Win32Native.NetworkIsolationEnumAppContainers(
                0,
                out var count,
                out pContainers);

            if (res != 0 || pContainers == 0 || count == 0) return;
            var stride = System.Runtime.CompilerServices.Unsafe.SizeOf<Win32Native.INET_FIREWALL_APP_CONTAINER>();

            for (var i = 0; i < count; i++)
            {
                Win32Native.INET_FIREWALL_APP_CONTAINER ac;
                unsafe { ac = System.Runtime.CompilerServices.Unsafe.ReadUnaligned<Win32Native.INET_FIREWALL_APP_CONTAINER>((void*)(pContainers + i * stride)); }
                if (ac.appContainerSid == 0) continue;
                string sid;
                try { sid = new SecurityIdentifier(ac.appContainerSid).Value; }
                catch { continue; }
                if (!ValidSidRegex().IsMatch(sid)) continue;

                var moniker = ac.appContainerName != 0 ? Marshal.PtrToStringUni(ac.appContainerName) : null;
                var display = ac.displayName != 0 ? Marshal.PtrToStringUni(ac.displayName) : null;
                var pkgFull = ac.packageFullName != 0 ? Marshal.PtrToStringUni(ac.packageFullName) : null;
                MergeContainer(map, sid, display, moniker, pkgFull);
            }
        }
        catch
        {
            // Ignore FirewallAPI failure
        }
        finally
        {
            if (pContainers != 0)
                Win32Native.NetworkIsolationFreeAppContainers(pContainers);
        }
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
                if (sub == null) continue;
                var moniker = sub.GetValue("Moniker") as string;
                var display = sub.GetValue("DisplayName") as string;
                MergeContainer(map, subName, display, moniker, null);
            }
        }
        catch { }
    }

    private static void MergeContainer(
        Dictionary<string, (string? DisplayName, string? Moniker, string? PackageFullName)> map,
        string sid,
        string? display,
        string? moniker,
        string? pkgFull)
    {
        map.TryGetValue(sid, out var cur);
        var nextDisplay = IsUsableDisplayName(cur.DisplayName)
            ? cur.DisplayName
            : (IsUsableDisplayName(display) ? display : cur.DisplayName);
        var nextMoniker = !string.IsNullOrWhiteSpace(cur.Moniker) ? cur.Moniker : moniker;
        var nextPkg = !string.IsNullOrWhiteSpace(cur.PackageFullName) ? cur.PackageFullName : pkgFull;
        map[sid] = (nextDisplay, nextMoniker, nextPkg);
    }

    private static bool IsUsableDisplayName(string? s) =>
        !string.IsNullOrWhiteSpace(s) &&
        !s.TrimStart().StartsWith('@') &&
        !s.TrimStart().StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase);

    internal static bool IsSystemAppContainer(string name, string combinedMeta)
    {
        if (combinedMeta.Contains("cw5n1h2txyewy", StringComparison.OrdinalIgnoreCase) ||
            combinedMeta.Contains("cr.sb.", StringComparison.OrdinalIgnoreCase) ||
            combinedMeta.Contains("Microsoft.Win32WebViewHost", StringComparison.OrdinalIgnoreCase) ||
            combinedMeta.Contains("Windows.CBSPreview", StringComparison.OrdinalIgnoreCase))
            return true;

        var trimmed = name.Trim();
        if (Guid.TryParse(trimmed, out _) ||
            trimmed.StartsWith("S-1-15-2-", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("Chrome Sandbox", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("Edge Sandbox", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("CapturePicker", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("LockApp", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("BioEnrollment", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("NcsiUwpApp", StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }

    internal static unsafe HashSet<string> QueryExemptSidsNative()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Native FirewallAPI.dll path (< 0.5ms, zero process creation)
        nint pSids = 0;
        uint count = 0;
        try
        {
            var res = Win32Native.NetworkIsolationGetAppContainerConfig(out count, out pSids);
            if (res == 0 && pSids != 0 && count > 0)
            {
                var arr = (Win32Native.SID_AND_ATTRIBUTES*)pSids;
                for (var i = 0; i < count; i++)
                {
                    if (arr[i].Sid == 0) continue;
                    try
                    {
                        var sidStr = new SecurityIdentifier(arr[i].Sid).Value;
                        if (ValidSidRegex().IsMatch(sidStr))
                            set.Add(sidStr);
                    }
                    catch { }
                }
            }
        }
        catch
        {
            // Ignore FirewallAPI failure
        }
        finally
        {
            if (pSids != 0)
            {
                var heap = Win32Native.GetProcessHeap();
                var arr = (Win32Native.SID_AND_ATTRIBUTES*)pSids;
                for (var i = 0; i < count; i++)
                {
                    if (arr[i].Sid != 0)
                        Win32Native.HeapFree(heap, 0, arr[i].Sid);
                }
                Win32Native.HeapFree(heap, 0, pSids);
            }
        }

        return set;
    }

    private static UwpAppItem CloneItem(UwpAppItem x) => new()
    {
        Sid = x.Sid,
        Name = x.Name,
        Moniker = x.Moniker,
        PackageFullName = x.PackageFullName,
        IsSystem = x.IsSystem,
        Exempt = x.Exempt
    };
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
            if (!force && _cached != null && now - _cachedAt < 5_000)
                return [.. _cached];

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var rows = new List<RunningAppItem>();

            foreach (var proc in Process.GetProcesses())
            {
                try
                {
                    var rawName = proc.ProcessName?.Trim() ?? "";
                    if (string.IsNullOrEmpty(rawName) || rawName.Length > 250) continue;
                    if (rawName.Any(c => char.IsControl(c))) continue;

                    var exe = rawName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                        ? rawName
                        : rawName + ".exe";
                    if (!seen.Add(exe)) continue;

                    rows.Add(new RunningAppItem
                    {
                        Name = Path.GetFileNameWithoutExtension(exe),
                        Executable = exe
                    });
                }
                catch
                {
                    // Protected system process
                }
                finally
                {
                    proc.Dispose();
                }
            }

            rows.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
            if (rows.Count > 400)
                rows = rows.Take(400).ToList();

            _cached = rows;
            _cachedAt = now;
            return [.. rows];
        }
    }
}
