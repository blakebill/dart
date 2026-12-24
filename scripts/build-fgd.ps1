#Requires -Version 7.0
param(
    [string]$SourceDir = "",
    [string]$OutputPath = "",
    [string]$RulesRepo = ($env:FLETCH_RULES_REPO ? $env:FLETCH_RULES_REPO : "blakebill/fletch-rules"),
    [string]$GitHubToken = "",
    [string]$FletchExePath = "",
    [switch]$Download
)

$ErrorActionPreference = "Stop"
$PSNativeCommandUseErrorActionPreference = $false
$ProgressPreference = "SilentlyContinue"
. (Join-Path $PSScriptRoot "_common.ps1")
$RepoRoot = Split-Path -Parent $PSScriptRoot
$FletchExe = -not [string]::IsNullOrWhiteSpace($FletchExePath) ? $FletchExePath : (Join-Path $RepoRoot "bin\fletch\fletch.exe")

if (-not (Test-Path $FletchExe)) {
    throw "Fletch core binary not found: $FletchExe"
}

if ([string]::IsNullOrWhiteSpace($OutputPath)) {
    $OutputPath = Join-Path $RepoRoot "bin\fletch\fletch.fgd"
}

$outputDir = Split-Path -Parent $OutputPath
if (-not [string]::IsNullOrWhiteSpace($outputDir)) {
    New-Item -ItemType Directory -Force -Path $outputDir | Out-Null
}

function Invoke-FletchNative {
    param([string[]]$FletchArgs)
    $lines = @(& $FletchExe @FletchArgs 2>&1)
    return [pscustomobject]@{ ExitCode = $LASTEXITCODE; Output = $lines }
}

$hasLocalGeoIp = $false
$hasLocalGeoSite = $false
if (-not [string]::IsNullOrWhiteSpace($SourceDir)) {
    $hasLocalGeoIp = Test-Path (Join-Path $SourceDir "geoip.dat")
    $hasLocalGeoSite = Test-Path (Join-Path $SourceDir "geosite.dat")
}
$needDownload = $Download -or [string]::IsNullOrWhiteSpace($SourceDir) -or (-not $hasLocalGeoIp) -or (-not $hasLocalGeoSite)

$tempDir = $null
$fgdCompVersion = "local-compile"
$fgdCompAsset = "local-compile"
$fgdCompSha = ""

try {
    if ($needDownload) {
        $tempDir = Join-Path ([IO.Path]::GetTempPath()) ("dart-fgd-" + [Guid]::NewGuid().ToString("N").Substring(0, 8))
        New-Item -ItemType Directory -Force -Path $tempDir | Out-Null

        $effectiveToken = if (-not [string]::IsNullOrWhiteSpace($GitHubToken)) { $GitHubToken } else { $env:GITHUB_TOKEN }
        $headers = @{ "User-Agent" = "dart-build" }
        if (-not [string]::IsNullOrWhiteSpace($effectiveToken)) { $headers["Authorization"] = "Bearer $effectiveToken" }

        Write-Host "Fetching latest $RulesRepo (fletch.fgd.zst)..." -ForegroundColor Yellow
        $rel = Invoke-DartGitHubJson -Uri "https://api.github.com/repos/$RulesRepo/releases/latest" -Headers $headers
        $zstAsset = $rel.assets | Where-Object { $_.name -eq "fletch.fgd.zst" } | Select-Object -First 1
        if (-not $zstAsset) {
            throw "Release $($rel.tag_name) in $RulesRepo is missing fletch.fgd.zst."
        }
        $expectedSha = Get-DartReleaseAssetSha256 -Asset $zstAsset -Release $rel
        $zstPath = Join-Path $tempDir "fletch.fgd.zst"
        Invoke-WebRequest -Uri $zstAsset.browser_download_url -OutFile $zstPath -Headers @{ "User-Agent" = "dart-build" }
        Assert-DartFileSha256 -Path $zstPath -Expected $expectedSha
        $fgdCompVersion = $rel.tag_name.TrimStart('v')
        $fgdCompAsset = "fletch.fgd.zst"
        $fgdCompSha = $expectedSha

        Write-Host "Unpacking fletch.fgd.zst -> $OutputPath..." -ForegroundColor Cyan
        $unpackRes = Invoke-FletchNative -FletchArgs @("geodata", "unpack", $zstPath, "-o", $OutputPath)
        if ($unpackRes.ExitCode -ne 0) {
            throw "fletch geodata unpack failed with exit code $($unpackRes.ExitCode)."
        }
        if ($unpackRes.Output) { Write-Host ($unpackRes.Output -join "`n") -ForegroundColor DarkGray }
    } else {
        Write-Host "Compiling $OutputPath from local GeoData inputs in $SourceDir..." -ForegroundColor Cyan
        $compileRes = Invoke-FletchNative -FletchArgs @("geodata", "compile", "-d", $SourceDir, "-o", $OutputPath)
        if ($compileRes.ExitCode -ne 0) {
            throw "fletch geodata compile failed with exit code $($compileRes.ExitCode)."
        }
        if ($compileRes.Output) { Write-Host ($compileRes.Output -join "`n") -ForegroundColor DarkGray }
    }

    $inspectRes = Invoke-FletchNative -FletchArgs @("geodata", "inspect", $OutputPath)
    if ($inspectRes.ExitCode -ne 0) {
        throw "fletch geodata inspect verification failed with exit code $($inspectRes.ExitCode)."
    }

    $info = Get-Item $OutputPath
    $sizeMb = [Math]::Round($info.Length / 1MB, 2)
    $sha = (Get-FileHash -Path $OutputPath -Algorithm SHA256).Hash.ToLowerInvariant()
    if ([string]::IsNullOrWhiteSpace($fgdCompSha)) { $fgdCompSha = $sha }

    $binDir = Join-Path $RepoRoot "bin"
    $fletchDir = Join-Path $binDir "fletch"
    $defaultFgdPath = [System.IO.Path]::GetFullPath((Join-Path $fletchDir "fletch.fgd"))
    $resolvedOutPath = [System.IO.Path]::GetFullPath($OutputPath)
    if ([string]::Equals($resolvedOutPath, $defaultFgdPath, [StringComparison]::OrdinalIgnoreCase)) {
        $fgdComponent = [ordered]@{
            type = "data"
            name = "fletch-rules-fgd"
            version = $fgdCompVersion
            repository = "https://github.com/$RulesRepo"
            asset = $fgdCompAsset
            assetSha256 = $fgdCompSha
            binaryPath = "fletch/fletch.fgd"
        }
        Update-DartBinManifest -BinDir $binDir -NewComponents @($fgdComponent) -KnownFileShas @{ "fletch/fletch.fgd" = $sha }
    }

    Write-Host "Pre-compiled fletch.fgd ready:" -ForegroundColor Green
    Write-Host "  Path   : $OutputPath"
    Write-Host "  Size   : $sizeMb MB ($($info.Length) bytes)"
    Write-Host "  SHA256 : $sha"
} finally {
    if ($tempDir -and (Test-Path $tempDir)) {
        Remove-Item -Recurse -Force $tempDir -ErrorAction SilentlyContinue
    }
}
