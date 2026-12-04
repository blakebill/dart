# Dart Network Control

Dart is a native Windows 10/11 desktop proxy client built with **C# (.NET 10 NativeAOT)** and **WinUI 3 (Windows App SDK)**, powered by **Fletch Core** by default with optional on-demand **Mihomo Core** support. It delivers a genuine Windows 11 Mica & Fluent interface for profile management, routing, native traffic & DNS telemetry, high-throughput userspace TUN, system proxy control, and adaptive Smart node selection.

This is an independent project and is not affiliated with or endorsed by Mihomo.

## Highlights

- **Ultra-low memory & NativeAOT performance**: Compiled with **.NET 10 NativeAOT** by default (zero runtime reflection) with close-to-tray deep sleep (**as low as ~2 MB idle RAM**), a lane-isolated `OperationCoordinator` for lag-free rapid switching, Windows 10/11 Snap Layouts & Per-Monitor V2 DPI adaptation, and `PowerManager` background throttling.
- **Fletch Core & independent online updates**: Ships with **Fletch Core** (`blakebill/fletch`) by default for fast startup, low memory usage, and a unified 4-in-1 `fletch.fgd` (`GeoSite` + `GeoIP` + `Country` + `ASN`) memory-mapped rule index with zero-interruption live hot-reload. Supports **decoupled one-click online Fletch Core updates** without upgrading Dart, as well as one-click on-demand download and switching to **Mihomo Core** (`blakebill/mihomo` or `MetaCubeX/mihomo`) sharing the same profiles and routing rules.
- **High-throughput userspace TUN & zero-repeat-UAC service**: Defaults to pure userspace TCP/UDP TUN (`smoltcp` on Fletch, `gvisor` on Mihomo) to prevent Windows 11 24H2 WFP callout driver BSODs, with live configurable MTU (`1500` standard / `9000` jumbo) and an on-demand `LocalSystem` `DartTunService` staged in `%ProgramFiles%\DartTunService` with SHA-256 verification and zero-allocation log piping.
- **Scoped private DNS & rich profile compatibility**: Preserves profile `hosts` alias chains while scoping profile-supplied private DNS strictly to proxy node server domains, keeping everyday web browsing on clean split anti-hijack DNS. Imports Clash YAML, Base64 subscriptions, share links (`vmess`, `vless`, `trojan`, `ss`, `hysteria2`/`hy2`, `tuic`, `anytls`, `socks5`, `http`), and native `proxy-providers`.
- **Adaptive node selection & native WinUI telemetry**: Choose **Manual**, **Auto**, **Fallback**, or **Smart** node selection (EWMA + Welford variance + dual-probe blending + Page-Hinkley route-change consensus + multi-signal dial health); inspect live & closed **Connections** with multi-dimensional traffic analytics (by outbound, host, rule, or process), live **DNS Records**, and **6-level live log switching** (`silent` to `trace`).
- **Direct Win32/COM integration, diagnostic toolbox & Velopack updates**: Built-in One-Click Network Diagnostics, Route Inspector, RFC 1035 / DoT / DoH DNS Poisoning Comparator, Port Conflict Inspector, UWP Loopback Exemption Manager, Atomic Backup/Restore, Redacted Support Bundle export, and seamless **Velopack** delta updates with automatic full-installer fallback.

## Requirements

- Windows 10 (19041+) or Windows 11 (x64)
- .NET 10 SDK (`10.0.100` or newer) for building from source
- Visual Studio 2022/2026 C++ Desktop Build Tools *(required for default NativeAOT release publishing; omit only with `-CoreClr`)*

## Quick Build & Test

```powershell
# Fetch latest verified Fletch Core & unified fletch.fgd into ./bin/fletch
./scripts/fetch-core.ps1 -FletchOnly

# (Optional) Also fetch Mihomo Core & .dat/.mmdb GeoData for full dual-core testing
./scripts/fetch-core.ps1

# Restore & build
dotnet restore Dart.sln
dotnet build Dart.sln -c Release -p:Platform=x64

# Run unit & dual-core integration tests
dotnet test tests/Dart.Tests/Dart.Tests.csproj -c Release -p:Platform=x64

# Run application
dotnet run --project src/Dart.App/Dart.App.csproj -c Release -p:Platform=x64
```

## Build Installer & Portable Package

Installer packaging uses **Velopack** (restored automatically via `dotnet-tools.json`):

