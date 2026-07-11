using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using Microsoft.Web.WebView2.Wpf;
using ShowApp.Models;
using ShowApp.Services;
using Image = System.Windows.Controls.Image;

namespace ShowApp;

/// <summary>
/// Audience output window. A pure follower of ShowController's LIVE state.
///
/// Transitions are DIP-TO-BLACK: WebView2 renders on a native airspace surface
/// that WPF opacity can't smoothly blend, so instead of cross-fading two web
/// surfaces (which flickers) we fade a black overlay IN over the current slide,
/// swap the slide underneath while fully covered, then fade the overlay OUT.
/// One render layer suffices; no two surfaces ever blend, so no flicker.
///
/// Never throws to a white screen — a bad slide degrades to black.
/// </summary>
public partial class OutputWindow : Window
{
    private readonly ShowController _controller;
    private readonly LoadedLibrary _library;

    public OutputWindow(ShowController controller)
    {
        InitializeComponent();
        _controller = controller;
        _library = controller.Library;

        // Output is live to the audience: keep the display awake (no lock/sleep)
        // and silence Windows notification toasts until this window closes.
        PresentationGuard.Enable();

        // Set the WebView's default background to BLACK before it initializes,
        // so it never paints its default white frame (the open-flash).
        SlideWeb.DefaultBackgroundColor = System.Drawing.Color.Black;

        _controller.LiveChanged += OnLiveChanged;
        _controller.BlackoutChanged += OnBlackoutChanged;
        _controller.CountdownChanged += OnCountdownChanged;
        _controller.VideoTogglePlayRequested += OnVideoTogglePlay;
        _controller.VideoRestartRequested += OnVideoRestart;
        _controller.VideoSeekRequested += OnVideoSeek;
        _controller.VideoSetLoopRequested += OnVideoSetLoop;

        // Report video position to the controller ~4x/sec for the operator's
        // scrub bar and time readout.
        _videoPosTimer.Interval = TimeSpan.FromMilliseconds(250);
        _videoPosTimer.Tick += (_, _) => ReportVideoPosition();
        _videoPosTimer.Start();

        // Maximize to fill the target monitor as soon as the HWND exists, BEFORE
        // the first paint, so the window never flashes small-then-large. Also
        // mark it a tool window so it stays out of the taskbar AND Alt-Tab
        // (ProPresenter-style), which needs the HWND to exist.
        SourceInitialized += (_, _) => { ApplyToolWindowStyle(); MaximizeToTarget(); };

        // Initialize the WebView AFTER the window is fully shown + sized
        // (ContentRendered) — the composition-hosted control must not initialize
        // at zero size.
        ContentRendered += async (_, _) =>
        {
            if (_initialized) return;
            _initialized = true;
            try
            {
                // Isolated environment so the composition-hosted output WebView
                // never shares a user-data folder with the preview/capture ones
                // (mixing composition + windowed on one env -> heap corruption).
                var env = await WebViewEnv.CreateAsync("output");
                await SlideWeb.EnsureCoreWebView2Async(env);
                WebViewEnv.MapContentRoot(SlideWeb.CoreWebView2, _library.ContentRoot);
                // (DefaultBackgroundColor is set on the WPF control in the ctor,
                //  before init, so the white default frame never paints.)
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[output] WebView init failed: {ex}");
            }

            // Render whatever is already live (recovery on open) with no fade.
            await RenderLiveAsync(initial: true);
            ApplyBlackout(_controller.Blackout);
            OnCountdownChanged();

            // Pre-build every deck's combined doc into the local cache in the
            // background so the first switch to each deck is warm (no Drive read
            // or rebuild on the hot path).
            _ = WarmAllDeckDocsAsync();
        };

        Closed += (_, _) =>
        {
            PresentationGuard.Disable();   // restore sleep/lock + notifications
            _videoPosTimer.Stop();
            _controller.LiveChanged -= OnLiveChanged;
            _controller.BlackoutChanged -= OnBlackoutChanged;
            _controller.CountdownChanged -= OnCountdownChanged;
            _controller.VideoTogglePlayRequested -= OnVideoTogglePlay;
            _controller.VideoRestartRequested -= OnVideoRestart;
            _controller.VideoSeekRequested -= OnVideoSeek;
            _controller.VideoSetLoopRequested -= OnVideoSetLoop;
        };
    }

