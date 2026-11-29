using Dart.Core.Storage;
using Dart.Core.SystemIntegration;
using Velopack.Locators;

namespace Dart.App.Services;

/// <summary>
/// Registers Velopack install/update/uninstall lifecycle hooks at the very top of <c>Program.Main</c>
/// (immediately after <c>ElevatedTunHelperServer.IsHelperInvocation</c>).
/// </summary>
public static class VelopackLifecycle
{
    public static void OnAfterInstall(string version)
    {
        Log($"OnAfterInstallFastCallback started for v{version}.");
        var rootDir = ResolveCurrentVelopackRootDir();
        var result = LegacyInstallMigrationService.CleanupLegacyInstallations(rootDir, Log);
        Log($"OnAfterInstallFastCallback completed (legacy migrated={result.UninstalledCount}).");
    }

    public static void OnAfterUpdate(string version)
    {
        Log($"Updated to v{version}.");
        try
        {
            var dir = FileUtils.ResolveAppDataDirectory();
            var markerPath = Path.Combine(dir, Dart.Core.Models.ReleaseNotesCatalog.PendingUpdateMarkerFileName);
            FileUtils.WriteTextAtomic(markerPath, version?.Trim() ?? "");
        }
        catch { }
    }

    public static void OnBeforeUninstall(string version)
    {
        Log($"OnBeforeUninstallFastCallback started for v{version}.");
        LegacyInstallMigrationService.CleanupSystemArtifactsOnUninstall(Log);
        Log("OnBeforeUninstallFastCallback completed.");
    }

    public static void OnFirstRun(string version) => Log($"First run of Velopack install v{version}.");

    public static void LogWarning(string message) => Log(message);

    private static string? ResolveCurrentVelopackRootDir()
    {
        try
        {
            if (VelopackLocator.IsCurrentSet && !string.IsNullOrWhiteSpace(VelopackLocator.Current.RootAppDir))
                return VelopackLocator.Current.RootAppDir;
        }
        catch { }

        try
        {
            var baseDir = AppContext.BaseDirectory.TrimEnd('\\');
            var parent = Path.GetDirectoryName(baseDir);
            if (!string.IsNullOrEmpty(parent) && File.Exists(Path.Combine(parent, "Update.exe")))
                return parent;
            return baseDir;
        }
        catch
        {
            return null;
        }
    }

    private static void Log(string message)
    {
        try
        {
            var dir = FileUtils.ResolveAppDataDirectory();
            var logPath = Path.Combine(dir, "velopack-lifecycle.log");
            var info = new FileInfo(logPath);
            if (info.Exists && info.Length > 256 * 1024)
                FileUtils.ReplaceFile(logPath, logPath + ".old");
            File.AppendAllText(logPath, $"[{DateTimeOffset.Now:O}] {message}\n");
        }
        catch { }
    }
}
