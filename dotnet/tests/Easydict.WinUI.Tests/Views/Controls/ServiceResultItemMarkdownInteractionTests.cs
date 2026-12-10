using Easydict.TranslationService.Models;
using Easydict.TranslationService.Services;
using Easydict.WinUI.Services;
using Easydict.WinUI.Views.Controls;
using FluentAssertions;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Xunit;

namespace Easydict.WinUI.Tests.Views.Controls;

/// <summary>
/// The contract between the two views of one result card: a formatted document may not leave a
/// word popup or a highlight behind, going back to raw text must make the same word clickable
/// again, and switching the card to grammar correction must drop the document and any reply that
/// was still in flight.
///
/// The card is real, the translation carries Markdown and math, and the word layer is fed by a
/// local stub over HTTP, so no provider account or network access is involved.
/// </summary>
[Trait("Category", "WinUI")]
public sealed class ServiceResultItemMarkdownInteractionTests
{
    private const string MarkdownTranslation = "## 安静的空间\n\n让想法**自由生长**。";

    [SkippableFact]
    public async Task FormattedViewDropsWordSelectionAndRawViewRestoresIt()
    {
        Skip.IfNot(WinUITestHelper.CanCreateWindow, WinUITestHelper.SkipReason);

        var settings = SettingsService.Instance;
        var previousMarkdown = settings.MarkdownResultRenderingEnabled;
        var previousContext = settings.AiContextLabEnabled;
        var previousWords = settings.AiWordRefinementLabEnabled;
        settings.MarkdownResultRenderingEnabled = true;
        settings.AiContextLabEnabled = true;
        settings.AiWordRefinementLabEnabled = true;

        using var client = new HttpClient(new MarkdownWordResponseHandler());
        var service = new MagpieService(client);
        service.Configure("http://127.0.0.1:4545/v1/chat/completions", "", "test-model");
        var translation = new TranslationResult
        {
            OriginalText = "A quiet space lets ideas grow.",
            TranslatedText = MarkdownTranslation,
            TargetLanguage = Language.SimplifiedChinese,
            ServiceName = "Magpie"
        };
        using var state = AiRefinementDemoState.CreateLive(service, translation, true, true)!;
        var row = new ServiceQueryResult
        {
            ServiceId = "magpie",
            ServiceDisplayName = "Magpie",
            Result = translation,
            AiRefinementDemo = state,
            IsExpanded = true
        };

        var card = new ServiceResultItem();
        var window = new Window { Content = card };
        window.Activate();
        try
        {
            card.ServiceResult = row;
            var demoText = FindByAutomationId<RichTextBlock>(card, "AiRefinementDemoInteractiveTranslation");
            var toggle = FindByAutomationId<Button>(card, "MarkdownViewToggle");
            var host = FindByName<Grid>(card, "MarkdownWebViewHost");
            var flyout = (Flyout)card.FindName("DemoCandidateFlyout");

            // A Markdown result renders on its own; the badge is the way back to raw text.
            (await WaitOnUiAsync(card.DispatcherQueue,
                () => demoText.Visibility == Visibility.Collapsed, TimeSpan.FromSeconds(30)))
                .Should().BeTrue("the formatted document must report a height and take over");
            (await OnUiAsync(card.DispatcherQueue, () => toggle.Visibility))
                .Should().Be(Visibility.Visible);

            await OnUiAsync(card.DispatcherQueue, () => Click(toggle));
            (await WaitOnUiAsync(card.DispatcherQueue,
                () => demoText.Visibility == Visibility.Visible, TimeSpan.FromSeconds(10)))
                .Should().BeTrue("the badge must bring the raw text back");
            (await OnUiAsync(card.DispatcherQueue, () => host.Visibility))
                .Should().Be(Visibility.Collapsed);

            // Word refinement belongs to the raw view, so pick a word there.
            await state.PrefetchCandidatesAsync();
            await state.SelectWordAsync("0");
            (await WaitOnUiAsync(card.DispatcherQueue, () => flyout.IsOpen, TimeSpan.FromSeconds(10)))
                .Should().BeTrue("clicking a word in raw text must open its alternatives");
            (await OnUiAsync(card.DispatcherQueue, () => state.SelectedWordId))
                .Should().Be("0");

            // The formatted view may not leave a popup or highlight pointing at text it hides.
            await OnUiAsync(card.DispatcherQueue, () => Click(toggle));
            (await WaitOnUiAsync(card.DispatcherQueue,
                () => demoText.Visibility == Visibility.Collapsed, TimeSpan.FromSeconds(10)))
                .Should().BeTrue("the formatted view must take the card back over");
            (await OnUiAsync(card.DispatcherQueue, () => flyout.IsOpen))
                .Should().BeFalse("the candidate popup must not outlive the text it points at");
            (await OnUiAsync(card.DispatcherQueue, () => state.SelectedWordId))
                .Should().BeNull("the selection must be cleared, not merely hidden");

            // Back to raw: the same word has to be selectable again.
            await OnUiAsync(card.DispatcherQueue, () => Click(toggle));
            (await WaitOnUiAsync(card.DispatcherQueue,
                () => demoText.Visibility == Visibility.Visible, TimeSpan.FromSeconds(10)))
                .Should().BeTrue("raw text must come back");
            await state.SelectWordAsync("0");
            (await WaitOnUiAsync(card.DispatcherQueue, () => flyout.IsOpen, TimeSpan.FromSeconds(10)))
                .Should().BeTrue("the same word must remain clickable after the round trip");

            // Grammar correction replaces the translation view outright.
            await OnUiAsync(card.DispatcherQueue, () => row.CurrentMode = QueryMode.GrammarCorrection);
            (await WaitOnUiAsync(card.DispatcherQueue,
                () => toggle.Visibility == Visibility.Collapsed
                      && host.Visibility == Visibility.Collapsed
                      && demoText.Visibility == Visibility.Collapsed
                      && !flyout.IsOpen,
                TimeSpan.FromSeconds(10)))
                .Should().BeTrue("grammar mode must drop the document, the badge and any popup");
        }
        finally
        {
            card.Cleanup();
            window.Close();
            settings.MarkdownResultRenderingEnabled = previousMarkdown;
            settings.AiContextLabEnabled = previousContext;
            settings.AiWordRefinementLabEnabled = previousWords;
        }
    }

