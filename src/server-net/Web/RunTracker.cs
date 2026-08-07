using System.Collections.Concurrent;
using System.Runtime.Versioning;
using System.Text.Json.Serialization;
using Axperf.Server.Devices;
using Axperf.Server.History;
using Axperf.Server.Profiles;

namespace Axperf.Server.Web;

/// <summary>
/// Track in-flight profile runs initiated via the web API.  Keeps a small
/// in-memory map of run_id → status; pruned periodically.  Runs are
/// fire-and-forget: <see cref="StartRun"/> returns immediately with a run id;
/// the caller polls <see cref="Get"/>.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class RunTracker
{
    private readonly ConcurrentDictionary<string, RunInfo> _runs = new();

    public string StartRun(DeviceRecord device, TestProfile profile, ProfileRunner runner,
                            int iperfPort = 5201)
    {
        var runId = "ui-" + DateTime.UtcNow.Ticks;
        var info = new RunInfo
        {
            RunId = runId,
            DeviceId = device.Id,
            ProfileId = profile.Id,
            State = "running",
            StartedUtc = DateTime.UtcNow,
        };
        _runs[runId] = info;

        _ = Task.Run(async () =>
        {
            try
            {
                var rec = await runner.RunAsync(device, profile, iperfPort: iperfPort,
                    progress: new Progress<string>(s => info.LastMessage = s));
                info.State = rec.Errors.Count == 0 ? "done" : "error";
                info.EndedUtc = DateTime.UtcNow;
                info.LegCount = rec.Legs.Count;
                info.ErrorCount = rec.Errors.Count;
                info.SummaryByLeg = rec.Summary
                    .ToDictionary(kv => kv.Key, kv => kv.Value);
            }
            catch (Exception ex)
            {
                info.State = "error";
                info.EndedUtc = DateTime.UtcNow;
                info.LastMessage = ex.Message;
            }
        });

        return runId;
    }

    public RunInfo? Get(string runId) =>
        _runs.TryGetValue(runId, out var r) ? r : null;
}

public sealed class RunInfo
{
    [JsonPropertyName("run_id")]      public string RunId { get; set; } = "";
    [JsonPropertyName("device_id")]   public string DeviceId { get; set; } = "";
    [JsonPropertyName("profile_id")]  public string ProfileId { get; set; } = "";
    [JsonPropertyName("state")]       public string State { get; set; } = "";
    [JsonPropertyName("started_utc")] public DateTime StartedUtc { get; set; }
    [JsonPropertyName("ended_utc")]   public DateTime? EndedUtc { get; set; }
    [JsonPropertyName("last_message")]public string? LastMessage { get; set; }
    [JsonPropertyName("leg_count")]   public int LegCount { get; set; }
    [JsonPropertyName("error_count")] public int ErrorCount { get; set; }
    [JsonPropertyName("summary")]     public Dictionary<string, System.Text.Json.Nodes.JsonNode?>? SummaryByLeg { get; set; }
}
