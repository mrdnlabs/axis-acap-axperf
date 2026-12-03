using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Axperf.Server.Devices;
using Axperf.Server.Storage;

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
        var dir = SafeStorage.DeviceDirectory(device.Id);
        Directory.CreateDirectory(dir);

        var ts = DateTime.UtcNow.ToString("yyyyMMdd-HHmmssfffffff", CultureInfo.InvariantCulture);
        var stem = $"axperf-{ts}-{record.RunId}";
        var jsonPath = Path.Combine(dir, stem + ".json");
        var mdPath   = Path.Combine(dir, stem + ".md");

        var json=JsonSerializer.Serialize(record,s_json);
        if(Encoding.UTF8.GetByteCount(json)>32*1024*1024){
            record.Errors.Add("Report exceeded 32 MiB; raw leg details omitted");
            foreach(var leg in record.Legs){leg.Client.Raw="";leg.Client.Json=null;leg.Device=null;}
            json=JsonSerializer.Serialize(record,s_json);
        }
        await SafeStorage.AtomicWriteAsync(jsonPath,json,ct);
        await SafeStorage.AtomicWriteAsync(mdPath, RenderMarkdown(device, record), ct);
        record.JsonPath=jsonPath; record.MdPath=mdPath;
        await WriteSummaryAsync(jsonPath, record, ct);
        Prune(device);

        return (jsonPath, mdPath);
    }

    public IEnumerable<string> ListJsonReports(DeviceRecord device)
    {
        var dir = SafeStorage.DeviceDirectory(device.Id);
        if (!Directory.Exists(dir)) return Enumerable.Empty<string>();
        return Directory.EnumerateFiles(dir, "axperf-*.json")
                        .OrderByDescending(File.GetLastWriteTimeUtc);
    }

    public async Task<RunRecord?> ReadAsync(string jsonPath, CancellationToken ct)
    {
        if (!File.Exists(jsonPath)) return null;
        try {
            if(new FileInfo(jsonPath).Length > 32 * 1024 * 1024) return null;
            var text = await File.ReadAllTextAsync(jsonPath, ct);
            var record=JsonSerializer.Deserialize<RunRecord>(text, s_json);
            if(record is null || record.Schema!="axperf-report/1" || !DateTimeOffset.TryParse(record.GeneratedAt,CultureInfo.InvariantCulture,DateTimeStyles.RoundtripKind,out _)) return null;
            record.Summary??=new();record.Errors??=new();record.Legs??=new();
            return record;
        } catch(Exception ex) when(ex is JsonException or IOException) { return null; }
    }

    public async Task WriteSummaryAsync(string path, RunRecord r, CancellationToken ct=default)
    {
        var summary=new RunRecord {RunId=r.RunId,GeneratedAt=r.GeneratedAt,Camera=r.Camera,ProfileId=r.ProfileId,
            ProfileName=r.ProfileName,Summary=r.Summary,Errors=r.Errors,Tag=r.Tag,Notes=r.Notes};
        await SafeStorage.AtomicWriteAsync(Path.Combine(Path.GetDirectoryName(path)!,"index",Path.GetFileName(path)),JsonSerializer.Serialize(summary,s_json),ct);
    }
    public async Task<RunRecord?> ReadSummaryAsync(string path,CancellationToken ct)
    {
        var index=Path.Combine(Path.GetDirectoryName(path)!,"index",Path.GetFileName(path));
        if(File.Exists(index) && File.GetLastWriteTimeUtc(index)>=File.GetLastWriteTimeUtc(path)) {
            var cached=await ReadAsync(index,ct); if(cached is not null) return cached;
        }
        var record=await ReadAsync(path,ct);
        if(record is not null) await WriteSummaryAsync(path,record,ct);
        return record;
    }
    public void Prune(DeviceRecord device)
    {
        var files=ListJsonReports(device).Select(p=>new FileInfo(p)).ToArray();
        long bytes=0; int count=0;
        foreach(var file in files) {
            bytes+=file.Length; count++;
            if(count<=1000 && bytes<=128L*1024*1024 && file.LastWriteTimeUtc>DateTime.UtcNow.AddDays(-30)) continue;
            foreach(var path in new[]{file.FullName,Path.ChangeExtension(file.FullName,".md"),Path.Combine(file.DirectoryName!,"index",file.Name)})
                try { File.Delete(path); } catch(IOException) {} catch(UnauthorizedAccessException) {}
        }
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
