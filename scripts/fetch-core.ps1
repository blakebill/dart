param(
    [string]$FletchVersion = $env:FLETCH_VERSION,
    [string]$FletchRepo = $(if ($env:FLETCH_REPO) { $env:FLETCH_REPO } else { "blakebill/fletch" }),
    [string]$MihomoVersion = $env:MIHOMO_VERSION,
    [string]$Arch = $(if ($env:CORE_ARCH) { $env:CORE_ARCH } elseif ($env:MIHOMO_ARCH) { $env:MIHOMO_ARCH } else { "amd64" }),
    [switch]$FletchOnly,
    [switch]$SkipFletch,
    [switch]$SkipMihomo
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$BinDir = Join-Path $RepoRoot "bin"
$FletchDir = Join-Path $BinDir "fletch"
$MihomoDir = Join-Path $BinDir "mihomo"
New-Item -ItemType Directory -Force -Path $BinDir | Out-Null

if ($FletchOnly) {
    $SkipFletch = $false
    $SkipMihomo = $true
}

$Headers = @{ "User-Agent" = "dart-build" }
if ($env:GITHUB_TOKEN) { $Headers["Authorization"] = "Bearer $($env:GITHUB_TOKEN)" }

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

Add-Type -AssemblyName System.IO.Compression.FileSystem
$stageDir = Join-Path $BinDir ".stage-$([Guid]::NewGuid().ToString('N').Substring(0,8))"
New-Item -ItemType Directory -Force -Path $stageDir | Out-Null

$components = @()

try {
    if (-not $SkipFletch) {
        New-Item -ItemType Directory -Force -Path $FletchDir | Out-Null
        Write-Host "Resolving $FletchRepo release..."
        $fletchReleases = Invoke-RestMethod -Uri "https://api.github.com/repos/$FletchRepo/releases?per_page=50" -Headers $Headers
        $selectedFletch = $fletchReleases | Where-Object {
            -not $_.draft -and -not $_.prerelease -and
            ($_.tag_name -match '^v?\d+\.\d+\.\d+$') -and
            (-not $FletchVersion -or $_.tag_name.TrimStart('v').StartsWith($FletchVersion.TrimStart('v')))
        } | Select-Object -First 1

        if (-not $selectedFletch) {
            throw "No matching stable $FletchRepo release found (expected tag vX.Y.Z with asset fletch-windows-$Arch-vX.Y.Z.zip)."
        }

        $fletchVer = $selectedFletch.tag_name.TrimStart('v')
        $fletchZipName = "fletch-windows-$Arch-v$fletchVer.zip"
        $fletchZipAsset = $selectedFletch.assets | Where-Object { $_.name -eq $fletchZipName } | Select-Object -First 1
        if (-not $fletchZipAsset) {
            throw "Asset $fletchZipName not found in $FletchRepo release $($selectedFletch.tag_name)."
        }

        $fletchSha = Get-AssetSha256 $fletchZipAsset
        $fletchStage = Join-Path $stageDir "fletch"
        New-Item -ItemType Directory -Force -Path $fletchStage | Out-Null
        $fletchZipPath = Join-Path $fletchStage $fletchZipName

        Write-Host "Downloading $fletchZipName..."
        Invoke-WebRequest -Uri $fletchZipAsset.browser_download_url -OutFile $fletchZipPath -Headers @{ "User-Agent" = "dart-build" }
        Assert-Sha256 $fletchZipPath $fletchSha

        [System.IO.Compression.ZipFile]::ExtractToDirectory($fletchZipPath, $fletchStage)
        $fletchExeFile = Get-ChildItem -Path $fletchStage -Filter "fletch*.exe" -Recurse | Select-Object -First 1
        if (-not $fletchExeFile) {
            throw "fletch.exe not found after extracting $fletchZipName"
        }

        Copy-Item $fletchExeFile.FullName (Join-Path $FletchDir "fletch.exe") -Force
        Write-Host "Bundled Fletch v$fletchVer in $FletchDir"

        $components += [ordered]@{
            type = "application"
            name = "fletch"
            version = $fletchVer
            repository = "https://github.com/$FletchRepo"
            asset = $fletchZipName
            assetSha256 = $fletchSha
            binaryPath = "fletch/fletch.exe"
        }
    }

    if (-not $SkipMihomo) {
        New-Item -ItemType Directory -Force -Path $MihomoDir | Out-Null
        Write-Host "Resolving blakebill/mihomo release..."
        $releases = Invoke-RestMethod -Uri "https://api.github.com/repos/blakebill/mihomo/releases?per_page=50" -Headers $Headers
        $selected = $releases | Where-Object {
            -not $_.draft -and -not $_.prerelease -and
            ($_.tag_name -match '^v?\d+\.\d+\.\d+-dart\.\d+$') -and
            (-not $MihomoVersion -or $_.tag_name.TrimStart('v').StartsWith($MihomoVersion.TrimStart('v')))
        } | Select-Object -First 1

        if (-not $selected) { throw "No matching stable blakebill/mihomo release found." }
        $ver = $selected.tag_name.TrimStart('v')
        $zipName = "mihomo-windows-$Arch-v$ver.zip"
        $zipAsset = $selected.assets | Where-Object { $_.name -eq $zipName } | Select-Object -First 1
        if (-not $zipAsset) { throw "Asset $zipName not found in release $($selected.tag_name)." }
        $zipSha = Get-AssetSha256 $zipAsset

        $mihomoStage = Join-Path $stageDir "mihomo"
        New-Item -ItemType Directory -Force -Path $mihomoStage | Out-Null
        $zipPath = Join-Path $mihomoStage $zipName

        Write-Host "Downloading $zipName..."
        Invoke-WebRequest -Uri $zipAsset.browser_download_url -OutFile $zipPath -Headers @{ "User-Agent" = "dart-build" }
        Assert-Sha256 $zipPath $zipSha
        [System.IO.Compression.ZipFile]::ExtractToDirectory($zipPath, $mihomoStage)
        $exe = Get-ChildItem -Path $mihomoStage -Filter "mihomo*.exe" -Recurse | Select-Object -First 1
        if (-not $exe) { throw "mihomo.exe not found after extracting $zipName" }
        Copy-Item $exe.FullName (Join-Path $MihomoDir "mihomo.exe") -Force

        Write-Host "Resolving MetaCubeX/meta-rules-dat release..."
        $geoRel = Invoke-RestMethod -Uri "https://api.github.com/repos/MetaCubeX/meta-rules-dat/releases/latest" -Headers $Headers
        $geoMeta = [ordered]@{}
        $components += [ordered]@{
            type = "application"
            name = "mihomo"
            version = $ver
            repository = "https://github.com/blakebill/mihomo"
            license = "GPL-3.0-only"
            asset = $zipName
            assetSha256 = $zipSha
            binaryPath = "mihomo/mihomo.exe"
        }

        foreach ($file in @("geoip.dat", "geosite.dat", "country.mmdb")) {
            $ga = $geoRel.assets | Where-Object { $_.name -eq $file } | Select-Object -First 1
            $gSha = Get-AssetSha256 $ga
            $dest = Join-Path $MihomoDir $file
            Write-Host "Downloading $file..."
            Invoke-WebRequest -Uri $ga.browser_download_url -OutFile $dest -Headers @{ "User-Agent" = "dart-build" }
            Assert-Sha256 $dest $gSha
            $geoMeta[$file] = [ordered]@{ updatedAt = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds() }
            $components += [ordered]@{
                type = "data"
                name = "meta-rules-dat-$([IO.Path]::GetFileNameWithoutExtension($file))"
                version = $geoRel.tag_name.TrimStart('v')
                repository = "https://github.com/MetaCubeX/meta-rules-dat"
                license = "GPL-3.0-only"
                asset = $file
                assetSha256 = $gSha
                binaryPath = "mihomo/$file"
            }
        }

        $utf8NoBom = [System.Text.UTF8Encoding]::new($false)
        $geoMetaJson = (($geoMeta | ConvertTo-Json -Compress) -replace "`r`n", "`n") + "`n"
        [System.IO.File]::WriteAllText((Join-Path $MihomoDir "geodata-meta.json"), $geoMetaJson, $utf8NoBom)

        Write-Host "Bundled Mihomo v$ver and GeoData in $MihomoDir"

        $fletchExe = Join-Path $FletchDir "fletch.exe"
        if (Test-Path $fletchExe) {
            & (Join-Path $PSScriptRoot "build-fgd.ps1") -SourceDir $MihomoDir
        }

        $fileEntries = @()
        if (Test-Path $FletchDir) {
            Get-ChildItem -Path $FletchDir -File | Sort-Object Name | ForEach-Object {
                $fileEntries += [ordered]@{
                    path = "fletch/$($_.Name)"
                    size = $_.Length
                    sha256 = (Get-FileHash -Path $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
                }
            }
        }
        Get-ChildItem -Path $MihomoDir -File | Sort-Object Name | ForEach-Object {
            $fileEntries += [ordered]@{
                path = "mihomo/$($_.Name)"
                size = $_.Length
                sha256 = (Get-FileHash -Path $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
            }
        }

        $manifestJson = (([ordered]@{
            schemaVersion = 1
            components = $components
            files = $fileEntries
        } | ConvertTo-Json -Depth 6) -replace "`r`n", "`n") + "`n"
        [System.IO.File]::WriteAllText((Join-Path $BinDir "manifest.json"), $manifestJson, $utf8NoBom)
    }
} finally {
    if (Test-Path $stageDir) { Remove-Item -Recurse -Force $stageDir -ErrorAction SilentlyContinue }
}
