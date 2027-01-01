param([Parameter(Mandatory=$true)][string]$Executable)
$ErrorActionPreference='Stop'
$exe=(Resolve-Path -LiteralPath $Executable).Path
if (-not ('EasydictPreview.Windows' -as [type])) {
Add-Type @"
using System;
using System.Runtime.InteropServices;
namespace EasydictPreview {
public static class Windows {
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after,string cls,string title);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd,out uint pid);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool PostMessageW(IntPtr hwnd,uint msg,IntPtr wp,IntPtr lp);
    public static IntPtr Find(uint owner,string title) {
        IntPtr h=IntPtr.Zero;
        while ((h=FindWindowEx(IntPtr.Zero,h,null,title))!=IntPtr.Zero) {
            uint pid; GetWindowThreadProcessId(h,out pid);
            if (pid==owner) return h;
        }
        return IntPtr.Zero;
    }
}
}
"@
}
function Wait-EasydictCondition([string]$step,[scriptblock]$test) {
    $timer=[Diagnostics.Stopwatch]::StartNew()
    do {
        if ($app.HasExited) {throw "Preview exited during $step"}
        if (& $test) {Write-Output "OK $step";return}
        Start-Sleep -Milliseconds 75
    } while ($timer.Elapsed.TotalSeconds -lt 8)
    throw "Timed out during $step"
}
function Get-EasydictWindow { [EasydictPreview.Windows]::Find($app.Id,'Easydict · Rust rewrite') }
function Test-EasydictVisible { [EasydictPreview.Windows]::IsWindowVisible((Get-EasydictWindow)) }
function Send-EasydictMessage([IntPtr]$handle,[uint32]$msg,[int]$wp,[int]$lp) {
    if ($handle -eq [IntPtr]::Zero -or ![EasydictPreview.Windows]::PostMessageW($handle,$msg,[IntPtr]$wp,[IntPtr]$lp)) {
        throw 'Could not send test message'
    }
}
$folder=Join-Path ([IO.Path]::GetTempPath()) ("easydict-preview-test-"+[guid]::NewGuid())
$data=Join-Path $folder 'Easydict'
[void][IO.Directory]::CreateDirectory($data)
[IO.File]::WriteAllText((Join-Path $data 'settings.json'),'{"MinimizeToTray":true,"MinimizeToTrayOnStartup":true,"CloseToBackground":true}')
$info=[Diagnostics.ProcessStartInfo]::new($exe,'--startup')
$info.UseShellExecute=$false
$info.EnvironmentVariables['LOCALAPPDATA']=$folder
$app=[Diagnostics.Process]::Start($info)
try {
    Wait-EasydictCondition 'Explorer registration' {
        [EasydictPreview.Windows]::Find($app.Id,'EasydictRustTray') -ne [IntPtr]::Zero
    }
    Start-Sleep -Milliseconds 500
    $tray=[EasydictPreview.Windows]::Find($app.Id,'EasydictRustTray')
    if ($tray -eq [IntPtr]::Zero -or (Test-EasydictVisible)) { throw 'Tray startup did not stay hidden' }
    Send-EasydictMessage $tray 0x8311 1 0x202
    Wait-EasydictCondition 'tray click' {Test-EasydictVisible}
    Send-EasydictMessage (Get-EasydictWindow) 0x112 0xf020 0
    Wait-EasydictCondition 'minimize to tray' {!(Test-EasydictVisible)}
    Send-EasydictMessage $tray 0x8311 1 0x203
    Wait-EasydictCondition 'tray double click' {(Test-EasydictVisible) -and ![EasydictPreview.Windows]::IsIconic((Get-EasydictWindow))}
    Send-EasydictMessage (Get-EasydictWindow) 0x10 0 0
    Wait-EasydictCondition 'background close' {!(Test-EasydictVisible)}
    $info.Arguments=''
    $second=[Diagnostics.Process]::Start($info)
    try {
        if (!$second.WaitForExit(8000) -or $second.ExitCode -ne 0) {throw 'Second launch failed'}
    } finally {
        if (!$second.HasExited) {$second.Kill();$second.WaitForExit()}
        $second.Dispose()
    }
    Wait-EasydictCondition 'secondary launch restores primary' {Test-EasydictVisible}
} finally {
    if (!$app.HasExited) {$app.Kill();$app.WaitForExit()}
    $app.Dispose()
}
