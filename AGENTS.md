# AGENTS.md — Local CI Parity Guide for Dart

This guide mirrors `.github/workflows/ci.yml` so developers and coding agents can run every check locally on Windows (`pwsh`) before committing or pushing.

## Guardrails

- Run every command in strict mode and fail immediately on any non-zero exit code without masking errors.
- Do not weaken, skip, or remove existing checks in `.github/workflows/ci.yml`.
- Do not bypass hooks with `--no-verify`.

## Pre-commit Setup

Install the `pre-commit` framework (`pip install pre-commit` or `pipx install pre-commit`), then install both commit and push hooks:

```powershell
pre-commit install --hook-type pre-commit --hook-type pre-push
```

Run hooks manually at any time:

```powershell
# Validate hook configuration
pre-commit validate-config

# Run commit-stage hooks across all tracked files
pre-commit run --all-files

# Run pre-push stage hooks (Release unit test suite)
pre-commit run --hook-stage pre-push --all-files
```

- **Commit stage (`pre-commit`)**: `trailing-whitespace`, `end-of-file-fixer`, `check-yaml`, `check-merge-conflict`, and `pwsh -NoProfile -File scripts/lint.ps1` (`dotnet format` + `PSScriptAnalyzer`).
- **Push stage (`pre-push`)**: `dotnet test --project tests/Dart.Tests/Dart.Tests.csproj -c Release`.

## CI Matrix & Environment

Matches `.github/workflows/ci.yml` (`build-and-verify`):

| Architecture (`arch`) | RID (`rid`) | MSBuild Platform (`platform`) | Fletch Arch (`fletch_arch`) |
| :--- | :--- | :--- | :--- |
| `x64` | `win-x64` | `x64` | `amd64` |
| `arm64` | `win-arm64` | `ARM64` | `arm64` |

Recommended environment variables (matching CI):

```powershell
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
```

## Exact Local CI Verification Commands (`pwsh`)

Set the target architecture variables for your machine (`x64` shown below; substitute `win-arm64` / `ARM64` / `arm64` on ARM64 Windows):

```powershell
$arch = 'x64'
$rid = 'win-x64'
$platform = 'x64'
$fletchArch = 'amd64'
```

### 1. Lint, Format & NuGet Vulnerability Audit

Mirrors `lint-and-format` in `.github/workflows/ci.yml` and `.github/workflows/security-audit.yml`:

```powershell
# Restore with transitive NuGet auditing (fails on moderate/high/critical NU1902-NU1904 via Directory.Build.props)
dotnet restore Dart.sln

# Print full direct and transitive vulnerability report
dotnet list Dart.sln package --vulnerable --include-transitive

# Run C# formatting and PowerShell static analysis
./scripts/lint.ps1
```

If `PSScriptAnalyzer` is not installed locally, install it once with `Install-Module -Name PSScriptAnalyzer -Scope CurrentUser -Force` (or pass `-InstallModule` to `./scripts/lint.ps1`, as CI does).

### 2. Hygiene & Workflow Lint (`pre-commit` & `actionlint`)

Mirrors `hygiene-and-workflow-lint` in `.github/workflows/ci.yml`:

```powershell
# Validate pre-commit config and run hygiene hooks (mirrors CI with SKIP=dart-lint)
$env:SKIP = 'dart-lint'
try {
  pre-commit validate-config
  pre-commit run --all-files --show-diff-on-failure
} finally {
  Remove-Item Env:SKIP -ErrorAction SilentlyContinue
}
```

Or run `pre-commit run --all-files` without `SKIP` to include `dart-lint` alongside the four baseline hygiene hooks (`trailing-whitespace`, `end-of-file-fixer`, `check-yaml`, and `check-merge-conflict`). Running `pre-commit` does not require Go or Docker because `actionlint` is intentionally kept outside `.pre-commit-config.yaml`.

To lint `.github/workflows/` locally on Windows with `actionlint`, install the standalone binary once (for example via `winget install rhysd.actionlint` or from the `rhysd/actionlint` GitHub releases) and run:

```powershell
actionlint -verbose
```

### 3. Sync Bundled Fletch and GeoData

Mirrors `build-and-verify` -> `Sync bundled Fletch and GeoData` in `.github/workflows/ci.yml`:

```powershell
./scripts/fetch-core.ps1 -Arch $fletchArch -AttestationPolicy require
```

For local workstations without `gh` authentication, `scripts/fetch-core.ps1` keeps its default `auto` policy (or pass `-AttestationPolicy skip` to skip provenance checks while still enforcing SHA-256 verification).

### 4. Build & Run Unit Tests

Mirrors `build-and-verify` -> `Build & run unit tests` in `.github/workflows/ci.yml`:

```powershell
dotnet test --project tests/Dart.Tests/Dart.Tests.csproj -c Release --report-trx --results-directory TestResults/$arch
```

Generated `.trx` files are written under `TestResults/` (already ignored by `.gitignore`).

### 5. Publish NativeAOT Desktop App (`Dart.App`)

Mirrors `build-and-verify` -> `Publish NativeAOT (Release)` in `.github/workflows/ci.yml`:

```powershell
dotnet publish src/Dart.App/Dart.App.csproj -c Release -r $rid --self-contained true -p:Platform=$platform -p:EnableNativeAot=true -o publish/aot
```

### 6. Publish NativeAOT `dartctl` CLI/MCP (`Dart.Cli`)

Mirrors `build-and-verify` -> `Publish NativeAOT dartctl CLI/MCP (Release)` in `.github/workflows/ci.yml`:

```powershell
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
dotnet publish src/Dart.Cli/Dart.Cli.csproj -c Release -r $rid --self-contained true -p:Platform=$platform -p:EnableNativeAot=true -o publish/cli
if ($LASTEXITCODE -ne 0) {
  throw "dotnet publish Dart.Cli failed with exit code $LASTEXITCODE"
}
if (-not (Test-Path publish/cli/dartctl.exe)) {
  throw "Published dartctl.exe missing at publish/cli/dartctl.exe"
}
Copy-Item publish/cli/dartctl.exe publish/aot/dartctl.exe -Force
./publish/aot/dartctl.exe --version
if ($LASTEXITCODE -ne 0) {
  throw "dartctl.exe --version failed with exit code $LASTEXITCODE"
}
./publish/aot/dartctl.exe --help
if ($LASTEXITCODE -ne 0) {
  throw "dartctl.exe --help failed with exit code $LASTEXITCODE"
}
```

### 7. Publish NativeAOT `DartTunHelper` (`Dart.TunHelper`)

Mirrors `build-and-verify` -> `Publish NativeAOT DartTunHelper (Release)` in `.github/workflows/ci.yml`:

```powershell
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
dotnet publish src/Dart.TunHelper/Dart.TunHelper.csproj -c Release -r $rid --self-contained true -p:Platform=$platform -p:EnableNativeAot=true -o publish/tun-helper
if ($LASTEXITCODE -ne 0) {
  throw "dotnet publish Dart.TunHelper failed with exit code $LASTEXITCODE"
}
if (-not (Test-Path publish/tun-helper/DartTunHelper.exe)) {
  throw "Published DartTunHelper.exe missing at publish/tun-helper/DartTunHelper.exe"
}
Copy-Item publish/tun-helper/DartTunHelper.exe publish/aot/DartTunHelper.exe -Force
$dartDesc = (Get-Item publish/aot/Dart.exe).VersionInfo.FileDescription
if ($dartDesc -ne 'Dart Network Control') {
  throw "Expected Dart.exe FileDescription 'Dart Network Control', got '$dartDesc'"
}
$helperDesc = (Get-Item publish/aot/DartTunHelper.exe).VersionInfo.FileDescription
if ($helperDesc -ne 'Dart TUN Helper') {
  throw "Expected DartTunHelper.exe FileDescription 'Dart TUN Helper', got '$helperDesc'"
}
$helperProc = Start-Process -FilePath publish/aot/DartTunHelper.exe -Wait -PassThru
if ($helperProc.ExitCode -ne 2) {
  throw "Expected DartTunHelper.exe (no args) to exit with code 2, got $($helperProc.ExitCode)"
}
```

### 8. Run WinUI 3 UI Self-Test (NativeAOT Binary)

Mirrors `build-and-verify` -> `Run WinUI 3 UI self-test (NativeAOT binary)` in `.github/workflows/ci.yml`:

```powershell
./scripts/run-ui-selftest.ps1 -ExePath publish/aot/Dart.exe
```
