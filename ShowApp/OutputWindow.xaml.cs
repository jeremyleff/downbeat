using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using Microsoft.Web.WebView2.Core;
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
            using (PerfLog.Time("output: WebView2 init (EnsureCoreWebView2 + map host)"))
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

                // Capture the ONE output environment so every per-deck preload
                // surface can share it (invariant: all surfaces on one env — never
                // create a second, which risks heap corruption; see WebViewEnv).
                _outputEnv = SlideWeb.CoreWebView2.Environment;
                Panel.SetZIndex(SlideWeb, ZFront);   // SlideWeb starts as the visible surface
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[output] WebView init failed: {ex}");
                PerfLog.Mark($"output: ⚠ WebView init failed: {ex.Message}");
            }

            // Render whatever is already live (recovery on open) with no fade.
            using (PerfLog.Time("output: initial render on open"))
                await RenderLiveAsync(initial: true);
            ApplyBlackout(_controller.Blackout);
            OnCountdownChanged();

            // Preload every combinable deck onto its own surface in the background,
            // AFTER the first render so it never contends with the initial cue.
            // Best-effort + serialized; abandons if the library is swapped. When
            // multi-surface is OFF (the safety fallback) we DON'T pre-warm: the nav
            // path reads a different file (__deckdoc-nav-*), so a WarmAllDeckDocsAsync
            // pass would build the wrong file — the nav path just builds lazily on the
            // first cue to each deck, exactly as it did before preloading existed.
            if (_useMultiSurface && _outputEnv is not null)
                _ = WarmAllSurfacesAsync(_warmGeneration);
        };

        Closed += (_, _) =>
        {
            PresentationGuard.Disable();   // restore sleep/lock + notifications
            _videoPosTimer.Stop();

            // Dispose every preloaded surface (each owns a CoreWebView2 + process).
            // Bump the generation first so any in-flight warm bails before touching
            // freed controls.
            _warmGeneration++;
            foreach (var surf in _surfaces.Values)
            {
                try { WebSurfaceHost.Children.Remove(surf.View); surf.View.Dispose(); } catch { }
            }
            _surfaces.Clear();
            _activeSurfaceDeckId = null;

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
        if (_rendering) { _renderPending = true; PerfLog.Mark("output: OnLiveChanged coalesced (render in progress)"); return; }

        var live = _controller.LiveSlide;
        PerfLog.Mark($"output: OnLiveChanged deck={_controller.LiveDeckId} idx={_controller.LiveSlideIndex} type={live?.Type ?? "(none)"}");
        _rendering = true;
        using var _span = PerfLog.Time("output: full render (LiveChanged→visible)");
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
            case SlideType.Image:
                using (PerfLog.Time("output: render image"))
                { await HideHtmlAsync(); RenderImage(slide); }
                break;
            case SlideType.Video:
                using (PerfLog.Time("output: render video"))
                { await HideHtmlAsync(); RenderVideo(slide); }
                break;
            case SlideType.Html:
                using (PerfLog.Time("output: render html"))
                { await RenderHtmlAsync(slide); }
                break;
        }
    }

    // Hide any HTML behind an image/video slide WITHOUT tearing down a loaded
    // combined document: if one is loaded, just dbShow(-1) (hides all slides,
    // shows black body) so returning to an HTML slide stays instant. Otherwise
    // blank the WebView the old way.
    //
    // Multi-surface: the HTML currently on screen may be on a PRELOADED surface
    // (the active one), not SlideWeb — so target the ACTIVE surface's dbShow(-1).
    private async Task HideHtmlAsync()
    {
        if (_useMultiSurface && _activeSurfaceDeckId is not null
            && _surfaces.TryGetValue(_activeSurfaceDeckId, out var active)
            && active.View.CoreWebView2 is not null)
        {
            try { await active.View.CoreWebView2.ExecuteScriptAsync("dbShow(-1)"); return; }
            catch { /* fall through */ }
        }
        if (_loadedDocDeckId is not null && SlideWeb.CoreWebView2 is not null)
        {
            try { await SlideWeb.CoreWebView2.ExecuteScriptAsync("dbShow(-1)"); return; }
            catch { /* fall through to blank */ }
        }
        await BlankWebAsync();
    }

    // Navigate the (always-visible) WebView to a black page so image/video slides
    // sit on a black background, and no stale HTML shows through. With multi-surface
    // on, whatever preloaded surface was front-most must ALSO go black (dbShow(-1))
    // and be demoted so it stops covering the now-black SlideWeb.
    private async Task BlankWebAsync()
    {
        if (_useMultiSurface && _activeSurfaceDeckId is not null
            && _surfaces.TryGetValue(_activeSurfaceDeckId, out var active)
            && active.View.CoreWebView2 is not null)
        {
            try { await active.View.CoreWebView2.ExecuteScriptAsync("dbShow(-1)"); } catch { }
            Panel.SetZIndex(active.View, ZBack);
            _activeSurfaceDeckId = null;
        }
        try
        {
            await SlideWeb.EnsureCoreWebView2Async();
            if (_useMultiSurface) Panel.SetZIndex(SlideWeb, ZFront);   // black SlideWeb becomes visible surface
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
    // _deckDocSigCache tracks the preload-surface file (__deckdoc-<id>.html);
    // _navDocSigCache tracks the legacy fallback file (__deckdoc-nav-<id>.html) —
    // kept separate so the two paths never write the same file concurrently.
    private readonly Dictionary<string, string> _deckDocSigCache = new();
    private readonly Dictionary<string, string> _navDocSigCache = new();
    private readonly object _deckCacheLock = new();   // guards all dictionaries above
    private int _warmGeneration;                      // bumped on reload to abandon stale warms

    // --- per-deck preloaded surfaces (instant CROSS-deck switching) ------
    //
    // The single-WebView combined-doc path makes SAME-deck slide changes instant
    // (dbShow(i) into one loaded document). CROSS-deck switches still cost a full
    // Navigate() (~2s) because SlideWeb must load the next deck's combined doc. To
    // make cross-deck switching instant too, we preload EACH combinable deck into
    // its OWN WebView2CompositionControl, stack them all in WebSurfaceHost, and
    // switch decks by Z-ORDER — bring the target deck's already-loaded surface to
    // the front — instead of navigating.
    //
    // HARD INVARIANTS (violating any = blank projector or a crash):
    //   * A composition control is NEVER set Visibility.Collapsed (that detaches
    //     its capture surface -> blank). Every surface stays Visibility.Visible;
    //     switching is z-order only. The front-most opaque surface hides the rest.
    //   * ALL surfaces are the SAME type (WebView2CompositionControl) and SHARE the
    //     ONE output environment (SlideWeb's). We never create a second environment
    //     (multi-env on one process risks heap corruption — see WebViewEnv). New
    //     surfaces init with EnsureCoreWebView2Async(env).
    //   * Each surface maps the content root to show.local and navigates its doc
    //     from BaseUrl+fileName, same origin as the media (cross-origin fails
    //     silently — see TryShowFromCombinedDocAsync).
    //   * Surfaces are created + initialized SERIALIZED on the UI thread, only after
    //     the window is shown+sized (init hangs off ContentRendered, same as
    //     SlideWeb). A surface is never re-init'd with a different env; on reload we
    //     RE-NAVIGATE the existing surface, we do not dispose+recreate it.
    //
    // Master switch: when false the whole feature is inert and behavior is EXACTLY
    // the legacy single-WebView navigate path (flip it live if the z-order approach
    // ever misbehaves in front of an audience).
    private bool _useMultiSurface = false;   // off until proven in rehearsal (see Preload Diagnostic)

    // One preloaded surface per combinable deck, keyed by deck id. A deck only gets
    // an entry once its combined doc built AND navigated successfully.
    private sealed class DeckSurface
    {
        public required string DeckId;
        public required WebView2CompositionControl View;
        public bool Ready;          // combined doc navigated; dbShow() is safe
        public string? Signature;   // content signature the doc was built from
    }
    private readonly Dictionary<string, DeckSurface> _surfaces = new();

    // The deck id whose surface is currently front-most among the web surfaces
    // (what the audience sees on an HTML slide). Non-HTML slides draw on the WPF
    // layers ABOVE all surfaces; when we hide HTML for them we target THIS surface.
    private string? _activeSurfaceDeckId;

    // Z-index bands inside SlideLayer. SlideImage/SlideVideo (declared after the
    // host in XAML) already sit above via default child order; these values only
    // order the web surfaces relative to each other and to SlideWeb.
    private const int ZBack = 0;      // idle surfaces + WebSurfaceHost baseline
    private const int ZFront = 10;    // the active preloaded surface
    private const int ZSlideWeb = 5;  // legacy navigator: between idle and active

    // The shared output environment, captured from SlideWeb after its init. All
    // per-deck surfaces reuse THIS — never a freshly created one.
    private CoreWebView2Environment? _outputEnv;

    // Serialize ALL surface creation/init/navigation on the UI thread. Composition
    // controls must not init concurrently, and re-navigation must not race a build.
    private readonly SemaphoreSlim _surfaceGate = new(1, 1);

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
    /// so the next cue rebuilds it. With multi-surface on, also rebuilds + RE-NAVIGATES
    /// the affected preloaded surfaces (never disposed+recreated with a new env) and
    /// drops surfaces for decks that no longer exist.</summary>
    public void InvalidateCombinedDoc(string? deckId = null)
    {
        if (deckId is null || deckId == _loadedDocDeckId) { _loadedDocDeckId = null; _loadedDocSig = null; }
        lock (_deckCacheLock)
        {
            if (deckId is null) { _deckDocSigCache.Clear(); _navDocSigCache.Clear(); _combinedDocFailedDecks.Clear(); }
            else { _deckDocSigCache.Remove(deckId); _navDocSigCache.Remove(deckId); _combinedDocFailedDecks.Remove(deckId); }
        }
        if (!_initialized) return;

        if (_useMultiSurface && _outputEnv is not null)
        {
            // Bump the generation so any in-flight warm/reload for the OLD state
            // abandons, then reconcile surfaces. A full invalidation (deckId == null,
            // e.g. a library swap) prunes vanished decks and re-navigates survivors +
            // warms new decks; a single-deck edit re-navigates just that surface.
            int gen = ++_warmGeneration;
            if (deckId is null) { PruneVanishedSurfaces(); _ = ReloadSurfacesAsync(gen); }
            else _ = ReloadSurfaceAsync(deckId, gen);
        }
        // Multi-surface off: nothing more to do. The nav-cache entries were cleared
        // above, so the next cue to an affected deck rebuilds its nav doc lazily.
    }

    private async Task RenderHtmlAsync(Slide slide)
    {
        if (slide.Src is null) return;
        var path = _library.ResolvePath(slide.Src);
        if (!File.Exists(path)) return; // graceful
        await SlideWeb.EnsureCoreWebView2Async();

        var deck = _controller.LiveDeck;
        int index = _controller.LiveSlideIndex;

        // FASTEST path: a per-deck surface is already preloaded and ready — switch
        // to it by z-order (instant, no Navigate). This is the cross-deck win: the
        // target deck's document is already parsed + painted on its own surface, so
        // bringing it to the front + dbShow(i) shows it immediately. Same-deck slide
        // changes also route here (the active surface stays front-most, just dbShow).
        if (_useMultiSurface && deck is not null && !IsDeckCombineFailed(deck.Id)
            && await ShowFromPreloadedSurfaceAsync(deck, index))
        {
            _webActive = true;
            return;
        }

        // If multi-surface is on but this deck's surface isn't ready yet (still
        // warming, or first cue), kick off building it in the background so the NEXT
        // cross-deck switch to it is instant — while we serve THIS cue via SlideWeb.
        if (_useMultiSurface && deck is not null && !IsDeckCombineFailed(deck.Id)
            && !(_surfaces.TryGetValue(deck.Id, out var s) && s.Ready))
        {
            int warmGen = _warmGeneration;
            _ = EnsureSurfaceAsync(deck, warmGen);
        }

        // Next path: the combined per-deck document on the single SlideWeb. If the
        // deck's HTML slides can be stitched into one doc, we load it ONCE per deck
        // and thereafter switch slides with an instant dbShow(i) call. SlideWeb must
        // be front-most for this to be visible (a preloaded surface may have been in
        // front), so promote it after a successful render.
        if (deck is not null && !IsDeckCombineFailed(deck.Id)
            && await TryShowFromCombinedDocAsync(deck, index))
        {
            PromoteSlideWebToFront();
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

        // A raw slide loaded into SlideWeb — make sure SlideWeb is the front-most
        // web surface (it may have been demoted by a preloaded surface).
        PromoteSlideWebToFront();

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
        string sig;
        // DeckDocSignature stats every slide file — on a Drive content root this
        // is filesystem-filter I/O and a prime suspect for switch latency.
        using (PerfLog.Time($"output: signature deck={deck.Id} ({deck.Slides.Count} slides)"))
            sig = DeckDocSignature(deck);

        // Already loaded and unchanged — instant switch (same-deck slide change).
        if (_loadedDocDeckId == deck.Id && _loadedDocSig == sig)
        {
            using (PerfLog.Time($"output: dbShow({index}) same-deck instant"))
                await SlideWeb.CoreWebView2.ExecuteScriptAsync($"dbShow({index})");
            return true;
        }

        PerfLog.Mark($"output: deck SWITCH → {deck.Id} (was {_loadedDocDeckId ?? "(none)"}) — cold nav path");

        // DISTINCT file name from the preload surface's DeckDocFileName: when a deck
        // is cued before its surface has warmed, this legacy fallback and the
        // background preload could otherwise write the SAME file concurrently (torn
        // file / IO error). The content is identical; the separate name removes the
        // race without serializing the fallback behind the (possibly busy) warm gate.
        string fileName = "__deckdoc-nav-" + Sanitize(deck.Id) + ".html";
        string cachePath = Path.Combine(_library.ContentRoot, fileName);

        bool cachedValid;
        lock (_deckCacheLock)
            cachedValid = _navDocSigCache.TryGetValue(deck.Id, out var cs) && cs == sig;

        bool cacheHit;
        using (PerfLog.Time($"output: cache probe {fileName}"))
            cacheHit = cachedValid && File.Exists(cachePath);
        PerfLog.Mark($"output: deck-doc cache {(cacheHit ? "HIT" : "MISS")} for {deck.Id}");

        if (!cacheHit)
        {
            // (Re)build the doc into the nav file. Null => no combinable slide in this
            // deck; mark it so we don't retry every cue and fall back to per-nav.
            bool built;
            using (PerfLog.Time($"output: BUILD nav doc {deck.Id} (reads {deck.Slides.Count} slide files + writes doc)"))
            {
                try
                {
                    var doc = DeckDocument.Build(deck, _library.ResolvePath, _fadeInMs);
                    if (doc is null) built = false;
                    else
                    {
                        File.WriteAllText(cachePath, doc);
                        lock (_deckCacheLock) _navDocSigCache[deck.Id] = sig;
                        built = true;
                    }
                }
                catch { built = false; }
            }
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

        bool navTimedOut = false;
        using (PerfLog.Time($"output: NAVIGATE combined doc {fileName}"))
        {
            SlideWeb.CoreWebView2.NavigationCompleted += OnNav;
            SlideWeb.CoreWebView2.Navigate(WebViewEnv.BaseUrl + fileName);

            var done = await Task.WhenAny(tcs.Task, Task.Delay(4000));
            if (done != tcs.Task) { SlideWeb.CoreWebView2.NavigationCompleted -= OnNav; navTimedOut = true; }
        }
        if (navTimedOut) PerfLog.Mark($"output: ⚠ NAVIGATE TIMED OUT (4s) for {fileName}");

        _loadedDocDeckId = deck.Id;
        _loadedDocSig = sig;
        using (PerfLog.Time($"output: dbShow({index}) after nav"))
            await SlideWeb.CoreWebView2.ExecuteScriptAsync($"dbShow({index})");
        return true;
    }

    // --- per-deck surface lifecycle -------------------------------------

    /// <summary>
    /// Ensure a preloaded, ready surface exists for <paramref name="deck"/>: create
    /// the composition control (sharing the output env) if needed, (re)build its
    /// combined doc, and navigate it — all serialized. Returns the ready surface, or
    /// null if the deck can't be combined or init failed (caller falls back). Skips
    /// all work if the surface is already ready for the deck's current signature.
    /// </summary>
    private async Task<DeckSurface?> EnsureSurfaceAsync(Deck deck, int generation)
    {
        if (!_useMultiSurface || _outputEnv is null) return null;

        await _surfaceGate.WaitAsync();
        try
        {
            if (generation != _warmGeneration) return null;   // library swapped under us

            string sig = DeckDocSignature(deck);
            if (_surfaces.TryGetValue(deck.Id, out var existing)
                && existing.Ready && existing.Signature == sig)
                return existing;                              // already current — nothing to do

            // Build (or rebuild) the combined doc. Null => not combinable; don't
            // hold a surface for it (the deck falls back to the navigate path).
            string? fileName;
            using (PerfLog.Time($"surface: build doc {deck.Id}"))
            {
                try { fileName = BuildDeckDocToCache(deck, sig); }
                catch { fileName = null; }
            }
            if (fileName is null) { MarkDeckCombineFailed(deck.Id); return null; }

            var surf = existing;
            if (surf is null)
            {
                // New surface. Create the control, add it to the host at the BACK
                // z-band (idle), and init it on the SHARED output env. Black default
                // background so it never flashes white before its doc paints.
                var view = new WebView2CompositionControl
                {
                    DefaultBackgroundColor = System.Drawing.Color.Black
                };
                Panel.SetZIndex(view, ZBack);
                WebSurfaceHost.Children.Add(view);
                try
                {
                    using (PerfLog.Time($"surface: init {deck.Id}"))
                    {
                        await view.EnsureCoreWebView2Async(_outputEnv);
                        WebViewEnv.MapContentRoot(view.CoreWebView2, _library.ContentRoot);
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[output] surface init failed ({deck.Id}): {ex.Message}");
                    PerfLog.Mark($"surface: ⚠ init failed {deck.Id}: {ex.Message}");
                    try { WebSurfaceHost.Children.Remove(view); view.Dispose(); } catch { }
                    return null;
                }
                surf = new DeckSurface { DeckId = deck.Id, View = view };
                _surfaces[deck.Id] = surf;
            }

            // AUDIENCE-CRITICAL: never re-navigate the surface that is LIVE on the
            // projector — that blanks the audience mid-show. If this is a rebuild
            // (sig changed) of the currently-active surface, mark it stale and defer;
            // it will be re-navigated once it goes off-screen (see the demote branch
            // in ShowFromPreloadedSurfaceAsync). A brand-new surface (existing==null)
            // is never active, so it navigates normally.
            if (existing is not null && _activeSurfaceDeckId == deck.Id)
            {
                surf.Ready = false;
                surf.Signature = null;
                return null;
            }

            // (Re)navigate the surface to its combined doc, same-origin as media.
            if (generation != _warmGeneration) return null;
            surf.Ready = false;
            bool ok;
            using (PerfLog.Time($"surface: navigate {deck.Id}"))
                ok = await NavigateSurfaceAsync(surf, fileName);
            if (generation != _warmGeneration) return null;
            if (!ok) return null;
            surf.Ready = true;
            surf.Signature = sig;
            PerfLog.Mark($"surface: READY {deck.Id}");
            return surf;
        }
        finally
        {
            _surfaceGate.Release();
        }
    }

    // Navigate one surface to fileName under the mapped host, waiting for the load
    // (bounded). Returns false on timeout/failure. Assumes the gate is held.
    private async Task<bool> NavigateSurfaceAsync(DeckSurface surf, string fileName)
    {
        var core = surf.View.CoreWebView2;
        if (core is null) return false;
        var tcs = new TaskCompletionSource<bool>();
        void OnNav(object? s, CoreWebView2NavigationCompletedEventArgs e)
        {
            core.NavigationCompleted -= OnNav;
            tcs.TrySetResult(true);
        }
        core.NavigationCompleted += OnNav;
        try { core.Navigate(WebViewEnv.BaseUrl + fileName); }
        catch { core.NavigationCompleted -= OnNav; return false; }

        var done = await Task.WhenAny(tcs.Task, Task.Delay(6000));
        // On timeout, detach the handler — guarded because the surface may have been
        // disposed during the await (window closed mid-nav); touching a disposed
        // CoreWebView2 must not throw out of this fire-and-forget task.
        if (done != tcs.Task) { try { core.NavigationCompleted -= OnNav; } catch { } return false; }
        return true;
    }

    /// <summary>
    /// Show slide <paramref name="index"/> of <paramref name="deck"/> from its
    /// PRELOADED surface: bring that surface to the front (z-order), call dbShow so
    /// it fades its slide in from black, mark it active, and drop the previously
    /// active surface out of the front band. No Navigate — this is the ~instant
    /// cross-deck path. Returns false if no ready surface exists (caller falls back
    /// to the single-WebView navigate path).
    /// </summary>
    private async Task<bool> ShowFromPreloadedSurfaceAsync(Deck deck, int index)
    {
        if (!_useMultiSurface) return false;
        if (!_surfaces.TryGetValue(deck.Id, out var surf) || !surf.Ready
            || surf.View.CoreWebView2 is null)
            return false;

        using var _span = PerfLog.Time($"output: PRELOADED switch deck={deck.Id} idx={index}");

        // Compose the target slide FIRST, while the surface is still behind (idle
        // surfaces sit on their near-black body, not yet front-most). dbShow drives
        // the combined doc's own #__dbFade cover so the slide fades in from black.
        // Doing this before any z-order change means a failed dbShow (surface crashed
        // between the Ready check and here) leaves ALL state — z-order and
        // _activeSurfaceDeckId — untouched, so the caller's fallback takes over
        // cleanly. The cost is one script round-trip before the reveal, but nothing
        // is visible on the target until we promote it below, so there's no seam.
        try { await surf.View.CoreWebView2.ExecuteScriptAsync($"dbShow({index})"); }
        catch { return false; }

        // Reveal: bring the target to the FRONT and demote the previous front-most
        // web surface. We NEVER collapse anything — z-order alone decides what the
        // audience sees; every composition surface stays attached + visible. The
        // freshly-shown surface is opaque (its combined doc paints a solid background)
        // so it fully covers the demoted surface and SlideWeb.
        Panel.SetZIndex(surf.View, ZFront);
        if (_activeSurfaceDeckId is not null && _activeSurfaceDeckId != deck.Id
            && _surfaces.TryGetValue(_activeSurfaceDeckId, out var prev))
        {
            string prevId = _activeSurfaceDeckId;
            Panel.SetZIndex(prev.View, ZBack);
            // Blank the outgoing surface so it isn't holding a stale bright frame
            // behind the incoming one (belt-and-suspenders; it's already covered).
            try { _ = prev.View.CoreWebView2.ExecuteScriptAsync("dbShow(-1)"); } catch { }
            // If the outgoing surface was invalidated by an edit while it was live
            // (Ready==false), rebuild it now that it's off-screen so it's instant
            // again next time — without ever having disturbed the live audience.
            if (!prev.Ready)
            {
                var prevDeck = _library.FindDeck(prevId);
                if (prevDeck is not null) _ = EnsureSurfaceAsync(prevDeck, _warmGeneration);
            }
        }
        // Keep the legacy navigator below the active surface so it can't show through.
        Panel.SetZIndex(SlideWeb, ZSlideWeb);

        _activeSurfaceDeckId = deck.Id;
        return true;
    }

    // Bring the legacy SlideWeb navigator to the FRONT of the web surfaces and drop
    // the active preloaded surface (if any) to the back. Called whenever we render
    // HTML through the single-WebView path (a deck with no preloaded surface, or a
    // raw non-combinable slide) so SlideWeb — the thing we just navigated — is the
    // surface the audience actually sees. Nothing is ever collapsed.
    private void PromoteSlideWebToFront()
    {
        if (!_useMultiSurface) return;
        Panel.SetZIndex(SlideWeb, ZFront);
        if (_activeSurfaceDeckId is not null
            && _surfaces.TryGetValue(_activeSurfaceDeckId, out var prev))
        {
            string prevId = _activeSurfaceDeckId;
            Panel.SetZIndex(prev.View, ZBack);
            try { _ = prev.View.CoreWebView2?.ExecuteScriptAsync("dbShow(-1)"); } catch { }
            if (!prev.Ready)
            {
                var prevDeck = _library.FindDeck(prevId);
                if (prevDeck is not null) _ = EnsureSurfaceAsync(prevDeck, _warmGeneration);
            }
        }
        _activeSurfaceDeckId = null;   // SlideWeb is now the active HTML surface
    }

    /// <summary>
    /// Background: preload EVERY combinable deck into its own surface, serialized and
    /// best-effort, abandoning if the library is swapped (generation changes). Run
    /// after the initial render so it never contends with the first cue.
    /// </summary>
    private async Task WarmAllSurfacesAsync(int generation)
    {
        if (!_useMultiSurface || _outputEnv is null) return;
        using var _span = PerfLog.Time("warm: preload all deck surfaces (background)");
        foreach (var deck in new List<Deck>(_library.Decks))
        {
            if (generation != _warmGeneration) return;      // abandoned (reload)
            if (IsDeckCombineFailed(deck.Id)) continue;
            try { await EnsureSurfaceAsync(deck, generation); }
            catch (Exception ex)
            { System.Diagnostics.Debug.WriteLine($"[output] warm surface failed ({deck.Id}): {ex.Message}"); }
            // Yield so preloading stays in the background and cues stay responsive.
            await Task.Yield();
        }
    }

    // Re-navigate all existing surfaces to freshly-built docs after a library swap,
    // then warm any decks that didn't have a surface yet. Existing surfaces are
    // REUSED (re-navigated) — never disposed+recreated with a new env.
    private async Task ReloadSurfacesAsync(int generation)
    {
        if (!_useMultiSurface || _outputEnv is null) return;
        foreach (var deck in new List<Deck>(_library.Decks))
        {
            if (generation != _warmGeneration) return;
            try { await EnsureSurfaceAsync(deck, generation); } catch { }
            await Task.Yield();
        }
    }

    // Rebuild + re-navigate a single deck's surface after an inline edit. No-op if
    // the deck has no surface yet (it'll be warmed lazily) or nothing changed. If
    // the edited deck is the one CURRENTLY LIVE on its surface, we must NOT
    // re-navigate it out from under the audience — mark it stale so it rebuilds when
    // it next comes off-screen (mirrors the legacy invalidate-on-next-cue behavior).
    private async Task ReloadSurfaceAsync(string deckId, int generation)
    {
        if (!_useMultiSurface) return;
        if (!_surfaces.TryGetValue(deckId, out var surf)) return;  // not preloaded
        var deck = _library.FindDeck(deckId);
        if (deck is null) return;

        if (_activeSurfaceDeckId == deckId)
        {
            surf.Ready = false;
            surf.Signature = null;
            return;
        }
        try { await EnsureSurfaceAsync(deck, generation); } catch { }
    }

    // Remove any surface whose deck no longer exists in the current library. The
    // control is detached from the host and disposed — safe because it's leaving
    // for good (not a re-init).
    private void PruneVanishedSurfaces()
    {
        var live = new HashSet<string>();
        foreach (var d in _library.Decks) live.Add(d.Id);
        var gone = new List<string>();
        foreach (var id in _surfaces.Keys) if (!live.Contains(id)) gone.Add(id);
        foreach (var id in gone)
        {
            var surf = _surfaces[id];
            _surfaces.Remove(id);
            if (_activeSurfaceDeckId == id) _activeSurfaceDeckId = null;
            try { WebSurfaceHost.Children.Remove(surf.View); surf.View.Dispose(); } catch { }
        }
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
        string? doc;
        using (PerfLog.Time($"build: DeckDocument.Build {deck.Id} (reads {deck.Slides.Count} slide files)"))
            doc = DeckDocument.Build(deck, _library.ResolvePath, _fadeInMs);
        if (doc is null) return null;
        var fileName = DeckDocFileName(deck);
        using (PerfLog.Time($"build: write doc {fileName} ({doc.Length / 1024} KB)"))
            File.WriteAllText(Path.Combine(_library.ContentRoot, fileName), doc);
        lock (_deckCacheLock) _deckDocSigCache[deck.Id] = sig;
        return fileName;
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

    // --- multi-WebView preload diagnostic (measure before committing) --------
    // Stacks one extra WebView2CompositionControl per deck BEHIND the live one
    // (never covering it — z-index below), preloads each deck's combined doc into
    // it via the SAME shared 'output' environment + same origin (show.local), then
    // reports RAM and renderer-process count. This exercises the exact hosting
    // pattern the instant-switch design would use, so the numbers are real.
    private bool _diagRan;
    private readonly List<WebView2CompositionControl> _diagViews = new();

    /// <summary>Public entry so the operator window's File → Preload Diagnostic
    /// menu item can trigger it (the output is a focus-less tool window).
    /// Best-effort; writes results to the perf log.</summary>
    public void RunPreloadDiagnostic() => _ = RunPreloadDiagnosticAsync();

    private async Task RunPreloadDiagnosticAsync()
    {
        if (_diagRan) { PerfLog.Mark("diag: already ran this session"); return; }
        _diagRan = true;

        if (SlideWeb.CoreWebView2 is null || SlideWeb.CoreWebView2.Environment is null)
        {
            PerfLog.Mark("diag: SlideWeb not initialized yet — aborting");
            return;
        }

        var env = SlideWeb.CoreWebView2.Environment;   // reuse the shared 'output' env
        var decks = _library.Decks.ToList();
        PerfLog.Banner($"PRELOAD DIAGNOSTIC — {decks.Count} decks");
        LogProcessStats("before preload");

        using var _span = PerfLog.Time($"diag: preload {decks.Count} decks into stacked composition views");

        foreach (var deck in decks)
        {
            // Ensure the deck's combined doc exists (build if needed).
            string fileName = DeckDocFileName(deck);
            if (!File.Exists(Path.Combine(_library.ContentRoot, fileName)))
            {
                try { if (BuildDeckDocToCache(deck, DeckDocSignature(deck)) is null) { PerfLog.Mark($"diag: deck {deck.Id} not combinable — skip"); continue; } }
                catch (Exception ex) { PerfLog.Mark($"diag: build {deck.Id} failed: {ex.Message}"); continue; }
            }

            var view = new WebView2CompositionControl
            {
                DefaultBackgroundColor = System.Drawing.Color.Black,
                IsHitTestVisible = false
            };
            // Sit BELOW the live SlideWeb so the diagnostic never touches the
            // audience image. Same Grid (SlideLayer) so it's sized identically.
            Panel.SetZIndex(view, -1);
            SlideLayer.Children.Insert(0, view);
            _diagViews.Add(view);

            try
            {
                using (PerfLog.Time($"diag: init + navigate {deck.Id}"))
                {
                    // Shared environment (all same composition type → safe), serialized
                    // on the UI thread per Microsoft guidance.
                    await view.EnsureCoreWebView2Async(env);
                    WebViewEnv.MapContentRoot(view.CoreWebView2, _library.ContentRoot);

                    var tcs = new TaskCompletionSource<bool>();
                    void OnNav(object? s, Microsoft.Web.WebView2.Core.CoreWebView2NavigationCompletedEventArgs e)
                    { view.CoreWebView2.NavigationCompleted -= OnNav; tcs.TrySetResult(true); }
                    view.CoreWebView2.NavigationCompleted += OnNav;
                    view.CoreWebView2.Navigate(WebViewEnv.BaseUrl + fileName);
                    var done = await Task.WhenAny(tcs.Task, Task.Delay(8000));
                    if (done != tcs.Task) { view.CoreWebView2.NavigationCompleted -= OnNav; PerfLog.Mark($"diag: ⚠ {deck.Id} nav timed out"); }
                }
                LogProcessStats($"after loading {deck.Id}");
            }
            catch (Exception ex)
            {
                PerfLog.Mark($"diag: {deck.Id} failed: {ex.Message}");
            }
        }

        // Let renderers settle, then take a final reading.
        await Task.Delay(1500);
        LogProcessStats("FINAL (all decks loaded)");
        PerfLog.Mark($"diag: open the WebView2 Task Manager for a live breakdown");
        try { SlideWeb.CoreWebView2?.OpenTaskManagerWindow(); } catch { }

        // Leave the views in place so RAM stays representative; they're torn down
        // with the window. (The diagnostic is a one-shot, not part of a live show.)
    }

    // Log Downbeat's own memory plus the WebView2 (msedgewebview2) process family
    // count + aggregate working set, so we can see the marginal cost of N surfaces.
    private static void LogProcessStats(string label)
    {
        try
        {
            using var self = System.Diagnostics.Process.GetCurrentProcess();
            self.Refresh();
            long selfMb = self.WorkingSet64 / (1024 * 1024);

            var wv = System.Diagnostics.Process.GetProcessesByName("msedgewebview2");
            long wvMb = 0;
            foreach (var p in wv) { try { wvMb += p.WorkingSet64 / (1024 * 1024); } catch { } finally { p.Dispose(); } }

            PerfLog.Mark($"MEM [{label}]: Downbeat={selfMb} MB | msedgewebview2 procs={wv.Length} total={wvMb} MB");
        }
        catch (Exception ex) { PerfLog.Mark($"MEM [{label}]: stats failed: {ex.Message}"); }
    }
}
