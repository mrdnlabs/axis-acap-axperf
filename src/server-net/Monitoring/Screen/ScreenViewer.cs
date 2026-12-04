using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
namespace Axperf.Server.Monitoring.Screen;

/// <summary>
/// Instrumented viewer without a client integration: reads the device's <c>%H:%M:%S.%f</c> text overlay
/// off this PC's screen (e.g. an ACS Pro live view) and reports each newly displayed frame's source time
/// and display time. This is displayed-frame age of the real viewer, including its decode/render queue.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ScreenViewer(MonitorOptions options, string evidenceDirectory,
    Action<DateTimeOffset, DateTimeOffset> onFrame, Action<string, string> onEvent, Action<int[]?> onRegion)
{
    private readonly OverlayReader reader = OverlayReader.WithDefaultTemplates();
    private readonly ReadingGate gate = new();
    public long Reads { get; private set; }
    public long Unreadable { get; private set; }
    public long Rejected { get; private set; }

    public Task RunAsync(CancellationToken ct) => Task.Factory.StartNew(() => Loop(ct), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private void Loop(CancellationToken ct)
    {
        DesktopDuplication? dup = null;
        int[]? region = options.ScreenRegion?.ToArray();
        bool auto = region is null;
        string? lastText = null;
        var clock = Stopwatch.StartNew();
        double unreadableSince = -1, lastSave = -100, lastMissing = -100, lastReset = -100;
        int saved = 0;
        Directory.CreateDirectory(evidenceDirectory);
        while (!ct.IsCancellationRequested)
        {
            var loopStart = clock.Elapsed.TotalSeconds;
            try
            {
                dup ??= new DesktopDuplication(options.ScreenOutput);
                if (region is null)
                {
                    var full = dup.Grab(0, 0, dup.Width, dup.Height, 500);
                    if (full is null) continue;
                    region = reader.Locate(full);
                    if (region is null)
                    {
                        if (clock.Elapsed.TotalSeconds - lastMissing > 30) { lastMissing = clock.Elapsed.TotalSeconds; onEvent("screen_overlay_missing", $"No HH:MM:SS.ff overlay box visible on screen output {options.ScreenOutput}; bring the live view to the front"); }
                        Thread.Sleep(1000); continue;
                    }
                    onRegion(region); onEvent("screen_overlay_located", $"Overlay box at x={region[0]} y={region[1]} {region[2]}x{region[3]} on output {options.ScreenOutput}");
                }
                var img = dup.Grab(region[0], region[1], region[2], region[3], 150);
                if (img is null) continue; // nothing new was presented
                // display time = when DXGI presented this desktop image, not when this thread got to it
                var now = dup.PresentedUtc(DateTimeOffset.UtcNow, Stopwatch.GetTimestamp());
                var text = reader.Read(img, out var worst);
                if (text is null || worst > reader.LowConfidence)
                {
                    Unreadable++;
                    var t = clock.Elapsed.TotalSeconds;
                    if (unreadableSince < 0) unreadableSince = t;
                    if (t - lastSave >= 10 && saved < 100)
                    {
                        lastSave = t; saved++;
                        try { File.WriteAllBytes(Path.Combine(evidenceDirectory, $"unreadable-{now.ToLocalTime():yyyyMMdd-HHmmss-fff}.png"), img.ToPng()); } catch (IOException) { }
                    }
                    if (auto && t - unreadableSince > 10) { region = null; onRegion(null); onEvent("screen_overlay_lost", "Overlay unreadable for 10 s (covered, moved or view changed); locating again"); unreadableSince = -1; }
                    continue;
                }
                unreadableSince = -1; Reads++;
                if (text == lastText) continue; // same video frame still on screen
                lastText = text;
                if (OverlayReader.SourceUtc(text, now, TimeZoneInfo.Local) is not { } source) continue;
                switch (gate.Offer(source, now))
                {
                    case ReadingGate.Verdict.Accept: onFrame(source, now); break;
                    case ReadingGate.Verdict.AcceptJump: onEvent("screen_time_jump", $"Overlay time jumped (display age changed by {gate.LastJumpMs:+0;-0} ms) and was confirmed by the next reading"); onFrame(source, now); break;
                    case ReadingGate.Verdict.Hold: Rejected++; break;
                }
            }
            catch (COMException ex)
            {
                // desktop switch (UAC/lock screen), resolution change, or another duplication limit: recreate
                dup?.Dispose(); dup = null;
                if (clock.Elapsed.TotalSeconds - lastReset > 30) { lastReset = clock.Elapsed.TotalSeconds; onEvent("screen_capture_reset", $"Screen capture interrupted (0x{ex.HResult:X8}); retrying"); }
                Thread.Sleep(500);
            }
            catch (ArgumentOutOfRangeException)
            {
                onEvent("screen_region_invalid", "Overlay region lies outside the monitor" + (auto ? "; locating again" : "; fix the configured region"));
                region = auto ? null : region; if (!auto) Thread.Sleep(5000);
            }
            // cap at ~40 reads/s: enough to time 15–30 fps displays, light on CPU
            var spent = clock.Elapsed.TotalSeconds - loopStart;
            if (spent < 0.025) Thread.Sleep(TimeSpan.FromSeconds(0.025 - spent));
        }
        dup?.Dispose();
    }
}
