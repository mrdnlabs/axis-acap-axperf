using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using Axperf.Server;
using Axperf.Server.Devices;
using Axperf.Server.History;
using Axperf.Server.Iperf;
using Axperf.Server.Monitoring;
using Axperf.Server.Profiles;
using Axperf.Server.Storage;

if(args.FirstOrDefault()=="--child-delay"){await Task.Delay(Timeout.Infinite);return;}
if(args.FirstOrDefault()=="--child-json"){
    Console.Error.WriteLine("separate child diagnostic");Console.Write(JsonSerializer.Serialize(new {padding=new string('x',100000),end=new {sum_received=new {seconds=1,bits_per_second=8000000}}}));return;
}
if(args.FirstOrDefault()=="--child-overflow"){Console.Write(new string('x',9*1024*1024));return;}

var root=Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"test-data",Guid.NewGuid().ToString("N")));
Environment.SetEnvironmentVariable("AXPERF_DATA_DIR",root);
Environment.SetEnvironmentVariable("AXPERF_LOCAL_DIR",Path.Combine(root,"local"));
int passed=0;
void Check(bool condition,string name){if(!condition)throw new Exception("FAIL: "+name);Console.WriteLine("PASS: "+name);passed++;}
void Reject(Action action,string name){bool rejected=false;try{action();}catch(ArgumentException){rejected=true;}Check(rejected,name);}
var now=DateTimeOffset.UtcNow;
Check(Math.Abs(new ClockEstimate(-2000,2,now).AgeMs(now.AddMilliseconds(-2100),now)-100)<0.1,"source-minus-observer clock offset correction");
var policy=new LatencyPolicy();
Check(policy.Observe(now,1100,150,0,"test","test").State=="warning" && !policy.RecoveryEligible,"one-second warning without uncertain automatic action");
for(int i=1;i<8;i++)policy.Observe(now.AddSeconds(i),1100,150,i,"test","test");
Check(!policy.RecoveryEligible,"uncertainty lower bound suppresses reconnect");
policy.Reset();
for(int i=0;i<=5;i++)policy.Observe(now.AddSeconds(i),1800,10,i,"test","test");
Check(policy.RecoveryEligible && policy.TryRecovery(5),"sustained five-second high age permits one recovery");
for(int i=6;i<=12;i++)policy.Observe(now.AddSeconds(i),1800,10,i,"test","test");
Check(!policy.TryRecovery(12),"60-second recovery cooldown");
for(int attempt=1;attempt<=2;attempt++){var start=5+60*attempt;for(int i=start-5;i<=start;i++)policy.Observe(now,1800,10,i,"test","test");Check(policy.TryRecovery(start),"hourly recovery attempt "+(attempt+1));}
for(int i=180;i<=185;i++)policy.Observe(now,1800,10,i,"test","test");
Check(!policy.TryRecovery(185),"three-attempt hourly recovery budget");
policy.Observe(now,null,null,186,"test","test");Check(policy.State=="unknown" && !policy.RecoveryEligible,"missing timestamps are unknown");
policy.Observe(now,1200,251,187,"test","test");Check(policy.State=="unknown","high clock uncertainty invalidates timing");
policy.Observe(now,-1000,10,188,"test","test");Check(policy.State=="unknown","future source clock invalidates timing");
var invalid=policy.Observe(now,double.NaN,double.PositiveInfinity,189,"test","test");
Check(invalid.AgeMs is null && invalid.UncertaintyMs is null && JsonSerializer.Serialize(invalid).Length>0,"non-finite timing remains serializable unknown data");
policy.Reset();policy.Observe(now,2000,5,0,"test","test");
for(int i=1;i<=10;i++)policy.Observe(now,100,5,i,"test","test");
Check(policy.State=="warning","recovery hysteresis preserves warning for ten seconds");
policy.Observe(now,100,5,11,"test","test");Check(policy.State=="healthy","healthy after stable hysteresis");
policy.Reset();for(int i=0;i<=4;i++)policy.Observe(now,2000,10,i,"test","test");policy.Observe(now,2000,10,20,"test","test");
Check(!policy.RecoveryEligible,"sampling gap resets sustained-high evidence");

