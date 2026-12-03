using System;
using ShowApp.Models;

namespace ShowApp.Services;

/// <summary>
/// The single source of truth for LIVE state, shared in-process between the
/// operator and output windows. Replaces the web prototype's BroadcastChannel:
/// both windows hold a reference to the same controller, the operator mutates
/// it, and the output subscribes to LiveChanged.
///
/// Two cursors:
///   LIVE    — what the audience sees (LiveDeckId/LiveSlideIndex + Blackout).
///   PREVIEW — which deck the operator is browsing (operator-local; not here).
/// PREVIEW lives in the operator window only; this controller is LIVE-only,
/// which keeps the audience-facing state minimal and recoverable.
/// </summary>
public sealed class ShowController
{
    public LoadedLibrary Library { get; private set; }

    public string? LiveDeckId { get; private set; }
    public int LiveSlideIndex { get; private set; }
    public bool Blackout { get; private set; }

    /// <summary>Raised whenever LIVE state changes. Output renders on this.</summary>
    public event Action? LiveChanged;

    /// <summary>Raised when only blackout toggles (output can fast-path this).</summary>
    public event Action<bool>? BlackoutChanged;

    // Auto-advance timer: when the live deck has AutoAdvance, holds each slide
    // for its DurationMs (or the deck default), then advances. Re-armed on every
    // RaiseLive() and paused during blackout.
    private readonly System.Windows.Threading.DispatcherTimer _advanceTimer = new();

    // --- countdown (intermission) ---------------------------------------

    /// <summary>Whether a countdown is currently armed/showing on the output.</summary>
    public bool CountdownActive { get; private set; }
    /// <summary>The per-band message, e.g. "The 70s Band Starts in".</summary>
    public string CountdownMessage { get; private set; } = "";
    /// <summary>Whole seconds remaining (clamped at 0).</summary>
    public int CountdownRemainingSeconds { get; private set; }

    private DateTime _countdownEnd;              // absolute end time
    private string? _countdownBandDeckId;        // deck to auto-cue at 0:00
    private bool _countdownFired;                // auto-cue happens once
    private readonly System.Windows.Threading.DispatcherTimer _countdownTimer =
        new() { Interval = TimeSpan.FromSeconds(1) };

    /// <summary>Raised every countdown tick (and on arm/clear) so the output redraws.</summary>
    public event Action? CountdownChanged;

    // --- video transport -------------------------------------------------
    // The OUTPUT window's MediaElement is the source of truth. Transport commands
    // are raised as events the output applies; the output reports position back
    // via ReportVideoPosition, which fires VideoPositionChanged for the operator.

    public event Action? VideoTogglePlayRequested;
    public event Action? VideoRestartRequested;
    public event Action<double>? VideoSeekRequested;     // fraction 0..1
    public event Action<bool>? VideoSetLoopRequested;
    public event Action? VideoPositionChanged;

    /// <summary>Latest (position, duration, isPlaying) reported by the output.</summary>
    public (TimeSpan Position, TimeSpan Duration, bool IsPlaying) VideoState { get; private set; }

    public void VideoTogglePlay() => VideoTogglePlayRequested?.Invoke();
    public void VideoRestart() => VideoRestartRequested?.Invoke();
    public void VideoSeekFraction(double f) => VideoSeekRequested?.Invoke(f);
    public void VideoSetLoop(bool loop) => VideoSetLoopRequested?.Invoke(loop);

    /// <summary>Output calls this (~4x/sec) to publish its MediaElement state.</summary>
    public void ReportVideoPosition(TimeSpan pos, TimeSpan dur, bool playing)
    {
        VideoState = (pos, dur, playing);
        VideoPositionChanged?.Invoke();
    }

    private void InitAdvanceTimer()
    {
        _advanceTimer.Tick += (_, _) =>
        {
            _advanceTimer.Stop();
            AutoAdvanceStep();
        };
        _countdownTimer.Tick += (_, _) => CountdownTick();
    }

    // --- countdown engine ------------------------------------------------
    // Only ONE countdown runs at a time. Two ways to start one (both manual,
    // from the Timer pane): arm to a wall-clock time, or run a fixed duration.

    /// <summary>Overlay placement of the active countdown, e.g. "bottom-center".</summary>
    public string CountdownPosition { get; private set; } = "bottom-center";

    private string _countdownEndAction = "hold";

    // Core: arm to an absolute end time. endAction = "cue"|"hold"|"black".
    private void ArmCountdown(DateTime end, string message, string endAction, string? cueDeckId, string position)
    {
        _countdownEnd = end;
        CountdownMessage = message;
        _countdownEndAction = string.IsNullOrWhiteSpace(endAction) ? "hold" : endAction;
        _countdownBandDeckId = cueDeckId;
        CountdownPosition = string.IsNullOrWhiteSpace(position) ? "bottom-center" : position;
        _countdownFired = false;
        CountdownActive = true;
        UpdateRemaining();
        _countdownTimer.Start();
        CountdownChanged?.Invoke();
    }

