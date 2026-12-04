using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Dart.Core.SystemIntegration;

public static partial class Win32Native
{
    public const int INTERNET_OPTION_REFRESH = 37;
    public const int INTERNET_OPTION_SETTINGS_CHANGED = 39;

    public const int AF_INET = 2;
    public const int AF_INET6 = 23;
    public const int TCP_TABLE_OWNER_PID_LISTENER = 3;
    public const uint MIB_TCP_STATE_LISTEN = 2;
    public const uint ERROR_INSUFFICIENT_BUFFER = 122;

    public const int JobObjectExtendedLimitInformation = 9;
    public const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;
    public const int MDT_EFFECTIVE_DPI = 0;
    public const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;

    public const uint CLSCTX_INPROC_SERVER = 0x1;
    public const uint COINIT_MULTITHREADED = 0x0;
    public const uint COINIT_APARTMENTTHREADED = 0x2;
    public const uint COINIT_DISABLE_OLE1DDE = 0x4;

    public const int RPC_E_CHANGED_MODE = unchecked((int)0x80010106);
    public const int HRESULT_FILE_NOT_FOUND = unchecked((int)0x80070002);
    public const int HRESULT_PATH_NOT_FOUND = unchecked((int)0x80070003);
    public const int E_ACCESSDENIED = unchecked((int)0x80070005);
    public const int HRESULT_CANCELLED = unchecked((int)0x800704C7);

    public const uint NIM_ADD = 0x00000000;
    public const uint NIM_MODIFY = 0x00000001;
    public const uint NIM_DELETE = 0x00000002;
    public const uint NIF_MESSAGE = 0x00000001;
    public const uint NIF_ICON = 0x00000002;
    public const uint NIF_TIP = 0x00000004;

    public const uint WM_SIZE = 0x0005;
    public const uint WM_QUERYENDSESSION = 0x0011;
    public const uint WM_ENDSESSION = 0x0016;
    public const uint WM_SETTINGCHANGE = 0x001A;
    public const uint WM_CANCELMODE = 0x001F;
    public const uint WM_GETMINMAXINFO = 0x0024;
    public const uint WM_DISPLAYCHANGE = 0x007E;
    public const uint WM_NCDESTROY = 0x0082;
    public const uint WM_NCMOUSEMOVE = 0x00A0;
    public const uint WM_POWERBROADCAST = 0x0218;
    public const nuint PBT_APMRESUMESUSPEND = 0x0007;
    public const nuint PBT_APMRESUMEAUTOMATIC = 0x0012;
    public const uint DEVICE_NOTIFY_WINDOW_HANDLE = 0x00000000;
    public const uint WM_ENTERSIZEMOVE = 0x0231;
    public const uint WM_EXITSIZEMOVE = 0x0232;
    public const uint WM_NCMOUSELEAVE = 0x02A2;
    public const uint WM_MOUSELEAVE = 0x02A3;
    public const uint WM_DPICHANGED = 0x02E0;
    public const nuint HTNOWHERE = 0;
    public const uint RDW_INVALIDATE = 0x0001;
    public const uint RDW_FRAME = 0x0400;
    public const uint SPI_SETWORKAREA = 0x002F;
    public const nuint SIZE_RESTORED = 0;
    public const nuint SIZE_MAXIMIZED = 2;
    public const uint WM_USER = 0x0400;
    public const uint WM_TRAYICON = WM_USER + 0x155;
    public const uint WM_MOUSEMOVE = 0x0200;
    public const uint WM_LBUTTONUP = 0x0202;
    public const uint WM_LBUTTONDBLCLK = 0x0203;
    public const uint WM_RBUTTONUP = 0x0205;
    public const uint WM_CONTEXTMENU = 0x007B;

    public const uint SWP_NOSIZE = 0x0001;
    public const uint SWP_NOMOVE = 0x0002;
    public const uint SWP_NOZORDER = 0x0004;
    public const uint SWP_NOACTIVATE = 0x0010;
    public const uint SWP_FRAMECHANGED = 0x0020;
    public const uint MONITOR_DEFAULTTONEAREST = 0x00000002;

    public const uint MF_STRING = 0x00000000;
    public const uint MF_GRAYED = 0x00000001;
    public const uint MF_CHECKED = 0x00000008;
    public const uint MF_POPUP = 0x00000010;
    public const uint MF_SEPARATOR = 0x00000800;

