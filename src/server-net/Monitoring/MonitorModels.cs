using System.Text.RegularExpressions;
namespace Axperf.Server.Monitoring;

public sealed partial class MonitorOptions
{
    public MonitorOptions Copy()
    {
        var copy = (MonitorOptions)MemberwiseClone();
        copy.ScreenRegion = ScreenRegion?.ToArray();
        return copy;
    }
    public string DeviceId { get; set; } = "";
    /// <summary>auto | rtp_extension | rtcp (RTSP probe) | viewer (external reports) | screen (read the overlay off this PC's screen).</summary>
    public string Method { get; set; } = "auto";
    public double WarningMs { get; set; } = 1000;
    public bool AutomaticRecovery { get; set; } = false;
    public int RtspPort { get; set; } = 554;
    public bool UseTls { get; set; }
    public int Fps { get; set; } = 5;
    public string Resolution { get; set; } = "640x360";
    /// <summary>
    /// Optional device stream profile name (for example the one ACS created). When set, the probe requests
    /// <c>streamprofile=...</c> instead of fps/resolution so it uses the same encoder settings as production.
    /// </summary>
    public string? StreamProfile { get; set; }
    /// <summary>Also subscribe to the audio track (production streams usually carry audio).</summary>
    public bool Audio { get; set; }
    /// <summary>Inter-frame gap that counts as a stall (ms).</summary>
    public double StallMs { get; set; } = 300;
    /// <summary>auto (ACAP clock, else NTP-assumed) | acap | ntp.</summary>
    public string ClockSource { get; set; } = "auto";
    /// <summary>Screen method: overlay box as x,y,width,height in physical desktop pixels; null = locate automatically.</summary>
    public int[]? ScreenRegion { get; set; }
    /// <summary>Screen method: DXGI output (monitor) index.</summary>
    public int ScreenOutput { get; set; }

    public bool IsProbe => Method is "auto" or "rtp_extension" or "rtcp";

    [GeneratedRegex("^[A-Za-z0-9_\\-]{1,64}$")] private static partial Regex ProfileName();
    [GeneratedRegex("^([0-9]{2,4})x([0-9]{2,4})$")] private static partial Regex ResolutionText();

    public void Validate()
    {
        if (Method is not ("auto" or "rtp_extension" or "rtcp" or "viewer" or "screen")) throw new ArgumentException("Unknown timing method");
        if (WarningMs is < 100 or > 60000 || !double.IsFinite(WarningMs)) throw new ArgumentException("Warning must be 100..60000 ms");
        if (StallMs is < 50 or > 10000 || !double.IsFinite(StallMs)) throw new ArgumentException("Stall threshold must be 50..10000 ms");
        if (ClockSource is not ("auto" or "acap" or "ntp")) throw new ArgumentException("Clock source must be auto, acap or ntp");
        if (RtspPort is < 1 or > 65535 || Fps is < 1 or > 60) throw new ArgumentException("Invalid RTSP probe settings");
        var res = ResolutionText().Match(Resolution ?? "");
        if (!res.Success || int.Parse(res.Groups[1].Value) is < 160 or > 7680 || int.Parse(res.Groups[2].Value) is < 90 or > 4320) throw new ArgumentException("Resolution must look like 1920x1080 (160x90 .. 7680x4320)");
        if (string.IsNullOrWhiteSpace(StreamProfile)) StreamProfile = null;
        else if (!ProfileName().IsMatch(StreamProfile)) throw new ArgumentException("Stream profile name may contain only letters, digits, '_' and '-' (max 64)");
        if (ScreenOutput is < 0 or > 15) throw new ArgumentException("Screen output index must be 0..15");
        if (ScreenRegion is { } r && (r.Length != 4 || r[0] < 0 || r[1] < 0 || r[2] is < 40 or > 4000 || r[3] is < 10 or > 1000)) throw new ArgumentException("Screen region must be x,y,width,height with width 40..4000 and height 10..1000");
        if ((Method is "viewer" or "screen") && AutomaticRecovery) throw new ArgumentException("External viewer recovery requires a client integration; use observe-only");
    }

    /// <summary>RTSP query for the probe stream. Production-matching when a stream profile is given.</summary>
    public string ProbeQuery()
    {
        var ext = Method == "rtcp" ? 0 : 1;
        if (StreamProfile is { } p) return $"streamprofile={Uri.EscapeDataString(p)}&onvifreplayext={ext}" + (Audio ? "" : "&audio=0");
        return $"videocodec=h264&audio={(Audio ? 1 : 0)}&fps={Fps}&resolution={Resolution}&onvifreplayext={ext}";
    }
}
public sealed record MonitorEvent(DateTimeOffset At, string Kind, string Message);
public sealed record ViewerFrame(DateTimeOffset SourceUtc, DateTimeOffset RenderedUtc, double ClockOffsetMs, double ClockUncertaintyMs, string Viewer);
/// <summary>One TCP connection from this host to the monitored device, owned by another process (e.g. AcsService).</summary>
public sealed record DeviceConnection(string Process, int Pid, int LocalPort, int RemotePort, DateTimeOffset? CreatedUtc,
    double? RateKbps, long? BytesIn, long? AppQueueBytes, long? MinRwinSent, long? Timeouts, long? Retransmits, double? RttMs);
public sealed record MonitorStatus(string Id, string DeviceId, string State, MonitorOptions Options, DateTimeOffset StartedUtc,
    AgeReading? Latest, ClockEstimate? Clock, long Frames, long Bytes, long SequenceGaps, int Reconnects,
    double? AcapRssKb, double? CameraAvailableKb, double? CameraLoad, long HostPrivateBytes, int HostHandles,
    string? StreamTopology, string? Error, MonitorEvent[] Events, AgeReading[] Samples,
    long StallCount = 0, double LongestGapMs = 0, StallEvent[]? Stalls = null, SecondStats[]? Seconds = null,
    DeviceConnection[]? Connections = null, string? ConnectionStats = null, int[]? ScreenRegion = null);