ulong Ntp(DateTimeOffset t){var delta=(t-new DateTimeOffset(1900,1,1,0,0,0,TimeSpan.Zero)).TotalSeconds;return ((ulong)Math.Floor(delta)<<32)|(uint)((delta-Math.Floor(delta))*4294967296.0);}
byte[] Rtp(uint timestamp,ushort seq,uint ssrc,bool marker,DateTimeOffset? absolute){var p=new byte[absolute is null?16:32];p[0]=(byte)(absolute is null?0x80:0x90);p[1]=(byte)(96|(marker?128:0));BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(2),seq);BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(4),timestamp);BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(8),ssrc);if(absolute is {} t){p[12]=0xab;p[13]=0xac;p[15]=3;BinaryPrimitives.WriteUInt64BigEndian(p.AsSpan(16),Ntp(t));}return p;}
var timing=new RtpTiming();
Check(timing.Rtp(Rtp(100,65535,1,false,now.AddSeconds(-2)),now) is null,"non-final RTP packet does not imply a displayed frame");
var frame=timing.Rtp(Rtp(100,0,1,true,null),now);
Check(frame is not null && Math.Abs((now-frame.SourceUtc).TotalMilliseconds-2000)<1,"ONVIF timestamp retained through final packet and sequence wrap");
var sr=new byte[28];sr[0]=0x80;sr[1]=200;sr[3]=6;BinaryPrimitives.WriteUInt32BigEndian(sr.AsSpan(4),7);BinaryPrimitives.WriteUInt64BigEndian(sr.AsSpan(8),Ntp(now));BinaryPrimitives.WriteUInt32BigEndian(sr.AsSpan(16),0xfffffff0);
var rtcp=new RtpTiming("rtcp");rtcp.Rtcp(sr,now);var mapped=rtcp.Rtp(Rtp(0x20,1,7,true,null),now);
Check(mapped is not null && Math.Abs((mapped.SourceUtc-now).TotalSeconds-48/90000.0)<0.001,"RTCP RTP timestamp wrap mapping");
Check(rtcp.Rtp(new byte[]{0x90},now) is null,"short RTP rejected");
var broken=Rtp(10,2,7,true,now);broken[15]=255;Check(rtcp.Rtp(broken,now) is null,"oversized RTP extension rejected");
Check(Math.Abs((RtpTiming.Ntp(Ntp(now),now)-now).TotalMilliseconds)<1,"NTP era selection");

