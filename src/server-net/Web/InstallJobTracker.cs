using System.Text.Json.Serialization;
namespace Axperf.Server.Web;

public sealed class InstallJobTracker : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly Dictionary<string, InstallJob> jobs = new();
    private readonly List<Task> work = new();
    private readonly CancellationTokenSource stop = new();
    public InstallJob Start(string label, Func<IProgress<string>, CancellationToken, Task<InstallJobResult>> action)
    {
        lock (gate)
        {
            foreach (var id in jobs.Values.Where(j => j.EndedUtc is not null).OrderByDescending(j => j.EndedUtc).Skip(63).Select(j => j.JobId).ToArray()) jobs.Remove(id);
            work.RemoveAll(t => t.IsCompleted);
            if (work.Count >= 4 || stop.IsCancellationRequested) throw new InvalidOperationException("Too many installation jobs");
            var job = new InstallJob { JobId = "job-" + Guid.NewGuid().ToString("N"), Label = label, State = "running", StartedUtc = DateTime.UtcNow }; jobs.Add(job.JobId, job);
            var progress = new Progress<string>(s => { lock (gate) { if (job.Log.Count >= 256) job.Log.RemoveAt(0); job.Log.Add(new(DateTime.UtcNow, s)); } });
            work.Add(Task.Run(async () =>
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop.Token); deadline.CancelAfter(TimeSpan.FromMinutes(5));
                try { var result = await action(progress, deadline.Token); lock (gate) { job.Result = result; job.State = result.Ok ? "done" : "error"; } }
                catch (Exception ex) { lock (gate) { job.State = "error"; job.Result = new(false, null, ex.Message); } }
                finally { lock (gate) job.EndedUtc = DateTime.UtcNow; }
            }));
            return job.Snapshot();
        }
    }
    public InstallJob? Get(string id) { lock (gate) return jobs.TryGetValue(id, out var job) ? job.Snapshot() : null; }
    public void CancelAll() { lock (gate) stop.Cancel(); }
    public async ValueTask DisposeAsync() { CancelAll(); Task[] tasks; lock (gate) tasks = work.ToArray(); await Task.WhenAll(tasks); stop.Dispose(); }
}
public sealed class InstallJob
{
    public string JobId { get; set; } = "";
    public string Label { get; set; } = "";
    public string State { get; set; } = "";
    public DateTime StartedUtc { get; set; }
    public DateTime? EndedUtc { get; set; }
    public List<InstallJobLogLine> Log { get; set; } = new();
    public InstallJobResult? Result { get; set; }
    public InstallJob Snapshot() { var copy = (InstallJob)MemberwiseClone(); copy.Log = Log.ToList(); return copy; }
}
public sealed record InstallJobLogLine(DateTime At, string Msg);
public sealed record InstallJobResult(bool Ok, object? Device, string? Error);
