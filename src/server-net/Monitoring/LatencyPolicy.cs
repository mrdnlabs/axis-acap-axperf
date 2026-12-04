namespace Axperf.Server.Monitoring;

public sealed record ClockEstimate(double OffsetMs, double UncertaintyMs, DateTimeOffset MeasuredAt, string Source = "acap")
{
    // Offset is source clock minus observer clock.
    public double AgeMs(DateTimeOffset source, DateTimeOffset observed) => (observed - source).TotalMilliseconds + OffsetMs;

    /// <summary>Base allowance for the observer's own NTP error when only the device's NTP state is known.</summary>
    public const double NtpObserverAllowanceMs = 50;

    /// <summary>
    /// Fallback when the axperf ACAP clock is unavailable: assume device and observer both follow NTP
    /// (offset 0) and widen the uncertainty by the device's own reported NTP offset. Null when the
    /// device is not synchronized or reports nonsense; the policy treats > 250 ms as unknown anyway.
    /// </summary>
    public static ClockEstimate? FromDeviceNtp(bool synced, double? deviceOffsetSeconds, DateTimeOffset now)
    {
        if (!synced || deviceOffsetSeconds is not { } offset || !double.IsFinite(offset) || Math.Abs(offset) > 3600) return null;
        return new(0, Math.Abs(offset) * 1000 + NtpObserverAllowanceMs, now, "ntp_assumed");
    }
}
public sealed record AgeReading(DateTimeOffset ObservedAt, double? AgeMs, double? UncertaintyMs, string State, string Method, string Scope, string? Reason = null);

/// <summary>Pure policy: caller supplies monotonic time; wall-clock jumps cannot advance recovery timers.</summary>
public sealed class LatencyPolicy(double thresholdMs = 1000)
{
    private double? highSince, lowSince, lastSample;
    private int highSamples;
    private readonly Queue<double> attempts = new();
    public double ThresholdMs { get; } = thresholdMs is >= 100 and <= 60000 ? thresholdMs : throw new ArgumentOutOfRangeException(nameof(thresholdMs));
    public bool RecoveryEligible { get; private set; }
    public string State { get; private set; } = "unknown";
    public AgeReading Observe(DateTimeOffset observed, double? age, double? uncertainty, double monotonic, string method, string scope)
    {
        RecoveryEligible = false;
        if (lastSample is { } previous && (monotonic < previous || monotonic - previous > 3)) { highSince = null; lowSince = null; highSamples = 0; }
        lastSample = monotonic;
        if (age is null || uncertainty is null || !double.IsFinite(age.Value) || !double.IsFinite(uncertainty.Value) || uncertainty < 0 || uncertainty > 250 || age < -uncertainty || age > 86400000)
        {
            highSince = null; lowSince = null; highSamples = 0; State = "unknown";
            return new(observed, age is {} a && double.IsFinite(a)?a:null, uncertainty is {} u && double.IsFinite(u) && u>=0?u:null, State, method, scope, "Timing unavailable, discontinuous, or clock uncertainty exceeds 250 ms");
        }
        if (age > ThresholdMs)
        {
            State = "warning"; lowSince = null;
            if (age - uncertainty > ThresholdMs) { highSince ??= monotonic; highSamples++; RecoveryEligible = monotonic - highSince >= 5 && highSamples >= 3; }
            else { highSince = null; highSamples = 0; }
        }
        else if (age < ThresholdMs / 2)
        {
            highSince = null; highSamples = 0;
            if (State == "warning") { lowSince ??= monotonic; if (monotonic - lowSince >= 10) State = "healthy"; }
            else State = "healthy";
        }
        else { highSince = null; highSamples = 0; lowSince = null; if (State != "warning") State = "healthy"; }
        return new(observed, Math.Max(0, age.Value), uncertainty, State, method, scope);
    }
    public bool TryRecovery(double monotonic)
    {
        while (attempts.TryPeek(out var t) && monotonic - t >= 3600) attempts.Dequeue();
        if (!RecoveryEligible || attempts.Count >= 3 || attempts.Count > 0 && monotonic - attempts.Last() < 60) return false;
        attempts.Enqueue(monotonic); Reset(); return true;
    }
    public void Reset() { highSince = null; lowSince = null; lastSample = null; highSamples = 0; RecoveryEligible = false; State = "unknown"; }
}
