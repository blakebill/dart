#Requires -Version 7.0

function Get-DartRepoVersion {
    param(
        [Parameter(Mandatory = $true)][string]$RepoRoot,
        [string]$Fallback = "3.3.0"
    )
    $propsPath = Join-Path $RepoRoot "Directory.Build.props"
    if (Test-Path $propsPath) {
        [xml]$propsXml = Get-Content -Path $propsPath -Raw -Encoding UTF8
        $ver = ([string]$propsXml.Project.PropertyGroup.Version).Trim().TrimStart('v', 'V')
        if (-not [string]::IsNullOrWhiteSpace($ver)) { return $ver }
    }
    return $Fallback
}

function Resolve-DartTargetArch {
    param([string]$Arch = "")
    $hostIsArm64 = ($env:PROCESSOR_ARCHITECTURE -ieq "ARM64") -or ($env:PROCESSOR_ARCHITEW6432 -ieq "ARM64")
    $hostArch = $hostIsArm64 ? "arm64" : "x64"
    $rawArch = -not [string]::IsNullOrWhiteSpace($Arch) ? $Arch.Trim().ToLowerInvariant() : $hostArch
    switch ($rawArch) {
        { $_ -in @("x64", "amd64", "x86_64", "win-x64") } {
            return [pscustomobject]@{
                Arch = "x64"
                FletchArch = "amd64"
                Rid = "win-x64"
                MsbuildPlatform = "x64"
                RustTarget = "x86_64-pc-windows-msvc"
                VelopackChannel = "win-x64"
                VelopackNoCoreChannel = "win-x64-nocore"
                ExpectedPeMachine = [uint16]0x8664
                HostArch = $hostArch
                CanExecTarget = ($hostArch -eq "x64") -or ($hostArch -eq "arm64")
            }
        }
        { $_ -in @("arm64", "aarch64", "win-arm64") } {
            return [pscustomobject]@{
                Arch = "arm64"
                FletchArch = "arm64"
                Rid = "win-arm64"
                MsbuildPlatform = "ARM64"
                RustTarget = "aarch64-pc-windows-msvc"
                VelopackChannel = "win-arm64"
                VelopackNoCoreChannel = "win-arm64-nocore"
                ExpectedPeMachine = [uint16]0xAA64
                HostArch = $hostArch
                CanExecTarget = ($hostArch -eq "arm64")
            }
        }
        default {
            throw "Unsupported architecture '$Arch'. Supported values: x64 (amd64) or arm64 (aarch64)."
        }
    }
}

function Assert-DartPeMachine {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][uint16]$ExpectedMachine,
        [Parameter(Mandatory = $true)][string]$Label
    )
    $fs = [System.IO.File]::OpenRead($Path)
    try {
        if ($fs.Length -lt 64) { throw "$Label is too small to be a valid PE executable." }
        $hdr = [byte[]]::new(64)
        $read = $fs.Read($hdr, 0, 64)
        if ($read -lt 64 -or $hdr[0] -ne 0x4D -or $hdr[1] -ne 0x5A) {
            throw "$Label does not have a valid MZ executable header."
        }
        $peOff = [BitConverter]::ToInt32($hdr, 0x3C)
        if ($peOff -lt 64 -or $peOff -gt ($fs.Length - 6)) {
            throw "$Label has an invalid PE header offset ($peOff)."
        }
        [void]$fs.Seek($peOff, [System.IO.SeekOrigin]::Begin)
        $pe = [byte[]]::new(6)
        $peRead = $fs.Read($pe, 0, 6)
        if ($peRead -lt 6 -or $pe[0] -ne 0x50 -or $pe[1] -ne 0x45 -or $pe[2] -ne 0 -or $pe[3] -ne 0) {
            throw "$Label does not have a valid PE signature."
        }
        $machine = [BitConverter]::ToUInt16($pe, 4)
        if ($machine -ne $ExpectedMachine) {
            throw ("{0} architecture mismatch: expected PE machine 0x{1:X4}, got 0x{2:X4}." -f $Label, $ExpectedMachine, $machine)
        }
    } finally {
        $fs.Dispose()
    }
}

