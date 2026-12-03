using Easydict.TranslationService.Models;

namespace Easydict.TranslationService;

/// <summary>
/// Interface for translation services.
/// </summary>
public interface ITranslationService
{
    IContextTranslationService? ContextTranslation => this as IContextTranslationService;
    IWordRefinementService? WordRefinement => this as IWordRefinementService;

    /// <summary>Whether translation prompts can choose a target from the user's language pair.</summary>
    bool SupportsAutomaticLanguageDirection => false;

    /// <summary>
    /// Unique identifier for this service type.
    /// </summary>
    string ServiceId { get; }

    /// <summary>
    /// Display name of the service.
    /// </summary>
    string DisplayName { get; }

    /// <summary>
    /// Whether this service requires an API key.
    /// </summary>
    bool RequiresApiKey { get; }

    /// <summary>
    /// Whether this service is currently configured and ready to use.
    /// </summary>
    bool IsConfigured { get; }

    /// <summary>
    /// Languages supported by this service.
    /// </summary>
    IReadOnlyList<Language> SupportedLanguages { get; }

    /// <summary>
    /// Check if a language pair is supported.
    /// </summary>
    bool SupportsLanguagePair(Language from, Language to);

    /// <summary>
    /// Translate text.
    /// </summary>
    /// <param name="request">Translation request.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Translation result.</returns>
    Task<TranslationResult> TranslateAsync(
        TranslationRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Detect the language of text.
    /// </summary>
    /// <param name="text">Text to detect.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Detected language.</returns>
    Task<Language> DetectLanguageAsync(
        string text,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Exception thrown when translation fails.
/// </summary>
public class TranslationException : Exception
{
    public TranslationException(string message) : base(message) { }
    public TranslationException(string message, Exception inner) : base(message, inner) { }

    /// <summary>
    /// Error code for categorizing the error.
    /// </summary>
    public TranslationErrorCode ErrorCode { get; init; } = TranslationErrorCode.Unknown;

    /// <summary>
    /// The service that threw the error.
    /// </summary>
    public string? ServiceId { get; init; }

    /// <summary>
    /// Optional machine-readable recovery action that UI surfaces can render as a button.
    /// </summary>
    public string? RecoveryAction { get; init; }

    /// <summary>
    /// Optional documentation URL for user-recoverable failures.
    /// </summary>
    public string? DocumentationUrl { get; init; }
}

/// <summary>
/// Translation error codes.
/// </summary>
public enum TranslationErrorCode
{
    Unknown,
    NetworkError,
    Timeout,
    RateLimited,
    InvalidApiKey,
    UnsupportedLanguage,
    TextTooLong,
    ServiceUnavailable,
    InvalidResponse,
    InvalidModel,
    LocalModelNeedsPreparation,

    /// <summary>
    /// The configured HTTP proxy could not be reached, so no request left the machine.
    /// Distinct from <see cref="NetworkError"/>: the fix is in the proxy settings, not the
    /// service, and retrying only delays the message the user needs to see.
    /// </summary>
    ProxyError,

    /// <summary>The selected AI profile is disabled and must not issue provider requests.</summary>
    ServiceDisabled,

    /// <summary>
    /// The configured endpoint is not a usable absolute http(s) URL, so no request was sent.
    /// Distinct from <see cref="InvalidResponse"/>: nothing reached the provider, and falling
    /// back to a default address would send the configured credentials to that host.
    /// </summary>
    InvalidConfiguration
}

