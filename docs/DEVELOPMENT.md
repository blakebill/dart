# Development Guide

This guide covers environment setup, building, debugging, testing, packaging, and contribution conventions for **Dart Network Control** (`.NET 10` + `WinUI 3`).

## 1. Prerequisites

| Tool / SDK | Requirement | Purpose |
| --- | --- | --- |
| Windows | Windows 10 (19041+) or Windows 11 (`x64`) | Required for WinUI 3 / Windows App SDK & Win32 P/Invoke |
| .NET SDK | `.NET 10` (`10.0.100+`, pinned in `global.json` with `rollForward: latestFeature`) | Compiling `Dart.Core`, `Dart.App`, and `Dart.Tests` |
| PowerShell | Windows PowerShell 5.1+ or PowerShell 7 (`pwsh`) | Running `scripts/*.ps1` |
| Velopack CLI (`vpk`) | Pinned in `dotnet-tools.json` (`1.2.161`, restored via `dotnet tool restore`) | Installer & delta patch packaging (`Dart-win-Setup.exe`, `.nupkg`, `releases.win.json`) |
| VS 2022/2026 C++ Build Tools | MSVC `link.exe` + Windows SDK | Required for default NativeAOT release publishing (`-p:EnableNativeAot=true`; optional when using `-CoreClr`) |

Core NuGet dependencies (managed in project files and monitored by `.github/dependabot.yml`):
- `Dart.Core`: `YamlDotNet` (`16.3.0`); exposes internal APIs to `Dart.Tests` via `<InternalsVisibleTo Include="Dart.Tests" />`
- `Dart.App`: `Microsoft.WindowsAppSDK` (`1.7.250310001`), `Microsoft.Windows.SDK.BuildTools` (`10.0.26100.1742`), `Velopack` (`1.2.161`)
- `Dart.Tests`: `Microsoft.NET.Test.Sdk`, `xunit`, `xunit.runner.visualstudio`

## 2. Solution Layout

```text
Dart.sln
├─ Directory.Build.props           Shared version (1.1.0), LangVersion=latest, Nullable, Deterministic
├─ global.json                     Pins .NET 10 SDK
├─ dotnet-tools.json               Pins local Velopack CLI (`vpk` 1.2.161)
├─ src/Dart.Core/                  AOT-compatible core library (zero UI dependencies)
├─ src/Dart.App/                   Unpackaged self-contained WinUI 3 x64 desktop application
├─ tests/Dart.Tests/               xUnit unit & Mihomo live-validation test suite
├─ scripts/
│  ├─ fetch-core.ps1               Downloads & SHA-256-verifies Mihomo + MetaCubeX GeoData into bin/
│  ├─ run-ui-selftest.ps1          Runs isolated WinUI 3 lifecycle, theme, i18n & 400-log perf self-test
│  ├─ build-installer.ps1          Publishes win-x64 portable ZIPs (full + no-core) & Velopack installer/delta packages into release/
│  └─ release-metadata.ps1         Emits release/sbom.cdx.json (CycloneDX 1.5) and SHA256SUMS.txt
└─ build/
   ├─ icon.ico                     Application & installer icon
   └─ icon-source.png              Source icon artwork
```

## 3. Local Build, Run & Debugging

### Initial Setup

```powershell
# 1. Fetch verified Mihomo binary and GeoData into ./bin/mihomo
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
| `--tab <key>` | Opens directly to a specific workspace tab (`dashboard`, `nodes`, `subs`, `rules`, `conns`, `logs`, `tools`, `settings`) |
| `--hidden` | Starts minimized to the system tray (used by Windows login auto-start when `SilentStart` is enabled) |
| `--wait-pid <pid>` | Waits up to 10 seconds for a previous Dart process to exit during an elevated handoff (`AdminService.LaunchElevatedHandoff`) |
| `--tun-service ...` | Internal `LocalSystem` Windows Service (`DartTunService`) entry point embedded in `Dart.exe` (managed by SCM; not for manual use) |
| `--install-tun-service` / `--uninstall-tun-service` | Installs (with least-privilege user SID DACL) or removes the on-demand `DartTunService` Windows Service |
| `--tun-helper ...` | Internal fallback headless elevated child-process entry point (one-time token auth; not for manual use) |
| `--ui-selftest [report.json]` | Runs isolated automated WinUI 3 UI self-test (8-page lifecycle, BackStack, theme & language hot-switching, 400-log performance & windowing, Deep Sleep/restore) and writes a JSON report |

### IDE Debugging

- **VS Code**: `.vscode/launch.json` and `.vscode/tasks.json` provide a preconfigured `Debug Dart (WinUI 3)` (`coreclr`) launch target that runs `dotnet build src/Dart.App/Dart.App.csproj -c Debug` and launches `Dart.exe`.
- **Visual Studio**: Open `Dart.sln`, select `Debug | x64`, and run the `Dart.App (Unpackaged)` profile from `src/Dart.App/Properties/launchSettings.json`.

## 4. Testing

```powershell
# Ensure ./bin/mihomo/mihomo.exe and GeoData exist first
./scripts/fetch-core.ps1

