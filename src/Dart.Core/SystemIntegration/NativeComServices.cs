using System.Runtime.InteropServices;

namespace Dart.Core.SystemIntegration;

/// <summary>
/// AOT/trim-safe native COM wrapper for Windows Task Scheduler 2.0 (<c>taskschd.dll</c>).
/// Eliminates <c>schtasks.exe</c> child processes and temporary XML files on standard query/register/delete paths.
/// Vtable slot indices verified against Windows SDK <c>taskschd.h</c> (10.0.26100.0).
/// </summary>
internal static unsafe class TaskSchedulerCom
{
    private static readonly Guid ClsidTaskScheduler = new("0f87369f-a4e5-4cfc-bd3e-73e6154572dd");
    private static readonly Guid IidITaskService = new("2faba4c7-4da9-4013-9697-20cc3fd40f85");

    private const int TaskCreateOrUpdate = 6; // TASK_CREATE (0x2) | TASK_UPDATE (0x4)
    private const int TaskLogonInteractiveToken = 3; // TASK_LOGON_INTERACTIVE_TOKEN

    // Binary-compatible with Win32 VARIANT (16 bytes on x86, 24 bytes on x64).
    // Default zero value represents VT_EMPTY.
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeVariant
    {
        public ushort Vt;
        public ushort Reserved1;
        public ushort Reserved2;
        public ushort Reserved3;
        public nint Data1;
        public nint Data2;
    }

    public static bool TryGetTaskXml(string taskName, out string xmlText)
    {
        xmlText = "";
        var cleanName = NormalizeTaskName(taskName);
        if (cleanName.Length == 0) return false;

        var (hr, xml) = WithRootFolder(folder =>
        {
            nint nameBstr = 0, task = 0, xmlBstr = 0;
            try
            {
                nameBstr = Marshal.StringToBSTR(cleanName);
                // ITaskFolderVtbl[13]: GetTask(BSTR path, IRegisteredTask **ppTask)
                var getTask = (delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)GetVtblSlot(folder, 13);
                var r = getTask(folder, nameBstr, &task);
                if (r < 0 || task == 0) return (r, (string?)null);

                // IRegisteredTaskVtbl[20]: get_Xml(BSTR *pXml)
                var getXml = (delegate* unmanaged[Stdcall]<nint, nint*, int>)GetVtblSlot(task, 20);
                r = getXml(task, &xmlBstr);
                if (r < 0 || xmlBstr == 0) return (r, (string?)null);

                return (0, Marshal.PtrToStringBSTR(xmlBstr));
            }
            finally
            {
                if (xmlBstr != 0) Marshal.FreeBSTR(xmlBstr);
                ReleaseCom(task);
                if (nameBstr != 0) Marshal.FreeBSTR(nameBstr);
            }
        });

        if (hr >= 0 && !string.IsNullOrWhiteSpace(xml))
        {
            xmlText = xml;
            return true;
        }
        return false;
    }

    public static bool TaskExists(string taskName)
    {
        var cleanName = NormalizeTaskName(taskName);
        if (cleanName.Length == 0) return false;

        var (hr, exists) = WithRootFolder(folder =>
        {
            nint nameBstr = 0, task = 0;
            try
            {
                nameBstr = Marshal.StringToBSTR(cleanName);
                // ITaskFolderVtbl[13]: GetTask(BSTR path, IRegisteredTask **ppTask)
                var getTask = (delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)GetVtblSlot(folder, 13);
                var r = getTask(folder, nameBstr, &task);
                return (r, r >= 0 && task != 0);
            }
            finally
            {
                ReleaseCom(task);
                if (nameBstr != 0) Marshal.FreeBSTR(nameBstr);
            }
        });

        return hr >= 0 && exists;
    }

    public static int RegisterTask(string taskName, string xmlText)
    {
        var cleanName = NormalizeTaskName(taskName);
        if (cleanName.Length == 0 || string.IsNullOrWhiteSpace(xmlText))
            return unchecked((int)0x80070057); // E_INVALIDARG

        var (hr, _) = WithRootFolder(folder =>
        {
            nint nameBstr = 0, xmlBstr = 0, registeredTask = 0;
            try
            {
                nameBstr = Marshal.StringToBSTR(cleanName);
                xmlBstr = Marshal.StringToBSTR(xmlText);
                NativeVariant empty = default;

                // ITaskFolderVtbl[16]: RegisterTask(BSTR path, BSTR xmlText, LONG flags, VARIANT userId, VARIANT password, TASK_LOGON_TYPE logonType, VARIANT sddl, IRegisteredTask **ppTask)
                var registerTask = (delegate* unmanaged[Stdcall]<nint, nint, nint, int, NativeVariant, NativeVariant, int, NativeVariant, nint*, int>)GetVtblSlot(folder, 16);
                var r = registerTask(folder, nameBstr, xmlBstr, TaskCreateOrUpdate, empty, empty, TaskLogonInteractiveToken, empty, &registeredTask);
                return (r, 0);
            }
            finally
            {
                ReleaseCom(registeredTask);
                if (xmlBstr != 0) Marshal.FreeBSTR(xmlBstr);
                if (nameBstr != 0) Marshal.FreeBSTR(nameBstr);
            }
        });

        return hr;
    }

