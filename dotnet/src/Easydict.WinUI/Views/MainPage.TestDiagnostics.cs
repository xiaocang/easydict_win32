#if WINUI_TEST
using System.Text.Json;
using Easydict.TranslationService.Models;
using Easydict.WinUI.Models;
using Easydict.WinUI.Services;
using Easydict.WinUI.Services.SavedItems;
using Easydict.WinUI.Views.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Easydict.WinUI.Views;

public sealed partial class MainPage
{
    private void InitializeSavedQueryDiagnostics()
    {
        if (Environment.GetEnvironmentVariable("EASYDICT_SAVED_ITEMS_DIAGNOSTICS") != "1") return;
        var seed = new KeyboardAccelerator
        {
            Key = VirtualKey.F10,
            Modifiers = VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift
        };
        seed.Invoked += async (_, args) =>
        {
            args.Handled = true;
            var draft = new QuerySnapshotDraft("Live favorite regression", "en", "zh", SavedQueryKind.Translation,
                QuerySourceKind.Manual, historyEnabled: true);
            _currentSnapshotDraft = draft;
            var results = _serviceResults.Take(2).ToArray();
            string? error = null;
            try
            {
                foreach (var result in results)
                {
                    var diagnosticScenario = Environment.GetEnvironmentVariable("EASYDICT_QUERY_DIAGNOSTICS_TEST");
                    if (diagnosticScenario is "completed" or "timeout" or "running")
                    {
                        result.Diagnostics = new TranslationDiagnostics();
                        using (result.Diagnostics.Measure(TranslationDiagnosticStage.QueryPreparation))
                            await Task.Delay(20);
                        using (result.Diagnostics.Measure(TranslationDiagnosticStage.ResponseHeaders))
                            await Task.Delay(30);
                    }
                    result.Result = new TranslationResult
                    {
                        OriginalText = draft.SourceText,
                        TranslatedText = "Successful local fixture result",
                        ServiceName = result.ServiceDisplayName
                    };
                    result.MarkQueried();
                    draft.TryAddTranslation(result.ServiceId, result.ServiceDisplayName, _serviceResults.IndexOf(result), result.Result);
                    if (diagnosticScenario is "timeout" or "running")
                    {
                        result.Result = null;
                        // A fresh record represents an in-flight query rather than a completed one.
                        var diagnostics = result.Diagnostics!.Fork();
                        result.Diagnostics = diagnostics;
                        diagnostics.Measure(TranslationDiagnosticStage.FirstOutput);
                        if (diagnosticScenario == "timeout")
                            result.Error = new Easydict.TranslationService.TranslationException("Fixture request timed out")
                            {
                                ErrorCode = Easydict.TranslationService.TranslationErrorCode.Timeout
                            };
                        else
                            result.IsLoading = true;
                    }
                    RefreshServiceResultView(result);
                }
                // Exercise the same optional persistence/read pair used by both
                // automatic-query and manual-provider completion, without a provider call.
                await SavedItemsService.Instance.RecordSnapshotAsync(draft);
                await RefreshCurrentQueryFavoriteAsync(draft);
            }
            catch (Exception exception)
            {
                error = exception.ToString();
            }
            var reportPath = Path.Combine(SettingsService.ResolveSettingsDirectory(), "live-query-favorites.json");
            var temporaryPath = reportPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await File.WriteAllTextAsync(temporaryPath, JsonSerializer.Serialize(new
            {
                QueryId = draft.Id, Providers = results.Select(result => result.ServiceId).ToArray(), Error = error
            }));
            File.Move(temporaryPath, reportPath, overwrite: true);
        };
        KeyboardAccelerators.Add(seed);
    }

    /// <summary>
    /// Fixed, credential-free sample for the Markdown + LaTeX recording and the card-level
    /// regression tests. It deliberately contains every construct the feature adds: a heading,
    /// emphasis, a list, inline code, inline and display math, a table and a quote with math.
    /// </summary>
    internal const string MarkdownDiagnosticsTranslation =
        "## 磁盘清理报告\n\n"
        + "本次回收了 **870 GiB**，逻辑大小 301 GB，实际占用 294 GB。\n\n"
        + "- `wsl --shutdown` 之后才能压缩\n"
        + "- 压缩期间不要打开 VS Code\n\n"
        + "行内公式 \\(x^2 + y^2\\)，块级公式：\n\n"
        + "\\[\n"
        + "a^2 + b^2 = c^2\n"
        + "\\]\n\n"
        + "| 项目 | 数值 |\n"
        + "| --- | --- |\n"
        + "| 逻辑 | 301 GB |\n"
        + "| 实际 | 294 GB |\n\n"
        + "> 引用里的公式 \\(a + b\\) 也要保留。\n";

