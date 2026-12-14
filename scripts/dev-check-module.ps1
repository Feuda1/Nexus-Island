<#
.SYNOPSIS
  MOD-1 runtime check: builds runner + sample module, stages the sample into
  %APPDATA%\NexusIsland\modules\sample-clock, launches the island, verifies the
  isolated module reaches Ready, kills the runner process, and verifies the
  island process is still alive afterwards (crash isolation). Cleans up staging.
  Exit code non-zero on failure.
#>
$ErrorActionPreference = "Continue"
$root = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path

function Invoke-Step([string]$Label, [scriptblock]$Cmd) {
    Write-Host "== $Label =="
    & $Cmd
    if ($LASTEXITCODE -ne 0) { Write-Host "FAIL step: $Label"; exit 1 }
}

Invoke-Step "build runner" { dotnet build (Join-Path $root "src\Nexus.ModuleRunner\Nexus.ModuleRunner.csproj") -c Release --nologo -v q }
Invoke-Step "build sample module" { dotnet build (Join-Path $root "modules\sample-clock\Nexus.SampleClock.csproj") -c Release --nologo -v q }
Invoke-Step "build island" { dotnet build (Join-Path $root "src\NexusIsland\NexusIsland.csproj") -c Release --nologo -v q }

$stageDir = Join-Path $env:APPDATA "NexusIsland\modules\sample-clock"
$backupDir = "$stageDir.user-backup"
$hadStage = Test-Path $stageDir
if ($hadStage) { Move-Item $stageDir $backupDir -Force }
New-Item -ItemType Directory -Force -Path $stageDir | Out-Null
Copy-Item (Join-Path $root "modules\sample-clock\manifest.json") $stageDir
Copy-Item (Join-Path $root "modules\sample-clock\bin\Release\net8.0\Nexus.SampleClock.dll") $stageDir
Copy-Item (Join-Path $root "modules\sample-clock\bin\Release\net8.0\Nexus.Core.dll") $stageDir
Write-Host "staged sample module -> $stageDir"

$log = Join-Path $env:APPDATA "NexusIsland\logs\nexus.log"
$linesBefore = if (Test-Path $log) { (Get-Content $log).Count } else { 0 }

Get-Process NexusIsland -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 1
$exe = Join-Path $root "src\NexusIsland\bin\Release\net8.0-windows10.0.19041.0\NexusIsland.exe"
$island = Start-Process -FilePath $exe -PassThru
Start-Sleep -Seconds 7

function New-LogLines {
    if (-not (Test-Path $log)) { return @() }
    $all = Get-Content $log
    if ($all.Count -gt $linesBefore) { return $all[$linesBefore..($all.Count - 1)] }
    return @()
}

$allOk = $true
$ready = (New-LogLines) -match "isolated module sample-clock ready"
Write-Host "$(if ($ready) { 'PASS' } else { 'FAIL' }) isolated module ready"
if (-not $ready) { $allOk = $false }

$runner = Get-Process -Name "Nexus.ModuleRunner" -ErrorAction SilentlyContinue | Select-Object -First 1
Write-Host "$(if ($runner) { 'PASS' } else { 'FAIL' }) runner process alive (pid=$($runner.Id))"
if (-not $runner) { $allOk = $false }

$jobLogged = (New-LogLines) -match "job limits applied"
Write-Host "$(if ($jobLogged) { 'PASS' } else { 'FAIL' }) job object memory limit applied to runner"
if (-not $jobLogged) { $allOk = $false }

if ($runner) {
    Stop-Process -Id $runner.Id -Force -ErrorAction SilentlyContinue
    Write-Host "killed runner pid=$($runner.Id)"
}
Start-Sleep -Seconds 3

$islandAlive = $null -ne (Get-Process -Id $island.Id -ErrorAction SilentlyContinue)
Write-Host "$(if ($islandAlive) { 'PASS' } else { 'FAIL' }) island survived runner kill"
if (-not $islandAlive) { $allOk = $false }

$failedLogged = (New-LogLines) -match "sample-clock exited unexpectedly"
Write-Host "$(if ($failedLogged) { 'PASS' } else { 'FAIL' }) crash logged as isolated failure"
if (-not $failedLogged) { $allOk = $false }

# MOD-3: the host must auto-restart the crashed module (backoff 1s, budget 3):
# a second "ready" line and a live runner process must appear shortly after.
$restarted = $false
for ($i = 0; $i -lt 20 -and -not $restarted; $i++) {
    Start-Sleep -Seconds 1
    $readyCount = ((New-LogLines) -match "isolated module sample-clock ready").Count
    if ($readyCount -ge 2 -and (Get-Process -Name "Nexus.ModuleRunner" -ErrorAction SilentlyContinue)) {
        $restarted = $true
    }
}
Write-Host "$(if ($restarted) { 'PASS' } else { 'FAIL' }) module auto-restarted after crash"
if (-not $restarted) { $allOk = $false }

# Cleanup: stop island, remove staging, restore previous staging if any.
Get-Process NexusIsland -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Remove-Item $stageDir -Recurse -Force -ErrorAction SilentlyContinue
if ($hadStage -and (Test-Path $backupDir)) { Move-Item $backupDir $stageDir -Force }

Write-Host "$(if ($allOk) { 'ALL PASS' } else { 'SOME FAILED' })"
if (-not $allOk) { exit 1 }
