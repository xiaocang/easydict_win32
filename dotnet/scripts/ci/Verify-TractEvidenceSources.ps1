# Behaviour evidence must carry the C# call site, normalised so the same test produces the
# same location on any machine: a repository-relative POSIX path, the test's own name (not
# a compiler-generated async state machine), and a line number. Without this, a contract
# anchor would be doing the work and the evidence could not say where it came from.
#
# Every behaviour emit is required to carry a location. Filtering the set down to the events
# that happen to have one would let a producer silently drop the call site and still pass,
# so the selection is by record kind and the check is per record.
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
        throw "Behaviour event '$($event.name)' carries no call site, so the contracts would rely on anchors alone."
    }
    if ($event.src.file -notmatch '^dotnet/[^\\]+$') {
        throw "Evidence source path '$($event.src.file)' is not a repository-relative POSIX path."
    }
    if ($event.src.func -match 'MoveNext|d__[0-9]') {
        throw "Evidence function '$($event.src.func)' still carries an async state-machine name."
    }
    if (-not $event.src.line) {
        throw "Evidence source for '$($event.name)' has no line number."
    }
}

Write-Host "Verified $($behaviorEmits.Count) behaviour emits carry normalised call sites."
