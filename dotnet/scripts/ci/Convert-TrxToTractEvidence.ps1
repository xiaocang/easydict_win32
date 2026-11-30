[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$ResultsRoot,
    [Parameter(Mandatory = $true)]
    [string]$EvidenceDirectory
)

$ErrorActionPreference = 'Stop'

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
        $eventData[$event.Field] = $event.Sha256
        $records.Add((ConvertTo-JsonLine ([ordered]@{
            type = 'event'
            id = "$traceId-$sequence"
            trace_id = $traceId
            scope_id = $traceId
            seq = $sequence
            name = $event.EventName
            kind = 'emit'
            data = $eventData
        })))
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
$settingsEvents = [System.Collections.Generic.List[object]]::new()
$translationEvents = [System.Collections.Generic.List[object]]::new()
$allowedFields = @('fingerprint', 'translated_text_fingerprint')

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

        $isSettingsTest = $testName -like '*SettingsServiceTests.AiProfiles_UndecryptableSecretAndUnchangedLegacyKeySurviveNonAiSave*'
        $isTranslationTest = $testName -like '*TranslationManagerTests.TranslateAsync_PublishesTranslationBeforePhoneticLookupCompletes*'
        if (-not ($isSettingsTest -or $isTranslationTest)) { continue }
        if ($outcome -ne 'passed') {
            throw "Behavior evidence test did not pass: $testName ($outcome)."
        }

        $stdout = $result.SelectSingleNode("./*[local-name()='Output']/*[local-name()='StdOut']")
        if ($null -eq $stdout) { continue }
        foreach ($line in ($stdout.InnerText -split "`r?`n")) {
            if (-not $line.StartsWith('TRACT_OBSERVATION ', [StringComparison]::Ordinal)) { continue }
            $marker = $line.Substring('TRACT_OBSERVATION '.Length) | ConvertFrom-Json
            $field = [string]$marker.field
            $sha256 = [string]$marker.sha256
            $eventName = [string]$marker.event_name
            if ($allowedFields -notcontains $field) {
                throw "Unapproved Tract evidence field in '$testName'."
            }
            if ($sha256 -notmatch '^[A-Fa-f0-9]{64}$') {
                throw "Invalid Tract evidence fingerprint in '$testName'."
            }
            if ([string]::IsNullOrWhiteSpace($eventName)) {
                throw "Tract evidence event name is missing in '$testName'."
            }
            $event = [pscustomobject]@{ EventName = $eventName; Field = $field; Sha256 = $sha256 }
            if ($isSettingsTest) { $settingsEvents.Add($event) }
            if ($isTranslationTest) { $translationEvents.Add($event) }
        }
    }
}

if ($testResults.Count -eq 0) {
    throw 'TRX files contained no test results.'
}
$testRunEvents = [System.Collections.Generic.List[object]]::new()
foreach ($testResult in $testResults) {
    $testRunEvents.Add([pscustomobject]@{
        EventName = 'test.case.completed'
        TestName = $testResult.TestName
        Outcome = $testResult.Outcome
        DurationMs = $testResult.DurationMs
        Source = $testResult.Source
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

Write-TractTrace (Join-Path $EvidenceDirectory 'settings.jsonl') 'settings.save' $settingsEvents
Write-TractTrace (Join-Path $EvidenceDirectory 'translation.jsonl') 'translation.request' $translationEvents
Write-Host "Converted $($testResults.Count) TRX test results into test-run.jsonl."
Write-Host 'Created Settings and Translation Tract traces from xUnit-captured SHA-256 observations.'
