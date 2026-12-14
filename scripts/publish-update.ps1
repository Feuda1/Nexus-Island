<#
.SYNOPSIS
  Builds the Release app, packs the bin output into a zip, computes its SHA-256
  and writes updates/<channel>.json manifest pointing at a GitHub release asset.
.DESCRIPTION
  Usage:
    scripts/publish-update.ps1 -Version 0.2.0 -Channel Stable [-Notes "…"]
  Then (order matters — the asset must exist before clients can see the manifest):
    1. Create a GitHub release with tag v<Version> and upload artifacts/nexus-island-<Version>-<channel>.zip.
    2. Commit the updated updates/<channel>.json and push (the app reads it via raw.githubusercontent).
  The version must be newer than AppVersionInfo.Current merge order rules (see Nexus.Core VersionComparer);
  bump AppVersionInfo.Current in the same commit as a real release.
#>
param(
    [Parameter(Mandatory = $true)][string]$Version,
    [Parameter(Mandatory = $true)][ValidateSet("Stable", "Preview", "Dev")][string]$Channel,
    [string]$Notes = "Nexus Island $Version ($Channel)"
)

$ErrorActionPreference = "Stop"

if ($Version -notmatch '^\d+\.\d+\.\d+(-[A-Za-z0-9.]+)?$') {
    throw "Version must look like 0.2.0 or 1.0.0-preview.1 (got: $Version)"
}

$root = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot ".."))
$binDir = Join-Path $root "src\NexusIsland\bin\Release\net8.0-windows10.0.19041.0"
$artifacts = Join-Path $root "artifacts"
$updatesDir = Join-Path $root "updates"
$channelLower = $Channel.ToLowerInvariant()
$zipName = "nexus-island-$Version-$channelLower.zip"
$zipPath = Join-Path $artifacts $zipName

& (Join-Path $PSScriptRoot "build.ps1")
if ($LASTEXITCODE -ne 0) { throw "build.ps1 failed" }

New-Item -ItemType Directory -Force -Path $artifacts | Out-Null
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }

# Pack the whole bin output (runtime natives included), PDBs excluded.
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$files = Get-ChildItem -Path $binDir -Recurse -File | Where-Object { $_.Extension -ne ".pdb" }
$archive = [System.IO.Compression.ZipFile]::Open($zipPath, [System.IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($file in $files) {
        $rel = ([System.IO.Path]::GetRelativePath($binDir, $file.FullName)) -replace '\\', '/'
        [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $file.FullName, $rel) | Out-Null
    }
}
finally {
    $archive.Dispose()
}

$sha256 = (Get-FileHash -Path $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
$url = "https://github.com/Feuda1/Nexus-Island/releases/download/v$Version/$zipName"
$manifest = [ordered]@{
    version = $Version
    channel = $Channel
    url     = $url
    sha256  = $sha256
    notes   = $Notes
}
$manifestPath = Join-Path $updatesDir "$channelLower.json"
$manifest | ConvertTo-Json | Set-Content -Path $manifestPath -Encoding UTF8

Write-Host "Zip:      $zipPath"
Write-Host "SHA-256:  $sha256"
Write-Host "Manifest: $manifestPath"
Write-Host ""
Write-Host "Next steps (asset first, manifest second — otherwise clients see a 404):"
Write-Host "  1. Bump AppVersionInfo.Current to $Version (if this is a real release)."
Write-Host "  2. gh release create v$Version $zipPath --title `"Nexus Island $Version`" --notes `"$Notes`""
Write-Host "  3. git add updates/$channelLower.json && git commit && git push"