    // --- video transport (output is the source of truth) ----------------

    private readonly System.Windows.Threading.DispatcherTimer _videoPosTimer = new();
    private bool _videoPlaying;
    private bool _videoLoop = true;

    // Find the currently-visible video element (whichever layer holds it).
    private MediaElement? ActiveVideo =>
        SlideVideo.Visibility == Visibility.Visible && SlideVideo.Source is not null ? SlideVideo : null;

    private void OnVideoTogglePlay()
    {
        var v = ActiveVideo; if (v is null) return;
        if (_videoPlaying) { v.Pause(); _videoPlaying = false; }
        else { v.Play(); _videoPlaying = true; }
    }

    private void OnVideoRestart()
    {
        var v = ActiveVideo; if (v is null) return;
        v.Position = TimeSpan.Zero; v.Play(); _videoPlaying = true;
    }

    private void OnVideoSeek(double fraction)
    {
        var v = ActiveVideo; if (v is null) return;
        if (v.NaturalDuration.HasTimeSpan)
            v.Position = TimeSpan.FromSeconds(fraction * v.NaturalDuration.TimeSpan.TotalSeconds);
    }

    private void OnVideoSetLoop(bool loop) => _videoLoop = loop;

    private void ReportVideoPosition()
    {
        var v = ActiveVideo;
        if (v is null || !v.NaturalDuration.HasTimeSpan)
        {
            _controller.ReportVideoPosition(TimeSpan.Zero, TimeSpan.Zero, false);
            return;
        }
        _controller.ReportVideoPosition(v.Position, v.NaturalDuration.TimeSpan, _videoPlaying);
    }

    private void OnCountdownChanged()
    {
        if (_controller.CountdownActive)
        {
            CountdownText.Text = $"{_controller.CountdownMessage}  {_controller.CountdownText}";
            PositionCountdownOverlay(_controller.CountdownPosition);
            CountdownBox.Visibility = Visibility.Visible;
        }
        else
        {
            CountdownBox.Visibility = Visibility.Collapsed;
        }
    }

    // Place the countdown overlay per "vertical-horizontal" (e.g. "bottom-center").
    private void PositionCountdownOverlay(string position)
    {
        var parts = (position ?? "bottom-center").Split('-');
        string v = parts.Length > 0 ? parts[0] : "bottom";
        string h = parts.Length > 1 ? parts[1] : "center";
        // "center" alone means center-center.
        if (parts.Length == 1 && v == "center") h = "center";

        CountdownBox.VerticalAlignment = v switch
        {
            "top" => VerticalAlignment.Top,
            "center" => VerticalAlignment.Center,
            _ => VerticalAlignment.Bottom
        };
        CountdownBox.HorizontalAlignment = h switch
        {
            "left" => HorizontalAlignment.Left,
            "right" => HorizontalAlignment.Right,
            _ => HorizontalAlignment.Center
        };
        // Margin gives edge breathing room; lighter when centered vertically.
        double top = v == "top" ? 30 : 0;
        double bottom = v == "bottom" ? 80 : 0;
        double side = 60;
        CountdownBox.Margin = new Thickness(side, top, side, bottom);
    }

    // Serialize renders so overlapping cues can't fight. A render in progress
    // sets _rendering; newer cues set _renderPending and are coalesced to the
    // latest LIVE state when the current render finishes.
    private bool _rendering;
    private bool _renderPending;
    private bool _initialized;   // WebView init runs once, on ContentRendered

    private async void OnLiveChanged()
    {
        if (_rendering) { _renderPending = true; return; }

        _rendering = true;
        try
        {
            do
            {
                _renderPending = false;
                await RenderLiveAsync(initial: false);
            }
            while (_renderPending);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[output] render error: {ex}");
        }
        finally
        {
            _rendering = false;
        }
    }

    private void OnBlackoutChanged(bool on) => ApplyBlackout(on);

    // --- rendering (snapshot crossfade) ---------------------------------

