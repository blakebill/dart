# Dart Network Control

Dart is a native Windows 11 desktop proxy client built with **C# (.NET 10, NativeAOT-ready)**, **WinUI 3 (Windows App SDK)**, and **Mihomo**. It provides a genuine Windows 11 Mica & Fluent interface for profile management, routing, live traffic inspection, TUN, system proxy control, and adaptive Smart node selection.

This is an independent project and is not affiliated with or endorsed by Mihomo or Zashboard.

## Highlights

- **Native Windows 11 WinUI 3 + Mica shell** with Per-Monitor V2 cross-DPI reflow, close-to-tray residency, 20-second deep-sleep UI visual-tree release, and `PowerManager` throttling for minimal background RAM and CPU footprint.
- **Direct Win32 & AOT-safe native COM integration** (`wininet.dll`, `FirewallAPI.dll`, `iphlpapi.dll`, `advapi32.dll`, `taskschd.dll`, `IFileOpenDialog`/`IFileSaveDialog`, and on-demand `LocalSystem` `DartTunService` staged in `%ProgramFiles%\DartTunService` for zero-restart, zero-repeat-UAC TUN) without fragile shell scripts.
- **Seamless Velopack updates** with automatic delta patching, proxy-aware downloads (with direct fallback), and automatic legacy Electron/NSIS & Inno Setup migration preserving `%APPDATA%\Dart`.
- Run either the official Mihomo release or the Dart customized Mihomo build (`blakebill/mihomo`).
- Import Clash YAML, Base64 subscriptions, share links (`vmess`, `vless`, `trojan`, `ss`, `hysteria2`/`hy2`, `tuic`, `anytls`), and native `proxy-providers`.
- Generate and validate Mihomo YAML (`-t`) before starting the core.
- Choose **Manual**, **Auto**, **Fallback**, or **Smart** node selection (EWMA + Welford variance + dual-probe blending + Page-Hinkley route-change consensus + multi-signal dial health).
- Built-in diagnostic toolbox: One-Click Network Diagnostics, Route Inspector, RFC 1035 / DoT / DoH DNS Poisoning Comparator, Port Conflict Inspector, UWP Loopback Exemption Manager, Atomic Backup/Restore, and Redacted Support Bundle export.

## Requirements

- Windows 10 (19041+) or Windows 11 (x64)
- .NET 10 SDK (`10.0.100` or newer) for building from source
- Visual Studio 2022/2026 C++ Desktop Build Tools *(optional, required only when publishing with `-p:EnableNativeAot=true`)*

## Quick Build & Test

```powershell
# Fetch latest verified Mihomo & GeoData into ./bin/mihomo (required for live validation tests and running locally)
./scripts/fetch-core.ps1

# Restore & build
dotnet restore Dart.sln
dotnet build Dart.sln -c Release

# Run unit tests
dotnet test tests/Dart.Tests/Dart.Tests.csproj -c Release

# Run application
dotnet run --project src/Dart.App/Dart.App.csproj -c Release
```

## Build Installer & Portable Package

Default installer packaging uses **Velopack** (restored automatically via `dotnet-tools.json`, no Inno Setup required). [Inno Setup 6](https://jrsoftware.org/isinfo.php) (`winget install JRSoftware.InnoSetup`) is only required if building the optional backup installer with `-UseInnoSetup`:

```powershell
# Build self-contained portable ZIP + Velopack installer & delta packages into ./release
./scripts/build-installer.ps1

# Local build without querying GitHub for prior delta releases
./scripts/build-installer.ps1 -SkipDeltaDownload

# Portable ZIP only
./scripts/build-installer.ps1 -PortableOnly

# Optional backup Inno Setup 6 installer (Dart.Setup.<version>.exe)
./scripts/build-installer.ps1 -UseInnoSetup

# Optional NativeAOT build (requires MSVC link.exe + Windows SDK)
./scripts/build-installer.ps1 -NativeAot
```

## Solution Structure

```text
Dart.sln
├─ dotnet-tools.json               Local .NET tool manifest pinning Velopack CLI (vpk)
├─ src/Dart.Core/                  AOT-compatible core library (zero UI dependencies)
│  ├─ Models/                      Strongly-typed settings, profile, dynamic version & runtime models
│  ├─ Serialization/               System.Text.Json source-generated AOT context
│  ├─ Storage/                     Split payload config.json v4 store, GZip history & backups
│  ├─ Parsers/                     Clash YAML DOM parser, share-link parser, region & rule engines
│  ├─ Converter/                   Mihomo YAML configuration builder
│  ├─ Smart/                       Adaptive Smart selection model & persistence
│  ├─ SystemIntegration/           Win32 P/Invoke, AOT-safe native COM (TaskScheduler, Shell dialogs), proxy, TUN, UWP loopback & legacy install migration
│  ├─ Runtime/                     CoreManager, on-demand DartTunService, Clash HTTP/1.1 client, Updater, Toolbox & Controller
│  └─ Localization/                Live zh-CN / en-US localization catalog
├─ src/Dart.App/                   WinUI 3 desktop application
│  ├─ Controls/                    Native XAML vector traffic area & sparkline charts
│  ├─ Views/                       8 Fluent workspace tabs (Dashboard, Nodes, Profiles, Groups & Rules, Conns, Logs, Tools, Settings)
│  ├─ Dialogs/                     13 feature ContentDialogs for editors, system management & diagnostics (+ TUN confirmation)
│  └─ Services/                    Win32 Shell_NotifyIconW tray, unpackaged AppNotifications, Velopack lifecycle & delta updater
└─ tests/Dart.Tests/               xUnit test suite for parsers, YAML builder, store, version, legacy migration, TUN service & Smart engine
```

## Documentation

- [Development Guide](docs/DEVELOPMENT.md) — Prerequisites, building, debugging, testing, packaging, and contribution conventions
- [Architecture Overview](docs/ARCHITECTURE.md) — Solution layering, runtime lifecycle, storage v4, elevated TUN helper, and Win32 integration
- [WinUI 3 Design Contract](docs/DESIGN.md) — Shell layout, theme/contrast palette, deep sleep, power management, and AOT UI rules
- [Smart Selection Specification](docs/smart-kernel.md) — Adaptive outbound selection model, scoring, switching rules, and persistence
- [Bundled Core Assets](bin/README.md) — Fetching and verifying Mihomo and GeoData binaries into `bin/`

## Bundled Components

| Component | Purpose | License |
| --- | --- | --- |
| [Dart Mihomo fork](https://github.com/blakebill/mihomo) | Default proxy runtime | GPL-3.0-only |
| [Mihomo](https://github.com/MetaCubeX/mihomo) | Optional official runtime source | GPL-3.0-only |
| [MetaCubeX meta-rules-dat](https://github.com/MetaCubeX/meta-rules-dat) | GeoIP, Geosite, and MMDB data | GPL-3.0-only |
| [Zashboard](https://github.com/Zephyruso/zashboard) | Local controller Web UI | MIT |

The Dart application source is licensed under the MIT License.