# Run full unit test suite
dotnet test tests/Dart.Tests/Dart.Tests.csproj -c Release -p:Platform=x64

# Run isolated WinUI 3 UI self-test (lifecycle, theme, i18n, 400-log perf)
./scripts/run-ui-selftest.ps1
```

Test suites in `tests/Dart.Tests/`:
- **`AppVersionTests.cs`**: Dynamic assembly version resolution (`AppConstants.AppVersion`) and `NormalizeVersionString` stripping of `+sha` metadata, `v` prefixes, and trailing `.0` revisions.
- **`LegacyMigrationTests.cs`**: `LegacyInstallMigrationService` command-line parsing, Inno vs. NSIS detection, registry uninstall matching (excluding Velopack's own entry, Google Dart SDK, and `msiexec`), and silent uninstall argument formatting.
- **`UiLogicAndRegressionTests.cs`**: `LogWindowPlanner` tail-windowing & O(shift) ring-buffer rotation plans, `CoreManager` 400-log cap/throughput bounds, `I18n` zh/en catalog completeness & formatters, and AOT JSON round-trip for `UiSelfTestReport`.
- **`ParsersAndConverterTests.cs`**: Share-link parsing (`vmess`, `vless`, `trojan`, `ss`, `hysteria2`/`hy2`, `tuic`, `anytls`), region detection, policy group cycle-breaking/normalization, proxy-provider security validation, local rules engine, YAML scalar/schema edge cases, and **real `mihomo.exe -t` + live API validation** across TUN / DNS / routing-mode permutations.
- **`StoreAndSmartEngineTests.cs`**: `AppStore` v4 split-payload persistence, backup/double-corrupt recovery & null sanitization, legacy Electron config & schema v0 migration, `ProfileHistoryStore` & `BackupService` round-trips, `SmartSelectionEngine` hysteresis / outage suppression / persistence, update tag comparison & secret redaction, `ElevatedTunHelper` / `DartTunService` (CLI switch detection, DACL SDDL, protected directory ACL & binary pinning, request path validation, deterministic Wintun GUIDs, Named Pipe identity verification), native `UwpLoopback` SID marshalling & `FirewallAPI` query, `TaskSchedulerCom` round-trips, `ShellFileDialogCom` probes, stalled-body timeout & empty Clash rule-set handling, and crash/TUN diagnostics.

> **Note**: Tests that invoke `mihomo.exe -t` require `bin/mihomo/mihomo.exe`, `geoip.dat`, `geosite.dat`, and `country.mmdb` to be present (fetched by `./scripts/fetch-core.ps1`). When running tests in a clean checkout without bundled binaries, run `./scripts/fetch-core.ps1` beforehand.

## 5. Packaging & Release Pipeline

### Local Packaging (`scripts/build-installer.ps1`)

```powershell
# Default NativeAOT build: fetch core (if missing) + tests + NativeAOT win-x64 publish + portable ZIPs + Velopack installer & delta packages + SBOM/checksums
./scripts/build-installer.ps1

# Local Velopack build without downloading prior GitHub releases for delta generation
./scripts/build-installer.ps1 -SkipDeltaDownload

# Portable ZIP only
./scripts/build-installer.ps1 -PortableOnly

# Fallback CoreCLR build (when MSVC C++ Desktop Build Tools are unavailable)
./scripts/build-installer.ps1 -CoreClr

