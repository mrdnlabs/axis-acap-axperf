namespace Axperf.Server.Monitoring;

public sealed class MonitorOptions
{
    public MonitorOptions Copy() => (MonitorOptions)MemberwiseClone();
    public string DeviceId { get; set; } = "";
    public string Method { get; set; } = "auto";
    public double WarningMs { get; set; } = 1000;
    public bool AutomaticRecovery { get; set; } = false;
    public int RtspPort { get; set; } = 554;
    public bool UseTls { get; set; }
    public int Fps { get; set; } = 5;
    public string Resolution { get; set; } = "640x360";
    public void Validate()
    {
        if (Method is not ("auto" or "rtp_extension" or "rtcp" or "viewer")) throw new ArgumentException("Unknown timing method");
        if (WarningMs is < 100 or > 60000 || !double.IsFinite(WarningMs)) throw new ArgumentException("Warning must be 100..60000 ms");
        if (RtspPort is < 1 or > 65535 || Fps is < 1 or > 30 || Resolution is not ("320x180" or "640x360" or "1280x720")) throw new ArgumentException("Invalid RTSP probe settings");
        if (Method == "viewer" && AutomaticRecovery) throw new ArgumentException("External viewer recovery requires a client integration; use observe-only");
    }
}
public sealed record MonitorEvent(DateTimeOffset At, string Kind, string Message);
public sealed record ViewerFrame(DateTimeOffset SourceUtc, DateTimeOffset RenderedUtc, double ClockOffsetMs, double ClockUncertaintyMs, string Viewer);
public sealed record MonitorStatus(string Id, string DeviceId, string State, MonitorOptions Options, DateTimeOffset StartedUtc,
    AgeReading? Latest, ClockEstimate? Clock, long Frames, long Bytes, long SequenceGaps, int Reconnects,
    double? AcapRssKb, double? CameraAvailableKb, double? CameraLoad, long HostPrivateBytes, int HostHandles,
    string? StreamTopology, string? Error, MonitorEvent[] Events, AgeReading[] Samples);
