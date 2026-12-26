# AGENTS.md — Contributor & Coding Agent Guide

This guide documents the local verification commands and quality guardrails enforced by CI in `.github/workflows/ci.yml`.

## Repository Guardrails

- **Line endings & encoding**: All text files use UTF-8 (without BOM) and LF (`\n`) line endings (`.gitattributes` + `.editorconfig`).
- **C# style**: 4-space indentation, K&R braces in `src/` and Allman braces in `tests/` as configured in `.editorconfig`.
- **Static analysis**: `Directory.Build.props` enables `<AnalysisLevel>latest-recommended</AnalysisLevel>` and promotes high-signal correctness warnings (`CS0108`, `CS0114`, `CS0162`, `CS0219`, `CS1998`, `CS4014`, `CA2012`) to errors while keeping global `<TreatWarningsAsErrors>false</TreatWarningsAsErrors>` during phased rollout.
- **NativeAOT / Trim**: Preserve all project-specific AOT, trim, and CsWinRT `WarningsAsErrors` entries in `src/Dart.App/Dart.App.csproj`, `src/Dart.Core/Dart.Core.csproj`, and `src/Dart.Cli/Dart.Cli.csproj`. Do not disable analyzer rules or suppress warnings just to pass a build.

## Local Verification Commands (Mirror CI)

Run these commands from the repository root in PowerShell 7 (`pwsh`):

### 1. C# Formatting

```powershell
# Verify formatting (exact CI check)
dotnet format Dart.sln --verify-no-changes

# Auto-fix formatting drift before committing
dotnet format Dart.sln
```

### 2. Static Analysis & Build

```powershell
# Restore and build all projects (surfaces latest-recommended Roslyn analyzers)
dotnet restore Dart.sln
dotnet build Dart.sln -c Release -p:Platform=x64
```

### 3. PowerShell Script Linting (`PSScriptAnalyzer`)

```powershell
# Install PSScriptAnalyzer once if not already present
if (-not (Get-Module -ListAvailable -Name PSScriptAnalyzer)) {
    Install-Module -Name PSScriptAnalyzer -Scope CurrentUser -Force -SkipPublisherCheck
}

# Run exact CI lint check across all scripts/
Invoke-ScriptAnalyzer -Path scripts -Recurse -Settings PSScriptAnalyzerSettings.psd1 -EnableExit
```

### 4. Unit & Integration Tests

```powershell
# Run unit tests (exact CI command)
dotnet test --project tests/Dart.Tests/Dart.Tests.csproj -c Release
```

### 5. NativeAOT Publish & UI Self-Test (Windows)

```powershell
# Sync bundled Fletch core and GeoData
./scripts/fetch-core.ps1 -Arch amd64

# Publish NativeAOT WinUI 3 app and dartctl CLI
dotnet publish src/Dart.App/Dart.App.csproj -c Release -r win-x64 --self-contained true -p:Platform=x64 -p:EnableNativeAot=true -o publish/aot
dotnet publish src/Dart.Cli/Dart.Cli.csproj -c Release -r win-x64 --self-contained true -p:Platform=x64 -p:EnableNativeAot=true -o publish/cli

# Run WinUI 3 UI self-test
./scripts/run-ui-selftest.ps1 -ExePath publish/aot/Dart.exe
```
