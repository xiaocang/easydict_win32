[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$ResultsRoot,
    [Parameter(Mandatory = $true)]
    [string]$EvidenceDirectory,
    # Restrict the conversion to these behavior scopes. Empty means every scope below,
    # which keeps the existing unit-test job unchanged.
    [string[]]$Scopes = @()
)

$ErrorActionPreference = 'Stop'
$ResultsRoot = [IO.Path]::GetFullPath((Join-Path (Get-Location) $ResultsRoot))
$EvidenceDirectory = [IO.Path]::GetFullPath((Join-Path (Get-Location) $EvidenceDirectory))

# One field list shared with the C# test helper, so a new field cannot be added on
# only one side. sha256 fields are privacy hashes; number fields are live measurements.
$fieldsPath = Join-Path $PSScriptRoot '..\..\..\contracts\tract-evidence-fields.json'
if (-not (Test-Path -LiteralPath $fieldsPath -PathType Leaf)) {
    throw "Tract evidence field list not found: $fieldsPath"
}
$fieldTypes = Get-Content -LiteralPath $fieldsPath -Raw | ConvertFrom-Json
$unknownFieldTypes = @($fieldTypes.PSObject.Properties |
    Where-Object { $_.Value -ne 'sha256' -and $_.Value -ne 'number' })
if ($unknownFieldTypes.Count -gt 0) {
    $names = ($unknownFieldTypes | ForEach-Object { "$($_.Name)=$($_.Value)" }) -join ', '
    throw "Tract evidence field list has unknown type(s): $names (expected sha256 or number)."
}
$allowedFields = @($fieldTypes.PSObject.Properties | Where-Object { $_.Value -eq 'sha256' } | ForEach-Object { $_.Name })
$allowedMeasurementFields = @($fieldTypes.PSObject.Properties | Where-Object { $_.Value -eq 'number' } | ForEach-Object { $_.Name })

