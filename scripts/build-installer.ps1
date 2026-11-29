param(
    [string]$Version = "",
    [switch]$NativeAot,
    [switch]$SkipTests,
    [switch]$SkipFetchCore,
    [switch]$PortableOnly,
    [switch]$SkipDeltaDownload,
    [switch]$UseInnoSetup,
    [string]$PreviousReleaseRepo = "https://github.com/blakebill/dart",
    [string]$GitHubToken = "",
    [string]$IsccPath = ""
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$PublishDir = Join-Path $RepoRoot "publish\Dart"
$ReleaseDir = Join-Path $RepoRoot "release"
$BinDir = Join-Path $RepoRoot "bin"
$MihomoExe = Join-Path $BinDir "mihomo\mihomo.exe"
$IconPath = Join-Path $RepoRoot "build\icon.ico"
$IssScript = Join-Path $RepoRoot "build\Dart.iss"

# Resolve version from Directory.Build.props when not explicitly provided
if ([string]::IsNullOrWhiteSpace($Version)) {
    $propsPath = Join-Path $RepoRoot "Directory.Build.props"
    [xml]$propsXml = Get-Content -Path $propsPath -Raw -Encoding UTF8
    $Version = $propsXml.Project.PropertyGroup.Version.Trim()
}
$Version = $Version.TrimStart('v')
if ([string]::IsNullOrWhiteSpace($Version)) {
    throw "Unable to resolve application version."
}

Write-Host "=== Building Dart Network Control v$Version ===" -ForegroundColor Cyan

if (-not $SkipTests) {
    Write-Host "[1/6] Running unit tests..." -ForegroundColor Yellow
    dotnet test (Join-Path $RepoRoot "tests\Dart.Tests\Dart.Tests.csproj") -c Release -p:Platform=x64
    if ($LASTEXITCODE -ne 0) { throw "Unit tests failed with exit code $LASTEXITCODE." }
}

if (-not $SkipFetchCore -and -not (Test-Path $MihomoExe)) {
    Write-Host "[2/6] Fetching Mihomo core and GeoData..." -ForegroundColor Yellow
    & (Join-Path $PSScriptRoot "fetch-core.ps1")
} elseif (-not (Test-Path $MihomoExe)) {
    Write-Warning "Bundled mihomo.exe not found at $MihomoExe (continuing without pre-bundled core)."
}

Write-Host "[3/6] Publishing self-contained WinUI 3 x64 app..." -ForegroundColor Yellow
if (Test-Path $PublishDir) { Remove-Item -Recurse -Force $PublishDir }
New-Item -ItemType Directory -Force -Path $PublishDir | Out-Null

$publishArgs = @(
    "publish", (Join-Path $RepoRoot "src\Dart.App\Dart.App.csproj"),
    "-c", "Release",
    "-r", "win-x64",
    "--self-contained", "true",
    "-p:Platform=x64",
    "-p:Version=$Version",
    "-o", $PublishDir
)
if ($NativeAot) {
    $publishArgs += "-p:EnableNativeAot=true"
}
& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE." }

# Bundle bin/ (only whitelisted Mihomo binary, GeoData, and metadata; exclude stray local exes and cache.db)
if (Test-Path $BinDir) {
    $destBin = Join-Path $PublishDir "bin"
    $destMihomo = Join-Path $destBin "mihomo"
    New-Item -ItemType Directory -Force -Path $destMihomo | Out-Null

    $manifestSrc = Join-Path $BinDir "manifest.json"
    if (Test-Path $manifestSrc) {
        Copy-Item -Path $manifestSrc -Destination (Join-Path $destBin "manifest.json") -Force
    }

    $srcMihomoDir = Join-Path $BinDir "mihomo"
    if (Test-Path $srcMihomoDir) {
        foreach ($allowedName in @("mihomo.exe", "geoip.dat", "geosite.dat", "country.mmdb", "ASN.mmdb", "geodata-meta.json")) {
            $srcFile = Join-Path $srcMihomoDir $allowedName
            if (Test-Path $srcFile) {
                Copy-Item -Path $srcFile -Destination (Join-Path $destMihomo $allowedName) -Force
            }
        }
    }
}

Write-Host "[4/6] Creating portable archive..." -ForegroundColor Yellow
if (Test-Path $ReleaseDir) { Remove-Item -Recurse -Force $ReleaseDir }
New-Item -ItemType Directory -Force -Path $ReleaseDir | Out-Null
$portableZip = Join-Path $ReleaseDir "Dart.Portable.$Version.win-x64.zip"
Compress-Archive -Path (Join-Path $PublishDir "*") -DestinationPath $portableZip -Force

if (-not $PortableOnly) {
    if ($UseInnoSetup) {
        Write-Host "[5/6] Building backup Inno Setup installer (Dart.Setup.$Version.exe)..." -ForegroundColor Yellow
        $resolvedIscc = $null
        if (-not [string]::IsNullOrWhiteSpace($IsccPath) -and (Test-Path $IsccPath)) {
            $resolvedIscc = $IsccPath
        }
        if (-not $resolvedIscc) {
            $cmd = Get-Command "ISCC.exe" -ErrorAction SilentlyContinue
            if ($cmd) { $resolvedIscc = $cmd.Source }
        }
        if (-not $resolvedIscc) {
            foreach ($candidate in @(
                "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
                "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
                "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
            )) {
                if ($candidate -and (Test-Path $candidate)) {
                    $resolvedIscc = $candidate
                    break
                }
            }
        }

        if (-not $resolvedIscc) {
            throw "Inno Setup 6 (ISCC.exe) not found. Install it with 'winget install JRSoftware.InnoSetup' or omit -UseInnoSetup."
        }

        & $resolvedIscc "/DAppVersion=$Version" "/DSourceDir=$PublishDir" "/DOutputDir=$ReleaseDir" $IssScript
        if ($LASTEXITCODE -ne 0) { throw "ISCC.exe failed with exit code $LASTEXITCODE." }
    } else {
        Write-Host "[5/6] Building Velopack installer and delta packages..." -ForegroundColor Yellow

        $useLocalTool = $false
        $globalVpk = Get-Command "vpk" -ErrorAction SilentlyContinue
        if (Test-Path (Join-Path $RepoRoot "dotnet-tools.json")) {
            Push-Location $RepoRoot
            try {
                & dotnet tool restore | Out-Null
                if ($LASTEXITCODE -eq 0) {
                    $useLocalTool = $true
                }
            } finally {
                Pop-Location
            }
        }
        if (-not $useLocalTool -and -not $globalVpk) {
            throw "Velopack CLI (vpk) not found. Run 'dotnet tool restore' or 'dotnet tool install -g vpk'."
        }

        function Invoke-Vpk {
            param([string[]]$VpkArgs)
            if ($useLocalTool) {
                Push-Location $RepoRoot
                try {
                    & dotnet tool run vpk -- @VpkArgs
                } finally {
                    Pop-Location
                }
            } else {
                & $globalVpk.Source @VpkArgs
            }
        }

        # Download previous Velopack release (if one exists) so vpk pack can compute delta patches
        $preExistingNupkgs = @()
        if (-not $SkipDeltaDownload -and -not [string]::IsNullOrWhiteSpace($PreviousReleaseRepo)) {
            Write-Host "  Checking previous Velopack release from $PreviousReleaseRepo for delta generation..." -ForegroundColor DarkGray
            $dlArgs = @("download", "github", "--repoUrl", $PreviousReleaseRepo, "--channel", "win", "--outputDir", $ReleaseDir)
            if (-not [string]::IsNullOrWhiteSpace($GitHubToken)) {
                $dlArgs += @("--token", $GitHubToken)
            }
            $prevEap = $ErrorActionPreference
            $ErrorActionPreference = "Continue"
            Invoke-Vpk -VpkArgs $dlArgs
            $dlCode = $LASTEXITCODE
            $ErrorActionPreference = $prevEap

            if ($dlCode -eq 0) {
                $preExistingNupkgs = @(Get-ChildItem -Path $ReleaseDir -Filter "*.nupkg" -File | Select-Object -ExpandProperty Name)
                Write-Host ("  Fetched prior release packages ({0} file(s)); delta patch will be generated." -f $preExistingNupkgs.Count) -ForegroundColor DarkGray
            } else {
                Write-Host "  No prior Velopack release found (expected for first Velopack release); building full package only." -ForegroundColor DarkGray
            }
        }

        $packArgs = @(
            "pack",
            "--packId", "Dart",
            "--packVersion", $Version,
            "--packDir", $PublishDir,
            "--packTitle", "Dart Network Control",
            "--packAuthors", "blakebill",
            "--mainExe", "Dart.exe",
            "--icon", $IconPath,
            "--channel", "win",
            "--runtime", "win-x64",
            "--shortcuts", "Desktop,StartMenuRoot",
            "--noPortable",
            "--outputDir", $ReleaseDir
        )
        Invoke-Vpk -VpkArgs $packArgs
        if ($LASTEXITCODE -ne 0) { throw "vpk pack failed with exit code $LASTEXITCODE." }

        # Remove downloaded prior-version .nupkg files so release/ only contains artifacts for $Version
        foreach ($oldPkg in $preExistingNupkgs) {
            if ($oldPkg -notlike "Dart-$Version-*.nupkg") {
                $oldPath = Join-Path $ReleaseDir $oldPkg
                if (Test-Path $oldPath) {
                    Remove-Item -Force $oldPath
                }
            }
        }

        # Remove Velopack's duplicate portable zip and internal CLI upload state file
        foreach ($extraFile in @("Dart-win-Portable.zip", "assets.win.json")) {
            $extraPath = Join-Path $ReleaseDir $extraFile
            if (Test-Path $extraPath) {
                Remove-Item -Force $extraPath
            }
        }
    }
}

Write-Host "[6/6] Generating SHA256SUMS.txt and SBOM..." -ForegroundColor Yellow
& (Join-Path $PSScriptRoot "release-metadata.ps1") -ReleaseDir $ReleaseDir -Version $Version

Write-Host "`nRelease artifacts ready in ${ReleaseDir}:" -ForegroundColor Green
Get-ChildItem -Path $ReleaseDir -File | Sort-Object Name | ForEach-Object {
    $mb = [Math]::Round($_.Length / 1MB, 2)
    Write-Host ("  - {0} ({1} MB)" -f $_.Name, $mb)
}
