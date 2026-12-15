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

$suffix = if ($Platform -eq 'windows') { 'windows_amd64.zip' } else { 'linux_amd64.tar.gz' }
$archiveName = "tract_${Version}_${suffix}"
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

if ($Platform -eq 'windows') {
    $extractPath = Join-Path $OutputDirectory "tract-v$Version-windows"
    New-Item -ItemType Directory -Force -Path $extractPath | Out-Null
    Expand-Archive $archivePath -DestinationPath $extractPath -Force
    $tract = Join-Path $extractPath 'tract.exe'
} else {
    throw 'Linux extraction is implemented by the bash caller.'
}

if ((& $tract --version).Trim() -ne $Version) {
    throw "Tract CLI reported unexpected version"
}

Write-Output $tract
