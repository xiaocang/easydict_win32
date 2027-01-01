# Measure fresh processes with an isolated profile. The first run warms the OS file cache.
param(
    [string]$Executable = "",
    [ValidateRange(1, 50)][int]$Runs = 7
)
$ErrorActionPreference = "Stop"
if (!$Executable) {
    $targetDir = if ($env:CARGO_TARGET_DIR) { $env:CARGO_TARGET_DIR } else { Join-Path $PSScriptRoot '..\target' }
    $Executable = Join-Path $targetDir 'release\easydict-rust.exe'
}
$exe = (Resolve-Path -LiteralPath $Executable).Path
$profileDir = Join-Path ([IO.Path]::GetTempPath()) ("easydict-startup-" + [guid]::NewGuid())
[void][IO.Directory]::CreateDirectory($profileDir)
$observations = for ($n = 0; $n -le $Runs; $n++) {
    $info = [Diagnostics.ProcessStartInfo]::new($exe)
    $info.UseShellExecute = $false
    $info.EnvironmentVariables['LOCALAPPDATA'] = $profileDir
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $app = [Diagnostics.Process]::Start($info)
    try {
        do {
            $app.Refresh()
            if ($app.HasExited -or $timer.Elapsed.TotalSeconds -gt 20) { throw "Main window did not appear" }
            if ($app.MainWindowHandle -ne 0 -and $app.Responding) { break }
            [Threading.Thread]::Sleep(2)
        } while ($true)
        $elapsed = $timer.Elapsed.TotalMilliseconds
        [Threading.Thread]::Sleep(1000)
        $app.Refresh()
        if ($app.HasExited -or !$app.Responding) { throw "Application exited or stopped responding" }
        if ($n -gt 0) {
            [pscustomobject]@{
                WindowMs = [math]::Round($elapsed, 1)
                PrivateMiB = [math]::Round($app.PrivateMemorySize64 / 1MB, 1)
                WorkingSetMiB = [math]::Round($app.WorkingSet64 / 1MB, 1)
                Threads = $app.Threads.Count
            }
        }
    } finally {
        if (!$app.HasExited) { $app.Kill(); $app.WaitForExit() }
        $app.Dispose()
    }
}
# Only clean up the expected empty ledger and empty test directories.
$data = Join-Path $profileDir 'Easydict'
$ledger = Join-Path $data 'rust-history.json'
if ((Test-Path -LiteralPath $ledger) -and (Get-Content -LiteralPath $ledger -Raw).Trim() -eq '[]') {
    Remove-Item -LiteralPath $ledger
}
foreach ($dir in $data, $profileDir) {
    if ((Test-Path -LiteralPath $dir) -and !(Get-ChildItem -LiteralPath $dir -Force)) {
        Remove-Item -LiteralPath $dir
    }
}
$observations | Format-Table
foreach ($key in "WindowMs", "PrivateMiB", "WorkingSetMiB", "Threads") {
    $values = @($observations | ForEach-Object { $_.$key } | Sort-Object)
    $mid = [int][math]::Floor($Runs / 2)
    $median = ($values[$mid] + $values[$Runs - 1 - $mid]) / 2
    Write-Output "$key median $median"
}
