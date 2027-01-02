using System.Diagnostics;
using System.Text;
using Dart.Core.Storage;
using Dart.Core.SystemIntegration;
using Microsoft.Win32;
using static System.IO.Path;
using static Dart.Core.Models.AppConstants;
using static Dart.Core.Models.Rt;
using Adm = Dart.Core.SystemIntegration.AdminService;
using Eth = Dart.Core.Runtime.ElevatedTunHelperServer;
using Fu = Dart.Core.Storage.FileUtils;

namespace Dart.Core.Services;

public sealed record LegacyCleanupResult(int UninstalledCount, List<string> Notes);

public static class LegacyInstallMigrationService {
    public const string LegacyInnoUninstallKeyName = "{9B7C5E8E-64D2-4F8B-A19E-D4A7C3E0B102}_is1";
    public const string CleanupHelperSwitchArg = "--cleanup-legacy-install";
    private const string UninstallRoot = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";
    private static readonly string[] LegacyInstallMarkerFiles = ["Dart.exe", "Uninstall Dart.exe", @"resources\app.asar"];
    private readonly record struct Entry(string Sub, string Display, string Cmd, string Location);

    public static bool IsCleanupHelperInvocation(string[] args) => args.Any(static a => a.Equals(CleanupHelperSwitchArg, IC));
    public static int RunCleanupHelper(string[] args) => Try(() => {
        var i = Array.FindIndex(args, static a => a.Equals("--current-root", IC));
        CleanupLegacyInstallations(i >= 0 && i + 1 < args.Length ? args[i + 1].Trim().Trim('"') : null, null, true); return 0;
    }, 1);

    public static LegacyCleanupResult CleanupLegacyInstallations(
        string? currentRootDir, Action<string>? log = null, bool machineWideOnly = false) {
        List<string> notes = []; void Log(string m) { notes.Add(m); Try(() => log?.Invoke(m)); }
        var root = NormalizeDir(currentRootDir);
        var scopes = new List<(RegistryHive Hive, RegistryView View, bool Machine, List<Entry> Items)>(3);
        foreach (var (h, v, m) in new[] { (RegistryHive.CurrentUser, RegistryView.Default, false),
            (RegistryHive.LocalMachine, RegistryView.Registry64, true), (RegistryHive.LocalMachine, RegistryView.Registry32, true) })
            if ((!m ? !machineWideOnly : (v != RegistryView.Registry64 || Environment.Is64BitOperatingSystem))
                && FindEntries(h, v, root, Log) is { Count: > 0 } f) scopes.Add((h, v, m, f));
        if (scopes.Count == 0) return new(0, notes);
        var removed = 0; if (!machineWideOnly) RemoveStaleAutoStart(root, Log);
        var (isAdmin, ranElev) = (Adm.IsAdministrator(), false);
        foreach (var (h, v, m, items) in scopes)
            if (!m || isAdmin) removed += RemoveInHive(h, v, root, m, items, Log);
            else if (!machineWideOnly && !ranElev) { ranElev = true; if (TryRunElevatedCleanup(root, Log)) removed++; }
        return new(removed, notes);
    }
    public static void CleanupSystemArtifactsOnUninstall(Action<string>? log = null) {
        void Log(string m) => Try(() => log?.Invoke(m));
        void Step(string lbl, Action a) { try { a(); } catch (Exception ex) { Log($"{lbl}: {ex.Message}"); } }
        StopProcesses(["fletch", "mihomo"], null, Log);
        Step("System proxy cleanup skipped", () => {
            using var p = new SystemProxyService(new AppStore());
            p.HealStaleProxyOnBootAsync().GetAwaiter().GetResult(); Log("Verified and restored Windows system proxy state on uninstall.");
        });
        Step("AutoStart cleanup skipped", () => {
            AutoLaunchService.ApplyAsync(false, false, false).GetAwaiter().GetResult();
            Log("Cleaned up Dart-AutoStart task and Run key.");
        });
        Step("CLI PATH cleanup skipped", () => CliEnvironmentService.CleanupOnUninstall(Log));
        Step("DartTunService cleanup error", () => {
            if (!Eth.IsServiceInstalledOrStaged()) return;
            if (Adm.IsAdministrator()) { Eth.UninstallService(); Log("Uninstalled DartTunService directly (elevated)."); } else if ((Eth.ResolveSourceHelperExecutablePath() ?? Environment.ProcessPath) is { Length: > 0 } exe && File.Exists(exe))
                if (Adm.TryRunElevatedProcess(exe, Eth.UninstallServiceSwitchArg, out var c, out var dec, waitTimeoutMs: 10_000))
                    Log($"Invoked elevated DartTunService uninstall (exit={c}).");
                else if (dec) Log("User declined UAC for DartTunService removal.");
        });
    }

