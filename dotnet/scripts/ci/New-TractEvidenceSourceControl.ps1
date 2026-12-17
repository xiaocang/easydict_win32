# Negative control for Tract strict source hygiene.
#
# The verification requires every behaviour emit to carry a normalised call site. A check
# that only looked at the events which already have one would pass even if a producer
# stopped recording locations entirely, so this control copies the evidence and removes the
# `src` of exactly one behaviour emit. Tract must then reject that evidence.
#
# Without the tampering the copied evidence must pass, so a failure in the control step
# means the control itself broke rather than the rule working.

[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$EvidenceDirectory,
    [Parameter(Mandatory = $true)]
    [string]$OutputDirectory,
    [switch]$GitHubOutput,
    [switch]$EmitVariants
)

$ErrorActionPreference = 'Stop'

if (-not (Test-Path -LiteralPath $EvidenceDirectory -PathType Container)) {
    throw "Evidence directory does not exist: $EvidenceDirectory"
}

New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
foreach ($file in Get-ChildItem -LiteralPath $EvidenceDirectory -Filter '*.jsonl' -File) {
    Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $OutputDirectory $file.Name) -Force
}

$stripped = $false
foreach ($file in Get-ChildItem -LiteralPath $OutputDirectory -Filter '*.jsonl' -File | Where-Object { $_.Name -ne 'test-run.jsonl' }) {
    $lines = Get-Content -LiteralPath $file.FullName
    $rewritten = New-Object System.Collections.Generic.List[string]
    foreach ($line in $lines) {
        if (-not $stripped -and $line -match '"kind":"emit"' -and $line -match '"src":') {
            $record = $line | ConvertFrom-Json
            $record.PSObject.Properties.Remove('src')
            $rewritten.Add((ConvertTo-Json -InputObject $record -Depth 20 -Compress))
            $stripped = $true
            continue
        }
        $rewritten.Add($line)
    }
    if ($stripped) {
        [IO.File]::WriteAllText($file.FullName, (($rewritten -join "`n") + "`n"), [Text.UTF8Encoding]::new($false))
        $strippedFile = $file.Name
        break
    }
}

if (-not $stripped) {
    throw 'No behaviour emit with a call site was found, so no negative control could be built.'
}

if ($EmitVariants) {
foreach ($variant in @('traversal', 'no-function', 'free')) {
    $lines = Get-Content -LiteralPath (Join-Path $EvidenceDirectory 'settings.jsonl')
    $rewritten = New-Object System.Collections.Generic.List[string]
    $changed = $false
    foreach ($line in $lines) {
        $record = $line | ConvertFrom-Json
        if (-not $changed -and $record.type -eq 'event' -and $record.kind -eq 'emit') {
            if ($null -eq $record.src -or -not $record.src.func) {
                throw 'The settings control requires an emit with a source function.'
            }
            switch ($variant) {
                'traversal' { $record.src.file = 'dotnet/../outside.cs' }
                'no-function' {
                    $record.src.file = 'dotnet/control.cs'
                    $record.src.PSObject.Properties.Remove('func')
                }
                'free' { $record.src.PSObject.Properties.Remove('file') }
            }
            $line = ConvertTo-Json -InputObject $record -Depth 20 -Compress
            $changed = $true
        }
        $rewritten.Add($line)
    }
    if (-not $changed) {
        throw 'No settings emit was found for source hygiene controls.'
    }
    [IO.File]::WriteAllText((Join-Path $OutputDirectory "source-$variant.jsonl"), (($rewritten -join "`n") + "`n"), [Text.UTF8Encoding]::new($false))
}
}

if ($GitHubOutput) {
    if (-not $env:GITHUB_OUTPUT) {
        throw 'GITHUB_OUTPUT is required when GitHubOutput is set.'
    }
    [IO.File]::AppendAllText($env:GITHUB_OUTPUT, "file=$strippedFile`n", [Text.UTF8Encoding]::new($false))
}

Write-Host "Wrote source-stripped evidence to '$OutputDirectory'."
Write-Output $strippedFile
