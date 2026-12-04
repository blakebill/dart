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
/// Legacy installations are removed directly in C# (validated directory + Uninstall registry key
/// + stale shortcuts) rather than spawning <c>unins000.exe</c> or <c>Uninstall Dart.exe</c>,
/// because those legacy uninstallers execute <c>taskkill /IM Dart.exe /T /F</c>, which kills Velopack's
/// own <c>OnAfterInstallFastCallback</c> process.
/// </summary>
public static class LegacyInstallMigrationService
{
    public const string LegacyInnoUninstallKeyName = "{9B7C5E8E-64D2-4F8B-A19E-D4A7C3E0B102}_is1";
    public const string CleanupHelperSwitchArg = "--cleanup-legacy-install";
    private const string UninstallRegRoot = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";

    public static bool IsCleanupHelperInvocation(string[] args) =>
        args.Any(a => string.Equals(a, CleanupHelperSwitchArg, StringComparison.OrdinalIgnoreCase));

    public static int RunCleanupHelper(string[] args)
    {
        string? currentRoot = null;
        for (var i = 0; i < args.Length - 1; i++)
            if (string.Equals(args[i], "--current-root", StringComparison.OrdinalIgnoreCase))
                currentRoot = args[i + 1].Trim().Trim('"');

        try { CleanupLegacyInstallations(currentRoot, log: null, machineWideOnly: true); return 0; }
        catch { return 1; }
    }

    public static LegacyCleanupResult CleanupLegacyInstallations(string? currentRootDir, Action<string>? log = null, bool machineWideOnly = false)
    {
        var notes = new List<string>();
        void Log(string msg) { notes.Add(msg); try { log?.Invoke(msg); } catch { } }

        var normalizedRoot = NormalizeDir(currentRootDir);
        var removed = 0;
        if (!machineWideOnly)
        {
            StopExternalDartProcesses(normalizedRoot, Log);
            RemoveStaleAutoStartEntries(normalizedRoot, Log);
            removed += RemoveLegacyVersionsInHive(RegistryHive.CurrentUser, RegistryView.Default, normalizedRoot, isMachineWide: false, Log);
        }

        if (HasLegacyVersionsInHive(RegistryHive.LocalMachine, RegistryView.Registry64, normalizedRoot) ||
            HasLegacyVersionsInHive(RegistryHive.LocalMachine, RegistryView.Registry32, normalizedRoot))
        {
            if (AdminService.IsAdministrator())
            {
                if (Environment.Is64BitOperatingSystem)
                    removed += RemoveLegacyVersionsInHive(RegistryHive.LocalMachine, RegistryView.Registry64, normalizedRoot, isMachineWide: true, Log);
                removed += RemoveLegacyVersionsInHive(RegistryHive.LocalMachine, RegistryView.Registry32, normalizedRoot, isMachineWide: true, Log);
            }
            else if (!machineWideOnly && TryInvokeElevatedMachineCleanup(normalizedRoot, Log))
            {
                removed++;
            }
        }

        return new LegacyCleanupResult(removed, notes);
    }

