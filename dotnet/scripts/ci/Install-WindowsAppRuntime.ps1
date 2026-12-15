param(
    [Parameter(Mandatory)]
    [ValidateSet('x64', 'arm64')]
    [string]$Architecture
)

$ErrorActionPreference = 'Stop'
$fileName = "windowsappruntimeinstall-$Architecture.exe"
$url = "https://aka.ms/windowsappsdk/2.0/latest/$fileName"
$installer = Join-Path $env:TEMP $fileName
Invoke-WebRequest -Uri $url -OutFile $installer
Start-Process -FilePath $installer -ArgumentList '--quiet', '--force' -Wait -NoNewWindow
Write-Host "Windows App Runtime $Architecture installed"
