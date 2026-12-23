# Dart Architecture Overview

Dart Network Control is a native Windows 10/11 desktop client powered by **Fletch Core** (with native HALO and VLESS Reality support) written in C# (`.NET 11`) and WinUI 3 (`Windows App SDK`). It is split into a UI-free, NativeAOT-compatible core library (`Dart.Core`) and an unpackaged self-contained WinUI 3 shell (`Dart.App`).

## 1. High-Level Layering

```text
+-----------------------------------------------------------------------------+
|  Dart.App (WinUI 3 / Windows App SDK, Unpackaged x64 / ARM64)               |
|  Program.cs (Helper dispatch, Velopack hooks, single-instance, CLI)         |
|  App.xaml.cs (Tray residency, 20s deep sleep, PowerManager, GC compaction)  |
|  MainWindow + code-only [Bindable] Views (ShellPageBase / LivePolling)      |
|  Dialogs: domain partial AppDialogs slices | RawProfileEditorWindow (Mica)  |
|  Helpers/Controls: UiKit.cs (incl. AotItemsVector) | TrafficChartControl    |
|  Services: SystemTrayIcon | AppLifecycleServices (Updater/Notify/Velopack)  |
+-------------------------------------+---------------------------------------+
                                      | Direct in-process calls & C# events
                                      v
+-----------------------------------------------------------------------------+
|  Dart.Core (AOT-compatible, reflection-free, source-gen JSON)               |
|  Strict one-way acyclic layering: Localization -> Models -> Serialization   |
|  -> Parsers -> Converter -> Storage -> SystemIntegration / Smart ->         |
|  Runtime engines -> Services -> Runtime\DartController (composition root)   |
|  ├─ Localization & Models : I18n, DartModels (incl. MainConfigYaml),        |
|  │                          ModelValidationAndConverters, ReleaseNotes      |
|  ├─ Serialization         : FlexibleJsonConverters (DartJsonContext),       |
|  │                          ModelFingerprints (SHA-256 fingerprints/diffs)  |
|  ├─ Parsers & Converter   : ClashYamlParser (span slicer), ShareLinkParser, |
|  │                          SubscriptionService, PolicyGroupNormalizer,     |
|  │                          ProxyProviderValidator, ProxyProtocolCatalog,   |
|  │                          NodeRegionDetector, LocalRulesEngine,           |
|  │                          CoreConfigBuilder (YamlWriter) & .MainConfig    |
|  ├─ SystemIntegration     : Win32Native (P/Invoke, COM, ACL, no-reparse),   |
|  │                          WindowsSystemServices, SystemProxyService       |
|  ├─ Storage               : AppStore (schema v4, atomic build snapshots,    |
|  │                          ResolveRestoredActiveSubId),                    |
|  │                          BackupManifestVerifier (bm1 6-section digest),  |
|  │                          StorageHelpers (FileUtils/Backup/Journal/Hash)  |
|  ├─ Smart Engine          : SmartSelectionEngine (Fletch Smart v2 telemetry |
|  │                          projection, 0-100 scoring & net fingerprint)    |
|  ├─ Runtime Engines       : CoreManager, RuntimeService, ConfigApplyTracker,|
|  │                          RecoveryEvaluator, RecoveryCoordinator,         |
|  │                          RuntimeHelpers (OperationCoordinator),          |
|  │                          ClashApiClient & ConnectionSnapshotService,     |
|  │                          ToolboxService, ElevatedTunHelper, UpdateService|
|  └─ Services & Root       : ProfileActivationService, RuleService,          |
|                             SubscriptionNodeService, BackupRestoreService,  |
|                             LegacyInstallMigrationService -> DartController |
+-------------------------------------+---------------------------------------+
                                      |
            +-------------------------+--------------------------+
            | Standard mode (direct)                             | TUN mode (when GUI unelevated)
            v                                                    v
  fletch.exe (Win32 Job Object)             DartTunService (On-demand LocalSystem Windows Service)
  - Local HTTP/1.1 REST API (secret)          ├─ Staged/pinned in %ProgramFiles%\DartTunService
  - Config validated via `fletch --check`     ├─ Least-privilege Service DACL + Named Pipe ACL/PID check
                                              ├─ --disable-http-config-reload + authenticated pipe RELOAD
                                              ├─ No-reparse handle checks + Win32 Job Object containment
                                              └─ Manages fletch.exe + `Dart TUN`; auto-stops on disconnect
```

