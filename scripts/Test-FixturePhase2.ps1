[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$EvidenceDirectory
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$launcher = Join-Path $PSScriptRoot 'run-fixture.ps1'
$snapshot = Join-Path $PSScriptRoot '../dotnet/src/Easydict.WinUI/Fixtures/Presets/legacy-copilot.json'
$runId = 'phase2-' + [Guid]::NewGuid().ToString('N')
$evidence = Join-Path ([IO.Path]::GetFullPath($EvidenceDirectory)) $runId
$profileId = 'fixture-legacy-copilot'
$serviceId = "ai-profile:$profileId"
$originalName = 'Fixture legacy Copilot'
$renamedName = "$originalName (renamed)"

function Invoke-FixtureExport {
    param(
        [string]$Name,
        [string]$InstanceId,
        [string]$Scenario,
        [string]$Theme,
        [hashtable]$Options = @{}
    )

    $pngPath = Join-Path $evidence "$Name.png"
    $statePath = Join-Path $evidence "$Name.json"
    & $launcher -InstanceId $InstanceId -ScenarioId $Scenario -Theme $Theme `
        -Width 1024 -Height 800 -DumpPng $pngPath -DumpState $statePath -ExitAfterDump @Options
    if ($LASTEXITCODE -ne 0) {
        throw "$Name exited with code $LASTEXITCODE. Evidence directory is '$evidence'."
    }

    $png = [IO.File]::ReadAllBytes($pngPath)
    if ($png.Length -lt 24 -or [BitConverter]::ToString($png, 0, 8) -cne '89-50-4E-47-0D-0A-1A-0A') {
        throw "$Name did not export a valid PNG header."
    }

    $state = Get-Content -LiteralPath $statePath -Raw | ConvertFrom-Json -AsHashtable
    if ($state.actualTheme -ne $Theme) {
        throw "$Name rendered '$($state.actualTheme)' instead of '$Theme'."
    }
    return $state
}

function Test-ThemeBrushes {
    param([hashtable]$State, [string]$Theme)

    $expected = if ($Theme -eq 'Light') { '#FF262626' } else { '#FFE2E4E9' }
    foreach ($sampleName in 'Resting', 'PointerOver', 'Pressed') {
        $sample = $State.samples[$sampleName]
        if ($sampleName -eq 'Resting') {
            $fields = 'serviceHeader', 'expanderHeader', 'expanderChevron', 'checkedLabel'
            if ($sample.forced -ne $false) { throw 'The resting sample must use native state.' }
        } else {
            $fields = 'serviceHeader', 'expanderHeader', 'expanderChevron', 'checkedLabel'
            if ($sample.forced -ne $true -or $sample.expanderState -cne $sampleName -or
                $sample.checkBoxState -cne "Checked$sampleName") {
                throw "$Theme template did not enter the requested $sampleName state."
            }
        }
        foreach ($field in $fields) {
            if ($sample[$field] -cne $expected) {
                throw "Expected $Theme $sampleName $field to be $expected, found '$($sample[$field])'."
            }
        }
    }
}

function Merge-BrushColor {
    param([string]$Brush, [double[]]$Background)

    if ($Brush -notmatch '^#[0-9A-Fa-f]{8}$') { throw "Invalid rendered brush '$Brush'." }
    $opacity = [Convert]::ToInt32($Brush.Substring(1, 2), 16) / 255.0
    for ($channel = 0; $channel -lt 3; $channel++) {
        $foreground = [Convert]::ToInt32($Brush.Substring(3 + 2 * $channel, 2), 16)
        $foreground * $opacity + $Background[$channel] * (1 - $opacity)
    }
}

function Get-RelativeLuminance {
    param([double[]]$Color)

    $linear = foreach ($channel in $Color) {
        $scaled = $channel / 255.0
        if ($scaled -le 0.04045) { $scaled / 12.92 } else { [Math]::Pow(($scaled + 0.055) / 1.055, 2.4) }
    }
    return 0.2126 * $linear[0] + 0.7152 * $linear[1] + 0.0722 * $linear[2]
}

function Test-LegacyEditor {
    param([hashtable]$State, [string]$ExpectedName)

    if ($State.configuredServiceIds -cnotcontains 'copilot' -or
        $State.configuredServiceIds -cnotcontains $serviceId -or
        @($State.resultCardIds).Count -ne 1 -or $State.resultCardIds[0] -cne 'bing') {
        throw 'The Copilot references did not survive loading or appeared among the rendered result cards.'
    }

    $editor = $State.editor
    if ($editor.profileId -cne $profileId -or $editor.serviceId -cne $serviceId -or
        $editor.profileName -cne $ExpectedName -or $editor.enabled -ne $true -or
        $editor.configurationCount -ne 0 -or $editor.providerFields -ne 0 -or
        $editor.editorVisible -ne $true -or $editor.noticeVisible -ne $true -or
        [string]::IsNullOrWhiteSpace($editor.noticeText)) {
        throw "The unavailable provider editor did not render the enabled '$ExpectedName' profile."
    }

    if ($State.canvasBackground -notmatch '^#FF[0-9A-Fa-f]{6}$') { throw 'The fixture canvas needs an opaque background.' }
    $canvas = Merge-BrushColor $State.canvasBackground @(0, 0, 0)
    $background = Merge-BrushColor $editor.editorBackground $canvas
    $foreground = Merge-BrushColor $editor.noticeForeground $background
    $foregroundLuminance = Get-RelativeLuminance $foreground
    $backgroundLuminance = Get-RelativeLuminance $background
    $contrast = ([Math]::Max($foregroundLuminance, $backgroundLuminance) + 0.05) /
        ([Math]::Min($foregroundLuminance, $backgroundLuminance) + 0.05)
    if ($contrast -lt 4.5) {
        throw "Expected notice contrast of at least 4.5:1, measured $contrast."
    }
}

function Test-WordClickScenario {
    param([hashtable]$State, [string]$Action, [string[]]$RequiredTrue)

    if ($State.actualTheme -cne 'Light' -or $State.translatedText -cne '今天的天气怎么样？') {
        throw "The $Action run did not render the card.word-click fixture."
    }
    foreach ($field in $RequiredTrue) {
        if ($State[$field] -ne $true) {
            throw "The $Action run expected '$field' to be true, found '$($State[$field])'."
        }
    }
    if ($State.hasPendingDemoPress -ne $false -or $null -ne $State.pendingDemoPointerId) {
        throw "The $Action run left a pointer press pending after it finished."
    }
    if ($State.demoSelectionDragActive -ne $false) {
        throw "The $Action run left a selection drag active."
    }
}

function Test-MarkdownTimeoutScenario {
    param([hashtable]$State, [string]$Action, [switch]$ExpectFallback, [switch]$ExpectRawSwitch)

    if ($State.markdownViewVisible -ne $false -or $State.rawTextVisible -ne $true) {
        throw "The $Action run did not end on raw text " +
            "(markdown=$($State.markdownViewVisible), raw=$($State.rawTextVisible))."
    }
    if ($State.displayText -notmatch 'Fixture timeout fallback') {
        throw "The $Action run exported '$($State.displayText)' instead of the timeout preset text."
    }

    # distinguish the document's own timeout fallback from an action that switched the card to raw
    # text: only the fallback keeps rendering enabled and reports the matching request token.
    if ($ExpectFallback) {
        if ($State.fallbackReached -ne $true) {
            throw "The $Action run exported before the timeout fallback reached the current render token."
        }
        if ($State.markdownEnabled -ne $true) {
            throw "The $Action run reported the timeout fallback but rendering is disabled."
        }
    }
    if ($ExpectRawSwitch -and $State.markdownEnabled -ne $false) {
        throw "The $Action run switched to raw text but still reports rendering enabled."
    }
}

foreach ($theme in 'Light', 'Dark') {
    $themeId = $theme.ToLowerInvariant()
    $gallery = Invoke-FixtureExport "theme-$themeId" "$runId-$themeId" 'theme.brushes-gallery' $theme
    Test-ThemeBrushes $gallery $theme
}

$wordInstance = "$runId-word"
$canceled = Invoke-FixtureExport 'word-cancel-then-hover' "$wordInstance-cancel" 'card.word-click' Light `
    @{ Preset = 'word-click'; Action = 'cancel-then-hover' }
Test-WordClickScenario $canceled 'cancel-then-hover' @('canceledPressCleared', 'hoverSelectedAfterCancel')

$otherCancel = Invoke-FixtureExport 'word-other-cancel' "$wordInstance-other" 'card.word-click' Light `
    @{ Preset = 'word-click'; Action = 'other-cancel' }
Test-WordClickScenario $otherCancel 'other-cancel' @('otherCancelKeptClick')

$transfer = Invoke-FixtureExport 'word-transfer-then-drag' "$wordInstance-transfer" 'card.word-click' Light `
    @{ Preset = 'word-click'; Action = 'transfer-then-drag' }
Test-WordClickScenario $transfer 'transfer-then-drag' `
    @('transferKeptPress', 'transferKeptDrag', 'transferDragFinished', 'transferKeptSelection')
if ($transfer.transferSelectionLength -lt 2) {
    throw "The transfer-then-drag run released a collapsed selection of $($transfer.transferSelectionLength) characters."
}

$captured = Invoke-FixtureExport 'word-captured-release' "$wordInstance-captured" 'card.word-click' Light `
    @{ Preset = 'word-click'; Action = 'captured-release' }
Test-WordClickScenario $captured 'captured-release' @('capturedReleaseHandled', 'capturedReleaseSelected')
if ($captured.selectedWordId -cne 'ideas') {
    throw "The captured-release run ended on word '$($captured.selectedWordId)' instead of 'ideas'."
}

# The same pointer actions without --preset: nothing else forces the layout, so this fails unless the
# host waits for real word rectangles before it presses.
$noPresetOther = Invoke-FixtureExport 'word-other-cancel-no-preset' "$wordInstance-other-np" 'card.word-click' Light `
    @{ Action = 'other-cancel' }
Test-WordClickScenario $noPresetOther 'other-cancel (no preset)' @('otherCancelKeptClick')

$noPresetCaptured = Invoke-FixtureExport 'word-captured-release-no-preset' "$wordInstance-captured-np" 'card.word-click' Light `
    @{ Action = 'captured-release' }
Test-WordClickScenario $noPresetCaptured 'captured-release (no preset)' @('capturedReleaseHandled', 'capturedReleaseSelected')

# A press on the header copy button must not be mistaken for a card blank-area click, which would
# steal the button's pointer and stop its Click from firing.
$buttonPress = Invoke-FixtureExport 'word-button-press' "$wordInstance-button" 'card.word-click' Light `
    @{ Action = 'button-press' }
Test-WordClickScenario $buttonPress 'button-press' @('buttonPressIgnored')

# The timeout preset is exported after its fallback is observable; with toggle-raw the action ends
# the render the preset was waiting on, so the host must wait on the state the action left behind.
$markdownTimeout = Invoke-FixtureExport 'markdown-timeout-fallback' "$runId-md-timeout" 'card.markdown-latex' Light `
    @{ Preset = 'timeout-fallback' }
Test-MarkdownTimeoutScenario $markdownTimeout 'timeout-fallback' -ExpectFallback

# An unavailable WebView2 runtime can report a failure before the render call returns.
# The timeout fixture must retain that request's fallback state.
$previousWebViewFolder = $env:WEBVIEW2_BROWSER_EXECUTABLE_FOLDER
try {
    $env:WEBVIEW2_BROWSER_EXECUTABLE_FOLDER = Join-Path $evidence 'missing-webview-runtime'
    $markdownUnavailable = Invoke-FixtureExport 'markdown-unavailable-webview' "$runId-md-unavailable" `
        'card.markdown-latex' Light @{ Preset = 'timeout-fallback' }
    Test-MarkdownTimeoutScenario $markdownUnavailable 'timeout-fallback + unavailable WebView2' -ExpectFallback
    if ($markdownUnavailable.displayText -cne $markdownTimeout.displayText) {
        throw 'The unavailable WebView2 fallback changed the fixture text.'
    }
} finally {
    $env:WEBVIEW2_BROWSER_EXECUTABLE_FOLDER = $previousWebViewFolder
}

# font-scale keeps the sizing suppression, so this must still wait for the document's own fallback
# even though its raw text is visible from the first frame.
$markdownTimeoutScale = Invoke-FixtureExport 'markdown-timeout-fallback-font-scale' "$runId-md-timeout-scale" `
    'card.markdown-latex' Light @{ Preset = 'timeout-fallback'; Action = 'font-scale-1.4' }
Test-MarkdownTimeoutScenario $markdownTimeoutScale 'timeout-fallback + font-scale-1.4' -ExpectFallback

$markdownTimeoutRaw = Invoke-FixtureExport 'markdown-timeout-fallback-toggle-raw' "$runId-md-timeout-raw" `
    'card.markdown-latex' Light @{ Preset = 'timeout-fallback'; Action = 'toggle-raw' }
Test-MarkdownTimeoutScenario $markdownTimeoutRaw 'timeout-fallback + toggle-raw' -ExpectRawSwitch

# A second process with the same instance id must be rejected while the first is alive. Both are
# started from the real exe here so the script owns each process handle: a rejection turns into a
# real window if the mutex leaks, and killing only a wrapper PID would leave that window behind.
$fixtureExe = Join-Path $PSScriptRoot '../dotnet/src/Easydict.WinUI/bin/x64/Release/net10.0-windows10.0.22621.0/win-x64/Easydict.WinUI.exe'
$fixtureExe = [IO.Path]::GetFullPath($fixtureExe)
if (-not (Test-Path -LiteralPath $fixtureExe)) {
    throw "Fixture executable not found: $fixtureExe"
}
$mutexInstance = "$runId-mutex"
$sandboxRoot = Join-Path ([IO.Path]::GetTempPath()) "EasydictFixture/$mutexInstance"
$first = $null
$second = $null
try {
    $first = Start-Process -FilePath $fixtureExe -ArgumentList @(
        '--fixture', 'card.word-click', '--instance-id', $mutexInstance,
        '--preset', 'word-click', '--theme', 'light'
    ) -PassThru
    $ready = $false
    for ($attempt = 0; $attempt -lt 60; $attempt++) {
        Start-Sleep -Milliseconds 250
        if (Test-Path -LiteralPath (Join-Path $sandboxRoot 'config/settings.json')) {
            $ready = $true
            break
        }
    }
    if (-not $ready) { throw 'The first fixture instance never created its sandbox.' }
    if ($first.HasExited) { throw "The first fixture instance exited early with code $($first.ExitCode)." }

    # Keep stderr on disk so the rejection message can be checked, not just the exit code.
    $secondLog = Join-Path $evidence 'duplicate-instance.err.log'
    $second = Start-Process -FilePath $fixtureExe -ArgumentList @(
        '--fixture', 'card.word-click', '--instance-id', $mutexInstance,
        '--preset', 'word-click', '--theme', 'light'
    ) -PassThru -RedirectStandardError $secondLog
    if (-not $second.WaitForExit(20000)) {
        throw 'The duplicate fixture instance was not rejected within 20 seconds; it is still running.'
    }
    if ($second.ExitCode -ne 2) {
        throw "The duplicate fixture instance exited with code $($second.ExitCode) instead of 2."
    }
    $rejection = if (Test-Path -LiteralPath $secondLog) { Get-Content -LiteralPath $secondLog -Raw } else { '' }
    if ($rejection -notmatch "Instance '$([Regex]::Escape($mutexInstance))' is already running") {
        throw "The duplicate fixture instance did not report the expected rejection. Log: $rejection"
    }
} finally {
    foreach ($proc in @($second, $first)) {
        if ($proc) {
            $proc.Refresh()
            if (-not $proc.HasExited) {
                Stop-Process -Id $proc.Id -Force
                $proc.WaitForExit(10000) | Out-Null
            }
        }
    }
}

$legacyInstance = "$runId-legacy"
$snapshotHash = (Get-FileHash -LiteralPath $snapshot).Hash
$initial = Invoke-FixtureExport 'legacy-light' $legacyInstance 'config.legacy-copilot' Light @{ Config = $snapshot }
Test-LegacyEditor $initial $originalName
$edited = Invoke-FixtureExport 'legacy-dark-edited' $legacyInstance 'config.legacy-copilot' Dark @{ Action = 'rename-and-save' }
Test-LegacyEditor $edited $renamedName
$reopened = Invoke-FixtureExport 'legacy-dark-reopened' $legacyInstance 'config.legacy-copilot' Dark
Test-LegacyEditor $reopened $renamedName

$saved = Join-Path ([IO.Path]::GetTempPath()) "EasydictFixture/$legacyInstance/config/settings.json"
$settings = Get-Content -LiteralPath $saved -Raw | ConvertFrom-Json -AsHashtable
$profiles = @($settings.AiServiceProfiles)
if ($profiles.Count -ne 1 -or $profiles[0].ProfileId -cne $profileId -or $profiles[0].ServiceId -cne $serviceId -or
    $profiles[0].ProviderType -cne 'copilot' -or $profiles[0].Name -cne $renamedName -or
    $profiles[0].IsEnabled -ne $true -or $profiles[0].Configuration -isnot [System.Collections.IDictionary] -or
    $profiles[0].Configuration.Count -ne 0) {
    throw 'Sandbox settings did not preserve the edited legacy profile.'
}
if ((Get-FileHash -LiteralPath $snapshot).Hash -cne $snapshotHash) {
    throw 'The source configuration snapshot was modified.'
}
Write-Output $evidence
