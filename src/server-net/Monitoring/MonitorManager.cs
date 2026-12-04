using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.Versioning;
using System.Text.Json;
using Axperf.Server.Devices;
using Axperf.Server.Monitoring.Screen;
using Axperf.Server.Storage;
using Axperf.Server.Vapix;
namespace Axperf.Server.Monitoring;

public sealed class MonitorManager(DeviceRegistry registry) : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly Dictionary<string, MonitorSession> sessions = new();
    public MonitorStatus Start(MonitorOptions options)
    {
        options.Validate(); var device = registry.Get(options.DeviceId) ?? throw new ArgumentException("Unknown device");
        if (options.Method == "screen" && !OperatingSystem.IsWindows()) throw new ArgumentException("Screen reading requires Windows");
        lock (gate)
        {
            foreach (var old in sessions.Values.Where(s => s.Completion.IsCompleted).OrderByDescending(s => s.StartedUtc).Skip(15).ToArray()) { sessions.Remove(old.Id); old.Dispose(); }
            // One probe and one viewer-side session (viewer reports or screen) may run per device at the same time:
            // comparing a fresh probe with the real viewer is the core experiment.
            bool viewerSide = options.Method is "viewer" or "screen";
            if (sessions.Values.Count(s => !s.Completion.IsCompleted) >= 4 || sessions.Values.Any(s => !s.Completion.IsCompleted && s.Device.Id == device.Id && s.ViewerSide == viewerSide))
                throw new InvalidOperationException("A monitor of this kind is already active for this device, or the four-monitor limit was reached");
            var session = new MonitorSession(device, registry, options); sessions.Add(session.Id, session); session.Start(); return session.Snapshot();
        }
    }
    public MonitorStatus[] All() { lock (gate) return sessions.Values.Select(s => s.Snapshot(false)).ToArray(); }
    public MonitorSession? Get(string id) { lock (gate) return sessions.GetValueOrDefault(id); }
    public async ValueTask DisposeAsync() { MonitorSession[] work; lock (gate) work = sessions.Values.ToArray(); foreach (var s in work) s.Stop(); await Task.WhenAll(work.Select(s => s.Completion)); foreach (var s in work) s.Dispose(); }
}