function Test-DartFgdHeaderHasAsn {
    param([Parameter(Mandatory = $true)][string]$Path)
    if (-not (Test-Path $Path)) { return $false }
    $fs = [System.IO.File]::OpenRead($Path)
    try {
        if ($fs.Length -lt 64) { return $false }
        $h = [byte[]]::new(64)
        if ($fs.Read($h, 0, 64) -lt 64) { return $false }
        if ($h[0] -ne 0x46 -or $h[1] -ne 0x47 -or $h[2] -ne 0x44) { return $false }
        if ($h[3] -lt 2) { return $false }
        $flags = [BitConverter]::ToUInt32($h, 4)
        $decl = [BitConverter]::ToUInt64($h, 32)
        $asnOff = [BitConverter]::ToUInt64($h, 52)
        $asnLen = [BitConverter]::ToUInt32($h, 60)
        if ($decl -ne [uint64]$fs.Length) { return $false }
        if (($flags -band [uint32]1) -eq 0) { return $false }
        return ($asnOff -ge 64) -and ($asnLen -ge 32) -and ($asnOff -le $decl) -and ($asnLen -le ($decl - $asnOff))
    } finally {
        $fs.Dispose()
    }
}

function Assert-DartFileSha256 {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [string]$Expected
    )
    if ([string]::IsNullOrWhiteSpace($Expected)) {
        throw "Missing trusted SHA-256 digest for $(Split-Path -Leaf $Path)."
    }
    $actual = (Get-FileHash -Path $Path -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actual -ne $Expected.ToLowerInvariant()) {
        throw "SHA-256 mismatch for $(Split-Path -Leaf $Path): expected $Expected, got $actual"
    }
}

function Test-DartGitHubAttestation {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string]$Repo,
        [ValidateSet("auto", "require", "skip")]
        [string]$Policy = "auto",
        [string]$GitHubToken = ""
    )

    $leaf = Split-Path -Leaf $Path
    $normalizedPolicy = $Policy.ToLowerInvariant()

    if ($normalizedPolicy -eq "skip") {
        Write-Host "Skipping GitHub provenance attestation verification for $leaf (-AttestationPolicy skip); SHA-256 verification still enforced."
        return $false
    }

    $ghCmd = Get-Command gh -ErrorAction SilentlyContinue
    if (-not $ghCmd) {
        if ($normalizedPolicy -eq "require") {
            throw "GitHub CLI ('gh') is required to verify build provenance attestation for $leaf from $Repo (strict attestation policy is enabled). Install gh >= 2.49.0 or rerun with -AttestationPolicy skip for legacy local builds."
        }
        Write-Warning "GitHub CLI ('gh') not found on PATH; skipping provenance attestation verification for $leaf (SHA-256 verified)."
        return $false
    }

    $hadGhToken = Test-Path Env:GH_TOKEN
    $prevGhToken = if ($hadGhToken) { $env:GH_TOKEN } else { $null }
    $setTempGhToken = (-not [string]::IsNullOrWhiteSpace($GitHubToken)) -and [string]::IsNullOrWhiteSpace($prevGhToken)
    if ($setTempGhToken) {
        $env:GH_TOKEN = $GitHubToken
    }

    $prevNative = $PSNativeCommandUseErrorActionPreference
    $prevEap = $ErrorActionPreference
    try {
        $PSNativeCommandUseErrorActionPreference = $false
        $ErrorActionPreference = "Continue"
        $verifyLines = @(& $ghCmd.Source attestation verify $Path --repo $Repo 2>&1)
        $verifyCode = $LASTEXITCODE
        $global:LASTEXITCODE = 0
    } finally {
        $ErrorActionPreference = $prevEap
        $PSNativeCommandUseErrorActionPreference = $prevNative
        if ($setTempGhToken) {
            if ($hadGhToken) {
                $env:GH_TOKEN = $prevGhToken
            } else {
                Remove-Item Env:GH_TOKEN -ErrorAction SilentlyContinue
            }
        }
    }

    $verifyText = (($verifyLines | ForEach-Object { [string]$_ }) -join "`n").Trim()
    if ($verifyCode -eq 0) {
        Write-Host "Verified GitHub build provenance attestation for $leaf (repo: $Repo)."
        return $true
    }

    if ($normalizedPolicy -eq "require") {
        $detail = if ([string]::IsNullOrWhiteSpace($verifyText)) { "no output" } else { $verifyText }
        throw "GitHub provenance attestation verification failed for $leaf against $Repo (gh exit code $verifyCode): $detail"
    }

    $isFallbackReason =
        ($verifyText -match 'unknown command\s+"attestation"') -or
        ($verifyText -match 'no attestations found') -or
        ($verifyText -match 'no matching attestations') -or
        ($verifyText -match 'HTTP\s+404') -or
        ($verifyText -match '404\s+Not\s+Found') -or
        ($verifyText -match 'not logged in') -or
        ($verifyText -match 'GH_TOKEN') -or
        ($verifyText -match 'authentication') -or
        ($verifyText -match 'HTTP\s+401') -or
        ($verifyText -match 'HTTP\s+403')

    if ($isFallbackReason) {
        Write-Warning "Skipping provenance attestation for $leaf (repo: $Repo; legacy unattested release or unauthenticated/older gh CLI; SHA-256 verified): $verifyText"
        return $false
    }

    $detail = if ([string]::IsNullOrWhiteSpace($verifyText)) { "no output" } else { $verifyText }
    throw "GitHub provenance attestation verification failed for $leaf against $Repo (gh exit code $verifyCode): $detail"
}