### Principled Modularity & Namespace Layering

Dart enforces **no artificial file-count cap**: large modules and dialogs are split into cohesive single-responsibility files or domain `partial` slices (typically ~100–800 lines) when responsibilities diverge or a file grows unwieldy — including `ModelValidationAndConverters.cs`, `ProxyProtocolCatalog.cs`, `ModelFingerprints.cs`, `CoreConfigBuilder.MainConfig.cs`, and domain `partial class AppDialogs` files (`AppDialogs.cs`, `CoreAndSystemDialogs.cs`, `CustomNodeDialog.cs`, `DiagnosticsDialogs.cs`, `ProfileDialogs.cs`, `RuleAndTunDialogs.cs`) — while prohibiting empty `Views/*.xaml` stubs, trivial ~20-line micro-files, and circular namespace dependencies.

Every subdirectory under `src/Dart.Core` declares matching `namespace Dart.Core.<Dir>;` and obeys a strict one-way acyclic dependency DAG verified automatically by `DartCore_DirectoryAndNamespaceLayering_EnforcesStrictOneWayAcyclicDependencies`:

`Localization` (0) → `Models` (0) → `Serialization` (`Models`) → `Parsers` (`Models`, `Serialization`) → `Converter` (`Models`, `Serialization`, `Parsers`) → `Storage` (`Models`, `Serialization`, `Parsers`, `Converter`) → `SystemIntegration` (`Models`, `Storage`), `Smart` (`Models`) → `Runtime` engines (0 `Services`, 0 `DartController.`) → `Services` (0 `DartController.`) → `Runtime\DartController.cs`.

## 2. Process & Application Lifecycle

### Entry Point (`src/Dart.App/Program.cs`)

1. **Helper & Service Short-Circuit**: If `--tun-service`, `--install-tun-service`, `--uninstall-tun-service`, or `--tun-helper` is present, `Program.Main` immediately dispatches to `ElevatedTunHelperServer.Run(args)` headlessly without initializing XAML or WinUI.
2. **Install-Root CWD Unpinning & Velopack Lifecycle Hooks (`VelopackLifecycle`)**: Calls `FileUtils.UnpinProcessWorkingDirectoryFromInstallRoot()` at startup and inside Velopack fast callbacks (and sets safe external `WorkingDirectory` paths on spawned external processes via `FileUtils.ResolveSafeExternalWorkingDirectory`) so neither `Dart.exe` nor child processes hold open directory handles on `%LOCALAPPDATA%\Dart\current` during Velopack in-place upgrades. Right after helper dispatch, `VelopackApp.Build()...Run()` handles install/update/uninstall fast callbacks:
   - `OnAfterInstallFastCallback`: invokes `LegacyInstallMigrationService.CleanupLegacyInstallations(...)` (`Dart.Core.Services`) to silently uninstall legacy Electron NSIS (`0.9.x`) and Inno Setup (`1.0.x`) installs while preserving `%APPDATA%\Dart`, and immediately restores Desktop/Start Menu shortcuts if a legacy NSIS uninstaller removed them by path.
   - `OnBeforeUninstallFastCallback`: runs `LegacyInstallMigrationService.CleanupSystemArtifactsOnUninstall(...)` to stop running processes and remove `DartTunService` and `Dart-AutoStart`.
   - Lifecycle logs are written to `%APPDATA%\Dart\velopack-lifecycle.log` (rotated at 256 KB).
