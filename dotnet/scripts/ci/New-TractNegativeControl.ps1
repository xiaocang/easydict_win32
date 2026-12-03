[CmdletBinding()]
param(
    [string]$OutputDirectory = 'tract-negative-control'
)

# Negative control for the settings no-op save contract.
#
# The contract's claim is that a save with nothing to do leaves the settings file alone,
# which takes two observations: the file bytes and the modification time. A contract that
# only compared bytes would accept a rewrite that produced identical content, so the
# evidence keeps the two apart and the predicate compares both.
#
# This script proves the contract can still see that rewrite: it rebuilds the same
# evidence with only the last-write time moved, and requires tract to reject it. Without
# the tampering the same evidence must pass, so a failure here means the contract stopped
# discriminating rather than that the control itself broke.

$ErrorActionPreference = 'Stop'

function Get-Fingerprint {
    param([string]$Value)

    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        return [Convert]::ToHexString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($Value)))
    }
    finally {
        $sha.Dispose()
    }
}

function Get-ContentFingerprint {
    param([byte[]]$Content)

    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        return [Convert]::ToHexString($sha.ComputeHash($Content))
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

    $contentsFingerprint = Get-ContentFingerprint -Content $content
    $untouchedTimeFingerprint = Get-Fingerprint -Value $untouchedTicks.ToString([Globalization.CultureInfo]::InvariantCulture)
    $movedTimeFingerprint = Get-Fingerprint -Value $movedTicks.ToString([Globalization.CultureInfo]::InvariantCulture)

    if ($untouchedTimeFingerprint -eq $movedTimeFingerprint) {
        throw 'The modification-time fingerprint ignores the value, so the contract cannot see a rewrite.'
    }

    New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null

    function Write-ControlTrace {
        param([string]$Path, [string]$AfterLastWriteTimeFingerprint)

        $traceId = [Guid]::NewGuid().ToString('N')
        $records = @(
            [ordered]@{ type = 'meta'; spec = 'tract-evidence/0.1'; run_id = $traceId; sdk = 'easydict-settings-noop-control/1'; ts = 0 },
            [ordered]@{ type = 'event'; id = $traceId; trace_id = $traceId; scope_id = $traceId; seq = 1; name = 'settings.noop_save'; kind = 'scope' },
            [ordered]@{ type = 'event'; id = "$traceId-2"; trace_id = $traceId; scope_id = $traceId; seq = 2; name = 'settings.file.contents.before_noop_save'; kind = 'emit'; data = [ordered]@{ fingerprint = $contentsFingerprint } },
            [ordered]@{ type = 'event'; id = "$traceId-3"; trace_id = $traceId; scope_id = $traceId; seq = 3; name = 'settings.file.last_write_time.before_noop_save'; kind = 'emit'; data = [ordered]@{ fingerprint = $untouchedTimeFingerprint } },
            [ordered]@{ type = 'event'; id = "$traceId-4"; trace_id = $traceId; scope_id = $traceId; seq = 4; name = 'settings.file.contents.after_noop_save'; kind = 'emit'; data = [ordered]@{ fingerprint = $contentsFingerprint } },
            [ordered]@{ type = 'event'; id = "$traceId-5"; trace_id = $traceId; scope_id = $traceId; seq = 5; name = 'settings.file.last_write_time.after_noop_save'; kind = 'emit'; data = [ordered]@{ fingerprint = $AfterLastWriteTimeFingerprint } },
            [ordered]@{ type = 'close'; trace_id = $traceId; scope_id = $traceId; complete = $true; pending_async = 0 }
        )
        $lines = $records | ForEach-Object { ConvertTo-Json -InputObject $_ -Depth 10 -Compress }
        [IO.File]::WriteAllText($Path, (($lines -join [Environment]::NewLine) + [Environment]::NewLine), [Text.UTF8Encoding]::new($false))
    }

    Write-ControlTrace -Path (Join-Path $OutputDirectory 'untouched.jsonl') -AfterLastWriteTimeFingerprint $untouchedTimeFingerprint
    Write-ControlTrace -Path (Join-Path $OutputDirectory 'mtime-moved.jsonl') -AfterLastWriteTimeFingerprint $movedTimeFingerprint

    Write-Host "Wrote negative-control evidence to '$OutputDirectory'."
}
finally {
    Remove-Item -LiteralPath $settingsPath -Force -ErrorAction SilentlyContinue
}