    private void InitializeMarkdownDiagnostics()
    {
        if (Environment.GetEnvironmentVariable("EASYDICT_MARKDOWN_DIAGNOSTICS") != "1") return;
        var seed = new KeyboardAccelerator
        {
            Key = VirtualKey.F9,
            Modifiers = VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift
        };
        seed.Invoked += (_, args) =>
        {
            args.Handled = true;
            var result = _serviceResults.FirstOrDefault();
            if (result is null) return;

            // The switch is read when the card renders, so turning it on here is enough for
            // this one result and leaves the user's saved settings untouched.
            SettingsService.Instance.MarkdownResultRenderingEnabled = true;
            SettingsService.Instance.AiContextLabEnabled = true;
            SettingsService.Instance.AiWordRefinementLabEnabled = true;
            var aiRefinement = new AiRefinementDemoState(
                MarkdownDiagnosticsTranslation,
                supportsAiExtensions: true,
                contextFeatureEnabled: true,
                wordRefinementEnabled: true);
            result.Error = null;
            result.IsExpanded = true;
            result.IsLoading = false;
            result.IsStreaming = false;
            result.StreamingText = string.Empty;
            result.Result = new TranslationResult
            {
                OriginalText = "Markdown + LaTeX fixture",
                TranslatedText = MarkdownDiagnosticsTranslation,
                TargetLanguage = Easydict.TranslationService.Models.Language.SimplifiedChinese,
                ServiceName = result.ServiceDisplayName
            };
            result.AiRefinementDemo = aiRefinement;
            result.MarkQueried();
            RefreshServiceResultView(result);
        };
        KeyboardAccelerators.Add(seed);

        var grammarSeed = new KeyboardAccelerator
        {
            Key = VirtualKey.F8,
            Modifiers = VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift
        };
        grammarSeed.Invoked += (_, args) =>
        {
            args.Handled = true;
            DispatcherQueue.TryEnqueue(ApplyMarkdownGrammarDemo);
        };
        KeyboardAccelerators.Add(grammarSeed);

        var grammarSeedTrigger = new Button
        {
            Width = 32,
            Height = 32,
            Content = "Grammar fixture",
            HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Left,
            VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Top,
            Visibility = Microsoft.UI.Xaml.Visibility.Visible
        };
        AutomationProperties.SetAutomationId(grammarSeedTrigger, "MarkdownGrammarDemoTrigger");
        AutomationProperties.SetName(grammarSeedTrigger, "Markdown grammar demo");
        grammarSeedTrigger.Click += (_, _) => DispatcherQueue.TryEnqueue(ApplyMarkdownGrammarDemo);
        RootGrid.Children.Add(grammarSeedTrigger);

        var lateSizeTrigger = new Button
        {
            Width = 32,
            Height = 32,
            Content = "Late size",
            HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Left,
            VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Top,
            Visibility = Microsoft.UI.Xaml.Visibility.Visible
        };
        AutomationProperties.SetAutomationId(lateSizeTrigger, "MarkdownGrammarLateSizeTrigger");
        AutomationProperties.SetName(lateSizeTrigger, "Markdown grammar late size pending");
        lateSizeTrigger.Click += (_, _) => DispatcherQueue.TryEnqueue(ApplyMarkdownGrammarLateSizeDemo);
        RootGrid.Children.Add(lateSizeTrigger);

        var wordFixtureTrigger = new Button
        {
            Width = 32,
            Height = 32,
            Content = "Word fixture",
            HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Left,
            VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Top,
            Visibility = Microsoft.UI.Xaml.Visibility.Visible
        };
        AutomationProperties.SetAutomationId(wordFixtureTrigger, "MarkdownWordFixtureTrigger");
        AutomationProperties.SetName(wordFixtureTrigger, "Markdown word fixture pending");
        wordFixtureTrigger.Click += (_, _) => DispatcherQueue.TryEnqueue(ApplyMarkdownWordFixtureDemo);
        RootGrid.Children.Add(wordFixtureTrigger);

    }