3. **Handoff Wait**: If `--wait-pid <pid>` is passed, waits up to 10 seconds for the previous process to exit.
4. **Single-Instance Enforcement**:
   - Uses Windows App SDK `AppInstance.FindOrRegisterForKey` scoped by `--data-dir` hash and captures cold-launch notification tabs (`_coldNotificationTab`).
   - Pairs with a cross-IL `MutexAcl` (`Local\DartNetworkControl_SingleInstance_Mutex`, allowing both current user SID and `Administrators`) so unelevated and elevated launches detect each other reliably.
   - Secondary launches grant foreground permission (`AllowSetForegroundWindow`), redirect activation to the primary instance (forwarding `--tab`), or signal a zero-polling kernel `EventWaitHandleAcl` (`Local\DartNetworkControl_ShowWindow_Event`, also permitting `InteractiveSid` wakeup across Over-the-Shoulder UAC) if WinAppSDK redirection times out.
5. **Notification Registration**: Calls `AppNotificationService.InitializeEarly(...)` only in the surviving unelevated primary instance (skipped when elevated or using `--data-dir`).

Version metadata (`AppConstants.AppVersion`) is generated at build time from `Directory.Build.props` (`DartBuildInfo.Version`) and normalized via `AppConstants.NormalizeVersionString` (stripping `+sha` build metadata, `v` prefixes, and trailing `.0` revisions).

### Residency, Memory & Power (`src/Dart.App/App.xaml.cs`, `MainWindow.xaml.cs`)

- **Low-Footprint GC**: `Dart.App.csproj` disables Server GC and VM retention and sets `<RuntimeHostConfigurationOption Include="System.GC.ConserveMemory" Value="5" />` (compatible with both CoreCLR and `PublishAot`).
- **Close-to-Tray & 20-Second Deep Sleep**:
  - Closing the window hides it (`SW_HIDE`) and pauses active view polling.
  - After 20 seconds hidden, `MainWindow.EnterDeepSleep()` clears `ContentFrame` cache and content **without destroying the `Window`** (preventing WinUI 3 `Application.Start()` exit and XAML teardown crashes), trims `AppStore`/`UwpLoopbackService`/`ConnectionSnapshotService` caches, and runs compacting GC + `SetProcessWorkingSetSize(-1, -1)`.
- **PowerManager Adaptation**: Subscribes to display, Energy Saver, and battery status changes so foreground visual updates pause while the display is off and background UI polling backs off on low battery / Energy Saver.
- **Clean Shutdown**: `QuitApplicationAsync()` and `WM_ENDSESSION` call `DartController.ShutdownAsync()` / `EmergencySessionEnd()` to restore the user's pre-Dart system proxy, terminate `fletch.exe` / elevated helper, and remove the tray icon.

## 3. Core Orchestration & Consistency (`DartController`)

`src/Dart.Core/Runtime/DartController.cs` is the sole composition root coordinating runtime engines (`RuntimeService`, `ConfigApplyTracker`, `RecoveryCoordinator`, `UpdateService`) and the five domain services under `src/Dart.Core/Services/`, exposing four UI-facing events (`StateChanged`, `TrafficUpdated`, `LogAdded`, `ToastRequested`):

- **Lane-Isolated Concurrency (`OperationCoordinator`)**: Separates serialized `CoreLifecycleLane` mutations from cancellable auxiliary probe/refresh lanes, tracking core generation numbers and per-subscription refresh tickets (`KeyedRefreshCancellationRegistry`) to discard superseded async work without blocking user interactions.
- **Live Consistency & Recovery (`ConfigApplyTracker`, `RecoveryCoordinator`, `RecoveryEvaluator`)**: Tracks applied vs. desired state (`Synced`, `SavedPendingStart`, `SavedNotApplied`, `RecoveryRequired`, `Unknown`) and evaluates pending transactions in `pending-transactions.json` (`TransactionJournal`) against on-disk snapshots and `bm1` backup manifests.
- **Startup Initialization (`InitializeOnStartupAsync`)**:
  - Heals stale crash-leftover system proxy settings (`SystemProxy.TryHealStaleProxyOnBootAsync`) without disturbing active owned or third-party proxy configurations.
  - Restores previous `.prev` Fletch binary or `fletch.fgd` GeoData backups automatically if an in-app update was interrupted mid-flight, then reconciles `pending-transactions.json` via `RecoveryCoordinator`.
  - Reconciles the Windows Task Scheduler auto-start entry (`AutoLaunchService.ReconcileOnBootAsync`), probes the bundled/installed Fletch binary version asynchronously, and applies any deferred UWP loopback exemptions queued before an elevated relaunch.
  - Auto-resumes the core when `Store.LastRunning` is true (unless TUN is enabled in an unelevated session, in which case the user clicks Start Core to authorize the elevated TUN helper without restarting).

