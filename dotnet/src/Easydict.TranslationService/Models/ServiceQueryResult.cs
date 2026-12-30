using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Easydict.TranslationService.Models;

/// <summary>
/// Represents a translation result from a single service with UI display state.
/// Mirrors macOS QueryResult's isShowing/manualShow pattern for collapse behavior.
/// </summary>
public sealed class ServiceQueryResult : INotifyPropertyChanged
{
    private TranslationResult? _result;
    private TranslationException? _error;
    private bool _isLoading;
    private bool _isStreaming;
    private string _streamingText = "";
    private bool _isExpanded = true;
    private bool _manuallyToggled;
    private bool _enabledQuery = true;
    private bool _hasQueried;
    private QueryMode _currentMode = QueryMode.Translation;
    private GrammarCorrectionResult? _grammarResult;
    private TranslationDiagnostics? _diagnostics;
    private AiRefinementDemoState? _aiRefinementDemo;

    public TranslationDiagnostics? Diagnostics
    {
        get => _diagnostics;
        set
        {
            if (ReferenceEquals(_diagnostics, value)) return;
            _diagnostics?.Complete(TranslationDiagnosticStatus.Cancelled);
            SetField(ref _diagnostics, value);
        }
    }

    /// <summary>
    /// Service identifier (e.g., "google", "deepl").
    /// </summary>
    public string ServiceId { get; init; } = "";

    /// <summary>
    /// Display name for the service (e.g., "Google Translate").
    /// </summary>
    public string ServiceDisplayName { get; init; } = "";

    /// <summary>
    /// Path to the service icon asset.
    /// </summary>
    public string ServiceIconPath => $"ms-appx:///Assets/ServiceIcons/{ServiceId}.png";

    /// <summary>
    /// Optional Labs refinement state, backed by provider capabilities for production results.
    /// </summary>
    public AiRefinementDemoState? AiRefinementDemo
    {
        get => _aiRefinementDemo;
        set
        {
            if (ReferenceEquals(_aiRefinementDemo, value)) return;
            _aiRefinementDemo?.Dispose();
            SetField(ref _aiRefinementDemo, value);
        }
    }

    /// <summary>
    /// Where the service comes from (built-in, imported dictionary, third-party plugin).
    /// Set once at row creation time so UI can mark non-native services distinctly.
    /// </summary>
    public ServiceOrigin Origin { get; init; } = ServiceOrigin.BuiltIn;

    /// <summary>
    /// True when the service is provided by a third-party plugin runtime.
    /// </summary>
    public bool IsPluginService => Origin.Kind == ServiceOriginKind.Plugin;

    /// <summary>
    /// Whether this service is capable of grammar correction for the source
    /// language under which this row was initialized. Set once at row creation
    /// time by the window's InitializeServiceResults().
    /// </summary>
    public bool IsGrammarCapable { get; init; }

    /// <summary>
    /// The translation result if successful.
    /// </summary>
    public TranslationResult? Result
    {
        get => _result;
        set
        {
            var wasContentVisible = ContentVisibility;
            if (SetField(ref _result, value))
            {
                if (value is not null) Diagnostics?.Complete(TranslationDiagnosticStatus.Completed);
                OnResultStateChanged(wasContentVisible);
            }
        }
    }

    /// <summary>
    /// The error if translation failed.
    /// </summary>
    public TranslationException? Error
    {
        get => _error;
        set
        {
            var wasContentVisible = ContentVisibility;
            if (SetField(ref _error, value))
            {
                if (value is not null) Diagnostics?.Complete(TranslationDiagnosticStatus.Failed);
                OnResultStateChanged(wasContentVisible);
            }
        }
    }

    /// <summary>
    /// Whether the service is currently translating.
    /// </summary>
    public bool IsLoading
    {
        get => _isLoading;
        set
        {
            if (SetField(ref _isLoading, value))
            {
                OnPropertyChanged(nameof(StatusText));
                OnPropertyChanged(nameof(ShowPendingQueryHint));
            }
        }
    }

    /// <summary>
    /// Whether the service is currently streaming a response.
    /// </summary>
    public bool IsStreaming
    {
        get => _isStreaming;
        set
        {
            var wasContentVisible = ContentVisibility;
            if (SetField(ref _isStreaming, value))
            {
                OnPropertyChanged(nameof(StatusText));
                OnPropertyChanged(nameof(DisplayText));
                NotifyContentVisibilityIfChanged(wasContentVisible);
            }
        }
    }

