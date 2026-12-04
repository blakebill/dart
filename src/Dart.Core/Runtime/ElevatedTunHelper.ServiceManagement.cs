using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Dart.Core.Models;
using Dart.Core.SystemIntegration;

namespace Dart.Core.Runtime;

public static partial class ElevatedTunHelperServer
{
    internal static bool CanStartInstalledServiceWithoutElevation(string? currentCoreBin = null)
    {
        try
        {
            var exePath = Environment.ProcessPath;
            var ownerSid = WindowsIdentity.GetCurrent().User?.Value;
            return !string.IsNullOrWhiteSpace(exePath) && !string.IsNullOrWhiteSpace(ownerSid) &&
                IsServiceInstalledAndMatching(exePath, currentCoreBin, ownerSid, out _);
        }
        catch { return false; }
    }

    internal static bool IsServiceInstalledAndMatching(string exePath, string? currentCoreBin, string ownerSid, out uint currentState)
    {
        currentState = 0;
        if (!File.Exists(ProtectedServiceExePath) || HasReparsePointInPath(ProtectedServiceExePath) ||
            !FilesHaveSameSha256(exePath, ProtectedServiceExePath))
            return false;

        if (!string.IsNullOrWhiteSpace(currentCoreBin) && File.Exists(currentCoreBin))
        {
            var binName = Path.GetFileName(currentCoreBin);
            if (!IsPermittedCoreBinaryName(binName)) return false;
            var protectedCore = Path.Combine(ProtectedServiceDirectory, binName);
            if (!File.Exists(protectedCore) || HasReparsePointInPath(protectedCore) || !FilesHaveSameSha256(currentCoreBin, protectedCore))
                return false;
        }
        else
        {
            var hasMihomo = File.Exists(ProtectedServiceMihomoPath) && !HasReparsePointInPath(ProtectedServiceMihomoPath);
            var hasFletch = File.Exists(ProtectedServiceFletchPath) && !HasReparsePointInPath(ProtectedServiceFletchPath);
            if (!hasMihomo && !hasFletch) return false;
        }

        var scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == 0) return false;
        try
        {
            var svc = OpenServiceW(scm, ServiceName, SERVICE_QUERY_CONFIG | SERVICE_QUERY_STATUS);
            if (svc == 0) return false;
            try
            {
                if (QueryServiceStatus(svc, out var status)) currentState = status.dwCurrentState;
                if (!TryQueryServiceConfig(svc, out var binPath, out var startAccount)) return false;

                var expectedCmd = BuildServiceBinaryCommand(ProtectedServiceExePath, ownerSid);
                var cmdMatches = string.Equals(binPath.Trim(), expectedCmd, StringComparison.OrdinalIgnoreCase);
                var account = startAccount.Trim();
                var isLocalSystem = string.IsNullOrEmpty(account) ||
                    string.Equals(account, "LocalSystem", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(account, @"NT AUTHORITY\LocalSystem", StringComparison.OrdinalIgnoreCase);
                return cmdMatches && isLocalSystem;
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    internal static bool TryStartInstalledServiceWithoutElevation(out int win32Error)
    {
        win32Error = 0;
        var scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == 0) { win32Error = Marshal.GetLastWin32Error(); return false; }
        try
        {
            var svc = OpenServiceW(scm, ServiceName, SERVICE_QUERY_STATUS | SERVICE_START);
            if (svc == 0) { win32Error = Marshal.GetLastWin32Error(); return false; }
            try
            {
                if (QueryServiceStatus(svc, out var st) && st.dwCurrentState == SERVICE_RUNNING) return true;
                if (!StartServiceW(svc, 0, 0))
                {
                    var err = Marshal.GetLastWin32Error();
                    if (err != ERROR_SERVICE_ALREADY_RUNNING) { win32Error = err; return false; }
                }
                return WaitForServiceState(svc, SERVICE_RUNNING, 12_000, out win32Error);
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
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

        AutoLaunchService.TryMigrateExistingTaskForInstalledExe(exePath);

        var scm = OpenSCManagerW(null, null, SC_MANAGER_ALL_ACCESS);
        if (scm == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to open Service Control Manager.");
        try
        {
            // Stop and remove any running service before touching Wintun devnodes or staged binaries.
            RemoveExistingService(scm);
            Thread.Sleep(250);
            TunAdapterService.CleanupBrokenDartTunAdaptersAsync().GetAwaiter().GetResult();

            StageProtectedServiceBinaries(exePath, resolvedMihomo, resolvedFletch);

            var binCmd = BuildServiceBinaryCommand(ProtectedServiceExePath, validatedSid);
            var svc = CreateServiceW(
                scm, ServiceName, ServiceDisplayName, SERVICE_ALL_ACCESS, SERVICE_WIN32_OWN_PROCESS,
                SERVICE_DEMAND_START, SERVICE_ERROR_NORMAL, binCmd, null, 0, null, null, null);
            if (svc == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to create DartTunService.");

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
                finally { LocalFree(sdPtr); }

                if (!StartServiceW(svc, 0, 0))
                {
                    var err = Marshal.GetLastWin32Error();
                    if (err != ERROR_SERVICE_ALREADY_RUNNING)
                        throw new Win32Exception(err, "Failed to start DartTunService.");
                }
                if (!WaitForServiceState(svc, SERVICE_RUNNING, 15_000, out var waitErr))
                    throw new Win32Exception(waitErr, "Timed out waiting for DartTunService to start.");
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    internal static string? ResolveCoreForServiceInstall(string dartExePath, string? preferredCorePath, string targetFileName, string? runtimeDir = null)
    {
        if (!string.IsNullOrWhiteSpace(preferredCorePath))
        {
            var full = Path.GetFullPath(preferredCorePath.Trim().Trim('"'));
            if (string.Equals(Path.GetFileName(full), targetFileName, StringComparison.OrdinalIgnoreCase) &&
                File.Exists(full) && !HasReparsePointInPath(full))
                return full;
        }

        var isFletch = string.Equals(targetFileName, AppConstants.FletchBinaryName, StringComparison.OrdinalIgnoreCase);
        var subdir = isFletch ? "fletch" : "mihomo";
        var candidates = new List<string>(10);

        // Respect CoreManager precedence: user runtime directories before bundled bin\ directories.
        if (!string.IsNullOrWhiteSpace(runtimeDir))
        {
            var rtFull = Path.GetFullPath(runtimeDir.Trim().Trim('"'));
            string[] relDirs = isFletch
                ? ["fletch", Path.Combine("fletch", "bin"), "core", ""]
                : ["core", Path.Combine("core", "bin"), "mihomo", ""];
            foreach (var rel in relDirs)
                candidates.Add(string.IsNullOrEmpty(rel) ? Path.Combine(rtFull, targetFileName) : Path.Combine(rtFull, rel, targetFileName));
        }

        var appDir = Path.GetDirectoryName(dartExePath) ?? "";
        candidates.Add(Path.Combine(appDir, "bin", subdir, targetFileName));
        candidates.Add(Path.Combine(appDir, "bin", targetFileName));
        candidates.Add(Path.Combine(appDir, "resources", "bin", subdir, targetFileName));
        candidates.Add(Path.Combine(ProtectedServiceDirectory, targetFileName));

        return candidates.FirstOrDefault(static c => File.Exists(c) && !HasReparsePointInPath(c));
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

        var fullDstDir = Path.GetFullPath(dstDir);
        var fullProtectedMihomo = Path.GetFullPath(ProtectedServiceMihomoPath);
        var fullProtectedFletch = Path.GetFullPath(ProtectedServiceFletchPath);
        var preserveMihomo = !string.IsNullOrWhiteSpace(sourceMihomoExe) &&
            string.Equals(Path.GetFullPath(sourceMihomoExe), fullProtectedMihomo, StringComparison.OrdinalIgnoreCase);
        var preserveFletch = !string.IsNullOrWhiteSpace(sourceFletchExe) &&
            string.Equals(Path.GetFullPath(sourceFletchExe), fullProtectedFletch, StringComparison.OrdinalIgnoreCase);

        foreach (var existing in Directory.EnumerateFiles(dstDir))
        {
            var fullExisting = Path.GetFullPath(existing);
            if ((preserveMihomo && string.Equals(fullExisting, fullProtectedMihomo, StringComparison.OrdinalIgnoreCase)) ||
                (preserveFletch && string.Equals(fullExisting, fullProtectedFletch, StringComparison.OrdinalIgnoreCase)))
                continue;
            try { File.Delete(existing); } catch { }
        }

        foreach (var file in Directory.EnumerateFiles(srcDir))
        {
            var ext = Path.GetExtension(file);
            if (!ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) &&
                !ext.Equals(".dll", StringComparison.OrdinalIgnoreCase) &&
                !ext.Equals(".json", StringComparison.OrdinalIgnoreCase))
                continue;

            var name = Path.GetFileName(file);
            if (!IsPermittedCoreBinaryName(name))
                File.Copy(file, Path.Combine(dstDir, name), overwrite: true);
        }

        if (!File.Exists(ProtectedServiceExePath))
            File.Copy(sourceDartExe, ProtectedServiceExePath, overwrite: true);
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

        void AddRule(WellKnownSidType sid, FileSystemRights rights) =>
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid, null), rights, inherit, PropagationFlags.None, AccessControlType.Allow));

        AddRule(WellKnownSidType.LocalSystemSid, FileSystemRights.FullControl);
        AddRule(WellKnownSidType.BuiltinAdministratorsSid, FileSystemRights.FullControl);
        AddRule(WellKnownSidType.BuiltinUsersSid, FileSystemRights.ReadAndExecute);
        return security;
    }

    private static void ApplyProtectedDirectoryAcl(string dirPath) =>
        new DirectoryInfo(dirPath).SetAccessControl(BuildProtectedDirectorySecurity());

    public static bool IsServiceInstalledOrStaged()
    {
        if (Directory.Exists(ProtectedServiceDirectory)) return true;
        var scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == 0) return false;
        try
        {
            var svc = OpenServiceW(scm, ServiceName, SERVICE_QUERY_STATUS);
            if (svc == 0) return false;
            CloseServiceHandle(svc);
            return true;
        }
        finally { CloseServiceHandle(scm); }
    }

    public static void UninstallService()
    {
        var scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm != 0)
        {
            try { RemoveExistingService(scm); }
            finally { CloseServiceHandle(scm); }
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
            if (err == ERROR_SERVICE_MARKED_FOR_DELETE) { WaitForServiceDeleted(scm, 8000); return; }
            throw new Win32Exception(err, "Failed to open existing DartTunService.");
        }

        try
        {
            if (QueryServiceStatus(existing, out var st) && st.dwCurrentState != SERVICE_STOPPED)
            {
                if (!ControlService(existing, SERVICE_CONTROL_STOP, out _) && Marshal.GetLastWin32Error() != ERROR_SERVICE_NOT_ACTIVE)
                    Thread.Sleep(200);
                WaitForServiceState(existing, SERVICE_STOPPED, 10_000, out _);
            }

            if (!DeleteService(existing))
            {
                var delErr = Marshal.GetLastWin32Error();
                if (delErr != ERROR_SERVICE_MARKED_FOR_DELETE && delErr != ERROR_SERVICE_DOES_NOT_EXIST)
                    throw new Win32Exception(delErr, "Failed to delete existing DartTunService.");
            }
        }
        finally { CloseServiceHandle(existing); }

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
                if (Marshal.GetLastWin32Error() == ERROR_SERVICE_DOES_NOT_EXIST) return;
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
            if (!QueryServiceStatus(svc, out var st)) { lastError = Marshal.GetLastWin32Error(); return false; }
            if (st.dwCurrentState == targetState) return true;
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
        if (needed == 0 || Marshal.GetLastWin32Error() != ERROR_INSUFFICIENT_BUFFER) return false;

        var buf = Marshal.AllocHGlobal((int)needed);
        try
        {
            if (!QueryServiceConfigW(svc, buf, needed, out _)) return false;
            QUERY_SERVICE_CONFIGW cfg;
            unsafe { cfg = Unsafe.ReadUnaligned<QUERY_SERVICE_CONFIGW>((void*)buf); }
            binaryPathName = cfg.lpBinaryPathName != 0 ? Marshal.PtrToStringUni(cfg.lpBinaryPathName) ?? "" : "";
            startAccount = cfg.lpServiceStartName != 0 ? Marshal.PtrToStringUni(cfg.lpServiceStartName) ?? "" : "";
            return true;
        }
        finally { Marshal.FreeHGlobal(buf); }
    }
}
