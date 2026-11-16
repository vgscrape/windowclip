# Headless smoke test: builds, then records, buffers and exports from real windows, and checks no ffmpeg is left behind.
# Usage: pwsh tools/smoke.ps1 [-Window <process name of a window that is visibly redrawing>] [-Long] [-Mic <name part>] [-Silent <process>]
# Task Manager redraws every second, so it is the default target. Covered browser windows send no frames (see README).
param([string]$Window = 'Taskmgr', [string]$Silent = '', [switch]$Long, [string]$Mic = '')

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
dotnet build "$root" -c Release -nologo -v q | Out-Null
if ($LASTEXITCODE) { throw 'build failed' }
$exe = Join-Path $root 'bin\Release\net10.0-windows10.0.19041.0\WindowClip.exe'
$out = Join-Path $env:LOCALAPPDATA 'Temp\windowclip-smoke'
Remove-Item $out -Recurse -ErrorAction SilentlyContinue

if ($Window -eq 'Taskmgr' -and -not (Get-Process Taskmgr -ErrorAction SilentlyContinue)) { Start-Process taskmgr; Start-Sleep 2 }
$hwnd = (Get-Process $Window | Where-Object MainWindowHandle -ne 0 | Select-Object -First 1).MainWindowHandle.ToInt64()
if (-not $hwnd) { throw "no window for process $Window" }

$failed = 0
function Probe([string[]]$a) {
    $text = & $exe --test @a | Out-String
    Write-Host $text.Trim()
    if ($LASTEXITCODE) { $script:failed++ }
    return $text
}

$rec = Probe @('record', $hwnd, 4, $out)
Probe @('buffer', $hwnd, 12, 6, $out) | Out-Null
$clip = if ($rec -match '-> (\S+\.mp4)') { $Matches[1] } else { '' }
if (Test-Path $clip) {
    Probe @('export', $clip) | Out-Null
    # The editor on that clip and on its own exports: a trimmed MP4 to GIF, a muted WebM cut, and a GIF opened as the source.
    Probe @('editor', $clip, (Join-Path $out 'ed1'), 0.5, 2.5, 'Gif') | Out-Null
    $webm = [IO.Path]::ChangeExtension($clip, '.webm'); $gif = [IO.Path]::ChangeExtension($clip, '.gif')
    if (Test-Path $webm) { Probe @('editor', $webm, (Join-Path $out 'ed2'), 1, 3, 'Webm', 'mute') | Out-Null }
    if (Test-Path $gif) { Probe @('editor', $gif, (Join-Path $out 'ed3'), 0.5, 2, 'Webm') | Out-Null }
}

# Whole monitor with system audio, and a buffer kept longer than the old 30 s cap (40 s kept from a 45 s run).
Probe @('record', 'screen:1', 3, $out, 'System') | Out-Null
if ($Long) { Probe @('buffer', $hwnd, 45, 40, $out) | Out-Null }
Probe @('sync', $out) | Out-Null
# -Mic fifine: records monitor 1 with system sound plus the first microphone whose name contains that text.
if ($Mic) { Probe @('record', 'screen:1', 3, $out, "System+Mic=$Mic") | Out-Null }
# The tray app end to end: hotkey, Space in the picker, hotkey, popup GIF button, Settings Save. Needs WindowClip itself not running.
Probe @('tray', $out) | Out-Null
Probe @('settings', (Join-Path $out 'settings.png')) | Out-Null

if ($Silent) {
    # A window that sends no frames must fail fast with the explanation, not hang.
    $sh = (Get-Process $Silent | Where-Object MainWindowHandle -ne 0 | Select-Object -First 1).MainWindowHandle.ToInt64()
    $t = & $exe --test record $sh 2 $out | Out-String
    if ($t -match "hasn't sent a frame") { Write-Host "OK silent window reported: $($t.Trim())" } else { Write-Host "FAIL silent window: $t"; $failed++ }
}

$left = @(Get-Process ffmpeg -ErrorAction SilentlyContinue).Count
if ($left) { Write-Host "FAIL $left ffmpeg process(es) left running"; $failed++ } else { Write-Host 'OK no ffmpeg left running' }

if ($failed) { Write-Host "$failed probe(s) failed"; exit 1 }
Write-Host 'smoke passed'
