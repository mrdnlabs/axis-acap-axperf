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
Console.WriteLine($"{passed} checks passed. Isolated data: {root}");
