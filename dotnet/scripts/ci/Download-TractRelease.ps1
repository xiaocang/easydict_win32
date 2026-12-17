param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string]$Version,

    [Parameter(Mandatory = $true)]
    [ValidateSet('windows', 'linux')]
    [string]$Platform,

    [Parameter(Mandatory = $true)]
    [string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'

New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null

$archiveExtension = if ($Platform -eq 'windows') { 'zip' } else { 'tar.gz' }
$archiveName = "tract_${Version}_${Platform}_amd64.$archiveExtension"
$base = "https://github.com/xiaocang/tract/releases/download/v$Version"
$archivePath = Join-Path $OutputDirectory $archiveName
$checksumsPath = Join-Path $OutputDirectory "checksums-v$Version.txt"

Invoke-WebRequest "$base/$archiveName" -OutFile $archivePath
Invoke-WebRequest "$base/checksums.txt" -OutFile $checksumsPath

$checksumLine = @(Get-Content $checksumsPath | Where-Object { $_ -match "\s+$([Regex]::Escape($archiveName))$" })
if ($checksumLine.Count -ne 1) {
    throw "Expected exactly one checksum for $archiveName"
}

$expected = ($checksumLine[0] -split '\s+', 2)[0].Trim().ToLowerInvariant()
$actual = (Get-FileHash $archivePath -Algorithm SHA256).Hash.ToLowerInvariant()
if ($actual -ne $expected) {
    throw "SHA-256 mismatch for ${archiveName}: expected $expected, got $actual"
}

$extractPath = Join-Path $OutputDirectory "tract-v$Version-$Platform"
New-Item -ItemType Directory -Force -Path $extractPath | Out-Null
if ($Platform -eq 'windows') {
    Expand-Archive $archivePath -DestinationPath $extractPath -Force
    $tract = Join-Path $extractPath 'tract.exe'
}
else {
    & tar -xzf $archivePath -C $extractPath tract
    if ($LASTEXITCODE -ne 0) {
        throw "Could not extract tract from $archiveName"
    }
    $tract = Join-Path $extractPath 'tract'
}

$actualVersion = & $tract --version
if ($LASTEXITCODE -ne 0 -or $actualVersion -ne $Version) {
    throw "Tract CLI reported unexpected version"
}

Write-Output $tract
