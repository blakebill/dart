using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace Dart.Core.SystemIntegration;

internal static class NativeComHelpers
{
    public static readonly StrategyBasedComWrappers Wrappers = new();

    public static T? CreateUniqueComObject<T>(nint comInstance) where T : class
    {
        if (comInstance == 0) return null;
        try { return (T)Wrappers.GetOrCreateObjectForComInstance(comInstance, CreateObjectFlags.UniqueInstance); }
        finally { Marshal.Release(comInstance); } // ComWrappers AddRefs; release initial CoCreateInstance ref
    }

    public static void FinalReleaseComObject(object? comObj)
    {
        if (comObj is ComObject rcw) rcw.FinalRelease();
    }
}

/// <summary>Source-generated COM base for <c>IDispatch</c> (vtable slots 3..6), used by Task Scheduler 2.0 dual interfaces.</summary>
[GeneratedComInterface, Guid("00020400-0000-0000-C000-000000000046")]
internal partial interface IDispatchCom
{
    [PreserveSig] int GetTypeInfoCount(out uint pctinfo); // Slot 3
    [PreserveSig] int GetTypeInfo(uint iTInfo, uint lcid, out nint ppTInfo); // Slot 4
    [PreserveSig] int GetIDsOfNames(in Guid riid, nint rgszNames, uint cNames, uint lcid, nint rgDispId); // Slot 5
    [PreserveSig] int Invoke(int dispIdMember, in Guid riid, uint lcid, ushort wFlags, nint pDispParams, nint pVarResult, nint pExcepInfo, out uint puArgErr); // Slot 6
}

// Binary-compatible with Win32 VARIANT (16 bytes on x86, 24 bytes on x64); default zero = VT_EMPTY.
[StructLayout(LayoutKind.Sequential)]
internal struct NativeVariant
{
    public ushort Vt;
    public ushort Reserved1;
    public ushort Reserved2;
    public ushort Reserved3;
    public nint Data1;
    public nint Data2;
}

/// <summary>Source-generated COM interface for <c>ITaskService</c> (<c>taskschd.h</c>, vtable slots 7..10).</summary>
[GeneratedComInterface(StringMarshalling = StringMarshalling.Custom, StringMarshallingCustomType = typeof(BStrStringMarshaller))]
[Guid("2faba4c7-4da9-4013-9697-20cc3fd40f85")]
internal partial interface ITaskServiceCom : IDispatchCom
{
    [PreserveSig] int GetFolder(string path, [MarshalUsing(typeof(UniqueComInterfaceMarshaller<ITaskFolderCom>))] out ITaskFolderCom? folder); // Slot 7
    [PreserveSig] int GetRunningTasks(int flags, out nint runningTasks); // Slot 8
    [PreserveSig] int NewTask(uint flags, out nint definition); // Slot 9
    [PreserveSig] int Connect(NativeVariant serverName, NativeVariant user, NativeVariant domain, NativeVariant password); // Slot 10
}

/// <summary>Source-generated COM interface for <c>ITaskFolder</c> (<c>taskschd.h</c>, vtable slots 7..16).</summary>
[GeneratedComInterface(StringMarshalling = StringMarshalling.Custom, StringMarshallingCustomType = typeof(BStrStringMarshaller))]
[Guid("8cfac062-a080-4c15-9a88-aa7c2af80dfc")]
internal partial interface ITaskFolderCom : IDispatchCom
{
    [PreserveSig] int GetName(out string? name); // Slot 7
    [PreserveSig] int GetPath(out string? path); // Slot 8
    [PreserveSig] int GetFolder(string path, [MarshalUsing(typeof(UniqueComInterfaceMarshaller<ITaskFolderCom>))] out ITaskFolderCom? folder); // Slot 9
    [PreserveSig] int GetFolders(int flags, out nint folders); // Slot 10
    [PreserveSig] int CreateFolder(string subFolderName, NativeVariant sddl, [MarshalUsing(typeof(UniqueComInterfaceMarshaller<ITaskFolderCom>))] out ITaskFolderCom? folder); // Slot 11
    [PreserveSig] int DeleteFolder(string subFolderName, int flags); // Slot 12
    [PreserveSig] int GetTask(string path, [MarshalUsing(typeof(UniqueComInterfaceMarshaller<IRegisteredTaskCom>))] out IRegisteredTaskCom? task); // Slot 13
    [PreserveSig] int GetTasks(int flags, out nint tasks); // Slot 14
    [PreserveSig] int DeleteTask(string name, int flags); // Slot 15
    [PreserveSig] int RegisterTask(string path, string xmlText, int flags, NativeVariant userId, NativeVariant password, int logonType, NativeVariant sddl, [MarshalUsing(typeof(UniqueComInterfaceMarshaller<IRegisteredTaskCom>))] out IRegisteredTaskCom? task); // Slot 16
}

