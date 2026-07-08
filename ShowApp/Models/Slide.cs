using System.Text.Json.Serialization;

namespace ShowApp.Models;

/// <summary>
/// One slide in a deck. Mirrors the JSON in content/decks/*.json.
/// Type-specific fields (Video, DurationMs, Poster) are optional and only
/// meaningful for their slide type.
/// </summary>
public sealed class Slide
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    /// <summary>"image" | "video" | "html"</summary>
    [JsonPropertyName("type")]
    public string Type { get; set; } = "image";

    /// <summary>Path relative to the content root (e.g. "media/x.png", "slides/y/index.html").</summary>
    [JsonPropertyName("src")]
    public string? Src { get; set; }

    [JsonPropertyName("label")]
    public string? Label { get; set; }

    /// <summary>Optional poster image for video thumbnails.</summary>
    [JsonPropertyName("poster")]
    public string? Poster { get; set; }

    /// <summary>For intermission auto-loop: how long to hold this slide (ms).</summary>
    [JsonPropertyName("durationMs")]
    public int? DurationMs { get; set; }

    /// <summary>Video-specific options.</summary>
    [JsonPropertyName("video")]
    public VideoOptions? Video { get; set; }

    [JsonIgnore]
    public SlideType TypeEnum => Type?.ToLowerInvariant() switch
    {
        "video" => SlideType.Video,
        "html" => SlideType.Html,
        _ => SlideType.Image
    };

    [JsonIgnore]
    public string DisplayLabel => string.IsNullOrWhiteSpace(Label) ? Id : Label!;
}

public sealed class VideoOptions
{
    /// <summary>"loop" (loop while up) or "once-hold" (play once, hold last frame).</summary>
    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "loop";

    /// <summary>If true, the slide opts into its own audio (default: muted).</summary>
    [JsonPropertyName("audio")]
    public bool Audio { get; set; }
}

public enum SlideType { Image, Video, Html }
