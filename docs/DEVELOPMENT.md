# Development Guide

This guide covers environment setup, building, debugging, testing, packaging, and contribution conventions for **Dart Network Control** (`.NET 11` + `WinUI 3`).

## 1. Prerequisites

| Tool / SDK | Requirement | Purpose |
| --- | --- | --- |
| Windows | Windows 10 (19041+) or Windows 11 (`x64` / `ARM64`) | Required for WinUI 3 / Windows App SDK & Win32 P/Invoke |
| .NET SDK | `.NET 11` (`11.0.100+`, pinned in `global.json` with `rollForward: latestFeature`) | Compiling `Dart.Core`, `Dart.App`, and `Dart.Tests` |
| PowerShell 7 | PowerShell 7.0+ (`pwsh`) | Required by `#Requires -Version 7.0` across all `scripts/*.ps1` |
| Velopack CLI (`vpk`) | Pinned in `dotnet-tools.json` (`1.2.161`, restored via `dotnet tool restore`) | Installer & delta patch packaging (`Dart-win-x64-Setup.exe`, `Dart-win-x64-nocore-Setup.exe`, `.nupkg`, `releases.win-x64*.json`) |
| VS 2022/2026 C++ Build Tools | MSVC `link.exe` + Windows SDK | Required for default NativeAOT release publishing (`-p:EnableNativeAot=true`; optional when using `-CoreClr`) |

Core NuGet dependencies (managed in project files and monitored by `.github/dependabot.yml`):
- `Dart.Core`: `YamlDotNet` (`18.1.1`); exposes internal APIs to `Dart.Tests` via `<InternalsVisibleTo Include="Dart.Tests" />`
- `Dart.App`: `Microsoft.WindowsAppSDK.WinUI` (`2.7.0`), `Microsoft.Windows.SDK.BuildTools` (`10.0.26100.9457`), `Velopack` (`1.2.161`)
- `Dart.Tests`: `Microsoft.NET.Test.Sdk` (`18.13.0`), `xunit.v3` (`4.0.4`), `xunit.runner.visualstudio` (`4.0.2`)

## 2. Solution Layout

```text
Dart.sln
├─ Directory.Build.props           Shared version (3.2.2), LangVersion=latest, Nullable, Deterministic
├─ global.json                     Pins .NET 11 SDK
├─ dotnet-tools.json               Pins local Velopack CLI (`vpk` 1.2.161)
├─ src/Dart.Core/                  AOT-compatible core library (zero UI dependencies)
├─ src/Dart.App/                   Unpackaged self-contained WinUI 3 (x64 / ARM64) desktop application
├─ tests/Dart.Tests/               xUnit unit & Fletch live-validation test suite
├─ scripts/
│  ├─ fetch-core.ps1               Downloads & SHA-256-verifies Fletch + unified 4-in-1 fletch.fgd GeoData into bin/
│  ├─ build-fgd.ps1                Downloads or compiles unified 4-in-1 fletch.fgd GeoData into bin/fletch/
│  ├─ run-ui-selftest.ps1          Runs isolated WinUI 3 lifecycle, theme, i18n & 400-log perf self-test
│  ├─ build-installer.ps1          Publishes win-x64 / win-arm64 portable ZIPs (full + no-core) & Velopack installer/delta packages into release/
│  └─ release-metadata.ps1         Emits release/sbom.win-<arch>.cdx.json (CycloneDX 1.5) and SHA256SUMS.txt
└─ build/
   ├─ icon.ico                     Application & installer icon
   └─ icon-source.png              Source icon artwork
```

## 3. Local Build, Run & Debugging

### Initial Setup

```powershell
# 1. Fetch verified Fletch binary and unified fletch.fgd GeoData into ./bin/fletch
./scripts/fetch-core.ps1

# 2. Restore and build (Debug or Release)
dotnet restore Dart.sln
dotnet build Dart.sln -c Debug
```

### Running from CLI

```powershell
# Normal launch (uses %APPDATA%\Dart)
dotnet run --project src/Dart.App/Dart.App.csproj -c Debug

# Isolated development launch (recommended so dev runs do not touch real user profiles)
dotnet run --project src/Dart.App/Dart.App.csproj -c Debug -- --data-dir ./.dev-data --tab dashboard
```

### Supported CLI Arguments (`src/Dart.App/Program.cs`)