## 4. Profile Parsing & Fletch Config Pipeline

1. **Import & Parsing (`src/Dart.Core/Parsers/`)**:
   - `SubscriptionService` fetches remote subscriptions (HTTP/HTTPS) and dispatches Clash YAML (`ClashYamlParser`), Base64 node lists, or raw share links (`ShareLinkParser`: `halo`, `vmess`, `vless` including Reality, `trojan`, `ss`, `hysteria2`/`hy2`, `tuic`, `anytls`, `socks5`, `http`/`https`, supporting both import and one-click share-link export).
   - `ClashYamlParser` uses a zero-DOM top-level `rules:` span slicer (`TryExtractSimpleTopLevelRules`) to bypass `YamlDotNet` events on 50k+ rule profiles and hydrates sections in two `Utf8JsonWriter` batches (retaining only `proxies`/`proxy-providers` for `RawProxy` while immediately disposing metadata JSON).
   - `ProxyProviderValidator` blocks path traversal and unsafe provider URLs, while `ProxyProtocolCatalog` centralizes protocol/cipher/HALO/Reality/dialer-proxy validation and rule-type lookups in the `Parsers` layer so `Converter` shares them acyclically.
   - `PolicyGroupNormalizer` validates group graphs, breaks circular references, preserves natural subscription member order, detects brand-named subscription main/fallback hubs, and infers routing modes.
   - `NodeRegionDetector` infers 2-letter region codes locally via static `FrozenDictionary.AlternateLookup<ReadOnlySpan<char>>` tables, first-token indexed multi-word aliases, and direct UTF-16 flag surrogate scans.
   - `LocalRulesEngine` validates structured local rules and logical rules (`AND`, `OR`, `NOT`).
2. **YAML Generation, Main Configuration Overlay, Local-Node Takeover & Pre-Start Validation (`CoreConfigBuilder`, `CoreConfigBuilder.MainConfig.cs`, `CoreManager`)**:
   - `CoreConfigBuilder` emits deterministic Fletch YAML directly via stack-only `ref struct YamlWriter(StringBuilder)` (zero `YamlDotNet` DOM) with `PlainRuleBodyChars` single-pass SIMD rule checks, hoisted pre-resolved target lookups, single-pass `BuildDnsSection`, and `TunAdapterService` `NetworkAddressChanged`-invalidated subnet caching. Chained nodes (`DialerProxy` / `dialer-proxy`) compile into cycle-free Fletch `type: relay` groups backed by isolated internal raw endpoints (`__dart_dial__*`), preserving privacy by dropping broken/cyclic chains instead of falling back to direct dialing. Selecting a **Local Node** activates **Local-Node Takeover** (routing all non-`DIRECT`/`REJECT` proxy traffic strictly through the selected local node), and users can also disable the active remote subscription (`ActiveSubId == null`) to run purely on Local Nodes (`CustomOnlyProfileId`). Output combines built-in groups (`🚀 Proxy`, `♻️ Auto`, `🧠 Smart`, `🛟 Fallback`), normalized user groups, private LAN bypass rules, DNS / Fake-IP settings, `Dart TUN` interface config (`smoltcp` pure userspace stack by default), unified 4-in-1 `fletch.fgd` GeoData path, and external controller with random 128-bit per-session `ClashApiSecret`.
   - `CoreConfigBuilder.MainConfig.cs` manages the persisted Main Configuration YAML (`AppSettings.MainConfigYaml`): default template generation, bidirectional GUI scalar synchronization, strict validation (rejecting prohibited keys and Dart-managed sections), listener topology key calculation for hot-reload vs. restart decisions, safe overlay merging into the emitted Fletch YAML, and secret harvesting for diagnostic redaction.
   - Before replacing a running core or starting fresh, `CoreManager` validates the generated YAML with `fletch.exe --check`.
