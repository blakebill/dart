param(
    [string]$ExePath = "",
    [string]$Arch = "",
    [switch]$NoBuild,
    [int]$TimeoutSeconds = 90
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot

$hostIsArm64 = ($env:PROCESSOR_ARCHITECTURE -ieq "ARM64") -or ($env:PROCESSOR_ARCHITEW6432 -ieq "ARM64")
$hostArch = if ($hostIsArm64) { "arm64" } else { "x64" }
$rawArch = if (-not [string]::IsNullOrWhiteSpace($Arch)) { $Arch.Trim().ToLowerInvariant() } else { $hostArch }
switch ($rawArch) {
    { $_ -in @("x64", "amd64", "x86_64", "win-x64") } {
        $msbuildPlatform = "x64"
        $rid = "win-x64"
    }
    { $_ -in @("arm64", "aarch64", "win-arm64") } {
        $msbuildPlatform = "ARM64"
        $rid = "win-arm64"
    }
    default {
        throw "Unsupported architecture '$Arch'. Supported values: x64 or arm64."
    }
}

if ([string]::IsNullOrWhiteSpace($ExePath)) {
    if (-not $NoBuild) {
        Write-Host "Building Dart.App (Release $msbuildPlatform)..." -ForegroundColor Cyan
        dotnet build (Join-Path $RepoRoot "src\Dart.App\Dart.App.csproj") -c Release -p:Platform=$msbuildPlatform
        if ($LASTEXITCODE -ne 0) { throw "dotnet build failed with exit code $LASTEXITCODE." }
    }

    $candidates = @(
        (Join-Path $RepoRoot "src\Dart.App\bin\$msbuildPlatform\Release\net11.0-windows10.0.19041.0\$rid\Dart.exe"),
        (Join-Path $RepoRoot "src\Dart.App\bin\Release\net11.0-windows10.0.19041.0\$rid\Dart.exe")
    )
    $ExePath = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
}

if ([string]::IsNullOrWhiteSpace($ExePath) -or -not (Test-Path $ExePath)) {
    throw "Dart.exe not found. Build Dart.App first or pass -ExePath <path-to-Dart.exe>."
}

$resolvedExe = (Resolve-Path $ExePath).Path
$tempRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("dart-ui-selftest-" + [Guid]::NewGuid().ToString("N"))
$dataDir = Join-Path $tempRoot "data"
$reportPath = Join-Path $tempRoot "report.json"
New-Item -ItemType Directory -Force -Path $dataDir | Out-Null

try {
    Write-Host "Running WinUI 3 UI self-test: $resolvedExe" -ForegroundColor Cyan
    $proc = Start-Process -FilePath $resolvedExe `
        -ArgumentList @("--ui-selftest", $reportPath, "--data-dir", $dataDir) `
        -PassThru

    $exited = $proc.WaitForExit($TimeoutSeconds * 1000)
    if (-not $exited) {
        try {
            $prevEap = $ErrorActionPreference
            $ErrorActionPreference = "Continue"
            & taskkill.exe /PID $proc.Id /T /F 2>&1 | Out-Null
            $ErrorActionPreference = $prevEap
        } catch { }
        try {
            if (-not $proc.HasExited) { $proc.Kill() }
        } catch { }
        throw "UI self-test timed out after ${TimeoutSeconds}s."
    }

    if (-not (Test-Path $reportPath)) {
        throw "UI self-test exited with code $($proc.ExitCode) without writing report at $reportPath."
    }

    $report = Get-Content -Path $reportPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $modeLabel = if ($report.isNativeAot) { "NativeAOT" } else { "CoreCLR" }
    Write-Host ("`n=== Dart UI Self-Test Report ({0} | v{1} | {2} ms) ===" -f $modeLabel, $report.appVersion, $report.totalDurationMs) -ForegroundColor Cyan

    foreach ($chk in $report.checks) {
        $status = if ($chk.passed) { "PASS" } else { "FAIL" }
        $color = if ($chk.passed) { "Green" } else { "Red" }
        Write-Host ("  [{0}] {1,-36} {2,7:N1} ms  {3}" -f $status, $chk.name, $chk.durationMs, $chk.detail) -ForegroundColor $color
    }

    if ($report.metricsMs) {
        Write-Host "`nPerformance Metrics:" -ForegroundColor DarkCyan
        foreach ($prop in ($report.metricsMs.PSObject.Properties | Sort-Object Name)) {
            Write-Host ("  - {0,-28} {1,7:N2} ms" -f $prop.Name, $prop.Value)
        }
    }

    if (-not $report.passed -or $proc.ExitCode -ne 0) {
        throw "UI self-test failed (exit code=$($proc.ExitCode), unhandled=$($report.unhandledExceptionCount))."
    }

    Write-Host "`nAll UI self-test checks passed." -ForegroundColor Green
} finally {
    if (Test-Path $tempRoot) {
        Remove-Item -Path $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
