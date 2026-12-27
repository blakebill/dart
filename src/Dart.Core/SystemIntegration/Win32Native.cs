using System.Buffers;
using System.Buffers.Binary;
using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Dart.Core.Models;
using Dart.Core.Storage;
using Microsoft.Win32.SafeHandles;
using static System.Runtime.InteropServices.StringMarshalling;
using static System.Runtime.InteropServices.UnmanagedType;
using static Dart.Core.Models.Rt;

namespace Dart.Core.SystemIntegration;

internal static partial class Win32Native {
    private const string K32 = "kernel32.dll", U32 = "user32.dll", Adv = "advapi32.dll",
        Fw = "FirewallAPI.dll", Ole = "ole32.dll", Cc = "comctl32.dll";
    public const int INTERNET_OPTION_REFRESH = 37, INTERNET_OPTION_SETTINGS_CHANGED = 39, AF_UNSPEC = 0, AF_INET = 2, AF_INET6 = 23;
    public const int MIB_IPPROTO_NETMGMT = 3;
    public const int TCP_TABLE_OWNER_PID_LISTENER = 3, JobObjectExtendedLimitInformation = 9, MDT_EFFECTIVE_DPI = 0;
    public const int DWMWA_EXTENDED_FRAME_BOUNDS = 9, GWLP_HWNDPARENT = -8, IMAGE_ICON = 1, SM_CXSMICON = 49, SM_CYSMICON = 50;
    public const int SW_HIDE = 0, SW_SHOWNORMAL = 1, SW_SHOWMAXIMIZED = 3, SW_SHOW = 5, SW_RESTORE = 9, SM_REMOTESESSION = 0x1000;
    public const int RPC_E_CHANGED_MODE = unchecked((int)0x80010106), HRESULT_FILE_NOT_FOUND = unchecked((int)0x80070002);
    public const int HRESULT_PATH_NOT_FOUND = unchecked((int)0x80070003), E_ACCESSDENIED = unchecked((int)0x80070005);
    public const uint MIB_TCP_STATE_LISTEN = 2, ERROR_INSUFFICIENT_BUFFER = 122, JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;
    public const uint GENERIC_READ = 0x80000000, FILE_SHARE_READ = 0x1, FILE_SHARE_WRITE = 0x2, OPEN_EXISTING = 3;
    public const uint FILE_ATTRIBUTE_REPARSE_POINT = 0x00000400, FILE_ATTRIBUTE_DIRECTORY = 0x00000010;
    public const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;
    public const uint FILE_NAME_NORMALIZED = 0x0, PROCESS_QUERY_LIMITED_INFORMATION = 0x1000, TOKEN_QUERY = 0x0008;
    public const uint CLSCTX_INPROC_SERVER = 0x1, COINIT_MULTITHREADED = 0x0, COINIT_APARTMENTTHREADED = 0x2;
    public const uint COINIT_DISABLE_OLE1DDE = 0x4, NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2;
    public const uint NIF_MESSAGE = 0x1, NIF_ICON = 0x2, NIF_TIP = 0x4, NIF_INFO = 0x10, WM_CLOSE = 0x0010;
    public const uint NIIF_INFO = 0x1, NIIF_WARNING = 0x2, NIIF_ERROR = 0x3;
    public const uint WM_QUERYENDSESSION = 0x0011, WM_ENDSESSION = 0x0016, WM_SETTINGCHANGE = 0x001A, WM_CANCELMODE = 0x001F;
    public const uint WM_GETMINMAXINFO = 0x0024, WM_CONTEXTMENU = 0x007B, WM_DISPLAYCHANGE = 0x007E, WM_NCDESTROY = 0x0082;
    public const uint WM_NCMOUSEMOVE = 0x00A0, WM_MOUSEMOVE = 0x0200, WM_LBUTTONUP = 0x0202, WM_LBUTTONDBLCLK = 0x0203;
    public const uint WM_RBUTTONUP = 0x0205, WM_POWERBROADCAST = 0x0218, WM_ENTERSIZEMOVE = 0x0231, WM_EXITSIZEMOVE = 0x0232;
    public const uint WM_NCMOUSELEAVE = 0x02A2, WM_MOUSELEAVE = 0x02A3, WM_DPICHANGED = 0x02E0, WM_USER = 0x0400;
    public const uint NIN_BALLOONUSERCLICK = WM_USER + 5;
    public const uint WM_CAPTURECHANGED = 0x0215, WM_WTSSESSION_CHANGE = 0x02B1, NOTIFY_FOR_THIS_SESSION = 0, SMTO_ABORTIFHUNG = 0x0002;
    public const uint WM_TRAYICON = WM_USER + 0x155, DEVICE_NOTIFY_WINDOW_HANDLE = 0, RDW_INVALIDATE = 0x1, RDW_FRAME = 0x400;
    public const uint SPI_SETWORKAREA = 0x002F, SWP_NOSIZE = 0x01, SWP_NOMOVE = 0x02, SWP_NOZORDER = 0x04;
    public const uint SWP_NOACTIVATE = 0x10, SWP_FRAMECHANGED = 0x20, MONITOR_DEFAULTTONEAREST = 0x2, LR_LOADFROMFILE = 0x10;
    public const uint TH32CS_SNAPPROCESS = 0x2, MF_STRING = 0, MF_GRAYED = 0x1, MF_CHECKED = 0x8, MF_POPUP = 0x10;
    public const uint MF_SEPARATOR = 0x800, TPM_RIGHTBUTTON = 0x2, TPM_BOTTOMALIGN = 0x20, TPM_RETURNCMD = 0x100;
    public const nuint PBT_APMRESUMESUSPEND = 0x7, PBT_APMRESUMEAUTOMATIC = 0x12, HTNOWHERE = 0;
    public const nuint WTS_CONSOLE_CONNECT = 0x1, WTS_CONSOLE_DISCONNECT = 0x2, WTS_REMOTE_CONNECT = 0x3;
    public const nuint WTS_REMOTE_DISCONNECT = 0x4, WTS_SESSION_LOCK = 0x7, WTS_SESSION_UNLOCK = 0x8;
    public static readonly nint INVALID_HANDLE_VALUE = new(-1);

    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] public struct FILETIME { public uint dwLowDateTime, dwHighDateTime; }
    [StructLayout(LayoutKind.Sequential)]
    public struct BY_HANDLE_FILE_INFORMATION {
        public uint dwFileAttributes;
        public FILETIME ftCreationTime, ftLastAccessTime, ftLastWriteTime;
        public uint dwVolumeSerialNumber, nFileSizeHigh, nFileSizeLow, nNumberOfLinks, nFileIndexHigh, nFileIndexLow;
    }
    [StructLayout(LayoutKind.Sequential)] public struct SID_AND_ATTRIBUTES { public nint Sid; public uint Attributes; }
    [StructLayout(LayoutKind.Sequential)] public struct INET_FIREWALL_AC_CAPABILITIES { public uint count; public nint capabilities; }
    [StructLayout(LayoutKind.Sequential)] public struct INET_FIREWALL_AC_BINARIES { public uint count; public nint binaries; }
    [StructLayout(LayoutKind.Sequential)]
    public struct MINMAXINFO { public POINT ptReserved, ptMaxSize, ptMaxPosition, ptMinTrackSize, ptMaxTrackSize; }
    [StructLayout(LayoutKind.Sequential)]
    public struct MONITORINFO { public uint cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }
    [StructLayout(LayoutKind.Sequential)]
    public struct MIB_TCPROW_OWNER_PID { public uint dwState, dwLocalAddr, dwLocalPort, dwRemoteAddr, dwRemotePort, dwOwningPid; }
    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct NOTIFYICONDATAW {
        public uint cbSize; public nint hWnd; public uint uID, uFlags, uCallbackMessage; public nint hIcon;
        public fixed ushort szTip[128]; public uint dwState, dwStateMask; public fixed ushort szInfo[256];
        public uint uVersion; public fixed ushort szInfoTitle[64]; public uint dwInfoFlags; public Guid guidItem;
        public nint hBalloonIcon;
    }
    [StructLayout(LayoutKind.Sequential)]
    public struct WNDCLASSEXW {
        public uint cbSize, style; public nint lpfnWndProc; public int cbClsExtra, cbWndExtra;
        public nint hInstance, hIcon, hCursor, hbrBackground, lpszMenuName, lpszClassName, hIconSm;
    }
    [StructLayout(LayoutKind.Sequential)]
    public struct INET_FIREWALL_APP_CONTAINER {
        public nint appContainerSid, userSid, appContainerName, displayName, description;
        public INET_FIREWALL_AC_CAPABILITIES capabilities; public INET_FIREWALL_AC_BINARIES binaries;
        public nint workingDirectory, packageFullName;
    }
    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct MIB_TCP6ROW_OWNER_PID {
        public fixed byte ucLocalAddr[16]; public uint dwLocalScopeId, dwLocalPort;
        public fixed byte ucRemoteAddr[16]; public uint dwRemoteScopeId, dwRemotePort, dwState, dwOwningPid;
    }
    [StructLayout(LayoutKind.Sequential)]
    public struct JOBOBJECT_BASIC_LIMIT_INFORMATION {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit; public uint LimitFlags;
        public nuint MinimumWorkingSetSize, MaximumWorkingSetSize; public uint ActiveProcessLimit;
        public nint Affinity; public uint PriorityClass, SchedulingClass;
    }
    [StructLayout(LayoutKind.Sequential)]
    public struct IO_COUNTERS {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }
    [StructLayout(LayoutKind.Sequential)]
    public struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation; public IO_COUNTERS IoInfo;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }
    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct PROCESSENTRY32W {
        public uint dwSize, cntUsage, th32ProcessID; public nuint th32DefaultHeapID;
        public uint th32ModuleID, cntThreads, th32ParentProcessID; public int pcPriClassBase;
        public uint dwFlags; public fixed char szExeFile[260];
    }
    [StructLayout(LayoutKind.Explicit, Size = 28)]
    public unsafe struct SOCKADDR_INET {
        [FieldOffset(0)] public ushort Family; [FieldOffset(4)] public fixed byte Ipv4Addr[4];
        [FieldOffset(8)] public fixed byte Ipv6Addr[16]; [FieldOffset(24)] public uint Ipv6ScopeId;
    }
    [StructLayout(LayoutKind.Sequential)]
    public struct IP_ADDRESS_PREFIX { public SOCKADDR_INET Prefix; public byte PrefixLength; private byte _p1, _p2, _p3; }
    [StructLayout(LayoutKind.Sequential)]
    public struct MIB_IPFORWARD_ROW2 {
        public ulong InterfaceLuid; public uint InterfaceIndex; public IP_ADDRESS_PREFIX DestinationPrefix; public SOCKADDR_INET NextHop;
        public byte SitePrefixLength; private byte _p1, _p2, _p3; public uint ValidLifetime, PreferredLifetime, Metric; public int Protocol;
        public byte Loopback, AutoconfigureAddress, Publish, Immortal; public uint Age; public int Origin;
    }

    [LibraryImport("wininet.dll")][return: MarshalAs(Bool)] public static partial bool InternetSetOptionW(nint h, int o, nint b, int l);
    [LibraryImport("dnsapi.dll")][return: MarshalAs(Bool)] public static partial bool DnsFlushResolverCache();
    [LibraryImport(Fw)] public static partial uint NetworkIsolationEnumAppContainers(uint f, out uint c, out nint acs);
    [LibraryImport(Fw)] public static partial uint NetworkIsolationFreeAppContainers(nint acs);
    [LibraryImport(Fw)] public static partial uint NetworkIsolationGetAppContainerConfig(out uint c, out nint sids);
    [LibraryImport(Fw)] public static partial uint NetworkIsolationSetAppContainerConfig(uint c, nint sids);
    [LibraryImport(Ole)] public static partial int CoInitializeEx(nint reserved, uint coInit);
    [LibraryImport(Ole)] public static partial void CoUninitialize();
    [LibraryImport(Ole)] public static partial int CoCreateInstance(ref Guid c, nint o, uint x, ref Guid i, out nint p);
    [LibraryImport(K32)] public static partial nint GetProcessHeap();
    [LibraryImport(K32)][return: MarshalAs(Bool)] public static partial bool HeapFree(nint h, uint f, nint m);
    [LibraryImport(K32)] public static partial nint GetCurrentProcess();
    [LibraryImport(K32)] public static partial uint GetCurrentThreadId();
    [LibraryImport(K32)][return: MarshalAs(Bool)] public static partial bool SetProcessWorkingSetSize(nint p, nint min, nint max);
    [LibraryImport(K32, StringMarshalling = Utf16)] public static partial nint GetModuleHandleW(string? mod);
    [LibraryImport(K32, StringMarshalling = Utf16)] public static partial nint CreateJobObjectW(nint a, string? n);
    [LibraryImport(K32)]
    [return: MarshalAs(Bool)]
    public static partial bool SetInformationJobObject(nint j, int cls, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION info, uint len);
    [LibraryImport(K32)][return: MarshalAs(Bool)] public static partial bool AssignProcessToJobObject(nint j, nint p);
    [LibraryImport(K32)][return: MarshalAs(Bool)] public static partial bool CloseHandle(nint h);
    [LibraryImport(K32, StringMarshalling = Utf16, SetLastError = true)]
    public static partial nint CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode, nint lpSecurityAttributes,
        uint dwCreationDisposition, uint dwFlagsAndAttributes, nint hTemplateFile);
    [LibraryImport(K32, SetLastError = true)]
    [return: MarshalAs(Bool)]
    public static partial bool GetFileInformationByHandle(SafeFileHandle hFile, out BY_HANDLE_FILE_INFORMATION lpFileInformation);
    [LibraryImport(K32, SetLastError = true)]
    public static unsafe partial uint GetFinalPathNameByHandleW(SafeFileHandle hFile, char* lpszFilePath, uint cchFilePath, uint dwFlags);
    [LibraryImport(K32, SetLastError = true)]
    [return: MarshalAs(Bool)]
    public static partial bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);
    [LibraryImport(K32, SetLastError = true)]
    [return: MarshalAs(Bool)]
    public static partial bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);
    [LibraryImport(K32, SetLastError = true)] public static partial nint OpenProcess(uint desiredAccess, [MarshalAs(Bool)] bool inherit, uint pid);
    [LibraryImport(Adv, SetLastError = true)]
    [return: MarshalAs(Bool)]
    public static partial bool OpenProcessToken(nint processHandle, uint desiredAccess, out nint tokenHandle);
    [LibraryImport(K32)] public static partial nint CreateToolhelp32Snapshot(uint f, uint pid);
    [LibraryImport(K32)][return: MarshalAs(Bool)] public static partial bool Process32FirstW(nint s, ref PROCESSENTRY32W p);
    [LibraryImport(K32)][return: MarshalAs(Bool)] public static partial bool Process32NextW(nint s, ref PROCESSENTRY32W p);
    [LibraryImport("iphlpapi.dll")]
    public static partial uint GetExtendedTcpTable(nint t, ref int sz, [MarshalAs(Bool)] bool ord, int af, int cls, uint r);
    [LibraryImport("iphlpapi.dll")] public static partial uint GetIpForwardTable2(ushort af, out nint table);
    [LibraryImport("iphlpapi.dll")] public static partial void FreeMibTable(nint mem);
    [LibraryImport("iphlpapi.dll")] public static partial void InitializeIpForwardEntry(out MIB_IPFORWARD_ROW2 row);
    [LibraryImport("iphlpapi.dll")] public static partial uint CreateIpForwardEntry2(ref MIB_IPFORWARD_ROW2 row);
    [LibraryImport("iphlpapi.dll")] public static partial uint DeleteIpForwardEntry2(ref MIB_IPFORWARD_ROW2 row);
    [LibraryImport("shell32.dll")][return: MarshalAs(Bool)] public static partial bool Shell_NotifyIconW(uint m, ref NOTIFYICONDATAW d);
    [LibraryImport("shcore.dll")] public static partial int GetDpiForMonitor(nint m, int t, out uint x, out uint y);
    [LibraryImport("dwmapi.dll")] public static partial int DwmGetWindowAttribute(nint h, int a, out RECT v, int cb);
    [LibraryImport("uxtheme.dll", EntryPoint = "#135")] public static partial int SetPreferredAppMode(int mode);
    [LibraryImport("uxtheme.dll", EntryPoint = "#136")] public static partial void FlushMenuThemes();
    [LibraryImport(Cc)]
    [return: MarshalAs(Bool)]
    public static unsafe partial bool SetWindowSubclass(
        nint h, delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nuint, nuint, nint> fn, nuint id, nuint data);
    [LibraryImport(Cc)]
    [return: MarshalAs(Bool)]
    public static unsafe partial bool RemoveWindowSubclass(
        nint h, delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nuint, nuint, nint> fn, nuint id);
    [LibraryImport(Cc)] public static partial nint DefSubclassProc(nint h, uint m, nuint w, nint l);
    [LibraryImport(U32)] public static partial ushort RegisterClassExW(ref WNDCLASSEXW wc);
    [LibraryImport(U32, StringMarshalling = Utf16)]
    public static partial nint CreateWindowExW(
        uint ex, string cls, string name, uint st, int x, int y, int w, int h, nint p, nint m, nint i, nint lp);
    [LibraryImport(U32)] public static partial nint DefWindowProcW(nint h, uint m, nuint w, nint l);
    [LibraryImport(U32)][return: MarshalAs(Bool)] public static partial bool DestroyWindow(nint h);
    [LibraryImport(U32)] public static partial nint CreatePopupMenu();
    [LibraryImport(U32)][return: MarshalAs(Bool)] public static partial bool DestroyMenu(nint m);
    [LibraryImport(U32, StringMarshalling = Utf16)]
    [return: MarshalAs(Bool)]
    public static partial bool AppendMenuW(nint m, uint f, nuint id, string? text);
    [LibraryImport(U32)][return: MarshalAs(Bool)] public static partial bool GetCursorPos(out POINT pt);
    [LibraryImport(U32)][return: MarshalAs(Bool)] public static partial bool SetForegroundWindow(nint h);
    [LibraryImport(U32)][return: MarshalAs(Bool)] public static partial bool AllowSetForegroundWindow(int pid);
    [LibraryImport(U32)] public static partial uint GetDpiForSystem();
    [LibraryImport(U32)] public static partial int GetSystemMetricsForDpi(int idx, uint dpi);
    [LibraryImport(U32)][return: MarshalAs(Bool)] public static partial bool ShowWindow(nint h, int cmd);
    [LibraryImport(U32)][return: MarshalAs(Bool)] public static partial bool IsIconic(nint h);
    [LibraryImport(U32)] public static partial int TrackPopupMenuEx(nint m, uint f, int x, int y, nint h, nint tpm);
    [LibraryImport(U32, StringMarshalling = Utf16)] public static partial nint LoadImageW(nint i, string n, uint t, int x, int y, uint l);
    [LibraryImport(U32)]
    public static partial nint CreateIconFromResourceEx(
        byte[] bits, uint sz, [MarshalAs(Bool)] bool icon, uint ver, int cx, int cy, uint f);
    [LibraryImport(U32)][return: MarshalAs(Bool)] public static partial bool DestroyIcon(nint icon);
    [LibraryImport(U32)] public static partial uint GetDpiForWindow(nint h);
    [LibraryImport(U32)][return: MarshalAs(Bool)] public static partial bool GetWindowRect(nint h, out RECT r);
    [LibraryImport(U32)][return: MarshalAs(Bool)] public static partial bool GetClientRect(nint h, out RECT r);
    [LibraryImport(U32)] public static partial nint SendMessageW(nint h, uint m, nuint w, nint l);
    [LibraryImport(U32, StringMarshalling = Utf16)]
    public static partial nint SendMessageTimeoutW(nint h, uint m, nuint w, string l, uint flags, uint timeoutMs, out nuint result);
    public static void BroadcastEnvironmentSettingChange() =>
        Try(() => SendMessageTimeoutW(new(-1), WM_SETTINGCHANGE, 0, "Environment", SMTO_ABORTIFHUNG, 1500, out _));
    [LibraryImport(U32)][return: MarshalAs(Bool)] public static partial bool SetWindowPos(nint h, nint a, int x, int y, int cx, int cy, uint f);
    [LibraryImport(U32)] public static partial nint MonitorFromWindow(nint h, uint f);
    [LibraryImport(U32)][return: MarshalAs(Bool)] public static partial bool GetMonitorInfoW(nint m, ref MONITORINFO mi);
    [LibraryImport(U32)] public static partial int GetSystemMetrics(int idx);
    [LibraryImport(U32)][return: MarshalAs(Bool)] public static partial bool PostMessageW(nint h, uint m, nuint w, nint l);
    [LibraryImport(U32, StringMarshalling = Utf16)] public static partial uint RegisterWindowMessageW(string t);
    [LibraryImport(U32, StringMarshalling = Utf16)][return: MarshalAs(Bool)] public static partial bool UnregisterClassW(string c, nint i);
    [LibraryImport(U32)][return: MarshalAs(Bool)] public static partial bool IsZoomed(nint h);
    [LibraryImport(U32)] public static partial nint MonitorFromRect(ref RECT rc, uint f);
    [LibraryImport(U32)] public static partial nint RegisterSuspendResumeNotification(nint h, uint f);
    [LibraryImport(U32)][return: MarshalAs(Bool)] public static partial bool UnregisterSuspendResumeNotification(nint h);
    [LibraryImport(U32, StringMarshalling = Utf16)] public static partial nint FindWindowExW(nint p, nint a, string? c, string? t);
    [LibraryImport(U32)][return: MarshalAs(Bool)] public static partial bool RedrawWindow(nint h, nint rc, nint rgn, uint f);
    [LibraryImport(U32)][return: MarshalAs(Bool)] public static partial bool IsWindowArranged(nint h);
    [LibraryImport(U32)][return: MarshalAs(Bool)] public static partial bool EnableWindow(nint h, [MarshalAs(Bool)] bool en);
    [LibraryImport(U32)][return: MarshalAs(Bool)] public static partial bool IsWindowEnabled(nint h);
    [LibraryImport(U32)][return: MarshalAs(Bool)] public static partial bool IsWindowVisible(nint h);
    [LibraryImport(U32)]
    [return: MarshalAs(Bool)]
    public static unsafe partial bool EnumThreadWindows(uint tid, delegate* unmanaged[Stdcall]<nint, nint, int> fn, nint lp);
    [LibraryImport(U32)] public static partial nint SetWindowLongPtrW(nint h, int idx, nint val);
    [LibraryImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(Bool)]
    public static partial bool WTSRegisterSessionNotification(nint hWnd, uint dwFlags);
    [LibraryImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(Bool)]
    public static partial bool WTSUnRegisterSessionNotification(nint hWnd);

    public static bool TryIsWindowArranged(nint hwnd) => Try(() => hwnd != 0 && IsWindowArranged(hwnd));

    public static nint CreateKillOnCloseJobObject() => Try(() => {
        var job = CreateJobObjectW(0, null); if (job == 0) return (nint)0;
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION {
            BasicLimitInformation = new() { LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE }
        };
        var sz = (uint)Unsafe.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        if (SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref info, sz)) return job;
        CloseHandle(job); return (nint)0;
    });

    public static Dictionary<int, int> QueryTcpListenersByPort() {
        var map = new Dictionary<int, int>();
        EnumTcpRows((p, pid, ov, _) => { if (ov) map[p] = pid; else map.TryAdd(p, pid); return true; });
        return map;
    }

    public static bool TryCheckLoopbackTcpPortsListening(
        int port1, int port2, int expectedPid, out bool port1Listening, out bool port2Listening) {
        bool f1 = port1 <= 0, f2 = port2 <= 0;
        if (f1 && f2) { port1Listening = port2Listening = true; return true; }
        var ok = EnumTcpRows((p, pid, _, lb) => {
            if (!lb || (expectedPid > 0 && pid != expectedPid)) return true;
            if (p == port1) f1 = true; if (p == port2) f2 = true; return !(f1 && f2);
        });
        (port1Listening, port2Listening) = (f1, f2);
        return ok;
    }

    public static bool AreLoopbackTcpPortsListening(int port1, int port2, int expectedPid = 0) =>
        TryCheckLoopbackTcpPortsListening(port1, port2, expectedPid, out var f1, out var f2) && f1 && f2;

    private static unsafe bool EnumTcpRows(Func<int, int, bool, bool, bool> onRow) {
        var buf = ArrayPool<byte>.Shared.Rent(4096);
        var anyOk = false;
        try {
            foreach (var af in (ReadOnlySpan<int>)[AF_INET, AF_INET6]) {
                var size = buf.Length;
                for (var i = 0; i < 4; i++) {
                    if (buf.Length < size) { ArrayPool<byte>.Shared.Return(buf); buf = ArrayPool<byte>.Shared.Rent(size); }
                    fixed (byte* p = buf) {
                        var res = GetExtendedTcpTable((nint)p, ref size, false, af, TCP_TABLE_OWNER_PID_LISTENER, 0);
                        if (res == ERROR_INSUFFICIENT_BUFFER && size > 0) continue;
                        if (res == 0) {
                            anyOk = true;
                            if (!DispatchTcpRows(p, Math.Min(size, buf.Length), af, onRow)) return true;
                        }
                        break;
                    }
                }
            }
            return anyOk;
        } finally { ArrayPool<byte>.Shared.Return(buf); }
    }

    private static unsafe bool DispatchTcpRows(byte* buf, int bufLen, int af, Func<int, int, bool, bool, bool> onRow) {
        if (bufLen < 4) return true;
        var count = Unsafe.ReadUnaligned<int>(buf);
        if (count <= 0) return true;
        var ptr = buf + 4;
        var stride = af == AF_INET ? Unsafe.SizeOf<MIB_TCPROW_OWNER_PID>() : Unsafe.SizeOf<MIB_TCP6ROW_OWNER_PID>();
        var maxRows = (bufLen - 4) / stride;
        if (count > maxRows) count = maxRows;
        for (var i = 0; i < count; i++) {
            uint state, port, pid; bool ov, lb;
            if (af == AF_INET) {
                var r = Unsafe.ReadUnaligned<MIB_TCPROW_OWNER_PID>(ptr + i * stride);
                (state, port, pid, lb) = (r.dwState, r.dwLocalPort, r.dwOwningPid,
                    r.dwLocalAddr == 0 || (r.dwLocalAddr & 0xFF) == 0x7F);
                ov = lb;
            } else {
                var r = Unsafe.ReadUnaligned<MIB_TCP6ROW_OWNER_PID>(ptr + i * stride);
                var s = new ReadOnlySpan<byte>(r.ucLocalAddr, 16);
                (state, port, pid, ov) = (r.dwState, r.dwLocalPort, r.dwOwningPid, false);
                lb = BinaryPrimitives.ReadUInt64BigEndian(s) == 0 && BinaryPrimitives.ReadUInt64BigEndian(s[8..])
                    is 0UL or 1UL or 0x0000_FFFF_0000_0000UL or 0x0000_FFFF_7F00_0001UL;
            }
            if (state == MIB_TCP_STATE_LISTEN && !onRow(BinaryPrimitives.ReverseEndianness((ushort)port), (int)pid, ov, lb))
                return false;
        }
        return true;
    }

    private static string StripExtendedPathPrefix(string raw) =>
        raw.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ? @"\\" + raw[8..]
        : raw.StartsWith(@"\\?\", StringComparison.Ordinal) ? raw[4..] : raw;

    public static unsafe bool TryOpenRegularFileNoReparse(
        string path, out SafeFileHandle? handle, out string finalPath, out long length, out DateTime lastWriteUtc, out string error) {
        (handle, finalPath, length, lastWriteUtc, error) = (null, "", 0, default, "");
        if (string.IsNullOrWhiteSpace(path)) { error = "Empty file path."; return false; }
        var expectedFull = Path.GetFullPath(path);
        var raw = CreateFileW(
            expectedFull, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, 0,
            OPEN_EXISTING, FILE_FLAG_OPEN_REPARSE_POINT, 0);
        if (raw == 0 || raw == INVALID_HANDLE_VALUE) {
            error = $"Failed to open file (Win32 error {Marshal.GetLastWin32Error()}).";
            return false;
        }
        var sfh = new SafeFileHandle(raw, ownsHandle: true);
        try {
            if (!GetFileInformationByHandle(sfh, out var info)) {
                error = $"Failed to query file metadata (Win32 error {Marshal.GetLastWin32Error()}).";
                sfh.Dispose();
                return false;
            }
            if ((info.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0) {
                error = "File cannot be a symlink or reparse point.";
                sfh.Dispose();
                return false;
            }
            if ((info.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0) {
                error = "Expected a regular file, not a directory.";
                sfh.Dispose();
                return false;
            }
            var needed = GetFinalPathNameByHandleW(sfh, null, 0, FILE_NAME_NORMALIZED);
            if (needed == 0 || needed > 32768) {
                error = "Failed to resolve canonical file path.";
                sfh.Dispose();
                return false;
            }
            var chars = ArrayPool<char>.Shared.Rent((int)needed + 1);
            try {
                fixed (char* cp = chars) {
                    var written = GetFinalPathNameByHandleW(sfh, cp, needed + 1, FILE_NAME_NORMALIZED);
                    if (written == 0 || written > needed) {
                        error = "Failed to read canonical file path.";
                        sfh.Dispose();
                        return false;
                    }
                    finalPath = StripExtendedPathPrefix(new string(cp, 0, (int)written));
                }
            } finally {
                ArrayPool<char>.Shared.Return(chars);
            }
            if (!string.Equals(Path.GetFullPath(finalPath), expectedFull, StringComparison.OrdinalIgnoreCase)) {
                error = "File path traverses a symlink, junction, or mount point.";
                sfh.Dispose();
                return false;
            }
            length = ((long)info.nFileSizeHigh << 32) | info.nFileSizeLow;
            var ft = ((long)info.ftLastWriteTime.dwHighDateTime << 32) | info.ftLastWriteTime.dwLowDateTime;
            lastWriteUtc = DateTime.FromFileTimeUtc(ft);
            handle = sfh;
            return true;
        } catch (Exception ex) {
            sfh.Dispose();
            error = ex.Message;
            return false;
        }
    }

    public static bool TryVerifyNamedPipeServerIsPrivileged(SafePipeHandle pipe, out uint serverPid) {
        serverPid = 0;
        if (!GetNamedPipeServerProcessId(pipe, out serverPid) || serverPid == 0) return false;
        var hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, serverPid);
        if (hProc == 0) {
            // Non-admin clients commonly receive ERROR_ACCESS_DENIED (5) when opening a LocalSystem
            // service process, whereas a same-user pipe squatter process is openable!
            return Marshal.GetLastWin32Error() == 5;
        }
        try {
            if (!OpenProcessToken(hProc, TOKEN_QUERY, out var hTok) || hTok == 0)
                return Marshal.GetLastWin32Error() == 5;
            try {
                using var id = new WindowsIdentity(hTok);
                var userSid = id.User;
                return userSid != null && (userSid.IsWellKnown(WellKnownSidType.LocalSystemSid)
                    || new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator));
            } finally {
                CloseHandle(hTok);
            }
        } finally {
            CloseHandle(hProc);
        }
    }

    public static string? TryGetCurrentUserSid() => Try(static () => {
        using var id = WindowsIdentity.GetCurrent();
        return id.User?.Value;
    });

    public static SecurityIdentifier? TryGetCurrentUserSecurityIdentifier() => Try(static () => {
        using var id = WindowsIdentity.GetCurrent();
        return id.User;
    });

    public const uint SC_MGR_CONN = 0x1, SVC_QST = 0x4, SVC_START = 0x10, SVC_STOP = 0x20, DELETE = 0x10000;
    public const uint SVC_OWN = 0x10, ST_STOPPED = 0x1, ST_START_P = 0x2, ST_STOP_P = 0x3, ST_RUNNING = 0x4;
    public const int ERR_INSUFF = 122, ERR_RUNNING = 1056, ERR_NO_SVC = 1060, ERR_NOT_ACT = 1062, ERR_MARK_DEL = 1072;

    [StructLayout(LayoutKind.Sequential)] public struct SERVICE_TABLE_ENTRYW { public nint lpServiceName, lpServiceProc; }
    [StructLayout(LayoutKind.Sequential)]
    public struct SERVICE_STATUS {
        public uint dwServiceType, dwCurrentState, dwControlsAccepted, dwWin32ExitCode;
        public uint dwServiceSpecificExitCode, dwCheckPoint, dwWaitHint;
    }
    [StructLayout(LayoutKind.Sequential)]
    public struct QUERY_SERVICE_CONFIGW {
        public uint dwServiceType, dwStartType, dwErrorControl;
        public nint lpBinaryPathName, lpLoadOrderGroup;
        public uint dwTagId;
        public nint lpDependencies, lpServiceStartName, lpDisplayName;
    }
    internal readonly struct ScHandle(nint v) : IDisposable {
        public readonly nint V = v;
        public bool Ok => V != 0;
        public void Dispose() { if (V != 0) CloseServiceHandle(V); }
    }

    [LibraryImport(Adv, StringMarshalling = Utf16, SetLastError = true)]
    public static partial nint OpenSCManagerW(string? m, string? db, uint a);
    [LibraryImport(Adv, StringMarshalling = Utf16, SetLastError = true)]
    public static partial nint CreateServiceW(
        nint scm, string n, string d, uint a, uint t, uint s, uint e,
        string b, string? g, nint tg, string? dep, string? ac, string? p);
    [LibraryImport(Adv, StringMarshalling = Utf16, SetLastError = true)]
    public static partial nint OpenServiceW(nint scm, string n, uint a);
    [LibraryImport(Adv)]
    [return: MarshalAs(Bool)]
    public static partial bool CloseServiceHandle(nint h);
    [LibraryImport(Adv, SetLastError = true)]
    [return: MarshalAs(Bool)]
    public static partial bool StartServiceW(nint s, uint c, nint v);
    [LibraryImport(Adv, SetLastError = true)]
    [return: MarshalAs(Bool)]
    public static partial bool ControlService(nint s, uint c, out SERVICE_STATUS st);
    [LibraryImport(Adv, SetLastError = true)]
    [return: MarshalAs(Bool)]
    public static partial bool DeleteService(nint s);
    [LibraryImport(Adv, SetLastError = true)]
    [return: MarshalAs(Bool)]
    public static partial bool QueryServiceStatus(nint s, out SERVICE_STATUS st);
    [LibraryImport(Adv, SetLastError = true)]
    [return: MarshalAs(Bool)]
    public static partial bool QueryServiceConfigW(nint s, nint c, uint cb, out uint n);
    [LibraryImport(Adv, SetLastError = true)]
    [return: MarshalAs(Bool)]
    public static partial bool SetServiceObjectSecurity(nint s, uint i, nint sd);
    [LibraryImport(Adv, StringMarshalling = Utf16, SetLastError = true)]
    [return: MarshalAs(Bool)]
    public static partial bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string sddl, uint rev, out nint sd, out uint sz);
    [LibraryImport(Adv, SetLastError = true)]
    [return: MarshalAs(Bool)]
    public static partial bool StartServiceCtrlDispatcherW(nint t);
    [LibraryImport(Adv, StringMarshalling = Utf16)]
    public static unsafe partial nint RegisterServiceCtrlHandlerExW(
        string name, delegate* unmanaged[Stdcall]<uint, uint, nint, nint, uint> handler, nint ctx);
    [LibraryImport(Adv)]
    [return: MarshalAs(Bool)]
    public static partial bool SetServiceStatus(nint h, ref SERVICE_STATUS st);
    [LibraryImport(K32)]
    public static partial nint LocalFree(nint hMem);

    public static PipeSecurity BuildOwnerRestrictedPipeSecurity(string? ownerSidStr) {
        const PipeAccessRights rw = PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize;
        const PipeAccessRights fc = PipeAccessRights.FullControl;
        var sec = new PipeSecurity();
        SecurityIdentifier? owner = null;
        void Add(IdentityReference s, PipeAccessRights r) => sec.AddAccessRule(new(s, r, AccessControlType.Allow));
        if (HasText(ownerSidStr)) Try(() => Add(owner = new(ownerSidStr.Trim()), rw));
        if (TryGetCurrentUserSecurityIdentifier() is { } cur && (owner == null || !cur.Equals(owner))) Add(cur, fc);
        Add(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), fc);
        Add(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), fc);
        return sec;
    }

    public static bool VerifyNamedPipeClientOwnerOrAdmin(NamedPipeServerStream pipe, string? ownerSidStr) {
        if (Blank(ownerSidStr)) return false;
        var ok = false;
        Try(() => pipe.RunAsClient(() => {
            using var id = WindowsIdentity.GetCurrent();
            ok = EqIc(id.User?.Value, ownerSidStr)
                || new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }));
        return ok;
    }

    public static void GetInvisibleFrameMargins(nint hwnd, out int left, out int top, out int right, out int bottom) {
        left = top = right = bottom = 0; if (hwnd == 0) return;
        try {
            if (!GetWindowRect(hwnd, out var w)
                || DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out var e, Unsafe.SizeOf<RECT>()) != 0) return;
            (left, top, right, bottom) = (Math.Max(0, e.Left - w.Left), Math.Max(0, e.Top - w.Top),
                Math.Max(0, w.Right - e.Right), Math.Max(0, w.Bottom - e.Bottom));
        } catch { left = top = right = bottom = 0; }
    }
}

