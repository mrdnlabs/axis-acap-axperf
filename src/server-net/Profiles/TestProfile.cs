namespace Axperf.Server.Profiles;

public enum LegKind { Tcp, Udp }

/// <summary>
/// One leg of a test plan: maps directly onto one iperf3 -c invocation.
/// </summary>
public sealed class ProfileLeg
{
    public required string Name { get; init; }   // e.g. "tcp_forward"
    public required LegKind Kind { get; init; }
    public int DurationS { get; init; } = 10;
    public int Parallel  { get; init; } = 1;
    public bool Reverse  { get; init; } = false;  // -R: server sends, client receives
    public string? Bitrate { get; init; }         // e.g. "8M" (UDP only)

    /// <summary>Extra iperf3 client args, appended last.</summary>
    public IReadOnlyList<string> ExtraArgs { get; init; } = Array.Empty<string>();

    public IReadOnlyList<string> ToIperfArgs(string camera, int port)
    {
        var a = new List<string> { "-c", camera, "-p", port.ToString(), "-J", "-t", DurationS.ToString() };
        if (Parallel > 1) { a.Add("-P"); a.Add(Parallel.ToString()); }
        if (Reverse) a.Add("-R");
        if (Kind == LegKind.Udp)
        {
            a.Add("-u");
            if (!string.IsNullOrEmpty(Bitrate)) { a.Add("-b"); a.Add(Bitrate); }
        }
        a.AddRange(ExtraArgs);
        return a;
    }
}

public sealed class TestProfile
{
    public required string Id   { get; init; }    // "quick" | "standard" | "thorough"
    public required string Name { get; init; }
    public required string Description { get; init; }
    public required IReadOnlyList<ProfileLeg> Legs { get; init; }
}
