using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using Axperf.Server.Acap;
using Axperf.Server.Devices;
using Axperf.Server.History;
using Axperf.Server.Iperf;
using Axperf.Server.Vapix;

namespace Axperf.Server.Profiles;

/// <summary>
/// Orchestrates a profile run end-to-end:
///   for each leg:
///     1. POST /api/run on the camera (start iperf3 -s --one-off)
///     2. Poll /api/status until state==running (max 10 s)
///     3. Spawn iperf3.exe with the client-side args for the leg
///     4. Wait for the camera state to reach a terminal state
///     5. GET /api/result; capture into LegRecord
///   build LegSummary for each leg, write to history.
///
/// Cancellation: caller's CT cancels everything cleanly (kills iperf3.exe,
/// fires /api/abort on the camera).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ProfileRunner
{
    private readonly DeviceRegistry _registry;
    private readonly RunHistoryStore _history;
    public ProfileRunner(DeviceRegistry registry, RunHistoryStore history)
    {
        _registry = registry;
        _history = history;
    }

    public async Task<RunRecord> RunAsync(
        DeviceRecord device,
        TestProfile profile,
        int iperfPort = 5201,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        progress?.Report($"Starting profile '{profile.Name}' against {device.FriendlyName} ({device.Ip})");

        var record = new RunRecord
        {
            GeneratedAt = DateTime.UtcNow.ToString("O"),
            Camera      = device.Ip,
            IperfPort   = iperfPort,
            ProfileId   = profile.Id,
            ProfileName = profile.Name,
        };

        using var vapix = VapixClient.ForDevice(device, _registry);

        // Health probe up front; surface a clear error before any iperf3 spawn.
        try
        {
            using var healthDoc = await vapix.AcapApiGetAsync(AcapInstaller.AppName, "/health", ct);
            record.DeviceApp = JsonNode.Parse(healthDoc.RootElement.GetRawText());
        }
        catch (Exception ex)
        {
            record.Errors.Add($"health probe failed: {ex.Message}");
            return record;
        }

        foreach (var leg in profile.Legs)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report($"  leg: {leg.Name} ({leg.Kind}, {leg.DurationS}s)");

            var legRec = new LegRecord { Name = leg.Name };
            try
            {
                // 1. start the iperf3 server on the camera
                using var accept = await vapix.AcapApiPostAsync(
                    AcapInstaller.AppName, "/run",
                    new { port = iperfPort, duration_s = leg.DurationS }, ct);

                // 2. wait for state==running
                if (!await WaitForState(vapix, "running", TimeSpan.FromSeconds(10), ct))
                {
                    legRec.Error = "device never reached state=running within 10s";
                    record.Legs.Add(legRec);
                    record.Errors.Add($"[{leg.Name}] {legRec.Error}");
                    continue;
                }

                // 3. spawn iperf3.exe client
                var args = leg.ToIperfArgs(device.Ip, iperfPort);
                var clientResult = await Iperf3Runner.RunAsync(AppPaths.Iperf3Exe, args, ct);
                legRec.Client = new ClientLeg
                {
                    Leg       = leg.Name,
                    Argv      = args.ToList(),
                    ExitCode  = clientResult.ExitCode,
                    Raw       = clientResult.Stdout,
                    Json      = clientResult.AsJson() is JsonElement je
                                ? JsonNode.Parse(je.GetRawText()) : null,
                };

                // 4. wait for terminal state on the device
                await WaitForState(vapix, "done|error|aborted|idle",
                    TimeSpan.FromSeconds(leg.DurationS + 30), ct);

                // 5. pull device-side result
                using var devResult = await vapix.AcapApiGetAsync(
                    AcapInstaller.AppName, "/result", ct);
                legRec.Device = JsonNode.Parse(devResult.RootElement.GetRawText());

                // summary
                var summary = LegSummary.FromIperfJson(
                    clientResult.AsJson(), clientResult.ExitCode == 0);
                record.Summary[leg.Name] = JsonSerializer.SerializeToNode(summary);
            }
            catch (OperationCanceledException)
            {
                // try to abort the device-side run on the way out
                try { await vapix.AcapApiPostAsync(AcapInstaller.AppName, "/abort", null, CancellationToken.None); }
                catch { /* best-effort */ }
                throw;
            }
            catch (Exception ex)
            {
                legRec.Error = ex.Message;
                record.Errors.Add($"[{leg.Name}] {ex.Message}");
            }

            record.Legs.Add(legRec);
        }

        await _history.WriteAsync(device, record, ct);
        progress?.Report($"Done. {record.Legs.Count} leg(s), {record.Errors.Count} error(s).");
        return record;
    }

    private static async Task<bool> WaitForState(VapixClient vapix, string anyOf,
                                                  TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        var wanted = anyOf.Split('|', StringSplitOptions.RemoveEmptyEntries);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var doc = await vapix.AcapApiGetAsync(AcapInstaller.AppName, "/status", ct);
                if (doc.RootElement.TryGetProperty("state", out var stateEl)
                    && stateEl.GetString() is { } state
                    && wanted.Any(w => string.Equals(w, state, StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
            catch { /* swallow & retry */ }
            await Task.Delay(500, ct);
        }
        return false;
    }
}