internal readonly unsafe ref struct ComScope {
    private readonly bool _uninit;
    public readonly int Hr;
    public bool Succeeded => Hr >= 0 || Hr == Win32Native.RPC_E_CHANGED_MODE;
    public ComScope(uint coInit) { Hr = Win32Native.CoInitializeEx(0, coInit); _uninit = Hr is 0 or 1; }
    public void Dispose() { if (_uninit) Win32Native.CoUninitialize(); }
    public static nint Vtbl(nint o, int s) => ((nint*)*(nint*)o)[s];
    public static void Release(nint p) { if (p != 0) Marshal.Release(p); }
    public static int Create(Guid clsid, Guid iid, out nint p) =>
        Win32Native.CoCreateInstance(ref clsid, 0, Win32Native.CLSCTX_INPROC_SERVER, ref iid, out p);
    public static int Call(nint o, int s, uint a) => ((delegate* unmanaged[MemberFunction]<nint, uint, int>)Vtbl(o, s))(o, a);
    public static int Call(nint o, int s, nint a) => ((delegate* unmanaged[MemberFunction]<nint, nint, int>)Vtbl(o, s))(o, a);
    public static int CallStr(nint o, int s, string v) { fixed (char* p = v) return ((delegate* unmanaged[MemberFunction]<nint, char*, int>)Vtbl(o, s))(o, p); }
    public static int OutPtr(nint o, int s, out nint r) { nint v = 0; var h = ((delegate* unmanaged[MemberFunction]<nint, nint*, int>)Vtbl(o, s))(o, &v); r = v; return h; }
    public static int OutPtr(nint o, int s, nint a, out nint r) { nint v = 0; var h = ((delegate* unmanaged[MemberFunction]<nint, nint, nint*, int>)Vtbl(o, s))(o, a, &v); r = v; return h; }
    public static int OutPtr(nint o, int s, uint a, out nint r) { nint v = 0; var h = ((delegate* unmanaged[MemberFunction]<nint, uint, nint*, int>)Vtbl(o, s))(o, a, &v); r = v; return h; }
    public static int OutUInt(nint o, int s, out uint r) { uint v = 0; var h = ((delegate* unmanaged[MemberFunction]<nint, uint*, int>)Vtbl(o, s))(o, &v); r = v; return h; }
    public static T WithBstr<T>(string s, Func<nint, T> fn) { var b = Marshal.StringToBSTR(s); try { return fn(b); } finally { Marshal.FreeBSTR(b); } }
}