3. **Fletch Smart v2 Telemetry Projection (`SmartSelectionEngine`)**:
   - Fletch Core natively owns Smart v2 automatic node selection, probing, hysteresis, failover, and state persistence across reloads. `SmartSelectionEngine` projects read-only kernel telemetry from `/proxies/{name}/smart` and `/smart/decisions` into calibrated 0–100 quality scores, supports explicit user Pin/Unpin via `/proxies/{name}/smart/pin`, and maintains a `NetworkAddressChanged`-invalidated physical network fingerprint cache without writing client-side state files or overriding kernel decisions.

## 5. Storage Schema v4 & Legacy Migration

Application data lives in `%APPDATA%\Dart` (case-normalized automatically from legacy lowercase `dart` folders by `FileUtils.ResolveAppDataDirectory`), or the path passed via `--data-dir`:

```text
%APPDATA%\Dart\
├─ config.json                   AppStore v4 index (settings incl. mainConfigYaml, metadata, active IDs; no inline payloads)
├─ config.json.bak               Previous valid index backup for automatic recovery
├─ config.json.migration.bak     Pre-migration snapshot preserved on schema upgrade
├─ pending-transactions.json     In-flight & recovery transaction journal (TransactionJournal)
├─ .pending-whats-new            Post-update What's New dialog marker
├─ profiles/<safeId>.json|.raw   Split subscription payloads & raw source YAML
├─ remote-rules/<safeId>.json    Split custom remote rule-set payloads
├─ profile-history/              GZip-compressed profile revision snapshots (ProfileHistoryStore)
├─ ui-crash.log                  Unhandled UI/AppDomain crash diagnostics
├─ velopack-lifecycle.log        Velopack install/update/uninstall & legacy migration log (256 KB rotation)
└─ runtime/
   └─ fletch/                    Active config.yaml, fletch.exe (if updated/copied), unified fletch.fgd
```

Key persistence guarantees:
- **Atomic Writes (`StorageHelpers.cs` / `FileUtils`)**: All index, payload, and state writes write to a unique sibling temp file, flush to disk (`Flush(flushToDisk: true)`), and replace via retry-backed `File.Move(..., overwrite: true)`.
- **Corruption Recovery, Atomic Build Snapshots & Lock-Free Scalars (`AppStore.cs`)**: `AppStore` falls back from `config.json` -> `config.json.bak` -> newest `config.json.corrupt-*` only when the primary index fails to load (never resurrecting old backups when a valid index intentionally contains 0 subscriptions), wraps mutators in rollback transactions, exposes high-frequency scalar reads via immutable `ScalarSettings` snapshots (`CurrentLanguage`, `CurrentTheme`, `CurrentClashMode`, etc.), and captures unified `StoreConfigBuildSnapshot` / `StoreDesiredInputsSnapshot` snapshots while pinning referenced payload files against premature orphan pruning.
- **Full-Store `bm1` Backup Verification & Unified `ActiveSub` Resolution (`BackupManifestVerifier.cs`, `AppStore.ResolveRestoredActiveSubId`)**: Backup export and import enforce symmetrical validation and a streaming 64 MB `BoundedWriteStream` limit; restores verify 6-section canonical `bm1` manifests (`settings`, `subscriptions`, `customNodes`, `localRules`, `customRuleSets`, `files`) and share a single `AppStore.ResolveRestoredActiveSubId` rule across `AppStore`, `BackupManifestVerifier`, `BackupService`, and `BackupRestoreService`—preserving explicitly deactivated subscriptions (`"activeSub": null`) across backup restore and restarts while maintaining `< 3.2.1` legacy backup compatibility.
- **Legacy Electron Compatibility**: Automatically migrates `schemaVersion < 4` configs, legacy `selected: { subId, nodeName }` objects, and inline subscription/rule payloads into split v4 files, and retires legacy client-side `smart-model-state.json` (Smart v2 state is owned and persisted natively by Fletch Core).
- **Serialization & Structural Fingerprinting (`FlexibleJsonConverters.cs`, `ModelValidationAndConverters.cs`, `ModelFingerprints.cs`)**: All JSON serialization uses AOT source-generated `DartJsonContext` (`CamelCase`, case-insensitive reads, flexible string/number/bool/list converters for heterogeneous Clash/Electron JSON), while `ModelFingerprints` provides canonical SHA-256 node/payload fingerprinting and profile update diffing shared acyclically by `Converter` and `Storage`.

