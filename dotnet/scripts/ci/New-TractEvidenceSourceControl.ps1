# Negative control for the call-site verification.
#
# The verification requires every behaviour emit to carry a normalised call site. A check
# that only looked at the events which already have one would pass even if a producer
# stopped recording locations entirely, so this control copies the evidence and removes the
# `src` of exactly one behaviour emit. The verification must then fail; if it passes, the
# rule has stopped being enforced.
#
# Without the tampering the copied evidence must pass, so a failure in the control step
# means the control itself broke rather than the rule working.

[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$EvidenceDirectory,
    [Parameter(Mandatory = $true)]
    [string]$OutputDirectory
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
        break
    }
}

if (-not $stripped) {
    throw 'No behaviour emit with a call site was found, so no negative control could be built.'
}

Write-Host "Wrote source-stripped evidence to '$OutputDirectory'."
