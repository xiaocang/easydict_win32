using System.Text.Json;
using Xunit.Abstractions;

namespace Easydict.Testing;

/// <summary>
/// Writes a privacy-safe observation into xUnit's captured test output. CI consumes
/// the marker from the test runner's TRX output and emits Tract evidence centrally.
/// </summary>
public static class TractEvidenceObservation
{
    private static readonly HashSet<string> AllowedFields = new(StringComparer.Ordinal)
    {
        "fingerprint",
        "translated_text_fingerprint",
    };

    public static void WriteFingerprint(
        ITestOutputHelper output,
        string eventName,
        string field,
        string sha256)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventName);
        if (!AllowedFields.Contains(field))
        {
            throw new ArgumentException("The evidence field is not allowlisted.", nameof(field));
        }

        if (sha256 is null || sha256.Length != 64 || sha256.Any(character => !Uri.IsHexDigit(character)))
        {
            throw new ArgumentException("Evidence values must be SHA-256 fingerprints.", nameof(sha256));
        }

        output.WriteLine("TRACT_OBSERVATION " + JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["event_name"] = eventName,
            ["field"] = field,
            ["sha256"] = sha256,
        }));
    }
}
