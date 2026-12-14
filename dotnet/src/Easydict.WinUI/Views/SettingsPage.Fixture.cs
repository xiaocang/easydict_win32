using Easydict.WinUI.Fixtures;
using Microsoft.UI.Xaml;

namespace Easydict.WinUI.Views;

public sealed partial class SettingsPage
{
    internal FrameworkElement MountLegacyProfileEditor(string profileId)
    {
        var draft = _aiProfileDrafts.Single(profile => profile.ProfileId == profileId);
        AiProfileListView.SelectedItem = draft;
        _selectedAiProfileDraft = draft;
        RenderAiProfileEditor(draft);
        AiProfileProviderComboBox.Visibility = Visibility.Collapsed;
        AiProfileDeleteButton.Visibility = Visibility.Collapsed;
        AiProfileEnabledToggle.IsEnabled = false;
        ServiceConfigurationSection.Children.Remove(AiProfilesEditorCard);
        AiProfilesEditorCard.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("ms-appx:///Themes/SettingsPageResources.xaml")
        });
        return AiProfilesEditorCard;
    }

    internal void SaveLegacyProfileFixture(string profileName)
    {
        AiProfileNameBox.Text = profileName;
        var draft = _selectedAiProfileDraft ?? throw new InvalidOperationException("Select a legacy profile first.");
        draft.Name = AiProfileNameBox.Text;
        if (!ValidateAiProfileDrafts(out var error))
            throw new InvalidOperationException(error);

        ApplyAiProfileDrafts();
        _settings.Save();
    }

    internal IReadOnlyDictionary<string, object?> CaptureLegacyProfileEditor()
    {
        var draft = _selectedAiProfileDraft;
        return new Dictionary<string, object?>
        {
            ["profileId"] = draft?.ProfileId,
            ["serviceId"] = draft?.ServiceId,
            ["profileName"] = AiProfileNameBox.Text,
            ["enabled"] = AiProfileEnabledToggle.IsOn,
            ["configurationCount"] = draft?.Configuration.Count,
            ["editorVisible"] = AiProfileEditorPanel is { Visibility: Visibility.Visible, ActualHeight: > 0 },
            ["noticeVisible"] = AiProfileProviderUnavailableText is { Visibility: Visibility.Visible, ActualHeight: > 0 },
            ["noticeText"] = AiProfileProviderUnavailableText.Text,
            ["noticeForeground"] = FixtureRegistry.BrushToHex(AiProfileProviderUnavailableText.Foreground),
            ["editorBackground"] = FixtureRegistry.BrushToHex(AiProfilesEditorCard.Background),
            ["providerFields"] = AiProfileFieldsPanel.Children.Count,
        };
    }
}
