# Dart WinUI 3 Design Contract

This document defines the visual, interaction, accessibility, and lifecycle conventions for `Dart.App` (WinUI 3 / Windows App SDK 1.7).

## 1. Shell, Backdrop & Windowing

- **Backdrop**: Declarative Windows 11 `<MicaBackdrop Kind="Base" />` on `MainWindow.SystemBackdrop`. Avoid nested backdrop blurs inside child cards or dialogs.
- **Title Bar**: Uses the official Windows App SDK `<TitleBar>` control (`AppTitleBar`) with `ExtendsContentIntoTitleBar = true`, `SetTitleBar(AppTitleBar)`, back button, pane toggle button, app icon (`ms-appx:///Assets/app-icon.png`), title, and dynamic version subtitle (`v{AppConstants.AppVersion}`).
- **Window Geometry, Bounds & Per-Monitor V2 DPI**:
  - Default logical launch size: `1180×760`
  - Minimum logical size: `640×480`
  - Window bounds are restored per nearest monitor DPI and saved with debounced persistence to `AppSettings`.
  - Win32 subclassing (`DpiSubclassId`) handles `WM_GETMINMAXINFO`, `WM_ENTERSIZEMOVE`/`WM_EXITSIZEMOVE`, `WM_DISPLAYCHANGE`, `SPI_SETWORKAREA`, and non-reentrant `WM_DPICHANGED` (reconciling logical size asynchronously via `AppWindow.MoveAndResize` rather than calling `SetWindowPos` re-entrantly).
  - Cross-monitor DPI transitions run a coalesced 120 ms two-stage reflow (`ScheduleCrossMonitorReflow` + `ResyncXamlContentSiteAfterDpiChange`) to work around the Windows App SDK 1.7 `DesktopWindowXamlSource` cross-DPI ContentSite scale stall.
- **Adaptive Navigation**:
  - Uses `<NavigationView PaneDisplayMode="Auto">` with `ExpandedModeThresholdWidth="1008"`, `OpenPaneLength="204"`, and `CompactPaneLength="48"`.
  - Sidebar footer hosts a compact **Profile & Power Capsule** (profile switcher dropdown/icon, live core status dot, compact down/up speed indicator, and core start/stop toggle) plus Settings and Theme switcher items.

## 2. Workspace Pages & Dialogs

- **Lazy Page Hosting**: `MainWindow` hosts **8** top-level `IShellPage` views inside a scrollable `<Frame CacheSize="2" MaxWidth="1280">`:
  1. `dashboard` (`DashboardView`) — Core status, quick mode/proxy/TUN toggles, live throughput chart, active node & summary cards
  2. `nodes` (`NodesView`) — Node list, search/filter, region/group switching, delay tests, Smart overrides
  3. `subs` (`ProfilesView`) — Subscription & local profile management, import, refresh, raw editor, history rollback
  4. `rules` (`RulesView` / `PolicyGroupsAndRulesView.cs`) — Policy groups overview, local rules & remote rule-sets
  5. `conns` (`ConnectionsView`) — Live active connections inspector with search, sort, and close actions
  6. `logs` (`LogsView`) — Coalesced (150 ms) real-time Mihomo & GUI log viewer with level filtering
  7. `tools` (`ToolsView`) — Diagnostic & maintenance entry cards
  8. `settings` (`SettingsView`) — Core, proxy, TUN, DNS, Smart mode/regions, startup, language, and theme settings
- **Modal Dialogs (`AppDialogs`)**: 13 feature `ContentDialog`s (Local Rule, Remote Rule, Raw Profile Editor, Core Manager, Smart Regions, GeoData, UWP Loopback, Route Inspector, Network Diagnostics, Config Checker, Port Inspector, Backup & Restore, DNS Comparator) plus a TUN elevation confirmation dialog. `ContentDialogMaxWidth` is set to `720` in `App.xaml` so editors and inspectors breathe without clipping.
- **Inline Feedback**: Non-modal `<InfoBar x:Name="GlobalToast">` sits above the page `Frame`. `ShowToast` closes and re-opens `IsOpen` so screen readers reliably announce consecutive messages.
- **Keyboard Shortcuts**:
  - `Ctrl+1` .. `Ctrl+7`: Switch main workspace tabs
  - `Ctrl+,`: Open Settings
  - `Ctrl+F`: Focus active page search box (`IShellPage.FocusSearchBox()`)
  - `Ctrl+R` / `F5`: Refresh active page
  - `Alt+Left`: Navigate back

## 3. Tray Residency, Deep Sleep & Power Management

