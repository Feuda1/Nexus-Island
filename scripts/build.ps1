<#
.SYNOPSIS
  Builds the whole solution in Release. Fails the build on any error.
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File scripts/build.ps1
#>
param([switch]$CI)

$ErrorActionPreference = "Stop"
$root = Join-Path $PSScriptRoot ".."
Push-Location $root
try {
    dotnet build src/NexusIsland/NexusIsland.csproj -c Release --nologo
    if ($LASTEXITCODE -ne 0) { throw "Build failed with exit code $LASTEXITCODE" }
    Write-Host "Build OK: src/NexusIsland/bin/Release/net8.0-windows10.0.19041.0/NexusIsland.exe"
}
finally { Pop-Location }
