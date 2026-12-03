using System.Collections.Concurrent;
using Axperf.Server.Devices;
using Axperf.Server.Profiles;
namespace Axperf.Server.Web;

public sealed class RunTracker : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly Dictionary<string, RunInfo> runs = new();
    private readonly Dictionary<string, (CancellationTokenSource Cancel, Task Task)> work = new();
    private readonly CancellationTokenSource stopping = new();
    public string StartRun(DeviceRecord device, TestProfile profile, ProfileRunner runner, int iperfPort = 5201)
    {
        lock (gate)
        {
            Prune();
            if (stopping.IsCancellationRequested || work.Count >= 16 || runs.Values.Any(r => r.DeviceId == device.Id && r.State == "running")) throw new InvalidOperationException("A run is already active for this device, or the run limit was reached");
            var id = "ui-" + Guid.NewGuid().ToString("N");
            var info = new RunInfo { RunId = id, DeviceId = device.Id, ProfileId = profile.Id, State = "running", StartedUtc = DateTime.UtcNow }; runs.Add(id, info);
            var cancel = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
            var task = Task.Run(async () =>
            {
                try
                {
                    var rec = await runner.RunAsync(device, profile, iperfPort, new Progress<string>(s => { lock (gate) info.LastMessage = s; }), cancel.Token);
                    lock (gate)
                    {
                        info.State = cancel.IsCancellationRequested ? "aborted" : rec.Errors.Count == 0 ? "done" : "error";
                        info.LegCount = rec.Legs.Count; info.ErrorCount = rec.Errors.Count; info.LastMessage = rec.Errors.FirstOrDefault() ?? "Completed";
                        info.SummaryByLeg = rec.Summary;
                    }
                }
                catch (Exception ex) { lock (gate) { info.State = "error"; info.LastMessage = ex.Message; } }
                finally { lock (gate) { info.EndedUtc = DateTime.UtcNow; work.Remove(id); } cancel.Dispose(); }
            });
            work[id] = (cancel, task); return id;
        }
    }
    private void Prune()
    {
        foreach (var id in runs.Values.Where(r => r.EndedUtc is not null).OrderByDescending(r => r.EndedUtc).Skip(256).Select(r => r.RunId).ToArray()) runs.Remove(id);
    }
    public RunInfo? Get(string id) { lock (gate) { Prune(); return runs.TryGetValue(id, out var r) ? r.Snapshot() : null; } }
    public RunInfo[] Active() { lock (gate) return runs.Values.Where(r => r.State == "running").Select(r => r.Snapshot()).ToArray(); }
    public bool Cancel(string id) { lock (gate) { if (!work.TryGetValue(id, out var w)) return false; w.Cancel.Cancel(); return true; } }
    public void CancelAll() { lock (gate) stopping.Cancel(); }
    public async ValueTask DisposeAsync() { CancelAll(); Task[] tasks; lock (gate) tasks = work.Values.Select(w => w.Task).ToArray(); await Task.WhenAll(tasks); stopping.Dispose(); }
}
public sealed class RunInfo
{
    public string RunId { get; set; } = "";
    public string DeviceId { get; set; } = "";
    public string ProfileId { get; set; } = "";
    public string State { get; set; } = "";
    public DateTime StartedUtc { get; set; }
    public DateTime? EndedUtc { get; set; }
    public string? LastMessage { get; set; }
    public int LegCount { get; set; }
    public int ErrorCount { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("summary")]
    public Dictionary<string, System.Text.Json.Nodes.JsonNode?>? SummaryByLeg { get; set; }
    public RunInfo Snapshot() => (RunInfo)MemberwiseClone();
}
