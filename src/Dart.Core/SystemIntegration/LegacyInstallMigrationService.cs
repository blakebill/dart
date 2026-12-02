using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Dart.Core.Models;
using Dart.Core.Runtime;
using Dart.Core.Storage;
using Microsoft.Win32;

namespace Dart.Core.SystemIntegration;

public sealed record LegacyCleanupResult(int UninstalledCount, List<string> Notes);

/// <summary>
/// Handles clean migration from legacy Dart installations (Electron 0.9.9 NSIS and Inno Setup 1.0.x)
/// to Velopack without touching user profiles/settings in <c>%APPDATA%\Dart</c>, plus full cleanup
/// of optional system artifacts (<c>DartTunService</c> and <c>Dart-AutoStart</c>) on uninstall.
///
/// Crucially, legacy installations are removed directly in C# (validated directory + Uninstall registry key
/// + stale shortcuts) rather than spawning <c>unins000.exe</c> or Electron NSIS <c>Uninstall Dart.exe</c>,
/// because those legacy uninstallers execute <c>taskkill /IM Dart.exe /T /F</c>, which kills Velopack's
/// own <c>OnAfterInstallFastCallback</c> process (triggering "Install Partially Succeeded") and aborts
/// the uninstaller's own process tree.
/// </summary>
public static class LegacyInstallMigrationService
{
    public const string LegacyInnoUninstallKeyName = "{9B7C5E8E-64D2-4F8B-A19E-D4A7C3E0B102}_is1";
    public const string CleanupHelperSwitchArg = "--cleanup-legacy-install";
    private const string UninstallRegRoot = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string RunSubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "DartNetworkControl";

    public static bool IsCleanupHelperInvocation(string[] args) =>
        args.Any(a => string.Equals(a, CleanupHelperSwitchArg, StringComparison.OrdinalIgnoreCase));

    public static int RunCleanupHelper(string[] args)
    {
        string? currentRoot = null;
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--current-root", StringComparison.OrdinalIgnoreCase))
                currentRoot = args[i + 1].Trim().Trim('"');
        }

