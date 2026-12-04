namespace Axperf.Server.Monitoring;

/// <summary>A delivery/display pause followed by whatever arrived right after it.</summary>
/// <param name="GapMs">Time between the last frame before the pause and the first frame after it.</param>
/// <param name="BurstFrames">Frames that arrived within one second after the pause ended (including the first).</param>
/// <param name="ExpectedFrames">Frames a steady stream would deliver in that second.</param>
/// <param name="AgeBeforeMs">Image age of the last frame before the pause, when timing was valid.</param>
/// <param name="PeakAgeMs">Highest image age seen inside the burst window.</param>
/// <param name="AgeAfterMs">Image age of the first frame after the burst window: compare with AgeBeforeMs to see a lasting step (ratchet).</param>
public sealed record StallEvent(DateTimeOffset At, string Scope, double GapMs, int BurstFrames, double ExpectedFrames,
    double? AgeBeforeMs, double? PeakAgeMs, double? AgeAfterMs)
{
    public double? AgeStepMs => AgeBeforeMs is { } b && AgeAfterMs is { } a ? a - b : null;
    public string Describe()
    {
        var text = $"{Scope}: no frame for {GapMs:0} ms, then {BurstFrames} frames in 1 s (steady ≈ {ExpectedFrames:0})";
        if (PeakAgeMs is { } p) text += $", peak age {p:0} ms";
        if (AgeStepMs is { } s) text += $", age {AgeBeforeMs:0} → {AgeAfterMs:0} ms ({(s >= 0 ? "+" : "")}{s:0} ms lasting)";
        if (Interpretation is { } i) text += " — " + i;
        return text;
    }
    /// <summary>Plain-language reading of the pattern, when it is unambiguous.</summary>
    public string? Interpretation => AgeStepMs switch
    {
        { } s when s > 0.5 * GapMs && BurstFrames <= Math.Max(2, ExpectedFrames * 1.5) => "paused, then resumed at normal pace without catching up: the delay is now permanent for this session",
        { } s when Math.Abs(s) < Math.Max(100, 0.2 * GapMs) && BurstFrames > ExpectedFrames * 2 => "held frames delivered as a burst; age recovered",
        _ => null
    };
}

/// <summary>Per-second aggregate: every frame counts, not one sample per second.</summary>
public sealed record SecondStats(DateTimeOffset At, string Scope, int Frames, double? MinAgeMs, double? MaxAgeMs, double MaxGapMs);

/// <summary>
/// Pure frame-arrival analysis. The caller supplies a monotonic clock in seconds (wall-clock steps
/// cannot fake a stall) plus the wall time and the frame's image age when known. A stall is a gap of
/// at least <c>thresholdMs</c> and at least 2.5 nominal frame intervals, so low-FPS probes are not
/// flagged for their normal spacing. The event is completed one second after the stall ends, so the
/// burst that follows and the lasting age step are part of the record.
/// </summary>
public sealed class StallDetector
{
    private readonly double thresholdMs;
    private readonly string scope;
    private readonly double[] intervals = new double[64];
    private int intervalCount, intervalNext;
    private double? lastArrival, lastAge;
    private Pending? pending;
    private long bucket = long.MinValue;
    private DateTimeOffset bucketWall;
    private int bucketFrames;
    private double? bucketMin, bucketMax;
    private double bucketGap;

    private sealed class Pending
    {
        public required DateTimeOffset At;
        public required double GapMs, EndMono, ExpectedFrames;
        public double? AgeBefore, PeakAge;
        public int Frames;
    }

    public StallDetector(double thresholdMs = 300, string scope = "probe")
    {
        if (thresholdMs is < 50 or > 60000 || !double.IsFinite(thresholdMs)) throw new ArgumentOutOfRangeException(nameof(thresholdMs));
        this.thresholdMs = thresholdMs; this.scope = scope;
    }

    public long StallCount { get; private set; }
    public double LongestGapMs { get; private set; }

    /// <summary>Nominal frame interval (median of recent inter-arrival times), or null while warming up.</summary>
    public double? NominalIntervalMs
    {
        get
        {
            if (intervalCount < 8) return null;
            var copy = intervals.Take(intervalCount).ToArray(); Array.Sort(copy);
            return copy[copy.Length / 2];
        }
    }

    /// <summary>Records one complete frame. Returns a finished second and/or a finished stall, if any.</summary>
    public (SecondStats? Second, StallEvent? Stall) Frame(double monotonicSeconds, DateTimeOffset wall, double? ageMs)
    {
        SecondStats? second = null; StallEvent? stall = null;
        var b = (long)Math.Floor(monotonicSeconds);
        if (b != bucket)
        {
            if (bucket != long.MinValue) second = new(bucketWall, scope, bucketFrames, bucketMin, bucketMax, bucketGap);
            bucket = b; bucketWall = wall; bucketFrames = 0; bucketMin = null; bucketMax = null; bucketGap = 0;
        }
        bucketFrames++;
        if (ageMs is { } a && double.IsFinite(a)) { bucketMin = bucketMin is { } m ? Math.Min(m, a) : a; bucketMax = bucketMax is { } x ? Math.Max(x, a) : a; }

        // close a pending stall once its one-second burst window is over
        if (pending is { } p && monotonicSeconds > p.EndMono + 1.0)
        {
            stall = new(p.At, scope, p.GapMs, p.Frames, p.ExpectedFrames, p.AgeBefore, p.PeakAge, ageMs);
            pending = null;
        }

        if (lastArrival is { } last)
        {
            var gapMs = (monotonicSeconds - last) * 1000;
            if (gapMs < 0) { Reset(); return (second, stall); }
            if (gapMs > bucketGap) bucketGap = gapMs;
            var nominal = NominalIntervalMs;
            bool isStall = gapMs >= thresholdMs && (nominal is null ? gapMs >= thresholdMs : gapMs >= 2.5 * nominal.Value);
            if (isStall && pending is null)
            {
                StallCount++; if (gapMs > LongestGapMs) LongestGapMs = gapMs;
                var expected = nominal is { } n && n > 0 ? 1000 / n : 0;
                pending = new() { At = wall, GapMs = gapMs, EndMono = monotonicSeconds, ExpectedFrames = expected, AgeBefore = lastAge, Frames = 0 };
            }
            else if (!isStall)
            {
                // learn the nominal interval from normal spacing only (bursts are excluded below)
                if (pending is null && gapMs > 1) { intervals[intervalNext] = gapMs; intervalNext = (intervalNext + 1) % intervals.Length; if (intervalCount < intervals.Length) intervalCount++; }
            }
        }
        if (pending is { } q && monotonicSeconds <= q.EndMono + 1.0)
        {
            q.Frames++;
            if (ageMs is { } age && double.IsFinite(age)) q.PeakAge = q.PeakAge is { } pk ? Math.Max(pk, age) : age;
        }
        lastArrival = monotonicSeconds; lastAge = ageMs is { } v && double.IsFinite(v) ? v : null;
        return (second, stall);
    }

    /// <summary>Seconds since the last frame (for a "nothing arriving" check), or null before the first frame.</summary>
    public double? SecondsSinceLastFrame(double monotonicSeconds) => lastArrival is { } l ? monotonicSeconds - l : null;

    /// <summary>Forget timing history (reconnect / clock discontinuity). Counters are kept.</summary>
    public void Reset()
    {
        lastArrival = null; lastAge = null; pending = null; intervalCount = 0; intervalNext = 0;
        bucket = long.MinValue; bucketFrames = 0; bucketMin = null; bucketMax = null; bucketGap = 0;
    }
}