| Argument | Behavior |
| --- | --- |
| `--data-dir <path>` | Uses a custom data directory instead of `%APPDATA%\Dart`; scopes single-instance mutex/event to that directory and skips unpackaged `AppNotificationManager` registration |
| `--tab <key>` | Opens directly to a specific workspace tab (`dashboard`, `nodes`, `groups`, `subs`, `rules`, `conns`, `dns`, `logs`, `tools`, `settings`) |
| `--hidden` | Starts minimized to the system tray (used by Windows login auto-start when `SilentStart` is enabled) |
| `--wait-pid <pid>` | Waits up to 10 seconds for a previous Dart process to exit during an elevated handoff (`AdminService.LaunchElevatedHandoff`) |
| `--tun-service ...` | Internal `LocalSystem` Windows Service (`DartTunService`) entry point embedded in `Dart.exe` (managed by SCM; not for manual use) |
| `--install-tun-service` / `--uninstall-tun-service` | Installs (with least-privilege user SID DACL) or removes the on-demand `DartTunService` Windows Service |
| `--tun-helper ...` | Internal fallback headless elevated child-process entry point (one-time token auth; not for manual use) |
| `--ui-selftest [report.json]` | Runs isolated automated WinUI 3 UI self-test (9-page / 10-route lifecycle, RawProfileEditor 2D scroll & multiline checks, BackStack, theme & language hot-switching, 400-log performance & windowing, Deep Sleep/restore) and writes a JSON report |

### IDE Debugging

- **VS Code**: `.vscode/launch.json` and `.vscode/tasks.json` provide a preconfigured `Debug Dart (WinUI 3)` (`coreclr`) launch target that runs `dotnet build src/Dart.App/Dart.App.csproj -c Debug` and launches `Dart.exe`.
- **Visual Studio**: Open `Dart.sln`, select `Debug | x64`, and run the `Dart.App (Unpackaged)` profile from `src/Dart.App/Properties/launchSettings.json`.

## 4. Testing

```powershell
# Ensure ./bin/fletch/fletch.exe and fletch.fgd exist first
./scripts/fetch-core.ps1

# Run full unit test suite
dotnet test --project tests/Dart.Tests/Dart.Tests.csproj -c Release -p:Platform=x64

# Run isolated WinUI 3 UI self-test (lifecycle, theme, i18n, 400-log perf)
./scripts/run-ui-selftest.ps1
```

