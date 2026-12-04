# Bundled Core Directory (`bin/`)

`./scripts/fetch-core.ps1` downloads and verifies the Windows runtime assets into this directory before local testing or release packaging:

- `fletch/fletch.exe` — Fletch Core runtime (`blakebill/fletch`, default core)
- `fletch/fletch.fgd` — Unified 4-in-1 Fletch fast GeoData index (`GeoSite` + `GeoIP` + `Country` + `ASN`, fetched from `blakebill/fletch-rules` as `fletch.fgd.zst` or compiled locally via `./scripts/build-fgd.ps1`)
- `mihomo/mihomo.exe` — Dart customized Mihomo runtime (`blakebill/mihomo`, GPL-3.0-only, optional `-IncludeMihomo`)
- `mihomo/geoip.dat` — GeoIP database (`MetaCubeX/meta-rules-dat`, GPL-3.0-only)
- `mihomo/geosite.dat` — Geosite database (`MetaCubeX/meta-rules-dat`, GPL-3.0-only)
- `mihomo/country.mmdb` — MaxMind Country MMDB (`MetaCubeX/meta-rules-dat`, GPL-3.0-only)
- `mihomo/geodata-meta.json` — GeoData fetch timestamps
- `manifest.json` — Generated component metadata and SHA-256 inventory (consumed by `scripts/release-metadata.ps1` to emit the CycloneDX SBOM)

## Usage

```powershell
# Default build: always fetches latest blakebill/fletch GitHub Release before packaging
./scripts/build-installer.ps1

# Pin or verify a specific Fletch version from GitHub Releases
./scripts/build-installer.ps1 -FletchVersion 0.11.0 -ExpectedFletchVersion 0.11.0

# Override with a fresh local Rust Cargo release build of Fletch
./scripts/build-installer.ps1 -BuildFletch
# Or specify the local Fletch repo path explicitly (also supports $env:FLETCH_SOURCE_DIR)
./scripts/build-installer.ps1 -BuildFletch -FletchSourceDir D:\WorkFiles\Kernel\fletch

# Reuse existing local bin/fletch/fletch.exe without fetching from GitHub
./scripts/build-installer.ps1 -SkipFetchCore

# Build without bundling any core binaries (cores download on demand in Dart)
./scripts/build-installer.ps1 -NoBundleCore

# Manually download only Fletch or all cores (Fletch + Mihomo + GeoData)
./scripts/fetch-core.ps1 -FletchOnly
./scripts/fetch-core.ps1
```

Leave `FLETCH_VERSION` / `MIHOMO_VERSION` empty to resolve the latest stable releases automatically.

## Verification, Git Policy & Packaging

- **SHA-256 & self-check verification**: `fetch-core.ps1` requires trusted `sha256:` release asset digests from the GitHub Releases API, verifies every downloaded archive/file, and runs `fletch.exe --version` before writing `bin/manifest.json`. `build-installer.ps1` prints the exact bundled Fletch version and SHA-256 and verifies `fletch.fgd` via `fletch.exe geodata inspect`.
- **Git tracking**: All generated binaries, data files, staging folders (`.stage-*`), and `manifest.json` under `bin/` are ignored by `.gitignore`; only `bin/README.md` is tracked.
- **Packaging**: `./scripts/build-installer.ps1` (and `.github/workflows/release.yml`) bundles `bin/manifest.json` and `bin/fletch/{fletch.exe, fletch.fgd}` by default (pass `-IncludeMihomo` to also bundle `bin/mihomo/*`, or `-NoBundleCore` to omit all bundled cores) into `publish/Dart/bin/`, which is packaged into the portable ZIP (`Dart.Portable.<version>.win-x64.zip`) and the Velopack installer (`Dart-win-Setup.exe` + `.nupkg` packages).
