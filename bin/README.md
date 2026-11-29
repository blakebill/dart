# Bundled Core Directory (`bin/`)

`./scripts/fetch-core.ps1` downloads and verifies the Windows runtime assets into this directory before local testing or release packaging:

- `mihomo/mihomo.exe` — Dart customized Mihomo runtime (`blakebill/mihomo`, GPL-3.0-only)
- `mihomo/geoip.dat` — GeoIP database (`MetaCubeX/meta-rules-dat`, GPL-3.0-only)
- `mihomo/geosite.dat` — Geosite database (`MetaCubeX/meta-rules-dat`, GPL-3.0-only)
- `mihomo/country.mmdb` — MaxMind Country MMDB (`MetaCubeX/meta-rules-dat`, GPL-3.0-only)
- `mihomo/geodata-meta.json` — GeoData fetch timestamps
- `manifest.json` — Generated component metadata and SHA-256 inventory (consumed by `scripts/release-metadata.ps1` to emit the CycloneDX SBOM)

## Usage

```powershell
# Download the latest verified Mihomo fork release + MetaCubeX GeoData
./scripts/fetch-core.ps1

# Pin a specific Mihomo version (parameter or environment variable)
./scripts/fetch-core.ps1 -MihomoVersion 1.19.29-dart.18
# or
$env:MIHOMO_VERSION = "1.19.29-dart.18"; ./scripts/fetch-core.ps1

# Optional: override target architecture (default: amd64) or pass GITHUB_TOKEN to avoid API rate limits
$env:MIHOMO_ARCH = "amd64"
$env:GITHUB_TOKEN = "<token>"
./scripts/fetch-core.ps1
```

Leave `MIHOMO_VERSION` empty to resolve the latest stable `*-dart.*` release automatically.

## Verification, Git Policy & Packaging

- **SHA-256 verification**: `fetch-core.ps1` requires trusted `sha256:` release asset digests from the GitHub Releases API and verifies every downloaded archive/file before placing it in `bin/mihomo/`.
- **Git tracking**: All generated binaries, data files, staging folders (`.stage-*`), and `manifest.json` under `bin/` are ignored by `.gitignore`; only `bin/README.md` is tracked.
- **Packaging**: `./scripts/build-installer.ps1` (and `.github/workflows/release.yml`) copies only whitelisted assets (`bin/manifest.json` and `bin/mihomo/{mihomo.exe, geoip.dat, geosite.dat, country.mmdb, ASN.mmdb, geodata-meta.json}`, excluding stray local executables and `cache.db`) into `publish/Dart/bin/`, which is bundled into the portable ZIP (`Dart.Portable.<version>.win-x64.zip`) and the Velopack installer (`Dart-win-Setup.exe` + `.nupkg` packages, or `Dart.Setup.<version>.exe` when passing `-UseInnoSetup`).
