using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ShowApp.Models;
using ShowApp.Services;
using TextBox = System.Windows.Controls.TextBox;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Image = System.Windows.Controls.Image;

namespace ShowApp;

/// <summary>
/// Operator window. Owns the PREVIEW cursor (which deck is being browsed) and
/// drives LIVE state through the shared ShowController. Browsing a deck never
/// changes the audience output; only cueing a slide does.
/// </summary>
public partial class OperatorWindow : Window
{
    private readonly ShowController _controller;
    private LoadedLibrary _library;   // swapped on Reload (see ReloadLibrary)

    private string? _previewDeckId;   // operator-local browsing cursor
    private OutputWindow? _output;
    private ThumbnailService? _thumbs;
    private ThumbCaptureWindow? _thumbCaptureWindow;

    // Internal slide clipboard for cut/copy/paste. Holds one or more slides.
    // _clipboardCut means the sources should be removed when pasted (move vs copy).
    private readonly List<Slide> _clipboard = new();
    private bool _clipboardCut;

    // Deck-reorder drag state: the press point + the deck being dragged.
    private System.Windows.Point _deckPressPoint;
    private Deck? _deckDragCandidate;

    // Edit mode: click selects (no cueing); supports multi-select + bulk ops.
    private bool _editMode;
    private readonly HashSet<int> _selection = new(); // selected slide indices in the previewed deck
    private int _selectionAnchor = -1;                 // for Shift+click range

    // Operator thumbnail width (px), controlled by the footer size slider.
    private double _thumbWidth = 200;

    // Persisted UI preferences (window geometry, pane + thumb sizes).
    private readonly UiSettings _ui = UiSettings.Load();

    // True once the app is exiting, so tearing down the output window on shutdown
    // doesn't record it as "closed" (we want it to reopen next launch).
    private bool _shuttingDown;
    // Coalesces rapid window move/resize events into a single settings write.
    private readonly System.Windows.Threading.DispatcherTimer _uiSaveTimer =
        new() { Interval = TimeSpan.FromMilliseconds(400) };

    public OperatorWindow(ShowController controller)
    {
        InitializeComponent();
        _controller = controller;
        _library = controller.Library;

        _controller.LiveChanged += RefreshLiveMarkers;
        _controller.LiveChanged += UpdatePreview;
        _controller.BlackoutChanged += _ =>
        {
            RefreshBlackoutButton();
            RefreshLiveMarkers(); // blackout deselects the active slide highlight
            UpdatePreviewBlackout();
        };
        _controller.CountdownChanged += RefreshCountdownStrip;
        _controller.VideoPositionChanged += OnVideoPosition;

        // Apply persisted window geometry + sizes before the window shows.
        ApplyUiSettings();

        Loaded += OnLoaded;
        KeyDown += OnKeyDown;

        // Persist window geometry/maximized WHENEVER it changes (not just on
        // exit), so state survives a crash or force-close. Coalesced to one
        // write shortly after the last change.
        _uiSaveTimer.Tick += (_, _) => { _uiSaveTimer.Stop(); SaveUiSettings(); };
        SizeChanged += (_, _) => ScheduleUiSave();
        LocationChanged += (_, _) => ScheduleUiSave();
        StateChanged += (_, _) => ScheduleUiSave();

        Closed += (_, _) =>
        {
            _shuttingDown = true;    // keep OutputOpen as-is through teardown
            _uiSaveTimer.Stop();
            SaveUiSettings();
            _output?.Close();
            _thumbCaptureWindow?.Close();
        };
    }

    private void ScheduleUiSave()
    {
        _uiSaveTimer.Stop();
        _uiSaveTimer.Start();
    }

    // Minimum sane window size; anything smaller is treated as garbage so a
    // corrupted saved size can never strand the window as a tiny sliver.
    private const double MinWinW = 700, MinWinH = 500;

