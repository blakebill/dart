using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Serialization;
using Dart.Core.Models;
using Dart.Core.Storage;
using Microsoft.Win32.SafeHandles;

namespace Dart.Core.Runtime;

public sealed class TunElevationCanceledException(string message) : OperationCanceledException(message);

public sealed class TunHelperStartRequest
{
    public string CoreType { get; set; } = AppConstants.CoreTypeFletch;
    public string BinPath { get; set; } = "";
    public string ConfigYamlPath { get; set; } = "";
    public string CoreDataDirectory { get; set; } = "";
    public string RuntimeDirectory { get; set; } = "";
    public bool EnableTun { get; set; } = true;

    [JsonPropertyName("mihomoDirectory")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LegacyMihomoDirectory
    {
        get => null;
        set { if (string.IsNullOrEmpty(CoreDataDirectory) && !string.IsNullOrWhiteSpace(value)) CoreDataDirectory = value; }
    }
}

/// <summary>Manages the on-demand <c>LocalSystem</c> Windows Service (<c>DartTunService</c>) embedded in <c>Dart.exe</c>.</summary>
public static partial class ElevatedTunHelperServer
{
    public const string ServiceName = "DartTunService";
    public const string ServiceDisplayName = "Dart TUN Helper Service";

    public const string ServiceSwitchArg = "--tun-service";
    public const string InstallServiceSwitchArg = "--install-tun-service";
    public const string UninstallServiceSwitchArg = "--uninstall-tun-service";
    public const string SwitchArg = "--tun-helper";

    public static string ProtectedServiceDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "DartTunService");
    public static string ProtectedServiceWorkDirectory => Path.Combine(ProtectedServiceDirectory, "workdir");
    public static string ProtectedServiceExePath => Path.Combine(ProtectedServiceDirectory, "Dart.exe");
    public static string ProtectedServiceMihomoPath => Path.Combine(ProtectedServiceDirectory, AppConstants.MihomoBinaryName);
    public static string ProtectedServiceFletchPath => Path.Combine(ProtectedServiceDirectory, AppConstants.FletchBinaryName);

