using System.Windows;
using ShowApp.Models;

namespace ShowApp;

/// <summary>
/// Edit deck-level settings: auto-advance on/off, default per-slide hold time,
/// and loop-vs-stop at the end. Applies to the passed-in Deck; caller persists.
/// </summary>
public partial class DeckSettingsWindow : Window
{
    private readonly Deck _deck;

    public DeckSettingsWindow(Deck deck)
    {
        InitializeComponent();
        _deck = deck;
        DeckNameText.Text = deck.Name;
        AutoAdvanceCheck.IsChecked = deck.AutoAdvance;
        DefaultDurationBox.Text = (deck.DefaultDurationMs / 1000.0).ToString("0.##");
        LoopCheck.IsChecked = deck.Loop;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        _deck.AutoAdvance = AutoAdvanceCheck.IsChecked == true;
        _deck.Loop = LoopCheck.IsChecked == true;
        if (double.TryParse(DefaultDurationBox.Text.Trim(), out var secs) && secs > 0)
            _deck.DefaultDurationMs = (int)(secs * 1000);
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
