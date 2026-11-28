using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Dart.Core.Serialization;
using Dart.Core.Storage;
using Dart.Core.SystemIntegration;
using Microsoft.Win32.SafeHandles;

namespace Dart.Core.Runtime;

public sealed class TunElevationCanceledException : OperationCanceledException
{
    public TunElevationCanceledException(string message) : base(message) { }
}

public sealed class TunHelperStartRequest
{
    public string BinPath { get; set; } = "";
    public string ConfigYamlPath { get; set; } = "";
    public string MihomoDirectory { get; set; } = "";
    public string RuntimeDirectory { get; set; } = "";
    public bool EnableTun { get; set; } = true;
}

/// <summary>
/// Manages the on-demand <c>NT AUTHORITY\SYSTEM</c> Windows Service (<c>DartTunService</c>) embedded
/// inside <c>Dart.exe</c> so <c>mihomo.exe</c> can create and start the <c>Dart TUN</c> Wintun virtual
/// adapter reliably on Windows 10/11 (including builds where user-token elevated processes fail
/// Wintun PnP initialization with <c>0xC00002F0</c>) — with zero app restarts and zero repeated UAC prompts.
///
/// Security &amp; lifecycle guarantees:
/// - Installed once as <c>SERVICE_DEMAND_START</c> under <c>LocalSystem</c> with a least-privilege Service DACL
///   granting only <c>QUERY_CONFIG | QUERY_STATUS | START | STOP</c> to the installing user SID.
/// - Named Pipe ACL restricts access strictly to the owner SID + LocalSystem + Administrators, and every
///   connected client is additionally verified via <c>RunAsClient</c> + <c>GetNamedPipeClientProcessId</c>.
/// - <c>START</c> strictly validates that <c>BinPath</c> is an existing <c>mihomo.exe</c> and <c>ConfigYamlPath</c>
///   is an existing <c>.yaml</c> file inside <c>MihomoDirectory</c>.
/// - <c>mihomo.exe</c> is bound to a <c>JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE</c> Job Object and torn down
///   immediately if the GUI disconnects, exits, or crashes.
/// - Auto-stops cleanly (<c>SERVICE_STOPPED</c>) a few seconds after the GUI disconnects so zero idle
///   background daemon lingers when Dart is closed.
/// </summary>
public static partial class ElevatedTunHelperServer
{
    public const string ServiceName = "DartTunService";
    public const string ServiceDisplayName = "Dart TUN Helper Service";

    public const string ServiceSwitchArg = "--tun-service";
    public const string InstallServiceSwitchArg = "--install-tun-service";
    public const string UninstallServiceSwitchArg = "--uninstall-tun-service";
    public const string SwitchArg = "--tun-helper";

