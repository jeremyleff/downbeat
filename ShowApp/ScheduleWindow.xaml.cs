using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using ShowApp.Models;
using ShowApp.Services;

namespace ShowApp;

/// <summary>
/// Edits the reusable countdowns (show.json -> "countdowns"). No band concepts:
/// each row is a name, message, target time, manual duration, on-screen position,
/// and what to do at 0:00 (cue a deck / hold / fade to black).
/// </summary>
public partial class ScheduleWindow : Window
{
    private readonly LoadedLibrary _library;
    private readonly ObservableCollection<Countdown> _rows;

    public ScheduleWindow(LoadedLibrary library)
    {
        InitializeComponent();
        _library = library;

        PositionCol.ItemsSource = new[]
        {
            "top-left", "top-center", "top-right",
            "center-left", "center", "center-right",
            "bottom-left", "bottom-center", "bottom-right"
        };
        EndActionCol.ItemsSource = new[] { "cue", "hold", "black" };
        CueDeckCol.ItemsSource = library.Decks.ToList();

        _rows = new ObservableCollection<Countdown>(
            library.Countdowns.Select(c => new Countdown
            {
                Name = c.Name,
                Message = c.Message,
                TargetTime = c.TargetTime,
                ManualMinutes = c.ManualMinutes,
                EndAction = c.EndAction,
                CueDeckId = c.CueDeckId,
                Position = c.Position
            }));
        Grid.ItemsSource = _rows;
    }

    private void Add_Click(object sender, RoutedEventArgs e) =>
        _rows.Add(new Countdown { Name = "New Countdown", Message = "Starting in", TargetTime = "20:00", ManualMinutes = 10 });

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (Grid.SelectedItem is Countdown c) _rows.Remove(c);
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        Grid.CommitEdit();
        _library.Countdowns.Clear();
        foreach (var c in _rows) _library.Countdowns.Add(c);
        _library.Save();
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
