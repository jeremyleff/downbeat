using System;
using System.IO;
using System.Windows;
using ShowApp.Services;
using Application = System.Windows.Application;

namespace ShowApp;

/// <summary>
/// App startup: locate the content root, load the library, build the shared
/// ShowController (recovering persisted LIVE state), then show the operator.
/// </summary>
public partial class App : Application
{
    private static void CrashLog(Exception? ex, string source)
    {
        try
        {
            System.IO.File.AppendAllText(
                System.IO.Path.Combine(System.IO.Path.GetTempPath(), "downbeat-crash.txt"),
                $"=== {DateTime.Now:HH:mm:ss} [{source}] ===\n{ex}\n\n");
        }
        catch { }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // Safety net: if the output window's Closed handler didn't run (abrupt
        // shutdown), still restore sleep/lock + notifications on the way out.
        PresentationGuard.Disable();
        base.OnExit(e);
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Start a fresh perf-log run so slide-change timings are captured to a
        // file the operator can read from a normal (non-debugger) launch.
        PerfLog.Banner($"Downbeat launch (perf log: {PerfLog.LogPath})");

        // Log ANY unhandled exception (incl. WebView2 composition crashes) so we
        // can see the real stack instead of a generic native fault.
        AppDomain.CurrentDomain.UnhandledException += (_, ev) => CrashLog(ev.ExceptionObject as Exception, "AppDomain");
        DispatcherUnhandledException += (_, ev) => { CrashLog(ev.Exception, "Dispatcher"); };
        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, ev) => CrashLog(ev.Exception, "Task");

        try
        {
            // Resolve the show to load; if nothing is configured yet (first run,
            // or the remembered show is on an unplugged drive), prompt the operator
            // to pick a show.json rather than failing to launch.
            string contentRoot, libraryFile;
            try
            {
                (contentRoot, libraryFile) = ResolveContentRoot();
            }
            catch (DirectoryNotFoundException)
            {
                var picked = PromptForShow();
                if (picked is null) { Shutdown(0); return; }
                contentRoot = Path.GetDirectoryName(picked)!;
                libraryFile = Path.GetFileName(picked);
            }

            var loader = new LibraryLoader(contentRoot);
            var library = await loader.LoadAsync(libraryFile);

            // Remember this show so the next launch reloads it automatically.
            var ui = UiSettings.Load();
            ui.LastShowPath = Path.Combine(contentRoot, libraryFile);
            ui.Save();

            var recovered = ShowStateStore.Load();
            var controller = new ShowController(library, recovered);

            var operatorWindow = new OperatorWindow(controller);
            operatorWindow.Show();
        }
        catch (Exception ex)
        {
            try
            {
                System.IO.File.WriteAllText(
                    System.IO.Path.Combine(System.IO.Path.GetTempPath(), "showapp-startup-error.txt"),
                    ex.ToString());
            }
            catch { }
            MessageBox.Show(
                $"Failed to start Downbeat:\n\n{ex.Message}",
                "Downbeat", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    /// <summary>
    /// Decide which show to load and return its (contentRoot, libraryFileName).
    ///
    /// Priority:
    ///  1) The last show the operator opened via File → Open Show… (remembered in
    ///     UiSettings.LastShowPath) — this is what makes the app auto-reload the
    ///     same show across restarts. Its folder becomes the content root and its
    ///     filename the library file (usually show.json, but any name works).
    ///  2) A 'content' folder next to the executable (packaged layout).
    ///  3) Walking up from the exe dir for a sibling 'content/show.json' (dev layout).
    ///
    /// Returns the content root and the library filename to load within it.
    /// </summary>
    private static (string contentRoot, string libraryFile) ResolveContentRoot()
    {
        // 1) Last-opened show (auto-reload). Skip silently if it's gone missing
        //    (e.g. an unplugged drive) so the app still starts from the fallbacks.
        var last = UiSettings.Load().LastShowPath;
        if (!string.IsNullOrWhiteSpace(last) && File.Exists(last))
        {
            var root = Path.GetDirectoryName(Path.GetFullPath(last));
            if (root is not null && Directory.Exists(root))
                return (root, Path.GetFileName(last));
        }

        // 2) Next to the executable (packaged layout).
        var exeDir = AppContext.BaseDirectory;
        var candidate = Path.Combine(exeDir, "content");
        if (Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, "show.json")))
            return (candidate, "show.json");

        // 3) Walk up from the exe dir looking for a sibling 'content' folder
        //    (covers bin/Debug/net10.0-windows -> project -> show-app/content).
        var dir = new DirectoryInfo(exeDir);
        while (dir is not null)
        {
            var c = Path.Combine(dir.FullName, "content");
            if (Directory.Exists(c) && File.Exists(Path.Combine(c, "show.json")))
                return (c, "show.json");
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException(
            "No show found. Use File → Open Show… to pick a show.json, or place a " +
            "'content' folder (with show.json) next to the app.");
    }

    /// <summary>
    /// Show an Open-file dialog for a show.json. Returns the chosen path, or null
    /// if the operator cancels. Used at startup when no show is configured yet.
    /// </summary>
    private static string? PromptForShow()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Open Show — pick a show.json",
            Filter = "Show library (show.json)|show.json|JSON files (*.json)|*.json|All files (*.*)|*.*",
            CheckFileExists = true
        };
        return dlg.ShowDialog() == true ? dlg.FileName : null;
    }
}
