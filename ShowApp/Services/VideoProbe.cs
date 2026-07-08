using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ShowApp.Services;

/// <summary>
/// Reads a video's duration and captures a representative poster frame
/// (seeked in, NOT the first frame — which is often black/blank). Uses WPF's
/// MediaPlayer off-screen. Runs on the UI thread (MediaPlayer requirement).
/// </summary>
public static class VideoProbe
{
    public sealed record Result(TimeSpan Duration, string? PosterPath);

    /// <summary>
    /// Probe a video: returns its duration and writes a poster PNG next to it
    /// (posterPath). posterPath is null if the frame couldn't be captured.
    /// </summary>
    public static Task<Result> ProbeAsync(string videoPath, string posterPath)
    {
        var tcs = new TaskCompletionSource<Result>();
        var player = new MediaPlayer { Volume = 0, ScrubbingEnabled = true };
        TimeSpan duration = TimeSpan.Zero;
        bool done = false;

        void Finish(string? poster)
        {
            if (done) return;
            done = true;
            try { player.Close(); } catch { }
            tcs.TrySetResult(new Result(duration, poster));
        }

        player.MediaOpened += (_, _) =>
        {
            try
            {
                duration = player.NaturalDuration.HasTimeSpan
                    ? player.NaturalDuration.TimeSpan : TimeSpan.Zero;

                // Seek to a representative point: 10% in, clamped to [1s, 3s]
                // (avoids the often-black first frame; stays early for short clips).
                var seek = duration.TotalSeconds > 0
                    ? TimeSpan.FromSeconds(Math.Min(3.0, Math.Max(1.0, duration.TotalSeconds * 0.1)))
                    : TimeSpan.FromSeconds(1);
                if (seek > duration) seek = TimeSpan.FromMilliseconds(duration.TotalMilliseconds / 2);
                player.Position = seek;

                // Give the decoder a moment to land on the seeked frame, then grab it.
                var t = new System.Windows.Threading.DispatcherTimer
                { Interval = TimeSpan.FromMilliseconds(300) };
                t.Tick += (_, _) =>
                {
                    t.Stop();
                    string? poster = null;
                    try
                    {
                        int w = player.NaturalVideoWidth > 0 ? player.NaturalVideoWidth : 1280;
                        int h = player.NaturalVideoHeight > 0 ? player.NaturalVideoHeight : 720;
                        var dv = new DrawingVisual();
                        using (var dc = dv.RenderOpen())
                            dc.DrawVideo(player, new Rect(0, 0, w, h));
                        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
                        rtb.Render(dv);
                        var enc = new PngBitmapEncoder();
                        enc.Frames.Add(BitmapFrame.Create(rtb));
                        using var fs = File.Create(posterPath);
                        enc.Save(fs);
                        poster = posterPath;
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"[videoprobe] poster failed: {ex.Message}");
                    }
                    Finish(poster);
                };
                t.Start();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[videoprobe] {ex.Message}");
                Finish(null);
            }
        };

        player.MediaFailed += (_, e) =>
        {
            System.Diagnostics.Debug.WriteLine($"[videoprobe] media failed: {e.ErrorException?.Message}");
            Finish(null);
        };

        // Safety timeout so a bad file can't hang the drop.
        var timeout = new System.Windows.Threading.DispatcherTimer
        { Interval = TimeSpan.FromSeconds(8) };
        timeout.Tick += (_, _) => { timeout.Stop(); Finish(null); };
        timeout.Start();

        try { player.Open(new Uri(videoPath)); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[videoprobe] open: {ex.Message}"); Finish(null); }

        return tcs.Task;
    }
}
