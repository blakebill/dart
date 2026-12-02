param(
    [string]$SourceDir = "",
    [string]$OutputPath = "",
    [string]$RulesRepo = $(if ($env:FLETCH_RULES_REPO) { $env:FLETCH_RULES_REPO } else { "blakebill/fletch-rules" }),
    [string]$GitHubToken = "",
    [switch]$Download
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
try {
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
} catch { }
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
    return $null
}

function Get-Sha256FromSumsAsset($release, $assetName) {
    $sumsAsset = $release.assets | Where-Object { $_.name -eq "SHA256SUMS.txt" -or $_.name -eq "SHA256SUMS" } | Select-Object -First 1
    if (-not $sumsAsset) { return $null }
    try {
        $resp = Invoke-WebRequest -Uri $sumsAsset.browser_download_url -UseBasicParsing -Headers @{ "User-Agent" = "dart-build" }
        foreach ($line in ([string]$resp.Content -split "`r?`n")) {
            $trimmed = $line.Trim()
            if ($trimmed -match '^([0-9a-fA-F]{64})\s+\*?(.+)$') {
                $name = $Matches[2].Trim()
                if ($name -eq $assetName -or (Split-Path -Leaf $name) -eq $assetName) {
                    return $Matches[1].ToLowerInvariant()
                }
            }
        }
    } catch { }
    return $null
}

function Assert-Sha256($path, $expected) {
    if ([string]::IsNullOrWhiteSpace($expected)) {
        throw "Missing trusted SHA-256 digest for $(Split-Path -Leaf $path)."
    }
    $actual = (Get-FileHash -Path $path -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actual -ne $expected.ToLowerInvariant()) {
        throw "SHA-256 mismatch for $(Split-Path -Leaf $path): expected $expected, got $actual"
    }
}

function Invoke-FletchNative {
    param([string[]]$FletchArgs)
    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    $lines = @(& $FletchExe @FletchArgs 2>&1)
    $code = $LASTEXITCODE
    $ErrorActionPreference = $prevEap
    return [pscustomobject]@{ ExitCode = $code; Output = $lines }
}

$hasLocalGeoIp = Test-Path (Join-Path $SourceDir "geoip.dat")
$hasLocalGeoSite = Test-Path (Join-Path $SourceDir "geosite.dat")
$needDownload = $Download -or (-not $hasLocalGeoIp) -or (-not $hasLocalGeoSite)

$tempDir = $null

try {
    if ($needDownload) {
        $tempDir = Join-Path ([IO.Path]::GetTempPath()) ("dart-fgd-" + [Guid]::NewGuid().ToString("N").Substring(0, 8))
        New-Item -ItemType Directory -Force -Path $tempDir | Out-Null

        $effectiveToken = if (-not [string]::IsNullOrWhiteSpace($GitHubToken)) { $GitHubToken } else { $env:GITHUB_TOKEN }
        $headers = @{ "User-Agent" = "dart-build" }
        if (-not [string]::IsNullOrWhiteSpace($effectiveToken)) { $headers["Authorization"] = "Bearer $effectiveToken" }

        Write-Host "Fetching latest $RulesRepo (fletch.fgd.zst)..." -ForegroundColor Yellow
        $relUri = "https://api.github.com/repos/$RulesRepo/releases/latest"
        try {
            $rel = Invoke-RestMethod -Uri $relUri -Headers $headers
        } catch {
            $statusCode = $null
            if ($_.Exception.Response) {
                try { $statusCode = [int]$_.Exception.Response.StatusCode } catch { }
            }
            $isAuthScopeErr = ($statusCode -in @(401, 403, 404)) -or ($_.Exception.Message -match '\b(401|403|404)\b')
            if ($headers.ContainsKey("Authorization") -and $isAuthScopeErr) {
                Write-Warning "Authenticated GitHub API call to $relUri returned HTTP $statusCode; retrying unauthenticated for public repository..."
                $rel = Invoke-RestMethod -Uri $relUri -Headers @{ "User-Agent" = "dart-build" }
            } else {
                throw
            }
        }
        $zstAsset = $rel.assets | Where-Object { $_.name -eq "fletch.fgd.zst" } | Select-Object -First 1
        if (-not $zstAsset) {
            throw "Release $($rel.tag_name) in $RulesRepo is missing fletch.fgd.zst."
        }
        $expectedSha = Get-AssetSha256 $zstAsset
        if ([string]::IsNullOrWhiteSpace($expectedSha)) {
            $expectedSha = Get-Sha256FromSumsAsset $rel "fletch.fgd.zst"
        }
        $zstPath = Join-Path $tempDir "fletch.fgd.zst"
        Invoke-WebRequest -Uri $zstAsset.browser_download_url -OutFile $zstPath -Headers @{ "User-Agent" = "dart-build" }
        Assert-Sha256 $zstPath $expectedSha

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

    Write-Host "Pre-compiled fletch.fgd ready:" -ForegroundColor Green
    Write-Host "  Path   : $OutputPath"
    Write-Host "  Size   : $sizeMb MB ($($info.Length) bytes)"
    Write-Host "  SHA256 : $sha"
} finally {
    if ($tempDir -and (Test-Path $tempDir)) {
        Remove-Item -Recurse -Force $tempDir -ErrorAction SilentlyContinue
    }
}