CultureInfo.CurrentCulture=CultureInfo.GetCultureInfo("de-DE");
Check(BuiltinProfiles.BumpBitrate("7M",1.5)=="10.5M","invariant bitrate formatting");
Check(BuiltinProfiles.BumpBitrate("1G",1.5)=="1G","headroom rate capped at supported maximum");
Reject(()=>Bitrate.Validate("8; rm"),"invalid bitrate rejected");
Check(BuiltinProfiles.Standard().Legs.Single(l=>l.Kind==LegKind.Udp).Reverse,"primary UDP uses camera uplink");
foreach(var leaf in new[]{"../outside","..\\outside","C:\\outside",".."})Reject(()=>SafeStorage.ContainedPath(root,leaf),"reject path "+leaf);
Reject(()=>SafeStorage.DeviceDirectory("..\\.."),"reject untrusted device id");
AppPaths.EnsureCreated();
using(var held=SafeStorage.Acquire("run-test")){bool blocked=false;try{using var duplicate=SafeStorage.Acquire("run-test");}catch(IOException){blocked=true;}Check(blocked,"cross-process-style per-device exclusion");}
var history=new RunHistoryStore();var device=new DeviceRecord{Id="test-device",Ip="127.0.0.1",FriendlyName="Test"};
var writes=await Task.WhenAll(Enumerable.Range(0,4).Select(_=>history.WriteAsync(device,new RunRecord {GeneratedAt=DateTime.UtcNow.ToString("O")},default)));
Check(writes.Select(w=>w.JsonPath).Distinct().Count()==4,"simultaneous reports have unique immutable paths");
await File.WriteAllTextAsync(Path.Combine(SafeStorage.DeviceDirectory(device.Id),"axperf-corrupt.json"),"{");
Check(await history.ReadAsync(Path.Combine(SafeStorage.DeviceDirectory(device.Id),"axperf-corrupt.json"),default) is null,"corrupt history isolated");
using var malformed=JsonDocument.Parse("{\"end\":{}}");Check(!LegSummary.FromIperfJson(malformed.RootElement,true).Ok,"empty summaries cannot pass");
var child=await Iperf3Runner.RunAsync(Environment.ProcessPath!,new[]{"--child-json"});
Check(child.ExitCode==0 && child.AsJson() is not null && child.Stdout.Length>100000 && child.Stderr.Contains("separate child diagnostic"),"process EOF drains full JSON and separate stderr");
var overflow=await Iperf3Runner.RunAsync(Environment.ProcessPath!,new[]{"--child-overflow"});
Check(overflow.ExitCode==0 && overflow.OutputTruncated && overflow.Stdout.Length==8*1024*1024 && overflow.AsJson() is null,"bounded Windows output drains oversized child");
var watch=System.Diagnostics.Stopwatch.StartNew();bool timedOut=false;
try{await Iperf3Runner.RunAsync(Environment.ProcessPath!,new[]{"--child-delay"},timeout:TimeSpan.FromMilliseconds(500));}catch(TimeoutException){timedOut=true;}
Check(timedOut && watch.Elapsed<TimeSpan.FromSeconds(8),"Windows child deadline kills and reaps process");
// ---------------- stall / burst detection ----------------
{
    var d = new StallDetector(300, "probe"); var wall = now; double t = 0; var stallsSeen = new List<StallEvent>(); var secondsSeen = new List<SecondStats>();
    void F(double age) { var (s, st) = d.Frame(t, wall.AddSeconds(t), age); if (s is not null) secondsSeen.Add(s); if (st is not null) stallsSeen.Add(st); }
    for (int i = 0; i < 90; i++) { F(125); t += 1 / 30.0; }          // 3 s steady 30 fps
    t += 2.0;                                                         // 2 s delivery pause
    for (int i = 0; i < 60; i++) { F(2125 - i * 33.3); t += 0.001; }  // backlog burst
    for (int i = 0; i < 60; i++) { t += 1 / 30.0; F(125); }           // live again
    var burst = stallsSeen.SingleOrDefault();
    Check(burst is not null && Math.Abs(burst.GapMs - 2033) < 40 && burst.BurstFrames >= 60 && Math.Abs(burst.ExpectedFrames - 30) < 2 && burst.PeakAgeMs > 2100 && Math.Abs(burst.AgeStepMs ?? 99) < 1,
        "stall then burst: gap, burst size, peak age, no lasting step");
    Check(secondsSeen.Any(s => s.Frames >= 60 && s.MaxAgeMs > 2000) && secondsSeen.Take(2).All(s => s.Frames is >= 29 and <= 31 && s.MinAgeMs == 125),
        "per-second stats count every frame and keep min/max age");

    var display = new StallDetector(300, "screen"); t = 0; StallEvent? ratchet = null;
    for (int i = 0; i < 45; i++) { display.Frame(t, wall, 300); t += 1 / 15.0; }
    t += 3.0;
    for (int i = 0; i < 30; i++) { var (_, st) = display.Frame(t, wall, 3300); ratchet ??= st; t += 1 / 15.0; }
    Check(ratchet is not null && Math.Abs(ratchet.AgeStepMs!.Value - 3000) < 1 && ratchet.BurstFrames <= 16, "display freeze then paced playback is a lasting +3 s step (ratchet)");
    Check(ratchet!.Interpretation!.Contains("permanent") && burst!.Interpretation!.Contains("burst"), "stall interpretation distinguishes ratchet from catch-up burst");

    var slow = new StallDetector(300); t = 0;
    for (int i = 0; i < 50; i++) { slow.Frame(t, wall, 100); t += 0.2; }
    Check(slow.StallCount == 0, "5 fps spacing is not a stall at a 300 ms threshold");
    slow.Frame(t + 1.0, wall, 100);
    Check(slow.StallCount == 1 && slow.LongestGapMs > 1100, "a 1.2 s gap on a 5 fps stream is a stall");
}

