param(
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][string]$BaselineVersion,
    [Parameter(Mandatory)][string]$ResultsRoot,
    [Parameter(Mandatory)][string]$ReleaseDirectory
)

$ErrorActionPreference = 'Stop'
$evidence = 'tract-evidence'
$sourceControls = 'tract-evidence-src-control'
$settingsControls = 'tract-negative-control'

& "$PSScriptRoot/Convert-TrxToTractEvidence.ps1" -ResultsRoot $ResultsRoot -EvidenceDirectory $evidence
& "$PSScriptRoot/Test-TractEvidenceSources.ps1" -EvidenceDirectory $evidence
$strippedFile = & "$PSScriptRoot/New-TractEvidenceSourceControl.ps1" -EvidenceDirectory $evidence `
    -OutputDirectory $sourceControls -EmitVariants
& "$PSScriptRoot/New-TractNegativeControl.ps1" -OutputDirectory $settingsControls

$baseline = & "$PSScriptRoot/Download-TractRelease.ps1" -Version $BaselineVersion `
    -Platform linux -OutputDirectory $ReleaseDirectory
$candidate = & "$PSScriptRoot/Download-TractRelease.ps1" -Version $Version `
    -Platform linux -OutputDirectory $ReleaseDirectory
& bash "$PSScriptRoot/Test-TractBatchCoverage.sh" $baseline $candidate $evidence 'tract-project-report' `
    $sourceControls $strippedFile $settingsControls 'tract-report'
if ($LASTEXITCODE -ne 0) {
    throw "Tract contract checks failed with exit code $LASTEXITCODE"
}
