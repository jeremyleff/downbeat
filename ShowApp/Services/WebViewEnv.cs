using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;

namespace ShowApp.Services;

/// <summary>
/// Creates isolated CoreWebView2 environments (separate user-data folders) per
/// logical WebView. The app hosts three WebViews — the output slide renderer
/// (composition-hosted), the operator preview mirror, and the off-screen
/// thumbnail capturer. Sharing one default environment across a mix of
/// composition + windowed controls can cause heap corruption (0xc0000374), so
/// each gets its own environment + data folder.
/// </summary>
public static class WebViewEnv
{
    private static readonly string Root =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                     "Downbeat", "WebView2");

    /// <summary>
    /// Virtual host the content root is mapped to. Slides are navigated as
    /// https://<VirtualHost>/slides/... instead of file://, which gives them a
    /// real (non-unique) web origin. That lets a slide load sibling media
    /// (https://<VirtualHost>/media/foo.mp4) without the file:// unique-origin
    /// block, and keeps slide documents tiny (media stays external, not inlined),
    /// so window.load fires promptly and the output fade-in behaves.
    /// </summary>
    public const string VirtualHost = "show.local";

    /// <summary>Base URL for the mapped content root.</summary>
    public static string BaseUrl => $"https://{VirtualHost}/";

    /// <summary>
    /// Second virtual host for the built combined deck-documents. These are kept
    /// on FAST LOCAL disk (not the show's Google-Drive content root), so building
    /// and navigating them doesn't pay Drive I/O latency — the big win for
    /// deck-switch speed. The docs rewrite their /media refs to absolute
    /// <see cref="BaseUrl"/> URLs so media still resolves from the content root.
    /// </summary>
    public const string DeckCacheHost = "deckcache.local";

    /// <summary>Base URL for the local deck-document cache.</summary>
    public static string DeckCacheBaseUrl => $"https://{DeckCacheHost}/";

    /// <summary>Local folder holding the built combined deck-documents.</summary>
    public static string DeckCacheDir { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                     "Downbeat", "deckcache");

    /// <summary>Create an environment rooted at a named, isolated data folder.</summary>
    public static Task<CoreWebView2Environment> CreateAsync(string name)
    {
        var folder = Path.Combine(Root, name);
        Directory.CreateDirectory(folder);
        return CoreWebView2Environment.CreateAsync(browserExecutableFolder: null,
                                                   userDataFolder: folder,
                                                   options: null);
    }

    /// <summary>
    /// Map <paramref name="contentRoot"/> to the virtual host on this WebView so
    /// slides + their media load over https://<VirtualHost>/. Idempotent-safe to
    /// call once per CoreWebView2 right after EnsureCoreWebView2Async.
    /// </summary>
    public static void MapContentRoot(CoreWebView2 core, string contentRoot)
    {
        core.SetVirtualHostNameToFolderMapping(
            VirtualHost, contentRoot,
            CoreWebView2HostResourceAccessKind.Allow);
    }

    /// <summary>
    /// Map the local deck-document cache to <see cref="DeckCacheHost"/> on this
    /// WebView, so combined docs can be served from local disk. Call once, right
    /// after <see cref="MapContentRoot"/>.
    /// </summary>
    public static void MapDeckCache(CoreWebView2 core)
    {
        Directory.CreateDirectory(DeckCacheDir);
        core.SetVirtualHostNameToFolderMapping(
            DeckCacheHost, DeckCacheDir,
            CoreWebView2HostResourceAccessKind.Allow);
    }
}