    private async Task RenderLiveAsync(bool initial)
    {
        // SIMPLE + BULLETPROOF: just swap to the live slide. No transition
        // gymnastics that can strand the output in a hidden/black state.
        // (A working crossfade can be layered back on later, but showing the
        // correct slide reliably is the non-negotiable core.)
        //
        // Defensive guarantee: whatever happens, the live layer ends up visible
        // and the leftover transition snapshots are cleared.
        try
        {
            await SwapSlideAsync(_controller.LiveSlide);
        }
        finally
        {
            SlideLayer.Visibility = Visibility.Visible;
            OldSnapshot.Visibility = Visibility.Collapsed;
            OldSnapshot.Source = null;
            NewSnapshot.Visibility = Visibility.Collapsed;
            NewSnapshot.Source = null;
        }
    }

    /// <summary>
    /// Capture the current live slide (WebView via CapturePreview, or image/video
    /// via RenderTargetBitmap) into the given target Image as a frozen bitmap.
    /// On failure the target is cleared (transition degrades to a cut).
    /// </summary>
    private async Task CaptureToImageAsync(Image target)
    {
        try
        {
            if (_webActive && SlideWeb.CoreWebView2 is not null)
            {
                using var ms = new System.IO.MemoryStream();
                await SlideWeb.CoreWebView2.CapturePreviewAsync(
                    Microsoft.Web.WebView2.Core.CoreWebView2CapturePreviewImageFormat.Png, ms);
                ms.Position = 0;
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();
                target.Source = bmp;
                return;
            }

            if (SlideLayer.ActualWidth > 0 && SlideLayer.ActualHeight > 0)
            {
                var rtb = new RenderTargetBitmap(
                    Math.Max(1, (int)SlideLayer.ActualWidth),
                    Math.Max(1, (int)SlideLayer.ActualHeight),
                    96, 96, PixelFormats.Pbgra32);
                rtb.Render(SlideLayer);
                rtb.Freeze();
                target.Source = rtb;
                return;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[output] capture failed: {ex.Message}");
        }
        target.Source = null;
    }

    /// <summary>Swap the single render layer to show the given slide.</summary>
    private async Task SwapSlideAsync(Slide? slide)
    {
        // Hide the image/video overlays and stop media. The composition WebView
        // is NEVER collapsed (that detaches its capture surface -> blank); for
        // non-HTML slides we blank it and cover it with the image/video on top.
        SlideImage.Visibility = Visibility.Collapsed;
        SlideVideo.Stop();
        SlideVideo.Source = null;
        SlideVideo.Visibility = Visibility.Collapsed;
        _webActive = false;

        if (slide is null)
        {
            await BlankWebAsync();  // nothing live -> WebView shows black
            return;
        }

        switch (slide.TypeEnum)
        {
            case SlideType.Image: await HideHtmlAsync(); RenderImage(slide); break;
            case SlideType.Video: await HideHtmlAsync(); RenderVideo(slide); break;
            case SlideType.Html: await RenderHtmlAsync(slide); break;
        }
    }

    // Hide any HTML behind an image/video slide WITHOUT tearing down a loaded
    // combined document: if one is loaded, just dbShow(-1) (hides all slides,
    // shows black body) so returning to an HTML slide stays instant. Otherwise
    // blank the WebView the old way.
    private async Task HideHtmlAsync()
    {
        if (_loadedDocDeckId is not null && SlideWeb.CoreWebView2 is not null)
        {
            try { await SlideWeb.CoreWebView2.ExecuteScriptAsync("dbShow(-1)"); return; }
            catch { /* fall through to blank */ }
        }
        await BlankWebAsync();
    }

    // Navigate the (always-visible) WebView to a black page so image/video slides
    // sit on a black background, and no stale HTML shows through.
    private async Task BlankWebAsync()
    {
        try
        {
            await SlideWeb.EnsureCoreWebView2Async();
            SlideWeb.CoreWebView2.NavigateToString(
                "<html><body style='margin:0;background:#000'></body></html>");
            _loadedDocDeckId = null;
        }
        catch { }
    }

    private void RenderImage(Slide slide)
    {
        if (slide.Src is null) return;
        var path = _library.ResolvePath(slide.Src);
        if (!File.Exists(path)) return; // graceful: hold black
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.UriSource = new Uri(path);
        bmp.EndInit();
        SlideImage.Source = bmp;
        SlideImage.Visibility = Visibility.Visible;
    }

    private void RenderVideo(Slide slide)
    {
        if (slide.Src is null) return;
        var path = _library.ResolvePath(slide.Src);
        if (!File.Exists(path)) return; // graceful
        _videoLoop = slide.Video?.Mode != "once-hold"; // initial loop from slide config
        SlideVideo.IsMuted = !(slide.Video?.Audio ?? false);
        SlideVideo.Source = new Uri(path);
        SlideVideo.Visibility = Visibility.Visible;
        SlideVideo.Position = TimeSpan.Zero; // restart from 0 on slide enter
        SlideVideo.Play();
        _videoPlaying = true;
        SlideVideo.MediaEnded -= LoopHandler;
        SlideVideo.MediaEnded += LoopHandler;

        // Loop honors the LIVE toggle (_videoLoop), which the operator can change.
        void LoopHandler(object? s, RoutedEventArgs e)
        {
            if (_videoLoop)
            {
                SlideVideo.Position = TimeSpan.Zero;
                SlideVideo.Play();
            }
            else
            {
                _videoPlaying = false; // play-once: hold last frame
            }
        }
    }

    private bool _webActive;

    private bool _fadeScriptInstalled;

    // --- combined-document cache (instant switching) ---------------------
    // The WebView holds ONE document with all of the current deck's HTML slides;
    // switching to another slide in the SAME deck is a dbShow(i) JS call (instant)
    // instead of a full navigation. _loadedDocDeckId is the deck currently loaded
    // into SlideWeb; null means the combined doc isn't loaded (or fell back to
    // per-nav). _combinedDocFailedDecks remembers decks whose slides couldn't be
    // combined so we don't retry the build every cue.
    private string? _loadedDocDeckId;
    private string? _loadedDocSig;                 // signature of the doc currently loaded
    private readonly HashSet<string> _combinedDocFailedDecks = new();
    // Signature of the doc last written to the local cache for each deck, so a
    // switch can reuse the cached file instead of rebuilding + rewriting it.
    private readonly Dictionary<string, string> _deckDocSigCache = new();
    private readonly object _deckCacheLock = new();   // guards both dictionaries above
    private int _warmGeneration;                      // bumped on reload to abandon stale warms

    private bool IsDeckCombineFailed(string id)
    { lock (_deckCacheLock) return _combinedDocFailedDecks.Contains(id); }
    private void MarkDeckCombineFailed(string id)
    { lock (_deckCacheLock) _combinedDocFailedDecks.Add(id); }

    private static string Sanitize(string s)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
        return s;
    }

