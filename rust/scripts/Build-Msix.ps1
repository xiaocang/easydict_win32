# Package the same x64 executable as the portable preview. Signing is external.
[CmdletBinding()]
param(
    [string]$MakeAppx = 'makeappx.exe',
    [string]$OutputDirectory = '',
    [string]$Publisher = 'CN=Easydict Rust Preview',
    [version]$Version = '0.1.0.0'
)
$ErrorActionPreference = 'Stop'
$tool = (Get-Command -Name $MakeAppx -CommandType Application -ErrorAction Stop).Source
$bundle = & (Join-Path $PSScriptRoot 'Build-Portable.ps1') -OutputDirectory $OutputDirectory
$stage = Join-Path ([IO.Path]::GetTempPath()) ("EasydictMSIX-" + [guid]::NewGuid())
$package = Join-Path $bundle.DirectoryName 'Easydict-Rust-unsigned.msix'
try {
    Expand-Archive -LiteralPath $bundle.FullName -DestinationPath $stage
    $exe = [IO.File]::OpenRead((Join-Path $stage 'easydict-rust.exe'))
    try {
        $pe = [IO.BinaryReader]::new($exe)
        $exe.Position = 60
        $exe.Position = $pe.ReadUInt32() + 4
        if ($pe.ReadUInt16() -ne 0x8664) { throw 'This manifest requires an x64 executable' }
    } finally { $exe.Dispose() }
    $assets = New-Item -ItemType Directory -Path (Join-Path $stage 'Assets')
    $icons = Join-Path $PSScriptRoot '..\..\dotnet\src\Easydict.WinUI\Assets\macos\white-black-icon.appiconset'
    Copy-Item -LiteralPath (Join-Path $icons 'icon_32x32@2x.png') -Destination (Join-Path $assets.FullName 'StoreLogo.png')
    Copy-Item -LiteralPath (Join-Path $icons 'icon_32x32@2x.png') -Destination (Join-Path $assets.FullName 'Square44x44Logo.png')
    Copy-Item -LiteralPath (Join-Path $icons 'icon_256x256.png') -Destination (Join-Path $assets.FullName 'Square150x150Logo.png')
    [xml]$manifest = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'AppxManifest.xml') -Raw
    $manifest.Package.Identity.Publisher = $Publisher
    $manifest.Package.Identity.Version = $Version.ToString(4)
    $manifest.Save((Join-Path $stage 'AppxManifest.xml'))
    & $tool pack /o /d $stage /p $package | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'MSIX validation or packaging failed' }
    Get-Item -LiteralPath $package
} finally {
    if (Test-Path -LiteralPath $stage) {
        $resolved = (Resolve-Path -LiteralPath $stage).Path
        if ([IO.Path]::GetDirectoryName($resolved) -eq [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\') -and
            [IO.Path]::GetFileName($resolved) -match '^EasydictMSIX-[a-f0-9-]{36}$') {
            Remove-Item -LiteralPath $resolved -Recurse -Force
        }
    }
}
