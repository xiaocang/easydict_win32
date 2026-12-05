# Tract strict source hygiene checks the presence and portability of call sites.
# These checks enforce the additional repository and C# conventions.
$records = @(
    Get-ChildItem -Path . -Filter '*.jsonl' |
        Where-Object { $_.Name -ne 'test-run.jsonl' } |
        ForEach-Object { Get-Content -LiteralPath $_.FullName } |
        ForEach-Object { $_ | ConvertFrom-Json }
)
$behaviorEmits = @($records | Where-Object { $_.type -eq 'event' -and $_.kind -eq 'emit' })
if ($behaviorEmits.Count -eq 0) {
    throw 'No behaviour emits were found, so there is nothing to check.'
}

foreach ($event in $behaviorEmits) {
    if ($null -eq $event.src) {
        continue
    }
    if ($event.src.file -notmatch '^dotnet/') {
        throw "Evidence source path '$($event.src.file)' does not start with dotnet/."
    }
    if ($event.src.func -match 'MoveNext|d__[0-9]') {
        throw "Evidence function '$($event.src.func)' still carries an async state-machine name."
    }
    if (-not $event.src.line) {
        throw "Evidence source for '$($event.name)' has no line number."
    }
}

Write-Host "Verified $($behaviorEmits.Count) behaviour emits carry normalised call sites."
