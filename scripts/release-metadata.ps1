param(
    [string]$ReleaseDir = (Join-Path (Split-Path -Parent $PSScriptRoot) "release"),
    [string]$Version = "2.3.4",
    [switch]$IncludeMihomo
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
if (-not (Test-Path $ReleaseDir)) {
    throw "Release directory does not exist: $ReleaseDir"
}

$sbomComponents = @()
$manifestPath = Join-Path $RepoRoot "bin\manifest.json"
if (Test-Path $manifestPath) {
    $manifest = Get-Content $manifestPath -Raw | ConvertFrom-Json
    foreach ($comp in $manifest.components) {
        if (-not $IncludeMihomo) {
            $isMihomoComp = ($comp.name -eq "mihomo") -or
                            ($comp.name -like "meta-rules-dat*") -or
                            ($comp.PSObject.Properties["binaryPath"] -and ([string]$comp.binaryPath).StartsWith("mihomo/", [StringComparison]::OrdinalIgnoreCase))
            if ($isMihomoComp) {
                continue
            }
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

$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$sbom = @{
    bomFormat = "CycloneDX"
    specVersion = "1.5"
    serialNumber = "urn:uuid:$([Guid]::NewGuid().ToString())"
    version = 1
    metadata = @{
        timestamp = [DateTimeOffset]::UtcNow.ToString("O")
        component = @{
            type = "application"
            name = "dart"
            version = $Version
        }
    }
    components = $sbomComponents
}
$sbomJson = ($sbom | ConvertTo-Json -Depth 8) -replace "`r`n", "`n"
[System.IO.File]::WriteAllText((Join-Path $ReleaseDir "sbom.cdx.json"), $sbomJson + "`n", $utf8NoBom)

$checksumLines = @()
Get-ChildItem -Path $ReleaseDir -File | Where-Object { $_.Name -ne "SHA256SUMS.txt" } | Sort-Object Name | ForEach-Object {
    $hash = (Get-FileHash -Path $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    $checksumLines += "$hash  $($_.Name)"
}
$checksumText = ($checksumLines -join "`n") + "`n"
[System.IO.File]::WriteAllText((Join-Path $ReleaseDir "SHA256SUMS.txt"), $checksumText, $utf8NoBom)
Write-Host "Generated SBOM and SHA256SUMS.txt in $ReleaseDir"
