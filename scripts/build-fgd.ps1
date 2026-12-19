param(
    [string]$SourceDir = "",
    [string]$OutputPath = "",
    [string]$RulesRepo = $(if ($env:FLETCH_RULES_REPO) { $env:FLETCH_RULES_REPO } else { "blakebill/fletch-rules" }),
    [string]$GitHubToken = "",
    [string]$FletchExePath = "",
    [switch]$Download
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
try {
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
} catch { }
$RepoRoot = Split-Path -Parent $PSScriptRoot
$FletchExe = if (-not [string]::IsNullOrWhiteSpace($FletchExePath)) { $FletchExePath } else { Join-Path $RepoRoot "bin\fletch\fletch.exe" }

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
        $manifestPath = Join-Path $binDir "manifest.json"
        $fgdComponent = [ordered]@{
            type = "data"
            name = "fletch-rules-fgd"
            version = $fgdCompVersion
            repository = "https://github.com/$RulesRepo"
            asset = $fgdCompAsset
            assetSha256 = $fgdCompSha
            binaryPath = "fletch/fletch.fgd"
        }
        $mergedComponents = @()
        if (Test-Path $manifestPath) {
            try {
                $existingManifest = Get-Content -Path $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
                foreach ($oldComp in @($existingManifest.components)) {
                    if (-not $oldComp -or -not $oldComp.name -or $oldComp.name -eq "fletch-rules-fgd") { continue }
                    $isLegacyMihomo = ($oldComp.name -eq "mihomo") -or
                                      ($oldComp.name -like "meta-rules-dat*") -or
                                      ($oldComp.PSObject.Properties["binaryPath"] -and ([string]$oldComp.binaryPath).StartsWith("mihomo/", [StringComparison]::OrdinalIgnoreCase))
                    if ($isLegacyMihomo) { continue }
                    $relBin = if ($oldComp.PSObject.Properties["binaryPath"]) { [string]$oldComp.binaryPath } else { "" }
                    if (-not [string]::IsNullOrWhiteSpace($relBin)) {
                        $absBin = Join-Path $binDir ($relBin -replace '/', '\')
                        if (-not (Test-Path $absBin)) { continue }
                    }
                    $mergedComponents += $oldComp
                }
            } catch {
                Write-Warning "Failed to merge existing manifest.json; regenerating fresh manifest."
            }
        }
        $mergedComponents += $fgdComponent

        $fileEntries = @()
        if (Test-Path $fletchDir) {
            Get-ChildItem -Path $fletchDir -File | Sort-Object Name | ForEach-Object {
                $fileEntries += [ordered]@{
                    path = "fletch/$($_.Name)"
                    size = $_.Length
                    sha256 = (Get-FileHash -Path $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
                }
            }
        }

        $utf8NoBom = [System.Text.UTF8Encoding]::new($false)
        $manifestJson = (([ordered]@{
            schemaVersion = 1
            components = $mergedComponents
            files = $fileEntries
        } | ConvertTo-Json -Depth 6) -replace "`r`n", "`n") + "`n"
        [System.IO.File]::WriteAllText($manifestPath, $manifestJson, $utf8NoBom)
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