    public static int DeleteTask(string taskName)
    {
        var cleanName = NormalizeTaskName(taskName);
        if (cleanName.Length == 0)
            return unchecked((int)0x80070057); // E_INVALIDARG

        var (hr, _) = WithRootFolder(folder =>
        {
            nint nameBstr = 0;
            try
            {
                nameBstr = Marshal.StringToBSTR(cleanName);
                // ITaskFolderVtbl[15]: DeleteTask(BSTR name, LONG flags)
                var deleteTask = (delegate* unmanaged[Stdcall]<nint, nint, int, int>)GetVtblSlot(folder, 15);
                var r = deleteTask(folder, nameBstr, 0);
                return (r, 0);
            }
            finally
            {
                if (nameBstr != 0) Marshal.FreeBSTR(nameBstr);
            }
        });

        return hr;
    }

    private static (int Hr, T? Result) WithRootFolder<T>(Func<nint, (int Hr, T? Result)> action)
    {
        var initHr = Win32Native.CoInitializeEx(0, Win32Native.COINIT_MULTITHREADED);
        var needUninit = initHr is 0 or 1; // S_OK or S_FALSE
        if (initHr < 0 && initHr != Win32Native.RPC_E_CHANGED_MODE)
            return (initHr, default);

        nint service = 0, rootFolder = 0, rootPathBstr = 0;
        try
        {
            var clsid = ClsidTaskScheduler;
            var iid = IidITaskService;
            var hr = Win32Native.CoCreateInstance(ref clsid, 0, Win32Native.CLSCTX_INPROC_SERVER, ref iid, out service);
            if (hr < 0 || service == 0) return (hr, default);

            // ITaskServiceVtbl[10]: Connect(VARIANT serverName, VARIANT user, VARIANT domain, VARIANT password)
            NativeVariant empty = default;
            var connect = (delegate* unmanaged[Stdcall]<nint, NativeVariant, NativeVariant, NativeVariant, NativeVariant, int>)GetVtblSlot(service, 10);
            hr = connect(service, empty, empty, empty, empty);
            if (hr < 0) return (hr, default);

            // ITaskServiceVtbl[7]: GetFolder(BSTR path, ITaskFolder **ppFolder)
            rootPathBstr = Marshal.StringToBSTR(@"\");
            var getFolder = (delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)GetVtblSlot(service, 7);
            hr = getFolder(service, rootPathBstr, &rootFolder);
            if (hr < 0 || rootFolder == 0) return (hr, default);

            return action(rootFolder);
        }
        finally
        {
            if (rootPathBstr != 0) Marshal.FreeBSTR(rootPathBstr);
            ReleaseCom(rootFolder);
            ReleaseCom(service);
            if (needUninit)
                Win32Native.CoUninitialize();
        }
    }

    private static string NormalizeTaskName(string taskName) =>
        string.IsNullOrWhiteSpace(taskName) ? "" : taskName.Trim().TrimStart('\\');

    private static nint GetVtblSlot(nint comObj, int index) =>
        ((nint*)(*(nint*)comObj))[index];

    private static void ReleaseCom(nint comObj)
    {
        if (comObj == 0) return;
        var release = (delegate* unmanaged[Stdcall]<nint, uint>)GetVtblSlot(comObj, 2);
        release(comObj);
    }
}

/// <summary>
/// AOT/trim-safe native Shell Common Item Dialog COM wrapper (<c>IFileOpenDialog</c> / <c>IFileSaveDialog</c> + <c>IShellItem</c>).
/// Replaces legacy <c>comdlg32.dll</c> <c>GetOpenFileNameW</c>/<c>GetSaveFileNameW</c> with modern Explorer dialogs,
/// full Per-Monitor V2 DPI scaling, arbitrary path lengths, and full compatibility across standard and elevated sessions.
/// Vtable slot indices verified against Windows SDK <c>ShObjIdl_core.h</c> (10.0.26100.0).
/// </summary>
public static unsafe class ShellFileDialogCom
{
    private static readonly Guid ClsidFileOpenDialog = new("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7");
    private static readonly Guid ClsidFileSaveDialog = new("C0B4E2F3-BA21-4773-8DBA-335EC946EB8B");
    private static readonly Guid IidIFileOpenDialog = new("D57C7288-D4AD-4768-BE02-9D969532D960");
    private static readonly Guid IidIFileSaveDialog = new("84BCCD23-5FDE-4CDB-AEA4-AF64B83D78AB");

