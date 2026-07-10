using System.Windows;
using System.Windows.Controls;
using ShowApp.Models;

namespace ShowApp;

/// <summary>
/// Edit a slide's settings: label, type, source, video options, auto-loop
/// duration. Applies changes to the passed-in Slide and reports success via
/// DialogResult; the caller persists the deck.
/// </summary>
public partial class SlideSettingsWindow : Window
{
    private readonly Slide _slide;

    public SlideSettingsWindow(Slide slide)
    {
        InitializeComponent();
        _slide = slide;
        Load();
        TypeBox.SelectionChanged += (_, _) => UpdateTypeVisibility();
    }

    private void Load()
    {
        LabelBox.Text = _slide.Label ?? "";
        SelectCombo(TypeBox, _slide.Type);
        SrcBox.Text = _slide.Src ?? "";
        SelectCombo(VideoModeBox, _slide.Video?.Mode ?? "loop");
        VideoAudioCheck.IsChecked = _slide.Video?.Audio ?? false;
        // Stored in ms (deck JSON contract); shown/edited in seconds.
        DurationBox.Text = _slide.DurationMs is int ms ? (ms / 1000.0).ToString("0.###") : "";
        UpdateTypeVisibility();
    }

    private void UpdateTypeVisibility()
    {
        var type = (TypeBox.SelectedItem as ComboBoxItem)?.Content?.ToString();
        VideoPanel.Visibility = type == "video" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        _slide.Label = string.IsNullOrWhiteSpace(LabelBox.Text) ? null : LabelBox.Text.Trim();
        _slide.Type = (TypeBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? _slide.Type;
        _slide.Src = string.IsNullOrWhiteSpace(SrcBox.Text) ? null : SrcBox.Text.Trim();

        if (_slide.Type == "video")
        {
            _slide.Video ??= new VideoOptions();
            _slide.Video.Mode = (VideoModeBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "loop";
            _slide.Video.Audio = VideoAudioCheck.IsChecked == true;
        }

        // Entered in seconds; persisted as ms.
        _slide.DurationMs = double.TryParse(DurationBox.Text.Trim(), out var secs) && secs > 0
            ? (int)System.Math.Round(secs * 1000) : null;

        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private static void SelectCombo(ComboBox box, string? value)
    {
        foreach (ComboBoxItem item in box.Items)
        {
            if (string.Equals(item.Content?.ToString(), value, System.StringComparison.OrdinalIgnoreCase))
            {
                box.SelectedItem = item;
                return;
            }
        }
        if (box.Items.Count > 0) box.SelectedIndex = 0;
    }
}
