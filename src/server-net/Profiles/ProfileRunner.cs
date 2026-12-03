using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Axperf.Server.Acap;
using Axperf.Server.Devices;
using Axperf.Server.History;
using Axperf.Server.Iperf;
using Axperf.Server.Storage;
using Axperf.Server.Vapix;
namespace Axperf.Server.Profiles;

public sealed class ProfileRunner(DeviceRegistry registry, RunHistoryStore history)
{
    public async Task<RunRecord> RunAsync(DeviceRecord device, TestProfile profile, int iperfPort = 5201,
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var record = new RunRecord
        {
            GeneratedAt = DateTime.UtcNow.ToString("O"),
            Camera = device.Ip,
            IperfPort = iperfPort,
            ProfileId = profile.Id,
            ProfileName = profile.Name
        };
        FileStream? ownership = null;
        try
        {
            ownership = SafeStorage.Acquire("run-" + device.Id);
            using var vapix = VapixClient.ForDevice(device, registry, TimeSpan.FromSeconds(10));
            using var health = await vapix.AcapApiGetAsync(AcapInstaller.AppName, "/version", ct);
            record.DeviceApp = JsonNode.Parse(health.RootElement.GetRawText());
            if (!health.RootElement.TryGetProperty("abort_ownership", out var capability) || capability.GetString() != "run_id")
                throw new InvalidOperationException("Upgrade the device axperf ACAP to 0.4.0 or later before testing");
            foreach (var leg in profile.Legs)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report($"{leg.Name}: {(leg.Reverse ? "camera → Windows" : "Windows → camera")}, {leg.DurationS}s");
                var entry = new LegRecord { Name = leg.Name }; record.Legs.Add(entry);
                string? cameraRun = null;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(leg.DurationS + 45));
                try
                {
                    using var accept = await vapix.AcapApiPostAsync(AcapInstaller.AppName, "/run", new { port = iperfPort, duration_s = leg.DurationS }, deadline.Token);
                    cameraRun = accept.RootElement.GetProperty("run_id").GetString() ?? throw new InvalidDataException("Missing run id");
                    await WaitForState(vapix, cameraRun, false, TimeSpan.FromSeconds(10), deadline.Token);
                    var args = leg.ToIperfArgs(device.Ip, iperfPort);
                    var client = await Iperf3Runner.RunAsync(AppPaths.Iperf3Exe, args, deadline.Token, TimeSpan.FromSeconds(leg.DurationS + 15));
                    entry.Client = new ClientLeg
                    {
                        Leg = leg.Name,
                        Argv = args.ToList(),
                        ExitCode = client.ExitCode,
                        Raw = client.Stdout,
                        Stderr = client.Stderr,
                        Json = client.AsJson() is JsonElement j ? JsonNode.Parse(j.GetRawText()) : null
                    };
                    await WaitForState(vapix, cameraRun, true, TimeSpan.FromSeconds(10), deadline.Token);
                    using var result = await vapix.AcapApiGetAsync(AcapInstaller.AppName, "/result", deadline.Token);
                    entry.Device = JsonNode.Parse(result.RootElement.GetRawText());
                    if (result.RootElement.GetProperty("run_id").GetString() != cameraRun) throw new InvalidDataException("Device result belongs to another run");
                    var summary = LegSummary.FromIperfJson(client.AsJson(), client.ExitCode == 0);
                    record.Summary[leg.Name] = JsonSerializer.SerializeToNode(summary);
                    if (client.ExitCode != 0 || !summary.Ok || entry.Client.Json?["error"] is not null)
                        throw new InvalidDataException($"iperf failed (exit {client.ExitCode}): {entry.Client.Json?["error"]?.ToString() ?? client.Stderr}");
                    if (result.RootElement.GetProperty("state").GetString() != "done" || result.RootElement.GetProperty("exit_code").GetInt32() != 0 ||
                       !result.RootElement.TryGetProperty("output_valid", out var valid) || !valid.GetBoolean())
                        throw new InvalidDataException("Device test failed or returned invalid output");
                }
                catch (OperationCanceledException)
                {
                    entry.Error = ct.IsCancellationRequested ? "aborted by request" : "leg deadline exceeded";
                    record.Errors.Add($"[{leg.Name}] {entry.Error}");
                    if (ct.IsCancellationRequested) break;
                }
                catch (Exception ex)
                {
                    entry.Error = ex.Message; record.Errors.Add($"[{leg.Name}] {ex.Message}");
                }
                finally
                {
                    if (cameraRun is not null)
                    {
                        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                        try
                        {
                            using var aborted = await vapix.AcapApiPostAsync(AcapInstaller.AppName, "/abort", new { run_id = cameraRun }, cleanup.Token);
                            await WaitForState(vapix, cameraRun, true, TimeSpan.FromSeconds(4), cleanup.Token);
                        }
                        catch (Exception ex) { record.Errors.Add($"[{leg.Name}] cleanup: {ex.Message}"); }
                    }
                }
                if (entry.Error is not null) break; // do not compound an unclean or failed leg
            }
        }
        catch (OperationCanceledException) { record.Errors.Add("aborted by request"); }
        catch (Exception ex) { record.Errors.Add(ex.Message); }
        finally
        {
            try { using var persist = new CancellationTokenSource(TimeSpan.FromSeconds(10)); await history.WriteAsync(device, record, persist.Token); }
            finally { ownership?.Dispose(); }
        }
        progress?.Report($"Done: {record.Legs.Count} legs, {record.Errors.Count} errors");
        return record;
    }
    private static async Task WaitForState(VapixClient vapix, string id, bool terminal, TimeSpan timeout, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(timeout);
        while (true)
        {
            using var doc = await vapix.AcapApiGetAsync(AcapInstaller.AppName, "/status", deadline.Token);
            var r = doc.RootElement;
            if (r.GetProperty("run_id").GetString() != id) throw new InvalidDataException("Device run ownership changed");
            var state = r.GetProperty("state").GetString();
            if (terminal && state is "done" or "error" or "aborted") return;
            if (!terminal && state == "running") return;
            if (!terminal && state is "error" or "aborted" or "done") throw new InvalidDataException("Device stopped before client connection");
            await Task.Delay(150, deadline.Token);
        }
    }
}
