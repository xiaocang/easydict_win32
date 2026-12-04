# Local recording helper for task #38 (OpenAI model refresh).
#
# It owns three things that are about the capture, not about the scenario:
#
#  * The desktop is cleared first. The demo rule is "a blank desktop, so only the app under test is in
#    the frame"; the other windows on this machine (a proxy dashboard, browsers) would otherwise be
#    recorded, and one of them is topmost and draws over the app.
#  * The whole desktop is captured, not the app window. EasyDict is WinUI 3 and draws through
#    DirectComposition: gdigrab's window-title path records its GDI surface and yields white frames,
#    while `desktop` records the composed result. This build of FFmpeg has no `hwnd=` option for
#    gdigrab at all (checked with `ffmpeg -h demuxer=gdigrab`), so the window can only be pinned by
#    clearing everything else and asking the app to sit on top.
#  * The app is raised above everything for the duration of the capture.
#
# Run with pwsh 7: pwsh -NoProfile -File scripts/record-openai-models.ps1
param(
    [string]$ScenarioName = 'openai-model-refresh',
    [string]$TestFilter = 'FullyQualifiedName~OpenAIModelRefresh_FillsProfileEditorFromLiveCatalog',
    [string]$OutputDir = 'artifacts/ui-demos',
    [string]$CaptureTarget = 'handshake-window',
    [string]$SourceSha = '',
    [int]$MaxSeconds = 90
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
Set-Location $repo
if ([string]::IsNullOrWhiteSpace($SourceSha)) {
    # Provenance for the recording: the capture must say which commit it shows.
    $SourceSha = (& git rev-parse --short HEAD).Trim()
}
$env:EASYDICT_EXE_PATH = (Resolve-Path 'dotnet/publish/x64/Easydict.WinUI.exe').Path
$env:EASYDICT_UIA_ALLOW_EXE_FALLBACK = '1'

Add-Type -Namespace Capture -Name Win -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc callback, System.IntPtr lParam);
public delegate bool EnumWindowsProc(System.IntPtr hWnd, System.IntPtr lParam);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool IsWindowVisible(System.IntPtr hWnd);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(System.IntPtr hWnd, out uint pid);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool ShowWindow(System.IntPtr hWnd, int cmd);
[System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)] public static extern int GetWindowLong(System.IntPtr hWnd, int index);
[System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)] public static extern int SetWindowLong(System.IntPtr hWnd, int index, int value);
'@

function Clear-DesktopForCapture {
    # Hide every visible top-level window of another process, and drop the topmost flag so a window that
    # re-shows itself cannot end up above the app under test.
    $script:cleared = 0
    $callback = [Capture.Win+EnumWindowsProc]{
        param([System.IntPtr]$hwnd, [System.IntPtr]$lparam)

        $pid2 = [uint32]0
        [void][Capture.Win]::GetWindowThreadProcessId($hwnd, [ref]$pid2)
        if ($pid2 -eq 0 -or $pid2 -eq $PID) { return $true }

        $process = Get-Process -Id $pid2 -ErrorAction SilentlyContinue
        if (-not $process) { return $true }
        if ($process.ProcessName -in @('Easydict.WinUI', 'explorer', 'ShellExperienceHost', 'StartMenuExperienceHost')) { return $true }
        if (-not [Capture.Win]::IsWindowVisible($hwnd)) { return $true }

        $extendedStyle = [Capture.Win]::GetWindowLong($hwnd, -20)
        if ($extendedStyle -band 0x00000008) {
            [void][Capture.Win]::SetWindowLong($hwnd, -20, $extendedStyle -band (-bnot 0x00000008))
        }

        [void][Capture.Win]::ShowWindow($hwnd, 6) # SW_MINIMIZE
        $script:cleared++
        return $true
    }

    [void][Capture.Win]::EnumWindows($callback, [System.IntPtr]::Zero)
    Write-Host "[ui-demo] cleared $script:cleared other window(s) from the capture"
}

Get-Process Easydict.WinUI -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Seconds 2
(New-Object -ComObject Shell.Application).MinimizeAll()
Start-Sleep -Seconds 2
Clear-DesktopForCapture
Start-Sleep -Seconds 2

# FFmpeg reports normal encoder chatter ("Duped color") on stderr, and PowerShell turns any stderr
# write from a native command into a terminating error while ErrorActionPreference is Stop. The recorder
# checks $LASTEXITCODE itself, so let its output through here.
$ErrorActionPreference = 'Continue'
& 'dotnet/scripts/demo/Invoke-UiDemoRecording.ps1' `
    -ScenarioName $ScenarioName `
    -TestFilter $TestFilter `
    -AppExePath 'dotnet/publish/x64/Easydict.WinUI.exe' `
    -OutputDir $OutputDir `
    -CaptureTarget $CaptureTarget `
    -MaxSeconds $MaxSeconds `
    -SourceSha $SourceSha `
    -Scale 0.75 -Speed 1.5 -KeepVideo -Build

