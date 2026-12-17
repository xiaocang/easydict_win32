$ErrorActionPreference = 'Stop'
$expected = '990C807E79C25662A5A9ECF7F971BAEB2BF2EAB9A559E5ECF15CDFDB8561D21F'
$url = 'https://raw.githubusercontent.com/notofonts/noto-cjk/165c01b46ea533872e002e0785ff17e44f6d97d8/Sans/Variable/TTF/NotoSansCJKsc-VF.ttf'
$directory = Join-Path $env:LOCALAPPDATA 'Easydict/Fonts'
New-Item -ItemType Directory -Force -Path $directory | Out-Null
$fontPath = Join-Path $directory 'NotoSansSC-Regular.ttf'
Invoke-WebRequest -Uri $url -OutFile $fontPath -UseBasicParsing
$actual = (Get-FileHash -Algorithm SHA256 -Path $fontPath).Hash
if ($actual -ne $expected) {
    Remove-Item -LiteralPath $fontPath -Force
    throw "Noto Sans SC hash mismatch: expected $expected, got $actual"
}
Write-Host "Noto Sans SC ready: $fontPath ($((Get-Item -LiteralPath $fontPath).Length) bytes)"