# Override version, pass GitHub token for delta fetch, and skip redundant tests/core fetch
./scripts/build-installer.ps1 -Version 1.1.0 -SkipTests -SkipFetchCore -GitHubToken $env:GITHUB_TOKEN
```

Outputs generated in `release/` (ignored by Git):
- `Dart-win-Setup.exe` *(Velopack wizard-free installer with bundled Mihomo & GeoData)*
- `Dart-<version>-full.nupkg` and `Dart-<version>-delta.nupkg` *(when a prior Velopack release exists on GitHub)*
- `releases.win.json` and `RELEASES` *(Velopack update feed metadata)*
- `Dart.Portable.<version>.win-x64.zip` *(self-contained portable archive with bundled Mihomo & GeoData)*
- `Dart.Portable.<version>.win-x64-nocore.zip` *(self-contained portable archive without pre-bundled core/GeoData)*
- `sbom.cdx.json` *(CycloneDX 1.5 SBOM generated from `bin/manifest.json`)*
- `SHA256SUMS.txt`

Note that `build-installer.ps1` bundles only whitelisted files from `bin/` (`manifest.json` and `mihomo/{mihomo.exe, geoip.dat, geosite.dat, country.mmdb, ASN.mmdb, geodata-meta.json}`), excluding stray local binaries and `cache.db`.

For Velopack installs, `VelopackLifecycle` + `LegacyInstallMigrationService` automatically uninstall legacy Electron/NSIS (`0.9.x`) and Inno Setup (`1.0.x`) installations on first install while preserving `%APPDATA%\Dart` (and restoring shortcuts if NSIS removed them), and clean up `DartTunService` and `Dart-AutoStart` on uninstall.

### CI / GitHub Actions

- **`.github/workflows/ci.yml`**: Runs on pushes to `main` and `CW` and on pull requests (`windows-2025`): `build-and-test` runs `.NET 10` restore, Release x64 build, xUnit suite, and `./scripts/run-ui-selftest.ps1 -NoBuild`; `native-aot-verify` publishes with `-p:EnableNativeAot=true` and runs `./scripts/run-ui-selftest.ps1 -ExePath publish/aot/Dart.exe`.
- **`.github/workflows/release.yml`**: Runs on `v*` tags or manual `workflow_dispatch` (optional `mihomo_version`, `tag`, `prerelease`, `publish`). Restores `vpk` via `dotnet tool restore`, runs `./scripts/build-installer.ps1 -Version $ver -NativeAot -SkipTests -SkipFetchCore -GitHubToken $env:GH_TOKEN` to build NativeAOT portable ZIPs, Velopack installer/delta packages, SBOM, and `SHA256SUMS.txt`, runs `./scripts/run-ui-selftest.ps1 -ExePath publish/Dart/Dart.exe` to gate the release binary, and publishes all `release/*` assets to GitHub Releases.

## 6. Coding & Repository Conventions

1. **AOT & Trimming Safety (`IsAotCompatible = true`)**:
   - Never use reflection-based `JsonSerializer.Serialize/Deserialize` calls without `DartJsonContext` (`src/Dart.Core/Serialization/DartJsonContext.cs`). Whenever adding or modifying a persisted or HTTP DTO, register a `[JsonSerializable(typeof(...))]` entry on `DartJsonContext`.
   - Use `[GeneratedRegex(...)]` source-generated regular expressions instead of runtime-compiled regexes where possible.
   - Avoid reflection-based XAML `{Binding}` in `Dart.App`.
2. **UI & Core Separation**:
   - Keep `Dart.Core` completely free of WinUI 3 / XAML dependencies so it remains unit-testable and reusable across `Dart.App` and headless `--tun-helper` invocations.
   - See [DESIGN.md](DESIGN.md) for theme, contrast, accessibility, deep-sleep, and power-management rules.
3. **Localization**:
   - Add both `zh` and `en` entries in `src/Dart.Core/Localization/I18n.cs` for every user-facing label, dialog, and error message.
4. **Line Endings & Git Hygiene**:
   - `.gitattributes` enforces LF (`eol=lf`) for text files. Keep `.cs`, `.xaml`, `.ps1`, `.md`, and `.json` files UTF-8 without BOM.
   - Never commit `bin/mihomo/`, `publish/`, `release/`, `backups/`, `*.pdf`, or project `bin/`/`obj/` outputs (configured in `.gitignore`).
