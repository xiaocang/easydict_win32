[CmdletBinding()]
param(
    [string]$OutputDirectory = 'tract-negative-control'
)

# Negative control for the settings no-op save contract.
#
# The contract's claim is that a save with nothing to do leaves the settings file alone,
# including its modification time. A fingerprint over the file *content only* would also
# accept a rewrite that produced identical bytes, so the evidence fingerprint covers the
# bytes plus the last-write time. This script proves the contract is still able to see such
# a rewrite once the modification time moves on its own: it rebuilds the same evidence with
# only the "after" fingerprint replaced by the fingerprint of identical bytes carrying a
# later modification time, and requires tract to reject it.
#
# Without the tampering the same evidence must pass, so a failure here means the contract
# has stopped discriminating rather than that the control itself broke.

$ErrorActionPreference = 'Stop'

function Get-SettingsFileFingerprint {
    param([byte[]]$Content, [long]$ModificationTicks)

    $stamp = [BitConverter]::GetBytes($ModificationTicks)
    $combined = New-Object byte[] ($Content.Length + $stamp.Length)
    [Buffer]::BlockCopy($Content, 0, $combined, 0, $Content.Length)
    [Buffer]::BlockCopy($stamp, 0, $combined, $Content.Length, $stamp.Length)
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        return [Convert]::ToHexString($sha.ComputeHash($combined))
    }
    finally {
        $sha.Dispose()
    }
}

$settingsPath = Join-Path ([IO.Path]::GetTempPath()) ("tract-control-" + [Guid]::NewGuid().ToString('N') + ".json")
[IO.File]::WriteAllText($settingsPath, '{"OpenAIApiKey":"placeholder"}', [Text.UTF8Encoding]::new($false))

try {
    $content = [IO.File]::ReadAllBytes($settingsPath)
    $untouchedTicks = ([DateTime]::new(2024, 1, 1, 0, 0, 0, [DateTimeKind]::Utc)).Ticks
    $movedTicks = $untouchedTicks + [TimeSpan]::FromSeconds(1).Ticks

    $untouchedFingerprint = Get-SettingsFileFingerprint -Content $content -ModificationTicks $untouchedTicks
    $rewrittenFingerprint = Get-SettingsFileFingerprint -Content $content -ModificationTicks $movedTicks

    if ($untouchedFingerprint -eq $rewrittenFingerprint) {
        throw 'The settings file fingerprint ignores the modification time, so the contract cannot see a rewrite.'
    }

    New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null

    function Write-ControlTrace {
        param([string]$Path, [string]$AfterFingerprint)

        $traceId = [Guid]::NewGuid().ToString('N')
        $records = @(
            [ordered]@{ type = 'meta'; spec = 'tract-evidence/0.1'; run_id = $traceId; sdk = 'easydict-settings-noop-control/1'; ts = 0 },
            [ordered]@{ type = 'event'; id = $traceId; trace_id = $traceId; scope_id = $traceId; seq = 1; name = 'settings.noop_save'; kind = 'scope' },
            [ordered]@{ type = 'event'; id = "$traceId-2"; trace_id = $traceId; scope_id = $traceId; seq = 2; name = 'settings.file.before_noop_save'; kind = 'emit'; data = [ordered]@{ fingerprint = $untouchedFingerprint } },
            [ordered]@{ type = 'event'; id = "$traceId-3"; trace_id = $traceId; scope_id = $traceId; seq = 3; name = 'settings.file.after_noop_save'; kind = 'emit'; data = [ordered]@{ fingerprint = $AfterFingerprint } },
            [ordered]@{ type = 'close'; trace_id = $traceId; scope_id = $traceId; complete = $true; pending_async = 0 }
        )
        $lines = $records | ForEach-Object { ConvertTo-Json -InputObject $_ -Depth 10 -Compress }
        [IO.File]::WriteAllText($Path, (($lines -join [Environment]::NewLine) + [Environment]::NewLine), [Text.UTF8Encoding]::new($false))
    }

    Write-ControlTrace -Path (Join-Path $OutputDirectory 'untouched.jsonl') -AfterFingerprint $untouchedFingerprint
    Write-ControlTrace -Path (Join-Path $OutputDirectory 'mtime-moved.jsonl') -AfterFingerprint $rewrittenFingerprint

    Write-Host "Wrote negative-control evidence to '$OutputDirectory'."
}
finally {
    Remove-Item -LiteralPath $settingsPath -Force -ErrorAction SilentlyContinue
}
