param(
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][string]$ResultsRoot,
    [Parameter(Mandatory)][string]$ReleaseDirectory
)

$ErrorActionPreference = 'Stop'
$evidence = 'dotnet/TestResults/tract-settings-smoke'
& "$PSScriptRoot/Convert-TrxToTractEvidence.ps1" -ResultsRoot $ResultsRoot `
    -EvidenceDirectory $evidence -Scopes 'settings.save'
$tract = & "$PSScriptRoot/Download-TractRelease.ps1" -Version $Version `
    -Platform windows -OutputDirectory $ReleaseDirectory
& $tract check contracts/settings.tract.yaml (Join-Path $evidence 'settings.jsonl') --dialect-dir dialects --format json
if ($LASTEXITCODE -ne 0) {
    throw 'Windows Tract CLI rejected real Settings evidence'
}