    /// <summary>
    /// Accumulated streaming text (updated during streaming).
    /// </summary>
    public string StreamingText
    {
        get => _streamingText;
        set
        {
            var wasContentVisible = ContentVisibility;
            if (SetField(ref _streamingText, value))
            {
                OnPropertyChanged(nameof(DisplayText));
                NotifyContentVisibilityIfChanged(wasContentVisible);
            }
        }
    }

    /// <summary>
    /// Whether the result content is expanded (visible).
    /// Maps to macOS isShowing property.
    /// </summary>
    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            var wasContentVisible = ContentVisibility;
            if (SetField(ref _isExpanded, value))
            {
                OnPropertyChanged(nameof(ArrowGlyph));
                NotifyContentVisibilityIfChanged(wasContentVisible);
            }
        }
    }

    /// <summary>
    /// Whether the user has manually toggled the expand state.
    /// Used to prevent auto-collapse of error results that user explicitly expanded.
    /// Maps to macOS manualShow property.
    /// </summary>
    public bool ManuallyToggled
    {
        get => _manuallyToggled;
        set => SetField(ref _manuallyToggled, value);
    }

    /// <summary>
    /// Whether this service should auto-query when translation is triggered.
    /// When true (default), service queries automatically and shows expanded.
    /// When false, service starts collapsed and only queries when user clicks to expand.
    /// Maps to macOS enabledQuery property.
    /// </summary>
    public bool EnabledQuery
    {
        get => _enabledQuery;
        set
        {
            if (SetField(ref _enabledQuery, value))
            {
                OnPropertyChanged(nameof(ShowPendingQueryHint));
            }
        }
    }

    /// <summary>
    /// Whether this service has been queried (either auto or on-demand).
    /// Used to track if a manual-query service needs to fetch results when expanded.
    /// </summary>
    public bool HasQueried
    {
        get => _hasQueried;
        private set
        {
            if (SetField(ref _hasQueried, value))
            {
                OnPropertyChanged(nameof(ShowPendingQueryHint));
            }
        }
    }

    /// <summary>
    /// The current query mode (Translation or GrammarCorrection).
    /// </summary>
    public QueryMode CurrentMode
    {
        get => _currentMode;
        set
        {
            if (SetField(ref _currentMode, value))
            {
                OnPropertyChanged(nameof(IsGrammarMode));
            }
        }
    }

    /// <summary>
    /// Whether the current mode is grammar correction.
    /// </summary>
    public bool IsGrammarMode => CurrentMode == QueryMode.GrammarCorrection;

    /// <summary>
    /// The grammar correction result if in grammar mode and completed.
    /// </summary>
    public GrammarCorrectionResult? GrammarResult
    {
        get => _grammarResult;
        set
        {
            var wasContentVisible = ContentVisibility;
            if (SetField(ref _grammarResult, value))
            {
                if (value is not null) Diagnostics?.Complete(TranslationDiagnosticStatus.Completed);
                OnPropertyChanged(nameof(HasResult));
                OnPropertyChanged(nameof(DisplayText));
                OnPropertyChanged(nameof(StatusText));
                NotifyContentVisibilityIfChanged(wasContentVisible);
            }
        }
    }

    /// <summary>
    /// Mark this service as having been queried.
    /// </summary>
    public void MarkQueried() => HasQueried = true;

    /// <summary>
    /// Clear the queried state so the service can be retried.
    /// Used when a manual query is cancelled before producing a result.
    /// </summary>
    public void ClearQueried()
    {
        HasQueried = false;
    }

    // Computed properties for UI binding

    /// <summary>
    /// Whether there is a result or error to display.
    /// </summary>
    public bool HasResult => Result != null || Error != null || GrammarResult != null;

    /// <summary>
    /// Whether the current result is a neutral informational outcome rather than a successful translation payload.
    /// </summary>
    public bool IsInfoResult => Result?.ResultKind == TranslationResultKind.NoResult;

    /// <summary>
    /// Whether there is a successful translation result available.
    /// </summary>
    public bool HasSuccessfulResult => Result?.ResultKind == TranslationResultKind.Success || GrammarResult != null;

    /// <summary>
    /// Whether the result is an error.
    /// </summary>
    public bool HasError => Error != null;

    /// <summary>
    /// Whether the error is a warning type that should auto-collapse.
    /// </summary>
    public bool IsWarningError => Error?.ErrorCode is
        TranslationErrorCode.UnsupportedLanguage or
        TranslationErrorCode.InvalidResponse;

    /// <summary>
    /// Whether to show the "Click to query" hint.
    /// Shown when service is manual-query (!EnabledQuery), not yet queried, and not loading.
    /// </summary>
    public bool ShowPendingQueryHint => !EnabledQuery && !HasQueried && !IsLoading;

    /// <summary>
    /// The translated text to display (or error message).
    /// During streaming, shows accumulated streaming text.
    /// In grammar mode, shows corrected text.
    /// </summary>
    public string DisplayText
    {
        get
        {
            // During streaming, show accumulated text
            if (IsStreaming && !string.IsNullOrEmpty(StreamingText))
                return StreamingText;

            if (IsGrammarMode && GrammarResult != null)
                return GrammarResult.CorrectedText;

            if (Result?.ResultKind == TranslationResultKind.NoResult)
                return Result.InfoMessage ?? "";

            return Result?.TranslatedText ?? Error?.Message ?? "";
        }
    }

    /// <summary>
    /// Arrow glyph based on expand state: ChevronDown when expanded, ChevronRight when collapsed.
    /// </summary>
    public string ArrowGlyph => IsExpanded ? "\uE70D" : "\uE76C";

    /// <summary>
    /// Content visibility based on expand state.
    /// Also visible during streaming to show incremental results.
    /// </summary>
    public bool ContentVisibility => IsExpanded && (HasResult || (IsStreaming && !string.IsNullOrEmpty(StreamingText)));

    /// <summary>
    /// Status text for the result (timing info or error).
    /// </summary>
    public string StatusText
    {
        get
        {
            if (IsStreaming) return "Streaming...";
            if (IsLoading) return IsGrammarMode ? "Checking..." : "Translating...";
            if (Error != null) return "Error";
            if (Result?.ResultKind == TranslationResultKind.NoResult) return "No result";
            if (IsGrammarMode && GrammarResult != null)
                return $"{GrammarResult.TimingMs}ms";
            if (Result != null)
                return Result.FromCache ? "cached" : $"{Result.TimingMs}ms";
            return "";
        }
    }

    /// <summary>
    /// Toggle the expanded state and mark as manually toggled.
    /// </summary>
    public void ToggleExpanded()
    {
        IsExpanded = !IsExpanded;
        if (IsExpanded)
        {
            ManuallyToggled = true;
        }
    }

    /// <summary>
    /// Apply auto-collapse logic for error results.
    /// Called after translation completes.
    /// </summary>
    public void ApplyAutoCollapseLogic()
    {
        // Auto-collapse warning errors unless user manually expanded
        if (HasError && IsWarningError && !ManuallyToggled)
        {
            IsExpanded = false;
        }
    }

    private void OnResultStateChanged(bool wasContentVisible)
    {
        OnPropertyChanged(nameof(HasResult));
        OnPropertyChanged(nameof(IsInfoResult));
        OnPropertyChanged(nameof(HasSuccessfulResult));
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(IsWarningError));
        OnPropertyChanged(nameof(ShowPendingQueryHint));
        OnPropertyChanged(nameof(DisplayText));
        OnPropertyChanged(nameof(StatusText));
        NotifyContentVisibilityIfChanged(wasContentVisible);
    }

    private void NotifyContentVisibilityIfChanged(bool wasContentVisible)
    {
        if (wasContentVisible != ContentVisibility)
        {
            OnPropertyChanged(nameof(ContentVisibility));
        }
    }

    /// <summary>
    /// Reset the result state for a new query.
    /// </summary>
    public void Reset()
    {
        if (AiRefinementDemo?.IsLive == true) AiRefinementDemo = null;
        Diagnostics?.Complete(TranslationDiagnosticStatus.Cancelled);
        Diagnostics = null;
        Result = null;
        Error = null;
        GrammarResult = null;
        IsLoading = false;
        IsStreaming = false;
        StreamingText = "";
        IsExpanded = EnabledQuery; // Auto-query services expand, manual-query services collapse
        ManuallyToggled = false;
        HasQueried = false;
        OnPropertyChanged(nameof(HasResult));
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(DisplayText));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(ShowPendingQueryHint));
    }

    #region INotifyPropertyChanged

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    #endregion
}
