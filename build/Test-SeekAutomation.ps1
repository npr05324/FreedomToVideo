param(
    [Parameter(Mandatory = $true)]
    [string]$VideoPath,
    [string]$ExePath = "",
    [int]$StartupTimeoutSeconds = 60,
    [double]$SeekToleranceSeconds = 3.0
)

$ErrorActionPreference = "Stop"
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
Add-Type @"
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
public static class FtvNative {
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeoutMs, out IntPtr result);
    [DllImport("user32.dll")]
    public static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out int lpdwProcessId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);
    // WM_NULL with SMTO_ABORTIFHUNG: false when the UI thread no longer pumps messages.
    public static bool IsAlive(IntPtr hWnd, uint timeoutMs) {
        IntPtr result;
        return SendMessageTimeout(hWnd, 0, IntPtr.Zero, IntPtr.Zero, 2, timeoutMs, out result) != IntPtr.Zero;
    }
    public static IntPtr[] FindCandidateWindows(int targetPid) {
        List<IntPtr> matches = new List<IntPtr>();
        EnumWindows(delegate(IntPtr hWnd, IntPtr lParam) {
            int pid;
            GetWindowThreadProcessId(hWnd, out pid);
            if (pid != targetPid || !IsWindowVisible(hWnd)) {
                return true;
            }
            StringBuilder cls = new StringBuilder(256);
            GetClassName(hWnd, cls, cls.Capacity);
            string className = cls.ToString();
            if (className == "UAC_InputIndicatorOverlayWnd" || className == "IME" || className == "MSCTFIME UI") {
                return true;
            }
            if (className.StartsWith("HwndWrapper[FreedomToVideo", StringComparison.Ordinal)) {
                matches.Add(hWnd);
            }
            return true;
        }, IntPtr.Zero);
        return matches.ToArray();
    }
}
"@

if (-not (Test-Path -LiteralPath $VideoPath)) {
    throw "Video not found: $VideoPath"
}
if ([string]::IsNullOrWhiteSpace($ExePath)) {
    $scriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
    $ExePath = Join-Path $scriptRoot "..\artifacts\publish\x64\FreedomToVideo.exe"
}
$ExePath = (Resolve-Path -LiteralPath $ExePath).Path
$appDir = Split-Path -Parent $ExePath
$logPath = Join-Path $appDir "logs\freedomtovideo.log"
$localLogPath = Join-Path $env:LOCALAPPDATA "FreedomToVideo\Logs\freedomtovideo.log"

# Ensure a fresh session log, but never modify the source video.
if (Test-Path -LiteralPath $logPath) { Remove-Item -LiteralPath $logPath -Force -ErrorAction SilentlyContinue }
if (Test-Path -LiteralPath $localLogPath) { Remove-Item -LiteralPath $localLogPath -Force -ErrorAction SilentlyContinue }

$process = $null
$failures = 0
$results = New-Object System.Collections.Generic.List[string]

function Add-Result([string]$Name, [bool]$Pass, [string]$Detail) {
    $prefix = if ($Pass) { "PASS" } else { "FAIL" }
    $line = "$prefix  $Name  $Detail"
    $results.Add($line) | Out-Null
    Write-Host $line
}

function Get-Timeline {
    param([System.Windows.Automation.AutomationElement]$Root)
    $byId = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty,
        "TimelineSlider")
    $match = $Root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $byId)
    if ($null -ne $match) { return $match }
    $condition = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
        [System.Windows.Automation.ControlType]::Slider)
    return $Root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
}

function Get-RangePattern($Slider) {
    return $Slider.GetCurrentPattern([System.Windows.Automation.RangeValuePattern]::Pattern)
}

function Get-Value($Slider) {
    return (Get-RangePattern $Slider).Current.Value
}

