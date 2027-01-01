# Build a local preview archive from Cargo's actual release artifact.
[CmdletBinding()]
param([string]$OutputDirectory = "")
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
Push-Location $root
try {
    $messages = & cargo build --locked --release -p easydict-app --bin easydict-rust -p easydict-windows --bin easydict-native-bridge --message-format=json-render-diagnostics
    if ($LASTEXITCODE -ne 0) { throw "Rust release build failed" }
    $artifacts = @($messages | ForEach-Object { ConvertFrom-Json $_ } |
        Where-Object { $_.reason -eq 'compiler-artifact' -and $_.target.name -eq 'easydict-rust' -and $_.executable })
    if ($artifacts.Count -ne 1) { throw "Expected one Rust desktop binary" }
    $bridge = @($messages | ForEach-Object { ConvertFrom-Json $_ } |
        Where-Object { $_.reason -eq 'compiler-artifact' -and $_.target.name -eq 'easydict-native-bridge' -and $_.executable })
    if ($bridge.Count -ne 1) { throw "Expected one browser bridge" }
    $binary = $artifacts[0].executable
    if (!$OutputDirectory) { $OutputDirectory = Split-Path -Parent $binary }
    $folder = [IO.Directory]::CreateDirectory($OutputDirectory)
    $path = Join-Path $folder.FullName 'Easydict-Rust-preview.zip'
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $marks = Join-Path $root '..\dotnet\src\Easydict.WinUI\Assets\ServiceIcons'
    $files = [ordered]@{
        'Magpie-ATTRIBUTION.txt' = (Join-Path $marks 'Magpie-ATTRIBUTION.txt')
        'Magpie-LICENSE.txt' = (Join-Path $marks 'Magpie-LICENSE.txt')
        'easydict-rust.exe' = $binary
        'easydict-native-bridge.exe' = $bridge[0].executable
        'README.md' = (Join-Path $root 'README.md')
        'LICENSE' = (Join-Path $root '..\LICENSE')
    }
    $stream = [IO.MemoryStream]::new()
    try {
        $zip = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Create, $true)
        try {
            foreach ($entry in $files.GetEnumerator()) {
                [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $entry.Value, $entry.Key)
            }
        } finally { $zip.Dispose() }
        [IO.File]::WriteAllBytes($path, $stream.ToArray())
    } finally { $stream.Dispose() }
    Get-Item -LiteralPath $path
} finally { Pop-Location }
