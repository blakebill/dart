using System.Text;
using Dart.Core.SystemIntegration;
using Xunit;

namespace Dart.Tests;

public sealed class LegacyMigrationTests
{
    [Theory]
    [InlineData("\"C:\\Users\\alice\\AppData\\Local\\Programs\\Dart\\Uninstall Dart.exe\" /currentuser", "C:\\Users\\alice\\AppData\\Local\\Programs\\Dart\\Uninstall Dart.exe", "/currentuser")]
    [InlineData("C:\\Program Files\\Dart\\unins000.exe /SILENT", "C:\\Program Files\\Dart\\unins000.exe", "/SILENT")]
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
            Assert.False(LegacyInstallMigrationService.IsSafeLegacyInstallDirectory(Path.Combine(tempRoot, "Programs"), velopackDir, appDataDir));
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
}
