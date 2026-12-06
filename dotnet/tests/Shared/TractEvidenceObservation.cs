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

        output.WriteLine("TRACT_OBSERVATION " + JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["event_name"] = eventName,
            ["values"] = fingerprints,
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