    /// <summary>Arm a countdown to its TargetTime (today). No-op if no valid time.</summary>
    public void ArmToTime(Models.Countdown c)
    {
        var target = ResolveTime(c.TargetTime);
        if (target is null) return;
        ArmCountdown(target.Value, c.Message, c.EndAction, c.CueDeckId, c.Position);
    }

    /// <summary>Start a countdown running ManualMinutes from now.</summary>
    public void StartManual(Models.Countdown c) =>
        ArmCountdown(DateTime.Now.AddMinutes(Math.Max(0, c.ManualMinutes)), c.Message, c.EndAction, c.CueDeckId, c.Position);

    /// <summary>Start an ad-hoc quick countdown: N minutes from now with a message.</summary>
    public void StartQuick(double minutes, string message, string position = "bottom-center") =>
        ArmCountdown(DateTime.Now.AddMinutes(Math.Max(0, minutes)), message, "hold", null, position);

    public void ClearCountdown()
    {
        _countdownTimer.Stop();
        CountdownActive = false;
        CountdownChanged?.Invoke();
    }

    // Parse "HH:mm" into today's DateTime.
    private static DateTime? ResolveTime(string? hhmm)
    {
        if (string.IsNullOrWhiteSpace(hhmm)) return null;
        if (!TimeSpan.TryParse(hhmm, out var t)) return null;
        return DateTime.Today.Add(t);
    }

    private void CountdownTick()
    {
        UpdateRemaining();
        CountdownChanged?.Invoke();

        if (CountdownRemainingSeconds <= 0 && !_countdownFired)
        {
            _countdownFired = true;
            _countdownTimer.Stop();
            ApplyCountdownEndAction();
            // Clear the countdown overlay once the end action has run.
            ClearCountdown();
        }
    }

    // At 0:00, do the configured thing: cue a deck, hold (nothing), or fade to black.
    private void ApplyCountdownEndAction()
    {
        switch (_countdownEndAction)
        {
            case "cue":
                // Never override an active blackout with an auto-cue.
                if (!Blackout && _countdownBandDeckId is not null)
                    Cue(_countdownBandDeckId, 0);
                break;
            case "black":
                Blackout_On();
                break;
            case "hold":
            default:
                // Keep showing whatever is currently live — do nothing.
                break;
        }
    }

    private void UpdateRemaining()
    {
        var secs = (int)Math.Ceiling((_countdownEnd - DateTime.Now).TotalSeconds);
        CountdownRemainingSeconds = Math.Max(0, secs);
    }

    /// <summary>Remaining time for display: "M:SS", or "H:MM:SS" once it's an
    /// hour or more (seconds always shown).</summary>
    public string CountdownText
    {
        get
        {
            int s = CountdownRemainingSeconds;
            return s >= 3600
                ? $"{s / 3600}:{(s % 3600) / 60:00}:{s % 60:00}"
                : $"{s / 60}:{s % 60:00}";
        }
    }

    public ShowController(LoadedLibrary library, ShowState? recovered = null)
    {
        Library = library;
        InitAdvanceTimer();
        // Intentionally do NOT restore a live slide on startup: the output must
        // begin BLACK with nothing on the audience screen until the operator
        // deliberately cues something. (A slide popping onto the projector on
        // launch — even after a crash — is worse than starting black; the
        // operator can re-cue in one click.) `recovered` is still accepted so
        // the operator could pre-select the last deck for quick re-cueing, but
        // LiveDeckId/Blackout start empty/false.
    }

    /// <summary>
    /// Swap in a freshly-loaded library (e.g. after the slide generator rewrote
    /// content on disk) WITHOUT disturbing the audience output. Live state is
    /// tracked by deck id + slide index, so if the live slide still exists in the
    /// new library it keeps showing untouched; LiveChanged is deliberately NOT
    /// raised, so the output never re-navigates or flashes. If the live deck/slide
    /// vanished, we leave the last frame up rather than blacking out — the
    /// operator can re-cue. The auto-advance timer is re-armed for the (possibly
    /// changed) live deck's settings.
    /// </summary>
    public void ReplaceLibrary(LoadedLibrary library)
    {
        Library = library;
        // Re-arm auto-advance against the new live deck's settings (no-op if the
        // live deck is gone). Does not change what's on the output.
        RefreshAutoAdvance();
    }

    public Deck? LiveDeck => Library.FindDeck(LiveDeckId);

    public Slide? LiveSlide
    {
        get
        {
            var deck = LiveDeck;
            if (deck is null || LiveSlideIndex < 0 || LiveSlideIndex >= deck.Slides.Count)
                return null;
            return deck.Slides[LiveSlideIndex];
        }
    }

    // --- transport -------------------------------------------------------