```powershell
# Default Fletch slim build: fetches latest Fletch + fletch.fgd, runs tests, builds NativeAOT portable ZIPs + Velopack installer & delta packages into ./release
./scripts/build-installer.ps1

# Reuse locally cached ./bin/fletch assets without re-fetching from GitHub
./scripts/build-installer.ps1 -SkipFetchCore

# Compile Fletch from a local Rust workspace before packaging
./scripts/build-installer.ps1 -BuildFletch

# Bundle both Fletch and Mihomo cores + GeoData
./scripts/build-installer.ps1 -IncludeMihomo

# Build coreless installer/portable package (downloads cores on demand in Dart)
./scripts/build-installer.ps1 -NoBundleCore

# Local build without querying GitHub for prior delta releases
./scripts/build-installer.ps1 -SkipDeltaDownload

# Portable ZIPs only (full + no-core)
./scripts/build-installer.ps1 -PortableOnly

# Fallback CoreCLR build (if MSVC C++ Build Tools are not installed)
./scripts/build-installer.ps1 -CoreClr
```

## Solution Structure

```text
Dart.sln
├─ dotnet-tools.json               Local .NET tool manifest pinning Velopack CLI (vpk)
├─ src/Dart.Core/                  AOT-compatible core library (zero UI dependencies)
│  ├─ Models/                      Strongly-typed settings, profile, release notes, dynamic version & runtime models
│  ├─ Serialization/               System.Text.Json source-generated AOT context
│  ├─ Storage/                     Split payload config.json v4 store, GZip history & backups
│  ├─ Parsers/                     Clash YAML DOM parser, share-link parser, region & rule engines
│  ├─ Converter/                   Dual-core YAML configuration builder (CoreConfigBuilder)
│  ├─ Smart/                       Adaptive Smart selection model & persistence
│  ├─ SystemIntegration/           Win32 P/Invoke, AOT-safe native COM (TaskScheduler, Shell dialogs), proxy, TUN, UWP loopback & legacy install migration
│  ├─ Runtime/                     CoreManager, on-demand DartTunService, Clash/Fletch HTTP/1.1 client, independent core & app updaters, Toolbox & Controller
│  └─ Localization/                Live zh-CN / en-US localization catalog
├─ src/Dart.App/                   WinUI 3 desktop application
│  ├─ Controls/                    Native XAML vector traffic area & sparkline charts
│  ├─ Views/                       9 Fluent workspace views (Dashboard, Nodes, Profiles, Rules, Connections, DNS Records, Logs, Tools, Settings)
│  ├─ Dialogs/                     Native ContentDialogs for editors, core/GeoData management, release notes & diagnostics
│  └─ Services/                    Win32 Shell_NotifyIconW tray, unpackaged AppNotifications, Velopack lifecycle & delta updater
└─ tests/Dart.Tests/               xUnit test suite for parsers, config builder, store, dual-core integration, TUN service & Smart engine
```

## Documentation

- [Development Guide](docs/DEVELOPMENT.md) — Prerequisites, building, debugging, testing, packaging, and contribution conventions
- [Architecture Overview](docs/ARCHITECTURE.md) — Solution layering, runtime lifecycle, storage v4, elevated TUN helper, and Win32 integration
- [WinUI 3 Design Contract](docs/DESIGN.md) — Shell layout, theme/contrast palette, deep sleep, power management, and AOT UI rules
- [Smart Selection Specification](docs/smart-kernel.md) — Adaptive outbound selection model, scoring, switching rules, and persistence
- [Bundled Core Assets](bin/README.md) — Fetching, compiling, and verifying Fletch/Mihomo cores and GeoData into `bin/`

## Runtime & Data Components

| Component | Purpose | License |
| --- | --- | --- |
| [Fletch Core](https://github.com/blakebill/fletch) | Default proxy & userspace TUN runtime | — |
| [Fletch Rules](https://github.com/blakebill/fletch-rules) | Unified 4-in-1 `fletch.fgd` GeoSite, GeoIP, Country & ASN index | GPL-3.0-only |
| [Dart Mihomo fork](https://github.com/blakebill/mihomo) | Optional on-demand compatibility runtime | GPL-3.0-only |
| [Mihomo](https://github.com/MetaCubeX/mihomo) | Optional official compatibility runtime source | GPL-3.0-only |
| [MetaCubeX meta-rules-dat](https://github.com/MetaCubeX/meta-rules-dat) | Optional on-demand GeoIP, GeoSite & MMDB data for Mihomo | GPL-3.0-only |

The Dart application source is licensed under the MIT License.
