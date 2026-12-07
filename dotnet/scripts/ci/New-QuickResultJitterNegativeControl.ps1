[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'
$OutputDirectory = [IO.Path]::GetFullPath((Join-Path (Get-Location) $OutputDirectory))
New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null

function Write-QuickResultEvidence {
    param(
        [string]$Path,
        [string]$Mode
    )

    $traceId = [Guid]::NewGuid().ToString('N')
    $records = [System.Collections.Generic.List[object]]::new()
    $records.Add([ordered]@{
            type   = 'meta'
            spec   = 'tract-evidence/0.1'
            run_id = $traceId
            sdk    = 'easydict-quick-result-negative-control'
            ts     = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()
        })
    $records.Add([ordered]@{
            type     = 'event'
            id       = $traceId
            trace_id = $traceId
            scope_id = $traceId
            seq      = 1
            name     = 'quick_result.jitter'
            kind     = 'scope'
        })

    if ($Mode -ne 'missing-summary') {
        $titleMin = if ($Mode -eq 'pre-fix') { 27 } else { 34 }
        $titleMax = 35
        $scrollTop = if ($Mode -eq 'pre-fix') { 588 } else { 576 }
        $data = [ordered]@{
            title_height_min                         = $titleMin
            title_height_max                         = $titleMax
            scroll_top_min                           = $scrollTop
            scroll_top_max                           = if ($Mode -eq 'pre-fix') { 596 } else { 576 }
            item_height_min                          = 52
            item_height_max                          = 184
            loading_samples                          = 30
            favorite_present_while_loading_samples   = 30
            favorite_missing_while_loading_samples   = 0
        }
        if ($Mode -eq 'missing-measurement') {
            # Keep every other invariant passing; only this one must become INSUF.
            $data.Remove('loading_samples')
        }
        $records.Add([ordered]@{
                type     = 'event'
                id       = "$traceId-2"
                trace_id = $traceId
                scope_id = $traceId
                seq      = 2
                name     = 'quick_result.jitter.summary'
                kind     = 'emit'
                data     = $data
                src      = [ordered]@{
                    file = 'dotnet/tests/Easydict.UIAutomation.Tests/Tests/QuickResultJitterDemoTests.cs'
                    func = 'QuickResult_BothAiSwitchesOn_LoadingKeepsTitleRowAndScrollTopStable'
                    line = 1
                }
            })
    }

    $records.Add([ordered]@{
            type         = 'close'
            trace_id     = $traceId
            scope_id     = $traceId
            complete     = $true
            pending_async = 0
        })

    $content = ($records | ForEach-Object { ConvertTo-Json -InputObject $_ -Depth 20 -Compress }) -join [Environment]::NewLine
    [IO.File]::WriteAllText($Path, $content + [Environment]::NewLine, [Text.UTF8Encoding]::new($false))
}

# The pre-fix title row was 35 px with the favorite button and 27 px without it.
Write-QuickResultEvidence -Path (Join-Path $OutputDirectory 'pre-fix-8px.jsonl') -Mode 'pre-fix'

# A summary event that omits one required measurement must be INSUF, not PASS.
Write-QuickResultEvidence -Path (Join-Path $OutputDirectory 'missing-measurement.jsonl') -Mode 'missing-measurement'

# No summary at all must be INSUF, not PASS.
Write-QuickResultEvidence -Path (Join-Path $OutputDirectory 'missing-summary.jsonl') -Mode 'missing-summary'

Write-Host "Wrote quick-result-jitter negative controls to '$OutputDirectory'."
