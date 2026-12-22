using System.Text;
using Dart.Core.Services;
using Dart.Core.Storage;
using Xunit;

namespace Dart.Tests;

public sealed class LegacyMigrationTests
{
    [Theory]
    [InlineData(
        "\"C:\\Users\\alice\\AppData\\Local\\Programs\\Dart\\Uninstall Dart.exe\" /currentuser",
        "C:\\Users\\alice\\AppData\\Local\\Programs\\Dart\\Uninstall Dart.exe",
        "/currentuser")]
    [InlineData(
        "C:\\Program Files\\Dart\\unins000.exe /SILENT",
        "C:\\Program Files\\Dart\\unins000.exe",
        "/SILENT")]
    [InlineData("\"C:\\Apps\\Dart\\unins001.exe\"", "C:\\Apps\\Dart\\unins001.exe", "")]
    [InlineData("", "", "")]
    public void SplitCommandLine_ParsesQuotedAndUnquotedUninstallCommands(string raw, string expectedExe, string expectedArgs)
    {
        var (exe, args) = LegacyInstallMigrationService.SplitCommandLine(raw);
        Assert.Equal(expectedExe, exe);
        Assert.Equal(expectedArgs, args);
    }

    [Theory]
    [InlineData("unins000.exe", true)]
    [InlineData("UNINS012.EXE", true)]
    [InlineData("Uninstall Dart.exe", false)]
    [InlineData("uninstall.exe", false)]
    [InlineData("unins00.exe", false)]
    public void IsInnoUninstallerFileName_DistinguishesInnoFromNsis(string fileName, bool expected)
    {
        Assert.Equal(expected, LegacyInstallMigrationService.IsInnoUninstallerFileName(fileName));
    }

    [Fact]
    public void IsLegacyDartUninstallEntry_MatchesElectronAndInno_ExcludesVelopackAndSdk()
    {
        const string velopackRoot = @"C:\Users\alice\AppData\Local\Dart";

        // Legacy Electron 0.9.9 NSIS (HKCU)
        Assert.True(LegacyInstallMigrationService.IsLegacyDartUninstallEntry(
            "com.blakebill.dart",
            "Dart",
            "blakebill",
            "\"C:\\Users\\alice\\AppData\\Local\\Programs\\Dart\\Uninstall Dart.exe\" /currentuser",
            velopackRoot));

        // Legacy Electron 0.9.9 NSIS (HKLM)
        Assert.True(LegacyInstallMigrationService.IsLegacyDartUninstallEntry(
            "dart-app-guid",
            "Dart Network Control",
            "blakebill",
            "\"C:\\Program Files\\Dart\\Uninstall Dart.exe\" /allusers",
            velopackRoot));

        // Legacy Inno Setup 1.0.x
        Assert.True(LegacyInstallMigrationService.IsLegacyDartUninstallEntry(
            LegacyInstallMigrationService.LegacyInnoUninstallKeyName,
            "Dart Network Control",
            "blakebill",
            "\"C:\\Users\\alice\\AppData\\Local\\Programs\\Dart\\unins000.exe\"",
            velopackRoot));

        // MUST EXCLUDE Velopack's own uninstall entry
        Assert.False(LegacyInstallMigrationService.IsLegacyDartUninstallEntry(
            "Dart",
            "Dart Network Control",
            "blakebill",
            "\"C:\\Users\\alice\\AppData\\Local\\Dart\\Update.exe\" --uninstall",
            velopackRoot));

        // MUST EXCLUDE any entry whose executable is inside the current Velopack root directory
        Assert.False(LegacyInstallMigrationService.IsLegacyDartUninstallEntry(
            LegacyInstallMigrationService.LegacyInnoUninstallKeyName,
            "Dart Network Control",
            "blakebill",
            "\"C:\\Users\\alice\\AppData\\Local\\Dart\\unins000.exe\"",
            velopackRoot));

        // MUST EXCLUDE Google Dart SDK
        Assert.False(LegacyInstallMigrationService.IsLegacyDartUninstallEntry(
            "Google.DartSDK",
            "Dart SDK",
            "Google",
            "\"C:\\tools\\dart-sdk\\uninstall.exe\"",
            velopackRoot));

        // MUST EXCLUDE msiexec
        Assert.False(LegacyInstallMigrationService.IsLegacyDartUninstallEntry(
            "SomeMsiGuid",
            "Dart",
            "blakebill",
            "msiexec.exe /x {12345678-1234-1234-1234-1234567890AB}",
            velopackRoot));
    }

