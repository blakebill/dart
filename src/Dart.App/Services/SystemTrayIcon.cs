using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Dart.Core.Localization;
using Dart.Core.Models;
using Dart.Core.Runtime;
using Dart.Core.SystemIntegration;
using Microsoft.UI.Dispatching;

namespace Dart.App.Services;

public sealed class SystemTrayIcon : IDisposable
{
    private const uint TrayUid = 1001;
    private const nuint CmdToggleCore = 2001;
    private const nuint CmdToggleSysProxy = 2002;
    private const nuint CmdModeRule = 2010;
    private const nuint CmdModeGlobal = 2011;
    private const nuint CmdModeDirect = 2012;
    private const nuint CmdModeBlock = 2013;
    private const nuint CmdShowWindow = 2020;
    private const nuint CmdQuit = 2030;

    private static readonly ConcurrentDictionary<nint, SystemTrayIcon> ActiveInstances = new();
    [ThreadStatic]
    private static SystemTrayIcon? _creatingInstance;

    private readonly DartController _controller;
    private readonly DispatcherQueue _dispatcher;
    private readonly Action _showWindow;
    private readonly Func<Task> _toggleCoreWithUiAsync;
    private readonly Func<Task> _quitAsync;
    private readonly Action _stateChangedHandler;

    private nint _hwnd;
    private nint _suspendResumeHandle;
    private string? _windowClassName;
    private uint _wmTaskbarCreated;
    private nint _iconDefault;
    private nint _iconRunning;
    private nint _iconTun;
    private nint _iconStopped;
    private bool _added;
    private bool _menuOpen;
    private int _lastVisualMode = -1;
    private string _currentTip = AppConstants.AppName;
    private long _lastTooltipUpdateAt;
    private long _lastShowClickAt;
    private long _prevUp;
    private long _prevDown;
    private long _latestUp;
    private long _latestDown;
    private long _lastHoverTooltipAt;
    private volatile bool _isDeepSleeping;
    private int _loadedIconSize;

