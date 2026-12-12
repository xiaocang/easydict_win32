[CmdletBinding()]
param([Parameter(Mandatory)][string]$EvidenceDirectory)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$launcher = Join-Path $PSScriptRoot 'run-fixture.ps1'
$evidence = Join-Path ([IO.Path]::GetFullPath($EvidenceDirectory)) ('brush-regression-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $evidence | Out-Null
$keys = [ordered]@{
    TextFillColorDisabledBrush = 'secondary'
    ComboBoxHeaderForegroundDisabled = 'secondary'
    ComboBoxHeaderForegroundThemeBrush = 'primary'
    TextControlHeaderForeground = 'primary'
    TextControlHeaderForegroundDisabled = 'secondary'
    TextControlHeaderForegroundThemeBrush = 'primary'
    SliderHeaderForeground = 'primary'
    SliderHeaderForegroundDisabled = 'secondary'
    SliderHeaderForegroundThemeBrush = 'primary'
    RadioButtonsHeaderForeground = 'primary'
    RadioButtonsHeaderForegroundDisabled = 'secondary'
    ToggleSwitchContentForeground = 'primary'
    ToggleSwitchContentForegroundDisabled = 'secondary'
    ToggleSwitchHeaderForeground = 'primary'
    ToggleSwitchHeaderForegroundDisabled = 'secondary'
    ToggleSwitchForegroundThemeBrush = 'primary'
    ToggleSwitchDisabledForegroundThemeBrush = 'secondary'
    ToggleSwitchHeaderForegroundThemeBrush = 'primary'
    ToggleSwitchHeaderDisabledForegroundThemeBrush = 'secondary'
    ExpanderForeground = 'primary'
    ExpanderForegroundPointerOver = 'primary'
    ExpanderForegroundPressed = 'primary'
    ExpanderDisabledForeground = 'secondary'
    ExpanderHeaderForegroundPointerOver = 'primary'
    ExpanderHeaderForegroundPressed = 'primary'
    ExpanderHeaderDisabledForeground = 'secondary'
    ExpanderChevronPointerOverForeground = 'primary'
    ExpanderChevronPressedForeground = 'primary'
    CheckBoxForegroundUnchecked = 'primary'
    CheckBoxForegroundUncheckedPointerOver = 'primary'
    CheckBoxForegroundUncheckedPressed = 'primary'
    CheckBoxForegroundUncheckedDisabled = 'secondary'
    CheckBoxForegroundCheckedPointerOver = 'primary'
    CheckBoxForegroundCheckedPressed = 'primary'
    CheckBoxForegroundCheckedDisabled = 'secondary'
    CheckBoxForegroundIndeterminate = 'primary'
    CheckBoxForegroundIndeterminatePointerOver = 'primary'
    CheckBoxForegroundIndeterminatePressed = 'primary'
    CheckBoxForegroundIndeterminateDisabled = 'secondary'
}
$failures = [System.Collections.Generic.List[string]]::new()
$inventory = [ordered]@{}
$themes = Join-Path $PSScriptRoot '../dotnet/src/Easydict.WinUI/Themes'
foreach ($name in 'Colors','SettingsPageResources','MinimalResources','SavedItems','SavedItemsHighContrast','FluentPresentation') {
    [xml]$xml = Get-Content -LiteralPath (Join-Path $themes "$name.xaml") -Raw
    $ns = [System.Xml.XmlNamespaceManager]::new($xml.NameTable)
    $ns.AddNamespace('x','http://schemas.microsoft.com/winfx/2006/xaml')
    $inventory[$name] = @($keys.Keys | Where-Object { $xml.SelectSingleNode("//*[@x:Key='$_']", $ns) })
}
$inventory | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $evidence 'resource-inventory.json')

