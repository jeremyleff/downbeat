using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using ShowApp.Models;

namespace ShowApp.Services;

/// <summary>
/// Loads the deck library and every deck from the content root.
/// A deck that fails to load becomes a labeled placeholder (LoadError set)
/// rather than taking down the whole library — reliability first.
/// </summary>
public sealed class LibraryLoader
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    /// <summary>Absolute path to the folder containing show.json, decks/, media/, slides/.</summary>
    public string ContentRoot { get; }

    public LibraryLoader(string contentRoot)
    {
        ContentRoot = contentRoot;
    }

    public async Task<LoadedLibrary> LoadAsync(string libraryFileName = "show.json")
    {
        var libraryPath = Path.Combine(ContentRoot, libraryFileName);
        Library index;
        try
        {
            await using var fs = File.OpenRead(libraryPath);
            index = await JsonSerializer.DeserializeAsync<Library>(fs, JsonOpts)
                    ?? new Library();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Failed to load library '{libraryPath}': {ex.Message}", ex);
        }

        var decks = new List<Deck>();
        foreach (var dref in index.Decks)
        {
            decks.Add(await LoadDeckAsync(dref));
        }

        // Migrate any legacy per-band schedule entries into the new countdowns.
        var countdowns = new List<Models.Countdown>(index.Countdowns);
        if (index.Schedule is { Count: > 0 })
        {
            foreach (var s in index.Schedule)
            {
                countdowns.Add(new Models.Countdown
                {
                    Name = string.IsNullOrWhiteSpace(s.Band) ? "Countdown" : s.Band,
                    Message = s.Message,
                    TargetTime = s.StartTime,
                    ManualMinutes = s.FallbackMinutes,
                    CueDeckId = string.IsNullOrWhiteSpace(s.DeckId) ? null : s.DeckId
                });
            }
        }

        return new LoadedLibrary(index.Title, decks, ContentRoot, countdowns)
        {
            LibraryPath = libraryPath,
            DeckRefs = index.Decks
        };
    }

    private async Task<Deck> LoadDeckAsync(DeckRef dref)
    {
        var deckPath = Path.Combine(ContentRoot, dref.Src.Replace('/', Path.DirectorySeparatorChar));
        try
        {
            Deck deck;
            await using (var fs = File.OpenRead(deckPath))
            {
                deck = await JsonSerializer.DeserializeAsync<Deck>(fs, JsonOpts) ?? new Deck();
            }
            // Reconcile ids/names with the library entry.
            if (string.IsNullOrWhiteSpace(deck.Id)) deck.Id = dref.Id;
            if (string.IsNullOrWhiteSpace(deck.Name)) deck.Name = dref.Name ?? dref.Id;
            deck.SourcePath = deckPath;
            return deck;
        }
        catch (Exception ex)
        {
            return new Deck
            {
                Id = dref.Id,
                Name = dref.Name ?? dref.Id,
                SourcePath = deckPath,
                LoadError = ex.Message
            };
        }
    }

    private static readonly JsonSerializerOptions SaveOpts = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>
    /// Persist a deck back to its JSON file (e.g. after an inline slide rename).
    /// Best-effort: returns false on failure rather than throwing into the UI.
    /// </summary>
    public static bool SaveDeck(Deck deck)
    {
        if (string.IsNullOrEmpty(deck.SourcePath)) return false;
        try
        {
            var json = JsonSerializer.Serialize(deck, SaveOpts);
            File.WriteAllText(deck.SourcePath, json);
            return true;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>An in-memory loaded library plus the content root for resolving slide paths.</summary>
public sealed class LoadedLibrary
{
    public string Title { get; }

    /// <summary>
    /// The ordered decks shown in the operator's DeckList. Observable + mutable so
    /// the UI can reorder / add / remove playlists live; show.json's decks[] is
    /// rebuilt from this collection's current order on Save().
    /// </summary>
    public System.Collections.ObjectModel.ObservableCollection<Deck> Decks { get; }
    public string ContentRoot { get; }

    /// <summary>Mutable countdowns — edited via the Countdowns editor, persisted to show.json.</summary>
    public List<Models.Countdown> Countdowns { get; }

    /// <summary>Absolute path to show.json (for saving back).</summary>
    public string? LibraryPath { get; init; }

    /// <summary>
    /// The deck references originally loaded from show.json. Kept only to recover
    /// each deck's src path + optional name override when re-serializing; deck
    /// ORDER and membership come from <see cref="Decks"/>, not this list.
    /// </summary>
    public IReadOnlyList<Models.DeckRef> DeckRefs { get; init; } = System.Array.Empty<Models.DeckRef>();

    public LoadedLibrary(string title, IReadOnlyList<Deck> decks, string contentRoot,
                         IEnumerable<Models.Countdown>? countdowns = null)
    {
        Title = title;
        Decks = new System.Collections.ObjectModel.ObservableCollection<Deck>(decks);
        ContentRoot = contentRoot;
        Countdowns = countdowns is null ? new() : new List<Models.Countdown>(countdowns);
    }

    /// <summary>
    /// show.json src path for a deck: derived from its SourcePath relative to the
    /// content root (forward-slashed), falling back to the original DeckRef src.
    /// </summary>
    private string DeckSrc(Deck deck)
    {
        if (!string.IsNullOrEmpty(deck.SourcePath))
        {
            var rel = Path.GetRelativePath(ContentRoot, deck.SourcePath!);
            return rel.Replace('\\', '/');
        }
        var refMatch = System.Linq.Enumerable.FirstOrDefault(DeckRefs, r => r.Id == deck.Id);
        return refMatch?.Src ?? ("decks/" + deck.Id + ".json");
    }

    public Deck? FindDeck(string? id) =>
        id is null ? null : System.Linq.Enumerable.FirstOrDefault(Decks, d => d.Id == id);

    /// <summary>Resolve a slide's relative src to an absolute path under the content root.</summary>
    public string ResolvePath(string relativeSrc) =>
        Path.GetFullPath(Path.Combine(ContentRoot, relativeSrc.Replace('/', Path.DirectorySeparatorChar)));

    /// <summary>
    /// Resolve a slide's relative src to the virtual-host URL used to navigate
    /// HTML slides in the WebViews (https://show.local/&lt;src&gt;). Loading over
    /// this mapped origin (instead of file://) lets slides reference sibling
    /// media by URL and keeps documents small. See <see cref="WebViewEnv"/>.
    /// </summary>
    public string ResolveUrl(string relativeSrc) =>
        WebViewEnv.BaseUrl + relativeSrc.Replace('\\', '/').TrimStart('/');

    /// <summary>Persist title + deck refs + countdowns back to show.json. Best-effort.
    /// The decks[] array is rebuilt from the live Decks collection so reorder /
    /// add / remove are captured.</summary>
    public bool Save()
    {
        if (string.IsNullOrEmpty(LibraryPath)) return false;
        try
        {
            var index = new Models.Library
            {
                Title = Title,
                Decks = System.Linq.Enumerable.ToList(
                    System.Linq.Enumerable.Select(Decks, d => new Models.DeckRef
                    {
                        Id = d.Id,
                        Name = d.Name,
                        Src = DeckSrc(d)
                    })),
                Countdowns = new List<Models.Countdown>(Countdowns)
            };
            var opts = new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            };
            File.WriteAllText(LibraryPath, JsonSerializer.Serialize(index, opts));
            return true;
        }
        catch
        {
            return false;
        }
    }
}