    [Fact]
    public void IsSafeLegacyInstallDirectory_ValidatesMarkersAndProtectsUserAndVelopackPaths()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"dart-mig-test-{Guid.NewGuid():N}");
        try
        {
            var legacyInnoDir = Path.Combine(tempRoot, "Programs", "Dart");
            var legacyElectronDir = Path.Combine(tempRoot, "Electron", "Dart Network Control");
            var velopackDir = Path.Combine(tempRoot, "Velopack", "Dart");
            var appDataDir = Path.Combine(tempRoot, "Roaming", "Dart");
            var unrelatedDir = Path.Combine(tempRoot, "OtherFolder");

            Directory.CreateDirectory(legacyInnoDir);
            Directory.CreateDirectory(Path.Combine(legacyElectronDir, "resources"));
            Directory.CreateDirectory(velopackDir);
            Directory.CreateDirectory(appDataDir);
            Directory.CreateDirectory(unrelatedDir);

            File.WriteAllText(Path.Combine(legacyInnoDir, "unins000.exe"), "stub");
            File.WriteAllText(Path.Combine(legacyElectronDir, "resources", "app.asar"), "stub");
            File.WriteAllText(Path.Combine(velopackDir, "Update.exe"), "stub");
            File.WriteAllText(Path.Combine(velopackDir, "Dart.exe"), "stub");
            File.WriteAllText(Path.Combine(appDataDir, "Dart.exe"), "stub");
            File.WriteAllText(Path.Combine(unrelatedDir, "Dart.exe"), "stub");

            Assert.True(LegacyInstallMigrationService.IsSafeLegacyInstallDirectory(legacyInnoDir, velopackDir, appDataDir));
            Assert.True(LegacyInstallMigrationService.IsSafeLegacyInstallDirectory(legacyElectronDir, velopackDir, appDataDir));

            // Must reject Velopack root, AppData\Dart, unrelated folder name, and parent directory
            Assert.False(LegacyInstallMigrationService.IsSafeLegacyInstallDirectory(velopackDir, velopackDir, appDataDir));
            Assert.False(LegacyInstallMigrationService.IsSafeLegacyInstallDirectory(appDataDir, velopackDir, appDataDir));
            Assert.False(LegacyInstallMigrationService.IsSafeLegacyInstallDirectory(unrelatedDir, velopackDir, appDataDir));
            Assert.False(LegacyInstallMigrationService.IsSafeLegacyInstallDirectory(
                Path.Combine(tempRoot, "Programs"), velopackDir, appDataDir));
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ShortcutBytesPointToLegacyDir_MatchesLegacyAndProtectsVelopackShortcut()
    {
        const string legacyDir = @"C:\Users\alice\AppData\Local\Programs\Dart";
        const string velopackDir = @"C:\Users\alice\AppData\Local\Dart";

        var legacyLnk = Encoding.Unicode.GetBytes(@"C:\Users\alice\AppData\Local\Programs\Dart\Dart.exe");
        var velopackLnk = Encoding.Unicode.GetBytes(@"C:\Users\alice\AppData\Local\Dart\current\Dart.exe");

        Assert.True(LegacyInstallMigrationService.ShortcutBytesPointToLegacyDir(legacyLnk, legacyDir, velopackDir));
        Assert.False(LegacyInstallMigrationService.ShortcutBytesPointToLegacyDir(velopackLnk, legacyDir, velopackDir));
    }

    [Fact]
    public void IsPathInsideInstallRoot_VelopackLayout_MatchesInstallTreeAndRejectsSiblingsAndExternal()
    {
        var token = Guid.NewGuid().ToString("N");
        var tempRoot = Path.Combine(Path.GetTempPath(), $"dart-velopack-root-{token}");
        var siblingDir = tempRoot + "-other";
        var externalDir = Path.Combine(Path.GetTempPath(), $"dart-external-{token}");
        try
        {
            var currentDir = Path.Combine(tempRoot, "current");
            var packagesDir = Path.Combine(tempRoot, "packages");
            Directory.CreateDirectory(currentDir);
            Directory.CreateDirectory(packagesDir);
            Directory.CreateDirectory(siblingDir);
            Directory.CreateDirectory(externalDir);
            File.WriteAllText(Path.Combine(tempRoot, "Update.exe"), "stub");

            Assert.True(FileUtils.IsPathInsideInstallRoot(tempRoot, currentDir));
            Assert.True(FileUtils.IsPathInsideInstallRoot(tempRoot + Path.DirectorySeparatorChar, currentDir));
            Assert.True(FileUtils.IsPathInsideInstallRoot(currentDir, currentDir));
            Assert.True(FileUtils.IsPathInsideInstallRoot($"\"{currentDir}\"", currentDir));
            Assert.True(FileUtils.IsPathInsideInstallRoot(Path.Combine(packagesDir, "foo.exe"), currentDir));

            Assert.False(FileUtils.IsPathInsideInstallRoot(siblingDir, currentDir));
            Assert.False(FileUtils.IsPathInsideInstallRoot(Path.Combine(siblingDir, "current"), currentDir));
            Assert.False(FileUtils.IsPathInsideInstallRoot(externalDir, currentDir));
            Assert.False(FileUtils.IsPathInsideInstallRoot("https://github.com/blakebill/dart", currentDir));
            Assert.False(FileUtils.IsPathInsideInstallRoot(null, currentDir));
            Assert.False(FileUtils.IsPathInsideInstallRoot("   ", currentDir));
        }
        finally
        {
            TryDeleteDir(tempRoot);
            TryDeleteDir(siblingDir);
            TryDeleteDir(externalDir);
        }
    }

    [Fact]
    public void IsPathInsideInstallRoot_StandaloneLayout_MatchesOnlyAppDirAndChildren()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"dart-standalone-{Guid.NewGuid():N}");
        try
        {
            var appDir = Path.Combine(tempRoot, "app");
            var siblingDir = Path.Combine(tempRoot, "app-other");
            Directory.CreateDirectory(appDir);
            Directory.CreateDirectory(siblingDir);

            Assert.True(FileUtils.IsPathInsideInstallRoot(appDir, appDir));
            Assert.True(FileUtils.IsPathInsideInstallRoot(Path.Combine(appDir, "bin", "fletch.exe"), appDir));

            Assert.False(FileUtils.IsPathInsideInstallRoot(tempRoot, appDir));
            Assert.False(FileUtils.IsPathInsideInstallRoot(siblingDir, appDir));
            Assert.False(FileUtils.IsPathInsideInstallRoot(Path.Combine(siblingDir, "Dart.exe"), appDir));
        }
        finally
        {
            TryDeleteDir(tempRoot);
        }
    }

    [Fact]
    public void ResolveSafeExternalWorkingDirectory_HandlesUrlsExternalAndInternalTargetsAndBlank()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"dart-safe-cwd-{Guid.NewGuid():N}");
        var externalDir = Path.Combine(Path.GetTempPath(), $"dart-safe-ext-{Guid.NewGuid():N}");
        try
        {
            var currentDir = Path.Combine(tempRoot, "current");
            var packagesDir = Path.Combine(tempRoot, "packages");
            Directory.CreateDirectory(currentDir);
            Directory.CreateDirectory(packagesDir);
            Directory.CreateDirectory(externalDir);
            File.WriteAllText(Path.Combine(tempRoot, "Update.exe"), "stub");

            var internalExe = Path.Combine(currentDir, "Dart.exe");
            var internalPkgExe = Path.Combine(packagesDir, "setup.exe");
            var externalExe = Path.Combine(externalDir, "Dart-win-Setup.exe");
            File.WriteAllText(internalExe, "stub");
            File.WriteAllText(internalPkgExe, "stub");
            File.WriteAllText(externalExe, "stub");

            var expectedFallback = Path.TrimEndingDirectorySeparator(Environment.SystemDirectory);
            var expectedExternal = Path.TrimEndingDirectorySeparator(externalDir);

            // URLs must resolve to safe system/temp fallback, never inside install root
            foreach (var url in new[] { "https://github.com/blakebill/dart", "http://example.com/", "mailto:test@example.com" })
            {
                var resolved = FileUtils.ResolveSafeExternalWorkingDirectory(url, currentDir);
                Assert.Equal(expectedFallback, resolved, ignoreCase: true);
                Assert.False(FileUtils.IsPathInsideInstallRoot(resolved, currentDir));
            }

            // External .exe / directory returns the external directory
            Assert.Equal(
                expectedExternal,
                FileUtils.ResolveSafeExternalWorkingDirectory(externalExe, currentDir),
                ignoreCase: true);
            Assert.Equal(
                expectedExternal,
                FileUtils.ResolveSafeExternalWorkingDirectory($"\"{externalExe}\"", currentDir),
                ignoreCase: true);
            Assert.Equal(
                expectedExternal,
                FileUtils.ResolveSafeExternalWorkingDirectory(externalDir + Path.DirectorySeparatorChar, currentDir),
                ignoreCase: true);

            // .exe inside install root must NOT return install root or current\
            var fromInternal = FileUtils.ResolveSafeExternalWorkingDirectory(internalExe, currentDir);
            Assert.Equal(expectedFallback, fromInternal, ignoreCase: true);
            Assert.False(FileUtils.IsPathInsideInstallRoot(fromInternal, currentDir));

            var fromPackages = FileUtils.ResolveSafeExternalWorkingDirectory(internalPkgExe, currentDir);
            Assert.Equal(expectedFallback, fromPackages, ignoreCase: true);
            Assert.False(FileUtils.IsPathInsideInstallRoot(fromPackages, currentDir));

            // Null, blank, and unqualified names return safe fallback
            foreach (var emptyOrUnqualified in new string?[] { null, "", "   ", "schtasks.exe" })
            {
                var resolved = FileUtils.ResolveSafeExternalWorkingDirectory(emptyOrUnqualified, currentDir);
                Assert.Equal(expectedFallback, resolved, ignoreCase: true);
                Assert.False(FileUtils.IsPathInsideInstallRoot(resolved, currentDir));
            }
        }
        finally
        {
            TryDeleteDir(tempRoot);
            TryDeleteDir(externalDir);
        }
    }

    [Fact]
    public void UnpinProcessWorkingDirectoryFromInstallRoot_MovesCurrentDirectoryOutOfVelopackCurrentDir()
    {
        var originalCwd = Environment.CurrentDirectory;
        var token = Guid.NewGuid().ToString("N");
        var tempRoot = Path.Combine(Path.GetTempPath(), $"dart-unpin-{token}");
        var movedRoot = tempRoot + "-moved";
        var externalDir = Path.Combine(Path.GetTempPath(), $"dart-unpin-ext-{token}");
        try
        {
            var currentDir = Path.Combine(tempRoot, "current");
            Directory.CreateDirectory(currentDir);
            Directory.CreateDirectory(externalDir);
            File.WriteAllText(Path.Combine(tempRoot, "Update.exe"), "stub");

            Environment.CurrentDirectory = currentDir;
            FileUtils.UnpinProcessWorkingDirectoryFromInstallRoot(currentDir);

            var afterUnpin = Path.TrimEndingDirectorySeparator(Environment.CurrentDirectory);
            var expectedFallback = FileUtils.ResolveSafeExternalWorkingDirectory(null, currentDir);
            Assert.False(FileUtils.IsPathInsideInstallRoot(afterUnpin, currentDir));
            Assert.Equal(expectedFallback, afterUnpin, ignoreCase: true);

            // Verifies the kernel PEB->CurrentDirectory handle on tempRoot\current was released so Move succeeds
            Directory.Move(tempRoot, movedRoot);
            Assert.True(Directory.Exists(movedRoot));

            // Calling when CWD is already external must leave CWD unchanged
            Environment.CurrentDirectory = externalDir;
            FileUtils.UnpinProcessWorkingDirectoryFromInstallRoot(currentDir);
            Assert.Equal(
                Path.TrimEndingDirectorySeparator(externalDir),
                Path.TrimEndingDirectorySeparator(Environment.CurrentDirectory),
                ignoreCase: true);
        }
        finally
        {
            Environment.CurrentDirectory = originalCwd;
            TryDeleteDir(tempRoot);
            TryDeleteDir(movedRoot);
            TryDeleteDir(externalDir);
        }
    }

    private static void TryDeleteDir(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch { }
    }
}