    public static void CleanupSystemArtifactsOnUninstall(Action<string>? log = null)
    {
        void Log(string msg) { try { log?.Invoke(msg); } catch { } }

        KillProcessesByName("fletch", excludeRootDir: null, Log);
        KillProcessesByName("mihomo", excludeRootDir: null, Log);

        try
        {
            using var sysProxy = new SystemProxyService(new AppStore());
            sysProxy.HealStaleProxyOnBootAsync().GetAwaiter().GetResult();
            Log("Verified and restored Windows system proxy state on uninstall.");
        }
        catch (Exception ex) { Log($"System proxy cleanup skipped: {ex.Message}"); }

        try
        {
            AutoLaunchService.ApplyAsync(enable: false, silent: false, elevatedForTun: false, interactive: false).GetAwaiter().GetResult();
            Log("Cleaned up Dart-AutoStart task and Run key.");
        }
        catch (Exception ex) { Log($"AutoStart cleanup skipped: {ex.Message}"); }

        try
        {
            if (!ElevatedTunHelperServer.IsServiceInstalledOrStaged()) return;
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
                    if (AdminService.TryRunElevatedProcess(exePath, ElevatedTunHelperServer.UninstallServiceSwitchArg, out var code, out var declined, waitTimeoutMs: 10_000))
                        Log($"Invoked elevated DartTunService uninstall (exit={code}).");
                    else if (declined)
                        Log("User declined UAC for DartTunService removal.");
                }
            }
        }
        catch (Exception ex) { Log($"DartTunService cleanup error: {ex.Message}"); }
    }

    public static (string ExePath, string ExistingArgs) SplitCommandLine(string? rawCmd)
    {
        var s = (rawCmd ?? "").Trim();
        if (s.Length == 0) return ("", "");
        if (s[0] == '"')
        {
            var endQuote = s.IndexOf('"', 1);
            return endQuote > 0 ? (s[1..endQuote].Trim(), s[(endQuote + 1)..].Trim()) : (s[1..].Trim(), "");
        }
        if (File.Exists(s)) return (s, "");
        var exeIdx = s.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exeIdx > 0) return (s[..(exeIdx + 4)].Trim(), s[(exeIdx + 4)..].Trim());
        var spaceIdx = s.IndexOf(' ');
        return spaceIdx > 0 ? (s[..spaceIdx].Trim(), s[(spaceIdx + 1)..].Trim()) : (s, "");
    }

    public static bool IsInnoUninstallerFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return false;
        var lower = fileName.Trim().ToLowerInvariant();
        return lower.Length == 12 &&
               lower.StartsWith("unins", StringComparison.Ordinal) &&
               lower.EndsWith(".exe", StringComparison.Ordinal) &&
               char.IsAsciiDigit(lower[5]) && char.IsAsciiDigit(lower[6]) && char.IsAsciiDigit(lower[7]);
    }

    public static bool IsLegacyDartUninstallEntry(string? subKeyName, string? displayName, string? publisher, string? uninstallCmd, string? currentRootDir)
    {
        var key = (subKeyName ?? "").Trim();
        var nameLower = (displayName ?? "").Trim().ToLowerInvariant();
        var pubLower = (publisher ?? "").Trim().ToLowerInvariant();
        var cmdLower = (uninstallCmd ?? "").Trim().ToLowerInvariant();
        if (cmdLower.Length == 0) return false;

        // Never uninstall Velopack itself or any entry pointing inside current Velopack root
        if (cmdLower.Contains("update.exe", StringComparison.Ordinal) && cmdLower.Contains("--uninstall", StringComparison.Ordinal)) return false;
        var (exePath, _) = SplitCommandLine(uninstallCmd);
        var normalizedRoot = NormalizeDir(currentRootDir);
        if (!string.IsNullOrEmpty(normalizedRoot) && !string.IsNullOrEmpty(exePath) && IsPathInsideDirectory(exePath, normalizedRoot)) return false;
        if (cmdLower.Contains("msiexec", StringComparison.Ordinal)) return false;

        if (string.Equals(key, LegacyInnoUninstallKeyName, StringComparison.OrdinalIgnoreCase)) return true;
        if (nameLower.Length == 0 || nameLower.Contains("sdk", StringComparison.Ordinal)) return false;

        return (nameLower == "dart" || nameLower.StartsWith("dart ", StringComparison.Ordinal) ||
                nameLower == "dart network control" || nameLower.StartsWith("dart network control", StringComparison.Ordinal)) &&
               (pubLower.Contains("blakebill", StringComparison.Ordinal) ||
                pubLower.Contains("dart", StringComparison.Ordinal) ||
                cmdLower.Contains("uninstall dart", StringComparison.Ordinal) ||
                cmdLower.Contains(@"\dart\", StringComparison.Ordinal) ||
                cmdLower.Contains(@"\dart network control\", StringComparison.Ordinal));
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
        catch { return false; }

        if (full.Length <= 3 || !Directory.Exists(full)) return false;
        var leaf = Path.GetFileName(full);
        if (!string.Equals(leaf, "Dart", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(leaf, "Dart Network Control", StringComparison.OrdinalIgnoreCase))
            return false;

        // Never touch symlinks/junctions, current Velopack root, %APPDATA%\Dart, DartTunService, or any Velopack root
        if (FileUtils.HasReparsePointInPath(full)) return false;
        if (PathsOverlap(full, currentRootDir)) return false;
        if (PathsOverlap(full, appDataDartDir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Dart"))) return false;
        if (PathsOverlap(full, ElevatedTunHelperServer.ProtectedServiceDirectory)) return false;
        if (File.Exists(Path.Combine(full, "Update.exe"))) return false;

        return HasLegacyDartMarkerFiles(full);
    }

    internal static bool ShortcutBytesPointToLegacyDir(ReadOnlySpan<byte> lnkBytes, string legacyDir, string? currentRootDir)
    {
        if (lnkBytes.IsEmpty || string.IsNullOrWhiteSpace(legacyDir)) return false;
        var normLegacy = legacyDir.Trim().TrimEnd('\\');
        if (normLegacy.Length == 0) return false;

        var utf16Text = Encoding.Unicode.GetString(lnkBytes);
        var asciiText = Encoding.Latin1.GetString(lnkBytes);
        var normCurrent = NormalizeDir(currentRootDir);
        if (!string.IsNullOrEmpty(normCurrent) &&
            (utf16Text.Contains(normCurrent, StringComparison.OrdinalIgnoreCase) || asciiText.Contains(normCurrent, StringComparison.OrdinalIgnoreCase)))
            return false;

        return utf16Text.Contains(normLegacy, StringComparison.OrdinalIgnoreCase) || asciiText.Contains(normLegacy, StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasLegacyDartMarkerFiles(string dir)
    {
        try
        {
            if (File.Exists(Path.Combine(dir, "Dart.exe")) ||
                File.Exists(Path.Combine(dir, "Uninstall Dart.exe")) ||
                File.Exists(Path.Combine(dir, "resources", "app.asar")))
                return true;
            return Directory.EnumerateFiles(dir, "unins*.exe").Any(f => IsInnoUninstallerFileName(Path.GetFileName(f)));
        }
        catch { return false; }
    }

    private static List<(string SubName, string DisplayName, string EffectiveCmd, string InstallLocation)> FindLegacyUninstallEntriesInHive(
        RegistryHive hive, RegistryView view, string? normalizedCurrentRoot, Action<string>? log = null)
    {
        var matched = new List<(string SubName, string DisplayName, string EffectiveCmd, string InstallLocation)>();
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var uninstallKey = baseKey.OpenSubKey(UninstallRegRoot, writable: false);
            if (uninstallKey == null) return matched;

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
                    if (!IsLegacyDartUninstallEntry(subName, displayName, publisher, effectiveCmd, normalizedCurrentRoot)) continue;
                    matched.Add((subName, displayName, effectiveCmd, sub.GetValue("InstallLocation") as string ?? ""));
                }
                catch (Exception ex) { log?.Invoke($"Error inspecting uninstall key {subName}: {ex.Message}"); }
            }
        }
        catch (Exception ex) { log?.Invoke($"Error migrating {hive}/{view} uninstall registry: {ex.Message}"); }
        return matched;
    }

    private static bool HasLegacyVersionsInHive(RegistryHive hive, RegistryView view, string? normalizedCurrentRoot) =>
        FindLegacyUninstallEntriesInHive(hive, view, normalizedCurrentRoot).Count > 0;

    private static int RemoveLegacyVersionsInHive(RegistryHive hive, RegistryView view, string? normalizedCurrentRoot, bool isMachineWide, Action<string> log)
    {
        var matchedKeys = FindLegacyUninstallEntriesInHive(hive, view, normalizedCurrentRoot, log);
        if (matchedKeys.Count == 0) return 0;

        var count = 0;
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var uninstallKey = baseKey.OpenSubKey(UninstallRegRoot, writable: true);
            if (uninstallKey == null) return 0;

            foreach (var (subName, displayName, effectiveCmd, installLocation) in matchedKeys)
            {
                log($"Migrating legacy Dart installation '{displayName}' ({hive}/{view}/{subName}).");

                var (exePath, _) = SplitCommandLine(effectiveCmd);
                var dirFromExe = !string.IsNullOrWhiteSpace(exePath) ? Path.GetDirectoryName(exePath) : null;
                var candidateDir = !string.IsNullOrWhiteSpace(installLocation) ? installLocation : dirFromExe;
                if (!IsSafeLegacyInstallDirectory(candidateDir, normalizedCurrentRoot) &&
                    !string.IsNullOrWhiteSpace(dirFromExe) && IsSafeLegacyInstallDirectory(dirFromExe, normalizedCurrentRoot))
                    candidateDir = dirFromExe;

                if (!string.IsNullOrWhiteSpace(candidateDir) && IsSafeLegacyInstallDirectory(candidateDir, normalizedCurrentRoot))
                {
                    var normLegacy = NormalizeDir(candidateDir)!;
                    DeleteLegacyDirectoryWithRetry(normLegacy, log);
                    RemoveStaleShortcutsPointingTo(normLegacy, normalizedCurrentRoot, isMachineWide, log);
                }

                try
                {
                    uninstallKey.DeleteSubKeyTree(subName, throwOnMissingSubKey: false);
                    log($"Removed legacy uninstall registry key '{subName}'.");
                    count++;
                }
                catch (Exception ex) { log($"Failed to remove legacy uninstall registry key '{subName}': {ex.Message}"); }
            }
        }
        catch (Exception ex) { log($"Error migrating {hive}/{view} uninstall registry: {ex.Message}"); }
        return count;
    }

    private static bool TryInvokeElevatedMachineCleanup(string? normalizedCurrentRoot, Action<string> log)
    {
        try
        {
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return false;

            var args = string.IsNullOrEmpty(normalizedCurrentRoot)
                ? CleanupHelperSwitchArg
                : $"{CleanupHelperSwitchArg} --current-root \"{normalizedCurrentRoot}\"";
            var started = AdminService.TryRunElevatedProcess(exePath, args, out var exitCode, out var declined, waitTimeoutMs: 12_000);
            if (declined) { log("User declined UAC for machine-wide legacy Dart removal."); return false; }
            if (!started || exitCode is not int code) return false;
            log($"Elevated machine-wide legacy cleanup exited with code {code}.");
            return code == 0;
        }
        catch (Exception ex) { log($"Elevated machine-wide legacy cleanup failed: {ex.Message}"); return false; }
    }

    private static void DeleteLegacyDirectoryWithRetry(string legacyDir, Action<string> log)
    {
        var delayMs = 100;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (!Directory.Exists(legacyDir)) return;
            try { Directory.Delete(legacyDir, recursive: true); log($"Removed legacy install directory '{legacyDir}'."); return; }
            catch { Thread.Sleep(delayMs); delayMs *= 2; }
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(legacyDir, "*", SearchOption.AllDirectories))
                try { File.Delete(file); } catch { }
            foreach (var dir in Directory.EnumerateDirectories(legacyDir, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length))
                try { Directory.Delete(dir, recursive: false); } catch { }
            Directory.Delete(legacyDir, recursive: false);
            log($"Removed legacy install directory '{legacyDir}' (best-effort).");
        }
        catch (Exception ex) { log($"Partially cleaned legacy install directory '{legacyDir}': {ex.Message}"); }
    }

    private static void RemoveStaleShortcutsPointingTo(string legacyDir, string? currentRootDir, bool isMachineWide, Action<string> log)
    {
        var desktop = Environment.GetFolderPath(isMachineWide ? Environment.SpecialFolder.CommonDesktopDirectory : Environment.SpecialFolder.DesktopDirectory);
        var programs = Environment.GetFolderPath(isMachineWide ? Environment.SpecialFolder.CommonPrograms : Environment.SpecialFolder.Programs);
        string[] candidateFolders = [desktop, programs, Path.Combine(programs, "Dart")];

        foreach (var folder in candidateFolders.Where(f => !string.IsNullOrWhiteSpace(f) && Directory.Exists(f)))
        {
            try
            {
                foreach (var lnk in Directory.EnumerateFiles(folder, "*Dart*.lnk", SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        if (!ShortcutBytesPointToLegacyDir(File.ReadAllBytes(lnk), legacyDir, currentRootDir)) continue;
                        File.Delete(lnk);
                        log($"Removed stale shortcut '{lnk}'.");
                    }
                    catch { }
                }
                if (string.Equals(Path.GetFileName(folder), "Dart", StringComparison.OrdinalIgnoreCase) && !Directory.EnumerateFileSystemEntries(folder).Any())
                    Directory.Delete(folder, recursive: false);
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
        try { procs = Process.GetProcessesByName(processName); } catch { return; }

        foreach (var proc in procs)
        {
            try
            {
                if (proc.Id == selfPid) continue;
                string? path = null;
                try { path = proc.MainModule?.FileName; } catch { }

                if (!string.IsNullOrEmpty(excludeRootDir) && !string.IsNullOrEmpty(path) && IsPathInsideDirectory(path, excludeRootDir)) continue;
                if (!string.IsNullOrEmpty(excludeRootDir) && string.IsNullOrEmpty(path) && string.Equals(processName, "Dart", StringComparison.OrdinalIgnoreCase)) continue;

                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(3000);
                log($"Stopped external {processName} process (PID {proc.Id}).");
            }
            catch { }
            finally { try { proc.Dispose(); } catch { } }
        }
    }

    private static void RemoveStaleAutoStartEntries(string? normalizedCurrentRoot, Action<string> log)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(AutoLaunchService.RunSubKey, writable: true);
            if (key?.GetValue(AutoLaunchService.RunValueName) is string rawVal && !string.IsNullOrWhiteSpace(rawVal))
            {
                var (exePath, _) = SplitCommandLine(rawVal);
                if (string.IsNullOrEmpty(normalizedCurrentRoot) || string.IsNullOrEmpty(exePath) || !IsPathInsideDirectory(exePath, normalizedCurrentRoot))
                {
                    key.DeleteValue(AutoLaunchService.RunValueName, throwOnMissingValue: false);
                    log("Removed stale HKCU Run auto-start entry.");
                }
            }
        }
        catch { }

        try
        {
            if (TaskSchedulerCom.TryGetTaskXml(AppConstants.AutoStartTaskName, out var xmlText) &&
                (string.IsNullOrEmpty(normalizedCurrentRoot) || !xmlText.Contains(normalizedCurrentRoot, StringComparison.OrdinalIgnoreCase)) &&
                TaskSchedulerCom.DeleteTask(AppConstants.AutoStartTaskName) >= 0)
            {
                log("Removed stale Dart-AutoStart scheduled task.");
            }
        }
        catch { }
    }

    private static bool PathsOverlap(string fullPath, string? otherDir)
    {
        var norm = NormalizeDir(otherDir);
        return !string.IsNullOrEmpty(norm) && (IsPathInsideDirectory(fullPath, norm) || IsPathInsideDirectory(norm, fullPath));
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
        catch { return false; }
    }
}