        try
        {
            CleanupLegacyInstallations(currentRoot, log: null, machineWideOnly: true);
            return 0;
        }
        catch
        {
            return 1;
        }
    }

    public static LegacyCleanupResult CleanupLegacyInstallations(
        string? currentRootDir,
        Action<string>? log = null,
        bool machineWideOnly = false)
    {
        var notes = new List<string>();
        void Log(string msg)
        {
            notes.Add(msg);
            try { log?.Invoke(msg); } catch { }
        }

        var normalizedRoot = NormalizeDir(currentRootDir);
        if (!machineWideOnly)
        {
            StopExternalDartProcesses(normalizedRoot, Log);
            RemoveStaleAutoStartEntries(normalizedRoot, Log);
        }

        var removed = 0;
        if (!machineWideOnly)
        {
            removed += RemoveLegacyVersionsInHive(
                RegistryHive.CurrentUser,
                RegistryView.Default,
                normalizedRoot,
                isMachineWide: false,
                Log);
        }

        var hasMachineLegacy = HasLegacyVersionsInHive(RegistryHive.LocalMachine, RegistryView.Registry64, normalizedRoot) ||
                               HasLegacyVersionsInHive(RegistryHive.LocalMachine, RegistryView.Registry32, normalizedRoot);
        if (hasMachineLegacy)
        {
            if (AdminService.IsAdministrator())
            {
                if (Environment.Is64BitOperatingSystem)
                {
                    removed += RemoveLegacyVersionsInHive(
                        RegistryHive.LocalMachine,
                        RegistryView.Registry64,
                        normalizedRoot,
                        isMachineWide: true,
                        Log);
                }
                removed += RemoveLegacyVersionsInHive(
                    RegistryHive.LocalMachine,
                    RegistryView.Registry32,
                    normalizedRoot,
                    isMachineWide: true,
                    Log);
            }
            else if (!machineWideOnly)
            {
                if (TryInvokeElevatedMachineCleanup(normalizedRoot, Log))
                    removed++;
            }
        }

        return new LegacyCleanupResult(removed, notes);
    }

    public static void CleanupSystemArtifactsOnUninstall(Action<string>? log = null)
    {
        void Log(string msg)
        {
            try { log?.Invoke(msg); } catch { }
        }

        // Stop any running core child processes first (both default Fletch and optional Mihomo)
        KillProcessesByName("fletch", excludeRootDir: null, Log);
        KillProcessesByName("mihomo", excludeRootDir: null, Log);

        // Reset Windows system proxy if Dart still owns it so uninstalling never leaves the user offline
        try
        {
            var store = new AppStore();
            using var sysProxy = new SystemProxyService(store);
            sysProxy.HealStaleProxyOnBootAsync().GetAwaiter().GetResult();
            Log("Verified and restored Windows system proxy state on uninstall.");
        }
        catch (Exception ex)
        {
            Log($"System proxy cleanup skipped: {ex.Message}");
        }

        // Remove optional Windows login auto-start scheduled task and Run key
        try
        {
            AutoLaunchService.ApplyAsync(enable: false, silent: false, elevatedForTun: false, interactive: false)
                .GetAwaiter().GetResult();
            Log("Cleaned up Dart-AutoStart task and Run key.");
        }
        catch (Exception ex)
        {
            Log($"AutoStart cleanup skipped: {ex.Message}");
        }

        // Remove optional LocalSystem DartTunService and protected binary directory only if present
        try
        {
            if (ElevatedTunHelperServer.IsServiceInstalledOrStaged())
            {
                if (AdminService.IsAdministrator())
                {
                    ElevatedTunHelperServer.UninstallService();
                    Log("Uninstalled DartTunService directly (elevated).");
                }
                else
                {
                    var exePath = Environment.ProcessPath;
                    if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
                    {
                        var psi = new ProcessStartInfo(exePath, ElevatedTunHelperServer.UninstallServiceSwitchArg)
                        {
                            Verb = "runas",
                            UseShellExecute = true,
                            WindowStyle = ProcessWindowStyle.Hidden
                        };
                        using var proc = Process.Start(psi);
                        proc?.WaitForExit(10_000);
                        Log($"Invoked elevated DartTunService uninstall (exit={proc?.ExitCode}).");
                    }
                }
            }
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            Log("User declined UAC for DartTunService removal.");
        }
        catch (Exception ex)
        {
            Log($"DartTunService cleanup error: {ex.Message}");
        }
    }

    public static (string ExePath, string ExistingArgs) SplitCommandLine(string? rawCmd)
    {
        var s = (rawCmd ?? "").Trim();
        if (s.Length == 0)
            return ("", "");

        if (s[0] == '"')
        {
            var endQuote = s.IndexOf('"', 1);
            if (endQuote > 0)
                return (s[1..endQuote].Trim(), s[(endQuote + 1)..].Trim());
            return (s[1..].Trim(), "");
        }

        if (File.Exists(s))
            return (s, "");

        var exeIdx = s.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exeIdx > 0)
        {
            var exeEnd = exeIdx + 4;
            return (s[..exeEnd].Trim(), s[exeEnd..].Trim());
        }

        var spaceIdx = s.IndexOf(' ');
        if (spaceIdx > 0)
            return (s[..spaceIdx].Trim(), s[(spaceIdx + 1)..].Trim());

        return (s, "");
    }

    public static bool IsInnoUninstallerFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return false;
        var lower = fileName.Trim().ToLowerInvariant();
        return lower.Length == 12 &&
               lower.StartsWith("unins", StringComparison.Ordinal) &&
               lower.EndsWith(".exe", StringComparison.Ordinal) &&
               char.IsAsciiDigit(lower[5]) &&
               char.IsAsciiDigit(lower[6]) &&
               char.IsAsciiDigit(lower[7]);
    }

    public static bool IsLegacyDartUninstallEntry(
        string? subKeyName,
        string? displayName,
        string? publisher,
        string? uninstallCmd,
        string? currentRootDir)
    {
        var key = (subKeyName ?? "").Trim();
        var nameLower = (displayName ?? "").Trim().ToLowerInvariant();
        var pubLower = (publisher ?? "").Trim().ToLowerInvariant();
        var cmdLower = (uninstallCmd ?? "").Trim().ToLowerInvariant();

        if (cmdLower.Length == 0)
            return false;

        // Never uninstall Velopack itself (Update.exe --uninstall or any entry pointing inside current Velopack root)
        if (cmdLower.Contains("update.exe", StringComparison.Ordinal) &&
            cmdLower.Contains("--uninstall", StringComparison.Ordinal))
        {
            return false;
        }

        var (exePath, _) = SplitCommandLine(uninstallCmd);
        var normalizedRoot = NormalizeDir(currentRootDir);
        if (!string.IsNullOrEmpty(normalizedRoot) && !string.IsNullOrEmpty(exePath) &&
            IsPathInsideDirectory(exePath, normalizedRoot))
        {
            return false;
        }

        if (cmdLower.Contains("msiexec", StringComparison.Ordinal))
            return false;

        // Always recognize Dart's own legacy Inno Setup 1.0.x installation key
        if (string.Equals(key, LegacyInnoUninstallKeyName, StringComparison.OrdinalIgnoreCase))
            return true;

        if (nameLower.Length == 0)
            return false;

        // Never touch unrelated tools such as Google Dart SDK
        if (nameLower.Contains("sdk", StringComparison.Ordinal))
            return false;

        if (nameLower == "dart" ||
            nameLower.StartsWith("dart ", StringComparison.Ordinal) ||
            nameLower == "dart network control" ||
            nameLower.StartsWith("dart network control", StringComparison.Ordinal))
        {
            if (pubLower.Contains("blakebill", StringComparison.Ordinal) ||
                pubLower.Contains("dart", StringComparison.Ordinal) ||
                cmdLower.Contains("uninstall dart", StringComparison.Ordinal) ||
                cmdLower.Contains(@"\dart\", StringComparison.Ordinal) ||
                cmdLower.Contains(@"\dart network control\", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsSafeLegacyInstallDirectory(string? dirPath, string? currentRootDir, string? appDataDartDir = null)
    {
        if (string.IsNullOrWhiteSpace(dirPath)) return false;

        string full;
        try
        {
            if (!Path.IsPathFullyQualified(dirPath)) return false;
            full = Path.GetFullPath(dirPath.Trim().Trim('"')).TrimEnd('\\');
        }
        catch
        {
            return false;
        }

        if (full.Length <= 3 || !Directory.Exists(full))
            return false;

        var leaf = Path.GetFileName(full);
        if (!string.Equals(leaf, "Dart", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(leaf, "Dart Network Control", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Never touch symlinks or junctions
        if (HasReparsePoint(full))
            return false;

        // Never touch current Velopack root (or parent/child of it)
        var normRoot = NormalizeDir(currentRootDir);
        if (!string.IsNullOrEmpty(normRoot) &&
            (IsPathInsideDirectory(full, normRoot) || IsPathInsideDirectory(normRoot, full)))
        {
            return false;
        }

        // Never touch %APPDATA%\Dart user data
        var normAppData = NormalizeDir(appDataDartDir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Dart"));
        if (!string.IsNullOrEmpty(normAppData) &&
            (IsPathInsideDirectory(full, normAppData) || IsPathInsideDirectory(normAppData, full)))
        {
            return false;
        }

        // Never touch protected DartTunService directory
        var normService = NormalizeDir(ElevatedTunHelperServer.ProtectedServiceDirectory);
        if (!string.IsNullOrEmpty(normService) &&
            (IsPathInsideDirectory(full, normService) || IsPathInsideDirectory(normService, full)))
        {
            return false;
        }

        // Never touch a Velopack root containing Update.exe
        if (File.Exists(Path.Combine(full, "Update.exe")))
            return false;

        // Require at least one concrete legacy Dart installation marker inside the directory
        return HasLegacyDartMarkerFiles(full);
    }

    internal static bool ShortcutBytesPointToLegacyDir(ReadOnlySpan<byte> lnkBytes, string legacyDir, string? currentRootDir)
    {
        if (lnkBytes.IsEmpty || string.IsNullOrWhiteSpace(legacyDir))
            return false;

        var normLegacy = legacyDir.Trim().TrimEnd('\\');
        if (normLegacy.Length == 0) return false;

        // Decode both UTF-16LE and ASCII/UTF-8 views of the .lnk binary to match target path reliably without COM
        var utf16Text = Encoding.Unicode.GetString(lnkBytes);
        var asciiText = Encoding.Latin1.GetString(lnkBytes);

        var normCurrent = NormalizeDir(currentRootDir);
        if (!string.IsNullOrEmpty(normCurrent) &&
            (utf16Text.Contains(normCurrent, StringComparison.OrdinalIgnoreCase) ||
             asciiText.Contains(normCurrent, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        return utf16Text.Contains(normLegacy, StringComparison.OrdinalIgnoreCase) ||
               asciiText.Contains(normLegacy, StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasLegacyDartMarkerFiles(string dir)
    {
        try
        {
            if (File.Exists(Path.Combine(dir, "Dart.exe")) ||
                File.Exists(Path.Combine(dir, "Uninstall Dart.exe")) ||
                File.Exists(Path.Combine(dir, "resources", "app.asar")))
            {
                return true;
            }

            foreach (var file in Directory.EnumerateFiles(dir, "unins*.exe"))
            {
                if (IsInnoUninstallerFileName(Path.GetFileName(file)))
                    return true;
            }
        }
        catch { }

        return false;
    }

    private static bool HasReparsePoint(string path)
    {
        try
        {
            var cur = path;
            while (!string.IsNullOrEmpty(cur))
            {
                if (Directory.Exists(cur))
                {
                    var attrs = File.GetAttributes(cur);
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                        return true;
                }
                var parent = Path.GetDirectoryName(cur);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, cur, StringComparison.OrdinalIgnoreCase))
                    break;
                cur = parent;
            }
        }
        catch { }
        return false;
    }

    private static bool HasLegacyVersionsInHive(RegistryHive hive, RegistryView view, string? normalizedCurrentRoot)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var uninstallKey = baseKey.OpenSubKey(UninstallRegRoot, writable: false);
            if (uninstallKey == null) return false;

            foreach (var subName in uninstallKey.GetSubKeyNames())
            {
                try
                {
                    using var sub = uninstallKey.OpenSubKey(subName, writable: false);
                    if (sub == null) continue;
                    var displayName = sub.GetValue("DisplayName") as string ?? "";
                    var publisher = sub.GetValue("Publisher") as string ?? "";
                    var quietCmd = sub.GetValue("QuietUninstallString") as string ?? "";
                    var uninstallCmd = sub.GetValue("UninstallString") as string ?? "";
                    var effectiveCmd = !string.IsNullOrWhiteSpace(quietCmd) ? quietCmd : uninstallCmd;
                    if (IsLegacyDartUninstallEntry(subName, displayName, publisher, effectiveCmd, normalizedCurrentRoot))
                        return true;
                }
                catch { }
            }
        }
        catch { }
        return false;
    }

    private static int RemoveLegacyVersionsInHive(
        RegistryHive hive,
        RegistryView view,
        string? normalizedCurrentRoot,
        bool isMachineWide,
        Action<string> log)
    {
        var count = 0;
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var uninstallKey = baseKey.OpenSubKey(UninstallRegRoot, writable: true);
            if (uninstallKey == null) return 0;

            var matchedKeys = new List<(string SubName, string DisplayName, string? LegacyDir)>();

            foreach (var subName in uninstallKey.GetSubKeyNames())
            {
                try
                {
                    using var sub = uninstallKey.OpenSubKey(subName, writable: false);
                    if (sub == null) continue;

                    var displayName = sub.GetValue("DisplayName") as string ?? "";
                    var publisher = sub.GetValue("Publisher") as string ?? "";
                    var quietCmd = sub.GetValue("QuietUninstallString") as string ?? "";
                    var uninstallCmd = sub.GetValue("UninstallString") as string ?? "";
                    var installLocation = sub.GetValue("InstallLocation") as string ?? "";
                    var effectiveCmd = !string.IsNullOrWhiteSpace(quietCmd) ? quietCmd : uninstallCmd;

                    if (!IsLegacyDartUninstallEntry(subName, displayName, publisher, effectiveCmd, normalizedCurrentRoot))
                        continue;

                    var (exePath, _) = SplitCommandLine(effectiveCmd);
                    var dirFromExe = !string.IsNullOrWhiteSpace(exePath) ? Path.GetDirectoryName(exePath) : null;
                    var candidateDir = !string.IsNullOrWhiteSpace(installLocation) ? installLocation : dirFromExe;
                    if (!IsSafeLegacyInstallDirectory(candidateDir, normalizedCurrentRoot) &&
                        !string.IsNullOrWhiteSpace(dirFromExe) &&
                        IsSafeLegacyInstallDirectory(dirFromExe, normalizedCurrentRoot))
                    {
                        candidateDir = dirFromExe;
                    }

                    matchedKeys.Add((subName, displayName, candidateDir));
                }
                catch (Exception ex)
                {
                    log($"Error inspecting uninstall key {subName}: {ex.Message}");
                }
            }

            foreach (var (subName, displayName, legacyDir) in matchedKeys)
            {
                log($"Migrating legacy Dart installation '{displayName}' ({hive}/{view}/{subName}).");

                if (!string.IsNullOrWhiteSpace(legacyDir) && IsSafeLegacyInstallDirectory(legacyDir, normalizedCurrentRoot))
                {
                    var normLegacy = NormalizeDir(legacyDir)!;
                    DeleteLegacyDirectoryWithRetry(normLegacy, log);
                    RemoveStaleShortcutsPointingTo(normLegacy, normalizedCurrentRoot, isMachineWide, log);
                }

                try
                {
                    uninstallKey.DeleteSubKeyTree(subName, throwOnMissingSubKey: false);
                    log($"Removed legacy uninstall registry key '{subName}'.");
                    count++;
                }
                catch (Exception ex)
                {
                    log($"Failed to remove legacy uninstall registry key '{subName}': {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            log($"Error migrating {hive}/{view} uninstall registry: {ex.Message}");
        }

        return count;
    }

    private static bool TryInvokeElevatedMachineCleanup(string? normalizedCurrentRoot, Action<string> log)
    {
        try
        {
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
                return false;

            var args = string.IsNullOrEmpty(normalizedCurrentRoot)
                ? CleanupHelperSwitchArg
                : $"{CleanupHelperSwitchArg} --current-root \"{normalizedCurrentRoot}\"";

            var psi = new ProcessStartInfo(exePath, args)
            {
                Verb = "runas",
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using var proc = Process.Start(psi);
            if (proc == null) return false;
            proc.WaitForExit(12_000);
            log($"Elevated machine-wide legacy cleanup exited with code {proc.ExitCode}.");
            return proc.ExitCode == 0;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            log("User declined UAC for machine-wide legacy Dart removal.");
            return false;
        }
        catch (Exception ex)
        {
            log($"Elevated machine-wide legacy cleanup failed: {ex.Message}");
            return false;
        }
    }

    private static void DeleteLegacyDirectoryWithRetry(string legacyDir, Action<string> log)
    {
        var delayMs = 100;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (!Directory.Exists(legacyDir))
                return;
            try
            {
                Directory.Delete(legacyDir, recursive: true);
                log($"Removed legacy install directory '{legacyDir}'.");
                return;
            }
            catch
            {
                Thread.Sleep(delayMs);
                delayMs *= 2;
            }
        }

        // Best-effort file-by-file cleanup if any single handle lingered
        try
        {
            foreach (var file in Directory.EnumerateFiles(legacyDir, "*", SearchOption.AllDirectories))
            {
                try { File.Delete(file); } catch { }
            }
            foreach (var dir in Directory.EnumerateDirectories(legacyDir, "*", SearchOption.AllDirectories)
                         .OrderByDescending(d => d.Length))
            {
                try { Directory.Delete(dir, recursive: false); } catch { }
            }
            Directory.Delete(legacyDir, recursive: false);
            log($"Removed legacy install directory '{legacyDir}' (best-effort).");
        }
        catch (Exception ex)
        {
            log($"Partially cleaned legacy install directory '{legacyDir}': {ex.Message}");
        }
    }

    private static void RemoveStaleShortcutsPointingTo(string legacyDir, string? currentRootDir, bool isMachineWide, Action<string> log)
    {
        var candidateFolders = new List<string>();
        if (isMachineWide)
        {
            candidateFolders.Add(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory));
            candidateFolders.Add(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms));
            candidateFolders.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "Dart"));
        }
        else
        {
            candidateFolders.Add(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
            candidateFolders.Add(Environment.GetFolderPath(Environment.SpecialFolder.Programs));
            candidateFolders.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Dart"));
        }

        foreach (var folder in candidateFolders.Where(f => !string.IsNullOrWhiteSpace(f) && Directory.Exists(f)))
        {
            try
            {
                foreach (var lnk in Directory.EnumerateFiles(folder, "*Dart*.lnk", SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        var bytes = File.ReadAllBytes(lnk);
                        if (ShortcutBytesPointToLegacyDir(bytes, legacyDir, currentRootDir))
                        {
                            File.Delete(lnk);
                            log($"Removed stale shortcut '{lnk}'.");
                        }
                    }
                    catch { }
                }

                if (string.Equals(Path.GetFileName(folder), "Dart", StringComparison.OrdinalIgnoreCase) &&
                    !Directory.EnumerateFileSystemEntries(folder).Any())
                {
                    Directory.Delete(folder, recursive: false);
                }
            }
            catch { }
        }
    }

    private static void StopExternalDartProcesses(string? normalizedCurrentRoot, Action<string> log)
    {
        KillProcessesByName("Dart", normalizedCurrentRoot, log);
        KillProcessesByName("fletch", normalizedCurrentRoot, log);
        KillProcessesByName("mihomo", normalizedCurrentRoot, log);
        Thread.Sleep(250);
    }

    private static void KillProcessesByName(string processName, string? excludeRootDir, Action<string> log)
    {
        var selfPid = Environment.ProcessId;
        Process[] procs;
        try { procs = Process.GetProcessesByName(processName); }
        catch { return; }

        foreach (var proc in procs)
        {
            try
            {
                if (proc.Id == selfPid) continue;

                string? path = null;
                try { path = proc.MainModule?.FileName; } catch { }

                if (!string.IsNullOrEmpty(excludeRootDir) && !string.IsNullOrEmpty(path) &&
                    IsPathInsideDirectory(path, excludeRootDir))
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(excludeRootDir) && string.IsNullOrEmpty(path) &&
                    string.Equals(processName, "Dart", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(3000);
                log($"Stopped external {processName} process (PID {proc.Id}).");
            }
            catch { }
            finally
            {
                try { proc.Dispose(); } catch { }
            }
        }
    }

    private static void RemoveStaleAutoStartEntries(string? normalizedCurrentRoot, Action<string> log)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunSubKey, writable: true);
            if (key?.GetValue(RunValueName) is string rawVal && !string.IsNullOrWhiteSpace(rawVal))
            {
                var (exePath, _) = SplitCommandLine(rawVal);
                if (string.IsNullOrEmpty(normalizedCurrentRoot) || string.IsNullOrEmpty(exePath) ||
                    !IsPathInsideDirectory(exePath, normalizedCurrentRoot))
                {
                    key.DeleteValue(RunValueName, throwOnMissingValue: false);
                    log("Removed stale HKCU Run auto-start entry.");
                }
            }
        }
        catch { }

        try
        {
            if (TaskSchedulerCom.TryGetTaskXml(AppConstants.AutoStartTaskName, out var xmlText))
            {
                var pointsInsideCurrent = !string.IsNullOrEmpty(normalizedCurrentRoot) &&
                                          xmlText.Contains(normalizedCurrentRoot, StringComparison.OrdinalIgnoreCase);
                if (!pointsInsideCurrent)
                {
                    var hr = TaskSchedulerCom.DeleteTask(AppConstants.AutoStartTaskName);
                    if (hr >= 0)
                        log("Removed stale Dart-AutoStart scheduled task.");
                }
            }
        }
        catch { }
    }

    private static string? NormalizeDir(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return null;
        try { return Path.GetFullPath(dir.Trim().Trim('"')).TrimEnd('\\'); }
        catch { return dir.Trim().Trim('"').TrimEnd('\\'); }
    }

    internal static bool IsPathInsideDirectory(string filePath, string normalizedDir)
    {
        try
        {
            var fullFile = Path.GetFullPath(filePath.Trim().Trim('"'));
            var prefix = normalizedDir.EndsWith('\\') ? normalizedDir : normalizedDir + "\\";
            return fullFile.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(fullFile.TrimEnd('\\'), normalizedDir, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }
}
