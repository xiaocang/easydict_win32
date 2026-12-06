using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit.Abstractions;

namespace Easydict.Testing;

/// <summary>
/// Writes a privacy-safe observation into xUnit's captured test output. CI consumes
/// the marker from the test runner's TRX output and emits Tract evidence centrally.
/// </summary>
/// <remarks>
/// Every observation carries the call site that produced it (<c>file</c>, <c>func</c>,
/// <c>line</c>), because Tract renders evidence against source locations and a contract
/// anchor is only a fallback for evidence that has none. The path is written as a
/// repository-relative POSIX path and the function name has any compiler-generated async
/// state-machine suffix removed, so one test produces the same location on every machine.
/// </remarks>
public static class TractEvidenceObservation
{
    /// <summary>Fingerprint fields a test may publish. Values are SHA-256, never plaintext.</summary>
    private static readonly HashSet<string> AllowedFields = new(StringComparer.Ordinal)
    {
        "fingerprint",
        "translated_text_fingerprint",
        "api_key",
        "endpoint",
        "model",
        "contents",
        "last_write_time",
        "sign_in_enabled",
        "sign_out_visible",
        "model_selectable",
        "device_code_visible",
    };

    /// <summary>
    /// Numeric measurements a UI test may publish. Unlike the fingerprint fields these
    /// carry the observed value itself, so a contract can compare a delta or a bound.
    /// </summary>
    private static readonly HashSet<string> AllowedMeasurementFields = new(StringComparer.Ordinal)
    {
        "title_height_min",
        "title_height_max",
        "scroll_top_min",
        "scroll_top_max",
        "item_height_min",
        "item_height_max",
        "loading_samples",
        "favorite_present_while_loading_samples",
        "favorite_missing_while_loading_samples",
    };

    /// <summary>
    /// Publishes one fingerprint under one event name: the common case, where a single
    /// value crosses a single boundary.
    /// </summary>
    public static void WriteFingerprint(
        ITestOutputHelper output,
        string eventName,
        string field,
        string sha256,
        [CallerFilePath] string callerFilePath = "",
        [CallerMemberName] string callerMemberName = "",
        [CallerLineNumber] int callerLineNumber = 0)
    {
        ArgumentNullException.ThrowIfNull(output);
        WriteObservation(
            output,
            eventName,
            new Dictionary<string, string>(StringComparer.Ordinal) { [field] = sha256 },
            callerFilePath,
            callerMemberName,
            callerLineNumber);
    }

    /// <summary>
    /// Publishes several fingerprints as one event, so a contract can compare the fields of
    /// one snapshot and report which field changed instead of an opaque combined hash.
    /// </summary>
    public static void WriteSnapshot(
        ITestOutputHelper output,
        string eventName,
        IReadOnlyDictionary<string, string> fingerprints,
        [CallerFilePath] string callerFilePath = "",
        [CallerMemberName] string callerMemberName = "",
        [CallerLineNumber] int callerLineNumber = 0)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(fingerprints);
        if (fingerprints.Count == 0)
        {
            throw new ArgumentException("A snapshot observation needs at least one field.", nameof(fingerprints));
        }

        WriteObservation(
            output,
            eventName,
            new Dictionary<string, string>(fingerprints, StringComparer.Ordinal),
            callerFilePath,
            callerMemberName,
            callerLineNumber);
    }

    /// <summary>
    /// Publishes numeric measurements as one event. The contract reads these as typed
    /// numbers, so it can assert a bound such as "the title row moved at most 2 px".
    /// </summary>
    public static void WriteMeasurements(
        ITestOutputHelper output,
        string eventName,
        IReadOnlyDictionary<string, long> measurements,
        [CallerFilePath] string callerFilePath = "",
        [CallerMemberName] string callerMemberName = "",
        [CallerLineNumber] int callerLineNumber = 0)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(measurements);
        if (measurements.Count == 0)
        {
            throw new ArgumentException("A measurement observation needs at least one field.", nameof(measurements));
        }

        var values = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var (field, value) in measurements)
        {
            if (!AllowedMeasurementFields.Contains(field))
            {
                throw new ArgumentException($"The measurement field '{field}' is not allowlisted.", nameof(measurements));
            }

            if (value < 0)
            {
                throw new ArgumentException("Measurement values must be non-negative integers.", nameof(measurements));
            }

            values[field] = value;
        }

        WriteMarker(output, eventName, values, callerFilePath, callerMemberName, callerLineNumber);
    }

    private static void WriteObservation(
        ITestOutputHelper output,
        string eventName,
        Dictionary<string, string> fingerprints,
        string callerFilePath,
        string callerMemberName,
        int callerLineNumber)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventName);

        foreach (var (field, value) in fingerprints)
        {
            if (!AllowedFields.Contains(field))
            {
                throw new ArgumentException($"The evidence field '{field}' is not allowlisted.", nameof(fingerprints));
            }

            if (value is null || value.Length != 64 || value.Any(character => !Uri.IsHexDigit(character)))
            {
                throw new ArgumentException("Evidence values must be SHA-256 fingerprints.", nameof(fingerprints));
            }
        }

        var values = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var (field, value) in fingerprints)
        {
            values[field] = value;
        }

        WriteMarker(output, eventName, values, callerFilePath, callerMemberName, callerLineNumber);
    }

    private static void WriteMarker(
        ITestOutputHelper output,
        string eventName,
        IReadOnlyDictionary<string, object> values,
        string callerFilePath,
        string callerMemberName,
        int callerLineNumber)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventName);
        output.WriteLine("TRACT_OBSERVATION " + JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["event_name"] = eventName,
            ["values"] = values,
            ["src"] = new Dictionary<string, object>
            {
                ["file"] = NormalizeSourcePath(callerFilePath),
                ["func"] = NormalizeFunctionName(callerMemberName),
                ["line"] = callerLineNumber,
            },
        }));
    }

    /// <summary>
    /// Turns the compile-time source path into a repository-relative POSIX path. The build
    /// path differs per machine and agent, so it must never reach the evidence verbatim.
    /// </summary>
    internal static string NormalizeSourcePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        var normalized = path.Replace('\\', '/');
        const string anchor = "/dotnet/";
        var index = normalized.IndexOf(anchor, StringComparison.Ordinal);
        if (index >= 0)
        {
            return normalized[(index + 1)..];
        }

        // A path already relative to the repository root starts with the same segment.
        if (normalized.StartsWith("dotnet/", StringComparison.Ordinal))
        {
            return normalized;
        }

        return normalized[(normalized.LastIndexOf('/') + 1)..];
    }

    /// <summary>
    /// Removes the compiler-generated async state-machine suffix, so a location recorded
    /// inside an async test names the test instead of its generated <c>MoveNext</c>.
    /// </summary>
    internal static string NormalizeFunctionName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        var trimmed = name.Trim();
        if (trimmed.EndsWith(".MoveNext", StringComparison.Ordinal))
        {
            trimmed = trimmed[..^".MoveNext".Length];
        }

        // "<Containing>+<MethodName>d__12" or "<MethodName>d__12": the generated state
        // machine wraps the method it belongs to, so the method name is the useful location.
        var generated = Regex.Match(trimmed, @"^(?:[^<>]*[.+])?<(?<inner>[^<>]+)>d__\d+$");
        if (generated.Success)
        {
            return generated.Groups["inner"].Value;
        }

        var bareStateMachine = Regex.Match(trimmed, @"^(?<outer>[^<>]+)\.d__\d+$");
        if (bareStateMachine.Success)
        {
            return bareStateMachine.Groups["outer"].Value;
        }

        return trimmed;
    }
}
