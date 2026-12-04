# Behaviour evidence must carry the C# call site, normalised so the same test produces the
# same location on any machine: a repository-relative POSIX path, the test's own name (not
# a compiler-generated async state machine), and a line number. Without this, a contract
# anchor would be doing the work and the evidence could not say where it came from.
$records = Get-ChildItem -Path . -Filter '*.jsonl' |
  Where-Object { $_.Name -ne 'test-run.jsonl' } |
  ForEach-Object { Get-Content -LiteralPath $_.FullName } |
  ForEach-Object { $_ | ConvertFrom-Json }
$withSrc = @($records | Where-Object { $null -ne $_.src })
if ($withSrc.Count -eq 0) {
  throw 'No behaviour evidence carries a call site, so the contracts would rely on anchors alone.'
}
foreach ($event in $withSrc) {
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
Write-Host "Verified $($withSrc.Count) behaviour events carry normalised call sites."
