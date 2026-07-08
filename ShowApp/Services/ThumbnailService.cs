using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Microsoft.Web.WebView2.Wpf;
using ShowApp.Models;

namespace ShowApp.Services;

/// <summary>
/// Generates and caches operator thumbnails for slides.
///
///  - image : downscale the source image.
///  - video : use the poster image if present (frame-seek capture: future).
///  - html  : render in a dedicated hidden WebView and CapturePreviewAsync.
///
/// Thumbnails are cached to content/thumbs/&lt;deckId&gt;-&lt;slideId&gt;.png and reused
/// across launches; a cache is regenerated only if it's missing or older than
/// the source slide file (so editing a slide refreshes its thumbnail).
///
/// HTML capture goes through ONE hidden WebView, one slide at a time (a
/// SemaphoreSlim serializes access) — capturing several at once would fight
/// over the single rendering surface.
/// </summary>
public sealed class ThumbnailService
{
    private const int ThumbWidth = 400;   // 2x the 200px display for crispness
    private const int ThumbHeight = 225;  // 16:9

    private LoadedLibrary _library;   // updated on Reload via SetLibrary
    private readonly string _cacheDir;
    private readonly WebView2 _captureView;     // hidden, dedicated to capture
    private readonly SemaphoreSlim _htmlGate = new(1, 1);
    private bool _captureReady;

    public ThumbnailService(LoadedLibrary library, WebView2 captureView)
    {
        _library = library;
        _captureView = captureView;
        _cacheDir = Path.Combine(library.ContentRoot, "thumbs");
        Directory.CreateDirectory(_cacheDir);
    }

    /// <summary>
    /// Point the service at a freshly-reloaded library (same content root) without
    /// recreating the service — the capture WebView2 is already initialized and
    /// must NOT be re-initialized with a new environment. Used by Reload.
    /// </summary>
    public void SetLibrary(LoadedLibrary library) => _library = library;

    private string CachePath(Deck deck, Slide slide) =>
        Path.Combine(_cacheDir, $"{Sanitize(deck.Id)}-{Sanitize(slide.Id)}.png");

    /// <summary>Delete one slide's cached thumbnail so the next request regenerates it.</summary>
    public void Invalidate(Deck deck, Slide slide)
    {
        try { File.Delete(CachePath(deck, slide)); } catch { /* best-effort */ }
    }

    /// <summary>Delete the cached thumbnails for every slide in a deck.</summary>
    public void InvalidateDeck(Deck deck)
    {
        foreach (var slide in deck.Slides) Invalidate(deck, slide);
    }

    /// <summary>Delete every cached thumbnail (used on a full library reload).</summary>
    public void InvalidateAll()
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(_cacheDir, "*.png"))
                try { File.Delete(f); } catch { /* best-effort per file */ }
        }
        catch { /* dir missing — nothing to clear */ }
    }

    private static string Sanitize(string s)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
        return s;
    }

    /// <summary>
    /// Return a thumbnail bitmap for the slide, generating + caching if needed.
    /// Returns null if no thumbnail can be produced (caller shows a placeholder).
    /// Safe to call on the UI thread; HTML capture awaits the dedicated WebView.
    /// </summary>
    public async Task<BitmapSource?> GetThumbnailAsync(Deck deck, Slide slide)
    {
        try
        {
            var cache = CachePath(deck, slide);
            if (IsCacheFresh(cache, slide))
                return LoadBitmap(cache);

            BitmapSource? bmp = slide.TypeEnum switch
            {
                SlideType.Image => GenerateImageThumb(slide),
                SlideType.Video => GenerateVideoThumb(slide),
                SlideType.Html => await GenerateHtmlThumbAsync(slide),
                _ => null
            };

            if (bmp is not null) SavePng(bmp, cache);
            return bmp;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[thumb] {slide.Id} failed: {ex.Message}");
            return null;
        }
    }

    private bool IsCacheFresh(string cachePath, Slide slide)
    {
        if (!File.Exists(cachePath)) return false;
        var cacheTime = File.GetLastWriteTimeUtc(cachePath);
        // A video thumbnail is generated from its poster — invalidate if the
        // poster is newer (e.g. just generated after a drop).
        if (slide.TypeEnum == SlideType.Video && slide.Poster is not null)
        {
            var posterPath = _library.ResolvePath(slide.Poster);
            if (File.Exists(posterPath) && File.GetLastWriteTimeUtc(posterPath) > cacheTime)
                return false;
        }
        if (slide.Src is null) return true; // nothing to compare; trust the cache
        var srcPath = _library.ResolvePath(slide.Src);
        if (!File.Exists(srcPath)) return true;
        return cacheTime >= File.GetLastWriteTimeUtc(srcPath);
    }

    // --- per-type generators --------------------------------------------

    private BitmapSource? GenerateImageThumb(Slide slide)
    {
        if (slide.Src is null) return null;
        var path = _library.ResolvePath(slide.Src);
        if (!File.Exists(path)) return null;
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.DecodePixelWidth = ThumbWidth;
        bmp.UriSource = new Uri(path);
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    private BitmapSource? GenerateVideoThumb(Slide slide)
    {
        // Use an explicit poster if provided; frame-seek capture is future work.
        if (slide.Poster is null) return null;
        var path = _library.ResolvePath(slide.Poster);
        if (!File.Exists(path)) return null;
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.DecodePixelWidth = ThumbWidth;
        bmp.UriSource = new Uri(path);
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    private async Task<BitmapSource?> GenerateHtmlThumbAsync(Slide slide)
    {
        if (slide.Src is null) return null;
        var path = _library.ResolvePath(slide.Src);
        if (!File.Exists(path)) return null;

        await _htmlGate.WaitAsync();
        try
        {
            if (!_captureReady)
            {
                var env = await WebViewEnv.CreateAsync("capture");
                await _captureView.EnsureCoreWebView2Async(env);
                WebViewEnv.MapContentRoot(_captureView.CoreWebView2, _library.ContentRoot);
                _captureReady = true;
            }

            // Navigate the hidden capture WebView and wait for load.
            var tcs = new TaskCompletionSource<bool>();
            void OnNav(object? s, Microsoft.Web.WebView2.Core.CoreWebView2NavigationCompletedEventArgs e)
            {
                _captureView.CoreWebView2.NavigationCompleted -= OnNav;
                tcs.TrySetResult(true);
            }
            _captureView.CoreWebView2.NavigationCompleted += OnNav;
            _captureView.CoreWebView2.Navigate(_library.ResolveUrl(slide.Src));
            var done = await Task.WhenAny(tcs.Task, Task.Delay(4000));
            if (done != tcs.Task) _captureView.CoreWebView2.NavigationCompleted -= OnNav;

            // Let the slide paint (and its entrance animation settle a touch).
            await Task.Delay(400);

            using var ms = new MemoryStream();
            await _captureView.CoreWebView2.CapturePreviewAsync(
                Microsoft.Web.WebView2.Core.CoreWebView2CapturePreviewImageFormat.Png, ms);
            ms.Position = 0;
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = ThumbWidth;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        finally
        {
            _htmlGate.Release();
        }
    }

    // --- io --------------------------------------------------------------

    private static BitmapSource LoadBitmap(string path)
    {
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.UriSource = new Uri(path);
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    private static void SavePng(BitmapSource bmp, string path)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        encoder.Save(fs);
    }
}