// ---------------- probe options / clock / SDP ----------------
{
    var o = new MonitorOptions { DeviceId = "x", StreamProfile = "ACS_Pro_High_17744", Resolution = "2592x1944", Fps = 30 }; o.Validate();
    Check(o.ProbeQuery() == "streamprofile=ACS_Pro_High_17744&onvifreplayext=1&audio=0", "stream profile query matches production encoder settings");
    o.Audio = true; Check(!o.ProbeQuery().Contains("audio=0"), "audio kept when requested");
    Check(new MonitorOptions { Resolution = "1920x1080", Fps = 15, Audio = true }.ProbeQuery() == "videocodec=h264&audio=1&fps=15&resolution=1920x1080&onvifreplayext=1", "explicit stream query");
    Reject(() => new MonitorOptions { StreamProfile = "a&resolution=1" }.Validate(), "profile name injection rejected");
    Reject(() => new MonitorOptions { Resolution = "99999x1" }.Validate(), "absurd resolution rejected");
    Reject(() => new MonitorOptions { Method = "screen", AutomaticRecovery = true }.Validate(), "screen method has no recovery control");
    Reject(() => new MonitorOptions { Method = "screen", ScreenRegion = [1, 2, 3] }.Validate(), "screen region needs four values");
    Reject(() => new MonitorOptions { StallMs = 5 }.Validate(), "stall threshold bounds");
    var copy = new MonitorOptions { ScreenRegion = [1, 2, 300, 50] }; var c2 = copy.Copy(); c2.ScreenRegion![0] = 9;
    Check(copy.ScreenRegion[0] == 1, "options copy does not share the region array");

    var ntp = ClockEstimate.FromDeviceNtp(true, -0.06, now);
    Check(ntp is not null && ntp.OffsetMs == 0 && Math.Abs(ntp.UncertaintyMs - 110) < 0.01 && ntp.Source == "ntp_assumed", "NTP-assumed clock widens uncertainty by device offset");
    Check(ClockEstimate.FromDeviceNtp(false, 0.001, now) is null && ClockEstimate.FromDeviceNtp(true, double.NaN, now) is null, "unsynchronized NTP gives no clock");
    var p2 = new LatencyPolicy(); Check(p2.Observe(now, 900, ClockEstimate.FromDeviceNtp(true, 0.5, now)!.UncertaintyMs, 0, "t", "t").State == "unknown", "large NTP offset makes timing unknown, not healthy");

    const string sdp = "v=0\r\nm=video 0 RTP/AVP 96\r\nb=AS:50000\r\na=framerate:30.000000\r\na=control:rtsp://192.0.2.1/axis-media/media.amp/stream=0?streamprofile=P\r\na=rtpmap:96 H264/90000\r\nm=audio 0 RTP/AVP 97\r\na=control:rtsp://192.0.2.1/axis-media/media.amp/stream=1?streamprofile=P\r\na=rtpmap:97 MPEG4-GENERIC/16000/1\r\n";
    var (vc, rate, ac) = RtspProbe.ParseSdp(sdp);
    Check(vc!.EndsWith("stream=0?streamprofile=P") && rate == 90000 && ac!.EndsWith("stream=1?streamprofile=P"), "SDP: control before rtpmap, audio track found, audio clock not used");
}

// ---------------- screen overlay reader ----------------
{
    var fx = Path.Combine(AppContext.BaseDirectory, "fixtures");
    var reader = Axperf.Server.Monitoring.Screen.OverlayReader.WithDefaultTemplates();
    var clean = Axperf.Server.Monitoring.Screen.GrayImage.ReadPgm(File.ReadAllBytes(Path.Combine(fx, "overlay_clean_165904.pgm")));
    var bar = Axperf.Server.Monitoring.Screen.GrayImage.ReadPgm(File.ReadAllBytes(Path.Combine(fx, "overlay_bar_212051.pgm")));
    Check(reader.TemplateCount >= 10 && reader.Read(clean, out var w1) == "16:59:03.73" && w1 <= reader.LowConfidence, "reads a real ACS overlay crop");
    Check(reader.Read(bar, out var w2) == "21:20:51.32" && w2 <= reader.LowConfidence, "ignores another window's edge across the crop");
    var web = Axperf.Server.Monitoring.Screen.GrayImage.ReadPgm(File.ReadAllBytes(Path.Combine(fx, "overlay_web_05523483.pgm")));
    var desk = Axperf.Server.Monitoring.Screen.GrayImage.ReadPgm(File.ReadAllBytes(Path.Combine(fx, "overlay_desk_05523457.pgm")));
    Check(reader.Read(web, out var w3) == "05:52:34.83" && w3 <= reader.LowConfidence, "reads a small (95x21) ACS web-client overlay");
    Check(reader.Read(desk, out var w4) == "05:52:34.57" && w4 <= reader.LowConfidence, "reads a desktop overlay that matches less tightly");
    var blank = new Axperf.Server.Monitoring.Screen.GrayImage(280, 52, new byte[280 * 52]);
    Check(reader.Read(blank, out _) is null, "empty box is not a reading");

    var src = Axperf.Server.Monitoring.Screen.OverlayReader.SourceUtc("23:59:59.90", new DateTimeOffset(2026, 12, 3, 0, 0, 0, 200, TimeSpan.Zero), TimeZoneInfo.Utc);
    Check(src == new DateTimeOffset(2026, 12, 2, 23, 59, 59, 900, TimeSpan.Zero), "overlay time just before midnight maps to the previous day");

    var px = new byte[1280 * 720]; var rng = new Random(7);
    for (int i = 0; i < px.Length; i++) px[i] = (byte)(90 + rng.Next(60));
    for (int y = 0; y < clean.Height; y++) Buffer.BlockCopy(clean.Pixels, y * clean.Width, px, (40 + y) * 1280 + 300, clean.Width);
    var screen = new Axperf.Server.Monitoring.Screen.GrayImage(1280, 720, px);
    var found = reader.Locate(screen);
    Check(found is not null && found[0] == 300 && found[1] == 40 && found[2] == 280 && found[3] == 52, "locates the overlay box on a full screen");
    Check(reader.Locate(new Axperf.Server.Monitoring.Screen.GrayImage(640, 360, Enumerable.Repeat((byte)120, 640 * 360).ToArray())) is null, "no overlay, no region");
    var g = new Axperf.Server.Monitoring.Screen.ReadingGate(); var t0 = now; var v = Axperf.Server.Monitoring.Screen.ReadingGate.Verdict.Accept;
    bool steady = true; for (int i = 0; i < 30; i++) steady &= g.Offer(t0.AddSeconds(i / 15.0 - 5), t0.AddSeconds(i / 15.0)) == v;   // 5 s behind, 15 fps
    var bogus = g.Offer(t0.AddHours(-1.4), t0.AddSeconds(2.05));                                                                    // misread
    var resume = g.Offer(t0.AddSeconds(2.1 - 5), t0.AddSeconds(2.1));
    var jump1 = g.Offer(t0.AddSeconds(4.0 - 0.3), t0.AddSeconds(4.0));                                                               // reconnect: now 0.3 s behind
    var jump2 = g.Offer(t0.AddSeconds(4.066 - 0.3), t0.AddSeconds(4.066));
    Check(steady && bogus == Axperf.Server.Monitoring.Screen.ReadingGate.Verdict.Hold && resume == v, "misread overlay time is held and discarded");
    Check(jump1 == Axperf.Server.Monitoring.Screen.ReadingGate.Verdict.Hold && jump2 == Axperf.Server.Monitoring.Screen.ReadingGate.Verdict.AcceptJump && Math.Abs(g.LastJumpMs + 4700) < 5, "genuine delay drop accepted after confirmation");
    var png = clean.ToPng();
    Check(png.Take(8).SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }) && png.Skip(png.Length - 8).Take(4).SequenceEqual("IEND"u8.ToArray()), "evidence crops are valid PNG files");
}

