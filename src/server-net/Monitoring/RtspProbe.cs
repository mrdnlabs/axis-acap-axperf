using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using Axperf.Server.Devices;
namespace Axperf.Server.Monitoring;

public sealed record RtspMessage(int Status, Dictionary<string, string> Headers, byte[] Body, int? Channel = null);
/// <summary>Owns one RTSP subscription. Never issues device/service restart commands.</summary>
public sealed class RtspProbe(DeviceRecord device, string password, MonitorOptions options) : IAsyncDisposable
{
    private readonly TcpClient tcp = new();
    private Stream? stream;
    private int cseq, nonceCount;
    private string? challenge, session;
    private Uri? aggregate;
    public async Task<int> ConnectAsync(CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(TimeSpan.FromSeconds(15));
        await tcp.ConnectAsync(device.Ip, options.RtspPort, deadline.Token);
        stream = tcp.GetStream();
        if (options.UseTls) { var ssl = new SslStream(stream, false, (_, _, _, errors) => device.TrustSelfSignedCert || errors == SslPolicyErrors.None); await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = device.Ip }, deadline.Token); stream = ssl; }
        aggregate = new UriBuilder(options.UseTls ? "rtsps" : "rtsp", device.Ip, options.RtspPort, "/axis-media/media.amp")
        {
            Query = options.ProbeQuery()
        }.Uri;
        var describe = await RequestAsync("DESCRIBE", aggregate, "Accept: application/sdp\r\n", deadline.Token);
        var (control, rate, audioControl) = ParseSdp(Encoding.UTF8.GetString(describe.Body));
        if (control is null || rate is < 1 or > 1000000) throw new InvalidDataException("RTSP video track unavailable");
        var baseUri = describe.Headers.TryGetValue("Content-Base", out var root) ? new Uri(root) : new Uri(aggregate.GetLeftPart(UriPartial.Path) + "/");
        var track = Track(baseUri, control);
        var setup = await RequestAsync("SETUP", track, "Transport: RTP/AVP/TCP;unicast;interleaved=0-1\r\n", deadline.Token);
        if (!setup.Headers.TryGetValue("Session", out var sid)) throw new InvalidDataException("RTSP session id missing");
        session = sid.Split(';')[0];
        if (session.Length > 256 || session.Any(c => c < ' ' || c == '\u007f')) throw new InvalidDataException("Invalid RTSP session id");
        // Production streams usually carry audio; subscribing makes the device send exactly that load.
        // Audio packets arrive on interleaved channels 2-3 and are counted but not timed.
        if (options.Audio && audioControl is not null) await RequestAsync("SETUP", Track(baseUri, audioControl), "Transport: RTP/AVP/TCP;unicast;interleaved=2-3\r\n", deadline.Token);
        await RequestAsync("PLAY", aggregate, "", deadline.Token);
        return rate;
    }
    private Uri Track(Uri baseUri, string control)
    {
        var track = Uri.TryCreate(control, UriKind.Absolute, out var absolute) ? absolute : new Uri(baseUri, control);
        if (track.Host != aggregate!.Host || (track.Port<0?options.RtspPort:track.Port) != aggregate.Port || track.Scheme != aggregate.Scheme) throw new InvalidDataException("RTSP track points outside this device");
        return track;
    }
    /// <summary>Video control + clock rate (H.264/H.265) and the first audio track's control, if any.</summary>
    public static (string? VideoControl, int Rate, string? AudioControl) ParseSdp(string sdp)
    {
        string? media = null, video = null, audio = null; int rate = 90000; int videoSections = 0;
        foreach (var line in sdp.Replace("\r", "").Split('\n'))
        {
            if (line.StartsWith("m=")) { media = line.StartsWith("m=video ") ? "video" : line.StartsWith("m=audio ") ? "audio" : "other"; if (media == "video") videoSections++; continue; }
            if (line.StartsWith("a=control:"))
            {
                var c = line[10..].Trim();
                if (media == "video" && video is null) video = c;
                else if (media == "audio" && audio is null) audio = c;
            }
            if (media == "video" && videoSections == 1 && line.StartsWith("a=rtpmap:") && (line.Contains("H264/", StringComparison.OrdinalIgnoreCase) || line.Contains("H265/", StringComparison.OrdinalIgnoreCase)) && int.TryParse(line.Split('/').Last(), out var parsed)) rate = parsed;
        }
        return (video, rate, audio);
    }
    private async Task SendAsync(string method, Uri uri, string extra, CancellationToken ct)
    {
        var auth = challenge is null ? "" : "Authorization: " + RtspAuthentication.Digest(challenge, device.Username, password, method, uri.AbsoluteUri, ++nonceCount) + "\r\n";
        var text = $"{method} {uri.AbsoluteUri} RTSP/1.0\r\nCSeq: {++cseq}\r\nUser-Agent: axperf/0.5\r\n" + auth + (session is null ? "" : $"Session: {session}\r\n") + extra + "\r\n";
        await stream!.WriteAsync(Encoding.UTF8.GetBytes(text), ct);
    }
    private async Task<RtspMessage> RequestAsync(string method, Uri uri, string extra, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            await SendAsync(method, uri, extra, ct);
            RtspMessage message; do { message = await ReadAsync(ct); } while (message.Channel is not null);
            if (message.Status == 401 && message.Headers.TryGetValue("WWW-Authenticate", out var value)) { challenge = value; nonceCount = 0; continue; }
            if (message.Status != 200) throw new IOException($"RTSP {method} failed: {message.Status}");
            return message;
        }
        throw new IOException("RTSP authentication failed");
    }
    public Task KeepAliveAsync(CancellationToken ct) => SendAsync("OPTIONS", aggregate!, "", ct);
    public async Task<RtspMessage> ReadAsync(CancellationToken ct)
    {
        if (stream is null) throw new InvalidOperationException("RTSP not connected");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(TimeSpan.FromSeconds(12));
        var first = new byte[1]; await stream.ReadExactlyAsync(first, deadline.Token);
        if (first[0] == '$')
        {
            var header = new byte[3]; await stream.ReadExactlyAsync(header, deadline.Token);
            var length = (header[1] << 8) | header[2]; if (length < 4) throw new InvalidDataException("Invalid interleaved packet");
            var packet = new byte[length]; await stream.ReadExactlyAsync(packet, deadline.Token);
            return new(0, new(), packet, header[0]);
        }
        var bytes = new List<byte>(512) { first[0] };
        while (bytes.Count < 16384) { await stream.ReadExactlyAsync(first, deadline.Token); bytes.Add(first[0]); int n = bytes.Count; if (n >= 4 && bytes[n - 4] == 13 && bytes[n - 3] == 10 && bytes[n - 2] == 13 && bytes[n - 1] == 10) break; }
        if (bytes.Count >= 16384) throw new InvalidDataException("RTSP headers too large");
        var lines = Encoding.UTF8.GetString(bytes.ToArray()).Split("\r\n");
        var status = lines[0].Split(' '); if (status.Length < 2 || !status[0].StartsWith("RTSP/") || !int.TryParse(status[1], out var code)) throw new InvalidDataException("Invalid RTSP response");
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1)) {
            var split=line.IndexOf(':');if(split<=0)continue;
            var key=line[..split].Trim();var value=line[(split+1)..].Trim();
            if(key.Equals("WWW-Authenticate",StringComparison.OrdinalIgnoreCase)) {
                var digest=value.IndexOf("Digest ",StringComparison.OrdinalIgnoreCase);
                if(digest>=0)value=value[digest..];
                else if(headers.TryGetValue(key,out var prior) && prior.StartsWith("Digest ",StringComparison.OrdinalIgnoreCase))continue;
            }
            headers[key]=value;
        }
        int size = 0; if (headers.TryGetValue("Content-Length", out var contentLength) && (!int.TryParse(contentLength, out size) || size < 0 || size > 262144)) throw new InvalidDataException("RTSP body too large");
        var body = new byte[size]; if (size > 0) await stream.ReadExactlyAsync(body, deadline.Token);
        return new(code, headers, body);
    }
    public async ValueTask DisposeAsync()
    {
        try { if (session is not null && aggregate is not null && stream is not null) { using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1)); await SendAsync("TEARDOWN", aggregate, "", timeout.Token); } }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
        stream?.Dispose(); tcp.Dispose();
    }
}
