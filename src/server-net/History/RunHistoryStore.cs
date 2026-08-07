using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Axperf.Server.Devices;

namespace Axperf.Server.History;

/// <summary>
/// Read/write JSON + Markdown report files under
/// %APPDATA%\axperf\history\&lt;device-id&gt;\&lt;utc-timestamp&gt;.{json,md}.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class RunHistoryStore
{
    private static readonly JsonSerializerOptions s_json = new()
    {
        WriteIndented = true,
    };

    public async Task<(string JsonPath, string MdPath)> WriteAsync(
        DeviceRecord device, RunRecord record, CancellationToken ct)
    {
        var dir = Path.Combine(AppPaths.HistoryRoot, device.Id);
        Directory.CreateDirectory(dir);

        var ts = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var stem = $"axperf-{device.Ip}-{ts}";
        var jsonPath = Path.Combine(dir, stem + ".json");
        var mdPath   = Path.Combine(dir, stem + ".md");

        await File.WriteAllTextAsync(jsonPath,
            JsonSerializer.Serialize(record, s_json), ct);
        await File.WriteAllTextAsync(mdPath, RenderMarkdown(device, record), ct);

        return (jsonPath, mdPath);
    }

    public IEnumerable<string> ListJsonReports(DeviceRecord device)
    {
        var dir = Path.Combine(AppPaths.HistoryRoot, device.Id);
        if (!Directory.Exists(dir)) return Enumerable.Empty<string>();
        return Directory.EnumerateFiles(dir, "axperf-*.json")
                        .OrderByDescending(p => p);
    }

    public async Task<RunRecord?> ReadAsync(string jsonPath, CancellationToken ct)
    {
        if (!File.Exists(jsonPath)) return null;
        var text = await File.ReadAllTextAsync(jsonPath, ct);
        return JsonSerializer.Deserialize<RunRecord>(text, s_json);
    }

    private static string RenderMarkdown(DeviceRecord device, RunRecord r)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# axperf report");
        sb.AppendLine();
        sb.AppendLine($"- Generated: {r.GeneratedAt}");
        sb.AppendLine($"- Camera: `{device.FriendlyName}` ({device.Ip}, port {r.IperfPort})");
        sb.AppendLine($"- Profile: **{r.ProfileName}** (`{r.ProfileId}`)");
        if (device.Model is not null)   sb.AppendLine($"- Model: {device.Model}");
        if (device.AxisOs is not null)  sb.AppendLine($"- AXIS OS: {device.AxisOs}");
        sb.AppendLine();

        sb.AppendLine("## Summary");
        sb.AppendLine();
        if (r.Summary.Count == 0)
        {
            sb.AppendLine("- _no leg summaries_");
        }
        else
        {
            foreach (var (name, value) in r.Summary)
            {
                if (value is null) { sb.AppendLine($"- **{name}**: —"); continue; }
                var bps = value["bits_per_sec"]?.GetValue<double?>();
                var rt  = value["retransmits"]?.GetValue<int?>();
                var lp  = value["lost_percent"]?.GetValue<double?>();
                var jt  = value["jitter_ms"]?.GetValue<double?>();
                var ok  = value["ok"]?.GetValue<bool?>() ?? false;
                var bpsStr = bps is null
                    ? "—"
                    : $"{bps.Value / 1e6:N2} Mbps";
                sb.AppendLine(
                    $"- **{name}**: {bpsStr}  (ok={ok}, " +
                    $"retransmits={rt?.ToString() ?? "—"}, " +
                    $"lost={lp?.ToString("0.##") ?? "—"}%, " +
                    $"jitter={jt?.ToString("0.##") ?? "—"} ms)");
            }
        }

        sb.AppendLine();
        sb.AppendLine("## Errors");
        sb.AppendLine();
        if (r.Errors.Count == 0) sb.AppendLine("- _none_");
        else foreach (var e in r.Errors) sb.AppendLine($"- {e}");

        return sb.ToString();
    }
}