## 6. Privilege Separation & On-Demand TUN Service (`DartTunService`)

Toggling TUN mode requires elevated privileges to create and configure the `Dart TUN` Wintun/sing-tun adapter, while elevating the entire WinUI 3 GUI breaks unpackaged Windows notifications, disrupts drag-and-drop, forces restarts, and can fail Wintun PnP initialization (`0xC00002F0`) under user-token elevation on some Windows 10/11 builds.

`src/Dart.Core/Runtime/ElevatedTunHelper.cs` (`ElevatedTunHelperServer` + `ElevatedTunHelperClient`) solves this with an on-demand `NT AUTHORITY\SYSTEM` (`LocalSystem`) Windows Service embedded directly inside `Dart.exe`:
1. **Protected Staging & Least-Privilege Install**: On first TUN authorization, `Dart.exe --install-tun-service --owner-sid <sid>` stages and pins `Dart.exe` and `fletch.exe` inside an admin-protected directory (`%ProgramFiles%\DartTunService\`, hardened directory ACL preventing non-admin tampering even when the user's app is installed under `%LOCALAPPDATA%` by Velopack) and registers `DartTunService` (`Dart TUN Helper Service`) as `SERVICE_DEMAND_START` with `"<ProtectedServiceExePath>" --tun-service --owner-sid "<sid>"`. Its Service DACL grants full control to `LocalSystem` and `Administrators`, and strictly `QUERY_CONFIG | QUERY_STATUS | START | STOP` (`CCLCRPWPRC`) to the installing user SID—eliminating repeated UAC prompts and app restarts on subsequent TUN toggles.
2. **Authenticated Named Pipe IPC & Privileged Reload**: The service exposes `DartTunService_<sidHash>` with a Named Pipe ACL restricted to the owner SID, `LocalSystem`, and `Administrators`. Every connected client is additionally verified via `RunAsClient` and `GetNamedPipeClientProcessId`. Under pinned service mode, `fletch.exe` is launched with `--disable-http-config-reload` so unprivileged local HTTP callers cannot trigger privileged config reloads; live config reloads flow instead over the owner-authenticated named pipe (`RELOAD <base64>`), where the service re-validates the config, syncs the protected work directory, and triggers reload over stdin (`--graceful-stdin`).
3. **Strict Request, No-Reparse & Process Containment**:
   - `START` and `RELOAD` strictly verify that `BinPath` matches the pinned/valid `fletch.exe` and `ConfigYamlPath` is an existing `.yaml` file inside the Fletch runtime directory.
   - Staging, config loading, and protected work-directory synchronization reject symlink/junction reparse points (`HasReparsePointInPath`) and open regular files via `Win32Native.TryOpenRegularFileNoReparse` (`FILE_FLAG_OPEN_REPARSE_POINT`, `GetFileInformationByHandle`, and `GetFinalPathNameByHandleW`) to prevent TOCTOU symlink-swap attacks against the `LocalSystem` service.
   - `fletch.exe` runs inside a Win32 Job Object (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`) and is torn down immediately if the GUI disconnects, exits, or crashes.
   - `TunAdapterService.ComputeDeterministicWintunGuid` mirrors sing-tun's deterministic `MD5("wintun" + name)` GUID for clean `Dart TUN` adapter detection and cleanup.
   - The service auto-stops cleanly (`SERVICE_STOPPED`) a few seconds after the GUI disconnects so no idle background daemon lingers.
