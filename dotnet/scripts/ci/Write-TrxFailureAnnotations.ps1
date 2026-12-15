param(
    [Parameter(Mandatory)][string]$ResultsRoot,
    [Parameter(Mandatory)][string]$FileName,
    [Parameter(Mandatory)][string]$TestLabel,
    [string]$Shard
)

$ErrorActionPreference = 'Stop'
$trx = Get-ChildItem -LiteralPath $ResultsRoot -Recurse -Filter $FileName -File | Select-Object -First 1
if (-not $trx) {
    Write-Host '::error::No trx file produced — test step likely crashed before any test ran'
    return
}

Write-Host "Parsing trx: $($trx.FullName) ($($trx.Length) bytes)"
[xml]$xml = Get-Content -LiteralPath $trx.FullName -Raw
$ns = [System.Xml.XmlNamespaceManager]::new($xml.NameTable)
$ns.AddNamespace('t', 'http://microsoft.com/schemas/VisualStudio/TeamTest/2010')

$failures = $xml.SelectNodes("//t:UnitTestResult[@outcome='Failed' or @outcome='Error' or @outcome='Timeout' or @outcome='Aborted']", $ns)
Write-Host "Found $($failures.Count) failing tests"
if ($failures.Count -eq 0) {
    $counters = $xml.SelectSingleNode('//t:ResultSummary/t:Counters', $ns)
    if ($counters) {
        Write-Host "::error::No failing UnitTestResult nodes found in trx, but step exited non-zero. Counters: $($counters.OuterXml)"
    }
    else {
        Write-Host '::error::trx contains no UnitTestResult nodes — the test runner may have crashed during startup'
    }
}

foreach ($failure in $failures) {
    $name = $failure.GetAttribute('testName')
    $outcome = $failure.GetAttribute('outcome')
    $messageNode = $failure.SelectSingleNode('t:Output/t:ErrorInfo/t:Message', $ns)
    $message = if ($messageNode) { $messageNode.InnerText } else { '(no error message captured)' }
    $message = $message -replace '%', '%25' -replace "`r", '%0D' -replace "`n", '%0A' -replace ':', '%3A' -replace ',', '%2C'
    if ($message.Length -gt 1500) {
        $message = $message.Substring(0, 1500) + '...'
    }
    $title = "$TestLabel $outcome"
    if ($Shard) {
        $title += " ($Shard)"
    }
    Write-Host "::error title=${title}::$name%0A$message"
}