internal static unsafe class TaskSchedulerCom {
    [StructLayout(LayoutKind.Sequential)] private struct Variant { public ushort Vt, R1, R2, R3; public nint D1, D2; }
    private static readonly Guid Clsid = new("0f87369f-a4e5-4cfc-bd3e-73e6154572dd");
    private static readonly Guid Iid = new("2faba4c7-4da9-4013-9697-20cc3fd40f85");
    private const int CreateOrUpdate = 6, InteractiveToken = 3, EInvalidArg = unchecked((int)0x80070057);
    private static string Clean(string s) => string.IsNullOrWhiteSpace(s) ? "" : s.Trim().TrimStart('\\');
    public static bool TaskExists(string taskName) => WithTask(taskName, static _ => (0, true)) is { Hr: >= 0, Result: true };

    public static bool TryGetTaskXml(string taskName, out string xmlText) {
        var (hr, xml) = WithTask(taskName, static task => {
            var r = ComScope.OutPtr(task, 20, out var bstr);
            if (r < 0 || bstr == 0) return (r, (string?)null);
            try { return (0, Marshal.PtrToStringBSTR(bstr)); } finally { Marshal.FreeBSTR(bstr); }
        });
        return (xmlText = hr >= 0 && !string.IsNullOrWhiteSpace(xml) ? xml : "").Length > 0;
    }

