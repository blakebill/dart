param(
    [string]$SourceDir = "",
    [string]$OutputPath = "",
    [switch]$Download
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$FletchExe = Join-Path $RepoRoot "bin\fletch\fletch.exe"

if (-not (Test-Path $FletchExe)) {
    throw "Fletch core binary not found: $FletchExe"
}

if ([string]::IsNullOrWhiteSpace($SourceDir)) {
    $SourceDir = Join-Path $RepoRoot "bin\mihomo"
}
if ([string]::IsNullOrWhiteSpace($OutputPath)) {
    $OutputPath = Join-Path $RepoRoot "bin\fletch\fletch.fgd"
}

$outputDir = Split-Path -Parent $OutputPath
if (-not [string]::IsNullOrWhiteSpace($outputDir)) {
    New-Item -ItemType Directory -Force -Path $outputDir | Out-Null
}

function Get-AssetSha256($asset) {
    if ($asset.digest -and $asset.digest -match '^sha256:([0-9a-fA-F]{64})$') {
        return $Matches[1].ToLowerInvariant()
    }
    throw "Release asset $($asset.name) has no trusted SHA-256 digest."
}

function Assert-Sha256($path, $expected) {
    $actual = (Get-FileHash -Path $path -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actual -ne $expected.ToLowerInvariant()) {
        throw "SHA-256 mismatch for $(Split-Path -Leaf $path): expected $expected, got $actual"
    }
}

$hasLocalGeoIp = Test-Path (Join-Path $SourceDir "geoip.dat")
$hasLocalGeoSite = Test-Path (Join-Path $SourceDir "geosite.dat")
$needDownload = $Download -or (-not $hasLocalGeoIp) -or (-not $hasLocalGeoSite)

$tempDir = $null
$compileDir = $SourceDir

try {
    if ($needDownload) {
        $tempDir = Join-Path ([IO.Path]::GetTempPath()) ("dart-fgd-" + [Guid]::NewGuid().ToString("N").Substring(0, 8))
        New-Item -ItemType Directory -Force -Path $tempDir | Out-Null
        $compileDir = $tempDir

        $headers = @{ "User-Agent" = "dart-build" }
        if ($env:GITHUB_TOKEN) { $headers["Authorization"] = "Bearer $($env:GITHUB_TOKEN)" }

        Write-Host "Fetching latest MetaCubeX/meta-rules-dat (geoip.dat & geosite.dat)..." -ForegroundColor Yellow
        $geoRel = Invoke-RestMethod -Uri "https://api.github.com/repos/MetaCubeX/meta-rules-dat/releases/latest" -Headers $headers
        foreach ($file in @("geoip.dat", "geosite.dat")) {
            $asset = $geoRel.assets | Where-Object { $_.name -eq $file } | Select-Object -First 1
            if (-not $asset) { throw "Release $($geoRel.tag_name) is missing $file." }
            $expectedSha = Get-AssetSha256 $asset
            $dest = Join-Path $tempDir $file
            Write-Host "  Downloading $file ($($geoRel.tag_name))..." -ForegroundColor DarkGray
            Invoke-WebRequest -Uri $asset.browser_download_url -OutFile $dest -Headers @{ "User-Agent" = "dart-build" }
            Assert-Sha256 $dest $expectedSha
        }
    } else {
        Write-Host "Using local GeoData inputs from $compileDir" -ForegroundColor DarkGray
    }

    Write-Host "Compiling $OutputPath with fletch.exe..." -ForegroundColor Cyan
    $compileOut = & $FletchExe geodata compile -d $compileDir -o $OutputPath
    if ($LASTEXITCODE -ne 0) {
        throw "fletch geodata compile failed with exit code $LASTEXITCODE."
    }

    $inspectOut = & $FletchExe geodata inspect $OutputPath
    if ($LASTEXITCODE -ne 0) {
        throw "fletch geodata inspect verification failed with exit code $LASTEXITCODE."
    }

    $info = Get-Item $OutputPath
    $sizeMb = [Math]::Round($info.Length / 1MB, 2)
    $sha = (Get-FileHash -Path $OutputPath -Algorithm SHA256).Hash.ToLowerInvariant()

    Write-Host "Pre-compiled fletch.fgd ready:" -ForegroundColor Green
    Write-Host "  Path   : $OutputPath"
    Write-Host "  Size   : $sizeMb MB ($($info.Length) bytes)"
    Write-Host "  SHA256 : $sha"
    if ($compileOut) {
        Write-Host ($compileOut -join "`n") -ForegroundColor DarkGray
    }
} finally {
    if ($tempDir -and (Test-Path $tempDir)) {
        Remove-Item -Recurse -Force $tempDir -ErrorAction SilentlyContinue
    }
}