/// <summary>Source-generated COM interface for <c>IRegisteredTask</c> (<c>taskschd.h</c>, vtable slots 7..20).</summary>
[GeneratedComInterface(StringMarshalling = StringMarshalling.Custom, StringMarshallingCustomType = typeof(BStrStringMarshaller))]
[Guid("9c86f320-dee3-4dd1-b972-a303f26b061e")]
internal partial interface IRegisteredTaskCom : IDispatchCom
{
    [PreserveSig] int GetName(out string? name); // Slot 7
    [PreserveSig] int GetPath(out string? path); // Slot 8
    [PreserveSig] int GetState(out int state); // Slot 9
    [PreserveSig] int GetEnabled(out short enabled); // Slot 10
    [PreserveSig] int PutEnabled(short enabled); // Slot 11
    [PreserveSig] int Run(NativeVariant @params, out nint runningTask); // Slot 12
    [PreserveSig] int RunEx(NativeVariant @params, int flags, int sessionId, string? user, out nint runningTask); // Slot 13
    [PreserveSig] int GetInstances(int flags, out nint runningTasks); // Slot 14
    [PreserveSig] int GetLastRunTime(out double lastRunTime); // Slot 15
    [PreserveSig] int GetLastTaskResult(out int lastTaskResult); // Slot 16
    [PreserveSig] int GetNumberOfMissedRuns(out int numberOfMissedRuns); // Slot 17
    [PreserveSig] int GetNextRunTime(out double nextRunTime); // Slot 18
    [PreserveSig] int GetDefinition(out nint definition); // Slot 19
    [PreserveSig] int GetXml(out string? xml); // Slot 20
}

[StructLayout(LayoutKind.Sequential)]
internal struct ComdlgFilterSpec
{
    public nint PszName;
    public nint PszSpec;
}

/// <summary>Source-generated COM interface for <c>IShellItem</c> (<c>ShObjIdl_core.h</c>, vtable slots 3..5).</summary>
[GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16), Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe")]
internal partial interface IShellItemCom
{
    [PreserveSig] int BindToHandler(nint pbc, in Guid bhid, in Guid riid, out nint ppv); // Slot 3
    [PreserveSig] int GetParent(out nint ppsi); // Slot 4
    [PreserveSig] int GetDisplayName(uint sigdnName, out string? name); // Slot 5
}

/// <summary>Source-generated COM interface for <c>IModalWindow</c> (<c>ShObjIdl_core.h</c>, vtable slot 3).</summary>
[GeneratedComInterface, Guid("b4db1657-70d7-485e-8e3e-6fcb5a5c1802")]
internal partial interface IModalWindowCom
{
    [PreserveSig] int Show(nint hwndOwner); // Slot 3
}

