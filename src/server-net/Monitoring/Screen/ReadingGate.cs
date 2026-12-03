namespace Axperf.Server.Monitoring.Screen;

/// <summary>
/// Clock-free plausibility check for overlay readings. Between consecutive displayed frames the overlay time may
/// advance by at most the elapsed display time plus a tolerance (and never go backwards beyond rounding). A reading
/// that breaks this, e.g. a misread while the viewer draws a reconnect screen, or a genuine jump when the delay
/// collapses after a reconnect, is held until the next reading confirms it.
/// </summary>
public sealed class ReadingGate(double toleranceSeconds = 1.0)
{
    public enum Verdict { Accept, AcceptJump, Hold }
    private DateTimeOffset? lastSource, lastObserved, heldSource, heldObserved;
    public double LastJumpMs { get; private set; }

    private bool Consistent(DateTimeOffset prevSource, DateTimeOffset prevObserved, DateTimeOffset source, DateTimeOffset observed)
    {
        var advance = (source - prevSource).TotalSeconds; var elapsed = (observed - prevObserved).TotalSeconds;
        return advance >= -0.02 && advance <= Math.Max(0, elapsed) + toleranceSeconds;
    }

    public Verdict Offer(DateTimeOffset source, DateTimeOffset observed)
    {
        if (lastSource is not { } ls || lastObserved is not { } lo || Consistent(ls, lo, source, observed))
        {
            lastSource = source; lastObserved = observed; heldSource = null; heldObserved = null;
            return Verdict.Accept;
        }
        if (heldSource is { } hs && heldObserved is { } ho && Consistent(hs, ho, source, observed))
        {
            // two readings agree on the new timeline: the jump is real
            LastJumpMs = ((observed - source) - (lo - ls)).TotalMilliseconds;
            lastSource = source; lastObserved = observed; heldSource = null; heldObserved = null;
            return Verdict.AcceptJump;
        }
        heldSource = source; heldObserved = observed;
        return Verdict.Hold;
    }
}