    public static (string ExePath, string ExistingArgs) SplitCommandLine(string? rawCmd) {
        var s = (rawCmd ?? "").Trim(); if (s.Length == 0) return ("", "");
        if (s[0] == '"') return s.IndexOf('"', 1) is > 0 and var q ? (s[1..q].Trim(), s[(q + 1)..].Trim()) : (s[1..].Trim(), "");
        if (File.Exists(s)) return (s, "");
        if (s.IndexOf(".exe", IC) is > 0 and var ei) return (s[..(ei + 4)].Trim(), s[(ei + 4)..].Trim());
        return s.IndexOf(' ') is > 0 and var sp ? (s[..sp].Trim(), s[(sp + 1)..].Trim()) : (s, "");
    }
    public static bool IsInnoUninstallerFileName(string? fileName) =>
        HasText(fileName) && fileName.AsSpan().Trim() is { Length: 12 } s && s.StartsWith("unins", IC)
        && s.EndsWith(".exe", IC) && char.IsAsciiDigit(s[5]) && char.IsAsciiDigit(s[6]) && char.IsAsciiDigit(s[7]);
    public static bool IsLegacyDartUninstallEntry(
        string? subKeyName, string? displayName, string? publisher, string? uninstallCmd, string? currentRootDir) {
        var cmd = (uninstallCmd ?? "").Trim().ToLowerInvariant();
        if (cmd.Length == 0 || cmd.Contains("msiexec", Ord) || (cmd.Contains("update.exe", Ord) && cmd.Contains("--uninstall", Ord)))
            return false;
        var (exe, root) = (SplitCommandLine(uninstallCmd).ExePath, NormalizeDir(currentRootDir));
        if (!string.IsNullOrEmpty(root) && exe.Length > 0 && IsPathInsideDirectory(exe, root)) return false;
        if ((subKeyName ?? "").Trim().Equals(LegacyInnoUninstallKeyName, IC)) return true;
        var (name, pub) = ((displayName ?? "").Trim().ToLowerInvariant(), (publisher ?? "").Trim().ToLowerInvariant());
        var isDart = name.Length > 0 && !name.Contains("sdk", Ord) && (name is "dart" or "dart network control"
            || name.StartsWith("dart ", Ord) || name.StartsWith("dart network control", Ord));
        return isDart && (pub.Contains("blakebill", Ord) || pub.Contains("dart", Ord)
            || cmd.Contains("uninstall dart", Ord) || cmd.Contains(@"\dart\", Ord) || cmd.Contains(@"\dart network control\", Ord));
    }
    public static bool IsSafeLegacyInstallDirectory(string? dirPath, string? currentRootDir, string? appDataDartDir = null) {
        if (Blank(dirPath) || !IsPathFullyQualified(dirPath) || NormalizeDir(dirPath) is not { Length: > 3 } full
            || !Directory.Exists(full)) return false;
        var leaf = GetFileName(full);
        if (!leaf.Equals("Dart", IC) && !leaf.Equals("Dart Network Control", IC)) return false;
        var appData = appDataDartDir ?? Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Dart");
        if (Fu.HasReparsePointInPath(full) || File.Exists(Combine(full, "Update.exe"))
            || PathsOverlap(full, currentRootDir) || PathsOverlap(full, appData)
            || PathsOverlap(full, Eth.ProtectedServiceDirectory)) return false;
        return Try(() => LegacyInstallMarkerFiles.Any(f => File.Exists(Combine(full, f)))
            || Directory.EnumerateFiles(full, "unins*.exe").Any(static f => IsInnoUninstallerFileName(GetFileName(f))));
    }
    internal static bool ShortcutBytesPointToLegacyDir(ReadOnlySpan<byte> lnkBytes, string legacyDir, string? currentRootDir) {
        var legacy = legacyDir?.Trim().TrimEnd('\\') ?? ""; if (lnkBytes.IsEmpty || legacy.Length == 0) return false;
        string u16 = Encoding.Unicode.GetString(lnkBytes), lat = Encoding.Latin1.GetString(lnkBytes);
        var cur = NormalizeDir(currentRootDir);
        return (string.IsNullOrEmpty(cur) || (!u16.Contains(cur, IC) && !lat.Contains(cur, IC)))
            && (u16.Contains(legacy, IC) || lat.Contains(legacy, IC));
    }

    private static void WithKey(RegistryHive h, RegistryView v, bool w, Action<string>? log, Action<RegistryKey> body) {
        try { using var bk = RegistryKey.OpenBaseKey(h, v); using var k = bk.OpenSubKey(UninstallRoot, w); if (k != null) body(k); } catch (Exception ex) { log?.Invoke($"Error migrating {h}/{v} uninstall registry: {ex.Message}"); }
    }
    private static List<Entry> FindEntries(RegistryHive h, RegistryView v, string? root, Action<string>? log) {
        List<Entry> list = [];
        WithKey(h, v, false, log, key => {
            foreach (var sub in key.GetSubKeyNames()) try {
                    using var sk = key.OpenSubKey(sub, false); if (sk == null) continue;
                    var q = sk.GetValue("QuietUninstallString") as string ?? "";
                    var cmd = HasText(q) ? q : sk.GetValue("UninstallString") as string ?? "";
                    var (d, p) = (sk.GetValue("DisplayName") as string ?? "", sk.GetValue("Publisher") as string ?? "");
                    if (IsLegacyDartUninstallEntry(sub, d, p, cmd, root))
                        list.Add(new(sub, d, cmd, sk.GetValue("InstallLocation") as string ?? ""));
                } catch (Exception ex) { log?.Invoke($"Error inspecting uninstall key {sub}: {ex.Message}"); }
        });
        return list;
    }
    private static int RemoveInHive(
        RegistryHive h, RegistryView v, string? root, bool machine, List<Entry> entries, Action<string> log) {
        var count = 0;
        WithKey(h, v, true, log, key => {
            foreach (var e in entries) {
                log($"Migrating legacy Dart installation '{e.Display}' ({h}/{v}/{e.Sub}).");
                var exeDir = SplitCommandLine(e.Cmd).ExePath is { Length: > 0 } ep ? GetDirectoryName(ep) : null;
                var dir = HasText(e.Location) ? e.Location : exeDir;
                if (!IsSafeLegacyInstallDirectory(dir, root) && IsSafeLegacyInstallDirectory(exeDir, root)) dir = exeDir;
                if (IsSafeLegacyInstallDirectory(dir, root)) {
                    var leg = NormalizeDir(dir)!;
                    if (StopProcesses(["Dart", "fletch", "mihomo"], leg, log)) Thread.Sleep(250);
                    DeleteDirWithRetry(leg, log); RemoveStaleShortcuts(leg, root, machine, log);
                }
                try { key.DeleteSubKeyTree(e.Sub, false); log($"Removed legacy uninstall registry key '{e.Sub}'."); count++; } catch (Exception ex) { log($"Failed to remove legacy uninstall registry key '{e.Sub}': {ex.Message}"); }
            }
        });
        return count;
    }
    private static bool TryRunElevatedCleanup(string? root, Action<string> log) {
        try {
            if (Environment.ProcessPath is not { Length: > 0 } exe || !File.Exists(exe)) return false;
            var args = string.IsNullOrEmpty(root) ? CleanupHelperSwitchArg : $"{CleanupHelperSwitchArg} --current-root \"{root}\"";
            var ok = Adm.TryRunElevatedProcess(exe, args, out var code, out var dec, waitTimeoutMs: 12_000);
            if (dec) { log("User declined UAC for machine-wide legacy Dart removal."); return false; }
            if (!ok || code is not int c) return false;
            log($"Elevated machine-wide legacy cleanup exited with code {c}."); return c == 0;
        } catch (Exception ex) { log($"Elevated machine-wide legacy cleanup failed: {ex.Message}"); return false; }
    }
    private static void DeleteDirWithRetry(string dir, Action<string> log) {
        for (int i = 0, d = 100; i < 5 && Directory.Exists(dir); i++, d *= 2)
            try { Directory.Delete(dir, true); log($"Removed legacy install directory '{dir}'."); return; } catch { Thread.Sleep(d); }
        if (!Directory.Exists(dir)) return;
        try {
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)) Try(() => File.Delete(f));
            foreach (var s in Directory.EnumerateDirectories(dir, "*", SearchOption.AllDirectories)
                .OrderByDescending(static x => x.Length)) Try(() => Directory.Delete(s, false));
            Directory.Delete(dir, false); log($"Removed legacy install directory '{dir}' (best-effort).");
        } catch (Exception ex) { log($"Partially cleaned legacy install directory '{dir}': {ex.Message}"); }
    }
    private static void RemoveStaleShortcuts(string legacyDir, string? root, bool machine, Action<string> log) {
        var desk = Environment.GetFolderPath(machine ? Environment.SpecialFolder.CommonDesktopDirectory : Environment.SpecialFolder.DesktopDirectory);
        var progs = Environment.GetFolderPath(machine ? Environment.SpecialFolder.CommonPrograms : Environment.SpecialFolder.Programs);
        foreach (var dir in (ReadOnlySpan<string>)[desk, progs, Combine(progs, "Dart")])
            if (HasText(dir) && Directory.Exists(dir)) Try(() => {
                foreach (var lnk in Directory.EnumerateFiles(dir, "*Dart*.lnk", SearchOption.TopDirectoryOnly)) Try(() => {
                    if (!ShortcutBytesPointToLegacyDir(File.ReadAllBytes(lnk), legacyDir, root)) return;
                    File.Delete(lnk); log($"Removed stale shortcut '{lnk}'.");
                });
                if (EqIc(GetFileName(dir), "Dart") && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir, false);
            });
    }
    private static bool StopProcesses(ReadOnlySpan<string> names, string? reqDir, Action<string> log) {
        var (selfPid, stopped) = (Environment.ProcessId, false);
        foreach (var name in names)
            if (Try(() => Process.GetProcessesByName(name)) is { } procs)
                foreach (var p in procs) try {
                        if (p.Id == selfPid || (reqDir != null && (Try(() => p.MainModule?.FileName) is not { Length: > 0 } path
                            || !IsPathInsideDirectory(path, reqDir)))) continue;
                        p.Kill(true); p.WaitForExit(3000); stopped = true;
                        var lbl = reqDir != null ? $"legacy {name} process in '{reqDir}'" : $"external {name} process";
                        log($"Stopped {lbl} (PID {p.Id}).");
                    } catch { } finally { Try(p.Dispose); }
        return stopped;
    }
    private static void RemoveStaleAutoStart(string? root, Action<string> log) {
        Try(() => {
            using var k = Registry.CurrentUser.OpenSubKey(AutoLaunchService.RunSubKey, true);
            if (k?.GetValue(AutoLaunchService.RunValueName) is not string raw || Blank(raw)) return;
            var exe = SplitCommandLine(raw).ExePath;
            if (!string.IsNullOrEmpty(root) && exe.Length > 0 && IsPathInsideDirectory(exe, root)) return;
            k.DeleteValue(AutoLaunchService.RunValueName, false); log("Removed stale HKCU Run auto-start entry.");
        });
        Try(() => {
            if (TaskSchedulerCom.TryGetTaskXml(AutoStartTaskName, out var xml) && (string.IsNullOrEmpty(root) || !xml.Contains(root, IC))
                && TaskSchedulerCom.DeleteTask(AutoStartTaskName) >= 0) log("Removed stale Dart-AutoStart scheduled task.");
        });
    }
    private static bool PathsOverlap(string a, string? b) =>
        NormalizeDir(b) is { Length: > 0 } n && (IsPathInsideDirectory(a, n) || IsPathInsideDirectory(n, a));
    private static string? NormalizeDir(string? d) => Blank(d) ? null
        : Try(() => GetFullPath(d.Trim().Trim('"')).TrimEnd('\\'), d.Trim().Trim('"').TrimEnd('\\'));
    internal static bool IsPathInsideDirectory(string filePath, string normalizedDir) =>
        FileUtils.IsPathUnderDirectory(filePath, normalizedDir)
        || Try(() => EqIc(GetFullPath(filePath.Trim().Trim('"')).TrimEnd('\\'), normalizedDir));
}
