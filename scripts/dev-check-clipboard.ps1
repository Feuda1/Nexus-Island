<#
.SYNOPSIS
  CLIP-2 runtime check: puts a generated image into the clipboard, starts the
  island, waits for the 2.5s image poll, then verifies an image row landed in
  nexus.db (via python sqlite3, read-only). Restores the previous clipboard text.
  Exit code non-zero on failure.
#>
$ErrorActionPreference = "Continue"
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName PresentationCore

$hadText = $false
$oldText = $null
$oldImage = $null
try {
    if ([System.Windows.Forms.Clipboard]::ContainsText()) { $hadText = $true; $oldText = [System.Windows.Forms.Clipboard]::GetText() }
    if ([System.Windows.Forms.Clipboard]::ContainsImage()) { $oldImage = [System.Windows.Forms.Clipboard]::GetImage() }
} catch { }

function Get-ImageRowCount([string]$DbPath) {
    $python = @(
        (Join-Path $env:LOCALAPPDATA "Programs\Python\Python312\python.exe"),
        (Join-Path $env:LOCALAPPDATA "Programs\Python\Python311\python.exe"),
        (Join-Path $env:LOCALAPPDATA "Programs\Python\Python310\python.exe")
    ) | Where-Object { Test-Path $_ } | Select-Object -First 1
    if (-not $python) { return $null }
    $py = @'
import sqlite3, sys
c = sqlite3.connect('file:' + sys.argv[1] + '?mode=ro', uri=True)
print(c.execute("SELECT COUNT(*) FROM clipboard_items WHERE kind='image'").fetchone()[0])
'@
    $n = ($py | & $python -I - $DbPath 2>$null | Select-Object -Last 1)
    if ($n -match '^\d+$') { return [int]$n }
    return $null
}

$dbEarly = Join-Path $env:APPDATA "NexusIsland\nexus.db"
$before = Get-ImageRowCount $dbEarly

Get-Process NexusIsland -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 1

# Generate a 320x200 gradient test image and put it on the clipboard.
# Random colors per run: identical pixels would hash-collide with a previous
# run and dedup to Moved (row count unchanged) — correct app behavior, bad test.
function Random-Color { [System.Drawing.Color]::FromArgb((Get-Random -Max 256), (Get-Random -Max 256), (Get-Random -Max 256)) }
$bmp = New-Object System.Drawing.Bitmap 320, 200
$g = [System.Drawing.Graphics]::FromImage($bmp)
$brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
    (New-Object System.Drawing.Point(0, 0)),
    (New-Object System.Drawing.Point(320, 200)),
    (Random-Color), (Random-Color))
$g.FillRectangle($brush, 0, 0, 320, 200)
$g.Dispose(); $brush.Dispose()
[System.Windows.Forms.Clipboard]::SetImage($bmp)
$bmp.Dispose()

$exe = Join-Path $PSScriptRoot "..\src\NexusIsland\bin\Release\net8.0-windows10.0.19041.0\NexusIsland.exe"
$p = Start-Process -FilePath $exe -PassThru
Start-Sleep -Seconds 6

$db = Join-Path $env:APPDATA "NexusIsland\nexus.db"
$after = Get-ImageRowCount $db
if ($null -eq $before -or $null -eq $after) {
    $bytes = [IO.File]::ReadAllBytes($db)
    $probe = [Text.Encoding]::ASCII.GetString($bytes).Contains([char]0x89 + "PNG")
    $isPass = $probe
    Write-Host "$(if ($isPass) { 'PASS' } else { 'FAIL' }) clipboard image captured (before=$before after=$after png-probe=$probe)"
} else {
    # Delta, not absolute: a pre-existing image row must not false-PASS this run.
    $isPass = $after -ge ($before + 1)
    Write-Host "$(if ($isPass) { 'PASS' } else { 'FAIL' }) clipboard image captured (before=$before after=$after)"
}

# Restore previous clipboard content so the test leaves no trace for the user.
try {
    if ($oldImage) { [System.Windows.Forms.Clipboard]::SetImage($oldImage) }
    elseif ($hadText) { [System.Windows.Forms.Clipboard]::SetText($oldText) }
} catch { }

Get-Process NexusIsland -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
if (-not $isPass) { exit 1 }