    public static int RegisterTask(string taskName, string xmlText) =>
        Clean(taskName) is not { Length: > 0 } c || string.IsNullOrWhiteSpace(xmlText) ? EInvalidArg : WithRoot(root =>
            ComScope.WithBstr(c, bN => ComScope.WithBstr(xmlText, bX => {
                nint reg = 0;
                try {
                    var fn = (delegate* unmanaged[MemberFunction]<nint, nint, nint, int, Variant, Variant, int, Variant, nint*, int>)
                        ComScope.Vtbl(root, 16);
                    return (fn(root, bN, bX, CreateOrUpdate, default, default, InteractiveToken, default, &reg), 0);
                } finally { ComScope.Release(reg); }
            }))).Hr;

    public static int DeleteTask(string taskName) => Clean(taskName) is not { Length: > 0 } c ? EInvalidArg : WithRoot(root =>
        ComScope.WithBstr(c, bN =>
            (((delegate* unmanaged[MemberFunction]<nint, nint, int, int>)ComScope.Vtbl(root, 15))(root, bN, 0), 0))).Hr;

    private static (int Hr, T? Result) WithTask<T>(string taskName, Func<nint, (int Hr, T? Result)> action) =>
        Clean(taskName) is not { Length: > 0 } c ? (EInvalidArg, default) : WithRoot(root => ComScope.WithBstr(c, bN => {
            var hr = ComScope.OutPtr(root, 13, bN, out var task);
            try { return hr < 0 || task == 0 ? (hr, default(T)) : action(task); } finally { ComScope.Release(task); }
        }));

