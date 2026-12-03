using System.Text.Json;
using System.Text.Json.Serialization;

namespace Axperf.Server.Iperf;

/// <summary>
/// Extract the bandwidth / loss / jitter / retransmits values from an
/// <c>iperf3 -J</c> output.  Strict-mode safe: missing fields return null,
/// they don't throw.
///
/// iperf3 -J shape we care about:
///   end.sum_received            - bandwidth (TCP)
///   end.sum                     - bandwidth + loss + jitter (UDP)
///   end.sum_sent                - retransmits (TCP)
///
/// Explicit JsonPropertyName on every field — readers in Web/UI and Markdown
/// rendering use snake_case keys.
/// </summary>
public sealed class LegSummary
{
    [JsonPropertyName("ok")]            public bool    Ok           { get; init; }
    [JsonPropertyName("seconds")]       public double? Seconds      { get; init; }
    [JsonPropertyName("bits_per_sec")]  public double? BitsPerSec   { get; init; }
    [JsonPropertyName("retransmits")]   public int?    Retransmits  { get; init; }
    [JsonPropertyName("lost_percent")]  public double? LostPercent  { get; init; }
    [JsonPropertyName("jitter_ms")]     public double? JitterMs     { get; init; }

    public static LegSummary FromIperfJson(JsonElement? root, bool clientOk)
    {
        if (root is not JsonElement r || r.ValueKind!=JsonValueKind.Object || r.TryGetProperty("error",out _)) return new LegSummary { Ok = false };

        if (!r.TryGetProperty("end", out var end))
            return new LegSummary { Ok = false };

        // bandwidth + loss/jitter come from sum_received (TCP) or sum (UDP).
        var bwSum = TryGet(end, "sum_received") ?? TryGet(end, "sum");
        var sentSum = TryGet(end, "sum_sent");

        return new LegSummary
        {
            Ok           = clientOk && TryGetDouble(bwSum,"seconds") is >0 && TryGetDouble(bwSum,"bits_per_second") is >=0,
            Seconds      = TryGetDouble(bwSum, "seconds"),
            BitsPerSec   = TryGetDouble(bwSum, "bits_per_second"),
            Retransmits  = TryGetInt(sentSum, "retransmits"),
            LostPercent  = TryGetDouble(bwSum, "lost_percent"),
            JitterMs     = TryGetDouble(bwSum, "jitter_ms"),
        };
    }

    private static JsonElement? TryGet(JsonElement parent, string name)
        => parent.ValueKind == JsonValueKind.Object
           && parent.TryGetProperty(name, out var v) ? v : (JsonElement?)null;

    private static double? TryGetDouble(JsonElement? el, string name)
    {
        if (el is not JsonElement e || e.ValueKind != JsonValueKind.Object) return null;
        if (!e.TryGetProperty(name, out var v)) return null;
        return v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
    }

    private static int? TryGetInt(JsonElement? el, string name)
    {
        if (el is not JsonElement e || e.ValueKind != JsonValueKind.Object) return null;
        if (!e.TryGetProperty(name, out var v)) return null;
        return v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var value) ? value : null;
    }
}