# Every behavior scope is fed by exactly one executed test method. The table is the
# single place that ties a contract scope to its backing test, so a renamed or
# removed test fails the conversion instead of silently producing empty evidence.
$behaviorScopes = @(
    [pscustomobject]@{
        Scope    = 'settings.save'
        FileName = 'settings.jsonl'
        Test     = 'Easydict.WinUI.Tests.Services.SettingsServiceTests.AiProfiles_UndecryptableSecretAndUnchangedLegacyKeySurviveNonAiSave'
    }
    [pscustomobject]@{
        Scope    = 'settings.noop_save'
        FileName = 'settings-noop-save.jsonl'
        Test     = 'Easydict.WinUI.Tests.Services.SettingsServiceTests.Save_WithNoChanges_ShouldNotRewriteSettingsFile'
    }
    [pscustomobject]@{
        Scope    = 'translation.request'
        FileName = 'translation.jsonl'
        Test     = 'Easydict.TranslationService.Tests.TranslationManagerTests.TranslateAsync_PublishesTranslationBeforePhoneticLookupCompletes'
    }
    [pscustomobject]@{
        Scope    = 'translation.cache'
        FileName = 'translation-cache.jsonl'
        Test     = 'Easydict.WinUI.Tests.Services.TranslationCacheServiceTests.Set_ThenGet_ReturnsTranslation'
    }
    [pscustomobject]@{
        Scope    = 'saved_items.persist'
        FileName = 'saved-items.jsonl'
        Test     = 'Easydict.WinUI.Tests.Services.SavedItemsStoreTests.Payloads_RoundTripAndProviderUpsertDoesNotDuplicateRows'
    }
    [pscustomobject]@{
        Scope    = 'copilot.prompt.automatic'
        FileName = 'copilot-prompt-automatic.jsonl'
        Test     = 'Easydict.WinUI.Tests.Services.Workers.CopilotWorkerClientTests.BuildPrompt_UsesAutomaticDirectionInsteadOfAutoTarget'
    }
    [pscustomobject]@{
        Scope    = 'copilot.prompt.explicit'
        FileName = 'copilot-prompt-explicit.jsonl'
        Test     = 'Easydict.WinUI.Tests.Services.Workers.CopilotWorkerClientTests.BuildPrompt_KeepsClassicalChineseDistinctFromSimplified'
    }
    [pscustomobject]@{
        Scope    = 'copilot.proxy'
        FileName = 'copilot-proxy.jsonl'
        Test     = 'Easydict.WinUI.Tests.Services.Workers.CopilotWorkerClientTests.SettingsSnapshotFactory_TracksProxyChangesWithoutAppRestart'
    }
    [pscustomobject]@{
        Scope    = 'copilot.longdoc'
        FileName = 'copilot-longdoc.jsonl'
        # The LongDoc regression job also runs this test. Use the main WinUI result once.
        ResultFile = 'winui-test-results.trx'
        Test     = 'Easydict.WinUI.Tests.Services.LongDocumentServiceSupportTests.IsSupported_ExcludesCopilotServicesFromDocumentTranslation'
    }
    [pscustomobject]@{
        Scope    = 'copilot.auth.cancel'
        FileName = 'copilot-auth-cancel.jsonl'
        Test     = 'Easydict.WinUI.Tests.Models.CopilotAuthStateTests.SignOut_Cancelled_KeepsSignedInState'
    }
    [pscustomobject]@{
        Scope    = 'copilot.auth.failure'
        FileName = 'copilot-auth-failure.jsonl'
        Test     = 'Easydict.WinUI.Tests.Models.CopilotAuthStateTests.SignOut_Failed_KeepsAccountSignedIn'
    }
    [pscustomobject]@{
        Scope    = 'copilot.auth.success'
        FileName = 'copilot-auth-success.jsonl'
        Test     = 'Easydict.WinUI.Tests.Models.CopilotAuthStateTests.SignOut_Succeeds_ReenablesSignInAndHidesSignOut'
    }
    [pscustomobject]@{
        Scope    = 'copilot.auth.refresh'
        FileName = 'copilot-auth-refresh.jsonl'
        Test     = 'Easydict.WinUI.Tests.Models.CopilotAuthStateTests.RefreshThatReturnsModels_EnablesModelPicker'
    }
    [pscustomobject]@{
        Scope    = 'copilot.auth.device'
        FileName = 'copilot-auth-device.jsonl'
        Test     = 'Easydict.WinUI.Tests.Models.CopilotAuthStateTests.DeviceCode_CollapsesWhenAuthorizationFinishes'
    }
    [pscustomobject]@{
        Scope    = 'copilot.profile.confirm'
        FileName = 'copilot-profile-confirm.jsonl'
        Test     = 'Easydict.WinUI.Tests.Services.SettingsPageSplitTabsTests.SettingsPage_ProfileConfirmationFollowsTheFieldsAndUsesAccentStyle'
    }
    [pscustomobject]@{
        Scope    = 'copilot.device.copy'
        FileName = 'copilot-device-copy.jsonl'
        Test     = 'Easydict.WinUI.Tests.Services.SettingsPageSplitTabsTests.SettingsPage_DeviceCodeCopyFeedbackFollowsClipboardResult'
    }
    [pscustomobject]@{
        Scope    = 'copilot.correction.prompt'
        FileName = 'copilot-correction-prompt.jsonl'
        Test     = 'Easydict.WinUI.Tests.Services.Workers.CopilotWorkerClientTests.BuildGrammarPrompt_UsesSharedCorrectionRulesAndKeepsTheLanguage'
    }
    [pscustomobject]@{
        Scope    = 'copilot.context.prompt'
        FileName = 'copilot-context-prompt.jsonl'
        Test     = 'Easydict.WinUI.Tests.Services.Workers.CopilotWorkerClientTests.BuildContextPrompt_CarriesSourceTranslationContextAndTargetLanguage'
    }
    [pscustomobject]@{
        Scope    = 'quick_result.jitter'
        FileName = 'quick-result-jitter.jsonl'
        Test     = 'Easydict.UIAutomation.Tests.Tests.QuickResultJitterDemoTests.QuickResult_BothAiSwitchesOn_LoadingKeepsTitleRowAndScrollTopStable'
        # This test lives in the UI Automation workflow, not in the unit-test jobs
        # that feed the default ci.yml conversion.
        Default  = $false
    }
)

if ($Scopes.Count -gt 0) {
    $knownScopes = @($behaviorScopes | ForEach-Object { $_.Scope })
    $unknownScopes = @($Scopes | Where-Object { $_ -notin $knownScopes })
    if ($unknownScopes.Count -gt 0) {
        throw "Unknown Tract behavior scope(s): $($unknownScopes -join ', ')."
    }
    $behaviorScopes = @($behaviorScopes | Where-Object { $Scopes -contains $_.Scope })
}
else {
    $behaviorScopes = @($behaviorScopes | Where-Object { $_.Default -ne $false })
}

function ConvertTo-JsonLine([object]$Record) {
    ConvertTo-Json -InputObject $Record -Depth 20 -Compress
}

