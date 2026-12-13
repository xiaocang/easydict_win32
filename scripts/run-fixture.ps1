param(
    [Parameter(Mandatory = $true)]
    [string]$InstanceId,

    [string]$ScenarioId,
    [string]$Preset,
    [ValidateSet("light", "dark")]
    [string]$Theme = "light",
    [int]$Width = 520,
    [int]$Height = 720,
    [double]$FontScale = 1.0,
    [string]$Config,
    [string[]]$Action,
    [string]$DumpPng,
    [string]$DumpState,
    [switch]$ExitAfterDump,
    [switch]$ExpectDuplicateInstanceExit
)

$ErrorActionPreference = "Stop"

$sanitized = (($InstanceId.Trim() -replace '[<>:"/\\|?*]', '-') -replace '^[.\-]+', '') -replace '[.\-]+$', ''
$sanitized = $sanitized.ToLowerInvariant()
if ($sanitized.Length -gt 64) {
    $sanitized = $sanitized.Substring(0, 64)
}
if ([string]::IsNullOrWhiteSpace($sanitized)) {
    throw "InstanceId must contain a usable suffix."
}

$repoRoot = Split-Path -Parent $PSScriptRoot
$source = Join-Path $repoRoot "dotnet\src\Easydict.WinUI\bin\x64\Release\net10.0-windows10.0.22621.0\win-x64\Easydict.WinUI.exe"
if (-not (Test-Path -LiteralPath $source)) {
    throw "Fixture executable not found: $source"
}

$process = $null
$startInfo = $null

function Add-FixtureArgument {
    param([string]$Argument)

    if ($null -ne $startInfo.ArgumentList) {
        $startInfo.ArgumentList.Add($Argument)
        return
    }

    $escaped = ($Argument -creplace '(\\*)"', '$1$1\"') -creplace '(\\+)\z', '$1$1'
    $startInfo.Arguments += if ($startInfo.Arguments) { ' "' + $escaped + '"' } else { '"' + $escaped + '"' }
}

try {
    $startInfo = [System.Diagnostics.ProcessStartInfo]::new()
    $startInfo.FileName = $source
    $startInfo.WorkingDirectory = Split-Path -Parent $source
    $startInfo.UseShellExecute = $false
    $fixtureLogDir = Join-Path ([System.IO.Path]::GetTempPath()) "easydict-fixture"
    New-Item -ItemType Directory -Force -Path $fixtureLogDir | Out-Null
    $startInfo.EnvironmentVariables["EASYDICT_FIXTURE_LOG_DIR"] = $fixtureLogDir
    Add-FixtureArgument "--fixture"
    if ($ScenarioId) {
        Add-FixtureArgument $ScenarioId
    }
    Add-FixtureArgument "--instance-id"
    Add-FixtureArgument $sanitized
    Add-FixtureArgument "--theme"
    Add-FixtureArgument $Theme
    Add-FixtureArgument "--width"
    Add-FixtureArgument ([string]$Width)
    Add-FixtureArgument "--height"
    Add-FixtureArgument ([string]$Height)
    Add-FixtureArgument "--font-scale"
    Add-FixtureArgument ($FontScale.ToString([System.Globalization.CultureInfo]::InvariantCulture))
    if ($Preset) {
        Add-FixtureArgument "--preset"
        Add-FixtureArgument $Preset
    }
    if ($Config) {
        Add-FixtureArgument "--config"
        Add-FixtureArgument (Resolve-Path -LiteralPath $Config).Path
    }
    foreach ($item in $Action) {
        Add-FixtureArgument "--action"
        Add-FixtureArgument $item
    }
    if ($DumpPng) {
        $dumpPngPath = [System.IO.Path]::GetFullPath($DumpPng)
        New-Item -ItemType Directory -Force -Path ([System.IO.Path]::GetDirectoryName($dumpPngPath)) | Out-Null
        Add-FixtureArgument "--dump-png"
        Add-FixtureArgument $dumpPngPath
    }
    if ($DumpState) {
        $dumpStatePath = [System.IO.Path]::GetFullPath($DumpState)
        New-Item -ItemType Directory -Force -Path ([System.IO.Path]::GetDirectoryName($dumpStatePath)) | Out-Null
        Add-FixtureArgument "--dump-state"
        Add-FixtureArgument $dumpStatePath
    }
    if ($ExitAfterDump) {
        Add-FixtureArgument "--exit-after-dump"
    }

    # Windows WinUI resource lookup is tied to the original package/executable layout.
    # An NTFS hard link under an alternate exe name loses ms-appx theme resources.
    # Use the real exe and isolate the instance by --instance-id instead.
    $process = [System.Diagnostics.Process]::Start($startInfo)
    if ($ExpectDuplicateInstanceExit) {
        # A rejected instance must exit on its own, and quickly. The window a second instance
        # would open on success is real, so a missing rejection must time out, not hang.
        if (-not $process.WaitForExit(20000)) {
            throw "A second launch with instance id '$sanitized' was not rejected within 20 seconds; it is still running as pid $($process.Id)."
        }
    }
    elseif ($ExitAfterDump) {
        if (-not $process.WaitForExit(45000)) {
            throw "Fixture '$sanitized' did not exit within 45 seconds."
        }
    } else {
        while (-not $process.HasExited) {
            Start-Sleep -Milliseconds 250
        }
    }
    if ($ExpectDuplicateInstanceExit) {
        if ($process.ExitCode -ne 2) {
            throw "A second launch with instance id '$sanitized' exited with $($process.ExitCode) instead of 2."
        }
        exit 0
    }
    exit $process.ExitCode
} finally {
    if ($process -and -not $process.HasExited) {
        Stop-Process -Id $process.Id -Force
    }
}
