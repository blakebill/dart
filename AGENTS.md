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

- **Commit stage (`pre-commit`)**: `trailing-whitespace`, `end-of-file-fixer`, `check-yaml`, and `check-merge-conflict`.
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

### 1. Sync Bundled Fletch and GeoData

Mirrors `Sync bundled Fletch and GeoData` (`.github/workflows/ci.yml:L80-L83`):

```powershell
./scripts/fetch-core.ps1 -Arch $fletchArch
```

### 2. Build & Run Unit Tests

Mirrors `Build & run unit tests` (`.github/workflows/ci.yml:L119-L120`):

```powershell
dotnet test --project tests/Dart.Tests/Dart.Tests.csproj -c Release --report-trx --results-directory TestResults/$arch
```

Generated `.trx` files are written under `TestResults/` (already ignored by `.gitignore`).

### 3. Publish NativeAOT Desktop App (`Dart.App`)

Mirrors `Publish NativeAOT (Release)` (`.github/workflows/ci.yml:L88-L89`):

```powershell
dotnet publish src/Dart.App/Dart.App.csproj -c Release -r $rid --self-contained true -p:Platform=$platform -p:EnableNativeAot=true -o publish/aot
```

### 4. Publish NativeAOT `dartctl` CLI/MCP (`Dart.Cli`)

Mirrors `Publish NativeAOT dartctl CLI/MCP (Release)` (`.github/workflows/ci.yml:L91-L96`):

```powershell
dotnet publish src/Dart.Cli/Dart.Cli.csproj -c Release -r $rid --self-contained true -p:Platform=$platform -p:EnableNativeAot=true -o publish/cli
Copy-Item publish/cli/dartctl.exe publish/aot/dartctl.exe -Force
./publish/aot/dartctl.exe --version
./publish/aot/dartctl.exe --help
```

### 5. Run WinUI 3 UI Self-Test (NativeAOT Binary)

Mirrors `Run WinUI 3 UI self-test (NativeAOT binary)` (`.github/workflows/ci.yml:L98-L99`):

```powershell
./scripts/run-ui-selftest.ps1 -ExePath publish/aot/Dart.exe
```