Test suites in `tests/Dart.Tests/`:
- **`AppVersionTests.cs`**: Dynamic assembly version resolution (`AppConstants.AppVersion`) and `NormalizeVersionString` stripping of `+sha` metadata, `v` prefixes, and trailing `.0` revisions.
- **`LegacyMigrationTests.cs`**: `LegacyInstallMigrationService` command-line parsing, Inno vs. NSIS detection, registry uninstall matching (excluding Velopack's own entry, Google Dart SDK, and `msiexec`), silent uninstall argument formatting, and Velopack install-root CWD unpinning (`FileUtils.IsPathInsideInstallRoot` / `UnpinProcessWorkingDirectoryFromInstallRoot`).
- **`UiLogicAndRegressionTests.cs`**: `LogWindowPlanner` tail-windowing & O(shift) ring-buffer rotation plans, `CoreManager` 400-log cap/throughput bounds, bilingual `ReleaseNotesCatalog` What's New resolution, `I18n` zh/en catalog completeness & formatters, and AOT JSON round-trip for `UiSelfTestReport`.
- **`ParsersAndConverterTests.cs`**: Share-link import/export (`halo`, `vmess`, `vless` including Reality, `trojan`, `ss`, `hysteria2`/`hy2`, `tuic`, `anytls`, `socks5`, `http`/`https`), region detection, policy group cycle-breaking/normalization, proxy-provider security validation, local rules engine, YAML scalar/schema edge cases, and **real `fletch.exe --check` + live API validation** across TUN / DNS / routing-mode permutations.
- **`StoreAndSmartEngineTests.cs`**: `AppStore` v4 transactional rollback & split-payload persistence, atomic snapshot payload protection, unified `ResolveRestoredActiveSubId` deactivated-subscription & legacy backup semantics, backup/double-corrupt recovery & null sanitization, legacy Electron config & schema v0 migration, `ProfileHistoryStore` & `BackupService` 64 MB symmetrical round-trips, `SmartSelectionEngine` hysteresis / outage suppression / persistence, update tag comparison & secret redaction, `ElevatedTunHelper` / `DartTunService` (CLI switch detection, DACL SDDL, protected directory ACL & binary pinning, request path validation, deterministic Wintun GUIDs, Named Pipe identity verification), native `UwpLoopback` SID marshalling & `FirewallAPI` query, `TaskSchedulerCom` round-trips, `ShellFileDialogCom` probes, stalled-body timeout & empty Clash rule-set handling, and crash/TUN diagnostics.
- **`ModernizationAndCoordinatorTests.cs`**: Strict one-way acyclic `Dart.Core` directory/namespace layering enforcement (`DartCore_DirectoryAndNamespaceLayering_EnforcesStrictOneWayAcyclicDependencies`), `OperationCoordinator` lane cancellation/supersession, `BackupManifestVerifier` (`bm1`) canonical determinism, and `RecoveryEvaluator` decision matrices.
- **`FletchKernelIntegrationTests.cs`**: End-to-end live `fletch.exe` kernel lifecycle, native JSON logs, Smart failover & dial feedback, staged hot reload, split-horizon private DNS, and independent SHA-256 core updater verification.
- **`BugAuditRegressionTests.cs` & `ComprehensiveAuditRegressionTests.cs`**: Targeted regression and cross-feature end-to-end coverage for Named Pipe ACLs, YAML escaping & merge-key safety, DNS `MatchSpecificity` precedence, local-node takeover & brand-named hub detection, deactivated-subscription backup/restore/refresh/restart matrices, startup/runtime recovery reconciliation, loopback HTTP 403 UA/route recovery, delay cache epoch isolation, and AOT serialization boundaries.
- **`HotPathBenchmarkTests.cs`**: Deterministic 7-workload hot-path benchmark covering 50k-rule Clash YAML parsing, `CoreConfigBuilder.Build`, 40k region/pseudo-node evaluations, 20k local rules & share links, 128 KB secret redaction, 50k-rule route inspection, and 1,500-connection analytics + Smart selection (`DART_BENCH_OUT` JSON export).

> **Note**: Tests that invoke `fletch.exe --check` require `bin/fletch/fletch.exe` and `bin/fletch/fletch.fgd` to be present (fetched by `./scripts/fetch-core.ps1`). When running tests in a clean checkout without bundled binaries, run `./scripts/fetch-core.ps1` beforehand.

## 5. Packaging & Release Pipeline

### Local Packaging (`scripts/build-installer.ps1`)

```powershell
# Default NativeAOT build (auto-detects host arch; pass -Arch x64 or -Arch arm64 to target explicitly)
./scripts/build-installer.ps1
./scripts/build-installer.ps1 -Arch arm64

# Local Velopack build without downloading prior GitHub releases for delta generation
./scripts/build-installer.ps1 -SkipDeltaDownload

# Portable ZIP only
./scripts/build-installer.ps1 -PortableOnly

# Fallback CoreCLR build (when MSVC C++ Desktop Build Tools are unavailable)
./scripts/build-installer.ps1 -CoreClr

# Override version, pass GitHub token for delta fetch, and skip redundant tests/core fetch (run in PowerShell 7 / pwsh)
./scripts/build-installer.ps1 -Version 3.2.2 -SkipTests -SkipFetchCore -GitHubToken $env:GITHUB_TOKEN
```

Outputs generated in `release/` (ignored by Git):
- `Dart-win-x64-Setup.exe` / `Dart-win-arm64-Setup.exe` *(Velopack wizard-free installers for `win-x64` / `win-arm64` channels with bundled Fletch & GeoData)*
- `Dart-win-x64-nocore-Setup.exe` / `Dart-win-arm64-nocore-Setup.exe` *(Velopack wizard-free installers for `win-x64-nocore` / `win-arm64-nocore` channels without pre-bundled core/GeoData)*
- `Dart-<version>-win-x64-full.nupkg`, `Dart-<version>-win-x64-nocore-full.nupkg`, `Dart-<version>-win-arm64-full.nupkg`, `Dart-<version>-win-arm64-nocore-full.nupkg` and matching `-delta.nupkg` *(when a prior Velopack release exists on GitHub)*
- `releases.win-x64.json` / `RELEASES-win-x64`, `releases.win-x64-nocore.json` / `RELEASES-win-x64-nocore`, `releases.win-arm64.json` / `RELEASES-win-arm64`, and `releases.win-arm64-nocore.json` / `RELEASES-win-arm64-nocore` *(Velopack update feed metadata)*
- `Dart.Portable.<version>.win-x64.zip` / `Dart.Portable.<version>.win-arm64.zip` *(self-contained portable archives with bundled Fletch & GeoData)*
- `Dart.Portable.<version>.win-x64-nocore.zip` / `Dart.Portable.<version>.win-arm64-nocore.zip` *(self-contained portable archives without pre-bundled core/GeoData)*
- `sbom.win-x64.cdx.json` / `sbom.win-arm64.cdx.json` *(CycloneDX 1.5 SBOMs generated from `bin/manifest.json`)*
- `SHA256SUMS.txt` *(unified checksum list covering all published architectures in GitHub Releases)*

Note that `build-installer.ps1` bundles only whitelisted files from `bin/` (`manifest.json` and `fletch/{fletch.exe, fletch.fgd}`), excluding stray local binaries and `cache.db`.

For Velopack installs, `VelopackLifecycle` + `LegacyInstallMigrationService` automatically uninstall legacy Electron/NSIS (`0.9.x`) and Inno Setup (`1.0.x`) installations on first install while preserving `%APPDATA%\Dart` (and restoring shortcuts if NSIS removed them), and clean up `DartTunService` and `Dart-AutoStart` on uninstall.

### CI / GitHub Actions

- **`.github/workflows/ci.yml`**: Runs on pushes to `main` and `CW` and on pull requests across `windows-2025` (`x64`) and `windows-11-arm` (`arm64`): `build-and-test` runs `.NET 11` restore, Release build, xUnit suite, and `./scripts/run-ui-selftest.ps1 -NoBuild -Arch <arch>`; `native-aot-verify` publishes with `-p:EnableNativeAot=true` and runs `./scripts/run-ui-selftest.ps1 -ExePath publish/aot/Dart.exe`.
- **`.github/workflows/release.yml`**: Runs via manual `workflow_dispatch` (optional `fletch_version`, `tag`, `draft`, `prerelease`, `publish`) across `windows-2025` (`x64`) and `windows-11-arm` (`arm64`). Restores `vpk` via `dotnet tool restore`, runs `./scripts/build-installer.ps1 -Version $ver -Arch <arch> -NativeAot -SkipTests -SkipFetchCore -GitHubToken $env:GH_TOKEN` to build NativeAOT portable ZIPs, Velopack installer/delta packages, and per-arch SBOMs, runs `./scripts/run-ui-selftest.ps1 -ExePath publish/Dart/Dart.exe` to gate each release binary, then merges both architectures' outputs, regenerates a unified `SHA256SUMS.txt`, and publishes all `release/*` assets to GitHub Releases.

## 6. Coding & Repository Conventions

1. **AOT & Trimming Safety (`IsAotCompatible = true`)**:
   - Never use reflection-based `JsonSerializer.Serialize/Deserialize` calls without `DartJsonContext` (`src/Dart.Core/Serialization/FlexibleJsonConverters.cs`). Whenever adding or modifying a persisted or HTTP DTO, register a `[JsonSerializable(typeof(...))]` entry on `DartJsonContext`.
   - Use `[GeneratedRegex(...)]` source-generated regular expressions instead of runtime-compiled regexes where possible.
   - Avoid reflection-based XAML `{Binding}` in `Dart.App`.
2. **UI & Core Separation**:
   - Keep `Dart.Core` completely free of WinUI 3 / XAML dependencies so it remains unit-testable and reusable across `Dart.App` and headless `--tun-helper` invocations.
   - See [DESIGN.md](DESIGN.md) for theme, contrast, accessibility, deep-sleep, and power-management rules.
3. **Localization**:
   - Add both `zh` and `en` entries in `src/Dart.Core/Localization/I18n.cs` for every user-facing label, dialog, and error message.
4. **Line Endings & Git Hygiene**:
   - `.gitattributes` enforces LF (`eol=lf`) for text files. Keep `.cs`, `.xaml`, `.ps1`, `.md`, and `.json` files UTF-8 without BOM.
   - Never commit `bin/fletch/`, `publish/`, `release/`, `backups/`, `*.pdf`, or project `bin/`/`obj/` outputs (configured in `.gitignore`).
