using System.Net;
using System.Text;
using System.Text.Json;
using Easydict.UIAutomation.Tests.Infrastructure;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Tools;
using FluentAssertions;
using Xunit;
using static Easydict.UIAutomation.Tests.Tests.SavedItemsVisualTests;

namespace Easydict.UIAutomation.Tests.Tests;

/// <summary>
/// Runtime verification for the OpenAI model catalog (task #38) on the surface a user can actually reach.
///
/// The standalone "OpenAI" block in Service Configuration is permanently Collapsed once the AI-profile
/// editor takes over the same providers (SettingsPage.xaml.cs InitializeAiProfilesEditor), so the reachable
/// model list is the one in the AI profile editor: select an OpenAI profile, press "Refresh models", and the
/// editor's own dropdown is filled in place.
///
/// The endpoint is a loopback stub, so nothing reaches api.openai.com and no API key is needed. The stub
/// records the request paths and the Authorization header, and it serves model ids that exist nowhere in
/// the product's seed list, so "the dropdown now offers ids that only this endpoint returned" is evidence
/// rather than an assumption.
/// </summary>
[Trait("Category", "UIAutomation")]
[Collection("UIAutomation")]
public sealed class OpenAIModelRefreshTests
{
    private const string ProfileName = "OpenAI";
    private const string SeededKey = "sk-demo-loopback-key";
    private const string SeededModel = "gpt-6-luna";
    private const string StubOnlyModel = "stub-only-model-a";
    private const string StubOnlyModel2 = "stub-only-model-b";

    private static readonly string[] StubModels = [SeededModel, "gpt-5.1", StubOnlyModel, StubOnlyModel2];

    [Fact]
    public void OpenAIModelRefresh_FillsProfileEditorFromLiveCatalog()
    {
        using var stub = new OpenAIModelsStub(StubModels);
        var previousSettingsDir = Environment.GetEnvironmentVariable("EASYDICT_SETTINGS_DIR");
        var directory = Path.Combine(Path.GetTempPath(), "Easydict.OpenAIModels.Demo", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "settings.json"), JsonSerializer.Serialize(new
        {
            UILanguage = "zh-CN",
            AppTheme = "Light",
            EnableShowWindowHotkey = false,
            EnableTranslateSelectionHotkey = false,
            EnableShowMiniWindowHotkey = false,
            EnableShowFixedWindowHotkey = false,
            EnableOcrTranslateHotkey = false,
            EnableSilentOcrHotkey = false,
            HoverWordLookupEnabled = false,
            MouseSelectionTranslate = false,
            EnableInternationalServices = true,
            // Seed the legacy OpenAI settings: on first load the app migrates them into an AI profile
            // card ("OpenAI"), which is the same path a user who configured OpenAI before profiles
            // existed takes.
            OpenAIEndpoint = stub.BaseAddress + "/v1/chat/completions",
            OpenAIApiKey = SeededKey,
            OpenAIModel = SeededModel,
        }));
        Environment.SetEnvironmentVariable("EASYDICT_SETTINGS_DIR", directory);