function Find-Button {
    param([System.Windows.Automation.AutomationElement]$Root, [string]$Name)
    $type = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
        [System.Windows.Automation.ControlType]::Button)
    $buttons = $Root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $type)
    foreach ($button in $buttons) {
        # Ordinal comparison is required: PowerShell's -eq is culture-sensitive and
        # treats glyphs such as U+23F8/U+23F9 as ignorable, so "⏸" or "⏹" matched the
        # first button with an EMPTY name and the real button was never pressed.
        if ([string]::Equals($button.Current.Name, $Name, [System.StringComparison]::Ordinal)) { return $button }
    }
    return $null
}

function Invoke-Button {
    param([System.Windows.Automation.AutomationElement]$Root, [string]$Name)
    $button = Find-Button $Root $Name
    if ($null -eq $button) { return $false }
    try {
        $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        return $true
    } catch {
        return $false
    }
}

function Find-ButtonByHelp {
    param([System.Windows.Automation.AutomationElement]$Root, [string]$HelpFragment)
    $type = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
        [System.Windows.Automation.ControlType]::Button)
    $buttons = $Root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $type)
    foreach ($button in $buttons) {
        $help = $button.Current.HelpText
        if ($help -and $help.Contains($HelpFragment)) { return $button }
    }
    return $null
}

function Get-TimeTexts {
    param([System.Windows.Automation.AutomationElement]$Root)
    $condition = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
        [System.Windows.Automation.ControlType]::Text)
    $elements = $Root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition)
    $times = @()
    foreach ($element in $elements) {
        if ($element.Current.Name -match '^\d\d:\d\d:\d\d\.\d\d\d$') {
            $times += $element.Current.Name
        }
    }
    return $times
}