    public SystemTrayIcon(
        DartController controller,
        DispatcherQueue dispatcher,
        Action showWindow,
        Func<Task> toggleCoreWithUiAsync,
        Func<Task> quitAsync)
    {
        _controller = controller;
        _dispatcher = dispatcher;
        _showWindow = showWindow;
        _toggleCoreWithUiAsync = toggleCoreWithUiAsync;
        _quitAsync = quitAsync;
        _stateChangedHandler = () => _dispatcher.TryEnqueue(RefreshStatus);

        _controller.StateChanged += _stateChangedHandler;
        _controller.TrafficUpdated += OnTrafficSample;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint NativeWndProc(nint hWnd, uint msg, nuint wParam, nint lParam)
    {
        if (msg == Win32Native.WM_NCDESTROY)
        {
            ActiveInstances.TryRemove(hWnd, out _);
            return Win32Native.DefWindowProcW(hWnd, msg, wParam, lParam);
        }

        if (ActiveInstances.TryGetValue(hWnd, out var instance) || (instance = _creatingInstance) != null)
            return instance.WndProc(hWnd, msg, wParam, lParam);

        return Win32Native.DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    public void Initialize()
    {
        var className = $"DartTrayMessageWindow_{Environment.ProcessId}";
        _windowClassName = className;
        _wmTaskbarCreated = Win32Native.RegisterWindowMessageW("TaskbarCreated");
        var hInst = Win32Native.GetModuleHandleW(null);
        var classNamePtr = Marshal.StringToHGlobalUni(className);

        try
        {
            nint wndProcPtr;
            unsafe
            {
                wndProcPtr = (nint)(delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nint>)&NativeWndProc;
            }
            var wc = new Win32Native.WNDCLASSEXW
            {
                cbSize = (uint)Unsafe.SizeOf<Win32Native.WNDCLASSEXW>(),
                lpfnWndProc = wndProcPtr,
                hInstance = hInst,
                lpszClassName = classNamePtr
            };
            Win32Native.RegisterClassExW(ref wc);
        }
        finally
        {
            Marshal.FreeHGlobal(classNamePtr);
        }

        _creatingInstance = this;
        try
        {
            _hwnd = Win32Native.CreateWindowExW(0, className, "DartTrayHost", 0, 0, 0, 0, 0, 0, 0, hInst, 0);
            if (_hwnd != 0)
                ActiveInstances[_hwnd] = this;
        }
        finally
        {
            _creatingInstance = null;
        }
        if (_hwnd != 0)
        {
            try
            {
                _suspendResumeHandle = Win32Native.RegisterSuspendResumeNotification(_hwnd, Win32Native.DEVICE_NOTIFY_WINDOW_HANDLE);
            }
            catch
            {
                _suspendResumeHandle = 0;
            }
        }

        ReloadIconsForCurrentDpi(force: true);

        _lastVisualMode = CurrentVisualMode();
        var nid = CreateNotifyData(AppConstants.AppName, ActiveIconHandle());
        _added = Win32Native.Shell_NotifyIconW(Win32Native.NIM_ADD, ref nid);
    }

    public void ApplyTheme(bool isDark)
    {
        try
        {
            // uxtheme PreferredAppMode: 2 = ForceDark, 3 = ForceLight
            Win32Native.SetPreferredAppMode(isDark ? 2 : 3);
            Win32Native.FlushMenuThemes();
        }
        catch { }
    }

    private void ReloadIconsForCurrentDpi(bool force = false)
    {
        uint dpi = 96;
        try { dpi = Win32Native.GetDpiForSystem(); } catch { }
        if (dpi < 96) dpi = 96;

        int cx, cy;
        try
        {
            cx = Math.Clamp(Win32Native.GetSystemMetricsForDpi(Win32Native.SM_CXSMICON, dpi), 16, 64);
            cy = Math.Clamp(Win32Native.GetSystemMetricsForDpi(Win32Native.SM_CYSMICON, dpi), 16, 64);
        }
        catch
        {
            cx = Math.Clamp(Win32Native.GetSystemMetrics(Win32Native.SM_CXSMICON), 16, 64);
            cy = Math.Clamp(Win32Native.GetSystemMetrics(Win32Native.SM_CYSMICON), 16, 64);
        }

        if (!force && cx == _loadedIconSize && _iconRunning != 0)
            return;
        _loadedIconSize = cx;

        if (_iconDefault != 0) { Win32Native.DestroyIcon(_iconDefault); _iconDefault = 0; }
        if (_iconRunning != 0) { Win32Native.DestroyIcon(_iconRunning); _iconRunning = 0; }
        if (_iconTun != 0) { Win32Native.DestroyIcon(_iconTun); _iconTun = 0; }
        if (_iconStopped != 0) { Win32Native.DestroyIcon(_iconStopped); _iconStopped = 0; }

        var assetsDir = Path.Combine(AppContext.BaseDirectory, "Assets");
        var icoPath = Path.Combine(assetsDir, "icon.ico");
        if (File.Exists(icoPath))
        {
            _iconDefault = Win32Native.LoadImageW(0, icoPath, Win32Native.IMAGE_ICON, cx, cy,
                Win32Native.LR_LOADFROMFILE);
        }

        _iconRunning = TryLoadPngIcon(Path.Combine(assetsDir, "tray-running.png"), cx, cy);
        _iconTun = TryLoadPngIcon(Path.Combine(assetsDir, "tray-tun.png"), cx, cy);
        _iconStopped = TryLoadPngIcon(Path.Combine(assetsDir, "tray-stopped.png"), cx, cy);
    }

    private static nint TryLoadPngIcon(string pngPath, int cx, int cy)
    {
        try
        {
            if (!File.Exists(pngPath)) return 0;
            var bytes = File.ReadAllBytes(pngPath);
            if (bytes.Length < 24) return 0;
            return Win32Native.CreateIconFromResourceEx(bytes, (uint)bytes.Length, true, 0x00030000, cx, cy, 0);
        }
        catch
        {
            return 0;
        }
    }

    private int CurrentVisualMode()
    {
        if (!_controller.Core.IsRunning) return 0;
        return _controller.Store.GetSettings().EnableTun ? 2 : 1;
    }

    private nint ActiveIconHandle()
    {
        var mode = CurrentVisualMode();
        if (mode == 2 && _iconTun != 0) return _iconTun;
        if (mode >= 1 && _iconRunning != 0) return _iconRunning;
        if (mode == 0 && _iconStopped != 0) return _iconStopped;
        return _iconDefault;
    }

    public void RefreshStatus()
    {
        if (!_added) return;
        var mode = CurrentVisualMode();
        var stateChanged = _lastVisualMode != mode;
        _lastVisualMode = mode;

        if (mode == 0)
        {
            _prevUp = 0;
            _prevDown = 0;
            _currentTip = AppConstants.AppName;
            UpdateNotifyIcon(_currentTip);
        }
        else if (stateChanged)
        {
            UpdateNotifyIcon(_currentTip);
        }
    }

    public void SetDeepSleepMode(bool active)
    {
        _isDeepSleeping = active;
        if (active)
        {
            Volatile.Write(ref _lastHoverTooltipAt, 0);
        }
        else if (_added && _controller.Core.IsRunning)
        {
            _dispatcher.TryEnqueue(RefreshLiveTooltipDirect);
        }
    }

    private void OnTrafficSample(TrafficSample sample)
    {
        Volatile.Write(ref _latestUp, sample.Up);
        Volatile.Write(ref _latestDown, sample.Down);

        if (!_added || !_controller.Core.IsRunning) return;

        // While the window is in deep sleep, avoid waking the WinUI DispatcherQueue every 2.5–10s;
        // WndProc refreshes the tooltip directly on hover (WM_MOUSEMOVE) or right-click.
        if (_isDeepSleeping) return;

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (now - _lastTooltipUpdateAt < 2500) return;

        if (now - _lastTooltipUpdateAt < 10_000)
        {
            var zeroTransition = (_prevUp == 0) != (sample.Up == 0) || (_prevDown == 0) != (sample.Down == 0);
            var upSig = Math.Abs(sample.Up - _prevUp) >= 1024 &&
                        Math.Abs(sample.Up - _prevUp) >= Math.Max(_prevUp, sample.Up) * 0.15;
            var downSig = Math.Abs(sample.Down - _prevDown) >= 1024 &&
                          Math.Abs(sample.Down - _prevDown) >= Math.Max(_prevDown, sample.Down) * 0.15;
            if (!zeroTransition && !upSig && !downSig)
                return;
        }

        _prevUp = sample.Up;
        _prevDown = sample.Down;
        _lastTooltipUpdateAt = now;

        var tip = $"{AppConstants.AppName}\n↑ {I18n.FormatRate(sample.Up)}   ↓ {I18n.FormatRate(sample.Down)}";
        _dispatcher.TryEnqueue(() =>
        {
            if (_hwnd != 0 && _controller.Core.IsRunning && !_isDeepSleeping)
            {
                _currentTip = tip;
                UpdateNotifyIcon(tip);
            }
        });
    }

    private void RefreshLiveTooltipDirect()
    {
        if (_hwnd == 0 || !_added || !_controller.Core.IsRunning) return;
        var up = Volatile.Read(ref _latestUp);
        var down = Volatile.Read(ref _latestDown);
        _prevUp = up;
        _prevDown = down;
        _lastTooltipUpdateAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var tip = $"{AppConstants.AppName}\n↑ {I18n.FormatRate(up)}   ↓ {I18n.FormatRate(down)}";
        if (!string.Equals(_currentTip, tip, StringComparison.Ordinal))
        {
            _currentTip = tip;
            UpdateNotifyIcon(tip);
        }
    }

    private void UpdateNotifyIcon(string tip)
    {
        if (_hwnd == 0) return;
        var nid = CreateNotifyData(tip, ActiveIconHandle());
        if (_added)
        {
            if (!Win32Native.Shell_NotifyIconW(Win32Native.NIM_MODIFY, ref nid))
                _added = Win32Native.Shell_NotifyIconW(Win32Native.NIM_ADD, ref nid);
        }
        else
        {
            _added = Win32Native.Shell_NotifyIconW(Win32Native.NIM_ADD, ref nid);
        }
    }

    private unsafe Win32Native.NOTIFYICONDATAW CreateNotifyData(string tooltip, nint hIcon)
    {
        var nid = new Win32Native.NOTIFYICONDATAW
        {
            cbSize = (uint)Unsafe.SizeOf<Win32Native.NOTIFYICONDATAW>(),
            hWnd = _hwnd,
            uID = TrayUid,
            uFlags = Win32Native.NIF_MESSAGE | Win32Native.NIF_TIP | (hIcon != 0 ? Win32Native.NIF_ICON : 0),
            uCallbackMessage = Win32Native.WM_TRAYICON,
            hIcon = hIcon
        };

        var maxChars = Math.Min(tooltip.Length, 127);
        for (var i = 0; i < maxChars; i++)
            nid.szTip[i] = tooltip[i];
        nid.szTip[maxChars] = 0;
        return nid;
    }

    private nint WndProc(nint hWnd, uint msg, nuint wParam, nint lParam)
    {
        try
        {
            if (_wmTaskbarCreated != 0 && msg == _wmTaskbarCreated)
            {
                _added = false;
                ReloadIconsForCurrentDpi(force: true);
                UpdateNotifyIcon(_currentTip);
                return 0;
            }

            if (msg is Win32Native.WM_DISPLAYCHANGE or Win32Native.WM_SETTINGCHANGE or Win32Native.WM_DPICHANGED)
            {
                var prevSize = _loadedIconSize;
                ReloadIconsForCurrentDpi(force: false);
                if (_loadedIconSize != prevSize && _added)
                    UpdateNotifyIcon(_currentTip);
            }

            if (msg == Win32Native.WM_QUERYENDSESSION)
            {
                // Acknowledge shutdown readiness without prematurely tearing down state if another app cancels logoff
                return 1;
            }

            if (msg == Win32Native.WM_ENDSESSION)
            {
                if (wParam != 0)
                    _controller.EmergencySessionEnd(isCrash: false);
                return 0;
            }

            if (msg == Win32Native.WM_POWERBROADCAST &&
                wParam is Win32Native.PBT_APMRESUMEAUTOMATIC or Win32Native.PBT_APMRESUMESUSPEND)
            {
                _controller.NotifySystemPowerResume();
                return 1;
            }

            if (msg == Win32Native.WM_TRAYICON)
            {
                var mouseMsg = (uint)(lParam.ToInt64() & 0xFFFF);
                if (mouseMsg == Win32Native.WM_MOUSEMOVE)
                {
                    if (_isDeepSleeping && _added && _controller.Core.IsRunning)
                    {
                        var nowTick = Environment.TickCount64;
                        var prevTick = Volatile.Read(ref _lastHoverTooltipAt);
                        if (prevTick == 0 || nowTick - prevTick >= 1000)
                        {
                            Volatile.Write(ref _lastHoverTooltipAt, nowTick);
                            RefreshLiveTooltipDirect();
                        }
                    }
                    return 0;
                }
                if (mouseMsg is Win32Native.WM_LBUTTONUP or Win32Native.WM_LBUTTONDBLCLK)
                {
                    var now = Environment.TickCount64;
                    if (now - _lastShowClickAt >= 350)
                    {
                        _lastShowClickAt = now;
                        _showWindow();
                    }
                    return 0;
                }
                if (mouseMsg is Win32Native.WM_RBUTTONUP or Win32Native.WM_CONTEXTMENU)
                {
                    if (_isDeepSleeping && _added && _controller.Core.IsRunning)
                        RefreshLiveTooltipDirect();
                    ShowContextMenu();
                    return 0;
                }
            }
        }
        catch { }

        return Win32Native.DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private void ShowContextMenu()
    {
        if (_menuOpen) return;
        _menuOpen = true;
        var settings = _controller.Store.GetSettings();
        var lang = settings.Language;
        var running = _controller.Core.IsRunning;
        var sysProxyOn = running && SystemProxyService.IsProxyActiveFor(settings.MixedPort);
        var mode = settings.ClashMode;

        var hMenu = Win32Native.CreatePopupMenu();
        if (hMenu == 0) { _menuOpen = false; return; }
        var hModeSub = Win32Native.CreatePopupMenu();
        var subAttached = false;

        try
        {
            Win32Native.AppendMenuW(hMenu, Win32Native.MF_STRING | Win32Native.MF_GRAYED, 0, AppConstants.AppName);
            Win32Native.AppendMenuW(hMenu, Win32Native.MF_SEPARATOR, 0, null);
            Win32Native.AppendMenuW(hMenu, Win32Native.MF_STRING | Win32Native.MF_GRAYED, 0,
                I18n.T(running ? "tray.running" : "tray.stopped", lang));
            Win32Native.AppendMenuW(hMenu, Win32Native.MF_STRING, CmdToggleCore,
                I18n.T(running ? "power.stop" : "power.start", lang));
            var sysProxyDisabled = (!running || settings.EnableTun) && !sysProxyOn;
            Win32Native.AppendMenuW(hMenu,
                Win32Native.MF_STRING | (sysProxyOn ? Win32Native.MF_CHECKED : 0) | (sysProxyDisabled ? Win32Native.MF_GRAYED : 0),
                CmdToggleSysProxy,
                I18n.T("dash.sysProxy", lang));
            Win32Native.AppendMenuW(hMenu, Win32Native.MF_SEPARATOR, 0, null);

            if (hModeSub != 0)
            {
                Win32Native.AppendMenuW(hModeSub, Win32Native.MF_STRING | (mode == "rule" ? Win32Native.MF_CHECKED : 0), CmdModeRule, I18n.T("mode.rule", lang));
                Win32Native.AppendMenuW(hModeSub, Win32Native.MF_STRING | (mode == "global" ? Win32Native.MF_CHECKED : 0), CmdModeGlobal, I18n.T("mode.global", lang));
                Win32Native.AppendMenuW(hModeSub, Win32Native.MF_STRING | (mode == "direct" ? Win32Native.MF_CHECKED : 0), CmdModeDirect, I18n.T("mode.direct", lang));
                Win32Native.AppendMenuW(hModeSub, Win32Native.MF_STRING | (mode == "block" ? Win32Native.MF_CHECKED : 0), CmdModeBlock, I18n.T("mode.block", lang));
                subAttached = Win32Native.AppendMenuW(hMenu, Win32Native.MF_POPUP, (nuint)hModeSub, I18n.T("tray.proxyMode", lang));
            }

            Win32Native.AppendMenuW(hMenu, Win32Native.MF_SEPARATOR, 0, null);
            Win32Native.AppendMenuW(hMenu, Win32Native.MF_STRING, CmdShowWindow, I18n.T("tray.showWindow", lang));
            Win32Native.AppendMenuW(hMenu, Win32Native.MF_STRING, CmdQuit, I18n.T("tray.quit", lang));

            ApplyTheme(Dart.App.Helpers.UiKit.IsDarkTheme);
            Win32Native.GetCursorPos(out var pt);
            Win32Native.SetForegroundWindow(_hwnd);
            var cmd = (nuint)Win32Native.TrackPopupMenuEx(
                hMenu,
                Win32Native.TPM_RIGHTBUTTON | Win32Native.TPM_RETURNCMD | Win32Native.TPM_BOTTOMALIGN,
                pt.X, pt.Y, _hwnd, 0);
            Win32Native.PostMessageW(_hwnd, 0, 0, 0);

            if (cmd != 0)
                _ = ExecuteMenuCommandAsync(cmd, sysProxyOn);
        }
        finally
        {
            _menuOpen = false;
            if (hModeSub != 0 && !subAttached)
                Win32Native.DestroyMenu(hModeSub);
            Win32Native.DestroyMenu(hMenu);
        }
    }

    private async Task ExecuteMenuCommandAsync(nuint cmd, bool menuSysProxyOn)
    {
        try
        {
            switch (cmd)
            {
                case CmdToggleCore:
                    var s = _controller.Store.GetSettings();
                    if (!_controller.Core.IsRunning && s.EnableTun &&
                        !AdminService.IsAdministrator() && !_controller.Core.CanStartTunWithoutElevation())
                    {
                        await _toggleCoreWithUiAsync();
                    }
                    else if (_controller.Core.IsRunning)
                    {
                        await _controller.StopCoreAsync(rememberStopped: true);
                    }
                    else
                    {
                        await _controller.StartCoreAsync();
                    }
                    break;
                case CmdToggleSysProxy:
                    await _controller.SetSystemProxyAsync(!menuSysProxyOn);
                    break;
                case CmdModeRule: await _controller.SetClashModeAsync("rule"); break;
                case CmdModeGlobal: await _controller.SetClashModeAsync("global"); break;
                case CmdModeDirect: await _controller.SetClashModeAsync("direct"); break;
                case CmdModeBlock: await _controller.SetClashModeAsync("block"); break;
                case CmdShowWindow: _showWindow(); break;
                case CmdQuit: await _quitAsync(); break;
            }
        }
        catch (OperationSupersededException) { }
        catch (TunElevationCanceledException ex)
        {
            _controller.RaiseToast(ex.Message, false);
        }
        catch (Exception ex)
        {
            _showWindow();
            _controller.RaiseToast(ex.Message, true);
        }
    }

    public void Dispose()
    {
        _controller.StateChanged -= _stateChangedHandler;
        _controller.TrafficUpdated -= OnTrafficSample;

        if (_added)
        {
            var nid = new Win32Native.NOTIFYICONDATAW
            {
                cbSize = (uint)Unsafe.SizeOf<Win32Native.NOTIFYICONDATAW>(),
                hWnd = _hwnd,
                uID = TrayUid
            };
            Win32Native.Shell_NotifyIconW(Win32Native.NIM_DELETE, ref nid);
            _added = false;
        }
        if (_iconDefault != 0) { Win32Native.DestroyIcon(_iconDefault); _iconDefault = 0; }
        if (_iconRunning != 0) { Win32Native.DestroyIcon(_iconRunning); _iconRunning = 0; }
        if (_iconTun != 0) { Win32Native.DestroyIcon(_iconTun); _iconTun = 0; }
        if (_iconStopped != 0) { Win32Native.DestroyIcon(_iconStopped); _iconStopped = 0; }
        if (_suspendResumeHandle != 0)
        {
            try { Win32Native.UnregisterSuspendResumeNotification(_suspendResumeHandle); } catch { }
            _suspendResumeHandle = 0;
        }
        if (_hwnd != 0)
        {
            ActiveInstances.TryRemove(_hwnd, out _);
            Win32Native.DestroyWindow(_hwnd);
            _hwnd = 0;
        }
        if (!string.IsNullOrEmpty(_windowClassName))
        {
            try { Win32Native.UnregisterClassW(_windowClassName, Win32Native.GetModuleHandleW(null)); } catch { }
            _windowClassName = null;
        }
    }
}