public sealed class MonitorSession : IDisposable
{
    private static readonly JsonSerializerOptions LogJson=new(){PropertyNamingPolicy=JsonNamingPolicy.SnakeCaseLower};
    private readonly object gate = new();
    private readonly DeviceRegistry registry;
    private readonly MonitorOptions options;
    private readonly CancellationTokenSource stop = new();
    private CancellationTokenSource? connection;
    private readonly SemaphoreSlim reconnect = new(0, 1);
    private readonly LatencyPolicy policy;
    private readonly StallDetector detector;
    private readonly Stopwatch elapsed = Stopwatch.StartNew();
    private readonly Queue<AgeReading> samples = new();
    private readonly Queue<MonitorEvent> events = new();
    private readonly Queue<StallEvent> stalls = new();
    private readonly Queue<SecondStats> seconds = new();
    private readonly List<object> pending = new();
    private readonly string directory;
    private string state = "warming", error = "", topology = "Unavailable", clockState = "";
    private HashSet<string>? topologyKeys;
    private readonly Queue<double> ntpOffsets = new();
    private AgeReading? latest;
    private ClockEstimate? clock;
    private double lastPublished = -1, lastFrame, lastPersisted, acapRetryAt;
    private DateTimeOffset wallAnchor = DateTimeOffset.UtcNow;
    private double? remoteClock, remoteMono, anchorSeconds;
    private long frames, bytes, gaps;
    private int reconnects;
    private double? rss, available, load;
    private long hostBytes;
    private int handles;
    private int chunk;
    private int[]? screenRegion;
    private DeviceConnection[] deviceConnections = [];
    private string connectionStats = "not started";
    private string LogPath => Path.Combine(directory, $"samples-{chunk:D5}.jsonl");
    public string Id { get; } = Guid.NewGuid().ToString("N");
    public DeviceRecord Device { get; }
    public DateTimeOffset StartedUtc { get; } = DateTimeOffset.UtcNow;
    public bool ViewerSide => options.Method is "viewer" or "screen";
    public bool Stopped => stop.IsCancellationRequested || Completion.IsCompleted;
    public Task Completion { get; private set; } = Task.CompletedTask;
    private string Scope => options.Method switch { "screen" => "screen", "viewer" => "viewer", _ => "probe" };
    public MonitorSession(DeviceRecord device, DeviceRegistry registry, MonitorOptions options)
    {
        Device = device; this.registry = registry;
        this.options = options.Copy();
        policy = new(options.WarningMs);
        detector = new(options.StallMs, Scope);
        screenRegion = options.ScreenRegion?.ToArray();
        directory = Path.Combine(AppPaths.Roaming, "monitoring", Id); Directory.CreateDirectory(directory);
        SafeStorage.AtomicWrite(Path.Combine(directory, "session.json"), JsonSerializer.Serialize(new {schema="axperf-monitor/2", id = Id, device_id = device.Id, model = device.Model, axis_os = device.AxisOs, started_utc = StartedUtc, options = this.options },LogJson));
        Event("started", options.Method switch
        {
            "viewer" => "Waiting for associated displayed-frame samples from an instrumented viewer",
            "screen" => "Reading the device's HH:MM:SS.ff overlay off this PC's screen: displayed-frame age of the real viewer",
            _ => "Independent probe arrival age" + (options.StreamProfile is { } p ? $" on stream profile {p}" : "") + "; does not measure ACS or phone display queues"
        });
    }
    public void Start() => Completion = RunAsync();
    public void Stop() { stop.Cancel(); lock (gate) connection?.Cancel(); }
    public void RequestReconnect()
    {
        if (!options.IsProbe) throw new InvalidOperationException("This viewer has no registered recovery control");
        lock (gate) { if (stop.IsCancellationRequested) throw new InvalidOperationException("Monitor is stopped"); reconnects++; policy.Reset(); Event("manual_reconnect", "Reconnecting only the axperf probe"); connection?.Cancel(); if (reconnect.CurrentCount == 0) reconnect.Release(); }
    }
    public void SetRecovery(bool enabled)
    {
        lock (gate) { if (!options.IsProbe && enabled) throw new ArgumentException("External viewer recovery is unavailable"); options.AutomaticRecovery = enabled; Event("policy", enabled ? "Probe reconnect enabled; 60 s cooldown, max three attempts/hour" : "Automatic recovery disabled"); }
    }
    public void Mark(string message)
    {
        if(string.IsNullOrWhiteSpace(message) || message.Length>512)throw new ArgumentException("Incident note must contain 1..512 characters");
        Event("operator",message.Trim());
    }
    private void Event(string kind, string message)
    {
        lock (gate) { var entry = new MonitorEvent(DateTimeOffset.UtcNow, kind, message); events.Enqueue(entry); while (events.Count > 100) events.Dequeue(); if (pending.Count < 256) pending.Add(new { type = "event", value = entry }); }
    }
    public MonitorStatus Snapshot(bool includeSamples=true)
    {
        lock (gate)
        {
            var config = options.Copy();
            var observedState=stop.IsCancellationRequested && !Completion.IsCompleted?"stopping":state;
            return new(Id, Device.Id, observedState, config, StartedUtc, latest, clock, frames, bytes, gaps, reconnects, rss, available, load, hostBytes, handles, topology, error,
                includeSamples?events.ToArray():events.TakeLast(8).ToArray(), includeSamples?samples.ToArray():Array.Empty<AgeReading>(),
                detector.StallCount, detector.LongestGapMs, stalls.ToArray(), includeSamples ? seconds.ToArray() : seconds.TakeLast(10).ToArray(),
                deviceConnections, connectionStats, screenRegion?.ToArray());
        }
    }
    private async Task RunAsync()
    {
        var collect = CollectAsync(stop.Token);
        var watch = OperatingSystem.IsWindows() ? WatchConnectionsAsync(stop.Token) : Task.CompletedTask;
        try
        {
            if (options.Method == "viewer") await Task.Delay(Timeout.Infinite, stop.Token);
            else if (options.Method == "screen")
            {
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Screen reading requires Windows");
                lock (gate) lastFrame = elapsed.Elapsed.TotalSeconds;
                await RunScreenAsync(stop.Token);
            }
            else while (!stop.IsCancellationRequested)
            {
                using var source = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                lock (gate) { connection = source; state = "warming"; error = ""; policy.Reset(); detector.Reset(); lastFrame = elapsed.Elapsed.TotalSeconds; }
                // Consume a manual pulse that requested this connection.
                _ = reconnect.Wait(0);
                try
                {
                    await using var probe = new RtspProbe(Device, registry.GetPassword(Device), options);
                    var rate = await probe.ConnectAsync(source.Token); var timing = new RtpTiming(options.Method, rate);
                    Event("connected", "New independent RTSP/TCP video subscription established" + (options.Audio ? " (with audio)" : ""));
                    double keepalive = elapsed.Elapsed.TotalSeconds;
                    while (true)
                    {
                        var packet = await probe.ReadAsync(source.Token); var at = DateTimeOffset.UtcNow;
                        if (packet.Channel == 1) timing.Rtcp(packet.Body, at);
                        else if (packet.Channel == 0)
                        {
                            var frame = timing.Rtp(packet.Body, at);
                            bool end = (packet.Body[1] & 128) != 0;
                            lock (gate) { bytes += packet.Body.Length; gaps = timing.SequenceGaps; if (end) { frames++; lastFrame = elapsed.Elapsed.TotalSeconds; } }
                            if (end) OnFrame(frame?.SourceUtc, at, frame?.Method ?? "unavailable", "probe_arrival", null);
                        }
                        else if (packet.Channel is not null) { lock (gate) bytes += packet.Body.Length; } // audio (2) / audio RTCP (3)
                        else if (packet.Status != 200) throw new IOException($"RTSP keep-alive failed: {packet.Status}");
                        if (elapsed.Elapsed.TotalSeconds - keepalive >= 20) { await probe.KeepAliveAsync(source.Token); keepalive = elapsed.Elapsed.TotalSeconds; }
                    }
                }
                catch (OperationCanceledException) when (source.IsCancellationRequested) { if (stop.IsCancellationRequested) break; }
                catch (Exception ex) { lock (gate) { state = "error"; error = ex is OperationCanceledException ? "No complete RTSP packet received within 12 seconds" : ex.Message; policy.Reset(); } Event("connection_error", error); await reconnect.WaitAsync(stop.Token); }
                finally { lock (gate) connection = null; }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex) { lock (gate) { state = "error"; error = ex.Message; } Event("error", ex.Message); }
        finally
        {
            stop.Cancel();
            try { await collect; } catch (OperationCanceledException) { }
            try { await watch; } catch (OperationCanceledException) { }
            lock (gate) { state = "stopped"; policy.Reset(); }
            Event("stopped", "Monitor stopped");
            await FlushAsync(CancellationToken.None);
        }
    }

    [SupportedOSPlatform("windows")]
    private async Task RunScreenAsync(CancellationToken ct)
    {
        var viewer = new ScreenViewer(options, Path.Combine(directory, "screen"),
            (source, rendered) => { lock (gate) { frames++; lastFrame = elapsed.Elapsed.TotalSeconds; } OnFrame(source, rendered, "screen_overlay", "viewer_render:screen", null); },
            Event,
            region => { lock (gate) screenRegion = region?.ToArray(); });
        await viewer.RunAsync(ct);
    }

    public void Ingest(ViewerFrame frame)
    {
        if (options.Method != "viewer") throw new ArgumentException("This session accepts probe observations only");
        if (stop.IsCancellationRequested) throw new InvalidOperationException("Monitor stopped");
        if (string.IsNullOrWhiteSpace(frame.Viewer) || frame.Viewer.Length > 128 || Math.Abs((DateTimeOffset.UtcNow - frame.RenderedUtc).TotalSeconds) > 5 || !double.IsFinite(frame.ClockOffsetMs)) throw new ArgumentException("A recent displayed-frame timestamp and viewer identity are required");
        lock (gate) { frames++; lastFrame = elapsed.Elapsed.TotalSeconds; }
        OnFrame(frame.SourceUtc, frame.RenderedUtc, "viewer_reported", "viewer_render:" + frame.Viewer, new(frame.ClockOffsetMs, frame.ClockUncertaintyMs, DateTimeOffset.UtcNow, "viewer"));
    }

    /// <summary>Every complete/displayed frame: per-frame stall and age statistics, then the 1 Hz policy sample.</summary>
    private void OnFrame(DateTimeOffset? source, DateTimeOffset observed, string method, string scope, ClockEstimate? external)
    {
        StallEvent? stall;
        lock (gate)
        {
            var estimate = external ?? clock;
            double? age = source is { } time && estimate is not null ? estimate.AgeMs(time, observed) : null;
            var (second, s) = detector.Frame(elapsed.Elapsed.TotalSeconds, observed, age);
            stall = s;
            if (second is not null) { seconds.Enqueue(second); while (seconds.Count > 300) seconds.Dequeue(); if (pending.Count < 256) pending.Add(new { type = "second", value = second }); }
            if (stall is not null) { stalls.Enqueue(stall); while (stalls.Count > 50) stalls.Dequeue(); if (pending.Count < 256) pending.Add(new { type = "stall", value = stall }); }
        }
        if (stall is not null) Event("stall", stall.Describe());
        Publish(source, observed, method, scope, external);
    }

    private void Publish(DateTimeOffset? source, DateTimeOffset observed, string method, string scope, ClockEstimate? external)
    {
        lock (gate)
        {
            var now = elapsed.Elapsed.TotalSeconds; if (now - lastPublished < 1) return; lastPublished = now;
            var estimate = external ?? clock;
            double? age = source is { } time && estimate is not null ? estimate.AgeMs(time, observed) : null;
            double? uncertainty = estimate is not null && DateTimeOffset.UtcNow - estimate.MeasuredAt < TimeSpan.FromSeconds(15) ? estimate.UncertaintyMs : null;
            if (anchorSeconds is { } anchor && Math.Abs((DateTimeOffset.UtcNow - wallAnchor).TotalSeconds - (now - anchor)) > 0.1) { age = null; clock = null; policy.Reset(); detector.Reset(); Event("clock_step", "Observer clock discontinuity; awaiting a new clock estimate"); anchorSeconds = null; }
            var reading = policy.Observe(observed, age, uncertainty, now, method, scope);
            if (state != reading.State) Event(reading.State, reading.Reason ?? $"Frame age {reading.AgeMs:0} ms; warning threshold {options.WarningMs:0} ms");
            latest = reading; state = reading.State;
            samples.Enqueue(reading); while (samples.Count > 300) samples.Dequeue();
            if (pending.Count < 256) pending.Add(new { type = "sample", value = reading });
            if (options.AutomaticRecovery && options.IsProbe && policy.TryRecovery(now))
            {
                reconnects++; Event("automatic_reconnect", "Sustained stale video; reconnecting only the independent axperf probe"); connection?.Cancel(); if (reconnect.CurrentCount == 0) reconnect.Release();
            }
        }
    }

    private void ClockState(string kind, string message)
    {
        // log clock-source changes once, not every poll
        if (clockState == kind) return; clockState = kind; Event(kind, message);
    }

    private async Task CollectAsync(CancellationToken ct)
    {
        using var vapix = VapixClient.ForDevice(Device, registry, TimeSpan.FromSeconds(4)); int tick = 0;
        while (!ct.IsCancellationRequested)
        {
            bool haveAcap = false;
            if (options.ClockSource != "ntp" && elapsed.Elapsed.TotalSeconds >= acapRetryAt)
            {
                try
                {
                    var sent = DateTimeOffset.UtcNow; var watch = Stopwatch.StartNew();
                    using var doc = await vapix.AcapApiGetAsync("axperf", "/metrics", ct);
                    var duration = watch.Elapsed.TotalMilliseconds; var r = doc.RootElement;
                    var remote = r.GetProperty("unix_ms").GetDouble(); var mono = r.GetProperty("monotonic_ms").GetDouble();
                    if(!double.IsFinite(remote) || !double.IsFinite(mono) || mono<0)throw new InvalidDataException("Invalid device clock value");
                    var offset = remote - (sent.ToUnixTimeMilliseconds() + duration / 2);
                    lock (gate)
                    {
                        var now = elapsed.Elapsed.TotalSeconds;
                        bool discontinuity = remoteClock is { } old && remoteMono is { } oldMono && (mono < oldMono || Math.Abs((remote - old) - (mono - oldMono)) > 100);
                        bool wallStep = Math.Abs((DateTimeOffset.UtcNow - sent).TotalMilliseconds - duration) > 100;
                        clock = discontinuity || wallStep ? null : new(offset, duration / 2 + 2, DateTimeOffset.UtcNow, "acap");
                        if (discontinuity || wallStep) { policy.Reset(); detector.Reset(); Event("clock_step", "Camera/observer clock changed or device rebooted; timing invalidated"); }
                        remoteClock = remote; remoteMono = mono;
                        wallAnchor = DateTimeOffset.UtcNow; anchorSeconds = now;
                        rss = ReadNumber(r, "acap_rss_kb"); available = ReadNumber(r, "memory_available_kb"); load = ReadNumber(r, "load_1m");
                    }
                    haveAcap = true; ClockState("clock_acap", "Using the axperf ACAP's precise device clock");
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException or KeyNotFoundException or InvalidDataException)
                {
                    // without the ACAP, retry it once a minute instead of every poll
                    acapRetryAt = elapsed.Elapsed.TotalSeconds + 60;
                    if (options.ClockSource == "acap") { lock (gate) { clock = null; } ClockState("clock_unavailable", "Precise ACAP clock unavailable; upgrade/start axperf 0.4.0 on device. " + ex.Message); }
                }
            }
            else if (options.ClockSource != "ntp" && clock?.Source == "acap") haveAcap = true;
            if (!haveAcap && options.ClockSource != "acap")
            {
                try
                {
                    JsonDocument ntp;
                    // one retry: a pooled HTTPS connection the device just closed (keep-alive timeout) fails the first send
                    try { ntp = await vapix.PostJsonAsync("/axis-cgi/ntp.cgi", new { apiVersion = "1.1", method = "getNTPInfo" }, ct); }
                    catch (HttpRequestException) { ntp = await vapix.PostJsonAsync("/axis-cgi/ntp.cgi", new { apiVersion = "1.1", method = "getNTPInfo" }, ct); }
                    using (ntp)
                    {
                        var c = ntp.RootElement.GetProperty("data").GetProperty("client");
                        bool synced = c.TryGetProperty("synced", out var s) && s.ValueKind == JsonValueKind.True;
                        double? off = c.TryGetProperty("timeOffset", out var o) && o.ValueKind == JsonValueKind.Number ? o.GetDouble() : null;
                        // A single NTP offset sample is noisy (it reflects the last poll, before slewing). Use the
                        // median |offset| of the last minute as the error estimate.
                        if (off is { } v && double.IsFinite(v)) { ntpOffsets.Enqueue(Math.Abs(v)); while (ntpOffsets.Count > 12) ntpOffsets.Dequeue(); }
                        double? typical = ntpOffsets.Count > 0 ? ntpOffsets.Order().ElementAt(ntpOffsets.Count / 2) : off;
                        var estimate = ClockEstimate.FromDeviceNtp(synced, typical, DateTimeOffset.UtcNow);
                        lock (gate) { clock = estimate; wallAnchor = DateTimeOffset.UtcNow; anchorSeconds = elapsed.Elapsed.TotalSeconds; }
                        if (estimate is null) ClockState("clock_unavailable", "Device reports NTP not synchronized and no ACAP clock: timing unknown");
                        else ClockState("clock_ntp", "Using NTP-assumed clock (offset 0; uncertainty = median device NTP offset over 1 min + 50 ms). Valid only if this PC follows NTP too; install the axperf ACAP for a measured clock");
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException or KeyNotFoundException)
                {
                    // keep the last estimate: it ages out by itself (Publish ignores estimates older than 15 s)
                    if (clock is null || DateTimeOffset.UtcNow - clock.MeasuredAt > TimeSpan.FromSeconds(15))
                        ClockState("clock_unavailable", "No ACAP clock and device NTP state unavailable: timing unknown. " + ex.Message);
                }
            }
            try
            {
                using var proc = Process.GetCurrentProcess(); lock (gate) { hostBytes = proc.PrivateMemorySize64; handles = proc.HandleCount; }
                if (tick++ % 3 == 0)
                {
                    using var streams = await vapix.PostJsonAsync("/axis-cgi/streamstatus.cgi", new { apiVersion = "1.0", method = "getAllStreams" }, ct);
                    var r = streams.RootElement;
                    if (r.TryGetProperty("data", out var data) && data.TryGetProperty("streams", out var list))
                    {
                        var mapped = list.EnumerateArray().Take(64).Select(x => new { destination = ReadString(x, "destination_address"), codec = ReadString(x, "mime"), transport = ReadString(x, "transport_protocol"), agent = ReadString(x, "user_agent") }).ToArray();
                        var keys = mapped.Select(m => $"{m.destination} {m.codec} {m.agent}").ToHashSet();
                        string? change = null;
                        lock (gate)
                        {
                            topology = JsonSerializer.Serialize(mapped);
                            if (topologyKeys is { } before && !before.SetEquals(keys))
                                change = $"Device stream list changed: +{keys.Except(before).Count()} −{before.Except(keys).Count()} ({keys.Count} active). Added: {string.Join("; ", keys.Except(before).Take(4))}";
                            topologyKeys = keys;
                        }
                        if (change is not null) Event("stream_topology", change);
                    }
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException) {/* optional topology */}
            lock (gate)
            {
                if (elapsed.Elapsed.TotalSeconds - lastFrame > 5 && state is not ("error" or "stopped" or "stalled")) { state = "stalled"; policy.Reset(); latest = null; Event("stalled", "No recent media frames or viewer samples; display freshness unknown"); }
                if (pending.Count < 256) pending.Add(new { type = "resources", at = DateTimeOffset.UtcNow, acap_rss_kb = rss, camera_available_kb = available, camera_load = load, host_private_bytes = hostBytes, host_handles = handles, clock, streams = topology, connections = deviceConnections });
            }
            await FlushAsync(ct);
            try { await Task.Delay(TimeSpan.FromSeconds(5), ct); } catch (OperationCanceledException) { break; }
        }
    }

    [SupportedOSPlatform("windows")]
    private async Task WatchConnectionsAsync(CancellationToken ct)
    {
        DeviceConnectionWatch watch;
        try { watch = new DeviceConnectionWatch(Device.Ip, Math.Max(200, options.StallMs), Event); }
        catch (Exception ex) when (ex is ArgumentException or FormatException) { lock (gate) connectionStats = "unavailable: " + ex.Message; return; }
        var clockWatch = Stopwatch.StartNew(); double lastSnapshot = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                watch.Poll(clockWatch.Elapsed.TotalSeconds);
                if (clockWatch.Elapsed.TotalSeconds - lastSnapshot >= 1) { lastSnapshot = clockWatch.Elapsed.TotalSeconds; var snap = watch.Snapshot(); lock (gate) { deviceConnections = snap; connectionStats = watch.EstatsStatus; } }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { lock (gate) connectionStats = "error: " + ex.Message; }
            try { await Task.Delay(100, ct); } catch (OperationCanceledException) { break; }
        }
    }

    private static double? ReadNumber(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
    private static string? ReadString(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private async Task FlushAsync(CancellationToken ct)
    {
        object[] batch; lock (gate) { batch = pending.ToArray(); pending.Clear(); }
        if (batch.Length == 0) return;
        try
        {
            if (File.Exists(LogPath) && new FileInfo(LogPath).Length > 4 * 1024 * 1024) chunk++;
            await File.AppendAllTextAsync(LogPath, string.Join('\n', batch.Select(x => JsonSerializer.Serialize(x,LogJson))) + "\n", ct);
            if (elapsed.Elapsed.TotalSeconds - lastPersisted > 60) { lastPersisted = elapsed.Elapsed.TotalSeconds; PruneLogs(); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { lock (gate) { error = "Monitor logging failed: " + ex.Message; } }
    }
    private void PruneLogs()
    {
        var root = Path.Combine(AppPaths.Roaming, "monitoring"); long bytes = 0;
        foreach (var f in new DirectoryInfo(root).EnumerateFiles("*", SearchOption.AllDirectories).OrderByDescending(f => f.LastWriteTimeUtc))
        {
            bytes += f.Length;
            if ((bytes > 250L * 1024 * 1024 || f.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-7)) && f.FullName != LogPath)
                try { f.Delete(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
    public string Export()
    {
        var target = Path.Combine(AppPaths.Roaming, "monitoring", Id + ".zip");
        using var lease = SafeStorage.Acquire("export-" + Id);
        var temp = target + ".tmp";
        if (File.Exists(temp)) File.Delete(temp);
        using (var zip = ZipFile.Open(temp, ZipArchiveMode.Create)) {
            var snapshot=zip.CreateEntry("current-status.json",CompressionLevel.Fastest);
            using(var output=snapshot.Open())JsonSerializer.Serialize(output,Snapshot(),LogJson);
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Order()) {
            var entry = zip.CreateEntry(Path.GetRelativePath(directory, file).Replace('\\', '/'), CompressionLevel.Fastest); using var output = entry.Open(); using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite); input.CopyTo(output);
        }
        }
        File.Move(temp, target, true); return target;
    }
    public void Dispose() { stop.Dispose(); reconnect.Dispose(); }
}