    private void ApplyUiSettings()
    {
        // Clamp restored size to something usable (guards against a corrupted
        // near-zero saved size that would open the window as an invisible sliver).
        Width = _ui.WindowWidth >= MinWinW ? _ui.WindowWidth : 1200;
        Height = _ui.WindowHeight >= MinWinH ? _ui.WindowHeight : 780;
        if (_ui.WindowLeft is double l && _ui.WindowTop is double t)
        {
            // Only restore position if it lands on a visible screen.
            var area = System.Windows.Forms.Screen.AllScreens;
            bool onScreen = Array.Exists(area, s =>
                s.WorkingArea.IntersectsWith(new System.Drawing.Rectangle(
                    (int)l, (int)t, (int)Width, (int)Height)));
            if (onScreen)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = l;
                Top = t;
            }
        }
        _thumbWidth = _ui.ThumbWidth is >= 120 and <= 360 ? _ui.ThumbWidth : 200;
        // LeftPaneColumn / SizeSlider are applied in OnLoaded (named elements exist after InitializeComponent).
        double pane = _ui.LeftPaneWidth is >= 160 and <= 480 ? _ui.LeftPaneWidth : 220;
        if (LeftPaneColumn is not null) LeftPaneColumn.Width = new GridLength(pane);
        if (SizeSlider is not null) SizeSlider.Value = _thumbWidth;
        if (_ui.Maximized) WindowState = WindowState.Maximized;
    }

    private void SaveUiSettings()
    {
        // Use RestoreBounds when maximized so we persist the normal size/pos too.
        var b = WindowState == WindowState.Maximized ? RestoreBounds
                : new Rect(Left, Top, Width, Height);
        // Never persist a garbage-small size (e.g. mid-transition/minimized on
        // close) — keep the last good size instead.
        if (b.Width >= MinWinW && b.Height >= MinWinH)
        {
            _ui.WindowWidth = b.Width;
            _ui.WindowHeight = b.Height;
            _ui.WindowLeft = b.Left;
            _ui.WindowTop = b.Top;
            _ui.Maximized = WindowState == WindowState.Maximized;
        }
        if (LeftPaneColumn is not null && LeftPaneColumn.Width.Value >= 160)
            _ui.LeftPaneWidth = LeftPaneColumn.Width.Value;
        _ui.ThumbWidth = _thumbWidth;
        _ui.Save();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ShowTitle.Text = _library.Title;

        // Thumbnail service uses a WebView in a hidden, off-screen window.
        _thumbCaptureWindow = new ThumbCaptureWindow { Owner = this };
        _thumbCaptureWindow.Show();   // must be shown (off-screen) so it renders
        _thumbs = new ThumbnailService(_library, _thumbCaptureWindow.WebView);

        // Populate deck list.
        DeckList.ItemsSource = _library.Decks;

        // Default preview to the live deck (recovered) or the first deck.
        _previewDeckId = _controller.LiveDeckId ?? (_library.Decks.Count > 0 ? _library.Decks[0].Id : null);
        SelectPreviewDeck(_previewDeckId);

        BuildRecentShowsMenu();
        RefreshFileMenu();
        RefreshBlackoutButton();

        // Reopen the audience output if it was open last session (on its saved
        // display). Deferred so the operator finishes loading first, avoiding a
        // startup race between the two composition WebViews.
        if (_ui.OutputOpen)
            Dispatcher.BeginInvoke(new Action(OpenOutputWindow),
                                   System.Windows.Threading.DispatcherPriority.Background);
    }

    // --- reload library from disk (after the slide generator rewrote content) ---

    /// <summary>
    /// Re-read show.json + every deck from disk and swap it in, picking up new /
    /// removed / renamed decks, reordered slides, and regenerated slide HTML.
    /// The audience output is preserved: ShowController.ReplaceLibrary keeps the
    /// live slide showing (by id+index) without re-navigating. Thumbnails are
    /// invalidated so regenerated slides show their new art.
    /// </summary>
    private async void ReloadLibrary_Click(object sender, RoutedEventArgs e)
    {
        if (!HasShow) return;   // nothing loaded (e.g. after Close Show)
        try
        {
            // Reload the CURRENT show from its own folder. The library filename may
            // not be "show.json" (Open Show can load any *.json), so derive it from
            // the remembered path when available.
            var libraryFile = !string.IsNullOrEmpty(_ui.LastShowPath)
                ? Path.GetFileName(_ui.LastShowPath!) : "show.json";
            var loader = new LibraryLoader(_library.ContentRoot);
            var fresh = await loader.LoadAsync(libraryFile);
            SwapLibrary(fresh);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Reload failed:\n" + ex.Message,
                "Reload", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>
    /// File → Open Show…: pick a show.json anywhere (e.g. on the Drive), load it
    /// and everything it references, and remember it so the next launch reloads
    /// the same show. The audience output is preserved across the swap.
    /// </summary>
    private async void OpenShow_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Open Show — pick a show.json",
            Filter = "Show library (show.json)|show.json|JSON files (*.json)|*.json|All files (*.*)|*.*",
            CheckFileExists = true
        };
        // Start the dialog in the current show's folder for convenience.
        if (Directory.Exists(_library.ContentRoot)) dlg.InitialDirectory = _library.ContentRoot;
        if (dlg.ShowDialog(this) != true) return;

        await OpenShowPath(dlg.FileName);
    }

    /// <summary>
    /// Load a show from an explicit show.json path, swap it in live, and record it
    /// as most-recently-used (so it auto-reloads next launch and appears in Open
    /// Recent). Shared by the Open Show… dialog and the Open Recent menu.
    /// </summary>
    private async System.Threading.Tasks.Task OpenShowPath(string showPath)
    {
        var newRoot = Path.GetDirectoryName(showPath);
        if (newRoot is null) return;

        if (!File.Exists(showPath))
        {
            MessageBox.Show(this, "That show file no longer exists:\n" + showPath,
                "Open Show", MessageBoxButton.OK, MessageBoxImage.Warning);
            // Drop a dead entry from recents so the menu stays clean.
            _ui.RecentShows.RemoveAll(p => string.Equals(p, showPath, StringComparison.OrdinalIgnoreCase));
            _ui.Save();
            BuildRecentShowsMenu();
            return;
        }

        try
        {
            var loader = new LibraryLoader(newRoot);
            var fresh = await loader.LoadAsync(Path.GetFileName(showPath));
            SwapLibrary(fresh);

            // Remember the show so App.ResolveContentRoot auto-reloads it next launch.
            _ui.PushRecentShow(showPath);
            _ui.Save();
            BuildRecentShowsMenu();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Couldn't open that show:\n" + ex.Message,
                "Open Show", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>Rebuild the File → Open Recent submenu from UiSettings.RecentShows.</summary>
    private void BuildRecentShowsMenu()
    {
        var darkItem = (Style)FindResource("DarkMenuItem");
        RecentShowsMenu.Items.Clear();
        if (_ui.RecentShows.Count == 0)
        {
            RecentShowsMenu.Items.Add(new MenuItem { Header = "(none yet)", IsEnabled = false, Style = darkItem });
            RecentShowsMenu.IsEnabled = false;
            return;
        }
        RecentShowsMenu.IsEnabled = true;
        foreach (var path in _ui.RecentShows)
        {
            // Show the parent folder name (more meaningful than "show.json"), with
            // the full path as a tooltip.
            var folder = Path.GetFileName(Path.GetDirectoryName(path) ?? "") ;
            var header = string.IsNullOrEmpty(folder) ? path : $"{folder}  ({Path.GetFileName(path)})";
            var item = new MenuItem { Header = header, ToolTip = path, Tag = path, Style = darkItem };
            item.Click += async (_, _) => await OpenShowPath((string)item.Tag);
            RecentShowsMenu.Items.Add(item);
        }
    }

    /// <summary>File → Reveal Show Folder: open the current show's folder in Explorer.</summary>
    private void RevealShow_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var root = _library.ContentRoot;
            if (Directory.Exists(root))
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = root,
                    UseShellExecute = true
                });
        }
        catch { /* best-effort */ }
    }

    /// <summary>
    /// File → Close Show: unload the current show. Blacks out the audience output,
    /// swaps in an empty library (clears the deck list + preview), and forgets the
    /// remembered show so the next launch starts with no show (rather than
    /// auto-reloading the one just closed). Recents are kept so it's one click back.
    /// </summary>
    private void CloseShow_Click(object sender, RoutedEventArgs e)
    {
        if (!HasShow) return;

        var confirm = MessageBox.Show(this,
            "Close the current show? The output will black out.",
            "Close Show", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.OK) return;

        _controller.Blackout_On();

        var empty = new LoadedLibrary("No show loaded",
            System.Array.Empty<Deck>(), _library.ContentRoot)
        { LibraryPath = null };
        SwapLibrary(empty);

        // Don't auto-reload the closed show next launch (but keep it in recents).
        _ui.LastShowPath = null;
        _ui.Save();
    }

    // Preload-cost diagnostic: measure whether N stacked composition WebViews is
    // affordable before committing to the instant-deck-switch design. Runs on the
    // open output window; results go to downbeat-perf.log.
    private void PreloadDiag_Click(object sender, RoutedEventArgs e)
    {
        if (_output is { IsLoaded: true })
        {
            _output.RunPreloadDiagnostic();
            LiveStatus.Text = "Running preload diagnostic — see downbeat-perf.log";
        }
        else
        {
            MessageBox.Show(this, "Open the audience output first, then run this diagnostic.",
                "Preload Diagnostic", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    /// <summary>True when a real show is loaded (as opposed to the empty "No show" state).</summary>
    private bool HasShow => _library.LibraryPath is not null;

    /// <summary>Enable/disable the File-menu items that only make sense with a show loaded.</summary>
    private void RefreshFileMenu()
    {
        var has = HasShow;
        ReloadShowMenu.IsEnabled = has;
        RevealShowMenu.IsEnabled = has;
        CloseShowMenu.IsEnabled = has;
    }

    /// <summary>
    /// Swap a freshly-loaded library into the live app: the audience output keeps
    /// showing its current slide (ShowController.ReplaceLibrary preserves it by
    /// id+index), thumbnails are re-pointed and invalidated, the combined-doc cache
    /// is dropped, and the operator's preview is restored to the same (or first)
    /// deck. Shared by Reload and Open Show.
    /// </summary>
    private void SwapLibrary(LoadedLibrary fresh)
    {
        var keepPreviewId = _previewDeckId;

        _controller.ReplaceLibrary(fresh);   // output stays put
        _library = fresh;

        _thumbs?.SetLibrary(_library);
        _thumbs?.InvalidateAll();
        _output?.InvalidateCombinedDoc();

        ShowTitle.Text = _library.Title;
        DeckList.ItemsSource = _library.Decks;

        var restore = _library.FindDeck(keepPreviewId)?.Id
                      ?? (_library.Decks.Count > 0 ? _library.Decks[0].Id : null);
        _previewDeckId = restore;
        if (restore is not null) SelectPreviewDeck(restore);
        else { ThumbGrid.Items.Clear(); }

        RefreshLiveMarkers();
        RefreshFileMenu();
    }

    // --- preview browsing ------------------------------------------------

    private void DeckList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DeckList.SelectedItem is Deck deck)
        {
            _previewDeckId = deck.Id;
            RenderThumbs(deck);
        }
    }

    private void SelectPreviewDeck(string? deckId)
    {
        var deck = _library.FindDeck(deckId);
        if (deck is null) return;
        DeckList.SelectedItem = deck;
        RenderThumbs(deck);
    }

    // --- output preview mirror ------------------------------------------

    private bool _previewWebReady;

    private async void UpdatePreview()
    {
        var slide = _controller.LiveSlide;

        // If the SAME video slide is already playing in the preview, leave it
        // alone — a redundant re-render (e.g. from opening the output window)
        // must not stop/restart it. Only reset when the slide actually changed.
        bool isVideo = slide?.TypeEnum == SlideType.Video;
        if (isVideo && slide!.Src is not null)
        {
            var vp = _library.ResolvePath(slide.Src);
            if (PreviewVideo.Source == new Uri(vp) && PreviewVideo.Visibility == Visibility.Visible)
            {
                // Same video already showing — just refresh transport/blackout and bail.
                TransportPanel.IsEnabled = true;
                TransportPanel.Opacity = 1.0;
                UpdatePreviewBlackout();
                return;
            }
        }

        // Slide changed — reset all preview renderers.
        PreviewImage.Visibility = Visibility.Collapsed;
        PreviewVideo.Stop();
        PreviewVideo.Source = null;
        PreviewVideo.Visibility = Visibility.Collapsed;
        PreviewWeb.Visibility = Visibility.Collapsed;

        // Transport is enabled only for a live video slide.
        TransportPanel.IsEnabled = isVideo;
        TransportPanel.Opacity = isVideo ? 1.0 : 0.4;

        UpdatePreviewBlackout();

        if (slide is null) return;

        try
        {
            switch (slide.TypeEnum)
            {
                case SlideType.Image:
                    if (slide.Src is not null)
                    {
                        var p = _library.ResolvePath(slide.Src);
                        if (File.Exists(p))
                        {
                            var bmp = new BitmapImage();
                            bmp.BeginInit(); bmp.CacheOption = BitmapCacheOption.OnLoad;
                            bmp.DecodePixelWidth = 320; bmp.UriSource = new Uri(p); bmp.EndInit();
                            PreviewImage.Source = bmp;
                            PreviewImage.Visibility = Visibility.Visible;
                        }
                    }
                    break;

                case SlideType.Video:
                    if (slide.Src is not null)
                    {
                        var p = _library.ResolvePath(slide.Src);
                        if (File.Exists(p))
                        {
                            var uri = new Uri(p);
                            // Only (re)start if this is a DIFFERENT video than what's
                            // already playing — otherwise a redundant LiveChanged
                            // (e.g. from opening the output window) would restart it.
                            bool sameVideo = PreviewVideo.Source == uri &&
                                             PreviewVideo.Visibility == Visibility.Visible;
                            if (!sameVideo)
                            {
                                PreviewVideo.ScrubbingEnabled = true; // show frame while seeking
                                PreviewVideo.Source = uri;
                                PreviewVideo.Visibility = Visibility.Visible;
                                PreviewVideo.Position = TimeSpan.Zero;
                                PreviewVideo.Play();
                            }
                        }
                    }
                    break;

                case SlideType.Html:
                    if (slide.Src is not null)
                    {
                        var p = _library.ResolvePath(slide.Src);
                        if (File.Exists(p))
                        {
                            if (!_previewWebReady)
                            {
                                var env = await Services.WebViewEnv.CreateAsync("preview");
                                await PreviewWeb.EnsureCoreWebView2Async(env);
                                Services.WebViewEnv.MapContentRoot(PreviewWeb.CoreWebView2, _library.ContentRoot);
                                _previewWebReady = true;
                            }
                            PreviewWeb.CoreWebView2.Navigate(_library.ResolveUrl(slide.Src));
                            PreviewWeb.Visibility = Visibility.Visible;
                        }
                    }
                    break;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[preview] {ex.Message}");
        }
    }

    private void UpdatePreviewBlackout()
    {
        bool on = _controller.Blackout;
        PreviewBlackout.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        // Hide the preview WebView under blackout (airspace can't be covered).
        if (on && PreviewWeb.Visibility == Visibility.Visible)
            PreviewWeb.Visibility = Visibility.Hidden;
        else if (!on && _controller.LiveSlide?.TypeEnum == SlideType.Html)
            PreviewWeb.Visibility = Visibility.Visible;
    }

    // --- video transport ------------------------------------------------

    private bool _scrubbing;
    private bool _previewWasPlaying;

    private void PlayPause_Click(object sender, RoutedEventArgs e) => _controller.VideoTogglePlay();
    private void Restart_Click(object sender, RoutedEventArgs e) => _controller.VideoRestart();
    private void LoopToggle_Click(object sender, RoutedEventArgs e) =>
        _controller.VideoSetLoop(LoopToggle.IsChecked == true);

    private void Scrub_DragStarted(object sender, System.Windows.Controls.Primitives.DragStartedEventArgs e)
    {
        _scrubbing = true;
        // Pause the PREVIEW so we can scrub to individual frames; the LIVE OUTPUT
        // is untouched until release.
        _previewWasPlaying = _controller.VideoState.IsPlaying;
        PreviewVideo.Pause();
    }

    private DateTime _lastScrubSeek = DateTime.MinValue;
    private double _pendingScrubFraction = -1;

    // Fires continuously while dragging the scrub thumb.
    private void Scrub_DragDelta(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
    {
        if (!_scrubbing) return;
        UpdateScrubPreview();
    }

    private void Scrub_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        _scrubbing = false;
        // NOW commit to the live output.
        _controller.VideoSeekFraction(ScrubBar.Value);
        // Resume the preview if it was playing before the scrub.
        if (_previewWasPlaying) PreviewVideo.Play();
        // Clear the scrub-time hint (back to normal current/total).
        RefreshTimeText();
    }

    // Seek the PREVIEW to the scrub position and show the would-be time. Output
    // stays where it is until the drag completes. The TIME is elapsed-from-start
    // (fraction * duration). The preview seek is THROTTLED so rapid drag deltas
    // don't queue up laggy seeks — the time text stays instant regardless.
    private void UpdateScrubPreview()
    {
        var dur = _controller.VideoState.Duration;
        if (dur.TotalSeconds <= 0) return;

        double fraction = Math.Clamp(ScrubBar.Value, 0, 1);
        var elapsed = TimeSpan.FromSeconds(fraction * dur.TotalSeconds);

        // Time text updates instantly — elapsed from the BEGINNING.
        TimeText.Text = $"→ {Fmt(elapsed)} / {Fmt(dur)}";
        TimeText.Foreground = (Brush)new BrushConverter().ConvertFrom("#4CAF7D")!;

        // Throttle the actual preview seek to ~every 60ms; keep the latest target.
        _pendingScrubFraction = fraction;
        var now = DateTime.UtcNow;
        if ((now - _lastScrubSeek).TotalMilliseconds >= 60)
        {
            _lastScrubSeek = now;
            SeekPreviewTo(fraction, dur);
        }
    }

    private void SeekPreviewTo(double fraction, TimeSpan dur)
    {
        if (PreviewVideo.Source is null) return;
        PreviewVideo.Position = TimeSpan.FromSeconds(fraction * dur.TotalSeconds);
    }

    private void RefreshTimeText()
    {
        var (pos, dur, _) = _controller.VideoState;
        TimeText.Text = $"{Fmt(pos)} / {Fmt(dur)}";
        TimeText.Foreground = (Brush)new BrushConverter().ConvertFrom("#9AA0AA")!;
    }

    // Called by the controller's position ticks to update the scrub bar + time.
    private void OnVideoPosition()
    {
        // While scrubbing, don't let playback ticks move the bar or time text.
        if (_scrubbing) return;

        var (pos, dur, _) = _controller.VideoState;
        if (dur.TotalSeconds > 0)
            ScrubBar.Value = pos.TotalSeconds / dur.TotalSeconds;
        RefreshTimeText();

        // Keep the preview roughly in sync with the output position (when not scrubbing).
        if (_controller.LiveSlide?.TypeEnum == SlideType.Video)
        {
            if (Math.Abs((PreviewVideo.Position - pos).TotalSeconds) > 0.5)
                PreviewVideo.Position = pos;
        }
    }

    private static string Fmt(TimeSpan t) => $"{(int)t.TotalMinutes}:{t.Seconds:00}";

    private void RefreshCountdownStrip()
    {
        bool active = _controller.CountdownActive;
        string text = $"{_controller.CountdownMessage}  {_controller.CountdownText}";

        // Header strip
        CountdownStatus.Text = text;
        CountdownStrip.Visibility = active ? Visibility.Visible : Visibility.Collapsed;

        // Timer pane active box
        TimerActiveText.Text = text;
        TimerActiveBox.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
    }

    // --- Timer pane ------------------------------------------------------

    private bool _timerPaneOpen;

    private void TimerToggle_Click(object sender, RoutedEventArgs e)
    {
        _timerPaneOpen = !_timerPaneOpen;
        TimerPaneColumn.Width = new GridLength(_timerPaneOpen ? 280 : 0);
        if (_timerPaneOpen) RebuildTimerPane();
    }

    private void RebuildTimerPane()
    {
        if (TimerList is null) return;
        TimerList.Children.Clear();
        foreach (var c in _library.Countdowns)
        {
            var card = new Border
            {
                Background = (Brush)new BrushConverter().ConvertFrom("#0C0E12")!,
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10),
                Margin = new Thickness(0, 0, 0, 8)
            };
            var sp = new StackPanel();
            sp.Children.Add(new TextBlock
            {
                Text = c.Name,
                Foreground = Brushes.White,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            sp.Children.Add(new TextBlock
            {
                Text = $"“{c.Message}”",
                Foreground = (Brush)new BrushConverter().ConvertFrom("#9AA0AA")!,
                FontSize = 11,
                Margin = new Thickness(0, 2, 0, 8),
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            var row = new StackPanel { Orientation = Orientation.Horizontal };
            var armBtn = new Button
            {
                Content = string.IsNullOrWhiteSpace(c.TargetTime) ? "Arm" : $"Arm → {c.TargetTime}",
                Background = (Brush)new BrushConverter().ConvertFrom("#262A33")!,
                Foreground = Brushes.White,
                BorderBrush = (Brush)new BrushConverter().ConvertFrom("#333845")!,
                Padding = new Thickness(8, 3, 8, 3),
                Margin = new Thickness(0, 0, 6, 0),
                IsEnabled = !string.IsNullOrWhiteSpace(c.TargetTime)
            };
            armBtn.Click += (_, _) => _controller.ArmToTime(c);

            var manualBtn = new Button
            {
                Content = $"Start {c.ManualMinutes}:00",
                Background = (Brush)new BrushConverter().ConvertFrom("#262A33")!,
                Foreground = Brushes.White,
                BorderBrush = (Brush)new BrushConverter().ConvertFrom("#333845")!,
                Padding = new Thickness(8, 3, 8, 3)
            };
            manualBtn.Click += (_, _) => _controller.StartManual(c);

            row.Children.Add(armBtn);
            row.Children.Add(manualBtn);
            sp.Children.Add(row);
            card.Child = sp;
            TimerList.Children.Add(card);
        }

        if (_library.Countdowns.Count == 0)
            TimerList.Children.Add(new TextBlock
            {
                Text = "No countdowns yet. Add some in Schedule…",
                Foreground = (Brush)new BrushConverter().ConvertFrom("#9AA0AA")!,
                TextWrapping = TextWrapping.Wrap
            });
    }

    private void QuickStart_Click(object sender, RoutedEventArgs e)
    {
        if (double.TryParse(QuickMin.Text.Trim(), out var min) && min > 0)
            _controller.StartQuick(min, string.IsNullOrWhiteSpace(QuickMsg.Text) ? "Starting in" : QuickMsg.Text.Trim());
    }

    // --- custom title bar -----------------------------------------------

    private void TitleBar_MouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) { ToggleMaximize(); return; }
        if (e.ButtonState == System.Windows.Input.MouseButtonState.Pressed) DragMove();
    }

    private void Min_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Max_Click(object sender, RoutedEventArgs e) => ToggleMaximize();
    private void CloseWin_Click(object sender, RoutedEventArgs e) => Close();

    private void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        // Swap the Segoe MDL2 glyph: restore when maximized, maximize otherwise.
        MaxBtn.Content = WindowState == WindowState.Maximized ? "" : "";
    }

    // --- edit mode + multi-select ---------------------------------------

    private void EditMode_Click(object sender, RoutedEventArgs e)
    {
        _editMode = !_editMode;
        // Highlight the Edit button when active.
        EditModeBtn.Foreground = _editMode
            ? (Brush)new BrushConverter().ConvertFrom("#4C8DFF")!
            : (Brush)new BrushConverter().ConvertFrom("#C9CDD6")!;
        _selection.Clear();
        _selectionAnchor = -1;
        var deck = _library.FindDeck(_previewDeckId);
        if (deck is not null) RenderThumbs(deck);
    }

    // Apply a click to the selection in edit mode (with Ctrl/Shift modifiers).
    private void SelectClick(int index)
    {
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

        if (shift && _selectionAnchor >= 0)
        {
            _selection.Clear();
            int lo = Math.Min(_selectionAnchor, index), hi = Math.Max(_selectionAnchor, index);
            for (int i = lo; i <= hi; i++) _selection.Add(i);
        }
        else if (ctrl)
        {
            if (!_selection.Remove(index)) _selection.Add(index);
            _selectionAnchor = index;
        }
        else
        {
            _selection.Clear();
            _selection.Add(index);
            _selectionAnchor = index;
        }
        RefreshSelectionVisuals();
    }

    private void RefreshSelectionVisuals()
    {
        var sel = (Brush)new BrushConverter().ConvertFrom("#4C8DFF")!;
        var idle = (Brush)new BrushConverter().ConvertFrom("#333845")!;
        foreach (var item in ThumbGrid.Items)
            if (item is Border b && b.Tag is SlideRef sref)
                b.BorderBrush = _selection.Contains(sref.Index) ? sel : idle;
    }

    // --- marquee (rubber-band) selection in edit mode -------------------

    private bool _marqueeActive;
    private Point _marqueeStart;       // in ThumbGrid coordinates

    private void Grid_MarqueeDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (!_editMode) return;
        // Only start a marquee when pressing empty grid space, not a thumbnail.
        if (IsOverThumbnail(e.OriginalSource as DependencyObject)) return;

        _marqueeActive = true;
        _marqueeStart = e.GetPosition(ThumbGrid);
        // A plain marquee (no modifiers) clears the existing selection.
        if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) == 0)
        {
            _selection.Clear();
            RefreshSelectionVisuals();
        }
        Marquee.Visibility = Visibility.Visible;
        PositionMarquee(_marqueeStart, _marqueeStart);
        ThumbScroller.CaptureMouse();
    }

    private void Grid_MarqueeMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_marqueeActive) return;
        var cur = e.GetPosition(ThumbGrid);
        PositionMarquee(_marqueeStart, cur);
        UpdateMarqueeSelection(_marqueeStart, cur);
    }

    private void Grid_MarqueeUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (!_marqueeActive) return;
        _marqueeActive = false;
        Marquee.Visibility = Visibility.Collapsed;
        ThumbScroller.ReleaseMouseCapture();
    }

    private static bool IsOverThumbnail(DependencyObject? src)
    {
        while (src is not null)
        {
            if (src is Border b && b.Tag is SlideRef) return true;
            src = System.Windows.Media.VisualTreeHelper.GetParent(src);
        }
        return false;
    }

    private void PositionMarquee(Point a, Point b)
    {
        // Convert ThumbGrid coords to the overlay canvas coords.
        var p1 = ThumbGrid.TranslatePoint(new Point(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y)), DropOverlay);
        Canvas.SetLeft(Marquee, p1.X);
        Canvas.SetTop(Marquee, p1.Y);
        Marquee.Width = Math.Abs(a.X - b.X);
        Marquee.Height = Math.Abs(a.Y - b.Y);
    }

    private void UpdateMarqueeSelection(Point a, Point b)
    {
        var box = new Rect(new Point(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y)),
                           new Point(Math.Max(a.X, b.X), Math.Max(a.Y, b.Y)));
        foreach (var item in ThumbGrid.Items)
        {
            if (item is not Border bd || bd.Tag is not SlideRef sref) continue;
            var tl = bd.TranslatePoint(new Point(0, 0), ThumbGrid);
            var rect = new Rect(tl, new Size(bd.ActualWidth, bd.ActualHeight));
            if (box.IntersectsWith(rect)) _selection.Add(sref.Index);
        }
        RefreshSelectionVisuals();
    }

    private void Placeholder_Click(object sender, RoutedEventArgs e)
    {
        var label = (sender as Button)?.Content?.ToString() ?? "This";
        MessageBox.Show($"\"{label}\" isn't implemented yet.", "Coming soon",
            MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void Schedule_Click(object sender, RoutedEventArgs e)
    {
        // "Schedule" toolbar button opens the Countdowns editor.
        var dlg = new ScheduleWindow(_library) { Owner = this };
        if (dlg.ShowDialog() == true) RebuildTimerPane();
    }

    private void CountdownClear_Click(object sender, RoutedEventArgs e) => _controller.ClearCountdown();

    private void SizeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        _thumbWidth = e.NewValue;
        // This fires during InitializeComponent (before _library/OnLoaded are
        // ready) when the Slider's initial Value is applied — guard against that.
        if (!IsLoaded || _library is null) return;
        var deck = _library.FindDeck(_previewDeckId);
        if (deck is not null) RenderThumbs(deck);
    }

    private void DeckSettings_Click(object sender, RoutedEventArgs e)
    {
        // The menu item's DataContext is the Deck (from the item template).
        if (sender is MenuItem mi && mi.DataContext is Deck deck)
        {
            var dlg = new DeckSettingsWindow(deck) { Owner = this };
            if (dlg.ShowDialog() == true)
            {
                SaveDeck(deck);
                // If this is the live deck, re-arm auto-advance for the new settings.
                if (deck.Id == _controller.LiveDeckId)
                    _controller.RefreshAutoAdvance();
            }
        }
    }

    // --- deck management: reorder / add / rename / remove / refresh ------

    // Begin a potential deck-reorder drag: remember the press point + deck.
    private void DeckItem_MouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        _deckDragCandidate = (sender as FrameworkElement)?.DataContext as Deck;
        _deckPressPoint = e.GetPosition(this);
    }

    // Past the drag threshold with the button held, start the deck-reorder drag.
    private void DeckItem_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_deckDragCandidate is null ||
            e.LeftButton != System.Windows.Input.MouseButtonState.Pressed) return;
        var now = e.GetPosition(this);
        if (Math.Abs(now.X - _deckPressPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(now.Y - _deckPressPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        var deck = _deckDragCandidate;
        _deckDragCandidate = null;
        var data = new DataObject(DeckReorderFormat, deck.Id);
        DragDrop.DoDragDrop((DependencyObject)sender, data, DragDropEffects.Move);
    }

    private void AddDeck_Click(object sender, RoutedEventArgs e)
    {
        // Create an empty deck with a unique id + a default name, write its json,
        // register it, select it, and drop straight into inline rename.
        string baseId = "slideshow";
        string id = baseId;
        int n = 2;
        while (_library.Decks.Any(d => d.Id == id)) id = $"{baseId}-{n++}";

        var deck = new Deck
        {
            Id = id,
            Name = "New Slideshow",
            SourcePath = Path.Combine(_library.ContentRoot, "decks", id + ".json"),
        };
        SaveDeck(deck);   // write decks/<id>.json
        _library.Decks.Add(deck);       // ObservableCollection -> DeckList updates
        _library.Save();                // register in show.json

        DeckList.SelectedItem = deck;
        DeckList.ScrollIntoView(deck);
        // Defer rename until the new container is realized.
        Dispatcher.BeginInvoke(new Action(() => BeginDeckRename(deck)),
            System.Windows.Threading.DispatcherPriority.Background);
    }

    private void DeckRename_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.DataContext is Deck deck) BeginDeckRename(deck);
    }

    // Swap the deck row's label for its editor TextBox, with all text selected.
    private void BeginDeckRename(Deck deck)
    {
        var container = DeckList.ItemContainerGenerator.ContainerFromItem(deck) as FrameworkElement;
        if (container is null) return;
        var label = FindDescendant<TextBlock>(container, "DeckLabel");
        var editor = FindDescendant<TextBox>(container, "DeckEditor");
        if (label is null || editor is null) return;

        editor.Text = deck.Name;
        label.Visibility = Visibility.Collapsed;
        editor.Visibility = Visibility.Visible;
        editor.Focus();
        editor.SelectAll();
    }

    private void DeckEditor_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter) { CommitDeckRename(sender as TextBox, true); e.Handled = true; }
        else if (e.Key == System.Windows.Input.Key.Escape) { CommitDeckRename(sender as TextBox, false); e.Handled = true; }
    }

    private void DeckEditor_LostFocus(object sender, RoutedEventArgs e) => CommitDeckRename(sender as TextBox, true);

    private void CommitDeckRename(TextBox? editor, bool commit)
    {
        if (editor is null || editor.Visibility != Visibility.Visible) return;
        if (editor.DataContext is not Deck deck) return;

        if (commit)
        {
            var name = editor.Text.Trim();
            if (name.Length > 0 && name != deck.Name)
            {
                deck.Name = name;
                SaveDeck(deck);   // deck json name
                _library.Save();                // show.json name override
                // Rebind the label to the new name (TextBlock bound to Name; force refresh).
                var container = DeckList.ItemContainerGenerator.ContainerFromItem(deck) as FrameworkElement;
                var label = container is null ? null : FindDescendant<TextBlock>(container, "DeckLabel");
                if (label is not null) label.Text = deck.Name;
            }
        }
        // Restore the label view.
        var cont = DeckList.ItemContainerGenerator.ContainerFromItem(deck) as FrameworkElement;
        var lbl = cont is null ? null : FindDescendant<TextBlock>(cont, "DeckLabel");
        if (lbl is not null) lbl.Visibility = Visibility.Visible;
        editor.Visibility = Visibility.Collapsed;
    }

    private void DeckRemove_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem mi || mi.DataContext is not Deck deck) return;
        var ans = MessageBox.Show(this,
            $"Remove “{deck.Name}” from the show?\n\nThe slideshow file stays on disk and can be re-added later.",
            "Remove Slideshow", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (ans != MessageBoxResult.OK) return;

        int idx = _library.Decks.IndexOf(deck);
        _library.Decks.Remove(deck);   // leaves decks/<id>.json on disk
        _library.Save();

        // If the removed deck was being previewed, select a neighbor.
        if (_previewDeckId == deck.Id)
        {
            var next = _library.Decks.Count == 0 ? null
                : _library.Decks[Math.Min(idx, _library.Decks.Count - 1)];
            if (next is not null) SelectPreviewDeck(next.Id);
            else { _previewDeckId = null; ThumbGrid.Items.Clear(); }
        }
    }

    private void DeckRefreshThumbs_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem mi || mi.DataContext is not Deck deck) return;
        if (_thumbs is null) return;
        // Drop the cached PNGs, then show the deck so its grid rebuilds with
        // placeholders and each thumbnail fills in live as it regenerates
        // (same progressive behavior as import). Selecting it guarantees the
        // grid is the one being refreshed, even if a different deck was shown.
        _thumbs.InvalidateDeck(deck);
        if (_previewDeckId == deck.Id) RenderThumbs(deck);  // already shown: rebuild in place
        else SelectPreviewDeck(deck.Id);                    // else switch to it (also renders)
    }

    // Persist a deck's JSON AND invalidate the output window's combined-document
    // cache for that deck, so a slide edit/reorder/delete is reflected on the
    // output the next time the deck is cued (the cached doc is rebuilt).
    private bool SaveDeck(Deck deck)
    {
        var ok = LibraryLoader.SaveDeck(deck);
        _output?.InvalidateCombinedDoc(deck.Id);
        return ok;
    }

    // Find a named descendant of the given type in the visual tree.
    private static T? FindDescendant<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T fe && fe.Name == name) return fe;
            var found = FindDescendant<T>(child, name);
            if (found is not null) return found;
        }
        return null;
    }

    private void RenderThumbs(Deck deck)
    {
        ThumbGrid.Items.Clear();

        if (deck.LoadError is not null)
        {
            ThumbGrid.Items.Add(new TextBlock
            {
                Text = $"Failed to load deck: {deck.LoadError}",
                Foreground = Brushes.IndianRed,
                Margin = new Thickness(8)
            });
            return;
        }

        for (int i = 0; i < deck.Slides.Count; i++)
        {
            ThumbGrid.Items.Add(BuildThumb(deck, i, deck.Slides[i]));
        }
        RefreshLiveMarkers();
    }

    // --- drag & drop: import files AND reorder existing slides -----------

    // Internal drag format carrying the source slide index when reordering.
    private const string ReorderFormat = "ShowApp.SlideIndex";       // primary index
    private const string ReorderDeckFormat = "ShowApp.SlideDeckId";  // source deck id
    private const string ReorderIndicesFormat = "ShowApp.SlideIndices"; // multi-select indices
    private const string DeckReorderFormat = "ShowApp.DeckId";       // dragged deck id (reorder)

    private void ThumbGrid_DragOver(object sender, DragEventArgs e)
    {
        bool reorder = e.Data.GetDataPresent(ReorderFormat);
        bool ok = reorder || DraggedFilesAreSupported(e);
        e.Effects = ok ? (reorder ? DragDropEffects.Move : DragDropEffects.Copy) : DragDropEffects.None;

        if (ok)
        {
            ThumbScroller.Background = (Brush)new BrushConverter().ConvertFrom("#1B2A22")!;
            ShowInsertCaret(e.GetPosition(ThumbGrid));
        }
        else
        {
            ClearDragVisuals();
        }
        e.Handled = true;
    }

    private void ThumbGrid_DragLeave(object sender, DragEventArgs e) => ClearDragVisuals();

    private void ClearDragVisuals()
    {
        ThumbScroller.Background = Brushes.Transparent;
        InsertCaret.Visibility = Visibility.Collapsed;
    }

    private static bool DraggedFilesAreSupported(DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return false;
        var paths = (string[])e.Data.GetData(DataFormats.FileDrop)!;
        return paths.Any(SlideImporter.IsSupported);
    }

    private void ThumbGrid_Drop(object sender, DragEventArgs e)
    {
        ClearDragVisuals();

        var deck = _library.FindDeck(_previewDeckId);
        if (deck is null || deck.LoadError is not null) return;

        int insertAt = ComputeInsertIndex(e.GetPosition(ThumbGrid), deck.Slides.Count, out _);

        // Reorder / cross-deck move of existing slide(s)?
        if (e.Data.GetDataPresent(ReorderFormat))
        {
            bool copy = (e.KeyStates & DragDropKeyStates.ControlKey) != 0;
            MoveOrCopySlides(e.Data, deck, insertAt, copy);
            e.Handled = true;
            return;
        }

        // Otherwise import dropped files.
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        var paths = ((string[])e.Data.GetData(DataFormats.FileDrop)!)
                    .Where(SlideImporter.IsSupported).ToArray();
        if (paths.Length == 0) return;

        var importer = new SlideImporter(_library.ContentRoot);
        int added = 0;
        var videoSlides = new List<Slide>();
        foreach (var path in paths)
        {
            try
            {
                var slide = importer.Import(path, NextSlideId(deck));
                if (slide is not null)
                {
                    deck.Slides.Insert(Math.Min(insertAt + added, deck.Slides.Count), slide);
                    added++;
                    if (slide.TypeEnum == SlideType.Video) videoSlides.Add(slide);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[drop] import failed for {path}: {ex.Message}");
            }
        }

        if (added > 0)
        {
            SaveDeck(deck);
            RenderThumbs(deck);
            // For dropped videos: probe duration + generate a (non-first-frame)
            // poster in the background, then update the slides + thumbnails.
            if (videoSlides.Count > 0) _ = ProbeDroppedVideosAsync(deck, videoSlides);
        }
        e.Handled = true;
    }

    /// <summary>
    /// Move (or copy) the dragged slide(s) into targetDeck at insertAt. Handles
    /// both same-deck reorder and cross-deck transfer, single or multi-selection.
    /// </summary>
    private void MoveOrCopySlides(IDataObject data, Deck targetDeck, int insertAt, bool copy)
    {
        // Source deck (may be the same as target). Fall back to target for old payloads.
        var srcDeckId = data.GetDataPresent(ReorderDeckFormat)
            ? data.GetData(ReorderDeckFormat) as string : targetDeck.Id;
        var srcDeck = _library.FindDeck(srcDeckId) ?? targetDeck;

        // Which source indices — a multi-selection, or the single dragged one.
        int[] indices = data.GetDataPresent(ReorderIndicesFormat)
            ? (int[])data.GetData(ReorderIndicesFormat)!
            : new[] { (int)data.GetData(ReorderFormat)! };
        indices = indices.Where(i => i >= 0 && i < srcDeck.Slides.Count).OrderBy(i => i).ToArray();
        if (indices.Length == 0) return;

        // Snapshot the dragged slides.
        var moving = indices.Select(i => srcDeck.Slides[i]).ToList();

        if (!copy)
        {
            // Remove from source (descending so indices stay valid), and adjust
            // the target insert position for any removals before it in the SAME deck.
            foreach (var i in indices.OrderByDescending(i => i))
            {
                srcDeck.Slides.RemoveAt(i);
                if (srcDeck == targetDeck && i < insertAt) insertAt--;
            }
        }

        insertAt = Math.Clamp(insertAt, 0, targetDeck.Slides.Count);
        for (int k = 0; k < moving.Count; k++)
        {
            var slide = copy ? DuplicateSlide(moving[k], NextSlideId(targetDeck)) : moving[k];
            targetDeck.Slides.Insert(Math.Min(insertAt + k, targetDeck.Slides.Count), slide);
        }

        SaveDeck(targetDeck);
        if (srcDeck != targetDeck) SaveDeck(srcDeck);
        _selection.Clear();

        // Re-render whichever deck is being previewed.
        var shown = _library.FindDeck(_previewDeckId);
        if (shown is not null) RenderThumbs(shown);
    }

    // --- drop a slide ONTO a deck name (append) + hover-to-switch --------

    private System.Windows.Threading.DispatcherTimer? _deckHoverTimer;
    private Deck? _deckHoverTarget;

    private void DeckItem_DragOver(object sender, DragEventArgs e)
    {
        // Deck-reorder drag: highlight the target row, effect = Move.
        if (e.Data.GetDataPresent(DeckReorderFormat))
        {
            e.Effects = DragDropEffects.Move;
            e.Handled = true;
            if (sender is Border db) db.Background = (Brush)new BrushConverter().ConvertFrom("#2A3A44")!;
            return;
        }

        // Otherwise only react to a slide reorder drag (not file drops here).
        if (!e.Data.GetDataPresent(ReorderFormat)) { e.Effects = DragDropEffects.None; return; }

        bool copy = (e.KeyStates & DragDropKeyStates.ControlKey) != 0;
        e.Effects = copy ? DragDropEffects.Copy : DragDropEffects.Move;
        e.Handled = true;

        var deck = (sender as FrameworkElement)?.DataContext as Deck;
        if (deck is null) return;

        // Highlight the hovered deck row.
        if (sender is Border b) b.Background = (Brush)new BrushConverter().ConvertFrom("#2A3A44")!;

        // Hover-to-switch: after ~0.8s hovering this deck, switch the grid to it
        // so the operator can then drop at a precise position in the target.
        if (_deckHoverTarget?.Id != deck.Id)
        {
            _deckHoverTarget = deck;
            _deckHoverTimer?.Stop();
            _deckHoverTimer = new System.Windows.Threading.DispatcherTimer
            { Interval = TimeSpan.FromMilliseconds(800) };
            _deckHoverTimer.Tick += (_, _) =>
            {
                _deckHoverTimer?.Stop();
                if (_deckHoverTarget is not null) SelectPreviewDeck(_deckHoverTarget.Id);
            };
            _deckHoverTimer.Start();
        }
    }

    private void DeckItem_DragLeave(object sender, DragEventArgs e)
    {
        if (sender is Border b) b.Background = Brushes.Transparent;
        _deckHoverTimer?.Stop();
        _deckHoverTarget = null;
    }

    private void DeckItem_Drop(object sender, DragEventArgs e)
    {
        _deckHoverTimer?.Stop();
        _deckHoverTarget = null;
        if (sender is Border b) b.Background = Brushes.Transparent;

        var targetDeck = (sender as FrameworkElement)?.DataContext as Deck;
        if (targetDeck is null) return;

        // Deck-reorder drop: move the dragged deck to the target's position.
        if (e.Data.GetDataPresent(DeckReorderFormat))
        {
            var srcId = e.Data.GetData(DeckReorderFormat) as string;
            var src = _library.Decks.FirstOrDefault(d => d.Id == srcId);
            if (src is null || ReferenceEquals(src, targetDeck)) { e.Handled = true; return; }
            int from = _library.Decks.IndexOf(src);
            int to = _library.Decks.IndexOf(targetDeck);
            if (from >= 0 && to >= 0)
            {
                _library.Decks.Move(from, to);   // ObservableCollection -> list reflows
                _library.Save();
            }
            e.Handled = true;
            return;
        }

        if (!e.Data.GetDataPresent(ReorderFormat)) return;
        if (targetDeck.LoadError is not null) return;

        // Dropping a SLIDE on the NAME appends to the end of that deck.
        bool copy = (e.KeyStates & DragDropKeyStates.ControlKey) != 0;
        MoveOrCopySlides(e.Data, targetDeck, targetDeck.Slides.Count, copy);
        e.Handled = true;
    }

    private async Task ProbeDroppedVideosAsync(Deck deck, List<Slide> videos)
    {
        bool changed = false;
        foreach (var slide in videos)
        {
            if (slide.Src is null) continue;
            var videoPath = _library.ResolvePath(slide.Src);
            if (!File.Exists(videoPath)) continue;

            // Poster next to the video: media/<name>.poster.png
            var posterRel = Path.ChangeExtension(slide.Src, null) + ".poster.png";
            var posterAbs = _library.ResolvePath(posterRel);

            var result = await Services.VideoProbe.ProbeAsync(videoPath, posterAbs);
            if (result.Duration > TimeSpan.Zero)
            {
                slide.DurationMs = (int)result.Duration.TotalMilliseconds;
                changed = true;
            }
            if (result.PosterPath is not null && File.Exists(result.PosterPath))
            {
                slide.Poster = posterRel.Replace('\\', '/');
                changed = true;
            }
        }

        if (changed)
        {
            SaveDeck(deck);
            if (_previewDeckId == deck.Id) RenderThumbs(deck); // refresh thumbnails/badges
        }
    }

    // Position + show the green insertion caret at the gap for the given point.
    private void ShowInsertCaret(Point pointInGrid)
    {
        ComputeInsertIndex(pointInGrid, ThumbGrid.Items.Count, out var caret);
        if (caret is null) { InsertCaret.Visibility = Visibility.Collapsed; return; }

        // Translate the caret rect from ThumbGrid space to the overlay Canvas.
        var p = ThumbGrid.TranslatePoint(new Point(caret.Value.X, caret.Value.Y), DropOverlay);
        Canvas.SetLeft(InsertCaret, p.X - InsertCaret.Width / 2);
        Canvas.SetTop(InsertCaret, p.Y);
        InsertCaret.Height = caret.Value.Height;
        InsertCaret.Visibility = Visibility.Visible;
    }

    // Find the insert index from the point, and (out) the caret rect in ThumbGrid
    // coordinates: a vertical line at the LEFT edge of the thumb we'd insert
    // before, or at the RIGHT edge of the last thumb when appending.
    private int ComputeInsertIndex(Point point, int count, out Rect? caret)
    {
        caret = null;
        Border? last = null;
        for (int i = 0; i < ThumbGrid.Items.Count; i++)
        {
            if (ThumbGrid.Items[i] is not Border b) continue;
            last = b;
            var topLeft = b.TranslatePoint(new Point(0, 0), ThumbGrid);
            var center = new Point(topLeft.X + b.ActualWidth / 2, topLeft.Y + b.ActualHeight / 2);
            bool before = point.Y < center.Y - b.ActualHeight / 2 ||
                          (point.Y <= center.Y + b.ActualHeight / 2 && point.X < center.X);
            if (before)
            {
                caret = new Rect(topLeft.X - 5, topLeft.Y, 4, b.ActualHeight);
                return i;
            }
        }
        // Append: caret at the right edge of the last thumb.
        if (last is not null)
        {
            var tl = last.TranslatePoint(new Point(0, 0), ThumbGrid);
            caret = new Rect(tl.X + last.ActualWidth + 1, tl.Y, 4, last.ActualHeight);
        }
        return count;
    }

    // Generate a unique slide id within the deck (zero-padded next number).
    private static string NextSlideId(Deck deck)
    {
        int max = 0;
        foreach (var s in deck.Slides)
            if (int.TryParse(s.Id, out var n) && n > max) max = n;
        return (max + 1).ToString("00");
    }

    private Border BuildThumb(Deck deck, int index, Slide slide)
    {
        // Label shows the slide number in front of the title, e.g. "1  Main Title".
        var labelBlock = new TextBlock
        {
            Foreground = Brushes.White,
            Margin = new Thickness(8, 6, 8, 8),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        labelBlock.Inlines.Add(new System.Windows.Documents.Run($"{index + 1}  ")
        {
            Foreground = (Brush)new BrushConverter().ConvertFrom("#9AA0AA")!,
            FontWeight = FontWeights.SemiBold
        });
        labelBlock.Inlines.Add(new System.Windows.Documents.Run(slide.DisplayLabel));

        // Hidden editor shown on double-click for inline rename (title only).
        var labelEditor = new TextBox
        {
            Text = slide.DisplayLabel,
            Margin = new Thickness(6, 4, 6, 6),
            Visibility = Visibility.Collapsed,
            Background = (Brush)new BrushConverter().ConvertFrom("#0C0E12")!,
            Foreground = Brushes.White,
            BorderBrush = (Brush)new BrushConverter().ConvertFrom("#4C8DFF")!
        };

        var art = BuildThumbArt(deck, index, slide);

        var stack = new StackPanel();
        stack.Children.Add(art);
        stack.Children.Add(labelBlock);
        stack.Children.Add(labelEditor);

        var border = new Border
        {
            Width = _thumbWidth,
            Margin = new Thickness(7),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(2),
            BorderBrush = (Brush)new BrushConverter().ConvertFrom("#333845")!,
            Background = (Brush)new BrushConverter().ConvertFrom("#1E2128")!,
            Cursor = Cursors.Hand,
            Child = stack,
            Tag = new SlideRef(deck.Id, index)
        };

        border.ContextMenu = BuildSlideContextMenu(deck, index);

        // Single-click cues the slide live; double-click on the label edits it.
        // We cue IMMEDIATELY on the first click's mouse-up (no double-click-timeout
        // wait) so the green LIVE tally turns over instantly — the earlier deferred
        // approach paid the full ~520ms double-click window on EVERY click, which
        // read as sluggish. A double-click still renames: its first click harmlessly
        // cues the slide (a no-op re-cue of what you're about to rename), then the
        // second click's mouse-DOWN (ClickCount==2) opens the editor. The TRAILING
        // mouse-up of a double-click reports ClickCount==1; _suppressNextUp swallows
        // it so it doesn't re-cue after the editor opens.
        bool suppressNextUp = false;

        // Press point + drag state for distinguishing a click from a reorder drag.
        Point pressPoint = default;
        bool pressed = false;

        bool draggedOut = false; // set true once a reorder drag begins

        border.MouseLeftButtonUp += (_, e) =>
        {
            pressed = false;
            if (draggedOut) { draggedOut = false; return; } // a drag, not a click

            // EDIT MODE: a click selects, never cues.
            if (_editMode)
            {
                int idx = (border.Tag is SlideRef s2) ? s2.Index : index;
                SelectClick(idx);
                return;
            }
            if (suppressNextUp) { suppressNextUp = false; return; }
            if (e.ClickCount >= 2) return;   // rename handled on mouse-down
            // Cue immediately — the tally turns green now, not after the
            // double-click window elapses.
            _controller.Cue(deck.Id, index);
        };

        border.MouseLeftButtonDown += (_, e) =>
        {
            // Double-click rename only in show mode.
            if (!_editMode && e.ClickCount == 2)
            {
                suppressNextUp = true;  // ignore the trailing mouse-up (no re-cue)
                e.Handled = true;
                BeginRename(labelBlock, labelEditor, deck, slide);
                return;
            }
            // Arm a potential reorder drag (works in BOTH modes).
            pressed = true;
            draggedOut = false;
            pressPoint = e.GetPosition(this);
        };

        // Begin a reorder drag once the mouse moves past the threshold with the
        // button held. Works in both show and edit mode; on a thumbnail it
        // reorders (edit-mode marquee only starts on empty grid space).
        border.MouseMove += (_, e) =>
        {
            if (!pressed || e.LeftButton != System.Windows.Input.MouseButtonState.Pressed) return;
            var now = e.GetPosition(this);
            if (Math.Abs(now.X - pressPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(now.Y - pressPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;

            pressed = false;
            draggedOut = true;      // MouseLeftButtonUp sees this and won't cue
            int srcIndex = (border.Tag is SlideRef sr) ? sr.Index : index;

            var data = new DataObject(ReorderFormat, srcIndex);
            // Carry the source deck id so a drop on ANOTHER deck can move across.
            data.SetData(ReorderDeckFormat, deck.Id);
            // If dragging a slide that's part of a multi-selection (edit mode),
            // carry the whole selection so all move together.
            if (_editMode && _selection.Contains(srcIndex) && _selection.Count > 1)
                data.SetData(ReorderIndicesFormat, _selection.OrderBy(i => i).ToArray());

            // Move + Copy allowed (Ctrl during drop chooses copy).
            DragDrop.DoDragDrop(border, data, DragDropEffects.Move | DragDropEffects.Copy);
        };

        return border;
    }

    // --- context menu: cut / copy / paste / delete / settings ------------

    private ContextMenu BuildSlideContextMenu(Deck deck, int index)
    {
        var menu = new ContextMenu();

        MenuItem Item(string header, Action action, bool enabled = true)
        {
            var mi = new MenuItem { Header = header, IsEnabled = enabled };
            mi.Click += (_, _) => action();
            return mi;
        }

        menu.Items.Add(Item("Cut", () => ClipboardSet(deck, index, cut: true)));
        menu.Items.Add(Item("Copy", () => ClipboardSet(deck, index, cut: false)));
        menu.Items.Add(Item("Paste", () => PasteAfter(deck, index), enabled: _clipboard.Count > 0));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Delete", () => DeleteSlides(deck, index)));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Refresh Thumbnail", () => RefreshSlideThumbs(deck, index)));
        menu.Items.Add(Item("Slide Settings…", () => OpenSlideSettings(deck, index)));

        // Refresh dynamic labels/enabled state each time the menu opens.
        menu.Opened += (_, _) =>
        {
            int n = TargetIndices(index).Count;
            foreach (var obj in menu.Items)
            {
                if (obj is not MenuItem m) continue;
                var header = m.Header as string ?? "";
                if (header.StartsWith("Paste")) m.IsEnabled = _clipboard.Count > 0;
                // Pluralize Cut/Copy/Delete/Refresh when a multi-selection is targeted.
                if (header.StartsWith("Cut")) m.Header = n > 1 ? $"Cut ({n})" : "Cut";
                if (header.StartsWith("Copy")) m.Header = n > 1 ? $"Copy ({n})" : "Copy";
                if (header.StartsWith("Delete")) m.Header = n > 1 ? $"Delete ({n})" : "Delete";
                if (header.StartsWith("Refresh Thumbnail"))
                    m.Header = n > 1 ? $"Refresh Thumbnails ({n})" : "Refresh Thumbnail";
                if (header.StartsWith("Slide Settings")) m.IsEnabled = n <= 1;
            }
        };
        return menu;
    }

    // Which slides an operation targets: the multi-selection if the right-clicked
    // slide is part of it (and we're in edit mode); otherwise just that slide.
    private List<int> TargetIndices(int clickedIndex)
    {
        if (_editMode && _selection.Contains(clickedIndex) && _selection.Count > 0)
            return _selection.OrderBy(i => i).ToList();
        return new List<int> { clickedIndex };
    }

    private void ClipboardSet(Deck deck, int index, bool cut)
    {
        var indices = TargetIndices(index).Where(i => i >= 0 && i < deck.Slides.Count).ToList();
        if (indices.Count == 0) return;
        _clipboard.Clear();
        foreach (var i in indices) _clipboard.Add(deck.Slides[i]);
        _clipboardCut = cut;
    }

    // Invalidate the cached thumbnail(s) for the targeted slide(s) and re-render
    // so they regenerate from source.
    private void RefreshSlideThumbs(Deck deck, int index)
    {
        if (_thumbs is null) return;
        foreach (var i in TargetIndices(index))
            if (i >= 0 && i < deck.Slides.Count) _thumbs.Invalidate(deck, deck.Slides[i]);
        RenderThumbs(deck);
    }

    private void PasteAfter(Deck deck, int index)
    {
        if (_clipboard.Count == 0) return;

        var toInsert = new List<Slide>();
        if (_clipboardCut)
        {
            // Move: remove each cut slide from its current deck, keep the instances.
            foreach (var slide in _clipboard)
            {
                foreach (var d in _library.Decks)
                {
                    int at = d.Slides.IndexOf(slide);
                    if (at >= 0)
                    {
                        d.Slides.RemoveAt(at);
                        if (d == deck && at <= index) index--; // shift target
                        if (d != deck) SaveDeck(d);
                        break;
                    }
                }
                toInsert.Add(slide);
            }
            _clipboard.Clear(); // cut is one-shot
        }
        else
        {
            // Copy: duplicate each (sharing src; display is read-only).
            foreach (var slide in _clipboard)
                toInsert.Add(DuplicateSlide(slide, NextSlideId(deck)));
        }

        int target = Math.Clamp(index + 1, 0, deck.Slides.Count);
        for (int k = 0; k < toInsert.Count; k++)
            deck.Slides.Insert(Math.Min(target + k, deck.Slides.Count), toInsert[k]);

        SaveDeck(deck);
        _selection.Clear();
        RenderThumbs(deck);
    }

    private static Slide DuplicateSlide(Slide s, string newId) => new()
    {
        Id = newId,
        Type = s.Type,
        Src = s.Src,
        Label = s.Label,
        Poster = s.Poster,
        DurationMs = s.DurationMs,
        Video = s.Video is null ? null : new VideoOptions { Mode = s.Video.Mode, Audio = s.Video.Audio }
    };

    private void DeleteSlides(Deck deck, int index)
    {
        var indices = TargetIndices(index).Where(i => i >= 0 && i < deck.Slides.Count)
                                          .OrderByDescending(i => i).ToList();
        if (indices.Count == 0) return;

        string what = indices.Count == 1
            ? $"slide \"{deck.Slides[indices[0]].DisplayLabel}\""
            : $"{indices.Count} slides";
        var result = MessageBox.Show(
            $"Delete {what} from this deck?\n\n(The files on disk are kept.)",
            "Delete", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (result != MessageBoxResult.OK) return;

        foreach (var i in indices) deck.Slides.RemoveAt(i); // descending = safe
        SaveDeck(deck);
        _selection.Clear();
        RenderThumbs(deck);
    }

    private void OpenSlideSettings(Deck deck, int index)
    {
        if (index < 0 || index >= deck.Slides.Count) return;
        var slide = deck.Slides[index];
        var dlg = new SlideSettingsWindow(slide) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            SaveDeck(deck);
            RenderThumbs(deck);
        }
    }

    private void BeginRename(TextBlock label, TextBox editor, Deck deck, Slide slide)
    {
        editor.Text = slide.DisplayLabel;
        label.Visibility = Visibility.Collapsed;
        editor.Visibility = Visibility.Visible;
        editor.Focus();
        editor.SelectAll();

        bool committed = false;
        void Commit(bool save)
        {
            if (committed) return;
            committed = true;
            if (save)
            {
                var newLabel = editor.Text.Trim();
                if (newLabel.Length > 0 && newLabel != slide.Label)
                {
                    slide.Label = newLabel;
                    SaveDeck(deck);
                    // Re-render so the numbered label (and any ordering) refreshes.
                    var d = _library.FindDeck(_previewDeckId);
                    if (d is not null) RenderThumbs(d);
                    return;
                }
            }
            editor.Visibility = Visibility.Collapsed;
            label.Visibility = Visibility.Visible;
        }

        editor.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { e.Handled = true; Commit(true); }
            else if (e.Key == Key.Escape) { e.Handled = true; Commit(false); }
        };
        editor.LostFocus += (_, _) => Commit(true);
    }

    private UIElement BuildThumbArt(Deck deck, int index, Slide slide)
    {
        double artHeight = _thumbWidth * 9.0 / 16.0; // 16:9

        // Show a type-chip placeholder immediately, then lazily generate the
        // real thumbnail (cached) and swap it in without blocking the UI.
        var artContainer = new Border
        {
            Height = artHeight,
            Background = (Brush)new BrushConverter().ConvertFrom("#0C0E12")!,
            CornerRadius = new CornerRadius(6, 6, 0, 0),
            ClipToBounds = true
        };

        var placeholder = new TextBlock
        {
            Text = slide.Type.ToUpperInvariant(),
            Foreground = (Brush)new BrushConverter().ConvertFrom("#9AA0AA")!,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 12
        };
        artContainer.Child = placeholder;

        // Kick off async thumbnail load/generation; swap in when ready.
        _ = LoadThumbAsync(artContainer, deck, slide);

        // Overlay grid: the thumbnail art with a hold-time badge (top-left,
        // only when the deck auto-advances). Slide number is in the title.
        var overlay = new Grid { Height = artHeight, ClipToBounds = true };
        overlay.Children.Add(artContainer);

        // Hold-time badge (top-left) only when the deck auto-advances. The slide
        // number now lives in front of the title (see BuildThumb), not here.
        if (deck.AutoAdvance)
        {
            int ms = slide.DurationMs ?? deck.DefaultDurationMs;
            overlay.Children.Add(CornerBadge(
                $"{ms / 1000.0:0.0}",
                HorizontalAlignment.Left, VerticalAlignment.Top,
                fg: "#FFFFFF", bg: "#000000A0"));
        }

        return overlay;
    }

    // A small translucent badge pinned to a corner of the thumbnail.
    private static Border CornerBadge(string text, HorizontalAlignment h, VerticalAlignment v,
                                      string fg, string bg)
    {
        return new Border
        {
            Background = (Brush)new BrushConverter().ConvertFrom(bg)!,
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(5, 1, 5, 1),
            Margin = new Thickness(4),
            HorizontalAlignment = h,
            VerticalAlignment = v,
            Child = new TextBlock
            {
                Text = text,
                Foreground = (Brush)new BrushConverter().ConvertFrom(fg)!,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold
            }
        };
    }

    private async Task LoadThumbAsync(Border container, Deck deck, Slide slide)
    {
        if (_thumbs is null) return;
        try
        {
            var bmp = await _thumbs.GetThumbnailAsync(deck, slide);
            if (bmp is not null)
            {
                container.Child = new Image { Source = bmp, Stretch = Stretch.UniformToFill };
            }
        }
        catch
        {
            // Leave the placeholder on failure — never crash the grid.
        }
    }

    // --- live markers ----------------------------------------------------

    private void RefreshLiveMarkers()
    {
        var liveDeck = _controller.LiveDeck;
        var liveSlide = _controller.LiveSlide;
        LiveStatus.Text = liveSlide is not null && liveDeck is not null
            ? $"LIVE: {liveDeck.Name} — {liveSlide.DisplayLabel} ({_controller.LiveSlideIndex + 1}/{liveDeck.Slides.Count})"
            : "No live slide";

        // In edit mode, selection borders win — don't draw live markers.
        if (_editMode) { RefreshSelectionVisuals(); return; }

        // Highlight ONLY the active (live) slide, and only when browsing the
        // live deck AND not blacked out (blackout = nothing on the audience
        // screen, so no thumbnail should read as "active").
        bool showActive = _previewDeckId == _controller.LiveDeckId && !_controller.Blackout;
        var idle = (Brush)new BrushConverter().ConvertFrom("#333845")!;
        var activeGreen = (Brush)new BrushConverter().ConvertFrom("#4CAF7D")!; // gentle green
        foreach (var item in ThumbGrid.Items)
        {
            if (item is Border b && b.Tag is SlideRef sref)
            {
                b.BorderBrush = (showActive && sref.Index == _controller.LiveSlideIndex)
                    ? activeGreen
                    : idle;
            }
        }
    }

    private void RefreshBlackoutButton()
    {
        // Toolbar icon button: brighten to red while blacked out, muted otherwise.
        BlackoutToolBtn.Foreground = _controller.Blackout
            ? Brushes.Red
            : (Brush)new BrushConverter().ConvertFrom("#FF6B6B")!;
    }

    // --- transport + buttons --------------------------------------------

    private void Next_Click(object sender, RoutedEventArgs e) => _controller.Next();
    private void Prev_Click(object sender, RoutedEventArgs e) => _controller.Prev();
    private void Blackout_Click(object sender, RoutedEventArgs e) => _controller.Blackout_On();

    private void OpenOutput_Click(object sender, RoutedEventArgs e)
    {
        // Toggle: if the output is open, close it; otherwise open it.
        if (_output is { IsLoaded: true })
        {
            _output.Close();
            return;
        }
        OpenOutputWindow();
    }

    private void OpenOutputWindow()
    {
        _output = new OutputWindow(_controller);
        _output.Closed += (_, _) =>
        {
            _output = null;
            OutputToolBtn.Foreground = (Brush)new BrushConverter().ConvertFrom("#C9CDD6")!;
            // A user-initiated close means "stay closed next launch". A close
            // during app shutdown is left as-is so it reopens next time.
            if (!_shuttingDown && _ui.OutputOpen) { _ui.OutputOpen = false; _ui.Save(); }
        };
        // Place on the target screen BEFORE showing, so the composition-hosted
        // WebView never initializes during a cross-monitor move/fullscreen
        // (which crashes WebView2 visual hosting). The window picks its target
        // size/position first; the WebView initializes after it's shown + sized.
        _output.PrepareOnScreen(this, _ui.OutputScreenDeviceName);
        _output.Show();
        OutputToolBtn.Foreground = (Brush)new BrushConverter().ConvertFrom("#4CAF7D")!; // green = live output
        if (!_ui.OutputOpen) { _ui.OutputOpen = true; _ui.Save(); }
    }

    // Build the "which display" menu each time it opens, so it reflects the
    // monitors currently connected.
    private void OutputBtn_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var menu = OutputDisplayMenu;
        menu.Items.Clear();
        menu.Items.Add(new MenuItem { Header = "Output display", IsEnabled = false });
        menu.Items.Add(new Separator());

        var saved = _ui.OutputScreenDeviceName;

        var auto = new MenuItem
        {
            Header = "Automatic  (screen opposite operator)",
            IsCheckable = true,
            IsChecked = string.IsNullOrEmpty(saved),
        };
        auto.Click += (_, _) => SetOutputDisplay(null);
        menu.Items.Add(auto);
        menu.Items.Add(new Separator());

        var screens = System.Windows.Forms.Screen.AllScreens;
        for (int i = 0; i < screens.Length; i++)
        {
            var s = screens[i];
            var b = s.Bounds;
            var dn = s.DeviceName;   // capture for the closure
            var mi = new MenuItem
            {
                Header = $"Display {i + 1}   ·   {b.Width}×{b.Height}{(s.Primary ? "   (Primary)" : "")}",
                IsCheckable = true,
                IsChecked = dn == saved,
            };
            mi.Click += (_, _) => SetOutputDisplay(dn);
            menu.Items.Add(mi);
        }
    }

    // Remember the chosen output display; if the output is already open, move it
    // by closing and reopening on the new screen (moving a composition-hosted
    // WebView2 across monitors live can crash it, so we re-create instead).
    private void SetOutputDisplay(string? deviceName)
    {
        _ui.OutputScreenDeviceName = deviceName;
        _ui.Save();
        if (_output is { IsLoaded: true })
        {
            _output.Close();   // Closed handler nulls _output
            Dispatcher.BeginInvoke(new Action(OpenOutputWindow),
                                   System.Windows.Threading.DispatcherPriority.Background);
        }
    }

    // --- keyboard --------------------------------------------------------

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        // Don't hijack keys while editing a slide label (or any text box).
        if (Keyboard.FocusedElement is TextBox) return;

        // File shortcuts: Ctrl+O opens a show, Ctrl+R reloads the current one.
        if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            if (e.Key == Key.O) { OpenShow_Click(this, new RoutedEventArgs()); e.Handled = true; return; }
            if (e.Key == Key.R) { ReloadLibrary_Click(this, new RoutedEventArgs()); e.Handled = true; return; }
            if (e.Key == Key.W) { CloseShow_Click(this, new RoutedEventArgs()); e.Handled = true; return; }
        }

        // EDIT MODE: Delete removes the current selection.
        if (_editMode && (e.Key == Key.Delete || e.Key == Key.Back) && _selection.Count > 0)
        {
            var deck = _library.FindDeck(_previewDeckId);
            if (deck is not null)
            {
                // Anchor on any selected index; DeleteSlides operates on the whole selection.
                DeleteSlides(deck, _selection.First());
                e.Handled = true;
            }
            return;
        }

        switch (e.Key)
        {
            case Key.Right:
            case Key.Space:
                _controller.Next(); e.Handled = true; break;
            case Key.Left:
                _controller.Prev(); e.Handled = true; break;
            case Key.B:
                _controller.Blackout_On(); e.Handled = true; break;
            default:
                // Number keys cue within the previewed deck.
                int? n = e.Key switch
                {
                    >= Key.D1 and <= Key.D9 => e.Key - Key.D1,
                    Key.D0 => 9,
                    >= Key.NumPad1 and <= Key.NumPad9 => e.Key - Key.NumPad1,
                    Key.NumPad0 => 9,
                    _ => null
                };
                if (n is int idx)
                {
                    var deck = _library.FindDeck(_previewDeckId);
                    if (deck is not null && idx < deck.Slides.Count)
                    {
                        _controller.Cue(deck.Id, idx);
                        e.Handled = true;
                    }
                }
                break;
        }
    }

    private readonly record struct SlideRef(string DeckId, int Index);
}