    /// <summary>Invalidate the loaded combined doc (e.g. after a deck edit/reload)
    /// so the next cue rebuilds it.</summary>
    public void InvalidateCombinedDoc(string? deckId = null)
    {
        if (deckId is null || deckId == _loadedDocDeckId) { _loadedDocDeckId = null; _loadedDocSig = null; }
        lock (_deckCacheLock)
        {
            if (deckId is null) { _deckDocSigCache.Clear(); _combinedDocFailedDecks.Clear(); }
            else { _deckDocSigCache.Remove(deckId); _combinedDocFailedDecks.Remove(deckId); }
        }
        // Rebuild the local cache in the background so the next switch stays warm.
        if (_initialized) _ = WarmAllDeckDocsAsync();
    }

    private async Task RenderHtmlAsync(Slide slide)
    {
        if (slide.Src is null) return;
        var path = _library.ResolvePath(slide.Src);
        if (!File.Exists(path)) return; // graceful
        await SlideWeb.EnsureCoreWebView2Async();

        var deck = _controller.LiveDeck;
        int index = _controller.LiveSlideIndex;

        // Fast path: try the combined per-deck document. If the deck's HTML slides
        // can be stitched into one doc, we load it ONCE per deck and thereafter
        // switch slides with an instant dbShow(i) call — no re-parse of the font
        // head, no re-decode of the crest. Matches the standalone deck's speed.
        if (deck is not null && !IsDeckCombineFailed(deck.Id)
            && await TryShowFromCombinedDocAsync(deck, index))
        {
            _webActive = true;
            return;
        }

        // Fallback: per-navigation load (unrecognized slide structure, etc.).
        await EnsureFadeScriptAsync();

        var tcs = new TaskCompletionSource<bool>();
        void OnNav(object? s, Microsoft.Web.WebView2.Core.CoreWebView2NavigationCompletedEventArgs e)
        {
            SlideWeb.CoreWebView2.NavigationCompleted -= OnNav;
            tcs.TrySetResult(true);
        }
        SlideWeb.CoreWebView2.NavigationCompleted += OnNav;
        SlideWeb.CoreWebView2.Navigate(_library.ResolveUrl(slide.Src));

        var done = await Task.WhenAny(tcs.Task, Task.Delay(2500));
        if (done != tcs.Task) SlideWeb.CoreWebView2.NavigationCompleted -= OnNav;
        _loadedDocDeckId = null;   // a raw slide is loaded, not a combined doc

        // WebView is always visible (composition mode); just mark HTML active.
        _webActive = true;
    }