    public static bool IsPermittedCoreBinaryName(string? fileName) =>
        string.Equals(fileName, AppConstants.MihomoBinaryName, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(fileName, AppConstants.FletchBinaryName, StringComparison.OrdinalIgnoreCase);

    private const uint SC_MANAGER_CONNECT = 0x0001;
    private const uint SC_MANAGER_ALL_ACCESS = 0xF003F;

    private const uint SERVICE_QUERY_CONFIG = 0x0001;
    private const uint SERVICE_QUERY_STATUS = 0x0004;
    private const uint SERVICE_START = 0x0010;
    private const uint SERVICE_STOP = 0x0020;
    private const uint DELETE = 0x00010000;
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

    [LibraryImport("advapi32.dll", EntryPoint = "OpenSCManagerW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint OpenSCManagerW(string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);

    [LibraryImport("advapi32.dll", EntryPoint = "CreateServiceW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint CreateServiceW(
        nint hSCManager, string lpServiceName, string lpDisplayName, uint dwDesiredAccess, uint dwServiceType,
        uint dwStartType, uint dwErrorControl, string lpBinaryPathName, string? lpLoadOrderGroup, nint lpdwTagId,
        string? lpDependencies, string? lpServiceStartName, string? lpPassword);

    [LibraryImport("advapi32.dll", EntryPoint = "OpenServiceW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint OpenServiceW(nint hSCManager, string lpServiceName, uint dwDesiredAccess);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseServiceHandle(nint hSCObject);

    [LibraryImport("advapi32.dll", EntryPoint = "StartServiceW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool StartServiceW(nint hService, uint dwNumServiceArgs, nint lpServiceArgVectors);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ControlService(nint hService, uint dwControl, out SERVICE_STATUS lpServiceStatus);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteService(nint hService);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryServiceStatus(nint hService, out SERVICE_STATUS lpServiceStatus);

    [LibraryImport("advapi32.dll", EntryPoint = "QueryServiceConfigW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryServiceConfigW(nint hService, nint lpServiceConfig, uint cbBufSize, out uint pcbBytesNeeded);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetServiceObjectSecurity(nint hService, uint dwSecurityInformation, nint lpSecurityDescriptor);

    [LibraryImport("advapi32.dll", EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string stringSecurityDescriptor, uint stringSDRevision, out nint securityDescriptor, out uint securityDescriptorSize);

    [LibraryImport("advapi32.dll", EntryPoint = "StartServiceCtrlDispatcherW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool StartServiceCtrlDispatcherW(nint lpServiceStartTable);

    [LibraryImport("advapi32.dll", EntryPoint = "RegisterServiceCtrlHandlerExW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static unsafe partial nint RegisterServiceCtrlHandlerExW(
        string lpServiceName, delegate* unmanaged[Stdcall]<uint, uint, nint, nint, uint> lpHandlerProc, nint lpContext);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetServiceStatus(nint hServiceStatus, ref SERVICE_STATUS lpServiceStatus);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint LocalFree(nint hMem);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);

    private static string _serviceOwnerSid = "";

    private static bool HasArg(string[] args, string flag) =>
        args.Any(a => string.Equals(a, flag, StringComparison.OrdinalIgnoreCase));

    public static bool IsHelperInvocation(string[] args) =>
        HasArg(args, ServiceSwitchArg) || HasArg(args, InstallServiceSwitchArg) ||
        HasArg(args, UninstallServiceSwitchArg) || HasArg(args, SwitchArg);

    public static string BuildServicePipeName(string ownerSid) =>
        "DartTunService_" + FileUtils.Sha256Hex(ownerSid.Trim().ToUpperInvariant())[..16];

    public static string BuildServiceBinaryCommand(string exePath, string ownerSid) =>
        $"\"{Path.GetFullPath(exePath.Trim().Trim('"'))}\" {ServiceSwitchArg} --owner-sid \"{new SecurityIdentifier(ownerSid.Trim()).Value}\"";

    public static string BuildServiceDaclSddl(string ownerSid) =>
        // SY/BA get FullControl; ownerSid gets QUERY_CONFIG (CC), QUERY_STATUS (LC), START (RP), STOP (WP), READ_CONTROL (RC)
        $"D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;CCLCRPWPRC;;;{new SecurityIdentifier(ownerSid.Trim()).Value})";

    public static int Run(string[] args)
    {
        if (HasArg(args, InstallServiceSwitchArg))
        {
            var ownerSid = ReadArgValue(args, "--owner-sid");
            var coreBin = ReadArgValue(args, "--core-bin");
            if (string.IsNullOrWhiteSpace(coreBin)) coreBin = ReadArgValue(args, "--mihomo-bin");
            var runtimeDir = ReadArgValue(args, "--runtime-dir");
            var errFile = ReadArgValue(args, "--error-file");
            if (string.IsNullOrWhiteSpace(ownerSid)) return 2;
            try
            {
                InstallAndStartService(ownerSid, coreBin, runtimeDir);
                return 0;
            }
            catch (Exception ex)
            {
                if (!string.IsNullOrWhiteSpace(errFile) && !HasReparsePointInPath(errFile))
                {
                    try
                    {
                        using var fs = new FileStream(errFile, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                        using var sw = new StreamWriter(fs, new UTF8Encoding(false));
                        sw.Write(ex.Message);
                    }
                    catch { }
                }
                return 1;
            }
        }

        if (HasArg(args, UninstallServiceSwitchArg))
        {
            try { UninstallService(); return 0; } catch { return 1; }
        }

        if (HasArg(args, ServiceSwitchArg))
        {
            var ownerSid = ReadArgValue(args, "--owner-sid");
            return string.IsNullOrWhiteSpace(ownerSid) ? 2 : RunAsWindowsService(ownerSid);
        }

        return RunStandaloneHelper(args);
    }

    private static string ReadArgValue(string[] args, string flag)
    {
        for (var i = 0; i < args.Length - 1; i++)
            if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                return args[i + 1].Trim();
        return "";
    }
}