    private static (int Hr, T? Result) WithRoot<T>(Func<nint, (int Hr, T? Result)> action) {
        using var scope = new ComScope(Win32Native.COINIT_MULTITHREADED); if (!scope.Succeeded) return (scope.Hr, default);
        nint svc = 0, root = 0;
        try {
            var hr = ComScope.Create(Clsid, Iid, out svc); if (hr < 0 || svc == 0) return (hr, default);
            var conn = (delegate* unmanaged[MemberFunction]<nint, Variant, Variant, Variant, Variant, int>)ComScope.Vtbl(svc, 10);
            if ((hr = conn(svc, default, default, default, default)) < 0) return (hr, default);
            hr = ComScope.WithBstr(@"\", bR => ComScope.OutPtr(svc, 7, bR, out root));
            return hr < 0 || root == 0 ? (hr, default) : action(root);
        } finally { ComScope.Release(root); ComScope.Release(svc); }
    }
}

public static unsafe class ShellFileDialogCom {
    [StructLayout(LayoutKind.Sequential)] private struct FilterSpec { public nint PszName, PszSpec; }
    private static readonly Guid ClsidOpen = new("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7");
    private static readonly Guid ClsidSave = new("C0B4E2F3-BA21-4773-8DBA-335EC946EB8B");
    private static readonly Guid IidDlg = new("42f85136-db7e-439c-85f1-e4075d135fc8");
    private const uint FosSave = 0x84A, FosOpen = 0x1848, SigdnFileSysPath = 0x80058000;
    private static int _pickerActive;
    private static volatile uint _activeStaTid;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int CloseWinCb(nint hwnd, nint _) { Win32Native.PostMessageW(hwnd, Win32Native.WM_CLOSE, 0, 0); return 1; }
    public static void DismissActiveDialog() { if (_activeStaTid is > 0 and var tid) Try(() => Win32Native.EnumThreadWindows(tid, &CloseWinCb, 0)); }
    private static Thread StartSta(ThreadStart action) { var t = new Thread(action) { IsBackground = true }; t.SetApartmentState(ApartmentState.STA); t.Start(); return t; }

