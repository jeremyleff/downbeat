using System;
using System.IO;
using System.Linq;
using ShowApp.Models;

namespace ShowApp.Services;

/// <summary>
/// Imports a dropped file into the show's content folder and produces a Slide.
///
/// Files are COPIED into content/ (never referenced in place) so the show stays
/// self-contained and portable, and all slide src paths stay relative:
///   image/video -> content/media/&lt;file&gt;      (src "media/<file>")
///   html        -> content/slides/&lt;name&gt;/index.html (src "slides/<name>/index.html")
/// </summary>
public sealed class SlideImporter
{
    private static readonly string[] ImageExt = { ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp" };
    private static readonly string[] VideoExt = { ".mp4", ".webm", ".mov", ".m4v" };
    private static readonly string[] HtmlExt = { ".html", ".htm" };

    private readonly string _contentRoot;

    public SlideImporter(string contentRoot) => _contentRoot = contentRoot;

    public static bool IsSupported(string path)
    {
        if (Directory.Exists(path))
            return File.Exists(Path.Combine(path, "index.html")); // a slide folder
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ImageExt.Contains(ext) || VideoExt.Contains(ext) || HtmlExt.Contains(ext);
    }

    /// <summary>
    /// Copy the dropped path into content/ and return a new Slide for it.
    /// Returns null if the type isn't supported.
    /// </summary>
    public Slide? Import(string path, string slideId)
    {
        if (Directory.Exists(path))
            return ImportHtmlFolder(path, slideId);

        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ImageExt.Contains(ext)) return ImportMedia(path, slideId, SlideType.Image);
        if (VideoExt.Contains(ext)) return ImportMedia(path, slideId, SlideType.Video);
        if (HtmlExt.Contains(ext)) return ImportHtmlFile(path, slideId);
        return null;
    }

    private Slide ImportMedia(string path, string slideId, SlideType type)
    {
        var mediaDir = Path.Combine(_contentRoot, "media");
        Directory.CreateDirectory(mediaDir);
        var fileName = UniqueFileName(mediaDir, Path.GetFileName(path));
        File.Copy(path, Path.Combine(mediaDir, fileName), overwrite: false);

        var label = Path.GetFileNameWithoutExtension(path);
        return new Slide
        {
            Id = slideId,
            Type = type == SlideType.Video ? "video" : "image",
            Src = $"media/{fileName}",
            Label = Prettify(label),
            Video = type == SlideType.Video ? new VideoOptions { Mode = "loop" } : null
        };
    }

    private Slide ImportHtmlFile(string path, string slideId)
    {
        // A self-contained .html file -> slides/<name>/index.html
        var name = UniqueFolderName(Path.GetFileNameWithoutExtension(path));
        var dir = Path.Combine(_contentRoot, "slides", name);
        Directory.CreateDirectory(dir);
        File.Copy(path, Path.Combine(dir, "index.html"), overwrite: false);
        return new Slide
        {
            Id = slideId,
            Type = "html",
            Src = $"slides/{name}/index.html",
            Label = Prettify(Path.GetFileNameWithoutExtension(path))
        };
    }

    private Slide ImportHtmlFolder(string path, string slideId)
    {
        // A slide folder (has index.html) -> copy the whole folder into slides/.
        var name = UniqueFolderName(new DirectoryInfo(path).Name);
        var dest = Path.Combine(_contentRoot, "slides", name);
        CopyDirectory(path, dest);
        return new Slide
        {
            Id = slideId,
            Type = "html",
            Src = $"slides/{name}/index.html",
            Label = Prettify(new DirectoryInfo(path).Name)
        };
    }

    // --- helpers ---------------------------------------------------------

    private static string UniqueFileName(string dir, string fileName)
    {
        var name = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        var candidate = fileName;
        int n = 2;
        while (File.Exists(Path.Combine(dir, candidate)))
            candidate = $"{name}-{n++}{ext}";
        return candidate;
    }

    private string UniqueFolderName(string baseName)
    {
        var slidesDir = Path.Combine(_contentRoot, "slides");
        Directory.CreateDirectory(slidesDir);
        var safe = string.Join("-", baseName.Split(Path.GetInvalidFileNameChars()))
                          .Replace(' ', '-').ToLowerInvariant();
        if (safe.Length == 0) safe = "slide";
        var candidate = safe;
        int n = 2;
        while (Directory.Exists(Path.Combine(slidesDir, candidate)))
            candidate = $"{safe}-{n++}";
        return candidate;
    }

    private static void CopyDirectory(string src, string dest)
    {
        Directory.CreateDirectory(dest);
        foreach (var file in Directory.GetFiles(src))
            File.Copy(file, Path.Combine(dest, Path.GetFileName(file)), overwrite: false);
        foreach (var sub in Directory.GetDirectories(src))
            CopyDirectory(sub, Path.Combine(dest, Path.GetFileName(sub)));
    }

    private static string Prettify(string raw)
    {
        // "02-feeling-good" -> "Feeling Good"
        var cleaned = raw.Replace('_', ' ').Replace('-', ' ').Trim();
        // Drop a leading numeric prefix like "02 ".
        var parts = cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 1 && int.TryParse(parts[0], out _))
            parts = parts.Skip(1).ToArray();
        return string.Join(" ", parts.Select(p =>
            p.Length == 0 ? p : char.ToUpperInvariant(p[0]) + p.Substring(1)));
    }
}
