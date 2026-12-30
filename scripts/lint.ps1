#Requires -Version 7.0
param(
    [switch]$InstallModule,
    [string]$PSScriptAnalyzerVersion
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$RepoRoot = Split-Path -Parent $PSScriptRoot

Push-Location $RepoRoot
try {
    Write-Host "Running C# formatting check (dotnet format)..." -ForegroundColor Cyan
    & dotnet format Dart.sln --verify-no-changes
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet format failed with exit code $LASTEXITCODE."
    }

    if (-not [string]::IsNullOrWhiteSpace($PSScriptAnalyzerVersion)) {
        $requiredVersion = [version]$PSScriptAnalyzerVersion
        $installedModule = Get-Module -ListAvailable -Name PSScriptAnalyzer |
            Where-Object { $_.Version -eq $requiredVersion } |
            Select-Object -First 1
        if ($null -eq $installedModule) {
            if ($InstallModule) {
                Write-Host "Installing PSScriptAnalyzer $PSScriptAnalyzerVersion module for current user..." -ForegroundColor Cyan
                Install-Module -Name PSScriptAnalyzer -RequiredVersion $PSScriptAnalyzerVersion -Scope CurrentUser -Force -SkipPublisherCheck
            } else {
                throw "PSScriptAnalyzer $PSScriptAnalyzerVersion module is not installed. Install it locally with: Install-Module -Name PSScriptAnalyzer -RequiredVersion $PSScriptAnalyzerVersion -Scope CurrentUser -Force (or re-run with -InstallModule)."
            }
        }

        Remove-Module -Name PSScriptAnalyzer -Force -ErrorAction SilentlyContinue
        Import-Module -Name PSScriptAnalyzer -RequiredVersion $PSScriptAnalyzerVersion -Force
    } elseif (-not (Get-Module -ListAvailable -Name PSScriptAnalyzer)) {
        if ($InstallModule) {
            Write-Host "Installing PSScriptAnalyzer module for current user..." -ForegroundColor Cyan
            Install-Module -Name PSScriptAnalyzer -Scope CurrentUser -Force -SkipPublisherCheck
        } else {
            throw "PSScriptAnalyzer module is not installed. Install it locally with: Install-Module -Name PSScriptAnalyzer -Scope CurrentUser -Force (or re-run with -InstallModule)."
        }
    }

    Write-Host "Running PowerShell script analysis (PSScriptAnalyzer)..." -ForegroundColor Cyan
    $analysisResults = @(Invoke-ScriptAnalyzer -Path scripts -Recurse -Settings PSScriptAnalyzerSettings.psd1 -EnableExit)
    if ($analysisResults.Count -gt 0) {
        $analysisResults | Format-Table -AutoSize | Out-String | Write-Host
        throw "PSScriptAnalyzer reported $($analysisResults.Count) issue(s)."
    }

    Write-Host "All lint and format checks passed." -ForegroundColor Green
} finally {
    Pop-Location
}
