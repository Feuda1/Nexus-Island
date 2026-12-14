<#
.SYNOPSIS
  Dev helper (see TESTING.md): launches the Release build if needed, captures the
  island in Idle state and (by clicking it) in Expanded state, saves PNGs next to
  the script output folder, then stops the app process it started.
#>
param(
    [string]$ExePath = (Join-Path $PSScriptRoot "..\src\NexusIsland\bin\Release\net8.0-windows10.0.19041.0\NexusIsland.exe"),
    [string]$OutDir = (Join-Path $PSScriptRoot "..\artifacts")
)

$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Windows.Forms

Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class MouseNative {
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int X, int Y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, UIntPtr dwExtraInfo);
    public const uint LEFTDOWN = 0x0002;
    public const uint LEFTUP = 0x0004;
}
"@

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

function Save-Capture([string]$Path, [int]$Width = 640, [int]$Height = 720) {
    $bounds = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $cx = [int]($bounds.Width / 2)
    $x = [Math]::Max(0, $cx - [int]($Width / 2))
    $bmp = New-Object System.Drawing.Bitmap $Width, $Height
    $graphics = [System.Drawing.Graphics]::FromImage($bmp)
    $graphics.CopyFromScreen($x, 0, 0, 0, (New-Object System.Drawing.Size($Width, $Height)))
    $bmp.Save($Path, [System.Drawing.Imaging.ImageFormat]::Png)
    $graphics.Dispose(); $bmp.Dispose()
    Write-Host "Saved $Path"
}

function Click-At([int]$X, [int]$Y) {
    [MouseNative]::SetCursorPos($X, $Y) | Out-Null
    Start-Sleep -Milliseconds 150
    [MouseNative]::mouse_event([MouseNative]::LEFTDOWN, 0, 0, 0, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 80
    [MouseNative]::mouse_event([MouseNative]::LEFTUP, 0, 0, 0, [UIntPtr]::Zero)
}

$existing = Get-Process -Name NexusIsland -ErrorAction SilentlyContinue
$startedByUs = $false
if (-not $existing) {
    if (-not (Test-Path $ExePath)) { throw "Exe not found: $ExePath (build first)" }
    Start-Process -FilePath $ExePath | Out-Null
    $startedByUs = $true
    Start-Sleep -Seconds 4
} else {
    Write-Host "NexusIsland already running; reusing it."
}

try {
    $bounds = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $cx = [int]($bounds.Width / 2)

    Save-Capture (Join-Path $OutDir "idle.png")

    # Click the island capsule (top-center) to expand. It has no activation (WS_EX_NOACTIVATE),
    # but mouse down still reaches it because the window sits under the cursor.
    Click-At $cx 34
    Start-Sleep -Seconds 2
    Save-Capture (Join-Path $OutDir "expanded.png")

    Write-Host "Done."
}
finally {
    if ($startedByUs) {
        Get-Process -Name NexusIsland -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
        Write-Host "Stopped NexusIsland process started by this script."
    }
}