    public const uint TPM_RIGHTBUTTON = 0x0002;
    public const uint TPM_RETURNCMD = 0x0100;
    public const uint TPM_BOTTOMALIGN = 0x0020;

    public const int IMAGE_ICON = 1;
    public const int SM_CXSMICON = 49;
    public const int SM_CYSMICON = 50;
    public const uint LR_LOADFROMFILE = 0x00000010;
    public const uint TH32CS_SNAPPROCESS = 0x00000002;
    public static readonly nint INVALID_HANDLE_VALUE = new(-1);

    public const int SW_HIDE = 0;
    public const int SW_SHOWNORMAL = 1;
    public const int SW_SHOWMAXIMIZED = 3;
    public const int SW_SHOW = 5;
    public const int SW_RESTORE = 9;

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MONITORINFO
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SID_AND_ATTRIBUTES
    {
        public nint Sid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public nint hIcon;
        public fixed ushort szTip[128];
        public uint dwState;
        public uint dwStateMask;
        public fixed ushort szInfo[256];
        public uint uVersion;
        public fixed ushort szInfoTitle[64];
        public uint dwInfoFlags;
        public Guid guidItem;
        public nint hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public nint lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public nint lpszMenuName;
        public nint lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct INET_FIREWALL_AC_CAPABILITIES
    {
        public uint count;
        public nint capabilities;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct INET_FIREWALL_AC_BINARIES
    {
        public uint count;
        public nint binaries;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct INET_FIREWALL_APP_CONTAINER
    {
        public nint appContainerSid;
        public nint userSid;
        public nint appContainerName;
        public nint displayName;
        public nint description;
        public INET_FIREWALL_AC_CAPABILITIES capabilities;
        public INET_FIREWALL_AC_BINARIES binaries;
        public nint workingDirectory;
        public nint packageFullName;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MIB_TCPROW_OWNER_PID
    {
        public uint dwState;
        public uint dwLocalAddr;
        public uint dwLocalPort;
        public uint dwRemoteAddr;
        public uint dwRemotePort;
        public uint dwOwningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct MIB_TCP6ROW_OWNER_PID
    {
        public fixed byte ucLocalAddr[16];
        public uint dwLocalScopeId;
        public uint dwLocalPort;
        public fixed byte ucRemoteAddr[16];
        public uint dwRemoteScopeId;
        public uint dwRemotePort;
        public uint dwState;
        public uint dwOwningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [LibraryImport("wininet.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool InternetSetOptionW(nint hInternet, int dwOption, nint lpBuffer, int dwBufferLength);

    [LibraryImport("FirewallAPI.dll")]
    public static partial uint NetworkIsolationEnumAppContainers(uint flags, out uint pdwCntPublicACs, out nint ppPublicACs);

    [LibraryImport("FirewallAPI.dll")]
    public static partial uint NetworkIsolationFreeAppContainers(nint pPublicACs);

    [LibraryImport("FirewallAPI.dll")]
    public static partial uint NetworkIsolationGetAppContainerConfig(out uint pdwCntPublicACs, out nint appContainerSids);

    [LibraryImport("FirewallAPI.dll")]
    public static partial uint NetworkIsolationSetAppContainerConfig(uint dwNumPublicAppCs, nint appContainerSids);

    [LibraryImport("ole32.dll")]
    public static partial int CoInitializeEx(nint pvReserved, uint dwCoInit);

    [LibraryImport("ole32.dll")]
    public static partial void CoUninitialize();

    [LibraryImport("ole32.dll")]
    public static partial int CoCreateInstance(
        ref Guid rclsid,
        nint pUnkOuter,
        uint dwClsContext,
        ref Guid riid,
        out nint ppv);

    [LibraryImport("kernel32.dll")]
    public static partial nint GetProcessHeap();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool HeapFree(nint hHeap, uint dwFlags, nint lpMem);

    [LibraryImport("kernel32.dll")]
    public static partial nint GetCurrentProcess();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetProcessWorkingSetSize(nint hProcess, nint dwMinimumWorkingSetSize, nint dwMaximumWorkingSetSize);

    [LibraryImport("iphlpapi.dll")]
    public static partial uint GetExtendedTcpTable(
        nint pTcpTable,
        ref int pdwSize,
        [MarshalAs(UnmanagedType.Bool)] bool bOrder,
        int ulAf,
        int tableClass,
        uint reserved);

    [LibraryImport("shell32.dll", EntryPoint = "Shell_NotifyIconW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    [LibraryImport("user32.dll", EntryPoint = "RegisterClassExW", SetLastError = true)]
    public static partial ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [LibraryImport("user32.dll", EntryPoint = "CreateWindowExW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    public static partial nint CreateWindowExW(
        uint dwExStyle,
        string lpClassName,
        string lpWindowName,
        uint dwStyle,
        int x, int y, int nWidth, int nHeight,
        nint hWndParent,
        nint hMenu,
        nint hInstance,
        nint lpParam);

    [LibraryImport("user32.dll", EntryPoint = "DefWindowProcW")]
    public static partial nint DefWindowProcW(nint hWnd, uint msg, nuint wParam, nint lParam);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DestroyWindow(nint hWnd);

    [LibraryImport("user32.dll", SetLastError = true)]
    public static partial nint CreatePopupMenu();

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DestroyMenu(nint hMenu);

    [LibraryImport("user32.dll", EntryPoint = "AppendMenuW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool AppendMenuW(nint hMenu, uint uFlags, nuint uIDNewItem, string? lpNewItem);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetCursorPos(out POINT lpPoint);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetForegroundWindow(nint hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool AllowSetForegroundWindow(int dwProcessId);

    [LibraryImport("user32.dll")]
    public static partial uint GetDpiForSystem();

    [LibraryImport("user32.dll")]
    public static partial int GetSystemMetricsForDpi(int nIndex, uint dpi);

    // Undocumented but stable Win10 1903+ / Win11 uxtheme ordinals for native dark Win32 popup menus
    [LibraryImport("uxtheme.dll", EntryPoint = "#135")]
    public static partial int SetPreferredAppMode(int preferredAppMode);

    [LibraryImport("uxtheme.dll", EntryPoint = "#136")]
    public static partial void FlushMenuThemes();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ShowWindow(nint hWnd, int nCmdShow);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool IsIconic(nint hWnd);

    [LibraryImport("user32.dll")]
    public static partial int TrackPopupMenuEx(nint hMenu, uint uFlags, int x, int y, nint hWnd, nint lptpm);

    [LibraryImport("user32.dll", EntryPoint = "LoadImageW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    public static partial nint LoadImageW(nint hInst, string name, uint type, int cx, int cy, uint fuLoad);

    [LibraryImport("user32.dll", SetLastError = true)]
    public static partial nint CreateIconFromResourceEx(
        byte[] presbits,
        uint dwResSize,
        [MarshalAs(UnmanagedType.Bool)] bool fIcon,
        uint dwVer,
        int cxDesired,
        int cyDesired,
        uint Flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DestroyIcon(nint hIcon);

    [LibraryImport("user32.dll")]
    public static partial uint GetDpiForWindow(nint hwnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetWindowRect(nint hWnd, out RECT lpRect);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetClientRect(nint hWnd, out RECT lpRect);

    [LibraryImport("user32.dll", EntryPoint = "SendMessageW")]
    public static partial nint SendMessageW(nint hWnd, uint msg, nuint wParam, nint lParam);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [LibraryImport("user32.dll")]
    public static partial nint MonitorFromWindow(nint hwnd, uint dwFlags);

    [LibraryImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetMonitorInfoW(nint hMonitor, ref MONITORINFO lpmi);

    [LibraryImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static unsafe partial bool SetWindowSubclass(
        nint hWnd,
        delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nuint, nuint, nint> pfnSubclass,
        nuint uIdSubclass,
        nuint dwRefData);

    [LibraryImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static unsafe partial bool RemoveWindowSubclass(
        nint hWnd,
        delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nuint, nuint, nint> pfnSubclass,
        nuint uIdSubclass);

    [LibraryImport("comctl32.dll")]
    public static partial nint DefSubclassProc(nint hWnd, uint uMsg, nuint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    public static partial int GetSystemMetrics(int nIndex);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool PostMessageW(nint hWnd, uint msg, nuint wParam, nint lParam);

    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleHandleW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint GetModuleHandleW(string? lpModuleName);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateJobObjectW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    public static partial nint CreateJobObjectW(nint lpJobAttributes, string? lpName);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetInformationJobObject(nint hJob, int jobObjectInfoClass, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION lpJobObjectInfo, uint cbJobObjectInfoLength);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool AssignProcessToJobObject(nint hJob, nint hProcess);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CloseHandle(nint hObject);

    [LibraryImport("user32.dll", EntryPoint = "RegisterWindowMessageW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    public static partial uint RegisterWindowMessageW(string lpString);

    [LibraryImport("user32.dll", EntryPoint = "UnregisterClassW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool UnregisterClassW(string lpClassName, nint hInstance);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool IsZoomed(nint hWnd);

    [LibraryImport("user32.dll")]
    public static partial nint MonitorFromRect(ref RECT lprc, uint dwFlags);

    [LibraryImport("shcore.dll")]
    public static partial int GetDpiForMonitor(nint hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [LibraryImport("user32.dll", SetLastError = true)]
    public static partial nint RegisterSuspendResumeNotification(nint hRecipient, uint Flags);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool UnregisterSuspendResumeNotification(nint Handle);

    [LibraryImport("user32.dll", EntryPoint = "FindWindowExW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint FindWindowExW(nint hWndParent, nint hWndChildAfter, string? lpszClass, string? lpszWindow);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool RedrawWindow(nint hWnd, nint lprcUpdate, nint hrgnUpdate, uint flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool IsWindowArranged(nint hwnd);

    [LibraryImport("dwmapi.dll")]
    public static partial int DwmGetWindowAttribute(nint hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

    public static bool TryIsWindowArranged(nint hwnd)
    {
        if (hwnd == 0) return false;
        try
        {
            return IsWindowArranged(hwnd);
        }
        catch
        {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public nuint th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        public fixed char szExeFile[260];
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial nint CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [LibraryImport("kernel32.dll", EntryPoint = "Process32FirstW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool Process32FirstW(nint hSnapshot, ref PROCESSENTRY32W lppe);

    [LibraryImport("kernel32.dll", EntryPoint = "Process32NextW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool Process32NextW(nint hSnapshot, ref PROCESSENTRY32W lppe);

    public static nint CreateKillOnCloseJobObject()
    {
        try
        {
            var job = CreateJobObjectW(0, null);
            if (job == 0) return 0;
            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
                {
                    LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                }
            };
            var size = (uint)Unsafe.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
            if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref info, size))
            {
                CloseHandle(job);
                return 0;
            }
            return job;
        }
        catch
        {
            return 0;
        }
    }

    public static Dictionary<int, int> QueryTcpListenersByPort()
    {
        var map = new Dictionary<int, int>();
        QueryTcpListenersFamily(AF_INET, map);
        QueryTcpListenersFamily(AF_INET6, map);
        return map;
    }

    public static unsafe bool AreLoopbackTcpPortsListening(int port1, int port2)
    {
        var found1 = port1 <= 0;
        var found2 = port2 <= 0;
        if (found1 && found2) return true;

        foreach (var af in (ReadOnlySpan<int>)[AF_INET, AF_INET6])
        {
            var size = 0;
            var res = GetExtendedTcpTable(0, ref size, false, af, TCP_TABLE_OWNER_PID_LISTENER, 0);
            if ((res != ERROR_INSUFFICIENT_BUFFER && res != 0) || size <= 0) continue;

            for (var attempt = 0; attempt < 3; attempt++)
            {
                var buf = Marshal.AllocHGlobal(size);
                try
                {
                    res = GetExtendedTcpTable(buf, ref size, false, af, TCP_TABLE_OWNER_PID_LISTENER, 0);
                    if (res == ERROR_INSUFFICIENT_BUFFER) continue;
                    if (res != 0) break;

                    var numEntries = Marshal.ReadInt32(buf);
                    var ptr = buf + 4;
                    if (af == AF_INET)
                    {
                        var rowSize = Unsafe.SizeOf<MIB_TCPROW_OWNER_PID>();
                        for (var i = 0; i < numEntries; i++)
                        {
                            var row = Unsafe.ReadUnaligned<MIB_TCPROW_OWNER_PID>((void*)(ptr + i * rowSize));
                            if (row.dwState != MIB_TCP_STATE_LISTEN) continue;
                            var port = ((int)(row.dwLocalPort & 0xFF) << 8) | (int)((row.dwLocalPort >> 8) & 0xFF);
                            if (port == port1) found1 = true;
                            if (port == port2) found2 = true;
                            if (found1 && found2) return true;
                        }
                    }
                    else
                    {
                        var rowSize = Unsafe.SizeOf<MIB_TCP6ROW_OWNER_PID>();
                        for (var i = 0; i < numEntries; i++)
                        {
                            var row = Unsafe.ReadUnaligned<MIB_TCP6ROW_OWNER_PID>((void*)(ptr + i * rowSize));
                            if (row.dwState != MIB_TCP_STATE_LISTEN) continue;
                            var port = ((int)(row.dwLocalPort & 0xFF) << 8) | (int)((row.dwLocalPort >> 8) & 0xFF);
                            if (port == port1) found1 = true;
                            if (port == port2) found2 = true;
                            if (found1 && found2) return true;
                        }
                    }
                    break;
                }
                finally
                {
                    Marshal.FreeHGlobal(buf);
                }
            }
        }
        return found1 && found2;
    }

    private static unsafe void QueryTcpListenersFamily(int af, Dictionary<int, int> map)
    {
        var size = 0;
        var res = GetExtendedTcpTable(0, ref size, false, af, TCP_TABLE_OWNER_PID_LISTENER, 0);
        if ((res != ERROR_INSUFFICIENT_BUFFER && res != 0) || size <= 0) return;

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var buf = Marshal.AllocHGlobal(size);
            try
            {
                res = GetExtendedTcpTable(buf, ref size, false, af, TCP_TABLE_OWNER_PID_LISTENER, 0);
                if (res == ERROR_INSUFFICIENT_BUFFER) continue;
                if (res != 0) return;

                var numEntries = Marshal.ReadInt32(buf);
                var ptr = buf + 4;
                if (af == AF_INET)
                {
                    var rowSize = Unsafe.SizeOf<MIB_TCPROW_OWNER_PID>();
                    for (var i = 0; i < numEntries; i++)
                    {
                        var row = Unsafe.ReadUnaligned<MIB_TCPROW_OWNER_PID>((void*)(ptr + i * rowSize));
                        if (row.dwState != MIB_TCP_STATE_LISTEN) continue;
                        var port = ((int)(row.dwLocalPort & 0xFF) << 8) | (int)((row.dwLocalPort >> 8) & 0xFF);
                        var isLoopbackOrAny = row.dwLocalAddr == 0 || row.dwLocalAddr == 0x0100007F;
                        if (isLoopbackOrAny) map[port] = (int)row.dwOwningPid;
                        else map.TryAdd(port, (int)row.dwOwningPid);
                    }
                }
                else
                {
                    var rowSize = Unsafe.SizeOf<MIB_TCP6ROW_OWNER_PID>();
                    for (var i = 0; i < numEntries; i++)
                    {
                        var row = Unsafe.ReadUnaligned<MIB_TCP6ROW_OWNER_PID>((void*)(ptr + i * rowSize));
                        if (row.dwState != MIB_TCP_STATE_LISTEN) continue;
                        var port = ((int)(row.dwLocalPort & 0xFF) << 8) | (int)((row.dwLocalPort >> 8) & 0xFF);
                        map.TryAdd(port, (int)row.dwOwningPid);
                    }
                }
                return;
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }
    }

    public static void GetInvisibleFrameMargins(nint hwnd, out int left, out int top, out int right, out int bottom)
    {
        left = top = right = bottom = 0;
        if (hwnd == 0) return;
        try
        {
            if (GetWindowRect(hwnd, out var win) &&
                DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out var ext, Unsafe.SizeOf<RECT>()) == 0)
            {
                left = Math.Max(0, ext.Left - win.Left);
                top = Math.Max(0, ext.Top - win.Top);
                right = Math.Max(0, win.Right - ext.Right);
                bottom = Math.Max(0, win.Bottom - ext.Bottom);
            }
        }
        catch
        {
            left = top = right = bottom = 0;
        }
    }
}