    private void ApplyMarkdownWordFixtureDemo()
    {
        var trigger = RootGrid.Children
            .OfType<Button>()
            .FirstOrDefault(candidate =>
                string.Equals(
                    AutomationProperties.GetAutomationId(candidate),
                    "MarkdownWordFixtureTrigger",
                    StringComparison.Ordinal));
        var result = _serviceResults.FirstOrDefault(
            candidate => string.Equals(candidate.ServiceId, "bing", StringComparison.OrdinalIgnoreCase));
        if (result is null)
        {
            if (trigger is not null)
            {
                AutomationProperties.SetName(trigger, "Markdown word fixture no Bing card");
            }
            return;
        }

        const string wordText = "安静的空间，让想法自由生长。";
        var aiRefinement = new AiRefinementDemoState(
            wordText,
            supportsAiExtensions: true,
            contextFeatureEnabled: true,
            wordRefinementEnabled: true);
        result.Error = null;
        result.IsExpanded = true;
        result.IsLoading = false;
        result.IsStreaming = false;
        result.StreamingText = string.Empty;
        result.Result = new TranslationResult
        {
            OriginalText = "A quiet space lets ideas grow.",
            TranslatedText = wordText,
            TargetLanguage = Easydict.TranslationService.Models.Language.SimplifiedChinese,
            ServiceName = result.ServiceDisplayName
        };
        result.AiRefinementDemo = aiRefinement;
        result.MarkQueried();
        RefreshServiceResultView(result);

        if (trigger is not null)
        {
            AutomationProperties.SetName(trigger, "Markdown word fixture received for bing");
        }
    }

    private void ApplyMarkdownGrammarLateSizeDemo()
    {
        var trigger = RootGrid.Children
            .OfType<Button>()
            .FirstOrDefault(candidate =>
                string.Equals(
                    AutomationProperties.GetAutomationId(candidate),
                    "MarkdownGrammarLateSizeTrigger",
                    StringComparison.Ordinal));
        var probeResult = MarkdownDiagnosticLateSizeResult.NotDelivered;
        foreach (var control in _resultControls)
        {
            if (control is ServiceResultItem item
                && string.Equals(item.ServiceResult?.ServiceId, "bing", StringComparison.OrdinalIgnoreCase))
            {
                probeResult = item.InjectDiagnosticGrammarLateSize(123);
                break;
            }
        }

        if (trigger is not null)
        {
            AutomationProperties.SetName(
                trigger,
                probeResult switch
                {
                    MarkdownDiagnosticLateSizeResult.DeliveredRejected =>
                        "Markdown grammar late size delivered and rejected",
                    MarkdownDiagnosticLateSizeResult.DeliveredAccepted =>
                        "Markdown grammar late size delivered and accepted",
                    _ => "Markdown grammar late size not delivered"
                });
        }
    }

    private void ApplyMarkdownGrammarDemo()
    {
        var result = _serviceResults.FirstOrDefault(
            candidate => string.Equals(candidate.ServiceId, "bing", StringComparison.OrdinalIgnoreCase));
        var trigger = RootGrid.Children
            .OfType<Button>()
            .FirstOrDefault(candidate =>
                string.Equals(
                    AutomationProperties.GetAutomationId(candidate),
                    "MarkdownGrammarDemoTrigger",
                    StringComparison.Ordinal));
        if (result is null)
        {
            if (trigger is not null)
            {
                trigger.Content = "Grammar fixture: no Bing card";
            }
            return;
        }

        if (trigger is not null)
        {
            var cardIndex = _serviceResults.IndexOf(result);
            trigger.Content = $"Grammar fixture received: bing:{cardIndex}";
            AutomationProperties.SetName(trigger, $"Markdown grammar demo received for bing {cardIndex}");
        }

        result.CurrentMode = Easydict.TranslationService.Models.QueryMode.GrammarCorrection;
        result.GrammarResult = new Easydict.TranslationService.Models.GrammarCorrectionResult
        {
            OriginalText = "Disk cleanup report",
            CorrectedText = "Disk cleanup report",
            Explanation = "No grammar issues found.",
            ServiceName = result.ServiceDisplayName
        };
        result.Error = null;
        result.IsExpanded = true;
        result.IsLoading = false;
        result.IsStreaming = false;
        RefreshServiceResultView(result);
    }
}
#endif