// ---------------- device connection watch ----------------
{
    var k1 = new DeviceConnectionWatch.Key(50000, 443); var k2 = new DeviceConnectionWatch.Key(50001, 443); var k3 = new DeviceConnectionWatch.Key(50002, 443);
    var (added, removed) = DeviceConnectionWatch.Diff([k1, k2], [k2, k3]);
    Check(added.SequenceEqual([k3]) && removed.SequenceEqual([k1]), "connection set diff for reconnect reporting");
    Check(DeviceConnectionWatch.Port(0x5000) == 80 && DeviceConnectionWatch.Port(0xBB01) == 443, "network byte order ports");
    var seen = new List<(string Kind, string Message)>();
    var cw = new DeviceConnectionWatch("192.0.2.10", 300, (k, m) => seen.Add((k, m)));
    var conn = DeviceConnectionWatch.NewTestConnection(); double t = 0; long total = 0;
    for (int i = 0; i < 30; i++) { total += 50_000; cw.AnalyzeTest(conn, t, total); t += 0.1; }   // 4 Mbit/s
    for (int i = 0; i < 20; i++) { cw.AnalyzeTest(conn, t, total); t += 0.1; }                    // 2 s nothing
    total += 1_000_000; cw.AnalyzeTest(conn, t, total); t += 0.1;                                  // backlog burst
    for (int i = 0; i < 12; i++) { total += 50_000; cw.AnalyzeTest(conn, t, total); t += 0.1; }
    var gap = seen.SingleOrDefault(e => e.Kind == "ingest_gap");
    Check(gap.Message is not null && gap.Message.Contains("for 2") && gap.Message.Contains("normal"), "ingest gap then burst on a streaming connection");
    var idle = DeviceConnectionWatch.NewTestConnection(); seen.Clear(); t = 0;
    for (int i = 0; i < 40; i++) { cw.AnalyzeTest(idle, t, i % 20 == 0 ? i * 10 : (i / 20) * 200); t += 0.1; }
    Check(!seen.Any(e => e.Kind == "ingest_gap"), "idle control connection gaps are ignored");
    if (OperatingSystem.IsWindows()) { var live = new DeviceConnectionWatch("127.0.0.1", 300, (_, _) => { }); live.Poll(0); live.Poll(1.1); Check(live.Snapshot() is not null, "live TCP table read"); }
}

Console.WriteLine($"{passed} checks passed. Isolated data: {root}");