    public static Task<string?> PickFileAsync(
        bool isSave, nint ownerHwnd, string? suggestedFileName, string? defaultExtension,
        IReadOnlyList<(string Name, string Spec)> filters) {
        if (Interlocked.CompareExchange(ref _pickerActive, 1, 0) != 0) return Task.FromResult<string?>(null);
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        try {
            StartSta(() => {
                try { tcs.TrySetResult(RunSta(isSave, ownerHwnd, suggestedFileName, defaultExtension, filters, true, out _)); } catch { tcs.TrySetResult(null); } finally { Interlocked.Exchange(ref _pickerActive, 0); }
            });
        } catch { Interlocked.Exchange(ref _pickerActive, 0); tcs.TrySetResult(null); }
        return tcs.Task;
    }

    internal static bool ProbeDialogConfiguration(
        bool isSave, string? suggestedFileName, string? defaultExtension, IReadOnlyList<(string Name, string Spec)> filters) {
        var ok = false;
        StartSta(() => Try(() => RunSta(isSave, 0, suggestedFileName, defaultExtension, filters, false, out ok))).Join();
        return ok;
    }

    private static string? RunSta(
        bool isSave, nint ownerHwnd, string? suggestedFileName, string? defaultExtension,
        IReadOnlyList<(string Name, string Spec)> filters, bool show, out bool configuredOk) {
        configuredOk = false;
        using var scope = new ComScope(Win32Native.COINIT_APARTMENTTHREADED | Win32Native.COINIT_DISABLE_OLE1DDE);
        if (!scope.Succeeded) return null;
        nint dlg = 0, item = 0, specsMem = 0; List<nint> allocs = [];
        try {
            if (ComScope.Create(isSave ? ClsidSave : ClsidOpen, IidDlg, out dlg) < 0 || dlg == 0) return null;
            if (ComScope.OutUInt(dlg, 10, out var opts) < 0 || ComScope.Call(dlg, 9, opts | (isSave ? FosSave : FosOpen)) < 0)
                return null;
            if (filters.Count > 0) {
                var specs = (FilterSpec*)(specsMem = Marshal.AllocCoTaskMem(filters.Count * sizeof(FilterSpec)));
                for (var i = 0; i < filters.Count; i++) {
                    nint n = Marshal.StringToCoTaskMemUni(filters[i].Name), s = Marshal.StringToCoTaskMemUni(filters[i].Spec);
                    allocs.Add(n); allocs.Add(s); specs[i] = new() { PszName = n, PszSpec = s };
                }
                var setTypes = (delegate* unmanaged[MemberFunction]<nint, uint, FilterSpec*, int>)ComScope.Vtbl(dlg, 4);
                if (setTypes(dlg, (uint)filters.Count, specs) < 0 || ComScope.Call(dlg, 5, 1u) < 0) return null;
            }
            if (!string.IsNullOrWhiteSpace(defaultExtension)
                && defaultExtension.Trim().TrimStart('.') is { Length: > 0 } ext && ComScope.CallStr(dlg, 22, ext) < 0) return null;
            if (!string.IsNullOrWhiteSpace(suggestedFileName) && ComScope.CallStr(dlg, 15, suggestedFileName) < 0) return null;
            configuredOk = true; if (!show) return null;
            int hr; _activeStaTid = Win32Native.GetCurrentThreadId();
            try { hr = ComScope.Call(dlg, 3, ownerHwnd); } finally { _activeStaTid = 0; }
            if (hr < 0 || ComScope.OutPtr(dlg, 20, out item) < 0 || item == 0) return null;
            if (ComScope.OutPtr(item, 5, SigdnFileSysPath, out var psz) < 0 || psz == 0) return null;
            try { return Marshal.PtrToStringUni(psz) is { Length: > 0 } p ? p : null; } finally { Marshal.FreeCoTaskMem(psz); }
        } finally {
            ComScope.Release(item); ComScope.Release(dlg);
            if (specsMem != 0) Marshal.FreeCoTaskMem(specsMem);
            foreach (var ptr in allocs) Marshal.FreeCoTaskMem(ptr);
        }
    }
}