/// <summary>Source-generated COM interface for <c>IFileDialog</c> (<c>ShObjIdl_core.h</c>, vtable slots 4..26).</summary>
[GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16), Guid("42f85136-db7e-439c-85f1-e4075d135fc8")]
internal unsafe partial interface IFileDialogCom : IModalWindowCom
{
    [PreserveSig] int SetFileTypes(uint cFileTypes, ComdlgFilterSpec* rgFilterSpec); // Slot 4
    [PreserveSig] int SetFileTypeIndex(uint iFileType); // Slot 5
    [PreserveSig] int GetFileTypeIndex(out uint piFileType); // Slot 6
    [PreserveSig] int Advise(nint pfde, out uint pdwCookie); // Slot 7
    [PreserveSig] int Unadvise(uint dwCookie); // Slot 8
    [PreserveSig] int SetOptions(uint fos); // Slot 9
    [PreserveSig] int GetOptions(out uint pfos); // Slot 10
    [PreserveSig] int SetDefaultFolder(nint psi); // Slot 11
    [PreserveSig] int SetFolder(nint psi); // Slot 12
    [PreserveSig] int GetFolder(out nint ppsi); // Slot 13
    [PreserveSig] int GetCurrentSelection(out nint ppsi); // Slot 14
    [PreserveSig] int SetFileName(string pszName); // Slot 15
    [PreserveSig] int GetFileName(out string? pszName); // Slot 16
    [PreserveSig] int SetTitle(string pszTitle); // Slot 17
    [PreserveSig] int SetOkButtonLabel(string pszText); // Slot 18
    [PreserveSig] int SetFileNameLabel(string pszLabel); // Slot 19
    [PreserveSig] int GetResult([MarshalUsing(typeof(UniqueComInterfaceMarshaller<IShellItemCom>))] out IShellItemCom? ppsi); // Slot 20
    [PreserveSig] int AddPlace(nint psi, int fdap); // Slot 21
    [PreserveSig] int SetDefaultExtension(string pszDefaultExtension); // Slot 22
    [PreserveSig] int Close(int hr); // Slot 23
    [PreserveSig] int SetClientGuid(in Guid guid); // Slot 24
    [PreserveSig] int ClearClientData(); // Slot 25
    [PreserveSig] int SetFilter(nint pFilter); // Slot 26
}

/// <summary>
/// AOT/trim-safe source-generated COM wrapper for Windows Task Scheduler 2.0 (<c>taskschd.dll</c>).
/// Vtable slots verified against Windows SDK <c>taskschd.h</c> (10.0.26100.0).
/// </summary>
internal static class TaskSchedulerCom
{
    private static readonly Guid ClsidTaskScheduler = new("0f87369f-a4e5-4cfc-bd3e-73e6154572dd");
    private static readonly Guid IidITaskService = new("2faba4c7-4da9-4013-9697-20cc3fd40f85");
    private const int TaskCreateOrUpdate = 6; // TASK_CREATE (0x2) | TASK_UPDATE (0x4)
    private const int TaskLogonInteractiveToken = 3; // TASK_LOGON_INTERACTIVE_TOKEN
    private const int EInvalidArg = unchecked((int)0x80070057);

    public static bool TryGetTaskXml(string taskName, out string xmlText)
    {
        xmlText = "";
        var (hr, xml) = WithRegisteredTask(taskName, static task =>
        {
            var r = task.GetXml(out var taskXml);
            return r < 0 || string.IsNullOrEmpty(taskXml) ? (r, (string?)null) : (0, taskXml);
        });
        if (hr < 0 || string.IsNullOrWhiteSpace(xml)) return false;
        xmlText = xml;
        return true;
    }

    public static bool TaskExists(string taskName) =>
        WithRegisteredTask(taskName, static _ => (0, true)) is { Hr: >= 0, Result: true };

    public static int RegisterTask(string taskName, string xmlText)
    {
        var cleanName = NormalizeTaskName(taskName);
        if (cleanName.Length == 0 || string.IsNullOrWhiteSpace(xmlText)) return EInvalidArg;
        return WithRootFolder(folder =>
        {
            IRegisteredTaskCom? registered = null;
            try
            {
                NativeVariant empty = default;
                return (folder.RegisterTask(cleanName, xmlText, TaskCreateOrUpdate, empty, empty, TaskLogonInteractiveToken, empty, out registered), 0);
            }
            finally { NativeComHelpers.FinalReleaseComObject(registered); }
        }).Hr;
    }

    public static int DeleteTask(string taskName)
    {
        var cleanName = NormalizeTaskName(taskName);
        return cleanName.Length == 0 ? EInvalidArg : WithRootFolder(folder => (folder.DeleteTask(cleanName, 0), 0)).Hr;
    }

    private static (int Hr, T? Result) WithRegisteredTask<T>(string taskName, Func<IRegisteredTaskCom, (int Hr, T? Result)> action)
    {
        var cleanName = NormalizeTaskName(taskName);
        if (cleanName.Length == 0) return (EInvalidArg, default);
        return WithRootFolder(folder =>
        {
            IRegisteredTaskCom? task = null;
            try
            {
                var r = folder.GetTask(cleanName, out task);
                return r < 0 || task == null ? (r, default(T)) : action(task);
            }
            finally { NativeComHelpers.FinalReleaseComObject(task); }
        });
    }