        try
        {
            using var dpi = new PerMonitorDpiScope();
            using var launcher = new AppLauncher();
            launcher.LaunchAuto(TimeSpan.FromSeconds(45));
            var window = launcher.GetMainWindow();

            Invoke(Wait(window, "SettingsButton"));
            Wait(window, "SettingsTab_General");
            // A larger window realises the Services page and its editor (see
            // AiProfileModelRefreshTests.OpenSettingsServicesTab). The client area is forced to even
            // dimensions: the demo recorder encodes with H.264, which refuses odd frame sizes, and
            // gdigrab captures the client area only (a maximised window here is 1920x1009).
            EnsureEvenCaptureSize(window);
            Thread.Sleep(800);
            Invoke(Wait(window, "SettingsTab_Services"));
            Thread.Sleep(600);

            // Keep the app on top for the capture. Other windows on this desktop (a proxy GUI, a browser)
            // would otherwise cover it, and the recorder captures the composed screen. Only during a demo:
            // a topmost window would get in the way of an ordinary test run.
            if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("EASYDICT_DEMO_HANDSHAKE_DIR")))
            {
                KeepWindowOnTop(window);
            }

            var card = Retry.WhileNull(
                () => window.FindFirstDescendant(cf => cf.ByName(ProfileName)),
                TimeSpan.FromSeconds(20),
                TimeSpan.FromMilliseconds(200)).Result;
            if (card is null && Environment.GetEnvironmentVariable("EASYDICT_OAI_DUMP") is { Length: > 0 } dump)
            {
                File.WriteAllLines(dump, window.FindAllDescendants()
                    .Select(e => $"{e.ControlType} | {SafeGet(() => e.AutomationId)} | {SafeGet(() => e.Name)}"));
            }
            card.Should().NotBeNull("the seeded OpenAI profile should appear as a card");
            // Pattern activation, not a physical click: the test host window can hold the foreground, and a
            // mouse click would then land on whatever window is on top.
            Invoke(card!);
            Thread.Sleep(800);

            if (Environment.GetEnvironmentVariable("EASYDICT_OAI_DUMP") is { Length: > 0 } dumpAfter)
            {
                File.WriteAllLines(dumpAfter + ".editor.txt", window.FindAllDescendants()
                    .Select(e => $"{e.ControlType} | {SafeGet(() => e.AutomationId)} | {SafeGet(() => e.Name)} | {SafeGet(() => e.IsOffscreen.ToString())}"));
            }

            var refresh = Wait(window, "RefreshAiProfileModelsButton");

            var model = Retry.WhileNull(
                () => window.FindAllDescendants(cf => cf.ByControlType(ControlType.ComboBox))
                    .Select(element => element.AsComboBox())
                    .FirstOrDefault(candidate => candidate.IsEditable),
                TimeSpan.FromSeconds(15),
                TimeSpan.FromMilliseconds(200)).Result;
            model.Should().NotBeNull("the selected OpenAI profile has an editable model dropdown");

            // Before the refresh the editor knows only the saved model and the seed list: the ids the stub
            // would return are absent, so a list that contains them afterwards can only have come from it.
            ItemIds(model!).Should().NotContain(StubOnlyModel,
                "the stub-only id cannot come from the product's own seed list");
            stub.Requests.Should().BeEmpty("selecting a profile must not fetch a catalog on its own");

            // Recording starts here: the editor is open with the saved model, the list is still the seed one.
            SignalRecordingReadyAndWait(launcher, window);
            PauseForRecording(1500);

            Invoke(refresh);
            Retry.WhileFalse(() => stub.Requests.Contains("/v1/models"),
                TimeSpan.FromSeconds(20), TimeSpan.FromMilliseconds(200), throwOnTimeout: false);

            // The editor may rebuild its field controls while the catalog arrives, so the wrapper captured
            // above can go stale. Re-find the model combo on every attempt and read the popup's list items
            // (FlaUI's Items getter expands the popup, which throws while the control is being replaced).
            IReadOnlyList<string>? liveIds = null;
            Retry.WhileFalse(
                () =>
                {
                    liveIds = TryReadPopupIds(window);
                    return liveIds is not null && liveIds.Contains(StubOnlyModel);
                },
                TimeSpan.FromSeconds(20), TimeSpan.FromMilliseconds(300), throwOnTimeout: false);

            var statusText = ReadStatusText(window);
            if (Environment.GetEnvironmentVariable("EASYDICT_OAI_DUMP") is { Length: > 0 } dumpItems)
            {
                File.WriteAllText(dumpItems + ".status.txt", statusText);
                File.WriteAllLines(dumpItems + ".items-after.txt", liveIds ?? ["<none>"]);
            }

            Thread.Sleep(600);

            stub.Authorizations.Should().OnlyContain(value => value == "Bearer " + SeededKey,
                $"the request must carry the key from the profile, not a built-in one " +
                $"(requests: {string.Join(",", stub.Requests)}; headers: {string.Join(",", stub.Authorizations.Select(a => a ?? "<null>"))}; " +
                $"errors: {string.Join(";", stub.HeaderErrors)})");
            liveIds.Should().NotBeNull(
                $"the model dropdown should open; status was '{statusText}', requests were '{string.Join(",", stub.Requests)}'");
            liveIds!.Should().Contain(StubModels,
                $"the dropdown should offer the live catalog ids instead of the seed list (status: '{statusText}')");

            var refreshedCombo = FindEditableCombo(window);
            refreshedCombo.Should().NotBeNull("the editor still shows its model dropdown after the refresh");
            ComboText(refreshedCombo!).Should().StartWith(SeededModel,
                "the model that was configured before the refresh stays selected");
            PauseForRecording(1800);

            // Show the refreshed list while the status line reads "Loaded N models.".
            ToggleCombo(refreshedCombo!, expand: true);
            PauseForRecording(2000);
            ToggleCombo(refreshedCombo!, expand: false);

            PauseForRecording(600);
            FinishRecordingBeforeClosingApp();
        }
        finally
        {
            Environment.SetEnvironmentVariable("EASYDICT_SETTINGS_DIR", previousSettingsDir);
        }
    }

    /// <summary>
    /// A cancelled model fetch must not leave its catalog behind. The stub answers the first /v1/models slowly
    /// with ids of its own, and the request is abandoned through the Cancel button while that answer is in
    /// flight; the editor may only ever show the catalog of a request still being waited for.
    ///
    /// Scope of this test: it is a regression guard for the user-visible behaviour ("a cancelled refresh never
    /// fills the list"), not proof that the identity check in the success path is what stops it. Cancelling the
    /// token aborts the HTTP call, so the await throws instead of returning models, and the guard was not
    /// reached: with the identity check removed from the success path this test still passed. The check that
    /// an answer belongs to the current request therefore remains an argument by code reading, not by a test
    /// that fails without it.
    /// </summary>
    [Fact]
    public void OpenAIModelRefresh_AnswerForACancelledRequestIsNotApplied()
    {
        string[] firstCatalog = ["abandoned-request-model"];
        string[] secondCatalog = ["current-request-model"];
        using var stub = new OpenAIModelsStub(secondCatalog, TimeSpan.FromSeconds(6), [firstCatalog, secondCatalog]);
        using var settings = SeedLegacyOpenAiSettings(stub);

        using var dpi = new PerMonitorDpiScope();
        using var launcher = new AppLauncher();
        launcher.LaunchAuto(TimeSpan.FromSeconds(45));
        var window = launcher.GetMainWindow();

        var (refresh, model) = OpenProfileEditor(window);

        Invoke(refresh);
        Eventually(() => stub.Requests.Contains("/v1/models"), "the first refresh should reach the stub", 20);

        // Abandon the request the way a user does: next to the running action there is a Cancel button.
        var cancel = window.FindFirstDescendant(cf => cf.ByAutomationId("CancelAiProfileActionButton"));
        cancel.Should().NotBeNull("a running model fetch offers a way to abandon it");
        Invoke(cancel!);
        Thread.Sleep(800);

        // Its answer arrives afterwards. It belongs to a request nobody is waiting for any more, so the list
        // must not be filled from it — even though the profile, endpoint and key are unchanged.
        var sawAbandonedAnswer = Retry.WhileFalse(
            () => TryReadPopupIds(window)?.Contains("abandoned-request-model") == true,
            TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(300), throwOnTimeout: false).Success;
        sawAbandonedAnswer.Should().BeFalse(
            "the answer to a cancelled request must not be applied: it would present a list the user already " +
            "walked away from (ids read back: " + string.Join(",", TryReadPopupIds(window) ?? ["<none>"]) + ")");

        // The editor still works: a new refresh fills the list from the catalog that answers now.
        Invoke(Wait(window, "RefreshAiProfileModelsButton"));
        Eventually(() => TryReadPopupIds(window)?.Contains("current-request-model") == true,
            $"the refresh issued after the cancel should fill the list (requests: {string.Join(",", stub.Requests)})");
        TryReadPopupIds(window).Should()
            .NotContain("abandoned-request-model",
                "the cancelled request's catalog must not survive next to the current one");
    }

    /// <summary>
    /// A model typed while the catalog is loading has to survive the list being replaced: the value to keep
    /// is read from the control when the answer is applied, not captured before the request.
    ///
    /// Scope of this test: it passes with the read moved back to before the request as well, because the
    /// editor's model combo also reports its text through the change handler, which keeps the draft in step.
    /// It is a regression guard for the visible behaviour, not a proof of where the value is read.
    /// </summary>
    [Fact]
    public void OpenAIModelRefresh_KeepsAModelTypedWhileLoading()
    {
        using var stub = new OpenAIModelsStub(StubModels, TimeSpan.FromSeconds(5));
        using var settings = SeedLegacyOpenAiSettings(stub);

        using var dpi = new PerMonitorDpiScope();
        using var launcher = new AppLauncher();
        launcher.LaunchAuto(TimeSpan.FromSeconds(45));
        var window = launcher.GetMainWindow();

        var (refresh, model) = OpenProfileEditor(window);

        Invoke(refresh);
        Eventually(() => stub.Requests.Contains("/v1/models"), "the refresh should reach the stub", 20);

        const string typedModel = "typed-while-loading";
        TrySetComboText(window, typedModel).Should().BeTrue("the model dropdown accepts typing");

        Eventually(() => TryReadPopupIds(window)?.Contains(StubOnlyModel) == true,
            "the catalog still has to arrive and fill the list");

        var afterLoad = FindEditableCombo(window);
        afterLoad.Should().NotBeNull("the editor still shows its model dropdown");
        ComboText(afterLoad!).Should().Be(typedModel,
            "a model typed while the catalog was loading must not be replaced by the list");
    }

    /// <summary>Waits for a condition, failing the test with <paramref name="because"/> if it never holds.</summary>
    private static void Eventually(Func<bool> condition, string because, int seconds = 25)
    {
        Retry.WhileFalse(condition, TimeSpan.FromSeconds(seconds), TimeSpan.FromMilliseconds(250), throwOnTimeout: false)
            .Success.Should().BeTrue(because);
    }

    /// <summary>Settings directory seeded through the legacy OpenAI keys, which the app migrates into a profile.</summary>
    private sealed class SeededSettings : IDisposable
    {
        private readonly string? _previous;

        public SeededSettings(string directory)
        {
            Directory = directory;
            _previous = Environment.GetEnvironmentVariable("EASYDICT_SETTINGS_DIR");
            Environment.SetEnvironmentVariable("EASYDICT_SETTINGS_DIR", directory);
        }

        public string Directory { get; }

        public void Dispose() => Environment.SetEnvironmentVariable("EASYDICT_SETTINGS_DIR", _previous);
    }

    private static SeededSettings SeedLegacyOpenAiSettings(OpenAIModelsStub stub)
    {
        var directory = Path.Combine(Path.GetTempPath(), "Easydict.OpenAIModels", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "settings.json"), JsonSerializer.Serialize(new
        {
            UILanguage = "zh-CN",
            AppTheme = "Light",
            EnableShowWindowHotkey = false,
            EnableTranslateSelectionHotkey = false,
            EnableShowMiniWindowHotkey = false,
            EnableShowFixedWindowHotkey = false,
            EnableOcrTranslateHotkey = false,
            EnableSilentOcrHotkey = false,
            HoverWordLookupEnabled = false,
            MouseSelectionTranslate = false,
            EnableInternationalServices = true,
            OpenAIEndpoint = stub.BaseAddress + "/v1/chat/completions",
            OpenAIApiKey = SeededKey,
            OpenAIModel = SeededModel,
        }));
        return new SeededSettings(directory);
    }

    /// <summary>Opens Settings -> Services once and selects the OpenAI profile card.</summary>
    private static (AutomationElement Refresh, ComboBox Model) OpenProfileEditor(Window window)
    {
        Invoke(Wait(window, "SettingsButton"));
        Wait(window, "SettingsTab_General");
        Invoke(Wait(window, "SettingsTab_Services"));
        Thread.Sleep(700);
        return SelectOpenAiProfile(window);
    }

    /// <summary>Selects the OpenAI profile card in the already-open Services page and returns its actions.</summary>
    private static (AutomationElement Refresh, ComboBox Model) SelectOpenAiProfile(Window window)
    {
        // Clicking the card toggles the editor, so only click while the editor is not already showing.
        if (window.FindFirstDescendant(cf => cf.ByAutomationId("RefreshAiProfileModelsButton")) is null)
        {
            var card = Retry.WhileNull(
                () => window.FindFirstDescendant(cf => cf.ByName(ProfileName)),
                TimeSpan.FromSeconds(20),
                TimeSpan.FromMilliseconds(200)).Result;
            card.Should().NotBeNull("the seeded OpenAI profile should appear as a card");
            Invoke(card!);
            Thread.Sleep(800);
        }

        var refresh = Wait(window, "RefreshAiProfileModelsButton");
        var model = Retry.WhileNull(
            () => FindEditableCombo(window),
            TimeSpan.FromSeconds(15),
            TimeSpan.FromMilliseconds(200)).Result;
        model.Should().NotBeNull("the selected OpenAI profile has an editable model dropdown");
        return (refresh, model!);
    }

    private static string SafeGet(Func<string> read)
    {
        try { return read() ?? string.Empty; } catch { return "<unsupported>"; }
    }

    /// <summary>
    /// Types a value into the editor's editable model combo the way a person would while a catalog request is
    /// running: through the edit control's Value pattern, which is what WinUI exposes for ComboBox.Text.
    /// </summary>
    private static bool TrySetComboText(Window window, string value)
    {
        try
        {
            var combo = FindEditableCombo(window);
            var edit = combo?.FindFirstDescendant(cf => cf.ByControlType(ControlType.Edit));
            if (edit is null || !edit.Patterns.Value.IsSupported)
            {
                return false;
            }

            edit.Patterns.Value.Pattern.SetValue(value);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string ComboText(ComboBox combo)
    {
        var edit = combo.FindFirstDescendant(cf => cf.ByControlType(ControlType.Edit));
        if (edit is not null && edit.Patterns.Value.IsSupported)
        {
            return edit.Patterns.Value.Pattern.Value.Value ?? string.Empty;
        }

        return combo.SelectedItem?.Name ?? string.Empty;
    }

    /// <summary>
    /// The persisted value is the item Tag; the visible label is "id — name". Both are checked so a label
    /// change cannot hide a wrong id.
    /// </summary>
    private static IReadOnlyList<string> ItemIds(ComboBox combo)
    {
        return combo.Items
            .Select(item => item.Name ?? string.Empty)
            .Select(label => label.Split('—')[0].Trim())
            .ToArray();
    }

    /// <summary>
    /// Resizes the main window until its client area has even width and height. The demo recorder feeds
    /// gdigrab's client-area capture straight into H.264, which aborts on odd dimensions.
    /// </summary>
    private static void KeepWindowOnTop(Window window)
    {
        try
        {
            var handle = new IntPtr(window.Properties.NativeWindowHandle.ValueOrDefault.ToInt64());
            if (handle == IntPtr.Zero)
            {
                return;
            }

            // HWND_TOPMOST, then raise it: a topmost window is drawn over the rest of the desktop, which is
            // what keeps the recorded frames showing this app and nothing on top of it.
            SetWindowPos(handle, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0040);
            SetForegroundWindow(handle);
        }
        catch (Exception)
        {
            // Cosmetic only: the scenario still runs, the frames just may have other windows in front.
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private static void EnsureEvenCaptureSize(Window window)
    {
        var handle = IntPtr.Zero;
        try
        {
            handle = new IntPtr(window.Properties.NativeWindowHandle.ValueOrDefault.ToInt64());
        }
        catch (Exception)
        {
            return;
        }

        if (handle == IntPtr.Zero || !GetWindowRect(handle, out var outer) || !GetClientRect(handle, out var client))
        {
            return;
        }

        var borderWidth = (outer.Right - outer.Left) - (client.Right - client.Left);
        var borderHeight = (outer.Bottom - outer.Top) - (client.Bottom - client.Top);

        // MoveWindow takes the outer size, so grow it by the border while the client area stays even.
        // Anchored at the top-left corner: the capture is the screen, so a window placed in the middle
        // would leave half the frames showing the wallpaper.
        for (var clientHeight = 900; clientHeight <= 904; clientHeight += 2)
        {
            MoveWindow(handle, 0, 0, 1400 + borderWidth, clientHeight + borderHeight, true);
            Thread.Sleep(400);
            if (TryGetClientSize(handle, out var width, out var height) && width % 2 == 0 && height % 2 == 0)
            {
                return;
            }
        }
    }

    private static bool TryGetClientSize(IntPtr handle, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (!GetClientRect(handle, out var rect))
        {
            return false;
        }

        width = rect.Right - rect.Left;
        height = rect.Bottom - rect.Top;
        return width > 0 && height > 0;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr hWnd, out NativeRect rect);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect rect);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool MoveWindow(IntPtr hWnd, int x, int y, int width, int height, bool repaint);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    private static ComboBox? FindEditableCombo(Window window)
        => window.FindAllDescendants(cf => cf.ByControlType(ControlType.ComboBox))
            .Select(element => element.AsComboBox())
            .FirstOrDefault(candidate => candidate.IsEditable);

    private static IReadOnlyList<string>? TryReadPopupIds(Window window)
    {
        try
        {
            var combo = FindEditableCombo(window);
            if (combo is null)
            {
                return null;
            }

            try
            {
                var fromCombo = combo.Items
                    .Select(item => SafeGet(() => item.Name))
                    .Where(name => name.Length > 0)
                    .ToArray();
                if (fromCombo.Length > 0)
                {
                    return Normalize(fromCombo);
                }
            }
            catch (Exception)
            {
                // FlaUI's Items getter expands the popup; that throws while the control is being rebuilt.
            }

            combo.Expand();
            Thread.Sleep(400);

            // A WinUI ComboBox popup is its own top-level window, so the items are not always inside the
            // app window's subtree; fall back to the whole desktop before giving up.
            var roots = new List<AutomationElement> { window };
            try
            {
                roots.Add(window.Automation.GetDesktop());
            }
            catch (Exception)
            {
                // Desktop enumeration is best-effort.
            }

            var ids = roots
                .SelectMany(root => root.FindAllDescendants(cf => cf.ByControlType(ControlType.ListItem)))
                .Select(item => SafeGet(() => item.Name))
                .Where(name => name.Length > 0)
                .ToArray();

            combo.Collapse();
            return Normalize(ids);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static IReadOnlyList<string>? Normalize(IEnumerable<string> labels)
    {
        var ids = labels
            .Select(label => label.Split('—')[0].Trim())
            .Where(label => label.Length > 0)
            .ToArray();
        return ids.Length > 0 ? ids : null;
    }

    private static string ReadStatusText(Window window)
    {
        try
        {
            return string.Join(" | ", window.FindAllDescendants(cf => cf.ByControlType(ControlType.Text))
                .Select(element => SafeGet(() => element.Name))
                .Where(name => name.Contains("模型") || name.Contains("model", StringComparison.OrdinalIgnoreCase))
                .Take(6));
        }
        catch (Exception)
        {
            return "<unreadable>";
        }
    }

    private static void WaitForItem(ComboBox combo, string id)
    {
        Retry.WhileFalse(() => ItemIds(combo).Contains(id),
            TimeSpan.FromSeconds(15), TimeSpan.FromMilliseconds(200));
    }

    private static void ToggleCombo(ComboBox combo, bool expand)
    {
        if (!combo.Patterns.ExpandCollapse.IsSupported)
        {
            return;
        }

        if (expand)
        {
            combo.Patterns.ExpandCollapse.Pattern.Expand();
        }
        else
        {
            combo.Patterns.ExpandCollapse.Pattern.Collapse();
        }

        Thread.Sleep(400);
    }

    private static void PauseForRecording(int milliseconds)
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("EASYDICT_DEMO_HANDSHAKE_DIR")))
        {
            Thread.Sleep(milliseconds);
        }
    }

    private static void SignalRecordingReadyAndWait(AppLauncher app, Window window)
    {
        window.SetForeground();
        var handshakeDirectory = Environment.GetEnvironmentVariable("EASYDICT_DEMO_HANDSHAKE_DIR");
        if (string.IsNullOrWhiteSpace(handshakeDirectory))
        {
            return;
        }

        using var process = System.Diagnostics.Process.GetProcessById(app.Application.ProcessId);
        // The window rectangle travels with the handshake: the recorder captures exactly this region of
        // the screen, which is how the recording shows only the app (See -CaptureTarget handshake-window).
        var bounds = window.BoundingRectangle;
        Directory.CreateDirectory(handshakeDirectory);
        File.WriteAllText(Path.Combine(handshakeDirectory, "ready.json"), JsonSerializer.Serialize(new
        {
            pid = app.Application.ProcessId,
            hwnd = window.Properties.NativeWindowHandle.Value.ToInt64(),
            x = bounds.X,
            y = bounds.Y,
            width = bounds.Width,
            height = bounds.Height,
            exePath = process.MainModule!.FileName,
            windowTitle = window.Title
        }));
        Retry.WhileFalse(() => File.Exists(Path.Combine(handshakeDirectory, "continue")),
            TimeSpan.FromSeconds(90), TimeSpan.FromMilliseconds(100), throwOnTimeout: true)
            .Success.Should().BeTrue();
    }

    private static void FinishRecordingBeforeClosingApp()
    {
        var handshakeDirectory = Environment.GetEnvironmentVariable("EASYDICT_DEMO_HANDSHAKE_DIR");
        if (string.IsNullOrWhiteSpace(handshakeDirectory))
        {
            return;
        }

        File.WriteAllText(Path.Combine(handshakeDirectory, "finished"), DateTime.UtcNow.ToString("O"));
        Retry.WhileFalse(() => File.Exists(Path.Combine(handshakeDirectory, "capture-stopped")),
            TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(100), throwOnTimeout: true)
            .Success.Should().BeTrue();
    }

    /// <summary>Loopback <c>/v1/models</c> endpoint standing in for a user-configured gateway.</summary>
    private sealed class OpenAIModelsStub : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly List<string> _requests = [];
        private readonly List<string?> _authorizations = [];
        private readonly string[] _models;
        private readonly Task _loop;

        public OpenAIModelsStub(string[] models, TimeSpan? responseDelay = null, IReadOnlyList<string[]>? responseSequence = null)
        {
            _models = models;
            _responseSequence = responseSequence;
            ResponseDelay = responseDelay ?? TimeSpan.Zero;
            var port = GetFreePort();
            BaseAddress = $"http://127.0.0.1:{port}";
            _listener.Prefixes.Add(BaseAddress + "/");
            _listener.Start();
            _loop = Task.Run(ServeAsync);
        }

        /// <summary>
        /// What successive <c>/v1/models</c> calls answer, when a test needs two different catalogs (for
        /// example to tell which request's answer the editor ended up showing). The last entry repeats.
        /// </summary>
        private readonly IReadOnlyList<string[]>? _responseSequence;

        private int _modelRequestCount;

        public string BaseAddress { get; }

        /// <summary>How long to hold a <c>/v1/models</c> answer back, so a test can act while it is in flight.</summary>
        public TimeSpan ResponseDelay { get; }

        private readonly List<string> _headerErrors = [];

        public IReadOnlyList<string> Requests
        {
            get { lock (_requests) { return _requests.ToArray(); } }
        }

        public IReadOnlyList<string> HeaderErrors
        {
            get { lock (_requests) { return _headerErrors.ToArray(); } }
        }

        public IReadOnlyList<string?> Authorizations
        {
            get { lock (_authorizations) { return _authorizations.ToArray(); } }
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { /* already stopped */ }
            _listener.Close();
            try { _loop.Wait(TimeSpan.FromSeconds(5)); } catch { /* shutting down */ }
            _cts.Dispose();
        }

        private static int GetFreePort()
        {
            var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            return port;
        }

        private async Task ServeAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync();
                }
                catch (Exception) when (_cts.IsCancellationRequested)
                {
                    return;
                }

                var path = context.Request.Url?.AbsolutePath ?? string.Empty;
                string? authorization = null;
                try { authorization = context.Request.Headers["Authorization"]; }
                catch (Exception ex) { lock (_requests) { _headerErrors.Add(ex.GetType().Name + ": " + ex.Message); } }
                lock (_requests)
                {
                    _requests.Add(path);
                    _authorizations.Add(authorization);
                }

                if (path == "/v1/models" && ResponseDelay > TimeSpan.Zero)
                {
                    try { await Task.Delay(ResponseDelay, _cts.Token); }
                    catch (OperationCanceledException) { return; }
                }

                var answeredModels = _models;
                if (path == "/v1/models")
                {
                    int index;
                    lock (_requests) { index = _modelRequestCount++; }
                    if (_responseSequence is { Count: > 0 })
                    {
                        answeredModels = _responseSequence[Math.Min(index, _responseSequence.Count - 1)];
                    }
                }

                var (status, body) = path switch
                {
                    "/v1/models" => (200, JsonSerializer.Serialize(new
                    {
                        @object = "list",
                        data = answeredModels.Select(id => new { id, @object = "model" }).ToArray(),
                    })),
                    _ => (404, """{"error":{"message":"not found"}}"""),
                };

                var bytes = Encoding.UTF8.GetBytes(body);
                context.Response.StatusCode = status;
                context.Response.ContentType = "application/json";
                context.Response.ContentLength64 = bytes.Length;
                try
                {
                    await context.Response.OutputStream.WriteAsync(bytes);
                }
                catch (Exception) when (_cts.IsCancellationRequested)
                {
                    return;
                }
                context.Response.Close();
            }
        }
    }
}
