using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace ShowApp.Models;

/// <summary>
/// A deck = one band's set (or the intermission). Mirrors content/decks/*.json.
/// </summary>
public sealed class Deck
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "Deck";

    /// <summary>When true, the deck advances on a timer (intermission-style).</summary>
    [JsonPropertyName("autoAdvance")]
    public bool AutoAdvance { get; set; }

    /// <summary>When true, auto-advance wraps from the last slide back to the first.</summary>
    [JsonPropertyName("loop")]
    public bool Loop { get; set; } = true;

    /// <summary>Default hold time (ms) for slides without their own durationMs.</summary>
    [JsonPropertyName("defaultDurationMs")]
    public int DefaultDurationMs { get; set; } = 8000;

    /// <summary>
    /// Back-compat: the original "autoLoop" flag meant "auto-advance AND loop".
    /// Reading it sets both AutoAdvance and Loop. Not re-serialized (the new
    /// fields are written instead) but harmless if still present in old files.
    /// </summary>
    [JsonPropertyName("autoLoop")]
    public bool AutoLoop
    {
        get => AutoAdvance && Loop;
        set { if (value) { AutoAdvance = true; Loop = true; } }
    }

    [JsonPropertyName("settings")]
    public DeckSettings Settings { get; set; } = new();

    [JsonPropertyName("slides")]
    public List<Slide> Slides { get; set; } = new();

    /// <summary>Set if this deck failed to load — rendered as a placeholder, never crashes.</summary>
    [JsonIgnore]
    public string? LoadError { get; set; }

    /// <summary>Absolute path to the deck's JSON file (for saving edits back).</summary>
    [JsonIgnore]
    public string? SourcePath { get; set; }
}

public sealed class DeckSettings
{
    /// <summary>"fade" | "cut"</summary>
    [JsonPropertyName("transition")]
    public string Transition { get; set; } = "fade";

    [JsonPropertyName("transitionMs")]
    public int TransitionMs { get; set; } = 400;
}

/// <summary>The top-level library (content/show.json): a title + ordered deck references.</summary>
public sealed class Library
{
    [JsonPropertyName("title")]
    public string Title { get; set; } = "Untitled Show";

    [JsonPropertyName("decks")]
    public List<DeckRef> Decks { get; set; } = new();

    /// <summary>Reusable countdowns, controlled from the Timer pane.</summary>
    [JsonPropertyName("countdowns")]
    public List<Countdown> Countdowns { get; set; } = new();

    /// <summary>
    /// Back-compat: the old per-band "schedule" array. On load, entries are
    /// migrated into Countdowns (see LibraryLoader). Not re-serialized.
    /// </summary>
    [JsonPropertyName("schedule")]
    public List<LegacyScheduleEntry>? Schedule { get; set; }
}

/// <summary>
/// A reusable countdown. Two triggers (both manual, from the Timer pane):
///   Arm  -> counts down to TargetTime (today's wall clock)
///   Start-> runs ManualMinutes from now
/// Only one countdown runs at a time. At 0:00, CueDeckId (if set) is cued.
/// No band/intermission concepts — fully generic.
/// </summary>
public sealed class Countdown
{
    /// <summary>Free-text name, e.g. "Before Set 2", "Dinner break".</summary>
    [JsonPropertyName("name")]
    public string Name { get; set; } = "Countdown";

    /// <summary>Overlay message shown on the output, e.g. "Next set in".</summary>
    [JsonPropertyName("message")]
    public string Message { get; set; } = "";

    /// <summary>Target wall-clock time "HH:mm" (24h, today) for the Arm trigger.</summary>
    [JsonPropertyName("targetTime")]
    public string? TargetTime { get; set; }

    /// <summary>Duration (minutes) for the manual Start trigger.</summary>
    [JsonPropertyName("manualMinutes")]
    public int ManualMinutes { get; set; } = 10;

    /// <summary>
    /// What happens at 0:00:
    ///   "cue"   — cue the deck named by CueDeckId (start that slideshow)
    ///   "hold"  — keep showing whatever is currently live (do nothing)
    ///   "black" — fade the output to black
    /// </summary>
    [JsonPropertyName("endAction")]
    public string EndAction { get; set; } = "hold";

    /// <summary>Deck to cue at 0:00 when EndAction == "cue".</summary>
    [JsonPropertyName("cueDeckId")]
    public string? CueDeckId { get; set; }

    /// <summary>
    /// Where the overlay sits on the output: vertical "top|center|bottom" +
    /// horizontal "left|center|right", e.g. "bottom-center" (default).
    /// </summary>
    [JsonPropertyName("position")]
    public string Position { get; set; } = "bottom-center";
}

/// <summary>Old per-band schedule entry, kept only for migration on load.</summary>
public sealed class LegacyScheduleEntry
{
    [JsonPropertyName("band")] public string Band { get; set; } = "";
    [JsonPropertyName("deckId")] public string DeckId { get; set; } = "";
    [JsonPropertyName("intermissionDeckId")] public string IntermissionDeckId { get; set; } = "";
    [JsonPropertyName("message")] public string Message { get; set; } = "";
    [JsonPropertyName("startTime")] public string? StartTime { get; set; }
    [JsonPropertyName("fallbackMinutes")] public int FallbackMinutes { get; set; } = 10;
}

public sealed class DeckRef
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    /// <summary>Path to the deck file, relative to the content root.</summary>
    [JsonPropertyName("src")]
    public string Src { get; set; } = "";
}