    private static void Click(Button button)
    {
        var peer = FrameworkElementAutomationPeer.CreatePeerForElement(button) ?? new ButtonAutomationPeer(button);
        ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)!).Invoke();
    }

    private static async Task<T> OnUiAsync<T>(DispatcherQueue dispatcher, Func<T> read)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!dispatcher.TryEnqueue(() =>
            {
                try { completion.SetResult(read()); }
                catch (Exception ex) { completion.SetException(ex); }
            }))
        {
            throw new InvalidOperationException("Could not enqueue a WinUI dispatcher call.");
        }

        return await completion.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static Task OnUiAsync(DispatcherQueue dispatcher, Action action) =>
        OnUiAsync(dispatcher, () => { action(); return true; });

    private static async Task<bool> WaitOnUiAsync(DispatcherQueue dispatcher, Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await OnUiAsync(dispatcher, condition)) return true;
            await Task.Delay(100);
        }

        return await OnUiAsync(dispatcher, condition);
    }

    private static T FindByName<T>(DependencyObject root, string name)
        where T : FrameworkElement =>
        FindByNameOrNull<T>(root, name)
        ?? throw new InvalidOperationException($"Could not find WinUI element named '{name}'.");

    private static T? FindByNameOrNull<T>(DependencyObject root, string name)
        where T : FrameworkElement
    {
        if (root is FrameworkElement namedRoot && namedRoot.FindName(name) is T namedElement) return namedElement;
        if (root is T typed && typed.Name == name) return typed;

        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var match = FindByNameOrNull<T>(VisualTreeHelper.GetChild(root, index), name);
            if (match is not null) return match;
        }

        return null;
    }

    private static T FindByAutomationId<T>(DependencyObject root, string automationId)
        where T : FrameworkElement =>
        FindByAutomationIdOrNull<T>(root, automationId)
        ?? throw new InvalidOperationException($"Could not find WinUI element '{automationId}'.");

    private static T? FindByAutomationIdOrNull<T>(DependencyObject root, string automationId)
        where T : FrameworkElement
    {
        if (root is FrameworkElement element
            && element is T typed
            && AutomationProperties.GetAutomationId(element) == automationId)
        {
            return typed;
        }

        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var match = FindByAutomationIdOrNull<T>(VisualTreeHelper.GetChild(root, index), automationId);
            if (match is not null) return match;
        }

        return null;
    }

    /// <summary>
    /// Answers both Magpie calls locally. The word request gets the translation split into a
    /// leading run with alternatives and the closing full stop, which is what the live word layer
    /// expects; nothing leaves the machine.
    /// </summary>
    private sealed class MarkdownWordResponseHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var body = System.Text.Json.JsonDocument.Parse(
                await request.Content!.ReadAsStringAsync(cancellationToken));
            var messages = body.RootElement.GetProperty("messages");
            using var input = System.Text.Json.JsonDocument.Parse(
                messages[1].GetProperty("content").GetString()!);
            var translation = input.RootElement.GetProperty("TranslatedText").GetString()!;
            var closing = translation[^1].ToString();
            var json = System.Text.Json.JsonSerializer.Serialize(new[]
            {
                new { Text = translation[..^1], Alternatives = new[] { translation[..^1] + "（改写）" } },
                new { Text = closing, Alternatives = Array.Empty<string>() }
            });
            var chunk = System.Text.Json.JsonSerializer.Serialize(
                new { choices = new[] { new { delta = new { content = json } } } });
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("data: " + chunk + "\n\ndata: [DONE]\n\n",
                    System.Text.Encoding.UTF8, "text/event-stream")
            };
        }
    }
}