- **System Tray (`SystemTrayIcon`)**: Direct Win32 `Shell_NotifyIconW` message window with state-specific icons (`tray-stopped.png`, `tray-running.png`, `tray-tun.png`), context menu (toggle core, system proxy, mode switching, open window, quit), `TaskbarCreated` Explorer-restart recovery, and `WM_ENDSESSION` clean shutdown.
- **Background Notifications (`AppNotificationService`)**: Unpackaged Windows App SDK `AppNotificationManager` registers only in the surviving unelevated primary instance (skipped when elevated or running with `--data-dir`). When the window is hidden in tray and `Settings.Notifications` is enabled, controller alerts surface as native Windows notifications that deep-link to the target tab on click.
- **20-Second Deep Sleep**:
  - Closing the main window hides it to the tray (`HideToTray()`), stops foreground timers/polling, dismisses active dialogs, and schedules a 20-second one-shot timer.
  - After 20 seconds hidden, `EnterDeepSleep()` releases cached page visual trees (`ContentFrame.CacheSize = 0`, `BackStack.Clear()`, `Content = null`) **without closing the `Window`** (closing the last WinUI 3 `Window` terminates `Application.Start()` and risks `Microsoft.UI.Xaml.dll` teardown crashes).
  - Simultaneously trims `AppStore`, `UwpLoopbackService`, and idle `ConnectionSnapshotService` caches, then runs LOH-compacting GC and `SetProcessWorkingSetSize(-1, -1)` while `DartController` keeps Mihomo, system proxy, and Smart selection active.
- **Power Awareness (`PowerManager`)**:
  - `App` subscribes to Windows App SDK `PowerManager` display, Energy Saver, and battery events.
  - When `IsDisplayOff` is true, foreground chart, traffic, state, and log UI updates are skipped entirely.
  - When `IsLowPowerState` is true (Energy Saver active or discharging below 25%), non-critical UI polling backs off automatically.

## 4. Visual System, Accessibility & AOT Rules

- **Surface & Theme Palette (`UiKit` & `App.xaml`)**:
  - `App.xaml` merges `XamlControlsResources` first, defines `ThemeDictionaries` (`Light`, `Default`, `HighContrast`) for `DartSelectedCard*` brushes, and provides `SelectedCardButtonStyle` (deepening accent blue on hover/press via `BrushTransition` instead of reverting to default button hover).
  - `UiKit` maintains live theme-synced `SolidColorBrush` instances (`LiveLayerSurface`, `LiveCardSurface`, `LiveSubCardSurface`, borders, dividers, primary/subtle text, accent selection) synchronized via `UiKit.SyncThemePalette(isDark)`.
  - Supports **Light**, **Dark**, **System**, and **Windows Contrast Themes** (Aquatic, Desert, Dusk, Night sky via `AccessibilitySettings.HighContrast` + `UISettings.GetColorValue`).
  - Semantic status foregrounds (`AccessibleSuccessColor`, `AccessibleWarningColor`, `AccessibleDangerColor`, `AccessibleAccentColor`) target WCAG 2.0 G18 (`>= 4.5:1`) contrast.
  - Standard geometry follows a compact 4-epx spacing grid (`8px` card corner radius via `MakePanel` / `MakeLayerContainer` / `MakeSettingsCard` / `MakeSettingsExpander`, `6px` sub-panels via `MakeSubPanel`).
- **Motion & Accessibility**:
  - `UiKit.AreAnimationsEnabled()` honors Windows animation preferences (`SuppressNavigationTransitionInfo` when disabled).
  - Pages, landmarks, section headings (`HeadingLevel`), icons (`AccessibilityView.Raw`), and labeled controls (`AutomationProperties.LabeledBy` / `Name` / `HelpText`) are wired explicitly.
- **Native Charts (`TrafficChartControl`)**:
  - Uses native WinUI XAML vector primitives (`Canvas`, `Polygon` gradient area fills, `Polyline` strokes, live endpoint `Ellipse`s) with a 60-second ring buffer updated at 1 Hz—no external 2D/DirectX chart library required.
- **AOT & Trimming Safety**:
  - Both `Dart.Core` and `Dart.App` compile with `IsAotCompatible = true`. Keep UI and core code reflection-free: avoid reflection-based XAML `{Binding}` and always use `DartJsonContext` source-generated serialization.
- **Live Localization**:
  - All user-facing strings route through `I18n.T(...)` in `Dart.Core.Localization` and update in-place when switching between `zh` (`zh-CN`) and `en` (`en-US`).
