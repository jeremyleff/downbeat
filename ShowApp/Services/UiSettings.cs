using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ShowApp.Services;

/// <summary>
/// Persisted operator UI preferences (window geometry, pane + thumbnail sizes)
/// kept across runs. Stored alongside the recoverable show state under
/// %LocalAppData%\ShowApp. Best-effort: load/save never throw into the UI.
/// </summary>
public sealed class UiSettings
{
    [JsonPropertyName("windowWidth")] public double WindowWidth { get; set; } = 1200;
    [JsonPropertyName("windowHeight")] public double WindowHeight { get; set; } = 780;
    [JsonPropertyName("windowLeft")] public double? WindowLeft { get; set; }
    [JsonPropertyName("windowTop")] public double? WindowTop { get; set; }
    [JsonPropertyName("maximized")] public bool Maximized { get; set; }

    [JsonPropertyName("leftPaneWidth")] public double LeftPaneWidth { get; set; } = 220;
    [JsonPropertyName("thumbWidth")] public double ThumbWidth { get; set; } = 200;

    /// <summary>
    /// Which monitor the audience output opens on, as a Windows display
    /// DeviceName (e.g. "\\.\DISPLAY2"). Null = automatic (the screen opposite
    /// the operator). If the saved display isn't present, falls back to automatic.
    /// </summary>
    [JsonPropertyName("outputScreen")] public string? OutputScreenDeviceName { get; set; }

    /// <summary>Whether the audience output window was open; if true, it's
    /// reopened automatically on next launch (on its saved display).</summary>
    [JsonPropertyName("outputOpen")] public bool OutputOpen { get; set; }

    /// <summary>
    /// Absolute path to the last-opened show.json. On startup the app reloads this
    /// show automatically (see App.ResolveContentRoot); null until the operator
    /// opens a show via File → Open Show….
    /// </summary>
    [JsonPropertyName("lastShowPath")] public string? LastShowPath { get; set; }

    /// <summary>Recently-opened show.json paths, most-recent first (for File → Open Recent).</summary>
    [JsonPropertyName("recentShows")] public List<string> RecentShows { get; set; } = new();

    /// <summary>Record a show path as most-recently-used: dedupe, move to front, cap at 8.</summary>
    public void PushRecentShow(string path)
    {
        RecentShows.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        RecentShows.Insert(0, path);
        if (RecentShows.Count > 8) RecentShows.RemoveRange(8, RecentShows.Count - 8);
        LastShowPath = path;
    }

    private static readonly string Dir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ShowApp");
    private static readonly string FilePath = Path.Combine(Dir, "ui-settings.json");

    public static UiSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<UiSettings>(File.ReadAllText(FilePath)) ?? new UiSettings();
        }
        catch { }
        return new UiSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this));
        }
        catch { }
    }
}
