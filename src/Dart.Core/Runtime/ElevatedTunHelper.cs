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
}
