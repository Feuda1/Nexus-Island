<#
.SYNOPSIS
  Runs the xUnit suite (Nexus.Core pure logic). Non-zero exit code on failure.
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File scripts/test.ps1
#>
$ErrorActionPreference = "Stop"
$root = Join-Path $PSScriptRoot ".."
Push-Location $root
try {
    dotnet test tests/Nexus.Tests/Nexus.Tests.csproj -c Release --nologo
    if ($LASTEXITCODE -ne 0) { throw "Tests failed with exit code $LASTEXITCODE" }
    Write-Host "Tests OK."
}
finally { Pop-Location }
