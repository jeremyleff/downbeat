# Cutting a Downbeat release

How to publish a downloadable build to GitHub Releases.

## Prerequisites

- **.NET 10 SDK** (`dotnet --version` → 10.x)
- **GitHub CLI** (`gh`) authenticated (`gh auth status`)
- A GitHub remote configured (`git remote -v` shows `origin`)

## Steps

1. **Bump the version** in `ShowApp/ShowApp.csproj` (`<Version>`), e.g. `1.1.0`.

2. **Build the distributable:**
   ```powershell
   ./build.ps1
   ```
   Output: `dist/Downbeat-v<version>-win-x64.zip`.

3. **Commit the version bump** and tag:
   ```powershell
   git add ShowApp/ShowApp.csproj
   git commit -m "Release v1.1.0"
   git tag v1.1.0
   git push origin HEAD --tags
   ```

4. **Create the Release and attach the zip:**
   ```powershell
   $v = "1.1.0"
   gh release create "v$v" "dist/Downbeat-v$v-win-x64.zip" `
       --title "Downbeat v$v" `
       --notes "Self-contained Windows x64 build. Unzip and run Downbeat.exe. See README for details."
   ```

   Users can now download from the repo's **Releases** page. The README's
   download link (`../../releases`) points there automatically.

## Notes

- The zip is the **app only** — show content ships separately (operators load a
  `show.json` via File → Open Show).
- `dist/` is git-ignored; the zip lives on the Release, not in repo history.
- The build is self-contained (bundles .NET) and single-file. It targets
  **win-x64**; add another `RuntimeIdentifier` (e.g. `win-arm64`) if needed.
