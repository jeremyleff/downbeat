using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ShowApp.Services;

/// <summary>Minimal recoverable LIVE state — the WPF analog of localStorage.</summary>
public sealed class ShowState
{
    [JsonPropertyName("liveDeckId")]
    public string? LiveDeckId { get; set; }

    [JsonPropertyName("liveSlideIndex")]
    public int LiveSlideIndex { get; set; }

    [JsonPropertyName("blackout")]
    public bool Blackout { get; set; }
}

/// <summary>
/// Persists LIVE state to a JSON file under %LocalAppData%\ShowApp so an
/// accidental restart during the show resumes exactly where it was.
/// Writes are best-effort and never throw into the show.
/// </summary>
public static class ShowStateStore
{
    private static readonly string Dir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ShowApp");

    private static readonly string FilePath = Path.Combine(Dir, "state.json");

    public static void Save(ShowState state)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(state));
        }
        catch
        {
            // Never let a persistence failure disrupt the live show.
        }
    }

    public static ShowState? Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return null;
            return JsonSerializer.Deserialize<ShowState>(File.ReadAllText(FilePath));
        }
        catch
        {
            return null;
        }
    }
}
