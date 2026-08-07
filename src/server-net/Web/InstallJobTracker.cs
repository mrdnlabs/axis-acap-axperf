using System.Collections.Concurrent;
using System.Runtime.Versioning;
using System.Text.Json.Serialization;
using Axperf.Server.Acap;
using Axperf.Server.Devices;
using Axperf.Server.Vapix;

namespace Axperf.Server.Web;

/// <summary>
/// Track in-flight Add-Camera / Reinstall jobs.  Same shape as
/// <see cref="RunTracker"/> but for device install / probe sequences.
/// The web client polls <see cref="Get"/> for live step-by-step progress
/// in the Add Camera modal.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class InstallJobTracker
{
    private readonly ConcurrentDictionary<string, InstallJob> _jobs = new();

    public InstallJob Start(string label, Func<IProgress<string>, CancellationToken, Task<InstallJobResult>> work)
    {
        var jobId = "job-" + DateTime.UtcNow.Ticks;
        var job = new InstallJob
        {
            JobId = jobId,
            Label = label,
            State = "running",
            StartedUtc = DateTime.UtcNow,
        };
        _jobs[jobId] = job;

        var progress = new Progress<string>(line =>
        {
            lock (job.LogLock) job.Log.Add(new InstallJobLogLine(DateTime.UtcNow, line));
        });

        _ = Task.Run(async () =>
        {
            try
            {
                var result = await work(progress, CancellationToken.None);
                job.State = result.Ok ? "done" : "error";
                job.Result = result;
            }
            catch (Exception ex)
            {
                job.State = "error";
                lock (job.LogLock) job.Log.Add(new InstallJobLogLine(DateTime.UtcNow, "ERR: " + ex.Message));
                job.Result = new InstallJobResult(false, null, ex.Message);
            }
            finally
            {
                job.EndedUtc = DateTime.UtcNow;
            }
        });

        return job;
    }

    public InstallJob? Get(string jobId) =>
        _jobs.TryGetValue(jobId, out var j) ? j : null;
}

public sealed class InstallJob
{
    [JsonPropertyName("job_id")]    public string JobId { get; set; } = "";
    [JsonPropertyName("label")]     public string Label { get; set; } = "";
    [JsonPropertyName("state")]     public string State { get; set; } = "";  // "running"|"done"|"error"
    [JsonPropertyName("started_utc")] public DateTime StartedUtc { get; set; }
    [JsonPropertyName("ended_utc")]   public DateTime? EndedUtc { get; set; }

    [JsonIgnore] public object LogLock { get; } = new();
    [JsonPropertyName("log")]       public List<InstallJobLogLine> Log { get; } = new();
    [JsonPropertyName("result")]    public InstallJobResult? Result { get; set; }
}

public sealed record InstallJobLogLine(
    [property: JsonPropertyName("at")]  DateTime At,
    [property: JsonPropertyName("msg")] string Msg);

public sealed record InstallJobResult(
    [property: JsonPropertyName("ok")]      bool Ok,
    [property: JsonPropertyName("device")]  object? Device,
    [property: JsonPropertyName("error")]   string? Error);
