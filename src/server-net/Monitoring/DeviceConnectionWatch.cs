using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
namespace Axperf.Server.Monitoring;

/// <summary>
/// Passive view of the TCP connections other processes on this host (typically AcsService) hold to the
/// monitored device: the production stream, not a test stream. Reports reconnects (connections replaced),
/// and, when Windows TCP extended statistics are available (enabling them requires an elevated process),
/// per-connection receive gaps followed by bursts, data queued for an application that is not reading,
/// zero receive windows, and retransmission timeouts. Payload is never read; HTTPS doesn't matter.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DeviceConnectionWatch
{
    // ---------------- native ----------------
    [DllImport("iphlpapi.dll")] private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool order, int af, int tableClass, int reserved);
    [DllImport("iphlpapi.dll")] private static extern uint SetPerTcpConnectionEStats(ref TcpRow row, int type, ref byte rw, uint rwVersion, uint rwSize, uint offset);
    [DllImport("iphlpapi.dll")] private static extern uint GetPerTcpConnectionEStats(ref TcpRow row, int type, IntPtr rw, uint rwVersion, uint rwSize, IntPtr ros, uint rosVersion, uint rosSize, IntPtr rod, uint rodVersion, uint rodSize);
    [StructLayout(LayoutKind.Sequential)] private struct TcpRow { public uint State, LocalAddr, LocalPort, RemoteAddr, RemotePort; }
    [StructLayout(LayoutKind.Sequential)] private struct DataRod { public ulong DataBytesOut, DataSegsOut, DataBytesIn, DataSegsIn, SegsOut, SegsIn; public uint SoftErrors, SoftErrorReason, SndUna, SndNxt, SndMax; public ulong ThruBytesAcked; public uint RcvNxt; public ulong ThruBytesReceived; }
    [StructLayout(LayoutKind.Sequential)] private struct RecRod { public uint CurRwinSent, MaxRwinSent, MinRwinSent, LimRwin, DupAckEpisodes, DupAcksOut, CeRcvd, EcnSent, EcnNoncesRcvd, CurReasmQueue, MaxReasmQueue; public UIntPtr CurAppRQueue, MaxAppRQueue; public byte WinScaleSent; }
    private const int TcpTableOwnerModuleAll = 8, AfInet = 2, EstatsData = 1, EstatsPath = 3, EstatsRec = 5, PathRodFields = 40;
    private const int RowSize = 160; // MIB_TCPROW_OWNER_MODULE
    private const uint ErrorAccessDenied = 5;

    // ---------------- state ----------------
    public sealed record Key(int LocalPort, int RemotePort);
    private sealed class Conn
    {
        public required Key Key; public required int Pid; public required string Process; public DateTimeOffset? Created; public TcpRow Row;
        public bool EstatsOn; public long? LastBytes; public double LastSample;
        public double ZeroSince = -1; public long BytesSinceGap; public double GapEndedAt = -1, GapMs;
        public readonly Queue<(double T, long Bytes)> Window = new();
        public double? RateKbps; public long? AppQueue, MinRwin, Timeouts, Retrans; public double? RttMs; public long? MaxAppQueue;
        public long? LastTimeouts;
        public double? RateBeforeGap;
        public double BacklogSince = -1; public long BacklogPeak;
        public double SeenSince;
    }
    public const double LongLivedSeconds = 30;
    private readonly uint remote;
    private readonly int ownPid = Environment.ProcessId;
    private readonly double gapMs;
    private readonly Dictionary<Key, Conn> conns = new();
    private readonly Action<string, string> onEvent;
    private bool? estatsAllowed;
    private bool first = true;
    public string EstatsStatus { get; private set; } = "not attempted";

    public DeviceConnectionWatch(string deviceIp, double gapMs, Action<string, string> onEvent)
    {
        var ip = IPAddress.Parse(deviceIp);
        if (ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) throw new ArgumentException("IPv4 device address required");
        remote = BitConverter.ToUInt32(ip.GetAddressBytes(), 0);
        this.gapMs = gapMs; this.onEvent = onEvent;
    }

    public static int Port(uint networkOrder) => (int)(((networkOrder & 0xFF) << 8) | ((networkOrder >> 8) & 0xFF));

    /// <summary>Pure diff of connection sets, for reconnect reporting.</summary>
    public static (Key[] Added, Key[] Removed) Diff(IReadOnlyCollection<Key> before, IReadOnlyCollection<Key> after) =>
        (after.Except(before).ToArray(), before.Except(after).ToArray());

    /// <summary>
    /// Call ~10 times per second with a monotonic clock in seconds. The system TCP table (thousands of rows on an
    /// ACS server with hundreds of cameras) is read at most once per second; only this device's connections are
    /// sampled at the full rate.
    /// </summary>
    public void Poll(double mono)
    {
        if (first || mono - lastTableRead >= 1.0) { lastTableRead = mono; RefreshTable(mono); }
        foreach (var c in conns.Values) if (c.EstatsOn) Sample(c, mono);
    }

    private double lastTableRead;
    private HashSet<Key> pendingNew = new();
    private void RefreshTable(double mono)
    {
        var current = ReadTable();
        // Debounce: a new connection counts once it survives two consecutive table reads (>= ~1 s), so short-lived
        // HTTP requests (VAPIX polls, health checks) are not reported as reconnects. Existing ones count at start.
        var stable = current.Keys.Where(k => first || conns.ContainsKey(k) || pendingNew.Contains(k)).ToHashSet();
        pendingNew = current.Keys.Where(k => !stable.Contains(k)).ToHashSet();
        current = current.Where(kv => stable.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
        var (added, removed) = Diff(conns.Keys.ToArray(), current.Keys.ToArray());
        // Only long-lived connections closing (a stream session ending) or several opening at once (stream sessions
        // being set up) are reported; short API/event calls that come and go are not reconnects.
        var closedLong = removed.Select(k => conns[k]).Where(c => mono - c.SeenSince >= LongLivedSeconds).ToArray();
        foreach (var k in removed) conns.Remove(k);
        foreach (var k in added)
        {
            var c = current[k]; c.SeenSince = first ? double.NegativeInfinity : mono; conns[k] = c;
            if (estatsAllowed != false) EnableEstats(c);
        }
        if (!first && (closedLong.Length > 0 || added.Length >= 2))
        {
            static string Who(IEnumerable<Conn> cs) => string.Join(", ", cs.GroupBy(c => c.Process).Select(g => $"{g.Count()}× {g.Key}"));
            var opened = added.Select(k => current[k]).ToArray();
            onEvent("device_connections", (closedLong.Length > 0 ? $"{closedLong.Length} long-lived connection(s) closed ({Who(closedLong)})" : "") +
                (closedLong.Length > 0 && opened.Length > 0 ? "; " : "") + (opened.Length > 0 ? $"{opened.Length} opened ({Who(opened)})" : "") +
                (closedLong.Length > 0 && opened.Length > 0 ? " — a reconnect: fresh stream sessions start at live" : closedLong.Length > 0 ? " — stream session(s) ended" : " — new stream session(s)"));
        }
        first = false;
    }

    public DeviceConnection[] Snapshot() => conns.Values.OrderByDescending(c => c.RateKbps ?? 0).Take(32)
        .Select(c => new DeviceConnection(c.Process, c.Pid, c.Key.LocalPort, c.Key.RemotePort, c.Created, c.RateKbps, c.LastBytes, c.AppQueue, c.MinRwin, c.Timeouts, c.Retrans, c.RttMs)).ToArray();

    private Dictionary<Key, Conn> ReadTable()
    {
        var result = new Dictionary<Key, Conn>();
        int size = 0; GetExtendedTcpTable(IntPtr.Zero, ref size, false, AfInet, TcpTableOwnerModuleAll, 0);
        if (size <= 0) return result;
        size += 16 * RowSize;
        var buf = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedTcpTable(buf, ref size, false, AfInet, TcpTableOwnerModuleAll, 0) != 0) return result;
            int n = Marshal.ReadInt32(buf);
            for (int i = 0; i < n; i++)
            {
                var row = buf + 8 + i * RowSize;
                uint state = (uint)Marshal.ReadInt32(row, 0), raddr = (uint)Marshal.ReadInt32(row, 12);
                if (raddr != remote || state != 5 /*ESTABLISHED*/) continue;
                int pid = Marshal.ReadInt32(row, 20); if (pid == ownPid) continue;
                var key = new Key(Port((uint)Marshal.ReadInt32(row, 8)), Port((uint)Marshal.ReadInt32(row, 16)));
                if (conns.TryGetValue(key, out var known) && known.Pid == pid) { result[key] = known; continue; }
                long ft = Marshal.ReadInt64(row, 24);
                result[key] = new Conn
                {
                    Key = key, Pid = pid, Process = ProcessName(pid), Created = ft > 0 ? DateTimeOffset.FromFileTime(ft) : null,
                    Row = new TcpRow { State = state, LocalAddr = (uint)Marshal.ReadInt32(row, 4), LocalPort = (uint)Marshal.ReadInt32(row, 8), RemoteAddr = raddr, RemotePort = (uint)Marshal.ReadInt32(row, 16) }
                };
            }
        }
        finally { Marshal.FreeHGlobal(buf); }
        return result;
    }

    private static string ProcessName(int pid) { try { using var p = Process.GetProcessById(pid); return p.ProcessName; } catch (ArgumentException) { return "pid " + pid; } catch (InvalidOperationException) { return "pid " + pid; } }

    private void EnableEstats(Conn c)
    {
        byte on = 1; var row = c.Row;
        uint r1 = SetPerTcpConnectionEStats(ref row, EstatsData, ref on, 0, 1, 0);
        uint r2 = r1 == 0 ? SetPerTcpConnectionEStats(ref row, EstatsRec, ref on, 0, 1, 0) : r1;
        uint r3 = r2 == 0 ? SetPerTcpConnectionEStats(ref row, EstatsPath, ref on, 0, 1, 0) : r2;
        if (r3 == 0) { c.EstatsOn = true; if (estatsAllowed != true) { estatsAllowed = true; EstatsStatus = "enabled"; } return; }
        if (r3 == ErrorAccessDenied) { estatsAllowed = false; EstatsStatus = "unavailable: TCP extended statistics need an elevated (administrator) axperf process; reconnect tracking still works"; onEvent("connection_stats", EstatsStatus); }
        else EstatsStatus = "unavailable (error " + r3 + ")";
    }

    private void Sample(Conn c, double mono)
    {
        var row = c.Row;
        int dataSize = Marshal.SizeOf<DataRod>(), recSize = Marshal.SizeOf<RecRod>(), pathSize = PathRodFields * 4;
        var buf = Marshal.AllocHGlobal(Math.Max(dataSize, Math.Max(recSize, pathSize)));
        try
        {
            if (GetPerTcpConnectionEStats(ref row, EstatsData, IntPtr.Zero, 0, 0, IntPtr.Zero, 0, 0, buf, 0, (uint)dataSize) != 0) { c.EstatsOn = false; return; }
            var data = Marshal.PtrToStructure<DataRod>(buf);
            if (GetPerTcpConnectionEStats(ref row, EstatsRec, IntPtr.Zero, 0, 0, IntPtr.Zero, 0, 0, buf, 0, (uint)recSize) == 0)
            {
                var rec = Marshal.PtrToStructure<RecRod>(buf);
                c.AppQueue = (long)rec.CurAppRQueue.ToUInt64(); c.MinRwin = rec.MinRwinSent;
                c.MaxAppQueue = c.MaxAppQueue is { } mq ? Math.Max(mq, c.AppQueue.Value) : c.AppQueue;
                Backlog(c, mono);
            }
            if (GetPerTcpConnectionEStats(ref row, EstatsPath, IntPtr.Zero, 0, 0, IntPtr.Zero, 0, 0, buf, 0, (uint)pathSize) == 0)
            {
                c.Timeouts = (uint)Marshal.ReadInt32(buf, 1 * 4); c.Retrans = (uint)Marshal.ReadInt32(buf, 5 * 4);
                var rtt = (uint)Marshal.ReadInt32(buf, 27 * 4); c.RttMs = rtt == uint.MaxValue ? null : rtt;
                if (c.LastTimeouts is { } lt && c.Timeouts > lt) onEvent("ingest_timeout", $"Retransmission timeout on :{c.Key.LocalPort} ({c.Process}) — packets lost on the path from the device");
                c.LastTimeouts = c.Timeouts;
            }
            Analyze(c, mono, (long)data.DataBytesIn);
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    /// <summary>Data received by the kernel but not yet read by the owning process (e.g. AcsService frozen or overloaded).</summary>
    private void Backlog(Conn c, double mono)
    {
        const long high = 256 * 1024, low = 64 * 1024;
        if (c.AppQueue is not { } q) return;
        if (q >= high && c.BacklogSince < 0) { c.BacklogSince = mono; c.BacklogPeak = q; }
        else if (c.BacklogSince >= 0)
        {
            c.BacklogPeak = Math.Max(c.BacklogPeak, q);
            if (q < low)
            {
                onEvent("receiver_backlog", $"{c.Process} left up to {c.BacklogPeak / 1024.0:0} KiB unread on :{c.Key.LocalPort} for {(mono - c.BacklogSince) * 1000:0} ms" +
                    (c.MinRwin == 0 ? "; receive window reached zero (device had to hold the stream)" : ""));
                c.BacklogSince = -1; c.BacklogPeak = 0;
            }
        }
    }

    /// <summary>Gap/burst analysis on cumulative received bytes.</summary>
    private void Analyze(Conn c, double mono, long bytesIn)
    {
        if (c.LastBytes is { } prev)
        {
            long delta = Math.Max(0, bytesIn - prev);
            c.Window.Enqueue((mono, delta)); while (c.Window.Count > 0 && mono - c.Window.Peek().T > 10) c.Window.Dequeue();
            var span = c.Window.Count > 1 ? mono - c.Window.First().T : 0;
            c.RateKbps = span > 0.5 ? c.Window.Sum(w => w.Bytes) * 8 / 1000.0 / span : null;
            if (delta == 0) { if (c.ZeroSince < 0) { c.ZeroSince = c.LastSample; c.RateBeforeGap = c.RateKbps; c.MaxAppQueue = c.AppQueue; } }
            else
            {
                if (c.ZeroSince >= 0)
                {
                    var gap = (mono - c.ZeroSince) * 1000;
                    // only for connections that normally stream (> 64 kbit/s), so idle control connections don't count
                    if (gap >= gapMs && (c.RateBeforeGap ?? 0) > 64) { c.GapEndedAt = mono; c.GapMs = gap; c.BytesSinceGap = 0; }
                    c.ZeroSince = -1;
                }
                if (c.GapEndedAt >= 0) c.BytesSinceGap += delta;
            }
            if (c.GapEndedAt >= 0 && mono - c.GapEndedAt >= 1.0)
            {
                var normalPerSecond = c.RateBeforeGap is { } r && r > 0 ? r * 1000 / 8 : 0;
                var factor = normalPerSecond > 0 ? c.BytesSinceGap / normalPerSecond : 0;
                onEvent("ingest_gap", $"No data on :{c.Key.LocalPort} ({c.Process}) for {c.GapMs:0} ms, then {c.BytesSinceGap / 1024.0:0} KiB in 1 s (≈{factor:0.0}× normal)" +
                    (c.MaxAppQueue is > 0 ? $"; up to {c.MaxAppQueue / 1024.0:0} KiB waiting for {c.Process} to read" : "") +
                    (c.MinRwin == 0 ? "; receive window reached zero" : ""));
                c.GapEndedAt = -1;
            }
        }
        c.LastBytes = bytesIn; c.LastSample = mono;
    }

    /// <summary>Test hook: a synthetic connection for <see cref="Analyze"/>.</summary>
    internal static object NewTestConnection() => new Conn { Key = new(1, 443), Pid = 1, Process = "test" };
    internal void AnalyzeTest(object c, double mono, long bytes) => Analyze((Conn)c, mono, bytes);
}