    public static string ProtectedServiceDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "DartTunService");

    public static string ProtectedServiceExePath =>
        Path.Combine(ProtectedServiceDirectory, "Dart.exe");

    public static string ProtectedServiceMihomoPath =>
        Path.Combine(ProtectedServiceDirectory, "mihomo.exe");

    private const uint SC_MANAGER_CONNECT = 0x0001;
    private const uint SC_MANAGER_CREATE_SERVICE = 0x0002;
    private const uint SC_MANAGER_ALL_ACCESS = 0xF003F;

    private const uint SERVICE_QUERY_CONFIG = 0x0001;
    private const uint SERVICE_CHANGE_CONFIG = 0x0002;
    private const uint SERVICE_QUERY_STATUS = 0x0004;
    private const uint SERVICE_START = 0x0010;
    private const uint SERVICE_STOP = 0x0020;
    private const uint DELETE = 0x00010000;
    private const uint WRITE_DAC = 0x00040000;
    private const uint SERVICE_ALL_ACCESS = 0xF01FF;

    private const uint SERVICE_WIN32_OWN_PROCESS = 0x00000010;
    private const uint SERVICE_DEMAND_START = 0x00000003;
    private const uint SERVICE_ERROR_NORMAL = 0x00000001;

    private const uint SERVICE_CONTROL_STOP = 0x00000001;
    private const uint SERVICE_CONTROL_INTERROGATE = 0x00000004;
    private const uint SERVICE_CONTROL_SHUTDOWN = 0x00000005;

    private const uint SERVICE_STOPPED = 0x00000001;
    private const uint SERVICE_START_PENDING = 0x00000002;
    private const uint SERVICE_STOP_PENDING = 0x00000003;
    private const uint SERVICE_RUNNING = 0x00000004;

    private const uint SERVICE_ACCEPT_STOP = 0x00000001;
    private const uint SERVICE_ACCEPT_SHUTDOWN = 0x00000004;

    private const uint DACL_SECURITY_INFORMATION = 0x00000004;
    private const uint SDDL_REVISION_1 = 1;

    private const int ERROR_SERVICE_ALREADY_RUNNING = 1056;
    private const int ERROR_SERVICE_DOES_NOT_EXIST = 1060;
    private const int ERROR_SERVICE_NOT_ACTIVE = 1062;
    private const int ERROR_SERVICE_MARKED_FOR_DELETE = 1072;
    private const int ERROR_INSUFFICIENT_BUFFER = 122;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void ServiceMainCallback(uint dwArgc, nint lpszArgv);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint ServiceHandlerExCallback(uint dwControl, uint dwEventType, nint lpEventData, nint lpContext);

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_TABLE_ENTRYW
    {
        public nint lpServiceName;
        public nint lpServiceProc;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct QUERY_SERVICE_CONFIGW
    {
        public uint dwServiceType;
        public uint dwStartType;
        public uint dwErrorControl;
        public nint lpBinaryPathName;
        public nint lpLoadOrderGroup;
        public uint dwTagId;
        public nint lpDependencies;
        public nint lpServiceStartName;
        public nint lpDisplayName;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint OpenSCManagerW(string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateServiceW(
        nint hSCManager,
        string lpServiceName,
        string lpDisplayName,
        uint dwDesiredAccess,
        uint dwServiceType,
        uint dwStartType,
        uint dwErrorControl,
        string lpBinaryPathName,
        string? lpLoadOrderGroup,
        nint lpdwTagId,
        string? lpDependencies,
        string? lpServiceStartName,
        string? lpPassword);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint OpenServiceW(nint hSCManager, string lpServiceName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(nint hSCObject);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StartServiceW(nint hService, uint dwNumServiceArgs, nint lpServiceArgVectors);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ControlService(nint hService, uint dwControl, out SERVICE_STATUS lpServiceStatus);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteService(nint hService);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatus(nint hService, out SERVICE_STATUS lpServiceStatus);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceConfigW(nint hService, nint lpServiceConfig, uint cbBufSize, out uint pcbBytesNeeded);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetServiceObjectSecurity(nint hService, uint dwSecurityInformation, nint lpSecurityDescriptor);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string stringSecurityDescriptor,
        uint stringSDRevision,
        out nint securityDescriptor,
        out uint securityDescriptorSize);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StartServiceCtrlDispatcherW(nint lpServiceStartTable);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint RegisterServiceCtrlHandlerExW(string lpServiceName, ServiceHandlerExCallback lpHandlerProc, nint lpContext);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetServiceStatus(nint hServiceStatus, ref SERVICE_STATUS lpServiceStatus);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint LocalFree(nint hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);

    // Keep native service callbacks rooted for process lifetime
    private static ServiceMainCallback? _pinnedServiceMain;
    private static ServiceHandlerExCallback? _pinnedHandlerEx;
    private static string _serviceOwnerSid = "";

    public static bool IsHelperInvocation(string[] args) =>
        args.Any(a =>
            string.Equals(a, ServiceSwitchArg, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a, InstallServiceSwitchArg, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a, UninstallServiceSwitchArg, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a, SwitchArg, StringComparison.OrdinalIgnoreCase));

    public static string BuildServicePipeName(string ownerSid)
    {
        var hash = FileUtils.Sha256Hex(ownerSid.Trim().ToUpperInvariant());
        return "DartTunService_" + hash[..16];
    }

    public static string BuildServiceBinaryCommand(string exePath, string ownerSid)
    {
        var canonicalExe = Path.GetFullPath(exePath.Trim().Trim('"'));
        var validatedSid = new SecurityIdentifier(ownerSid.Trim()).Value;
        return $"\"{canonicalExe}\" {ServiceSwitchArg} --owner-sid \"{validatedSid}\"";
    }

    public static string BuildServiceDaclSddl(string ownerSid)
    {
        var validatedSid = new SecurityIdentifier(ownerSid.Trim()).Value;
        // SY/BA get FullControl; ownerSid gets only QUERY_CONFIG (CC), QUERY_STATUS (LC), START (RP), STOP (WP), READ_CONTROL (RC)
        return $"D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;CCLCRPWPRC;;;{validatedSid})";
    }

    public static bool ValidateStartRequest(TunHelperStartRequest? req, out string error) =>
        ValidateStartRequest(req, pinnedMihomoPath: null, out error);

    public static bool ValidateStartRequest(TunHelperStartRequest? req, string? pinnedMihomoPath, out string error)
    {
        error = "";
        if (req == null ||
            string.IsNullOrWhiteSpace(req.ConfigYamlPath) ||
            string.IsNullOrWhiteSpace(req.MihomoDirectory) ||
            string.IsNullOrWhiteSpace(req.RuntimeDirectory) ||
            (string.IsNullOrWhiteSpace(pinnedMihomoPath) && string.IsNullOrWhiteSpace(req.BinPath)))
        {
            error = "Invalid start parameters.";
            return false;
        }

        try
        {
            var effectiveBin = string.IsNullOrWhiteSpace(pinnedMihomoPath) ? req.BinPath : pinnedMihomoPath;
            if (!Path.IsPathFullyQualified(effectiveBin) ||
                !Path.IsPathFullyQualified(req.ConfigYamlPath) ||
                !Path.IsPathFullyQualified(req.MihomoDirectory) ||
                !Path.IsPathFullyQualified(req.RuntimeDirectory))
            {
                error = "Paths must be fully qualified.";
                return false;
            }

            var binFull = Path.GetFullPath(effectiveBin);
            var cfgFull = Path.GetFullPath(req.ConfigYamlPath);
            var mihomoDirFull = Path.GetFullPath(req.MihomoDirectory).TrimEnd('\\');
            var runtimeDirFull = Path.GetFullPath(req.RuntimeDirectory).TrimEnd('\\');

            if (!string.Equals(Path.GetFileName(binFull), "mihomo.exe", StringComparison.OrdinalIgnoreCase))
            {
                error = "Only mihomo.exe is permitted.";
                return false;
            }
            if (!File.Exists(binFull))
            {
                error = "Mihomo binary not found.";
                return false;
            }
            if (HasReparsePointInPath(binFull))
            {
                error = "Mihomo binary path cannot contain symlinks or junction points.";
                return false;
            }
            if (!cfgFull.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) || !File.Exists(cfgFull))
            {
                error = "Mihomo config.yaml not found.";
                return false;
            }
            if (!Directory.Exists(mihomoDirFull) || !Directory.Exists(runtimeDirFull))
            {
                error = "Runtime directory not found.";
                return false;
            }
            if (HasReparsePointInPath(cfgFull) || HasReparsePointInPath(mihomoDirFull) || HasReparsePointInPath(runtimeDirFull))
            {
                error = "Runtime paths cannot contain symlinks or junction points.";
                return false;
            }

            // Config file must live directly inside MihomoDirectory
            var cfgParent = Path.GetDirectoryName(cfgFull)?.TrimEnd('\\') ?? "";
            if (!string.Equals(cfgParent, mihomoDirFull, StringComparison.OrdinalIgnoreCase))
            {
                error = "Config file must reside inside MihomoDirectory.";
                return false;
            }

            if (!string.IsNullOrWhiteSpace(pinnedMihomoPath))
            {
                // LocalSystem DartTunService strictly pins execution to the admin-protected mihomo.exe
                // and never executes any client-supplied binary path.
                var pinnedCanonical = Path.GetFullPath(pinnedMihomoPath);
                if (!string.Equals(binFull, pinnedCanonical, StringComparison.OrdinalIgnoreCase))
                {
                    error = "Mihomo binary must match the protected service binary.";
                    return false;
                }
            }
            else
            {
                // Standalone test helper mode: binary must reside inside MihomoDirectory, RuntimeDirectory, or app dir
                var appDir = (Path.GetDirectoryName(Environment.ProcessPath ?? "") ?? "").TrimEnd('\\');
                var binAllowed =
                    IsUnderDirectory(binFull, mihomoDirFull) ||
                    IsUnderDirectory(binFull, runtimeDirFull) ||
                    (!string.IsNullOrEmpty(appDir) && IsUnderDirectory(binFull, appDir));

                if (!binAllowed)
                {
                    error = "Mihomo binary path is outside permitted directories.";
                    return false;
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    internal static bool HasReparsePointInPath(string fullPath)
    {
        try
        {
            var cur = Path.GetFullPath(fullPath).TrimEnd('\\');
            var root = Path.GetPathRoot(cur)?.TrimEnd('\\') ?? "";
            while (!string.IsNullOrEmpty(cur) && !string.Equals(cur, root, StringComparison.OrdinalIgnoreCase))
            {
                if (File.Exists(cur) || Directory.Exists(cur))
                {
                    var attrs = File.GetAttributes(cur);
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                        return true;
                }
                var parent = Path.GetDirectoryName(cur);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, cur, StringComparison.OrdinalIgnoreCase))
                    break;
                cur = parent.TrimEnd('\\');
            }
            return false;
        }
        catch
        {
            return true;
        }
    }

    private static bool IsUnderDirectory(string filePath, string dirPath)
    {
        var prefix = dirPath.EndsWith('\\') ? dirPath : dirPath + "\\";
        return filePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    public static int Run(string[] args)
    {
        if (args.Any(a => string.Equals(a, InstallServiceSwitchArg, StringComparison.OrdinalIgnoreCase)))
        {
            var ownerSid = ReadArgValue(args, "--owner-sid");
            var mihomoBin = ReadArgValue(args, "--mihomo-bin");
            var errFile = ReadArgValue(args, "--error-file");
            if (string.IsNullOrWhiteSpace(ownerSid))
                return 2;
            try
            {
                InstallAndStartService(ownerSid, mihomoBin);
                return 0;
            }
            catch (Exception ex)
            {
                if (!string.IsNullOrWhiteSpace(errFile))
                {
                    try { File.WriteAllText(errFile, ex.Message, new UTF8Encoding(false)); } catch { }
                }
                return 1;
            }
        }

        if (args.Any(a => string.Equals(a, UninstallServiceSwitchArg, StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                UninstallService();
                return 0;
            }
            catch
            {
                return 1;
            }
        }

        if (args.Any(a => string.Equals(a, ServiceSwitchArg, StringComparison.OrdinalIgnoreCase)))
        {
            var ownerSid = ReadArgValue(args, "--owner-sid");
            if (string.IsNullOrWhiteSpace(ownerSid))
                return 2;
            return RunAsWindowsService(ownerSid);
        }

        // Legacy standalone one-shot pipe helper mode (`--tun-helper`, useful for isolated tests)
        return RunStandaloneHelper(args);
    }

    private static string ReadArgValue(string[] args, string flag)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                return args[i + 1].Trim();
        }
        return "";
    }

    // ==================== WINDOWS SERVICE HOST (NT AUTHORITY\SYSTEM) ====================

    private static int RunAsWindowsService(string ownerSid)
    {
        try
        {
            _serviceOwnerSid = new SecurityIdentifier(ownerSid.Trim()).Value;
        }
        catch
        {
            return 2;
        }

        _pinnedServiceMain = ServiceMain;
        var namePtr = Marshal.StringToHGlobalUni(ServiceName);
        var tableSize = Marshal.SizeOf<SERVICE_TABLE_ENTRYW>() * 2;
        var tablePtr = Marshal.AllocHGlobal(tableSize);
        try
        {
            var entry0 = new SERVICE_TABLE_ENTRYW
            {
                lpServiceName = namePtr,
                lpServiceProc = Marshal.GetFunctionPointerForDelegate(_pinnedServiceMain)
            };
            var entry1 = new SERVICE_TABLE_ENTRYW
            {
                lpServiceName = 0,
                lpServiceProc = 0
            };
            Marshal.StructureToPtr(entry0, tablePtr, false);
            Marshal.StructureToPtr(entry1, tablePtr + Marshal.SizeOf<SERVICE_TABLE_ENTRYW>(), false);

            return StartServiceCtrlDispatcherW(tablePtr) ? 0 : Marshal.GetLastWin32Error();
        }
        finally
        {
            Marshal.FreeHGlobal(tablePtr);
            Marshal.FreeHGlobal(namePtr);
        }
    }

    private static void ServiceMain(uint dwArgc, nint lpszArgv)
    {
        using var stopCts = new CancellationTokenSource();
        nint statusHandle = 0;

        void ReportStatus(uint state, uint exitCode = 0, uint checkPoint = 0, uint waitHint = 0)
        {
            if (statusHandle == 0) return;
            var status = new SERVICE_STATUS
            {
                dwServiceType = SERVICE_WIN32_OWN_PROCESS,
                dwCurrentState = state,
                dwControlsAccepted = state == SERVICE_RUNNING ? (SERVICE_ACCEPT_STOP | SERVICE_ACCEPT_SHUTDOWN) : 0,
                dwWin32ExitCode = exitCode,
                dwServiceSpecificExitCode = 0,
                dwCheckPoint = checkPoint,
                dwWaitHint = waitHint
            };
            SetServiceStatus(statusHandle, ref status);
        }

        _pinnedHandlerEx = (control, _, _, _) =>
        {
            switch (control)
            {
                case SERVICE_CONTROL_STOP:
                case SERVICE_CONTROL_SHUTDOWN:
                    ReportStatus(SERVICE_STOP_PENDING, 0, 1, 5000);
                    try { stopCts.Cancel(); } catch { }
                    return 0;
                case SERVICE_CONTROL_INTERROGATE:
                    return 0;
                default:
                    return 120; // ERROR_CALL_NOT_IMPLEMENTED
            }
        };

        statusHandle = RegisterServiceCtrlHandlerExW(ServiceName, _pinnedHandlerEx, 0);
        if (statusHandle == 0)
            return;

        ReportStatus(SERVICE_START_PENDING, 0, 1, 5000);

        uint finalExit = 0;
        try
        {
            ReportStatus(SERVICE_RUNNING);
            RunServicePipeLoopAsync(_serviceOwnerSid, stopCts.Token).GetAwaiter().GetResult();
        }
        catch
        {
            finalExit = 1;
        }
        finally
        {
            ReportStatus(SERVICE_STOPPED, finalExit);
        }
    }

    private static async Task RunServicePipeLoopAsync(string ownerSid, CancellationToken serviceStopToken)
    {
        var pipeName = BuildServicePipeName(ownerSid);
        var jobHandle = CreateKillOnCloseJobObject();
        var procGate = new Lock();
        Process? activeMihomo = null;
        var servedAnyClient = false;

        async Task StopActiveMihomoAsync()
        {
            Process? proc;
            lock (procGate)
            {
                proc = activeMihomo;
                activeMihomo = null;
            }
            if (proc != null)
            {
                try
                {
                    if (!proc.HasExited)
                    {
                        proc.Kill();
                        using var cts = new CancellationTokenSource(4000);
                        try { await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false); } catch { }
                    }
                }
                catch { }
                finally
                {
                    try { proc.Dispose(); } catch { }
                }
            }
        }

        try
        {
            while (!serviceStopToken.IsCancellationRequested)
            {
                using var server = CreateRestrictedPipeServer(pipeName, ownerSid);
                try
                {
                    using var acceptCts = CancellationTokenSource.CreateLinkedTokenSource(serviceStopToken);
                    // On cold start wait up to 20s for the launching GUI; once a GUI session ends,
                    // wait 4s for any fast reconnect before auto-stopping the on-demand service cleanly.
                    acceptCts.CancelAfter(servedAnyClient ? TimeSpan.FromSeconds(4) : TimeSpan.FromSeconds(20));
                    await server.WaitForConnectionAsync(acceptCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                var clientPid = 0u;
                try { GetNamedPipeClientProcessId(server.SafePipeHandle, out clientPid); } catch { }

                using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(serviceStopToken);
                if (clientPid > 0)
                {
                    var pidCopy = (int)clientPid;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            using var p = Process.GetProcessById(pidCopy);
                            await p.WaitForExitAsync(sessionCts.Token).ConfigureAwait(false);
                        }
                        catch { }
                        finally
                        {
                            try { sessionCts.Cancel(); } catch { }
                        }
                    });
                }

                // Identity verification runs inside ServeConnectedClientAsync immediately after reading
                // the first request line (Win32 ImpersonateNamedPipeClient requires >= 1 byte read first).
                var (explicitQuit, authorized) = await ServeConnectedClientAsync(
                    server,
                    expectedAuthToken: null,
                    verifyOwnerSid: ownerSid,
                    jobHandle,
                    procGate,
                    () => { lock (procGate) return activeMihomo; },
                    p => { lock (procGate) activeMihomo = p; },
                    StopActiveMihomoAsync,
                    sessionCts.Token,
                    pinnedMihomoPath: ProtectedServiceMihomoPath).ConfigureAwait(false);

                try { sessionCts.Cancel(); } catch { }

                if (authorized)
                    servedAnyClient = true;

                await StopActiveMihomoAsync().ConfigureAwait(false);
                try { if (server.IsConnected) server.Disconnect(); } catch { }

                if (explicitQuit)
                    break;
            }
        }
        finally
        {
            await StopActiveMihomoAsync().ConfigureAwait(false);
            if (jobHandle != 0)
                Win32Native.CloseHandle(jobHandle);
        }
    }

    private static bool VerifyConnectedClientIdentity(NamedPipeServerStream server, string ownerSid)
    {
        var authorized = false;
        try
        {
            server.RunAsClient(() =>
            {
                using var id = WindowsIdentity.GetCurrent();
                var userSid = id.User?.Value;
                if (string.Equals(userSid, ownerSid, StringComparison.OrdinalIgnoreCase))
                {
                    authorized = true;
                    return;
                }
                var principal = new WindowsPrincipal(id);
                if (principal.IsInRole(WindowsBuiltInRole.Administrator))
                    authorized = true;
            });
        }
        catch
        {
            authorized = false;
        }
        return authorized;
    }

    // ==================== SERVICE INSTALL / UNINSTALL / QUERY HELPERS ====================

    internal static bool CanStartInstalledServiceWithoutElevation(string? currentMihomoBin = null)
    {
        try
        {
            var exePath = Environment.ProcessPath;
            var ownerSid = WindowsIdentity.GetCurrent().User?.Value;
            if (string.IsNullOrWhiteSpace(exePath) || string.IsNullOrWhiteSpace(ownerSid))
                return false;
            return IsServiceInstalledAndMatching(exePath, currentMihomoBin, ownerSid, out _);
        }
        catch
        {
            return false;
        }
    }

    internal static bool IsServiceInstalledAndMatching(string exePath, string ownerSid, out uint currentState) =>
        IsServiceInstalledAndMatching(exePath, currentMihomoBin: null, ownerSid, out currentState);

    internal static bool IsServiceInstalledAndMatching(string exePath, string? currentMihomoBin, string ownerSid, out uint currentState)
    {
        currentState = 0;
        if (!File.Exists(ProtectedServiceExePath) || !File.Exists(ProtectedServiceMihomoPath))
            return false;
        if (HasReparsePointInPath(ProtectedServiceExePath) || HasReparsePointInPath(ProtectedServiceMihomoPath))
            return false;
        if (!FilesHaveSameSha256(exePath, ProtectedServiceExePath))
            return false;
        if (!string.IsNullOrWhiteSpace(currentMihomoBin) && File.Exists(currentMihomoBin) &&
            !FilesHaveSameSha256(currentMihomoBin, ProtectedServiceMihomoPath))
            return false;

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

    private static bool FilesHaveSameSha256(string pathA, string pathB)
    {
        try
        {
            var infoA = new FileInfo(pathA);
            var infoB = new FileInfo(pathB);
            if (!infoA.Exists || !infoB.Exists || infoA.Length != infoB.Length)
                return false;
            using var fsA = File.OpenRead(pathA);
            using var fsB = File.OpenRead(pathB);
            Span<byte> hashA = stackalloc byte[32];
            Span<byte> hashB = stackalloc byte[32];
            SHA256.HashData(fsA, hashA);
            SHA256.HashData(fsB, hashB);
            return hashA.SequenceEqual(hashB);
        }
        catch
        {
            return false;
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

    public static void InstallAndStartService(string ownerSid, string? mihomoBinPath = null)
    {
        var validatedSid = new SecurityIdentifier(ownerSid.Trim()).Value;
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            throw new InvalidOperationException("Cannot locate Dart.exe to install Dart TUN service.");

        var resolvedMihomo = ResolveMihomoForServiceInstall(exePath, mihomoBinPath)
            ?? throw new FileNotFoundException("Cannot locate mihomo.exe to stage into protected Dart TUN service directory.");

        // One-time cleanup of any previously wedged/disconnected Dart Wintun devnodes (e.g. Problem 0x1F)
        // before LocalSystem creates a clean Dart TUN adapter. Never runs on normal start/stop.
        TunAdapterService.CleanupBrokenDartTunAdaptersAsync().GetAwaiter().GetResult();

        // While elevated, also migrate any legacy HighestAvailable or old-path \Dart-AutoStart task
        // to the current user-facing Dart.exe with LeastPrivilege so future reboots always launch this install.
        AutoLaunchService.TryMigrateExistingTaskForInstalledExe(exePath);

        var scm = OpenSCManagerW(null, null, SC_MANAGER_ALL_ACCESS);
        if (scm == 0)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to open Service Control Manager.");
        try
        {
            // Stop and remove any running service BEFORE overwriting files in ProtectedServiceDirectory
            RemoveExistingService(scm);

            StageProtectedServiceBinaries(exePath, resolvedMihomo);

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

    private static string? ResolveMihomoForServiceInstall(string dartExePath, string? preferredMihomoPath)
    {
        if (!string.IsNullOrWhiteSpace(preferredMihomoPath))
        {
            var full = Path.GetFullPath(preferredMihomoPath.Trim().Trim('"'));
            if (string.Equals(Path.GetFileName(full), "mihomo.exe", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(full) && !HasReparsePointInPath(full))
            {
                return full;
            }
        }

        var appDir = Path.GetDirectoryName(dartExePath) ?? "";
        string[] fallbacks =
        [
            Path.Combine(appDir, "bin", "mihomo", "mihomo.exe"),
            Path.Combine(appDir, "bin", "mihomo.exe"),
            Path.Combine(appDir, "resources", "bin", "mihomo", "mihomo.exe")
        ];
        foreach (var cand in fallbacks)
        {
            if (File.Exists(cand) && !HasReparsePointInPath(cand))
                return cand;
        }
        return null;
    }

    private static void StageProtectedServiceBinaries(string sourceDartExe, string sourceMihomoExe)
    {
        var srcDir = Path.GetDirectoryName(Path.GetFullPath(sourceDartExe))
            ?? throw new InvalidOperationException("Cannot resolve Dart executable directory.");
        var dstDir = ProtectedServiceDirectory;

        if (Directory.Exists(dstDir) && HasReparsePointInPath(dstDir))
            throw new InvalidOperationException("Protected service directory cannot be a symlink or junction.");

        Directory.CreateDirectory(dstDir);
        ApplyProtectedDirectoryAcl(dstDir);

        // Remove stale files before copying current signed/verified runtime host files
        foreach (var existing in Directory.EnumerateFiles(dstDir))
        {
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
            if (name.Equals("mihomo.exe", StringComparison.OrdinalIgnoreCase))
                continue;

            File.Copy(file, Path.Combine(dstDir, name), overwrite: true);
        }

        // Copy Dart.exe explicitly in case the host binary has a non-standard name
        if (!File.Exists(ProtectedServiceExePath))
            File.Copy(sourceDartExe, ProtectedServiceExePath, overwrite: true);

        // Pin mihomo.exe strictly inside the admin-only protected service directory
        File.Copy(sourceMihomoExe, ProtectedServiceMihomoPath, overwrite: true);
        ApplyProtectedDirectoryAcl(dstDir);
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
            var cfg = Marshal.PtrToStructure<QUERY_SERVICE_CONFIGW>(buf);
            binaryPathName = cfg.lpBinaryPathName != 0 ? (Marshal.PtrToStringUni(cfg.lpBinaryPathName) ?? "") : "";
            startAccount = cfg.lpServiceStartName != 0 ? (Marshal.PtrToStringUni(cfg.lpServiceStartName) ?? "") : "";
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    // ==================== STANDALONE HELPER MODE (FOR ISOLATED TESTS) ====================

    private static int RunStandaloneHelper(string[] args)
    {
        int.TryParse(ReadArgValue(args, "--parent-pid"), out var parentPid);
        var pipeName = ReadArgValue(args, "--pipe");
        var authFile = ReadArgValue(args, "--auth-file");
        var userSidStr = ReadArgValue(args, "--user-sid");

        if (parentPid <= 0 || string.IsNullOrWhiteSpace(pipeName) || string.IsNullOrWhiteSpace(authFile))
            return 2;

        string expectedToken;
        try { expectedToken = File.ReadAllText(authFile, Encoding.UTF8).Trim(); }
        catch { return 3; }
        finally { try { File.Delete(authFile); } catch { } }

        if (expectedToken.Length < 32)
            return 4;

        try
        {
            return RunStandaloneAsync(parentPid, pipeName, expectedToken, userSidStr).GetAwaiter().GetResult();
        }
        catch
        {
            return 1;
        }
    }

    private static async Task<int> RunStandaloneAsync(int parentPid, string pipeName, string expectedToken, string userSidStr)
    {
        var jobHandle = CreateKillOnCloseJobObject();
        var procGate = new Lock();
        Process? activeMihomo = null;
        using var shutdownCts = new CancellationTokenSource();

        _ = Task.Run(() =>
        {
            try { using var parent = Process.GetProcessById(parentPid); parent.WaitForExit(); }
            catch { }
            finally { try { shutdownCts.Cancel(); } catch { } }
        });

        async Task StopMihomoAsync()
        {
            Process? proc;
            lock (procGate) { proc = activeMihomo; activeMihomo = null; }
            if (proc != null)
            {
                try
                {
                    if (!proc.HasExited)
                    {
                        proc.Kill();
                        using var cts = new CancellationTokenSource(4000);
                        try { await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false); } catch { }
                    }
                }
                catch { }
                finally { try { proc.Dispose(); } catch { } }
            }
        }

        try
        {
            using var server = CreateRestrictedPipeServer(pipeName, userSidStr);
            using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownCts.Token))
            {
                connectCts.CancelAfter(TimeSpan.FromSeconds(20));
                await server.WaitForConnectionAsync(connectCts.Token).ConfigureAwait(false);
            }

            await ServeConnectedClientAsync(
                server,
                expectedToken,
                verifyOwnerSid: null,
                jobHandle,
                procGate,
                () => { lock (procGate) return activeMihomo; },
                p => { lock (procGate) activeMihomo = p; },
                StopMihomoAsync,
                shutdownCts.Token).ConfigureAwait(false);

            return 0;
        }
        finally
        {
            await StopMihomoAsync().ConfigureAwait(false);
            if (jobHandle != 0)
                Win32Native.CloseHandle(jobHandle);
        }
    }

    // ==================== SHARED PIPE SERVER ENGINE ====================

    private static NamedPipeServerStream CreateRestrictedPipeServer(string pipeName, string? ownerSidStr)
    {
        var security = new PipeSecurity();
        if (!string.IsNullOrWhiteSpace(ownerSidStr))
        {
            try
            {
                security.AddAccessRule(new PipeAccessRule(
                    new SecurityIdentifier(ownerSidStr),
                    PipeAccessRights.FullControl,
                    AccessControlType.Allow));
            }
            catch { }
        }
        var curSid = WindowsIdentity.GetCurrent().User;
        if (curSid != null)
        {
            security.AddAccessRule(new PipeAccessRule(
                curSid,
                PipeAccessRights.FullControl,
                AccessControlType.Allow));
        }
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));

        return NamedPipeServerStreamAcl.Create(
            pipeName,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            inBufferSize: 8192,
            outBufferSize: 65536,
            security);
    }

    internal static async Task<(bool ExplicitQuit, bool Authorized)> ServeConnectedClientAsync(
        NamedPipeServerStream server,
        string? expectedAuthToken,
        string? verifyOwnerSid,
        nint jobHandle,
        Lock procGate,
        Func<Process?> getActiveMihomo,
        Action<Process?> setActiveMihomo,
        Func<Task> stopMihomoAsync,
        CancellationToken cancelToken,
        string? pinnedMihomoPath = null)
    {
        using var writeGate = new SemaphoreSlim(1, 1);
        using var reader = new StreamReader(server, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
        using var writer = new StreamWriter(server, new UTF8Encoding(false), bufferSize: 4096, leaveOpen: true) { AutoFlush = true };

        async Task SendLineAsync(string line)
        {
            await writeGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (server.IsConnected)
                    await writer.WriteLineAsync(line).ConfigureAwait(false);
            }
            catch { }
            finally
            {
                writeGate.Release();
            }
        }

        if (!string.IsNullOrEmpty(expectedAuthToken))
        {
            var authLine = await reader.ReadLineAsync(cancelToken).ConfigureAwait(false);
            if (authLine == null || !authLine.StartsWith("AUTH ", StringComparison.Ordinal) ||
                !CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(authLine[5..].Trim()),
                    Encoding.UTF8.GetBytes(expectedAuthToken)))
            {
                await SendLineAsync("ERR Unauthorized").ConfigureAwait(false);
                return (false, false);
            }
            await SendLineAsync("OK").ConfigureAwait(false);
        }

        var peerVerified = string.IsNullOrEmpty(verifyOwnerSid);
        var explicitQuit = false;
        while (!cancelToken.IsCancellationRequested && server.IsConnected)
        {
            string? cmdLine;
            try
            {
                cmdLine = await reader.ReadLineAsync(cancelToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                break;
            }
            if (cmdLine == null) break;

            // Win32 ImpersonateNamedPipeClient (used by server.RunAsClient) requires at least 1 byte
            // to have been read from the pipe first; verify strictly BEFORE executing any command.
            if (!peerVerified)
            {
                if (!VerifyConnectedClientIdentity(server, verifyOwnerSid!))
                {
                    await SendLineAsync("ERR Unauthorized").ConfigureAwait(false);
                    return (false, false);
                }
                peerVerified = true;
            }

            if (cmdLine == "PING")
            {
                await SendLineAsync("PONG").ConfigureAwait(false);
            }
            else if (cmdLine == "STOP")
            {
                await stopMihomoAsync().ConfigureAwait(false);
                await SendLineAsync("STOPPED").ConfigureAwait(false);
            }
            else if (cmdLine == "QUIT")
            {
                explicitQuit = true;
                await stopMihomoAsync().ConfigureAwait(false);
                await SendLineAsync("BYE").ConfigureAwait(false);
                break;
            }
            else if (cmdLine.StartsWith("START ", StringComparison.Ordinal))
            {
                try
                {
                    var jsonBytes = Convert.FromBase64String(cmdLine[6..].Trim());
                    var req = JsonSerializer.Deserialize(jsonBytes, DartJsonContext.Default.TunHelperStartRequest);
                    if (!ValidateStartRequest(req, pinnedMihomoPath, out var validationError))
                    {
                        await SendLineAsync("ERR " + validationError).ConfigureAwait(false);
                        continue;
                    }

                    await stopMihomoAsync().ConfigureAwait(false);

                    var effectiveBinPath = string.IsNullOrWhiteSpace(pinnedMihomoPath)
                        ? req!.BinPath
                        : Path.GetFullPath(pinnedMihomoPath);

                    var psi = new ProcessStartInfo
                    {
                        FileName = effectiveBinPath,
                        WorkingDirectory = req!.MihomoDirectory,
                        CreateNoWindow = true,
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        StandardOutputEncoding = Encoding.UTF8,
                        StandardErrorEncoding = Encoding.UTF8
                    };
                    psi.ArgumentList.Add("-f");
                    psi.ArgumentList.Add(req.ConfigYamlPath);
                    psi.ArgumentList.Add("-d");
                    psi.ArgumentList.Add(req.MihomoDirectory);

                    var uiRoot = Path.Combine(req.RuntimeDirectory, "ui");
                    var existingSafe = Environment.GetEnvironmentVariable("SAFE_PATHS");
                    psi.Environment["SAFE_PATHS"] = string.IsNullOrWhiteSpace(existingSafe)
                        ? $"{req.RuntimeDirectory};{uiRoot}"
                        : $"{existingSafe};{req.RuntimeDirectory};{uiRoot}";

                    var startedSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
                    void ForwardLog(string? raw)
                    {
                        if (string.IsNullOrEmpty(raw)) return;
                        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(raw));
                        _ = SendLineAsync("LOG " + b64);
                    }

                    proc.OutputDataReceived += (_, e) => ForwardLog(e.Data);
                    proc.ErrorDataReceived += (_, e) => ForwardLog(e.Data);
                    proc.Exited += (_, _) =>
                    {
                        var code = 0;
                        try { code = proc.ExitCode; } catch { }
                        var wasCurrent = false;
                        lock (procGate)
                        {
                            if (ReferenceEquals(getActiveMihomo(), proc))
                            {
                                setActiveMihomo(null);
                                wasCurrent = true;
                            }
                        }
                        if (wasCurrent)
                        {
                            try { proc.Dispose(); } catch { }
                            _ = Task.Run(async () =>
                            {
                                try { await startedSent.Task.ConfigureAwait(false); } catch { }
                                await SendLineAsync($"EXITED {code}").ConfigureAwait(false);
                            });
                        }
                    };

                    if (!proc.Start())
                    {
                        proc.Dispose();
                        await SendLineAsync("ERR Failed to spawn mihomo.exe.").ConfigureAwait(false);
                        continue;
                    }

                    if (jobHandle != 0)
                    {
                        try { Win32Native.AssignProcessToJobObject(jobHandle, proc.Handle); } catch { }
                    }

                    proc.BeginOutputReadLine();
                    proc.BeginErrorReadLine();

                    var immediateExit = false;
                    var immediateExitCode = 0;
                    var pid = 0;
                    lock (procGate)
                    {
                        if (proc.HasExited)
                        {
                            immediateExit = true;
                            try { immediateExitCode = proc.ExitCode; } catch { }
                        }
                        else
                        {
                            pid = proc.Id;
                            setActiveMihomo(proc);
                        }
                    }

                    if (immediateExit)
                    {
                        try { proc.Dispose(); } catch { }
                        await SendLineAsync($"ERR Core exited immediately (code {immediateExitCode}).").ConfigureAwait(false);
                        continue;
                    }

                    await SendLineAsync($"STARTED {pid}").ConfigureAwait(false);
                    startedSent.TrySetResult();
                }
                catch (Exception ex)
                {
                    await SendLineAsync("ERR " + ex.Message.Replace('\r', ' ').Replace('\n', ' ')).ConfigureAwait(false);
                }
            }
        }

        return (explicitQuit, peerVerified);
    }

    private static nint CreateKillOnCloseJobObject()
    {
        try
        {
            var job = Win32Native.CreateJobObjectW(0, null);
            if (job == 0) return 0;
            var info = new Win32Native.JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = new Win32Native.JOBOBJECT_BASIC_LIMIT_INFORMATION
                {
                    LimitFlags = Win32Native.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                }
            };
            if (!Win32Native.SetInformationJobObject(
                    job,
                    Win32Native.JobObjectExtendedLimitInformation,
                    ref info,
                    (uint)Marshal.SizeOf<Win32Native.JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()))
            {
                Win32Native.CloseHandle(job);
                return 0;
            }
            return job;
        }
        catch
        {
            return 0;
        }
    }
}

/// <summary>
/// IPC client used by <see cref="CoreManager"/> to communicate with <see cref="ElevatedTunHelperServer"/>
/// running as the <c>LocalSystem</c> <c>DartTunService</c> Windows Service — zero GUI restart and zero
/// repeated UAC prompts after one-time service installation.
/// </summary>
internal sealed class ElevatedTunHelperClient : IDisposable
{
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private NamedPipeClientStream? _pipe;
    private StreamWriter? _writer;
    private CancellationTokenSource? _readerCts;
    private volatile TaskCompletionSource<string>? _pendingReply;
    private volatile int _remoteMihomoPid;

    public bool IsConnected => _pipe is { IsConnected: true };
    public int? RemoteMihomoPid
    {
        get
        {
            var pid = _remoteMihomoPid;
            return pid > 0 ? pid : null;
        }
    }

    public event Action<string>? LogLineReceived;
    public event Action<int>? RemoteProcessExited;

    public async Task EnsureConnectedAsync(string runtimeDir, string? mihomoBinPath, string lang, CancellationToken ct)
    {
        if (IsConnected) return;

        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsConnected) return;
            DisconnectInternal();

            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
                throw new InvalidOperationException("Cannot locate Dart.exe to start Dart TUN service.");

            var ownerSid = WindowsIdentity.GetCurrent().User?.Value;
            if (string.IsNullOrWhiteSpace(ownerSid))
                throw new InvalidOperationException("Cannot resolve current Windows user SID.");

            // 1. Fast path: DartTunService is already installed in the protected directory with matching
            //    Dart.exe & mihomo.exe hashes for this user SID -> ZERO UAC!
            var needsInstall = !ElevatedTunHelperServer.IsServiceInstalledAndMatching(exePath, mihomoBinPath, ownerSid, out _);
            if (!needsInstall)
            {
                if (!ElevatedTunHelperServer.TryStartInstalledServiceWithoutElevation(out _))
                    needsInstall = true;
            }

            // 2. One-time install/upgrade path: stage binaries into admin-only %ProgramFiles%\DartTunService
            //    and register DartTunService as LocalSystem (Demand-Start)
            if (needsInstall)
            {
                if (AdminService.IsAdministrator())
                {
                    await Task.Run(() => ElevatedTunHelperServer.InstallAndStartService(ownerSid, mihomoBinPath), ct).ConfigureAwait(false);
                }
                else
                {
                    await InstallServiceViaUacAsync(exePath, mihomoBinPath, ownerSid, lang, ct).ConfigureAwait(false);
                }
            }

            // 3. Connect to DartTunService's restricted Named Pipe
            var pipeName = ElevatedTunHelperServer.BuildServicePipeName(ownerSid);
            var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            var sw = Stopwatch.StartNew();
            Exception? lastErr = null;
            while (sw.ElapsedMilliseconds < 12_000)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await client.ConnectAsync(500, ct).ConfigureAwait(false);
                    lastErr = null;
                    break;
                }
                catch (TimeoutException ex)
                {
                    lastErr = ex;
                    await Task.Delay(120, ct).ConfigureAwait(false);
                }
                catch (IOException ex)
                {
                    lastErr = ex;
                    await Task.Delay(120, ct).ConfigureAwait(false);
                }
            }

            if (!client.IsConnected)
            {
                client.Dispose();
                throw new TimeoutException(
                    lang == "en"
                        ? $"Timed out connecting to Dart TUN service ({lastErr?.Message ?? "no response"})."
                        : $"连接 Dart TUN 系统服务超时（{lastErr?.Message ?? "无响应"}）。");
            }

            _pipe = client;
            _writer = new StreamWriter(client, new UTF8Encoding(false), bufferSize: 4096, leaveOpen: true) { AutoFlush = true };
            _readerCts = new CancellationTokenSource();
            StartReaderLoop(client, _readerCts.Token);

            var pingReply = await SendCommandAsync("PING", 5000, ct).ConfigureAwait(false);
            if (!string.Equals(pingReply, "PONG", StringComparison.Ordinal))
            {
                DisconnectInternal();
                throw new IOException($"Unexpected Dart TUN service handshake response: {pingReply}");
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private static async Task InstallServiceViaUacAsync(string exePath, string? mihomoBinPath, string ownerSid, string lang, CancellationToken ct)
    {
        var errFile = Path.Combine(Path.GetTempPath(), $"dart-tun-svc-{Guid.NewGuid():N}.err");
        var mihomoArg = !string.IsNullOrWhiteSpace(mihomoBinPath) ? $" --mihomo-bin \"{mihomoBinPath}\"" : "";
        Process? proc;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = $"{ElevatedTunHelperServer.InstallServiceSwitchArg} --owner-sid \"{ownerSid}\"{mihomoArg} --error-file \"{errFile}\"",
                Verb = "runas",
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            proc = Process.Start(psi);
            if (proc == null)
                throw new InvalidOperationException("Failed to launch Dart TUN service installer.");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            FileUtils.TryDelete(errFile);
            throw new TunElevationCanceledException(
                lang == "en"
                    ? "Administrator authorization was canceled."
                    : "已取消管理员授权，未启用 Dart TUN。");
        }
        catch
        {
            FileUtils.TryDelete(errFile);
            throw;
        }

        using (proc)
        {
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(25));
                await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                if (proc.ExitCode != 0)
                {
                    var detail = "";
                    try
                    {
                        if (File.Exists(errFile))
                            detail = File.ReadAllText(errFile, Encoding.UTF8).Trim();
                    }
                    catch { }
                    var detailSuffix = string.IsNullOrWhiteSpace(detail) ? "" : $": {detail}";
                    throw new InvalidOperationException(
                        lang == "en"
                            ? $"Failed to install or start Dart TUN service (exit code {proc.ExitCode}){detailSuffix}"
                            : $"安装或启动 Dart TUN 系统服务失败（错误码 {proc.ExitCode}）{detailSuffix}");
                }
            }
            finally
            {
                FileUtils.TryDelete(errFile);
            }
        }
    }

    public async Task<int> StartMihomoAsync(TunHelperStartRequest request, CancellationToken ct)
    {
        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(request, DartJsonContext.Compact.TunHelperStartRequest);
        var reply = await SendCommandAsync("START " + Convert.ToBase64String(jsonBytes), 12_000, ct).ConfigureAwait(false);
        if (reply.StartsWith("STARTED ", StringComparison.Ordinal) &&
            int.TryParse(reply[8..].Trim(), out var pid) && pid > 0)
        {
            _remoteMihomoPid = pid;
            return pid;
        }
        var msg = reply.StartsWith("ERR ", StringComparison.Ordinal) ? reply[4..] : reply;
        throw new InvalidOperationException(string.IsNullOrWhiteSpace(msg) ? "Dart TUN service failed to start mihomo." : msg);
    }

    public async Task StopMihomoAsync()
    {
        _remoteMihomoPid = 0;
        if (!IsConnected) return;
        try
        {
            await SendCommandAsync("STOP", 8000, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            DisconnectInternal();
        }
    }

    public async Task DisconnectGracefullyAsync()
    {
        _remoteMihomoPid = 0;
        if (IsConnected)
        {
            try
            {
                await SendCommandAsync("QUIT", 2500, CancellationToken.None).ConfigureAwait(false);
            }
            catch { }
        }
        DisconnectInternal();
    }

    public void ShutdownSync()
    {
        _remoteMihomoPid = 0;
        var w = _writer;
        if (w != null && IsConnected)
        {
            try { w.WriteLine("QUIT"); } catch { }
        }
        DisconnectInternal();
    }

    private async Task<string> SendCommandAsync(string command, int timeoutMs, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_writer == null || !IsConnected)
                throw new IOException("Dart TUN service pipe is not connected.");
            _pendingReply = tcs;
            await _writer.WriteLineAsync(command).ConfigureAwait(false);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeoutMs);
            return await tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        finally
        {
            if (ReferenceEquals(_pendingReply, tcs))
                _pendingReply = null;
            _writeLock.Release();
        }
    }

    private void StartReaderLoop(NamedPipeClientStream pipe, CancellationToken token)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                using var reader = new StreamReader(pipe, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, bufferSize: 8192, leaveOpen: true);
                while (!token.IsCancellationRequested && pipe.IsConnected)
                {
                    var line = await reader.ReadLineAsync(token).ConfigureAwait(false);
                    if (line == null) break;

                    if (line.StartsWith("LOG ", StringComparison.Ordinal))
                    {
                        try
                        {
                            var raw = Encoding.UTF8.GetString(Convert.FromBase64String(line[4..]));
                            LogLineReceived?.Invoke(raw);
                        }
                        catch { }
                    }
                    else if (line.StartsWith("EXITED ", StringComparison.Ordinal))
                    {
                        var code = 0;
                        int.TryParse(line[7..].Trim(), out code);
                        _remoteMihomoPid = 0;
                        RemoteProcessExited?.Invoke(code);
                    }
                    else
                    {
                        var pending = Interlocked.Exchange(ref _pendingReply, null);
                        pending?.TrySetResult(line);
                    }
                }
            }
            catch { }
            finally
            {
                var pending = Interlocked.Exchange(ref _pendingReply, null);
                pending?.TrySetException(new IOException("Dart TUN service disconnected."));
                var hadRunningMihomo = Interlocked.Exchange(ref _remoteMihomoPid, 0) > 0;
                if (ReferenceEquals(_pipe, pipe))
                    DisconnectInternal();
                if (hadRunningMihomo)
                    RemoteProcessExited?.Invoke(-1);
            }
        }, token);
    }

    private void DisconnectInternal()
    {
        _remoteMihomoPid = 0;
        try { _readerCts?.Cancel(); } catch { }
        try { _readerCts?.Dispose(); } catch { }
        _readerCts = null;
        try { _writer?.Dispose(); } catch { }
        _writer = null;
        try { _pipe?.Dispose(); } catch { }
        _pipe = null;
    }

    public void Dispose()
    {
        ShutdownSync();
        _lifecycleLock.Dispose();
        _writeLock.Dispose();
    }
}