function Invoke-DartGitHubJson {
    param(
        [Parameter(Mandatory = $true)][string]$Uri,
        [hashtable]$Headers = @{ "User-Agent" = "dart-build" }
    )
    try {
        return Invoke-RestMethod -Uri $Uri -Headers $Headers
    } catch {
        $statusCode = $null
        if ($_.Exception.Response) {
            try { $statusCode = [int]$_.Exception.Response.StatusCode } catch { Write-Verbose "Unable to read HTTP status code: $($_.Exception.Message)" }
        }
        $isAuthScopeErr = ($statusCode -in @(401, 403, 404)) -or ($_.Exception.Message -match '\b(401|403|404)\b')
        if ($Headers.ContainsKey("Authorization") -and $isAuthScopeErr) {
            Write-Warning "Authenticated GitHub API call to $Uri returned HTTP $statusCode; retrying unauthenticated for public repository..."
            return Invoke-RestMethod -Uri $Uri -Headers @{ "User-Agent" = "dart-build" }
        }
        throw
    }
}

function Get-DartReleaseAssetSha256 {
    param(
        [Parameter(Mandatory = $true)]$Asset,
        $Release = $null,
        [switch]$AllowMissing
    )
    if ($Asset.digest -and $Asset.digest -match '^sha256:([0-9a-fA-F]{64})$') {
        return $Matches[1].ToLowerInvariant()
    }
    if ($Release -and $Release.assets) {
        $sumsAsset = $Release.assets | Where-Object { $_.name -eq "SHA256SUMS.txt" -or $_.name -eq "SHA256SUMS" } | Select-Object -First 1
        if ($sumsAsset) {
            try {
                $resp = Invoke-WebRequest -Uri $sumsAsset.browser_download_url -Headers @{ "User-Agent" = "dart-build" }
                foreach ($line in ([string]$resp.Content -split "`r?`n")) {
                    $trimmed = $line.Trim()
                    if ($trimmed -match '^([0-9a-fA-F]{64})\s+\*?(.+)$') {
                        $name = $Matches[2].Trim()
                        if ($name -eq $Asset.name -or (Split-Path -Leaf $name) -eq $Asset.name) {
                            return $Matches[1].ToLowerInvariant()
                        }
                    }
                }
            } catch {
                Write-Verbose "Failed to parse checksums from $($sumsAsset.name): $($_.Exception.Message)"
            }
        }
    }
    if ($AllowMissing) { return $null }
    throw "Release asset $($Asset.name) has no trusted SHA-256 digest."
}

