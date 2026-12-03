using System;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace ShowApp.Services;

/// <summary>
/// Lightweight performance/timing log for diagnosing slide-change latency.
///
/// Writes timestamped entries to <c>%TEMP%\downbeat-perf.log</c> (and also to
/// the debugger via Debug.WriteLine). Unlike Debug.WriteLine alone, the file is
/// readable from a normal (non-debugger) run of the packaged app, so the
/// operator can capture timings during a real show and hand them back.
///
/// Two ways to use it:
///   PerfLog.Mark("cue: Next pressed");                 // a point event
///   using (PerfLog.Time("output: navigate combined"))  // a timed span
///   { ...work... }                                     // logs elapsed on dispose
///
/// Everything is best-effort and swallows its own errors — logging must never
/// affect the show. Enabled by default; toggle with PerfLog.Enabled or the
/// DOWNBEAT_PERFLOG=0 environment variable.
/// </summary>
public static class PerfLog
{
    /// <summary>Master switch. Set DOWNBEAT_PERFLOG=0 to disable at launch.</summary>
    public static bool Enabled { get; set; } =
        !string.Equals(Environment.GetEnvironmentVariable("DOWNBEAT_PERFLOG"), "0",
                       StringComparison.OrdinalIgnoreCase);

    public static string LogPath { get; } =
        Path.Combine(Path.GetTempPath(), "downbeat-perf.log");

    // Process-wide clock so every entry shares one monotonic origin; the wall
    // time is still printed for correlating with the operator's actions.
    private static readonly Stopwatch _clock = Stopwatch.StartNew();
    private static readonly object _gate = new();

    /// <summary>Record a point-in-time event.</summary>
    public static void Mark(string message)
    {
        if (!Enabled) return;
        Write($"{Now()}  +{_clock.ElapsedMilliseconds,7}ms  {message}");
    }

    /// <summary>
    /// Begin a timed span. Dispose the returned handle to log the elapsed ms.
    /// Intended for a `using` block around the work being measured.
    /// </summary>
    public static Span Time(string message) => new(message);

    public readonly struct Span : IDisposable
    {
        private readonly string _message;
        private readonly long _startTicks;

        internal Span(string message)
        {
            _message = message;
            _startTicks = Enabled ? _clock.ElapsedTicks : 0;
            if (Enabled) Write($"{Now()}  +{_clock.ElapsedMilliseconds,7}ms  ▶ {message}");
        }

        public void Dispose()
        {
            if (!Enabled) return;
            double ms = (_clock.ElapsedTicks - _startTicks) * 1000.0 / Stopwatch.Frequency;
            Write($"{Now()}  +{_clock.ElapsedMilliseconds,7}ms  ✔ {_message}  [{ms:F1} ms]");
        }
    }

    private static string Now() => DateTime.Now.ToString("HH:mm:ss.fff");

    private static void Write(string line)
    {
        try
        {
            Debug.WriteLine("[perf] " + line);
            lock (_gate)
                File.AppendAllText(LogPath, line + Environment.NewLine, Encoding.UTF8);
        }
        catch { /* logging must never break the show */ }
    }

    /// <summary>Write a banner (e.g. at app start) so runs are separable in the file.</summary>
    public static void Banner(string message)
    {
        if (!Enabled) return;
        Write("");
        Write($"========== {message} — {DateTime.Now:yyyy-MM-dd HH:mm:ss} ==========");
    }
}