    /// <summary>Promote a specific slide to LIVE (a cue). Cueing always clears blackout.</summary>
    public void Cue(string deckId, int index)
    {
        var deck = Library.FindDeck(deckId);
        if (deck is null) return;
        PerfLog.Mark($"cue: Cue(deck={deckId}, idx={index}){(deckId != LiveDeckId ? " [DECK SWITCH]" : "")}");
        LiveDeckId = deckId;
        LiveSlideIndex = Clamp(index, deck.Slides.Count);
        ClearBlackoutSilently();
        // Countdowns are now manual-only (started from the Timer pane); cueing a
        // deck no longer auto-arms or clears them, so a running countdown keeps
        // ticking over the new slide as expected.
        RaiseLive();
    }

    public void Next()
    {
        var deck = LiveDeck;
        if (deck is null) return;
        PerfLog.Mark($"cue: Next (from idx={LiveSlideIndex})");
        if (LiveSlideIndex < deck.Slides.Count - 1)
        {
            LiveSlideIndex++;
            ClearBlackoutSilently();
            RaiseLive();
        }
        else if (Blackout)
        {
            // At the last slide while blacked out: re-show the current slide.
            ExitBlackoutToCurrentSlide();
        }
    }

    public void Prev()
    {
        if (LiveDeck is null) return;
        PerfLog.Mark($"cue: Prev (from idx={LiveSlideIndex})");
        if (LiveSlideIndex > 0)
        {
            LiveSlideIndex--;
            ClearBlackoutSilently();
            RaiseLive();
        }
        else if (Blackout)
        {
            ExitBlackoutToCurrentSlide();
        }
    }

    /// <summary>
    /// Blackout is a one-way panic action: it goes black and STAYS black.
    /// Pressing it again does nothing. The only way out is to cue a slide.
    /// </summary>
    public void Blackout_On()
    {
        if (Blackout) return; // already black — no-op (not a toggle)
        Blackout = true;
        _advanceTimer.Stop();      // pause auto-advance while blacked out
        SaveState();
        BlackoutChanged?.Invoke(true);
    }

    // Clear blackout state without re-notifying the overlay; the upcoming
    // RaiseLive() render will restore the slide and we update the overlay here.
    private void ClearBlackoutSilently()
    {
        if (!Blackout) return;
        Blackout = false;
        BlackoutChanged?.Invoke(false);
    }

    // When already on the current slide but blacked out, exit blackout and
    // re-render the same slide (covers next/prev at deck ends).
    private void ExitBlackoutToCurrentSlide()
    {
        Blackout = false;
        BlackoutChanged?.Invoke(false);
        RaiseLive();
    }

    // --- auto-advance ----------------------------------------------------

    /// <summary>Re-arm auto-advance after deck settings changed (called by operator).</summary>
    public void RefreshAutoAdvance() => RearmAdvanceTimer();

    // Advance one step under the timer: move next, looping or stopping at the end.
    private void AutoAdvanceStep()
    {
        var deck = LiveDeck;
        if (deck is null || !deck.AutoAdvance || Blackout) return;

        if (LiveSlideIndex < deck.Slides.Count - 1)
        {
            LiveSlideIndex++;
            RaiseLive();
        }
        else if (deck.Loop && deck.Slides.Count > 0)
        {
            LiveSlideIndex = 0;       // wrap to start
            RaiseLive();
        }
        // else: stop-at-end — leave on the last slide, timer stays stopped.
    }

    // (Re)arm the auto-advance timer for the current slide, or stop it if the
    // deck doesn't auto-advance / we're blacked out / it's the last slide of a
    // non-looping deck.
    private void RearmAdvanceTimer()
    {
        _advanceTimer.Stop();
        var deck = LiveDeck;
        if (deck is null || !deck.AutoAdvance || Blackout) return;

        bool atEnd = LiveSlideIndex >= deck.Slides.Count - 1;
        if (atEnd && !deck.Loop) return; // stop at the end

        var slide = LiveSlide;
        int ms = slide?.DurationMs ?? deck.DefaultDurationMs;
        if (ms <= 0) ms = deck.DefaultDurationMs > 0 ? deck.DefaultDurationMs : 8000;
        _advanceTimer.Interval = TimeSpan.FromMilliseconds(ms);
        _advanceTimer.Start();
    }

    // --- persistence -----------------------------------------------------

    private void RaiseLive()
    {
        SaveState();
        LiveChanged?.Invoke();
        RearmAdvanceTimer();   // schedule the next auto-advance for this slide
    }

    private void SaveState()
    {
        ShowStateStore.Save(new ShowState
        {
            LiveDeckId = LiveDeckId,
            LiveSlideIndex = LiveSlideIndex,
            Blackout = Blackout
        });
    }

    private static int Clamp(int index, int count)
    {
        if (count <= 0) return 0;
        if (index < 0) return 0;
        if (index >= count) return count - 1;
        return index;
    }
}
