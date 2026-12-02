using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Dart.Core.Models;
using Dart.Core.Serialization;
using Dart.Core.Storage;
using Dart.Core.SystemIntegration;
using Microsoft.Win32.SafeHandles;

namespace Dart.Core.Runtime;

public static partial class ElevatedTunHelperServer
{
    // ==================== SERVICE INSTALL / UNINSTALL / QUERY HELPERS ====================

    internal static bool CanStartInstalledServiceWithoutElevation(string? currentCoreBin = null)
    {
        try
        {
            var exePath = Environment.ProcessPath;
            var ownerSid = WindowsIdentity.GetCurrent().User?.Value;
            if (string.IsNullOrWhiteSpace(exePath) || string.IsNullOrWhiteSpace(ownerSid))
                return false;
            return IsServiceInstalledAndMatching(exePath, currentCoreBin, ownerSid, out _);
        }
        catch
        {
            return false;
        }
    }

    internal static bool IsServiceInstalledAndMatching(string exePath, string ownerSid, out uint currentState) =>
        IsServiceInstalledAndMatching(exePath, currentCoreBin: null, ownerSid, out currentState);

    internal static bool IsServiceInstalledAndMatching(string exePath, string? currentCoreBin, string ownerSid, out uint currentState)
    {
        currentState = 0;
        if (!File.Exists(ProtectedServiceExePath) || HasReparsePointInPath(ProtectedServiceExePath))
            return false;
        if (!FilesHaveSameSha256(exePath, ProtectedServiceExePath))
            return false;

        if (!string.IsNullOrWhiteSpace(currentCoreBin) && File.Exists(currentCoreBin))
        {
            var binName = Path.GetFileName(currentCoreBin);
            if (!IsPermittedCoreBinaryName(binName))
                return false;
            var protectedCore = Path.Combine(ProtectedServiceDirectory, binName);
            if (!File.Exists(protectedCore) || HasReparsePointInPath(protectedCore))
                return false;
            if (!FilesHaveSameSha256(currentCoreBin, protectedCore))
                return false;
        }
        else
        {
            var hasMihomo = File.Exists(ProtectedServiceMihomoPath) && !HasReparsePointInPath(ProtectedServiceMihomoPath);
            var hasFletch = File.Exists(ProtectedServiceFletchPath) && !HasReparsePointInPath(ProtectedServiceFletchPath);
            if (!hasMihomo && !hasFletch)
                return false;
        }

        var scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == 0) return false;
        try
        {
            var svc = OpenServiceW(scm, ServiceName, SERVICE_QUERY_CONFIG | SERVICE_QUERY_STATUS);
            if (svc == 0) return false;
            try
            {
                if (QueryServiceStatus(svc, out var status))
                    currentState = status.dwCurrentState;

                var expectedCmd = BuildServiceBinaryCommand(ProtectedServiceExePath, ownerSid);
                if (!TryQueryServiceConfig(svc, out var binPath, out var startAccount))
                    return false;

                var cmdMatches = string.Equals(binPath.Trim(), expectedCmd, StringComparison.OrdinalIgnoreCase);
                var isLocalSystem = string.IsNullOrWhiteSpace(startAccount) ||
                                    string.Equals(startAccount.Trim(), "LocalSystem", StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(startAccount.Trim(), @"NT AUTHORITY\LocalSystem", StringComparison.OrdinalIgnoreCase);
                return cmdMatches && isLocalSystem;
            }
            finally
            {
                CloseServiceHandle(svc);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    internal static bool TryStartInstalledServiceWithoutElevation(out int win32Error)
    {
        win32Error = 0;
        var scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == 0)
        {
            win32Error = Marshal.GetLastWin32Error();
            return false;
        }
        try
        {
            var svc = OpenServiceW(scm, ServiceName, SERVICE_QUERY_STATUS | SERVICE_START);
            if (svc == 0)
            {
                win32Error = Marshal.GetLastWin32Error();
                return false;
            }
            try
            {
                if (QueryServiceStatus(svc, out var st) && st.dwCurrentState == SERVICE_RUNNING)
                    return true;

                if (!StartServiceW(svc, 0, 0))
                {
                    var err = Marshal.GetLastWin32Error();
                    if (err != ERROR_SERVICE_ALREADY_RUNNING)
                    {
                        win32Error = err;
                        return false;
                    }
                }

                return WaitForServiceState(svc, SERVICE_RUNNING, 12_000, out win32Error);
            }
            finally
            {
                CloseServiceHandle(svc);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    public static void InstallAndStartService(string ownerSid, string? coreBinPath = null, string? runtimeDir = null)
    {
        var validatedSid = new SecurityIdentifier(ownerSid.Trim()).Value;
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            throw new InvalidOperationException("Cannot locate Dart.exe to install Dart TUN service.");

        var resolvedMihomo = ResolveCoreForServiceInstall(exePath, coreBinPath, AppConstants.MihomoBinaryName, runtimeDir);
        var resolvedFletch = ResolveCoreForServiceInstall(exePath, coreBinPath, AppConstants.FletchBinaryName, runtimeDir);
        if (resolvedMihomo == null && resolvedFletch == null)
            throw new FileNotFoundException("Cannot locate mihomo.exe or fletch.exe to stage into protected Dart TUN service directory.");

        // While elevated, also migrate any legacy HighestAvailable or old-path \Dart-AutoStart task
        // to the current user-facing Dart.exe with LeastPrivilege so future reboots always launch this install.
        AutoLaunchService.TryMigrateExistingTaskForInstalledExe(exePath);

        var scm = OpenSCManagerW(null, null, SC_MANAGER_ALL_ACCESS);
        if (scm == 0)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to open Service Control Manager.");
        try
        {
            // Stop and remove any running service FIRST so the old core cleanly releases its Wintun
            // session/adapter BEFORE we inspect or remove any broken Wintun devnodes or overwrite binaries.
            RemoveExistingService(scm);

            // Give Windows PnP a brief moment to finish closing the previous adapter cleanly,
            // then clean up any remaining disconnected/wedged Dart-only Wintun devnodes.
            Thread.Sleep(250);
            TunAdapterService.CleanupBrokenDartTunAdaptersAsync().GetAwaiter().GetResult();

            StageProtectedServiceBinaries(exePath, resolvedMihomo, resolvedFletch);

            var binCmd = BuildServiceBinaryCommand(ProtectedServiceExePath, validatedSid);
            var svc = CreateServiceW(
                scm,
                ServiceName,
                ServiceDisplayName,
                SERVICE_ALL_ACCESS,
                SERVICE_WIN32_OWN_PROCESS,
                SERVICE_DEMAND_START,
                SERVICE_ERROR_NORMAL,
                binCmd,
                lpLoadOrderGroup: null,
                lpdwTagId: 0,
                lpDependencies: null,
                lpServiceStartName: null, // LocalSystem (NT AUTHORITY\SYSTEM)
                lpPassword: null);

            if (svc == 0)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to create DartTunService.");

            try
            {
                var sddl = BuildServiceDaclSddl(validatedSid);
                if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, SDDL_REVISION_1, out var sdPtr, out _))
                {
                    var err = Marshal.GetLastWin32Error();
                    DeleteService(svc);
                    throw new Win32Exception(err, "Failed to build DartTunService security descriptor.");
                }
                try
                {
                    if (!SetServiceObjectSecurity(svc, DACL_SECURITY_INFORMATION, sdPtr))
                    {
                        var err = Marshal.GetLastWin32Error();
                        DeleteService(svc);
                        throw new Win32Exception(err, "Failed to apply DartTunService DACL.");
                    }
                }
                finally
                {
                    LocalFree(sdPtr);
                }

                if (!StartServiceW(svc, 0, 0))
                {
                    var err = Marshal.GetLastWin32Error();
                    if (err != ERROR_SERVICE_ALREADY_RUNNING)
                        throw new Win32Exception(err, "Failed to start DartTunService.");
                }

                if (!WaitForServiceState(svc, SERVICE_RUNNING, 15_000, out var waitErr))
                    throw new Win32Exception(waitErr, "Timed out waiting for DartTunService to start.");
            }
            finally
            {
                CloseServiceHandle(svc);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    internal static string? ResolveCoreForServiceInstall(string dartExePath, string? preferredCorePath, string targetFileName, string? runtimeDir = null)
    {
        if (!string.IsNullOrWhiteSpace(preferredCorePath))
        {
            var full = Path.GetFullPath(preferredCorePath.Trim().Trim('"'));
            if (string.Equals(Path.GetFileName(full), targetFileName, StringComparison.OrdinalIgnoreCase) &&
                File.Exists(full) && !HasReparsePointInPath(full))
            {
                return full;
            }
        }

        var isFletch = string.Equals(targetFileName, AppConstants.FletchBinaryName, StringComparison.OrdinalIgnoreCase);
        var subdir = isFletch ? "fletch" : "mihomo";
        var candidates = new List<string>(10);

        // Respect CoreManager precedence: user runtime directories before bundled bin\ directories
        if (!string.IsNullOrWhiteSpace(runtimeDir))
        {
            var rtFull = Path.GetFullPath(runtimeDir.Trim().Trim('"'));
            if (isFletch)
            {
                candidates.Add(Path.Combine(rtFull, "fletch", targetFileName));
                candidates.Add(Path.Combine(rtFull, "fletch", "bin", targetFileName));
                candidates.Add(Path.Combine(rtFull, "core", targetFileName));
                candidates.Add(Path.Combine(rtFull, targetFileName));
            }
            else
            {
                candidates.Add(Path.Combine(rtFull, "core", targetFileName));
                candidates.Add(Path.Combine(rtFull, "core", "bin", targetFileName));
                candidates.Add(Path.Combine(rtFull, "mihomo", targetFileName));
                candidates.Add(Path.Combine(rtFull, targetFileName));
            }
        }

        var appDir = Path.GetDirectoryName(dartExePath) ?? "";
        candidates.Add(Path.Combine(appDir, "bin", subdir, targetFileName));
        candidates.Add(Path.Combine(appDir, "bin", targetFileName));
        candidates.Add(Path.Combine(appDir, "resources", "bin", subdir, targetFileName));

        // Preserve any already-staged non-reparse binary in the protected service directory so switching cores never deletes the other core
        candidates.Add(Path.Combine(ProtectedServiceDirectory, targetFileName));

        foreach (var cand in candidates)
        {
            if (File.Exists(cand) && !HasReparsePointInPath(cand))
                return cand;
        }
        return null;
    }

    private static void StageProtectedServiceBinaries(string sourceDartExe, string? sourceMihomoExe, string? sourceFletchExe)
    {
        var srcDir = Path.GetDirectoryName(Path.GetFullPath(sourceDartExe))
            ?? throw new InvalidOperationException("Cannot resolve Dart executable directory.");
        var dstDir = ProtectedServiceDirectory;

        if (Directory.Exists(dstDir) && HasReparsePointInPath(dstDir))
            throw new InvalidOperationException("Protected service directory cannot be a symlink or junction.");

        Directory.CreateDirectory(dstDir);
        ApplyProtectedDirectoryAcl(dstDir);

        // Preserve existing staged core binaries if they are the chosen source for the opposite core
        var fullDstDir = Path.GetFullPath(dstDir);
        var preserveMihomo = !string.IsNullOrWhiteSpace(sourceMihomoExe) &&
                             string.Equals(Path.GetFullPath(sourceMihomoExe), Path.GetFullPath(ProtectedServiceMihomoPath), StringComparison.OrdinalIgnoreCase);
        var preserveFletch = !string.IsNullOrWhiteSpace(sourceFletchExe) &&
                             string.Equals(Path.GetFullPath(sourceFletchExe), Path.GetFullPath(ProtectedServiceFletchPath), StringComparison.OrdinalIgnoreCase);

        // Remove stale files before copying current signed/verified runtime host files
        foreach (var existing in Directory.EnumerateFiles(dstDir))
        {
            var fullExisting = Path.GetFullPath(existing);
            if (preserveMihomo && string.Equals(fullExisting, Path.GetFullPath(ProtectedServiceMihomoPath), StringComparison.OrdinalIgnoreCase))
                continue;
            if (preserveFletch && string.Equals(fullExisting, Path.GetFullPath(ProtectedServiceFletchPath), StringComparison.OrdinalIgnoreCase))
                continue;
            try { File.Delete(existing); } catch { }
        }

        foreach (var file in Directory.EnumerateFiles(srcDir))
        {
            var ext = Path.GetExtension(file);
            if (!ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) &&
                !ext.Equals(".dll", StringComparison.OrdinalIgnoreCase) &&
                !ext.Equals(".json", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var name = Path.GetFileName(file);
            if (IsPermittedCoreBinaryName(name))
                continue;

            File.Copy(file, Path.Combine(dstDir, name), overwrite: true);
        }

        // Copy Dart.exe explicitly in case the host binary has a non-standard name
        if (!File.Exists(ProtectedServiceExePath))
            File.Copy(sourceDartExe, ProtectedServiceExePath, overwrite: true);

        // Pin permitted core binaries strictly inside the admin-only protected service directory
        if (!preserveMihomo && !string.IsNullOrWhiteSpace(sourceMihomoExe) && File.Exists(sourceMihomoExe))
            File.Copy(sourceMihomoExe, ProtectedServiceMihomoPath, overwrite: true);
        if (!preserveFletch && !string.IsNullOrWhiteSpace(sourceFletchExe) && File.Exists(sourceFletchExe))
            File.Copy(sourceFletchExe, ProtectedServiceFletchPath, overwrite: true);

        var workDir = ProtectedServiceWorkDirectory;
        if (Directory.Exists(workDir) && HasReparsePointInPath(workDir))
            throw new InvalidOperationException("Protected service workdir cannot be a symlink or junction.");
        Directory.CreateDirectory(workDir);
        ApplyProtectedDirectoryAcl(workDir);
        ApplyProtectedDirectoryAcl(fullDstDir);
    }

    internal static DirectorySecurity BuildProtectedDirectorySecurity()
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            FileSystemRights.FullControl,
            inherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            FileSystemRights.FullControl,
            inherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            FileSystemRights.ReadAndExecute,
            inherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        return security;
    }

    private static void ApplyProtectedDirectoryAcl(string dirPath)
    {
        var dirInfo = new DirectoryInfo(dirPath);
        dirInfo.SetAccessControl(BuildProtectedDirectorySecurity());
    }

    public static bool IsServiceInstalledOrStaged()
    {
        if (Directory.Exists(ProtectedServiceDirectory))
            return true;

        var scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == 0) return false;
        try
        {
            var svc = OpenServiceW(scm, ServiceName, SERVICE_QUERY_STATUS);
            if (svc == 0) return false;
            CloseServiceHandle(svc);
            return true;
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    public static void UninstallService()
    {
        var scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm != 0)
        {
            try
            {
                RemoveExistingService(scm);
            }
            finally
            {
                CloseServiceHandle(scm);
            }
        }

        try
        {
            if (Directory.Exists(ProtectedServiceDirectory) && !HasReparsePointInPath(ProtectedServiceDirectory))
                Directory.Delete(ProtectedServiceDirectory, recursive: true);
        }
        catch { }
    }

    private static void RemoveExistingService(nint scm)
    {
        var existing = OpenServiceW(scm, ServiceName, SERVICE_QUERY_STATUS | SERVICE_STOP | DELETE);
        if (existing == 0)
        {
            var err = Marshal.GetLastWin32Error();
            if (err == ERROR_SERVICE_DOES_NOT_EXIST) return;
            if (err == ERROR_SERVICE_MARKED_FOR_DELETE)
            {
                WaitForServiceDeleted(scm, 8000);
                return;
            }
            throw new Win32Exception(err, "Failed to open existing DartTunService.");
        }

        try
        {
            if (QueryServiceStatus(existing, out var st) && st.dwCurrentState != SERVICE_STOPPED)
            {
                if (!ControlService(existing, SERVICE_CONTROL_STOP, out _))
                {
                    var stopErr = Marshal.GetLastWin32Error();
                    if (stopErr != ERROR_SERVICE_NOT_ACTIVE)
                        Thread.Sleep(200);
                }
                WaitForServiceState(existing, SERVICE_STOPPED, 10_000, out _);
            }

            if (!DeleteService(existing))
            {
                var delErr = Marshal.GetLastWin32Error();
                if (delErr != ERROR_SERVICE_MARKED_FOR_DELETE && delErr != ERROR_SERVICE_DOES_NOT_EXIST)
                    throw new Win32Exception(delErr, "Failed to delete existing DartTunService.");
            }
        }
        finally
        {
            CloseServiceHandle(existing);
        }

        WaitForServiceDeleted(scm, 8000);
    }

    private static void WaitForServiceDeleted(nint scm, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            var h = OpenServiceW(scm, ServiceName, SERVICE_QUERY_STATUS);
            if (h == 0)
            {
                if (Marshal.GetLastWin32Error() == ERROR_SERVICE_DOES_NOT_EXIST)
                    return;
            }
            else
            {
                CloseServiceHandle(h);
            }
            Thread.Sleep(120);
        }
    }

    private static bool WaitForServiceState(nint svc, uint targetState, int timeoutMs, out int lastError)
    {
        lastError = 0;
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (!QueryServiceStatus(svc, out var st))
            {
                lastError = Marshal.GetLastWin32Error();
                return false;
            }
            if (st.dwCurrentState == targetState)
                return true;
            if (targetState == SERVICE_RUNNING && st.dwCurrentState == SERVICE_STOPPED)
            {
                lastError = (int)(st.dwWin32ExitCode != 0 ? st.dwWin32ExitCode : 1067);
                return false;
            }
            Thread.Sleep(100);
        }
        lastError = 1460; // ERROR_TIMEOUT
        return false;
    }

    private static bool TryQueryServiceConfig(nint svc, out string binaryPathName, out string startAccount)
    {
        binaryPathName = "";
        startAccount = "";
        QueryServiceConfigW(svc, 0, 0, out var needed);
        if (needed == 0 || Marshal.GetLastWin32Error() != ERROR_INSUFFICIENT_BUFFER)
            return false;

        var buf = Marshal.AllocHGlobal((int)needed);
        try
        {
            if (!QueryServiceConfigW(svc, buf, needed, out _))
                return false;
            QUERY_SERVICE_CONFIGW cfg;
            unsafe { cfg = System.Runtime.CompilerServices.Unsafe.ReadUnaligned<QUERY_SERVICE_CONFIGW>((void*)buf); }
            binaryPathName = cfg.lpBinaryPathName != 0 ? (Marshal.PtrToStringUni(cfg.lpBinaryPathName) ?? "") : "";
            startAccount = cfg.lpServiceStartName != 0 ? (Marshal.PtrToStringUni(cfg.lpServiceStartName) ?? "") : "";
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }
}