function Test-IsRetiredDartComponent {
    param($Component)
    if (-not $Component) { return $true }
    $name = [string]$Component.name
    if ($name -eq "mihomo" -or $name -like "meta-rules-dat*") { return $true }
    if ($Component.PSObject.Properties["binaryPath"] -and
        ([string]$Component.binaryPath).StartsWith("mihomo/", [StringComparison]::OrdinalIgnoreCase)) {
        return $true
    }
    return $false
}

function Update-DartBinManifest {
    [CmdletBinding(SupportsShouldProcess)]
    param(
        [Parameter(Mandatory = $true)][string]$BinDir,
        [Parameter(Mandatory = $true)][object[]]$NewComponents,
        [hashtable]$KnownFileShas = @{},
        $ExistingManifest = $null
    )
    $manifestPath = Join-Path $BinDir "manifest.json"
    $fletchDir = Join-Path $BinDir "fletch"
    $updatedNames = @{}
    $mergedComponents = @()
    foreach ($c in @($NewComponents)) {
        if (-not $c -or -not $c.name) { continue }
        $updatedNames[[string]$c.name] = $true
        $mergedComponents += $c
    }
    if (-not $ExistingManifest -and (Test-Path $manifestPath)) {
        try {
            $ExistingManifest = Get-Content -Path $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
        } catch {
            Write-Warning "Failed to read existing manifest.json; regenerating fresh manifest."
            $ExistingManifest = $null
        }
    }
    if ($ExistingManifest) {
        try {
            foreach ($oldComp in @($ExistingManifest.components)) {
                if (-not $oldComp -or -not $oldComp.name -or $updatedNames.ContainsKey([string]$oldComp.name)) { continue }
                if (Test-IsRetiredDartComponent $oldComp) { continue }
                $relBin = if ($oldComp.PSObject.Properties["binaryPath"]) { [string]$oldComp.binaryPath } else { "" }
                if (-not [string]::IsNullOrWhiteSpace($relBin)) {
                    $absBin = Join-Path $BinDir ($relBin -replace '/', '\')
                    if (-not (Test-Path $absBin)) { continue }
                }
                $mergedComponents += $oldComp
            }
        } catch {
            Write-Warning "Failed to merge existing manifest.json; regenerating fresh manifest."
        }
    }
    $fileEntries = @()
    if (Test-Path $fletchDir) {
        Get-ChildItem -Path $fletchDir -File | Sort-Object Name | ForEach-Object {
            $relPath = "fletch/$($_.Name)"
            $entrySha = if ($KnownFileShas.ContainsKey($relPath) -and -not [string]::IsNullOrWhiteSpace($KnownFileShas[$relPath])) {
                $KnownFileShas[$relPath]
            } else {
                (Get-FileHash -Path $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
            }
            $fileEntries += [ordered]@{
                path = $relPath
                size = $_.Length
                sha256 = $entrySha
            }
        }
    }
    $utf8NoBom = [System.Text.UTF8Encoding]::new($false)
    $manifestJson = (([ordered]@{
        schemaVersion = 1
        components = $mergedComponents
        files = $fileEntries
    } | ConvertTo-Json -Depth 6) -replace "`r`n", "`n") + "`n"
    if ($PSCmdlet.ShouldProcess($manifestPath, "Write binary manifest")) {
        [System.IO.File]::WriteAllText($manifestPath, $manifestJson, $utf8NoBom)
    }
}
