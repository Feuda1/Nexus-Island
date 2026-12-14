<#
.SYNOPSIS
  External development-loop orchestrator (see ITERATION.md / ROADMAP stage 5).

  Runs ONE development iteration:
    1. build + test the current tree (baseline must be green),
    2. optionally invoke the Claude CLI headless (`claude -p`) with PROJECT_STATE.md
       context to perform the next backlog task,
    3. build + test again, write a report to development/reports/,
    4. commit on success (small, meaningful commit; never on red).

  Safety: exponential backoff on API failure, max attempts per task, single-instance
  lock file (no concurrent iterations), manual stop via Ctrl+C / STOP file,
  continuous mode only when explicitly requested with -Mode Continuous.

.EXAMPLE
  # Single check-only iteration (build+test+report), no agent invoked:
  powershell -ExecutionPolicy Bypass -File scripts/run-iteration.ps1

  # One agent iteration:
  powershell -ExecutionPolicy Bypass -File scripts/run-iteration.ps1 -Agent

  # Continuous loop until STOP file appears or max iterations reached:
  powershell -ExecutionPolicy Bypass -File scripts/run-iteration.ps1 -Mode Continuous -Agent -MaxIterations 10
#>
param(
    [ValidateSet("Single","Continuous","Maintenance","Feature","BugFix","UiRefinement","Performance","Testing")]
    [string]$Mode = "Single",
    [switch]$Agent,
    [int]$MaxIterations = 1,
    [int]$MaxAttempts = 3,
    [string]$Model = ""
)

$ErrorActionPreference = "Continue"
$root = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$lockFile = Join-Path $root "development\.iteration.lock"
$stopFile = Join-Path $root "development\STOP"
$reportsDir = Join-Path $root "development\reports"
New-Item -ItemType Directory -Force -Path $reportsDir | Out-Null

if (Test-Path $lockFile) {
    Write-Host "Another iteration appears to be running (lock: $lockFile). Aborting."
    Write-Host "If it is stale, delete the lock file manually."
    exit 2
}
Set-Content -Path $lockFile -Value "$PID $(Get-Date -Format o)" -Encoding UTF8

function Invoke-Checked([string]$Label, [scriptblock]$Cmd) {
    Write-Host "== $Label =="
    & $Cmd
    if ($LASTEXITCODE -ne 0) { Write-Host "FAILED: $Label (exit $LASTEXITCODE)"; return $false }
    return $true
}

function Invoke-AgentWithBackoff([int]$Attempt) {
    $prompt = @"
You are working on the Nexus Island project in $root.
Read PROJECT_STATE.md and BACKLOG.md. Pick the highest-priority unblocked task.
Implement it minimally, build (scripts/build.ps1), test (scripts/test.ps1),
update PROJECT_STATE.md / BACKLOG.md / CHANGELOG.md, then STOP. Do not commit;
the orchestrator commits on green.
"@
    $delay = [Math]::Min(60, [int][Math]::Pow(2, $Attempt) * 5)
    # fcc-claude is the logged-in wrapper on this machine; plain `claude` is not
    # authenticated in shell context (KI-6). Prefer fcc-claude when present.
    $claudeCmd = if (Get-Command fcc-claude -ErrorAction SilentlyContinue) { "fcc-claude" } else { "claude" }
    for ($try = 1; $try -le $MaxAttempts; $try++) {
        Write-Host "Agent attempt $try via $claudeCmd (model: $(if ($Model) { $Model } else { 'default' }))..."
        $args = @("-p", $prompt, "--permission-mode", "acceptEdits")
        if ($Model) { $args += @("--model", $Model) }
        & $claudeCmd @args
        if ($LASTEXITCODE -eq 0) { return $true }
        Write-Warning "Agent failed (exit $LASTEXITCODE). Backing off ${delay}s..."
        Start-Sleep -Seconds $delay
        $delay = [Math]::Min(300, $delay * 2)
    }
    return $false
}

try {
    $iterations = if ($Mode -eq "Continuous") { $MaxIterations } else { 1 }
    for ($i = 1; $i -le $iterations; $i++) {
        if (Test-Path $stopFile) { Write-Host "STOP file found — ending loop."; break }

        $stamp = Get-Date -Format "yyyyMMdd-HHmmss"
        $report = Join-Path $reportsDir "iteration-$stamp.md"
        $lines = @("# Iteration $stamp (mode=$Mode)", "")

        $baselineOk = (Invoke-Checked "Baseline build" { dotnet build (Join-Path $root "src\NexusIsland\NexusIsland.csproj") -c Release --nologo -v q }) -and
                      (Invoke-Checked "Baseline tests" { dotnet test (Join-Path $root "tests\Nexus.Tests\Nexus.Tests.csproj") -c Release --nologo })
        $lines += "- Baseline green: $baselineOk"
        if (-not $baselineOk) {
            $lines += "- RESULT: baseline red, iteration aborted (fix the tree manually)."
            $lines | Set-Content $report -Encoding UTF8
            Write-Host "Baseline red — report: $report"
            break
        }

        $agentOk = $true
        if ($Agent) {
            if (-not (Get-Command fcc-claude -ErrorAction SilentlyContinue) -and -not (Get-Command claude -ErrorAction SilentlyContinue)) {
                Write-Host "No agent CLI found (fcc-claude/claude) — cannot run agent iteration."
                $lines += "- RESULT: agent CLI missing."
                $lines | Set-Content $report -Encoding UTF8
                break
            }
            $agentOk = Invoke-AgentWithBackoff $i
            $lines += "- Agent ok: $agentOk"
        }

        $afterOk = (Invoke-Checked "Post build" { dotnet build (Join-Path $root "src\NexusIsland\NexusIsland.csproj") -c Release --nologo -v q }) -and
                   (Invoke-Checked "Post tests" { dotnet test (Join-Path $root "tests\Nexus.Tests\Nexus.Tests.csproj") -c Release --nologo })
        $lines += "- Post green: $afterOk"

        if ($agentOk -and $afterOk -and $Agent) {
            Push-Location $root
            git add -A
            $dirty = git status --porcelain
            if ($dirty) {
                git commit -m "iteration $stamp ($Mode): agent changes verified by build+tests" 2>&1 | Out-Host
                $lines += "- Committed."
            } else {
                $lines += "- No changes to commit."
            }
            Pop-Location
        }

        $lines += "- RESULT: $(if ($afterOk) { 'ok' } else { 'FAILED checks' })"
        $lines | Set-Content $report -Encoding UTF8
        Write-Host "Report: $report"

        if (-not $afterOk) { break }
    }
}
finally {
    Remove-Item $lockFile -Force -ErrorAction SilentlyContinue
}
