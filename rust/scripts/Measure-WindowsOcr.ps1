# Compare fresh vs. repeated Windows OCR on alternating generated text.
# Measures the private worker protocol only, without desktop capture or translation.
param(
    [Parameter(Mandatory)][string]$Executable,
    [ValidateRange(3, 100)][int]$Runs = 15,
    [switch]$WideStrip,
    [switch]$SmallText,
    [switch]$Fresh
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$info = [Diagnostics.ProcessStartInfo]::new((Resolve-Path -LiteralPath $Executable).Path, '--rust-ocr-worker')
$info.UseShellExecute = $false
$info.CreateNoWindow = $true
$info.RedirectStandardInput = $true
$info.RedirectStandardOutput = $true
if ($WideStrip -and $SmallText) { throw "Choose either WideStrip or SmallText" }
$width, $height, $fontSize = if ($WideStrip) {
    3840, 240, 54
} elseif ($SmallText) {
    1280, 720, 24
} else {
    600, 120, 54
}
$header = [Text.Encoding]::UTF8.GetBytes((@{
    width = $width
    height = $height
    engine = @{ Windows = @{ language = 'en-US' } }
} | ConvertTo-Json -Depth 4 -Compress))
$frames = foreach ($line in 'HELLO WORLD','GOOD MORNING') {
    $bmp = [Drawing.Bitmap]::new($width,$height)
    $g = [Drawing.Graphics]::FromImage($bmp)
    $font = [Drawing.Font]::new('Arial',$fontSize,[Drawing.GraphicsUnit]::Pixel)
    try {
        $g.Clear([Drawing.Color]::White)
        $g.DrawString($line,$font,[Drawing.Brushes]::Black,20,20)
        $g.Flush()
        $bits = $bmp.LockBits([Drawing.Rectangle]::new(0,0,$width,$height),[Drawing.Imaging.ImageLockMode]::ReadOnly,[Drawing.Imaging.PixelFormat]::Format32bppArgb)
        try {
            $bytes = [byte[]]::new($width*$height*4)
            [Runtime.InteropServices.Marshal]::Copy($bits.Scan0,$bytes,0,$bytes.Length)
            [pscustomobject]@{Text=$line; Bytes=$bytes}
        } finally { $bmp.UnlockBits($bits) }
    } finally { $font.Dispose(); $g.Dispose(); $bmp.Dispose() }
}

function Read-OcrBytes([IO.Stream]$Stream,[int]$Size) {
    $buffer = [byte[]]::new($Size)
    $offset = 0
    while ($offset -lt $Size) {
        $read = $Stream.ReadAsync($buffer,$offset,$Size-$offset)
        if (!$read.Wait(60000) -or !$read.Result) { throw "OCR worker stalled or exited" }
        $offset += $read.Result
    }
    return ,$buffer
}
$worker = $null
try {
    $samples = for ($i = 0; $i -le $Runs; $i++) {
        $frame = $frames[$i % 2]
        $timer = [Diagnostics.Stopwatch]::StartNew()
        if (!$worker) { $worker = [Diagnostics.Process]::Start($info) }
        $inputPipe = $worker.StandardInput.BaseStream
        $outputPipe = $worker.StandardOutput.BaseStream
        foreach ($block in ([BitConverter]::GetBytes($header.Length)), $header, $frame.Bytes) {
            if (!$inputPipe.WriteAsync($block,0,$block.Length).Wait(60000)) { throw "OCR write timed out" }
        }
        $inputPipe.Flush()
        $size = [BitConverter]::ToInt32((Read-OcrBytes $outputPipe 4),0)
        if ($size -le 0 -or $size -gt 16777216) { throw "Invalid OCR reply size" }
        $reply = Read-OcrBytes $outputPipe $size
        $timer.Stop()
        $result = [Text.Encoding]::UTF8.GetString($reply) | ConvertFrom-Json
        if (($result.Ok -replace '\s','') -ne ($frame.Text -replace '\s','')) { throw "Wrong OCR reply at frame $i" }
        if ($Fresh -or $i -eq $Runs) {
            $worker.StandardInput.Close()
            if (!$worker.WaitForExit(5000) -or $worker.ExitCode -ne 0) { throw "Worker did not exit cleanly" }
            $worker.Dispose()
            $worker = $null
        }
        if ($i -gt 0) { $timer.Elapsed.TotalMilliseconds }
    }
} finally {
    if ($worker) {
        if (!$worker.HasExited) { $worker.Kill(); $worker.WaitForExit() }
        $worker.Dispose()
    }
}
$sorted = @($samples | Sort-Object)
[pscustomobject]@{
    WideStrip = [bool]$WideStrip
    SmallText = [bool]$SmallText
    Fresh = [bool]$Fresh
    Runs = $Runs
    MedianMs = [math]::Round(($sorted[[math]::Floor(($Runs-1)/2)] + $sorted[[math]::Floor($Runs/2)])/2,2)
    P95Ms = [math]::Round($sorted[[math]::Ceiling(0.95*$Runs)-1],2)
}