function Write-TractTrace([string]$Path, [string]$ScopeName, [System.Collections.Generic.List[object]]$Events) {
    if ($Events.Count -eq 0) {
        throw "No events were captured for Tract scope '$ScopeName'."
    }

    $traceId = [Guid]::NewGuid().ToString('N')
    $sequence = 1
    $records = [System.Collections.Generic.List[string]]::new()
    $records.Add((ConvertTo-JsonLine ([ordered]@{
        type = 'meta'
        spec = 'tract-evidence/0.1'
        run_id = $traceId
        sdk = 'easydict-vstest-trx/1'
        ts = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()
    })))
    $records.Add((ConvertTo-JsonLine ([ordered]@{
        type = 'event'
        id = $traceId
        trace_id = $traceId
        scope_id = $traceId
        seq = $sequence
        name = $ScopeName
        kind = 'scope'
    })))

    foreach ($event in $Events) {
        $sequence++
        $eventData = [ordered]@{}
        foreach ($field in $event.Values.Keys) {
            $eventData[$field] = $event.Values[$field]
        }
        $record = [ordered]@{
            type = 'event'
            id = "$traceId-$sequence"
            trace_id = $traceId
            scope_id = $traceId
            seq = $sequence
            name = $event.EventName
            kind = 'emit'
            data = $eventData
        }
        if ($null -ne $event.Source) {
            $record['src'] = $event.Source
        }
        $records.Add((ConvertTo-JsonLine $record))
    }

    $records.Add((ConvertTo-JsonLine ([ordered]@{
        type = 'close'
        trace_id = $traceId
        scope_id = $traceId
        complete = $true
        pending_async = 0
    })))
    $content = [string]::Join([Environment]::NewLine, $records) + [Environment]::NewLine
    [IO.File]::WriteAllText($Path, $content, [Text.UTF8Encoding]::new($false))
}

if (-not (Test-Path -LiteralPath $ResultsRoot -PathType Container)) {
    throw "Test results directory does not exist: $ResultsRoot"
}
New-Item -ItemType Directory -Force -Path $EvidenceDirectory | Out-Null
$trxFiles = @(Get-ChildItem -LiteralPath $ResultsRoot -Filter '*.trx' -File -Recurse | Sort-Object FullName)
if ($trxFiles.Count -eq 0) {
    throw "No TRX files found under '$ResultsRoot'."
}

$testResults = [System.Collections.Generic.List[object]]::new()
$eventsByScope = @{}
foreach ($scope in $behaviorScopes) {
    $eventsByScope[$scope.Scope] = [System.Collections.Generic.List[object]]::new()
}
$observedScopes = [System.Collections.Generic.HashSet[string]]::new()

foreach ($trxFile in $trxFiles) {
    [xml]$trx = [IO.File]::ReadAllText($trxFile.FullName)
    $testDefinitions = @{}
    foreach ($unitTest in $trx.SelectNodes("//*[local-name()='UnitTest']")) {
        $method = $unitTest.SelectSingleNode("./*[local-name()='TestMethod']")
        if ($null -eq $method) { continue }
        $testDefinitions[$unitTest.GetAttribute('id')] = [ordered]@{
            ClassName = $method.GetAttribute('className')
            MethodName = $method.GetAttribute('name')
        }
    }

    foreach ($result in $trx.SelectNodes("//*[local-name()='UnitTestResult']")) {
        $definition = $testDefinitions[$result.GetAttribute('testId')]
        if ($null -eq $definition) {
            $testName = $result.GetAttribute('testName')
        }
        else {
            $testName = "$($definition.ClassName).$($definition.MethodName)"
        }
        $durationMs = 0.0
        $durationText = $result.GetAttribute('duration')
        if (-not [string]::IsNullOrWhiteSpace($durationText)) {
            $durationMs = [Math]::Round([TimeSpan]::Parse($durationText, [Globalization.CultureInfo]::InvariantCulture).TotalMilliseconds, 3)
        }
        $outcome = $result.GetAttribute('outcome').ToLowerInvariant()
        $testResults.Add([ordered]@{
            TestName = $testName
            Outcome = $outcome
            DurationMs = $durationMs
            Source = [IO.Path]::GetFileName($trxFile.Directory.Parent.Name)
        })

        $behaviorScope = $behaviorScopes | Where-Object {
            $_.Test -eq $testName -and (-not $_.ResultFile -or $_.ResultFile -eq $trxFile.Name)
        } | Select-Object -First 1
        if ($null -eq $behaviorScope) { continue }
        if ($outcome -ne 'passed') {
            throw "Behavior evidence test did not pass: $testName ($outcome)."
        }
        [void]$observedScopes.Add($behaviorScope.Scope)

        $stdout = $result.SelectSingleNode("./*[local-name()='Output']/*[local-name()='StdOut']")
        if ($null -eq $stdout) { continue }
        foreach ($line in ($stdout.InnerText -split "`r?`n")) {
            if (-not $line.StartsWith('TRACT_OBSERVATION ', [StringComparison]::Ordinal)) { continue }
            $marker = $line.Substring('TRACT_OBSERVATION '.Length) | ConvertFrom-Json
            $eventName = [string]$marker.event_name
            if ([string]::IsNullOrWhiteSpace($eventName)) {
                throw "Tract evidence event name is missing in '$testName'."
            }
            $values = [ordered]@{}
            foreach ($property in $marker.values.PSObject.Properties) {
                $field = [string]$property.Name
                if ($allowedMeasurementFields -contains $field) {
                    if ($property.Value -isnot [int] -and $property.Value -isnot [long]) {
                        throw "Invalid Tract measurement '$field' in '$testName': expected an integer."
                    }
                    if ([long]$property.Value -lt 0) {
                        throw "Invalid Tract measurement '$field' in '$testName': expected a non-negative integer."
                    }
                    $values[$field] = [long]$property.Value
                    continue
                }
                $sha256 = [string]$property.Value
                if ($allowedFields -notcontains $field) {
                    throw "Unapproved Tract evidence field '$field' in '$testName'."
                }
                if ($sha256 -notmatch '^[A-Fa-f0-9]{64}$') {
                    throw "Invalid Tract evidence fingerprint in '$testName'."
                }
                $values[$field] = $sha256
            }
            if ($values.Count -eq 0) {
                throw "Tract evidence observation carries no fields in '$testName'."
            }
            $source = $null
            if ($null -ne $marker.src) {
                $source = [ordered]@{
                    file = [string]$marker.src.file
                    func = [string]$marker.src.func
                    line = [int]$marker.src.line
                }
            }
            $eventsByScope[$behaviorScope.Scope].Add([pscustomobject]@{
                    EventName = $eventName
                    Values    = $values
                    Source    = $source
                })
        }
    }
}

