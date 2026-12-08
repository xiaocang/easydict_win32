param([Parameter(Mandatory)][string]$EvidenceDirectory)

$ErrorActionPreference = 'Stop'
$verify = Join-Path $PSScriptRoot 'Verify-TractEvidenceSources.ps1'
$baseline = (Resolve-Path -LiteralPath $EvidenceDirectory).Path

Push-Location $baseline
try {
    & $verify
} finally {
    Pop-Location
}

$sample = Get-ChildItem -LiteralPath $baseline -Filter '*.jsonl' -File |
    Where-Object Name -ne 'test-run.jsonl' |
    ForEach-Object { Get-Content -LiteralPath $_.FullName } |
    Where-Object { $_ } |
    ForEach-Object { $_ | ConvertFrom-Json } |
    Where-Object { $_.type -eq 'event' -and $_.kind -eq 'emit' -and $null -ne $_.src } |
    Select-Object -First 1
if ($null -eq $sample) { throw 'No baseline emit with source metadata was found.' }

$original = $sample | ConvertTo-Json -Compress -Depth 100
$cases = @(
    @{ Field = 'file'; Value = 'outside/Test.cs'; Expected = "Evidence source path 'outside/Test.cs' does not start with dotnet/." }
    @{ Field = 'func'; Value = 'd__12.MoveNext'; Expected = "Evidence function 'd__12.MoveNext' still carries an async state-machine name." }
    @{ Field = 'line'; Value = 0; Expected = "Evidence source for '$($sample.name)' has no line number." }
)

$scratch = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString()))
try {
    Push-Location $scratch.FullName
    try {
        foreach ($case in $cases) {
            $record = $original | ConvertFrom-Json
            $record.src.($case.Field) = $case.Value
            $record | ConvertTo-Json -Compress -Depth 100 | Set-Content -LiteralPath 'control.jsonl' -Encoding utf8
            $failure = $null
            try { & $verify } catch { $failure = $_ }
            if ($null -eq $failure -or $failure.Exception.Message -cne $case.Expected) {
                throw "Source $($case.Field) control expected '$($case.Expected)' but got '$($failure)'."
            }
            Write-Host "Rejected source $($case.Field): $($failure.Exception.Message)"
        }
    } finally {
        Pop-Location
    }
} finally {
    Remove-Item -LiteralPath $scratch.FullName -Recurse -Force
}
