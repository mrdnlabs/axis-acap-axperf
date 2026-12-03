using System.Buffers.Binary;
using System.Diagnostics;
namespace Axperf.Server.Monitoring;

public sealed record FrameTiming(DateTimeOffset SourceUtc, uint Timestamp, uint Ssrc, string Method);
public sealed class RtpTiming(string method = "auto", int clockRate = 90000)
{
    private uint? ssrc, srTimestamp;
    private DateTimeOffset? srUtc;
    private long? srReceived;
    private ushort? lastSequence;
    private bool frameDamaged;
    private uint? extensionTimestamp;
    private DateTimeOffset? extensionUtc;
    public long SequenceGaps { get; private set; }
    public static DateTimeOffset Ntp(ulong value, DateTimeOffset near)
    {
        var epoch = new DateTimeOffset(1900, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var seconds = (double)(value >> 32) + (value & 0xffffffffUL) / 4294967296.0;
        var era = Math.Round(((near - epoch).TotalSeconds - seconds) / 4294967296.0);
        return epoch.AddSeconds(seconds + era * 4294967296.0);
    }
    public void Rtcp(ReadOnlySpan<byte> packet, DateTimeOffset received)
    {
        while (packet.Length >= 4)
        {
            if ((packet[0] >> 6) != 2) return;
            var length = (BinaryPrimitives.ReadUInt16BigEndian(packet[2..]) + 1) * 4;
            if (length < 4 || length > packet.Length) return;
            if (packet[1] == 200 && length >= 28)
            {
                var source = BinaryPrimitives.ReadUInt32BigEndian(packet[4..]);
                // Do not apply reports from another SSRC to this video stream.
                if (ssrc is null || ssrc == source)
                {
                    ssrc = source; srTimestamp = BinaryPrimitives.ReadUInt32BigEndian(packet[16..]);
                    srUtc = Ntp(BinaryPrimitives.ReadUInt64BigEndian(packet[8..]), received); srReceived = Stopwatch.GetTimestamp();
                }
            }
            packet = packet[length..];
        }
    }
    public FrameTiming? Rtp(ReadOnlySpan<byte> packet, DateTimeOffset received)
    {
        if (packet.Length < 12 || (packet[0] >> 6) != 2) return null;
        var source = BinaryPrimitives.ReadUInt32BigEndian(packet[8..]);
        if (ssrc is { } old && old != source) { srTimestamp = null; srUtc = null; srReceived = null; lastSequence = null; extensionTimestamp = null; extensionUtc = null; frameDamaged = true; }
        ssrc = source;
        var seq = BinaryPrimitives.ReadUInt16BigEndian(packet[2..]);
        if (lastSequence is { } prev && (ushort)(prev + 1) != seq) { SequenceGaps++; frameDamaged = true; }
        lastSequence = seq;
        int offset = 12 + (packet[0] & 15) * 4; if (offset > packet.Length) return null;
        DateTimeOffset? absolute = null;
        if ((packet[0] & 16) != 0)
        {
            if (packet.Length < offset + 4) return null;
            var profile = BinaryPrimitives.ReadUInt16BigEndian(packet[offset..]);
            var length = BinaryPrimitives.ReadUInt16BigEndian(packet[(offset + 2)..]) * 4;
            offset += 4; if (length > packet.Length - offset) return null;
            if (profile == 0xABAC && length >= 12) absolute = Ntp(BinaryPrimitives.ReadUInt64BigEndian(packet[offset..]), received);
        }
        var frameTimestamp = BinaryPrimitives.ReadUInt32BigEndian(packet[4..]);
        if (absolute is not null) { extensionTimestamp = frameTimestamp; extensionUtc = absolute; }
        if (absolute is null && extensionTimestamp == frameTimestamp) absolute = extensionUtc;
        if ((packet[1] & 128) == 0) return null; // end-of-frame marker, not arbitrary fresh packets
        if (frameDamaged) { frameDamaged = false; return null; }
        var timestamp = BinaryPrimitives.ReadUInt32BigEndian(packet[4..]);
        if (absolute is { } utc && method != "rtcp") return new(utc, timestamp, source, "rtp_extension");
        if (method != "rtp_extension" && srTimestamp is { } basis && srUtc is { } sr && srReceived is { } at && Stopwatch.GetElapsedTime(at) < TimeSpan.FromSeconds(30))
            return new(sr.AddSeconds(unchecked((int)(timestamp - basis)) / (double)clockRate), timestamp, source, "rtcp");
        return null;
    }
}
