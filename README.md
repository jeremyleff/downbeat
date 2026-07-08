# Downbeat

A live show-control app for running slideshow "decks" to an audience output
(second monitor / projector), built for the AKAA Reunion. WPF + WebView2.

## Download & run (for operators)

1. Go to the [**Releases**](../../releases) page and download the latest
   `Downbeat-v<version>-win-x64.zip`.
2. Unzip it anywhere (e.g. your Desktop).
3. Run **`Downbeat.exe`**.

That's it — the build is **self-contained**, so you do **not** need to install
.NET. Windows may show a SmartScreen "unknown publisher" prompt the first time;
click **More info → Run anyway**.

### Requirements

- **Windows 10 (64-bit) or Windows 11.**
- **WebView2 Runtime** — pre-installed on Windows 11 and current Windows 10. If
  slides show up blank, install it (free, from Microsoft):
  <https://developer.microsoft.com/microsoft-edge/webview2/> → "Evergreen
  Standalone Installer".

### Loading a show

Downbeat ships **without** show content — the app and the slides are separate.
On first run, use **File → Open Show…** (Ctrl+O) and pick a `show.json`
(for the reunion, that's on the shared Drive under
`2026 AKAA Reunion Slides\Downbeat\show.json`). Downbeat remembers it and
reopens the same show automatically next launch. Switch shows anytime from
**File → Open Recent**.

## Building a release (for developers)

You need the **.NET 10 SDK**. From the repo root:

```powershell
./build.ps1                 # uses the <Version> in ShowApp/ShowApp.csproj
./build.ps1 -Version 1.2.0  # override the version
```

This produces `dist/Downbeat-v<version>-win-x64.zip` — a self-contained,
single-file, Windows x64 build. `dist/` is git-ignored; ship the zip via a
GitHub Release (see [build/RELEASE.md](build/RELEASE.md)).

## Developing

```powershell
dotnet build ShowApp/ShowApp.csproj    # or use the VS Code "build Downbeat" task / F5
```

Dev builds auto-locate a `content/` folder next to (or above) the exe if one
exists; otherwise the app prompts for a show, same as a release build.