    private static (int Hr, T? Result) WithRootFolder<T>(Func<ITaskFolderCom, (int Hr, T? Result)> action)
    {
        var initHr = Win32Native.CoInitializeEx(0, Win32Native.COINIT_MULTITHREADED);
        var needUninit = initHr is 0 or 1; // S_OK or S_FALSE
        if (initHr < 0 && initHr != Win32Native.RPC_E_CHANGED_MODE) return (initHr, default);

        ITaskServiceCom? service = null;
        ITaskFolderCom? rootFolder = null;
        try
        {
            var clsid = ClsidTaskScheduler;
            var iid = IidITaskService;
            var hr = Win32Native.CoCreateInstance(ref clsid, 0, Win32Native.CLSCTX_INPROC_SERVER, ref iid, out var servicePtr);
            if (hr < 0 || servicePtr == 0) return (hr, default);

            service = NativeComHelpers.CreateUniqueComObject<ITaskServiceCom>(servicePtr);
            if (service == null) return (unchecked((int)0x80004002), default); // E_NOINTERFACE

            NativeVariant empty = default;
            if ((hr = service.Connect(empty, empty, empty, empty)) < 0) return (hr, default);
            if ((hr = service.GetFolder(@"\", out rootFolder)) < 0 || rootFolder == null) return (hr, default);
            return action(rootFolder);
        }
        finally
        {
            NativeComHelpers.FinalReleaseComObject(rootFolder);
            NativeComHelpers.FinalReleaseComObject(service);
            if (needUninit) Win32Native.CoUninitialize();
        }
    }

    private static string NormalizeTaskName(string taskName) =>
        string.IsNullOrWhiteSpace(taskName) ? "" : taskName.Trim().TrimStart('\\');
}

/// <summary>
/// AOT/trim-safe source-generated Shell Common Item Dialog COM wrapper (<c>IFileDialog</c> + <c>IShellItem</c>).
/// Vtable slots verified against Windows SDK <c>ShObjIdl_core.h</c> (10.0.26100.0).
/// </summary>
public static unsafe class ShellFileDialogCom
{
    private static readonly Guid ClsidFileOpenDialog = new("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7");
    private static readonly Guid ClsidFileSaveDialog = new("C0B4E2F3-BA21-4773-8DBA-335EC946EB8B");
    private static readonly Guid IidIFileDialog = new("42f85136-db7e-439c-85f1-e4075d135fc8");

    private const uint FosOverwritePrompt = 0x00000002;
    private const uint FosNoChangeDir = 0x00000008;
    private const uint FosForceFileSystem = 0x00000040;
    private const uint FosPathMustExist = 0x00000800;
    private const uint FosFileMustExist = 0x00001000;
    private const uint SigdnFileSysPath = 0x80058000;

    private static readonly Lock ActiveDialogGate = new();
    private static IFileDialogCom? _activeDialog;

    public static void DismissActiveDialog()
    {
        IFileDialogCom? dlg;
        lock (ActiveDialogGate) dlg = _activeDialog;
        if (dlg == null) return;
        try { dlg.Close(Win32Native.HRESULT_CANCELLED); } catch { }
    }

    public static Task<string?> PickFileAsync(bool isSave, nint ownerHwnd, string? suggestedFileName, string? defaultExtension, IReadOnlyList<(string Name, string Spec)> filters)
    {
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        StartStaThread(() =>
        {
            try { tcs.TrySetResult(RunDialogOnSta(isSave, ownerHwnd, suggestedFileName, defaultExtension, filters, showDialog: true, out _)); }
            catch { tcs.TrySetResult(null); }
        });
        return tcs.Task;
    }

    internal static bool ProbeDialogConfiguration(bool isSave, string? suggestedFileName, string? defaultExtension, IReadOnlyList<(string Name, string Spec)> filters)
    {
        var configured = false;
        var thread = StartStaThread(() =>
        {
            try { RunDialogOnSta(isSave, 0, suggestedFileName, defaultExtension, filters, showDialog: false, out configured); }
            catch { configured = false; }
        });
        thread.Join();
        return configured;
    }

    private static Thread StartStaThread(ThreadStart action)
    {
        var thread = new Thread(action) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return thread;
    }

    private static string? RunDialogOnSta(bool isSave, nint ownerHwnd, string? suggestedFileName, string? defaultExtension, IReadOnlyList<(string Name, string Spec)> filters, bool showDialog, out bool configuredOk)
    {
        configuredOk = false;
        var initHr = Win32Native.CoInitializeEx(0, Win32Native.COINIT_APARTMENTTHREADED | Win32Native.COINIT_DISABLE_OLE1DDE);
        var needUninit = initHr is 0 or 1;
        if (initHr < 0 && initHr != Win32Native.RPC_E_CHANGED_MODE) return null;

        IFileDialogCom? dialog = null;
        IShellItemCom? shellItem = null;
        var allocStrings = new List<nint>();
        nint filterSpecsHeap = 0;
        try
        {
            var clsid = isSave ? ClsidFileSaveDialog : ClsidFileOpenDialog;
            var iid = IidIFileDialog;
            var hr = Win32Native.CoCreateInstance(ref clsid, 0, Win32Native.CLSCTX_INPROC_SERVER, ref iid, out var dialogPtr);
            if (hr < 0 || dialogPtr == 0) return null;

            dialog = NativeComHelpers.CreateUniqueComObject<IFileDialogCom>(dialogPtr);
            if (dialog == null || dialog.GetOptions(out var options) < 0) return null;

            options |= FosForceFileSystem | FosNoChangeDir | FosPathMustExist | (isSave ? FosOverwritePrompt : FosFileMustExist);
            if (dialog.SetOptions(options) < 0) return null;

            if (filters.Count > 0)
            {
                Span<ComdlgFilterSpec> stackSpecs = filters.Count <= 16 ? stackalloc ComdlgFilterSpec[filters.Count] : default;
                fixed (ComdlgFilterSpec* stackPtr = stackSpecs)
                {
                    var specs = filters.Count <= 16
                        ? stackPtr
                        : (ComdlgFilterSpec*)(filterSpecsHeap = Marshal.AllocCoTaskMem(filters.Count * sizeof(ComdlgFilterSpec)));
                    for (var i = 0; i < filters.Count; i++)
                    {
                        var namePtr = Marshal.StringToCoTaskMemUni(filters[i].Name);
                        var specPtr = Marshal.StringToCoTaskMemUni(filters[i].Spec);
                        allocStrings.Add(namePtr);
                        allocStrings.Add(specPtr);
                        specs[i] = new ComdlgFilterSpec { PszName = namePtr, PszSpec = specPtr };
                    }
                    if (dialog.SetFileTypes((uint)filters.Count, specs) < 0 || dialog.SetFileTypeIndex(1) < 0) return null;
                }
            }

            if (!string.IsNullOrWhiteSpace(defaultExtension))
            {
                var cleanExt = defaultExtension.Trim().TrimStart('.');
                if (cleanExt.Length > 0 && dialog.SetDefaultExtension(cleanExt) < 0) return null;
            }
            if (!string.IsNullOrWhiteSpace(suggestedFileName) && dialog.SetFileName(suggestedFileName) < 0) return null;

            configuredOk = true;
            if (!showDialog) return null;

            lock (ActiveDialogGate) _activeDialog = dialog;
            try { hr = dialog.Show(ownerHwnd); }
            finally { lock (ActiveDialogGate) { if (ReferenceEquals(_activeDialog, dialog)) _activeDialog = null; } }

            if (hr == Win32Native.HRESULT_CANCELLED) return null;
            if (hr < 0)
            {
                System.Diagnostics.Debug.WriteLine($"[ShellFileDialogCom] Show failed with HRESULT 0x{hr:X8}");
                return null;
            }
            if (dialog.GetResult(out shellItem) < 0 || shellItem == null) return null;
            return shellItem.GetDisplayName(SigdnFileSysPath, out var path) < 0 || string.IsNullOrEmpty(path) ? null : path;
        }
        finally
        {
            NativeComHelpers.FinalReleaseComObject(shellItem);
            NativeComHelpers.FinalReleaseComObject(dialog);
            if (filterSpecsHeap != 0) Marshal.FreeCoTaskMem(filterSpecsHeap);
            foreach (var ptr in allocStrings) Marshal.FreeCoTaskMem(ptr);
            if (needUninit) Win32Native.CoUninitialize();
        }
    }
}
