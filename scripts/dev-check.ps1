<#
.SYNOPSIS
  Interaction smoke-check (see TESTING.md): launches the Release build, verifies
  hover expansion, click expansion, and the Ctrl+Alt+N hotkey path (via posted
  WM_HOTKEY, which exercises the same WndProc handler as the real hotkey).
  Prints PASS/FAIL per step and captures artifacts/devcheck-expanded.png.
#>
$ErrorActionPreference = "Continue"
Add-Type -AssemblyName System.Drawing
Add-Type @"
using System;
using System.Runtime.InteropServices;
using System.Text;
public struct RECTDC { public int Left, Top, Right, Bottom; }
public static class WDC {
    public delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr lp);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder sb, int max);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECTDC r);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int X, int Y);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint dx, uint dy, uint data, UIntPtr extra);
}
"@

function Find-Island([int]$PidWanted) {
    $script:found = [IntPtr]::Zero
    $cb = [WDC+EnumProc]{
        param($h, $l)
        [uint32]$wpid = 0
        [WDC]::GetWindowThreadProcessId($h, [ref]$wpid) | Out-Null
        if ($wpid -eq $PidWanted) {
            $sb = New-Object System.Text.StringBuilder 256
            [WDC]::GetWindowText($h, $sb, 256) | Out-Null
            if ($sb.ToString() -eq "Nexus Island") { $script:found = $h }
        }
        return $true
    }
    [WDC]::EnumWindows($cb, [IntPtr]::Zero) | Out-Null
    return $script:found
}
function Rect-Of([IntPtr]$h) {
    $r = New-Object RECTDC
    [WDC]::GetWindowRect($h, [ref]$r) | Out-Null
    return $r
}
function Check([string]$Name, [bool]$Ok) {
    Write-Host "$(if ($Ok) { 'PASS' } else { 'FAIL' }) $Name"
    return $Ok
}

Get-Process NexusIsland -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 1
$exe = Join-Path $PSScriptRoot "..\src\NexusIsland\bin\Release\net8.0-windows10.0.19041.0\NexusIsland.exe"
if (-not (Test-Path $exe)) { throw "Build first: $exe" }
$p = Start-Process -FilePath $exe -PassThru
Start-Sleep -Seconds 4
$hwnd = Find-Island $p.Id
$allOk = $true
if ($hwnd -eq [IntPtr]::Zero) { Write-Host "FAIL island window not found"; exit 1 }

$r = Rect-Of $hwnd
$allOk = (Check "idle visible $($r.Right-$r.Left)x$($r.Bottom-$r.Top)" ([WDC]::IsWindowVisible($hwnd))) -and $allOk

# Hover: park cursor away, then move into the island center.
[WDC]::SetCursorPos(500, 500) | Out-Null
Start-Sleep -Milliseconds 300
$c = Rect-Of $hwnd
$cx = [int](($c.Left + $c.Right) / 2); $cy = [int](($c.Top + $c.Bottom) / 2)
[WDC]::SetCursorPos($cx - 150, $cy) | Out-Null
Start-Sleep -Milliseconds 150
[WDC]::SetCursorPos($cx, $cy) | Out-Null
Start-Sleep -Milliseconds 800
$r = Rect-Of $hwnd
$allOk = (Check "hover expanded (~340 wide, got $($r.Right-$r.Left))" (($r.Right - $r.Left) -ge 300)) -and $allOk

# Click: expand to panel.
[WDC]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero)
Start-Sleep -Milliseconds 80
[WDC]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero)
Start-Sleep -Seconds 2
$r = Rect-Of $hwnd
$allOk = (Check "click expanded (~430x600, got $($r.Right-$r.Left)x$($r.Bottom-$r.Top))" (($r.Right - $r.Left) -ge 400 -and ($r.Bottom - $r.Top) -ge 500)) -and $allOk

# Screenshot of expanded panel (rect-based)
$bmp = New-Object System.Drawing.Bitmap ([Math]::Max(10, $r.Right - $r.Left)), ([Math]::Max(10, $r.Bottom - $r.Top))
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.CopyFromScreen($r.Left, $r.Top, 0, 0, (New-Object System.Drawing.Size($bmp.Width, $bmp.Height)))
$out = Join-Path $PSScriptRoot "..\artifacts\devcheck-expanded.png"
$bmp.Save($out, [System.Drawing.Imaging.ImageFormat]::Png)
$g.Dispose(); $bmp.Dispose()
Write-Host "saved $out"

# Hotkey path: WM_HOTKEY id=1 (Ctrl+Alt+N) toggles hidden; again shows.
[WDC]::PostMessage($hwnd, 0x0312, [IntPtr]1, [IntPtr]::Zero) | Out-Null
Start-Sleep -Milliseconds 500
$visibleAfter = [WDC]::IsWindowVisible($hwnd)
$allOk = (Check "hotkey toggle hides" (-not $visibleAfter)) -and $allOk
[WDC]::PostMessage($hwnd, 0x0312, [IntPtr]1, [IntPtr]::Zero) | Out-Null
Start-Sleep -Milliseconds 500
$allOk = (Check "hotkey toggle shows" ([WDC]::IsWindowVisible($hwnd))) -and $allOk

Get-Process NexusIsland -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Write-Host "$(if ($allOk) { 'ALL PASS' } else { 'SOME FAILED' })"
if (-not $allOk) { exit 1 }