try {
    $process = Start-Process -FilePath $ExePath -ArgumentList "`"$VideoPath`"", "--no-analysis-prompt" -PassThru
    $root = $null
    $slider = $null
    $mainHwnd = [IntPtr]::Zero
    $deadline = (Get-Date).AddSeconds($StartupTimeoutSeconds)

    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 1
        $process.Refresh()
        if ($process.HasExited) { throw "Application exited with code $($process.ExitCode)" }
        $candidates = [FtvNative]::FindCandidateWindows($process.Id)
        foreach ($hwnd in $candidates) {
            if ($hwnd -eq [IntPtr]::Zero) { continue }
            try {
                $candidateRoot = [System.Windows.Automation.AutomationElement]::FromHandle($hwnd)
                if ($null -eq $candidateRoot) { continue }
                $candidateSlider = Get-Timeline $candidateRoot
                if ($null -ne $candidateSlider) {
                    $pattern = Get-RangePattern $candidateSlider
                    if ($pattern.Current.Maximum -gt 1) {
                        $mainHwnd = $hwnd
                        $root = $candidateRoot
                        $slider = $candidateSlider
                        break
                    }
                }
            } catch {
                # Ignore transient handles while WPF finishes creating the main window.
            }
        }
        if ($null -ne $slider -and $mainHwnd -ne [IntPtr]::Zero) { break }
    }

    if ($null -eq $slider -or $mainHwnd -eq [IntPtr]::Zero) { throw "Timeline slider was not found." }
    $pattern = Get-RangePattern $slider
    if ($pattern.Current.Maximum -le 1) {
        throw "Timeline never became ready (Maximum=$($pattern.Current.Maximum)). Check the log for a probe/preprocessing error."
    }
    if (-not (Test-Path -LiteralPath $logPath) -and (Test-Path -LiteralPath $localLogPath)) {
        $logPath = $localLogPath
    }

    $duration = [double]$pattern.Current.Maximum
    Add-Result "Open" $true ("duration={0:0.000}s" -f $duration)

    # A healthy MP4 must not be misclassified as a raw elementary stream.
    if (Test-Path -LiteralPath $logPath) {
        $probeLine = Get-Content -LiteralPath $logPath -Encoding UTF8 |
            Select-String -Pattern 'Probe: standard=.* requires=' |
            Select-Object -Last 1
        if ($probeLine) {
            $probeOk = $probeLine.Line -match 'requires=False'
            Add-Result "Probe classification" $probeOk $probeLine.Line.Trim()
            if (-not $probeOk) { $failures++ }
        }
    }

    foreach ($fraction in @(0.10, 0.50, 0.90)) {
        $requested = $duration * $fraction
        $pattern.SetValue($requested)
        Start-Sleep -Seconds 2
        $actual = Get-Value $slider
        $delta = [Math]::Abs($actual - $requested)
        $pass = $delta -le $SeekToleranceSeconds
        if (-not $pass) { $failures++ }
        Add-Result ("Seek {0:P0}" -f $fraction) $pass ("requested={0:0.000}s actual={1:0.000}s delta={2:0.000}s" -f $requested, $actual, $delta)
    }

    # Playback seek path (fast keyframe seek while playing).
    $play = Invoke-Button $root "▶"
    if ($play) {
        Start-Sleep -Seconds 1
        # 300 s for long recordings, the middle of the file for short clips.
        $playTarget = [Math]::Min(300.0, $duration * 0.5)
        $pattern.SetValue($playTarget)
        Start-Sleep -Seconds 2
        $actual = Get-Value $slider
        # Playback keeps running after the seek, so the position may be ahead of the target.
        $delta = $actual - $playTarget
        $pass = ($delta -ge -$SeekToleranceSeconds) -and ($delta -le ($SeekToleranceSeconds + 2.5))
        if (-not $pass) { $failures++ }
        Add-Result ("Playback seek {0:0}s" -f $playTarget) $pass ("actual={0:0.000}s delta={1:0.000}s" -f $actual, $delta)
        Invoke-Button $root "⏸" | Out-Null
        Start-Sleep -Milliseconds 1500
        if (-not [FtvNative]::IsAlive($mainHwnd, 4000)) {
            throw "UI thread froze after pausing during playback."
        }
    } else {
        Add-Result "Playback seek" $false "play button not found"
        $failures++
    }

    # +/- 5 second transport buttons.
    $before = Get-Value $slider
    if (Invoke-Button $root "+5s") {
        Start-Sleep -Seconds 1
        $delta = (Get-Value $slider) - $before
        $pass = [Math]::Abs($delta - 5.0) -le 1.5
        if (-not $pass) { $failures++ }
        Add-Result "+5 seconds" $pass ("delta={0:0.000}s" -f $delta)
    } else {
        Add-Result "+5 seconds" $false "button not found"
        $failures++
    }

    $before = Get-Value $slider
    if (Invoke-Button $root "-5s") {
        Start-Sleep -Seconds 1
        $delta = (Get-Value $slider) - $before
        $pass = [Math]::Abs($delta + 5.0) -le 1.5
        if (-not $pass) { $failures++ }
        Add-Result "-5 seconds" $pass ("delta={0:0.000}s" -f $delta)
    } else {
        Add-Result "-5 seconds" $false "button not found"
        $failures++
    }

    # A-B range and loop. Use percentages for short clips, fixed seconds otherwise.
    $aTarget = if ($duration -gt 100) { 60.0 } else { $duration * 0.25 }
    $bTarget = if ($duration -gt 100) { 90.0 } else { $duration * 0.50 }
    $pattern.SetValue($aTarget)
    Start-Sleep -Milliseconds 700
    $a = (Invoke-Button $root "A 설정") -or (Invoke-Button $root "Set A")
    $pattern.SetValue($bTarget)
    Start-Sleep -Milliseconds 700
    $b = (Invoke-Button $root "B 설정") -or (Invoke-Button $root "Set B")
    $loop = (Invoke-Button $root "A-B 반복") -or (Invoke-Button $root "A-B loop")
    Start-Sleep -Seconds 1
    $loopText = $false
    $textCondition = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
        [System.Windows.Automation.ControlType]::Text)
    $textElements = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $textCondition)
    foreach ($element in $textElements) {
        if ($element.Current.Name -match 'A-B.*(켜짐|on)') { $loopText = $true; break }
    }
    if ($a -and $b -and $loop -and $loopText) {
        Add-Result "A-B loop" $true ("A={0:0.0}s B={1:0.0}s" -f $aTarget, $bTarget)
    } else {
        Add-Result "A-B loop" $false ("A={0} B={1} loop={2} text={3}" -f $a, $b, $loop, $loopText)
        $failures++
    }

    $responding = [FtvNative]::IsAlive($mainHwnd, 4000)
    Add-Result "Responsive after tests" $responding ("responding={0}" -f $responding)
    if (-not $responding) { $failures++ }

    # ------------------------------------------------------------------
    # Freeze regression: pausing, stopping and closing DURING playback.
    # These used to dead-lock the UI thread (broken XAudio2 load in the
    # precision engine, synchronous video callbacks in the VLC engine).
    # The transport button is located by its "(Space)" tooltip because its
    # glyph changes between play and pause.
    # ------------------------------------------------------------------
    $hwnd = $mainHwnd
    $clear = (Invoke-Button $root "구간 해제") -or (Invoke-Button $root "Clear range")
    Start-Sleep -Milliseconds 500

    $playPause = Find-ButtonByHelp $root "(Space)"
    if ($null -eq $playPause) {
        Add-Result "Freeze regression" $false "play/pause button not found"
        $failures++
    } else {
        $invoke = { param($b) $b.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() }

        # Make sure playback is running: the position has to advance.
        $t0 = Get-Value $slider
        Start-Sleep -Milliseconds 1200
        if ([Math]::Abs((Get-Value $slider) - $t0) -lt 0.2) {
            & $invoke $playPause
            Start-Sleep -Milliseconds 1500
        }
        $t1 = Get-Value $slider
        Start-Sleep -Milliseconds 1200
        $advancing = ((Get-Value $slider) - $t1) -gt 0.3

        # Pause while playing.
        & $invoke $playPause
        Start-Sleep -Milliseconds 1500
        $alive = [FtvNative]::IsAlive($hwnd, 4000)
        $p1 = if ($alive) { Get-Value $slider } else { -1 }
        Start-Sleep -Milliseconds 1000
        $p2 = if ($alive) { Get-Value $slider } else { -2 }
        $pass = $advancing -and $alive -and ([Math]::Abs($p2 - $p1) -lt 0.05)
        if (-not $pass) { $failures++ }
        Add-Result "Pause during playback" $pass ("playing={0} responding={1} drift={2:0.000}s" -f $advancing, $alive, ($p2 - $p1))

        if ($alive) {
            # Stop while playing, then play again from the start.
            & $invoke $playPause
            Start-Sleep -Milliseconds 1500
            $stopped = Invoke-Button $root "⏹"
            Start-Sleep -Milliseconds 1500
            $alive = [FtvNative]::IsAlive($hwnd, 4000)
            $atStart = $alive -and ((Get-Value $slider) -lt 1.0)
            $pass = $stopped -and $alive -and $atStart
            if (-not $pass) { $failures++ }
            Add-Result "Stop during playback" $pass ("invoked={0} responding={1} rewound={2}" -f $stopped, $alive, $atStart)
        }

        if ($alive) {
            & $invoke $playPause
            Start-Sleep -Milliseconds 2000
            $replayed = (Get-Value $slider) -gt 0.5
            if (-not $replayed) { $failures++ }
            Add-Result "Play after stop" $replayed ("position={0:0.000}s" -f (Get-Value $slider))

            # Close the window while the video is still playing.
            [FtvNative]::PostMessage($hwnd, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero) | Out-Null
            $exited = $process.WaitForExit(15000)
            if (-not $exited) { $failures++ }
            Add-Result "Close during playback" $exited ("exited={0}" -f $exited)
        }
    }
}
catch {
    Add-Result "Automation" $false $_.Exception.Message
    $failures++
}
finally {
    if ($null -ne $process -and -not $process.HasExited) {
        Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
    }
    Write-Host ""
    Write-Host "Result: $(if ($failures -eq 0) { 'PASS' } else { 'FAIL' }) ($failures failure(s))"
    Write-Host "Log: $logPath"
}

if ($failures -gt 0) { exit 1 } else { exit 0 }
