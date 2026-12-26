# Dart Network Control

[![CI](https://github.com/blakebill/dart/actions/workflows/ci.yml/badge.svg)](https://github.com/blakebill/dart/actions/workflows/ci.yml)
[![Build & Release](https://github.com/blakebill/dart/actions/workflows/release.yml/badge.svg)](https://github.com/blakebill/dart/actions/workflows/release.yml)
[![GitHub Release](https://img.shields.io/github/v/release/blakebill/dart)](https://github.com/blakebill/dart/releases)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11%20(x64%20%7C%20ARM64)-0078D4)](https://github.com/blakebill/dart/releases)
[![Fletch Core](https://img.shields.io/badge/Engine-Fletch%20Core-008080)](https://github.com/blakebill/fletch)
[![License: GPL v3](https://img.shields.io/badge/License-GPLv3-blue.svg)](LICENSE)

Dart is a native Windows 10/11 desktop proxy client built with **C# (.NET 11 NativeAOT)** and **WinUI 3 (Windows App SDK)**, powered by **Fletch Core** with native HALO and VLESS Reality support. It delivers a genuine Windows 11 Mica & Fluent interface for profile management, routing, native traffic & DNS telemetry, high-throughput userspace TUN, system proxy control, and adaptive Smart node selection.

---

## Screenshots

| Console & Live Throughput | Proxies & Smart Selection |
| :---: | :---: |
| ![Console & Live Throughput](docs/screenshots/dashboard.png) | ![Proxies & Smart Selection](docs/screenshots/nodes.png) |
| **Live Connections & Analytics** | **Routing Rules & GeoData** |
| ![Live Connections & Analytics](docs/screenshots/connections.png) | ![Routing Rules & GeoData](docs/screenshots/rules.png) |

---

## Highlights

- **Ultra-low memory & NativeAOT performance**: Compiled with **.NET 11 NativeAOT** by default (zero runtime reflection) with close-to-tray deep sleep (**as low as ~2 MB idle RAM**), a lane-isolated `OperationCoordinator` for lag-free rapid switching, Windows 10/11 Snap Layouts & Per-Monitor V2 DPI adaptation, and `PowerManager` background throttling.
- **Fletch Core & independent online updates**: Powered by **Fletch Core** (`blakebill/fletch`) for fast startup, low memory usage, **native HALO & VLESS Reality** transport support, and a unified 4-in-1 `fletch.fgd` (`GeoSite` + `GeoIP` + `Country` + `ASN`) memory-mapped rule index with zero-interruption live hot-reload. Supports **decoupled one-click online Fletch Core updates** without upgrading Dart.
- **High-throughput userspace TUN, kernel-route bypass & zero-repeat-UAC service**: Defaults to pure userspace TCP/UDP TUN (`smoltcp` on Fletch) to prevent Windows 11 24H2 WFP callout driver BSODs, with full TUN controls (live multi-preset MTU `1280–9000`, `auto-route`, `strict-route`, `dns-hijack`, `Fake-IP` / `Redir-Host`, LAN/Tailscale CGNAT bypass, and custom IP/CIDR Windows route exclusion, process bypass & Fake-IP domain exemptions) plus an on-demand `LocalSystem` `DartTunService` staged in `%ProgramFiles%\DartTunService` with SHA-256 verification and zero-allocation log piping.
- **Scoped private DNS, chained proxies & rich profile compatibility**: Preserves profile `hosts` alias chains while scoping profile-supplied private DNS strictly to proxy node server domains, keeping everyday web browsing on clean split anti-hijack DNS. Supports native **chained proxies** (`type: relay`, `dialer-proxy`, and one-click local/batch transit proxy chaining for landing & residential IPs), plus Clash YAML, Base64 subscriptions, share links (`halo`, `vmess`, `vless` including Reality, `trojan`, `ss`, `hysteria2`/`hy2`, `tuic`, `anytls`, `socks5`, `http` — import & one-click export), and native `proxy-providers`.
- **Adaptive node selection & native WinUI telemetry**: Choose **Manual**, **Auto**, **Fallback**, or **Smart** node selection (EWMA + Welford variance + dual-probe blending + Page-Hinkley route-change consensus + multi-signal dial health); inspect live & closed **Connections** with multi-dimensional traffic analytics (by outbound, host, rule, or process), live **DNS Records**, and **6-level live log switching** (`silent` to `trace`).
- **Direct Win32/COM integration, diagnostic toolbox & Velopack updates**: Built-in One-Click Network Diagnostics, Route Inspector, RFC 1035 / DoT / DoH DNS Poisoning Comparator, Port Conflict Inspector, UWP Loopback Exemption Manager, Atomic Backup/Restore, Redacted Support Bundle export, and seamless **Velopack** delta updates with automatic full-installer fallback.

---

## Requirements

- Windows 10 (19041+) or Windows 11 (x64 / ARM64)
- .NET 11 SDK (`11.0.100` or newer) for building from source
- Visual Studio 2022/2026 C++ Desktop Build Tools *(required for default NativeAOT release publishing; omit only with `-CoreClr`)*

## Quick Build & Test

```powershell
# Fetch latest verified Fletch Core & unified fletch.fgd into ./bin/fletch
./scripts/fetch-core.ps1

# Restore & build (use -p:Platform=ARM64 on ARM64 Windows)
dotnet restore Dart.sln
dotnet build Dart.sln -c Release -p:Platform=x64

# Run unit & Fletch integration tests
dotnet test --project tests/Dart.Tests/Dart.Tests.csproj -c Release -p:Platform=x64

# Run application
dotnet run --project src/Dart.App/Dart.App.csproj -c Release -p:Platform=x64
```

### Pre-commit Hooks & Local CI

Install the [pre-commit](https://pre-commit.com/) hooks (fast file hygiene checks at commit time and Release unit tests on push) and see [`AGENTS.md`](AGENTS.md) for the complete local CI parity guide:

```powershell
# Install both pre-commit and pre-push git hooks
pre-commit install --hook-type pre-commit --hook-type pre-push

# Run all commit-stage checks manually
pre-commit run --all-files
```

## Build Installer & Portable Package

Installer packaging uses **Velopack** (restored automatically via `dotnet-tools.json`):

```powershell
# Default build (emits both bundled win-<arch> and coreless win-<arch>-nocore installers & portable ZIPs)
./scripts/build-installer.ps1
./scripts/build-installer.ps1 -Arch arm64

# Reuse locally cached ./bin/fletch assets without re-fetching from GitHub
./scripts/build-installer.ps1 -SkipFetchCore

# Compile Fletch from a local Rust workspace before packaging
./scripts/build-installer.ps1 -BuildFletch

# Build coreless-only installer & portable package (downloads Fletch core on demand in Dart)
./scripts/build-installer.ps1 -NoBundleCore

# Local build without querying GitHub for prior delta releases
./scripts/build-installer.ps1 -SkipDeltaDownload

# Portable ZIPs only (full + no-core)
./scripts/build-installer.ps1 -PortableOnly

# Fallback CoreCLR build (if MSVC C++ Build Tools are not installed)
./scripts/build-installer.ps1 -CoreClr
```

---

## Solution Structure

```text
Dart.sln
├─ dotnet-tools.json               Local .NET tool manifest pinning Velopack CLI (vpk)
├─ src/Dart.Core/                  AOT-compatible core library (zero UI dependencies)
│  ├─ Models/                      Strongly-typed settings, profile, release notes, dynamic version & runtime models
│  ├─ Serialization/               System.Text.Json source-generated AOT context
│  ├─ Storage/                     Split payload config.json v4 store, atomic snapshots, bm1 backup verifier & GZip history
│  ├─ Parsers/                     Clash YAML span parser, share-link parser, region & rule engines
│  ├─ Converter/                   Fletch YAML configuration builder (CoreConfigBuilder)
│  ├─ Smart/                       Adaptive Smart selection model & persistence
│  ├─ SystemIntegration/           Win32 P/Invoke, AOT-safe native COM (TaskScheduler, Shell dialogs), proxy, TUN & UWP loopback
│  ├─ Runtime/                     DartController composition root, CoreManager, RuntimeService, RecoveryEvaluator/Coordinator, DartTunService, ClashApiClient, UpdateService & Toolbox
│  ├─ Services/                    Profile activation, subscription/custom-node lifecycle, rule management, backup/restore & legacy install migration
│  └─ Localization/                Live zh-CN / en-US localization catalog
├─ src/Dart.App/                   WinUI 3 desktop application
│  ├─ Helpers/                     UiKit Fluent layout builders, AotItemsVector, PooledElementFactory & live theme/contrast palette
│  ├─ Controls/                    Native XAML vector traffic area & sparkline charts
│  ├─ Views/                       9 Fluent workspace views (Dashboard, Nodes, Profiles, Rules, Connections, DNS Records, Logs, Tools, Settings)
│  ├─ Dialogs/                     Native ContentDialogs & standalone 2D-virtualized Mica RawProfileEditorWindow
│  └─ Services/                    Win32 Shell_NotifyIconW tray, unpackaged AppNotifications, Velopack lifecycle & delta updater
└─ tests/Dart.Tests/               xUnit test suite for parsers, config builder, store, Fletch integration, TUN service & Smart engine
```

---

## Documentation

- [Local CI & Agent Verification Guide](AGENTS.md) — `pre-commit` setup and exact local CI parity commands (`fetch-core.ps1`, `dotnet test`, NativeAOT publish, UI self-test)
- [Development Guide](docs/DEVELOPMENT.md) — Prerequisites, building, debugging, testing, packaging, and contribution conventions
- [Architecture Overview](docs/ARCHITECTURE.md) — Solution layering, runtime lifecycle, storage v4, elevated TUN helper, and Win32 integration
- [WinUI 3 Design Contract](docs/DESIGN.md) — Shell layout, theme/contrast palette, deep sleep, power management, and AOT UI rules
- [Smart Selection Specification](docs/SMARTKERNEL.md) — Adaptive outbound selection model, scoring, switching rules, and persistence
- [Bundled Core Assets](bin/README.md) — Fetching, compiling, and verifying Fletch core and GeoData into `bin/`

---

## Runtime & Data Components

| Component | Purpose | License |
| --- | --- | --- |
| [Fletch Core](https://github.com/blakebill/fletch) | Proxy & userspace TUN runtime with native HALO & VLESS Reality support | GPL-3.0-only |
| [Fletch Rules](https://github.com/blakebill/fletch-rules) | Unified 4-in-1 `fletch.fgd` GeoSite, GeoIP, Country & ASN index | GPL-3.0-only |

The Dart application source is licensed under the [GNU General Public License v3.0](LICENSE).
