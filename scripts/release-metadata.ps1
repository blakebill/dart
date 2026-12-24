#Requires -Version 7.0
param(
    [string]$ReleaseDir = (Join-Path (Split-Path -Parent $PSScriptRoot) "release"),
    [string]$Version = "3.3.0",
    [string]$Arch = "",
    [switch]$NoBundleCore
)

$ErrorActionPreference = "Stop"
$PSNativeCommandUseErrorActionPreference = $false
$RepoRoot = Split-Path -Parent $PSScriptRoot
if (-not (Test-Path $ReleaseDir)) {
    throw "Release directory does not exist: $ReleaseDir"
}

$archNorm = ""
if (-not [string]::IsNullOrWhiteSpace($Arch)) {
    switch ($Arch.Trim().ToLowerInvariant()) {
        { $_ -in @("x64", "amd64", "x86_64", "win-x64") } { $archNorm = "x64" }
        { $_ -in @("arm64", "aarch64", "win-arm64") } { $archNorm = "arm64" }
        default { throw "Unsupported architecture '$Arch'. Supported values: x64 or arm64." }
    }
}
$sbomFileName = if (-not [string]::IsNullOrWhiteSpace($archNorm)) { "sbom.win-$archNorm.cdx.json" } else { "sbom.cdx.json" }

$sbomComponents = @()
$manifestPath = Join-Path $RepoRoot "bin\manifest.json"
if ((-not $NoBundleCore) -and (Test-Path $manifestPath)) {
    $manifest = Get-Content $manifestPath -Raw | ConvertFrom-Json
    foreach ($comp in $manifest.components) {
        if (-not $comp) { continue }
        $isMihomoComp = ($comp.name -eq "mihomo") -or
                        ($comp.name -like "meta-rules-dat*") -or
                        ($comp.PSObject.Properties["binaryPath"] -and ([string]$comp.binaryPath).StartsWith("mihomo/", [StringComparison]::OrdinalIgnoreCase))
        if ($isMihomoComp) {
            continue
        }
        $entry = @{
            type = $comp.type
            name = $comp.name
            version = $comp.version
            hashes = @(@{ alg = "SHA-256"; content = $comp.assetSha256 })
            externalReferences = @(@{ type = "vcs"; url = $comp.repository })
        }
        if ($comp.PSObject.Properties["license"] -and -not [string]::IsNullOrWhiteSpace($comp.license)) {
            $entry.licenses = @(@{ license = @{ id = $comp.license } })
        }
        $sbomComponents += $entry
    }
}

$utf8NoBom = [System.Text.UTF8Encoding]::new($false)
$metaComponent = [ordered]@{
    type = "application"
    name = "dart"
    version = $Version
}
if (-not [string]::IsNullOrWhiteSpace($archNorm)) {
    $metaComponent["properties"] = @(
        @{ name = "dart:architecture"; value = "win-$archNorm" }
    )
}
$sbom = @{
    bomFormat = "CycloneDX"
    specVersion = "1.5"
    serialNumber = "urn:uuid:$([Guid]::NewGuid().ToString())"
    version = 1
    metadata = @{
        timestamp = [DateTimeOffset]::UtcNow.ToString("O")
        component = $metaComponent
    }
    components = $sbomComponents
}
$sbomJson = ($sbom | ConvertTo-Json -Depth 8) -replace "`r`n", "`n"
[System.IO.File]::WriteAllText((Join-Path $ReleaseDir $sbomFileName), $sbomJson + "`n", $utf8NoBom)

$checksumLines = @()
Get-ChildItem -Path $ReleaseDir -File | Where-Object { $_.Name -ne "SHA256SUMS.txt" } | Sort-Object Name | ForEach-Object {
    $hash = (Get-FileHash -Path $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    $checksumLines += "$hash  $($_.Name)"
}
$checksumText = ($checksumLines -join "`n") + "`n"
[System.IO.File]::WriteAllText((Join-Path $ReleaseDir "SHA256SUMS.txt"), $checksumText, $utf8NoBom)
Write-Host "Generated $sbomFileName and SHA256SUMS.txt in $ReleaseDir"