if ($testResults.Count -eq 0) {
    throw 'TRX files contained no test results.'
}
foreach ($scope in $behaviorScopes) {
    if (-not $observedScopes.Contains($scope.Scope)) {
        throw "No executed test matched Tract behavior scope '$($scope.Scope)': expected '$($scope.Test)'."
    }
}

$testRunEvents = [System.Collections.Generic.List[object]]::new()
foreach ($testResult in $testResults) {
    $testRunEvents.Add([pscustomobject]@{
            EventName  = 'test.case.completed'
            TestName   = $testResult.TestName
            Outcome    = $testResult.Outcome
            DurationMs = $testResult.DurationMs
            Source     = $testResult.Source
        })
}

$testRunId = [Guid]::NewGuid().ToString('N')
$sequence = 1
$records = [System.Collections.Generic.List[string]]::new()
$records.Add((ConvertTo-JsonLine ([ordered]@{
    type = 'meta'
    spec = 'tract-evidence/0.1'
    run_id = $testRunId
    sdk = 'easydict-vstest-trx/1'
    ts = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()
})))
$records.Add((ConvertTo-JsonLine ([ordered]@{
    type = 'event'
    id = $testRunId
    trace_id = $testRunId
    scope_id = $testRunId
    seq = $sequence
    name = 'dotnet.test_run'
    kind = 'scope'
})))
foreach ($event in $testRunEvents) {
    $sequence++
    $records.Add((ConvertTo-JsonLine ([ordered]@{
        type = 'event'
        id = "$testRunId-$sequence"
        trace_id = $testRunId
        scope_id = $testRunId
        seq = $sequence
        name = $event.EventName
        kind = 'emit'
        data = [ordered]@{
            test_name = $event.TestName
            outcome = $event.Outcome
            duration_ms = $event.DurationMs
            source = $event.Source
        }
    })))
}
$records.Add((ConvertTo-JsonLine ([ordered]@{
    type = 'close'
    trace_id = $testRunId
    scope_id = $testRunId
    complete = $true
    pending_async = 0
})))
[IO.File]::WriteAllText(
    (Join-Path $EvidenceDirectory 'test-run.jsonl'),
    ([string]::Join([Environment]::NewLine, $records) + [Environment]::NewLine),
    [Text.UTF8Encoding]::new($false))

foreach ($scope in $behaviorScopes) {
    Write-TractTrace (Join-Path $EvidenceDirectory $scope.FileName) $scope.Scope $eventsByScope[$scope.Scope]
}

Write-Host "Converted $($testResults.Count) TRX test results into test-run.jsonl."
Write-Host "Created $($behaviorScopes.Count) behavior traces from xUnit-captured observations:"
foreach ($scope in $behaviorScopes) {
    Write-Host "  $($scope.Scope) <- $($scope.Test) ($($eventsByScope[$scope.Scope].Count) event(s))"
}