    /// <summary>
    /// Show slide <paramref name="index"/> of <paramref name="deck"/> via the
    /// combined per-deck document. Loads the document once when the deck changes
    /// (or was invalidated), then switches with an instant dbShow(i) call.
    /// Returns false if the deck can't be combined (caller falls back to nav).
    /// </summary>
    private async Task<bool> TryShowFromCombinedDocAsync(Deck deck, int index)
    {
        var sig = DeckDocSignature(deck);

        // Already loaded and unchanged — instant switch.
        if (_loadedDocDeckId == deck.Id && _loadedDocSig == sig)
        {
            await SlideWeb.CoreWebView2.ExecuteScriptAsync($"dbShow({index})");
            return true;
        }

        string fileName = DeckDocFileName(deck);
        string cachePath = Path.Combine(_library.ContentRoot, fileName);

        bool cachedValid;
        lock (_deckCacheLock)
            cachedValid = _deckDocSigCache.TryGetValue(deck.Id, out var cs) && cs == sig;

        if (!(cachedValid && File.Exists(cachePath)))
        {
            // (Re)build the doc. Null => no combinable slide in this deck; mark it
            // so we don't retry every cue and let the caller fall back to per-nav.
            bool built;
            try { built = BuildDeckDocToCache(deck, sig) is not null; }
            catch { built = false; }
            if (!built) { MarkDeckCombineFailed(deck.Id); return false; }
        }

        // Navigate via the content-root host (show.local) — the SAME origin the
        // slides' /media images live on, so those images load. (Serving the doc
        // from a separate host made /media cross-origin and it silently failed on
        // the output while the preview, which loads slides directly, was fine.)
        var tcs = new TaskCompletionSource<bool>();
        void OnNav(object? s, Microsoft.Web.WebView2.Core.CoreWebView2NavigationCompletedEventArgs e)
        {
            SlideWeb.CoreWebView2.NavigationCompleted -= OnNav;
            tcs.TrySetResult(true);
        }
        SlideWeb.CoreWebView2.NavigationCompleted += OnNav;
        SlideWeb.CoreWebView2.Navigate(WebViewEnv.BaseUrl + fileName);

        var done = await Task.WhenAny(tcs.Task, Task.Delay(4000));
        if (done != tcs.Task) SlideWeb.CoreWebView2.NavigationCompleted -= OnNav;

        _loadedDocDeckId = deck.Id;
        _loadedDocSig = sig;
        await SlideWeb.CoreWebView2.ExecuteScriptAsync($"dbShow({index})");
        return true;
    }

    private static string DeckDocFileName(Deck deck) => "__deckdoc-" + Sanitize(deck.Id) + ".html";

