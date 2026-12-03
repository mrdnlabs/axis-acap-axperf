using Axperf.Server.Devices;
using Axperf.Server.Storage;
using Axperf.Server.Vapix;
namespace Axperf.Server.Web;

public sealed class CaptureJobs(DeviceRegistry registry) : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly Dictionary<string, CaptureJob> jobs = new();
    private readonly List<Task> tasks = new();
    private readonly CancellationTokenSource stop = new();
    public CaptureJob Start(DeviceRecord device, int seconds)
    {
        if (seconds < 5 || seconds > 60) throw new ArgumentException("Capture duration must be 5..60 seconds");
        lock (gate)
        {
            tasks.RemoveAll(t => t.IsCompleted);
            if (tasks.Count >= 2 || jobs.Values.Any(j => j.DeviceId == device.Id && j.State == "running")) throw new InvalidOperationException("A capture is already active or the capture limit was reached");
            var dir = Path.Combine(AppPaths.Roaming, "captures"); Directory.CreateDirectory(dir);
            foreach (var file in Directory.EnumerateFiles(dir).Where(p => File.GetLastWriteTimeUtc(p) < DateTime.UtcNow.AddHours(-1))) TryDelete(file);
            foreach (var id in jobs.Values.Where(j => j.State != "running").OrderByDescending(j => j.CreatedUtc).Skip(15).Select(j => j.Id).ToArray()) { TryDelete(jobs[id].Path); jobs.Remove(id); }
            var existing = new DirectoryInfo(dir).EnumerateFiles().OrderByDescending(f => f.LastWriteTimeUtc).ToArray(); long total = 0;
            foreach (var file in existing) { total += file.Length; if (total > 512L * 1024 * 1024 && !jobs.Values.Any(j => j.Path == file.FullName && j.State == "running")) TryDelete(file.FullName); }
            var job = new CaptureJob { Id = Guid.NewGuid().ToString("N"), DeviceId = device.Id, CreatedUtc = DateTime.UtcNow };
            job.Path = System.IO.Path.Combine(dir, job.Id + ".tgz"); jobs.Add(job.Id, job);
            tasks.Add(Task.Run(async () =>
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop.Token); deadline.CancelAfter(TimeSpan.FromMinutes(10));
                try
                {
                    using var owned = SafeStorage.Acquire("capture-" + device.Id);
                    using var client = VapixClient.ForDevice(device, registry, TimeSpan.FromSeconds(90));
                    using var response = await client.CapturePcapResponseAsync(seconds, deadline.Token); response.EnsureSuccessStatusCode();
                    await using var src = await response.Content.ReadAsStreamAsync(deadline.Token);
                    await using (var dst = new FileStream(job.Path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                    {
                        var buffer = new byte[65536]; long bytes = 0; int n;
                        while ((n = await src.ReadAsync(buffer, deadline.Token)) > 0) { bytes += n; if (bytes > 512L * 1024 * 1024) throw new IOException("Capture exceeded the 512 MiB limit"); await dst.WriteAsync(buffer.AsMemory(0, n), deadline.Token); lock (gate) job.Bytes = bytes; }
                        if (response.Content.Headers.ContentLength is long expected && expected != bytes) throw new IOException("Incomplete capture transfer");
                    }
                    lock (gate) job.State = "done";
                }
                catch (Exception ex) { TryDelete(job.Path); lock (gate) { job.State = "error"; job.Error = ex is OperationCanceledException ? "Capture cancelled or timed out" : ex.Message; } }
            }));
            return job.Snapshot();
        }
    }
    public CaptureJob? Get(string id) { lock (gate) return jobs.TryGetValue(id, out var j) ? j.Snapshot() : null; }
    private static void TryDelete(string path) { try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    public async ValueTask DisposeAsync() { stop.Cancel(); Task[] work; lock (gate) work = tasks.ToArray(); await Task.WhenAll(work); stop.Dispose(); }
}
public sealed class CaptureJob
{
    public string Id { get; set; } = ""; public string DeviceId { get; set; } = ""; public string State { get; set; } = "running";
    public DateTime CreatedUtc { get; set; }
    public long Bytes { get; set; }
    public string? Error { get; set; }
    [System.Text.Json.Serialization.JsonIgnore] public string Path { get; set; } = "";
    public CaptureJob Snapshot() => (CaptureJob)MemberwiseClone();
}