function Expected([string]$theme, [string]$scope, [string]$key) {
    if ($scope -eq 'minimal') {
        if ($keys[$key] -eq 'secondary') { return '#FF666666' }
        return '#FF111111'
    }
    if ($keys[$key] -eq 'secondary') {
        if ($theme -eq 'Dark') { return '#FFC8CED8' }
        return '#FF5F6670'
    }
    if ($theme -eq 'Dark') { return '#FFE2E4E9' }
    return '#FF262626'
}

function Check([bool]$ok, [string]$message) {
    if (-not $ok) { $failures.Add($message) }
}

function Run-Case([string]$name, [string]$scope, [string]$start, [string[]]$actions, [string[]]$expectedThemes) {
    $statePath = Join-Path $evidence "$name.json"
    $pngPath = Join-Path $evidence "$name.png"
    $opts = @{}
    if ($actions.Count) { $opts.Action = $actions }
    & $launcher -InstanceId "brush-$name-$([Guid]::NewGuid().ToString('N'))" -ScenarioId 'theme.brushes-regression' -Theme $start -Preset $scope -Width 1600 -Height 1300 -DumpState $statePath -DumpPng $pngPath -ExitAfterDump @opts
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $statePath)) {
        $failures.Add("$name fixture export failed: $LASTEXITCODE")
        return
    }
    $state = Get-Content -LiteralPath $statePath -Raw | ConvertFrom-Json -AsHashtable
    Check ($state.scope -ceq $scope) "$name incorrect scope"
    Check ($state.steps.Count -eq $expectedThemes.Count) "$name incorrect step count"
    for ($i = 0; $i -lt [Math]::Min($state.steps.Count, $expectedThemes.Count); $i++) {
        $step = $state.steps[$i]
        $theme = $expectedThemes[$i]
        $label = "$name step $i ($theme)"
        Check ($step.theme -ceq $theme) "$label actual theme $($step.theme)"
        $stepPng = Join-Path $evidence ('{0}-step-{1:D2}.png' -f $name, ($i+1))
        Check (Test-Path -LiteralPath $stepPng) "$label missing PNG"
        Check ($step.resources.Count -eq 39) "$label incorrect resource count"
        foreach ($key in $keys.Keys) {
            $expected = Expected $theme $scope $key
            $actual = $step.resources[$key]
            if ($null -eq $actual) { $failures.Add("$label missing $key"); continue }
            Check ($actual.brush -ceq $expected) "$label $key brush expected $expected got $($actual.brush)"
            Check ($actual.pixel -ceq $expected) "$label $key pixel expected $expected got $($actual.pixel)"
        }
        # Known template consumers: enforce checkbox and expander forced states.
        # Header part names for other controls are diagnostic until Windows validates them.
        if ($scope -eq 'global') {
            foreach ($control in $step.controls) {
                if ($control.kind -notin 'checkbox','expander') { continue }
                if ($control.requested -match 'PointerOver|Pressed') {
                    Check ($control.forced -eq $true -and $control.actual -ceq $control.requested) "$label $($control.key) did not enter $($control.requested)"
                }
                if ($keys.Contains($control.key)) {
                    $expected = Expected $theme $scope $control.key
                    Check ($control.color -ceq $expected) "$label $($control.key) template expected $expected got $($control.color)"
                }
            }
        }
    }
}
Run-Case 'global-light-dark-light' 'global' 'Light' @('capture','dark','light') @('Light','Dark','Light')
Run-Case 'global-dark-light-dark' 'global' 'Dark' @('capture','light','dark') @('Dark','Light','Dark')
Run-Case 'settings' 'settings' 'Light' @('capture','dark','light') @('Light','Dark','Light')
Run-Case 'minimal-light' 'minimal' 'Light' @() @('Light')
Run-Case 'saved-items' 'saved-items' 'Light' @('capture','dark','light') @('Light','Dark','Light')
@{ failures = @($failures.ToArray()); count = $failures.Count } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $evidence 'comparison.json')
if ($failures.Count) { throw ("Brush regression failures: " + ($failures -join [Environment]::NewLine)) }
Write-Output $evidence