    // A change-detection signature for a deck's combined doc: fade time + each
    // slide's id/type/src and file SIZE, in order. Size (not mtime) so Google
    // Drive re-syncing files — which rewrites mtimes but not contents — doesn't
    // trigger a needless rebuild on every switch.
    private string DeckDocSignature(Deck deck)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(_fadeInMs).Append(';');
        foreach (var s in deck.Slides)
        {
            sb.Append(s.Id).Append('|').Append(s.Type).Append('|').Append(s.Src).Append('|');
            long len = 0;
            try
            {
                if (s.Src is not null)
                {
                    var p = _library.ResolvePath(s.Src);
                    if (File.Exists(p)) len = new FileInfo(p).Length;
                }
            }
            catch { /* unresolved -> len 0 */ }
            sb.Append(len).Append(';');
        }
        return sb.ToString();
    }

    // Build a deck's combined doc and write it to the content root (served from
    // show.local, same origin as /media); record its signature. Returns the file
    // name, or null if the deck has no combinable slide. Safe off the UI thread.
    private string? BuildDeckDocToCache(Deck deck, string sig)
    {
        var doc = DeckDocument.Build(deck, _library.ResolvePath, _fadeInMs);
        if (doc is null) return null;
        var fileName = DeckDocFileName(deck);
        File.WriteAllText(Path.Combine(_library.ContentRoot, fileName), doc);
        lock (_deckCacheLock) _deckDocSigCache[deck.Id] = sig;
        return fileName;
    }

    // Pre-build every deck's combined doc into the local cache in the background,
    // so the first switch to each deck is warm. Best-effort; failures just mean
    // that deck builds lazily on first cue. A newer call (after reload) bumps the
    // generation so this one abandons.
    private async Task WarmAllDeckDocsAsync()
    {
        int gen = ++_warmGeneration;
        var decks = _library.Decks.ToList();
        await Task.Run(() =>
        {
            foreach (var deck in decks)
            {
                if (gen != _warmGeneration) return;          // library changed — abandon
                if (IsDeckCombineFailed(deck.Id)) continue;
                try
                {
                    var sig = DeckDocSignature(deck);
                    bool have;
                    lock (_deckCacheLock)
                        have = _deckDocSigCache.TryGetValue(deck.Id, out var cs) && cs == sig;
                    if (have && File.Exists(Path.Combine(_library.ContentRoot, DeckDocFileName(deck))))
                        continue;
                    if (BuildDeckDocToCache(deck, sig) is null)
                        MarkDeckCombineFailed(deck.Id);
                }
                catch { /* best-effort warm */ }
            }
        });
    }

    /// <summary>
    /// Install a document-creation script that adds a black overlay and fades it
    /// out, giving every HTML slide a fade-in-from-black. Installed once; it runs
    /// automatically on every subsequent navigation (incl. replays).
    /// </summary>
    private async Task EnsureFadeScriptAsync()
    {
        if (_fadeScriptInstalled) return;
        await SlideWeb.EnsureCoreWebView2Async();

        // Runs at document creation (before the page's own scripts paint). Adds
        // an opaque black cover pinned over everything, then fades it out.
        //
        // SMOOTHNESS: promote the cover to its own GPU compositor layer
        // (will-change + translateZ) so its opacity animates off the main thread
        // even while the slide's entrance animation runs, and drive the fade
        // with the Web Animations API (compositor-friendly). Start the fade
        // after the page's first paint settles (load + 2 frames).
        //
        // NOTE: an earlier attempt to PAUSE the slide's own animations until the
        // fade finished (to fully de-contend) broke slide rendering — pausing
        // their fill:both animations at t=0 froze elements at invisible start
        // states. So we let the entrance animation play during the fade; the
        // compositor-layer promotion is what keeps the fade itself smooth.
        string script = $@"
(function() {{
  var FADE_MS = {_fadeInMs};
  function addCover() {{
    if (document.getElementById('__showFade')) return;
    var c = document.createElement('div');
    c.id = '__showFade';
    c.style.cssText =
      'position:fixed;inset:0;background:#000;z-index:2147483647;' +
      'pointer-events:none;opacity:1;' +
      'will-change:opacity;transform:translateZ(0);backface-visibility:hidden;';
    (document.documentElement || document.body || document).appendChild(c);

    function startFade() {{
      requestAnimationFrame(function() {{ requestAnimationFrame(function() {{
        var anim = c.animate(
          [{{ opacity: 1 }}, {{ opacity: 0 }}],
          {{ duration: FADE_MS, easing: 'ease', fill: 'forwards' }});
        anim.onfinish = function() {{ if (c && c.parentNode) c.parentNode.removeChild(c); }};
      }}); }});
    }}

    if (document.readyState === 'complete') startFade();
    else window.addEventListener('load', startFade, {{ once: true }});
  }}
  if (document.documentElement) addCover();
  else document.addEventListener('readystatechange', addCover, {{ once: true }});
}})();";

        await SlideWeb.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(script);
        _fadeScriptInstalled = true;
    }

    // Fade-in duration for HTML slides (from black). Tunable.
    private int _fadeInMs = 700;

    // --- fade helper -----------------------------------------------------

    private Task FadeElementAsync(UIElement element, double to, int ms)
    {
        var tcs = new TaskCompletionSource<bool>();
        if (ms <= 0)
        {
            element.BeginAnimation(OpacityProperty, null);
            element.Opacity = to;
            tcs.SetResult(true);
            return tcs.Task;
        }
        var anim = new DoubleAnimation(element.Opacity, to, new Duration(TimeSpan.FromMilliseconds(ms)));
        anim.Completed += (_, _) =>
        {
            element.BeginAnimation(OpacityProperty, null); // release animation, keep value
            element.Opacity = to;
            tcs.TrySetResult(true);
        };
        element.BeginAnimation(OpacityProperty, anim);
        return tcs.Task;
    }

    // --- blackout (instant panic cover) ---------------------------------

    private void ApplyBlackout(bool on)
    {
        // Composition hosting lets the WPF blackout rectangle cover the WebView
        // directly — no airspace hack needed. Just toggle the overlay.
        BlackoutOverlay.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
    }

    // --- placement + fullscreen -----------------------------------------

    /// <summary>
    /// Position this window fullscreen on the chosen monitor BEFORE it's shown.
    /// If <paramref name="preferredDeviceName"/> names a currently-connected
    /// display, that one is used; otherwise (null, or unplugged) it falls back to
    /// the screen OPPOSITE the operator, then any non-primary, then primary.
    ///
    /// Done pre-Show so the composition-hosted WebView never initializes during a
    /// cross-monitor move (which crashes visual hosting). Uses borderless
    /// full-bounds rather than WindowState.Maximized to avoid a post-init change.
    /// </summary>
    public void PrepareOnScreen(Window operatorWindow, string? preferredDeviceName)
    {
        var screens = System.Windows.Forms.Screen.AllScreens;

        System.Windows.Forms.Screen? target = null;
        if (!string.IsNullOrEmpty(preferredDeviceName))
            target = Array.Find(screens, s => s.DeviceName == preferredDeviceName);

        if (target is null)
        {
            var opScreen = ScreenForWindow(operatorWindow);
            target =
                Array.Find(screens, s => !s.Equals(opScreen))
                ?? Array.Find(screens, s => !s.Primary)
                ?? System.Windows.Forms.Screen.PrimaryScreen!;
        }

        _targetScreen = target;
        var wa = target.Bounds;

        WindowStartupLocation = WindowStartupLocation.Manual;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;

        // Screen.Bounds is in DEVICE pixels, but WPF Left/Top/Width/Height are in
        // DIPs. At non-100% DPI, using device px directly oversizes the window.
        // Strategy: place the top-left near the target screen (device px is fine
        // for a rough position since a maximize snaps to the screen), then let
        // WindowState.Maximized fill the monitor correctly at any DPI.
        WindowState = WindowState.Normal;
        Left = wa.Left + 20;   // a point clearly inside the target screen
        Top = wa.Top + 20;
        Width = 400;           // small; Maximized will override
        Height = 300;
        Topmost = true;
    }

    private System.Windows.Forms.Screen? _targetScreen;

    /// <summary>Maximize onto the target screen. Called after the window is shown
    /// so DPI/handle are established (avoids the composition-init race).</summary>
    private void MaximizeToTarget()
    {
        // Ensure we're on the target screen, then maximize (DPI-correct fill).
        if (_targetScreen is not null)
        {
            var wa = _targetScreen.Bounds;
            Left = wa.Left + 20;
            Top = wa.Top + 20;
        }
        WindowState = WindowState.Maximized;
        Topmost = true;
        Activate();
    }

    private static System.Windows.Forms.Screen ScreenForWindow(Window w)
    {
        var helper = new System.Windows.Interop.WindowInteropHelper(w);
        return System.Windows.Forms.Screen.FromHandle(helper.Handle);
    }

    // --- taskbar / Alt-Tab hiding (tool window) -------------------------

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;   // no taskbar / Alt-Tab entry
    private const int WS_EX_APPWINDOW = 0x00040000;    // force-shown; we clear it

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    /// <summary>Mark the output a tool window so it never appears in the taskbar
    /// or Alt-Tab (like ProPresenter's output). Cosmetic — failures are ignored.</summary>
    private void ApplyToolWindowStyle()
    {
        try
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
            SetWindowLong(hwnd, GWL_EXSTYLE, (ex | WS_EX_TOOLWINDOW) & ~WS_EX_APPWINDOW);
        }
        catch { /* cosmetic; ignore */ }
    }

    protected override void OnKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Escape)
        {
            Close();
            e.Handled = true;
        }
        base.OnKeyDown(e);
    }
}