4. **Fallback Helper Mode**: `--tun-helper` (per-session elevated child process with a one-time 256-bit auth token file deleted on read and parent-PID watchdog) remains supported for direct/test invocation.

## 7. Seamless Updates & Legacy Install Migration

- **Velopack Updates (`src/Dart.App/Services/AppLifecycleServices.cs` — `AppUpdaterService`, `VelopackLifecycle`)**:
  - For Velopack-installed builds, checks GitHub Releases (`releases.win.json`), downloads delta or full `.nupkg` updates with progress reporting, and schedules wizard-free installation via `WaitExitThenApplyUpdates(silent: true, restart: true)`.
  - `ProxyAwareVelopackDownloader` routes update requests through Dart's active local proxy when running and transparently falls back to direct connections, writing downloads atomically via `.vpkpart` temporary files with a 512 MB safety cap.
  - Portable/dev builds (or releases predating Velopack metadata) fall back cleanly to `UpdateService.CheckAppUpdateAsync`.
- **Legacy Migration (`src/Dart.Core/Services/LegacyInstallMigrationService.cs`)**:
  - Detects and silently uninstalls legacy Electron NSIS (`0.9.x`, synchronous `/S _?=<dir>`) and Inno Setup (`1.0.x`, `/VERYSILENT`) entries across HKCU/HKLM while preserving `%APPDATA%\Dart`, strictly excluding Velopack's own uninstall entry, Google Dart SDK, and `msiexec`.

## 8. Direct Win32 / Native COM Integration & Security Boundaries

- **System Proxy (`SystemProxyService`)**: Reads/writes `HKCU\Software\Microsoft\Windows\CurrentVersion\Internet Settings` and notifies WinINet (`InternetSetOptionW`). Captures a pre-Dart registry snapshot before enabling `127.0.0.1:<MixedPort>` so stopping Dart or recovering after a crash restores the user's original proxy settings without clobbering third-party proxy changes.
- **AOT-Safe Native COM (`Win32Native.cs`)**:
  - `TaskSchedulerCom`: Calls Windows Task Scheduler 2.0 (`taskschd.dll`, `ITaskService`/`ITaskFolder`/`IRegisteredTask`) directly via verified COM vtable slots—eliminating `schtasks.exe` child processes and temp XML files on standard query/register/update/delete paths (falling back to elevated `schtasks.exe` only when modifying legacy elevated tasks).
  - `ShellFileDialogCom`: Calls `IFileOpenDialog`/`IFileSaveDialog` + `IShellItem` COM vtables directly on an STA thread, replacing legacy `comdlg32.dll` pickers with modern Explorer dialogs, Per-Monitor V2 DPI scaling, arbitrary path lengths, and standard/elevated session compatibility.
- **System Services (`WindowsSystemServices.cs`)**: Direct P/Invoke integration for UWP Loopback Exemptions (`FirewallAPI.dll` `NetworkIsolationGetAppContainerConfig` / `SetAppContainerConfig` without spawning `CheckNetIsolation.exe`, plus deferred admin apply), `Dart-AutoStart` Task Scheduler reconciliation, TUN adapter lifecycle (with `NetworkAddressChanged`-invalidated subnet caching), and local process discovery.
- **Asset Verification (`StorageHelpers.cs`, `UpdateService.cs`)**: Downloaded cores, app updates, and GeoData are verified against GitHub release SHA-256 digests, PE (`MZ`/`PE\0\0`) executable headers, and unified Fletch GeoData (`fletch.fgd`) integrity checks before replacing active files.
- **Route Inspection & Redaction (`ToolboxService.cs`)**: Offline route inspection uses a cached `CompiledRuleIndex` (`O(1)` exact domain, `O(labels)` suffix dot-walk, bitwise IPv4/IPv6 CIDR arrays, IP-target domain skipping), and exported diagnostic support bundles redact subscription URLs, `halo://` credentials, passwords/UUIDs, and local API secrets using a SIMD `SearchValues<string>` `SecretMatcher` before writing to disk.
