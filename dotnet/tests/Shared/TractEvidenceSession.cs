using System.Text;
using System.Text.Json;

namespace Easydict.Testing;

/// <summary>
/// Writes one Tract evidence session from values observed by a test. This is test-only
/// plumbing: it does not instrument or change the application under test.
/// </summary>
public sealed class TractEvidenceSession : IDisposable
{
    private readonly string _outputPath;
    private readonly string _traceId = $"{Environment.ProcessId}-{Guid.NewGuid():N}";
    private readonly List<object> _records = [];
    private int _sequence;
    private bool _completed;

    private TractEvidenceSession(string scopeName, string fileName)
    {
        var outputDirectory = Environment.GetEnvironmentVariable("TRACT_EVIDENCE_DIR");
        if (string.IsNullOrWhiteSpace(outputDirectory))
        {
            outputDirectory = Path.Combine(Path.GetTempPath(), "Easydict.TractEvidence");
        }

        Directory.CreateDirectory(outputDirectory);
        _outputPath = Path.Combine(outputDirectory, fileName);
        _records.Add(new
        {
            type = "meta",
            spec = "tract-evidence/0.1",
            run_id = _traceId,
            sdk = "easydict-tests/1",
            ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        });
        AddEvent(scopeName, "scope", null);
    }

    public static TractEvidenceSession Start(string scopeName, string fileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeName);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        if (Path.GetFileName(fileName) != fileName)
        {
            throw new ArgumentException("Evidence file name must not contain a directory path.", nameof(fileName));
        }

        return new TractEvidenceSession(scopeName, fileName);
    }

    public void EmitFingerprints(string eventName, params (string Field, string Sha256)[] fingerprints)
    {
        ObjectDisposedException.ThrowIf(_completed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventName);
        ArgumentNullException.ThrowIfNull(fingerprints);
        if (fingerprints.Length == 0)
        {
            throw new ArgumentException("At least one fingerprint is required.", nameof(fingerprints));
        }

        var data = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (field, sha256) in fingerprints)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(field);
            if (sha256 is null || sha256.Length != 64 || sha256.Any(character => !Uri.IsHexDigit(character)))
            {
                throw new ArgumentException($"Evidence field '{field}' must contain a SHA-256 fingerprint.", nameof(fingerprints));
            }

            if (!data.TryAdd(field, sha256))
            {
                throw new ArgumentException($"Evidence field '{field}' is duplicated.", nameof(fingerprints));
            }
        }

        AddEvent(eventName, "emit", data);
    }

    /// <summary>Mark the observation complete and write the JSONL session.</summary>
    public void Complete()
    {
        ObjectDisposedException.ThrowIf(_completed, this);
        _records.Add(new
        {
            type = "close",
            trace_id = _traceId,
            scope_id = _traceId,
            complete = true,
            pending_async = 0,
        });
        var content = string.Join(Environment.NewLine, _records.Select(record => JsonSerializer.Serialize(record))) + Environment.NewLine;
        File.WriteAllText(_outputPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        _completed = true;
    }

    private void AddEvent(string eventName, string kind, object? data)
    {
        var sequence = ++_sequence;
        _records.Add(new
        {
            type = "event",
            id = kind == "scope" ? _traceId : $"{_traceId}-{sequence}",
            trace_id = _traceId,
            scope_id = _traceId,
            seq = sequence,
            name = eventName,
            kind,
            data,
        });
    }

    public void Dispose()
    {
        // Incomplete test runs do not produce a close record and therefore cannot
        // accidentally create passing absence evidence.
    }
}
