using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using ShowApp.Models;

namespace ShowApp.Services;

/// <summary>
/// Builds ONE HTML document holding all of a deck's HTML slides, so the output
/// can switch between them by toggling visibility (instant) instead of doing a
/// full WebView navigation per slide (slow: re-parse the ~289 KB font head +
/// re-decode the ~4 MB crest every time). This mirrors the standalone deck,
/// which is instant for exactly this reason.
///
/// Structure of each generated slide file (the extraction contract, verified
/// across song / personnel / title slides):
///   &lt;head&gt; … shared font block + html/body/#stage/#canvas CSS … &lt;/head&gt;
///   &lt;body&gt; &lt;div id="stage"&gt;&lt;div id="canvas" …&gt; SLIDE MARKUP &lt;/div&gt;&lt;/div&gt;
///          &lt;script&gt; fit()/startAmbient()/playSong|playCards|playIn &lt;/script&gt; …
///
/// The combined doc keeps ONE copy of the head, and for each HTML slide emits a
/// positioned <c>.dbslide</c> wrapper containing that slide's #canvas markup.
/// A single controller script exposes <c>window.dbShow(i)</c>: it hides every
/// slide, shows slide i, scales its canvas to the window, replays the ambient +
/// entrance animation scoped to that slide, and fades it in from black.
///
/// Non-HTML slides (video/image) are NOT included — they render on the output's
/// WPF layers. Their indices are still represented (an empty hidden wrapper) so
/// dbShow(index) lines up with Deck.Slides indices; dbShow(-1) hides everything.
/// </summary>
public static class DeckDocument
{
    // Pull the inner markup of <div id="canvas" ...> … </div> out of a slide's
    // body. We match the canvas open tag, then take everything up to the LAST
    // </div> that precedes the tail <script> (the two closers are the canvas and
    // stage wrappers). Falls back to null if the structure isn't recognized.
    private static readonly Regex HeadRe =
        new(@"^.*?</head>", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex CanvasOpenRe =
        new(@"<div\s+id=""canvas""[^>]*>", RegexOptions.Compiled);
    private static readonly Regex StageOpenRe =
        new(@"<div\s+id=""stage""[^>]*>", RegexOptions.Compiled);

    /// <summary>True if a slide file matches the extraction contract.</summary>
    public static bool CanCombine(string html) =>
        StageOpenRe.IsMatch(html) && CanvasOpenRe.IsMatch(html);

    /// <summary>
    /// Extract (headHtml, canvasOpenTag, canvasInner) for one slide file, or
    /// null if it doesn't match the expected structure.
    /// </summary>
    private static (string head, string canvasOpen, string inner)? Extract(string html)
    {
        var headM = HeadRe.Match(html);
        if (!headM.Success) return null;
        var head = headM.Value;

        var canvasM = CanvasOpenRe.Match(html);
        if (!canvasM.Success) return null;
        int innerStart = canvasM.Index + canvasM.Length;

        // Extract the canvas's inner HTML by balancing <div> open/close from the
        // canvas open tag until its matching </div>. This correctly handles
        // inline <script> blocks INSIDE the canvas (e.g. a hand-authored slide
        // with <div id="canvas"><script>fitCanvas()</script><div>…</div></div>)
        // — cutting at the first <script> would truncate such a slide to nothing.
        int innerEnd = MatchingDivClose(html, innerStart);
        if (innerEnd < 0) return null;
        var inner = html.Substring(innerStart, innerEnd - innerStart);

        // Strip any inline <script> from the extracted content: the per-slide
        // fit/entrance scripts (fitCanvas, playSong…) are replaced by our shared
        // controller, and re-running them scoped-wrong would fight it.
        inner = ScriptTagRe.Replace(inner, "");
        return (head, canvasM.Value, inner);
    }

    // Scripts anywhere in a fragment (non-greedy, dotall).
    private static readonly Regex ScriptTagRe =
        new(@"<script\b[^>]*>.*?</script\s*>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Given the index just past an opening <div ...> tag, return the index of the
    // start of its MATCHING </div>, accounting for nested divs. -1 if unbalanced.
    private static int MatchingDivClose(string html, int start)
    {
        int depth = 1;
        int i = start;
        var tagRe = new Regex(@"<(/?)div\b[^>]*>", RegexOptions.IgnoreCase);
        while (i < html.Length)
        {
            var m = tagRe.Match(html, i);
            if (!m.Success) return -1;
            if (m.Groups[1].Value == "/")   // </div>
            {
                depth--;
                if (depth == 0) return m.Index;
            }
            else depth++;                    // <div ...>
            i = m.Index + m.Length;
        }
        return -1;
    }

    /// <summary>
    /// Build the combined document for a deck. Returns null if no slide could be
    /// combined (caller falls back to per-navigation rendering).
    /// resolvePath maps a slide's relative src to an absolute file path.
    /// </summary>
    public static string? Build(Deck deck, Func<string, string> resolvePath, int fadeMs)
    {
        string? sharedHead = null;
        var wrappers = new StringBuilder();
        bool any = false;

        for (int i = 0; i < deck.Slides.Count; i++)
        {
            var slide = deck.Slides[i];
            if (slide.TypeEnum != SlideType.Html || slide.Src is null)
            {
                // Non-HTML: keep an empty placeholder so indices line up.
                wrappers.Append($"<div class=\"dbslide\" data-idx=\"{i}\"></div>\n");
                continue;
            }
            string path;
            try { path = resolvePath(slide.Src); } catch { continue; }
            if (!File.Exists(path)) { wrappers.Append($"<div class=\"dbslide\" data-idx=\"{i}\"></div>\n"); continue; }

            string html;
            try { html = File.ReadAllText(path); } catch { continue; }
            var ex = Extract(html);
            if (ex is null)
            {
                // A hand-authored / runtime-driven slide (e.g. the React "photo
                // montage") that doesn't match the #stage/#canvas extraction
                // contract. A blank placeholder here would show BLACK on the
                // output while the preview (which navigates to the file directly)
                // shows it fine. Instead embed the slide itself in a lazily-loaded
                // iframe: the combined doc is served from the content root via the
                // virtual host, so a relative src resolves exactly as it does when
                // the slide is opened standalone — same render, animation intact.
                // Absolute host URL (not relative): the combined doc is served
                // from the local deck-cache host, so a relative src would resolve
                // against that host, not the content root.
                var safeSrc = (WebViewEnv.BaseUrl + slide.Src).Replace("\"", "&quot;");
                wrappers.Append(
                    $"<div class=\"dbslide\" data-idx=\"{i}\">" +
                    $"<iframe class=\"dbframe\" data-src=\"{safeSrc}\"></iframe>" +
                    "</div>\n");
                any = true;
                continue;
            }
            sharedHead ??= ex.Value.head;

            // Each slide is a full-viewport wrapper (hidden), holding the slide's
            // own #canvas (id made unique -> data-canvas) so the shared fit()
            // can scale it. transform-origin/center scaling is preserved by the
            // shared CSS injected below.
            wrappers.Append(
                $"<div class=\"dbslide\" data-idx=\"{i}\">" +
                $"<div class=\"dbstage\"><div class=\"dbcanvas\">" +
                ex.Value.inner +
                "</div></div></div>\n");
            any = true;
        }

        if (!any || sharedHead is null) return null;

        // The shared head already defines html/body/#stage/#canvas rules. We add
        // our own class-based rules so multiple canvases coexist (the original
        // used the #canvas id, which we can't repeat).
        string extraCss =
            "<style>" +
            "html,body{margin:0;width:100%;height:100%;overflow:hidden;background:#07070b;}" +
            ".dbslide{position:fixed;inset:0;display:none;}" +
            ".dbslide.dbon{display:block;}" +
            ".dbstage{position:fixed;inset:0;display:flex;align-items:center;justify-content:center;}" +
            ".dbcanvas{width:1280px;height:720px;position:relative;transform-origin:center center;flex:none;}" +
            ".dbframe{position:fixed;inset:0;width:100%;height:100%;border:0;background:#07070b;}" +
            "#__dbFade{position:fixed;inset:0;background:#000;z-index:2147483647;pointer-events:none;opacity:0;" +
            "will-change:opacity;transform:translateZ(0);backface-visibility:hidden;}" +
            "</style>";

        string controller = BuildController(fadeMs);

        var sb = new StringBuilder();
        sb.Append(sharedHead);          // ...</head>
        // Insert our extra CSS just before </head> would be cleaner, but appending
        // a <style> after </head> (into the body) is also valid HTML and simpler.
        sb.Append("<body>");
        sb.Append(extraCss);
        sb.Append("<div id=\"__dbFade\"></div>");
        // The combined doc is served from the local deck-cache host, so any
        // root-absolute asset ref inside a slide (all of them are /media/...)
        // must be rewritten to an absolute content-root URL to still resolve.
        // Safe against the inlined base64 image/font data URIs, whose values
        // start with "data:" and contain no '"' or '(' characters.
        sb.Append(AbsolutizeRootPaths(wrappers.ToString()));
        sb.Append(controller);
        sb.Append("</body></html>");
        return sb.ToString();
    }

    // Rewrite root-absolute asset refs (src="/media/…", url(/media/…)) to the
    // absolute content-root host, so the doc resolves media even though it's
    // served from the separate local deck-cache host. Only attribute/url() forms
    // are touched; base64 data URIs can't match (they contain no '"' or '(').
    private static string AbsolutizeRootPaths(string html)
    {
        var b = WebViewEnv.BaseUrl;   // "https://show.local/"
        return html
            .Replace("=\"/", "=\"" + b)
            .Replace("url(/", "url(" + b)
            .Replace("url(\"/", "url(\"" + b)
            .Replace("url('/", "url('" + b);
    }

    // The single controller script: dbShow(i) hides all slides, shows slide i,
    // scales its canvas, replays the ambient + entrance animation scoped to that
    // slide, and fades in from black. dbShow(-1) hides everything (for when a
    // video/image slide is live on the WPF layer above).
    private static string BuildController(int fadeMs) => @"
<script>
(function(){
  var FADE_MS = " + fadeMs + @";
  function scaleCanvas(c){ if(!c) return; var s=Math.min(innerWidth/1280, innerHeight/720); c.style.transform='scale('+s+')'; }
  function fitAll(){ document.querySelectorAll('.dbcanvas').forEach(scaleCanvas); }
  addEventListener('resize', fitAll);

  // Entrance animations, scoped to one slide's subtree (ported from the slide
  // tail script but re-querying inside `root` instead of document-wide).
  function playIn(root){
    root.querySelectorAll('[data-glow]').forEach(function(el,i){
      if(el.animate) el.animate([{opacity:0.55},{opacity:1},{opacity:0.55}],{duration:5400,iterations:Infinity,easing:'ease-in-out',delay:i*140});
    });
    var disc=root.querySelector('[data-spin]');
    var textWrap=root.querySelector('[data-song-text]');
    var cards=root.querySelector('[data-cards]');
    if(disc&&disc.animate){
      var so=disc.animate([{transform:'translateX(-134px)'},{transform:'translateX(0px)'}],{duration:1200,delay:1000,easing:'cubic-bezier(.16,.82,.28,1)',fill:'both'});
      so.onfinish=function(){ try{so.cancel();}catch(e){} disc.animate([{transform:'rotate(0deg)'},{transform:'rotate(360deg)'}],{duration:9000,iterations:Infinity,easing:'linear'}); };
    }
    if(textWrap){ Array.prototype.forEach.call(textWrap.children,function(el,i){
      if(el.animate) el.animate([{opacity:0,transform:'translateX(48px)'},{opacity:1,transform:'translateX(0)'}],{duration:620,delay:(disc?2320:200)+i*150,easing:'cubic-bezier(.2,.7,.2,1)',fill:'both'});
    }); }
    if(cards){ Array.prototype.forEach.call(cards.children,function(el,i){
      if(el.animate) el.animate([{opacity:0,transform:'translateY(36px)'},{opacity:1,transform:'translateY(0)'}],{duration:520,delay:200+i*220,easing:'cubic-bezier(.2,.7,.2,1)',fill:'both'});
    }); }
  }

  var cover = null;
  function fade(){
    cover = cover || document.getElementById('__dbFade');
    if(!cover || !cover.animate){ return; }
    cover.style.opacity = '1';
    requestAnimationFrame(function(){ requestAnimationFrame(function(){
      var a = cover.animate([{opacity:1},{opacity:0}],{duration:FADE_MS,easing:'ease',fill:'forwards'});
      a.onfinish=function(){ cover.style.opacity='0'; };
    }); });
  }

  window.dbShow = function(i){
    var slides = document.querySelectorAll('.dbslide');
    var target = null;
    slides.forEach(function(el){
      var on = (parseInt(el.getAttribute('data-idx'),10) === i);
      el.classList.toggle('dbon', on);
      if(on) target = el;
    });
    if(target){
      // Lazily load an embedded (iframe) slide the first time it's shown, so a
      // heavy runtime slide isn't fetched until it's actually cued.
      var f = target.querySelector('iframe.dbframe');
      if(f && !f.getAttribute('src')) f.setAttribute('src', f.getAttribute('data-src'));
      var c = target.querySelector('.dbcanvas');
      scaleCanvas(c);
      fade();
      playIn(target);
    }
  };

  fitAll();
})();
</script>";
}