    private const uint FosOverwritePrompt = 0x00000002;
    private const uint FosNoChangeDir = 0x00000008;
    private const uint FosForceFileSystem = 0x00000040;
    private const uint FosPathMustExist = 0x00000800;
    private const uint FosFileMustExist = 0x00001000;
    private const uint SigdnFileSysPath = 0x80058000;

    private static readonly Lock ActiveDialogGate = new();
    private static nint _activeDialog;

    [StructLayout(LayoutKind.Sequential)]
    private struct ComdlgFilterSpec
    {
        public nint PszName;
        public nint PszSpec;
    }

    public static void DismissActiveDialog()
    {
        nint dlg;
        lock (ActiveDialogGate) dlg = _activeDialog;
        if (dlg == 0) return;
        try
        {
            // IFileDialogVtbl[23]: Close(HRESULT hr)
            var close = (delegate* unmanaged[Stdcall]<nint, int, int>)GetVtblSlot(dlg, 23);
            close(dlg, Win32Native.HRESULT_CANCELLED);
        }
        catch { }
    }

    public static Task<string?> PickFileAsync(
        bool isSave,
        nint ownerHwnd,
        string? suggestedFileName,
        string? defaultExtension,
        IReadOnlyList<(string Name, string Spec)> filters)
    {
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var path = RunDialogOnSta(isSave, ownerHwnd, suggestedFileName, defaultExtension, filters, showDialog: true, out _);
                tcs.TrySetResult(path);
            }
            catch
            {
                tcs.TrySetResult(null);
            }
        })
        {
            IsBackground = true
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }

    internal static bool ProbeDialogConfiguration(
        bool isSave,
        string? suggestedFileName,
        string? defaultExtension,
        IReadOnlyList<(string Name, string Spec)> filters)
    {
        var configured = false;
        var thread = new Thread(() =>
        {
            try
            {
                RunDialogOnSta(isSave, 0, suggestedFileName, defaultExtension, filters, showDialog: false, out configured);
            }
            catch
            {
                configured = false;
            }
        })
        {
            IsBackground = true
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return configured;
    }

    private static string? RunDialogOnSta(
        bool isSave,
        nint ownerHwnd,
        string? suggestedFileName,
        string? defaultExtension,
        IReadOnlyList<(string Name, string Spec)> filters,
        bool showDialog,
        out bool configuredOk)
    {
        configuredOk = false;
        var initHr = Win32Native.CoInitializeEx(0, Win32Native.COINIT_APARTMENTTHREADED | Win32Native.COINIT_DISABLE_OLE1DDE);
        var needUninit = initHr is 0 or 1;
        if (initHr < 0 && initHr != Win32Native.RPC_E_CHANGED_MODE)
            return null;

        nint dialog = 0, shellItem = 0, pathPtr = 0;
        var allocStrings = new List<nint>();
        nint filterSpecsPtr = 0;
        try
        {
            var clsid = isSave ? ClsidFileSaveDialog : ClsidFileOpenDialog;
            var iid = isSave ? IidIFileSaveDialog : IidIFileOpenDialog;
            var hr = Win32Native.CoCreateInstance(ref clsid, 0, Win32Native.CLSCTX_INPROC_SERVER, ref iid, out dialog);
            if (hr < 0 || dialog == 0) return null;

            // IFileDialogVtbl[10]: GetOptions(FILEOPENDIALOGOPTIONS *pfos)
            uint options = 0;
            var getOptions = (delegate* unmanaged[Stdcall]<nint, uint*, int>)GetVtblSlot(dialog, 10);
            hr = getOptions(dialog, &options);
            if (hr < 0) return null;

            options |= FosForceFileSystem | FosNoChangeDir | FosPathMustExist |
                       (isSave ? FosOverwritePrompt : FosFileMustExist);

            // IFileDialogVtbl[9]: SetOptions(FILEOPENDIALOGOPTIONS fos)
            var setOptions = (delegate* unmanaged[Stdcall]<nint, uint, int>)GetVtblSlot(dialog, 9);
            hr = setOptions(dialog, options);
            if (hr < 0) return null;

            if (filters.Count > 0)
            {
                filterSpecsPtr = Marshal.AllocCoTaskMem(filters.Count * sizeof(ComdlgFilterSpec));
                var specs = (ComdlgFilterSpec*)filterSpecsPtr;
                for (var i = 0; i < filters.Count; i++)
                {
                    var namePtr = Marshal.StringToCoTaskMemUni(filters[i].Name);
                    allocStrings.Add(namePtr);
                    var specPtr = Marshal.StringToCoTaskMemUni(filters[i].Spec);
                    allocStrings.Add(specPtr);
                    specs[i] = new ComdlgFilterSpec { PszName = namePtr, PszSpec = specPtr };
                }

                // IFileDialogVtbl[4]: SetFileTypes(UINT cFileTypes, const COMDLG_FILTERSPEC *rgFilterSpec)
                var setFileTypes = (delegate* unmanaged[Stdcall]<nint, uint, ComdlgFilterSpec*, int>)GetVtblSlot(dialog, 4);
                hr = setFileTypes(dialog, (uint)filters.Count, specs);
                if (hr < 0) return null;

                // IFileDialogVtbl[5]: SetFileTypeIndex(UINT iFileType) (1-based)
                var setFileTypeIndex = (delegate* unmanaged[Stdcall]<nint, uint, int>)GetVtblSlot(dialog, 5);
                hr = setFileTypeIndex(dialog, 1);
                if (hr < 0) return null;
            }

            if (!string.IsNullOrWhiteSpace(defaultExtension))
            {
                var cleanExt = defaultExtension.Trim().TrimStart('.');
                if (cleanExt.Length > 0)
                {
                    fixed (char* extPtr = cleanExt)
                    {
                        // IFileDialogVtbl[22]: SetDefaultExtension(LPCWSTR pszDefaultExtension)
                        var setDefExt = (delegate* unmanaged[Stdcall]<nint, char*, int>)GetVtblSlot(dialog, 22);
                        hr = setDefExt(dialog, extPtr);
                        if (hr < 0) return null;
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(suggestedFileName))
            {
                fixed (char* filePtr = suggestedFileName)
                {
                    // IFileDialogVtbl[15]: SetFileName(LPCWSTR pszName)
                    var setFileName = (delegate* unmanaged[Stdcall]<nint, char*, int>)GetVtblSlot(dialog, 15);
                    hr = setFileName(dialog, filePtr);
                    if (hr < 0) return null;
                }
            }

            configuredOk = true;
            if (!showDialog) return null;

            lock (ActiveDialogGate) _activeDialog = dialog;
            try
            {
                // IFileDialogVtbl[3]: Show(HWND hwndOwner)
                var show = (delegate* unmanaged[Stdcall]<nint, nint, int>)GetVtblSlot(dialog, 3);
                hr = show(dialog, ownerHwnd);
            }
            finally
            {
                lock (ActiveDialogGate)
                {
                    if (_activeDialog == dialog)
                        _activeDialog = 0;
                }
            }
            if (hr == Win32Native.HRESULT_CANCELLED) return null;
            if (hr < 0)
            {
                System.Diagnostics.Debug.WriteLine($"[ShellFileDialogCom] Show failed with HRESULT 0x{hr:X8}");
                return null;
            }

            // IFileDialogVtbl[20]: GetResult(IShellItem **ppsi)
            var getResult = (delegate* unmanaged[Stdcall]<nint, nint*, int>)GetVtblSlot(dialog, 20);
            hr = getResult(dialog, &shellItem);
            if (hr < 0 || shellItem == 0) return null;

            // IShellItemVtbl[5]: GetDisplayName(SIGDN sigdnName, LPWSTR *ppszName)
            var getDisplayName = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)GetVtblSlot(shellItem, 5);
            hr = getDisplayName(shellItem, SigdnFileSysPath, &pathPtr);
            if (hr < 0 || pathPtr == 0) return null;

            return Marshal.PtrToStringUni(pathPtr);
        }
        finally
        {
            if (pathPtr != 0) Marshal.FreeCoTaskMem(pathPtr);
            ReleaseCom(shellItem);
            ReleaseCom(dialog);
            if (filterSpecsPtr != 0) Marshal.FreeCoTaskMem(filterSpecsPtr);
            foreach (var ptr in allocStrings)
                Marshal.FreeCoTaskMem(ptr);
            if (needUninit)
                Win32Native.CoUninitialize();
        }
    }

    private static nint GetVtblSlot(nint comObj, int index) =>
        ((nint*)(*(nint*)comObj))[index];

    private static void ReleaseCom(nint comObj)
    {
        if (comObj == 0) return;
        var release = (delegate* unmanaged[Stdcall]<nint, uint>)GetVtblSlot(comObj, 2);
        release(comObj);
    }
}
