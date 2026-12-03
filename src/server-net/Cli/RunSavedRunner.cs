using System.Runtime.Versioning;
using Axperf.Server.Devices;
using Axperf.Server.History;
using Axperf.Server.Profiles;
using Axperf.Server.Scheduling;
using Axperf.Server.Settings;

namespace Axperf.Server.Cli;

/// <summary>
/// Headless run for Task Scheduler-driven invocations.
/// Looks up a saved schedule by id, locates its device + profile,
/// runs the test, exits (0 on success or recorded-error,
/// non-zero only for unrecoverable issues like missing device).
///
/// Per the plan: when the device is unreachable we still exit 0 so Task
/// Scheduler does not disable the recurring task; the failure is recorded
/// in history so the next manual viewing surfaces it.
/// </summary>
[SupportedOSPlatform("windows")]
public static class RunSavedRunner
{
    public static async Task<int> RunAsync(string scheduleId, CancellationToken ct = default)
    {
        var schedSvc = new TaskSchedulerService();
        var sched = schedSvc.Get(scheduleId);
        if (sched is null)
        {
            Console.Error.WriteLine($"unknown schedule id: {scheduleId}");
            return 3;
        }

        var registry = new DeviceRegistry();
        var device = registry.Get(sched.DeviceId);
        if (device is null)
        {
            Console.Error.WriteLine($"schedule {scheduleId} references missing device {sched.DeviceId}");
            return 4;
        }

        var settings = new SettingsStore();
        var customProfiles = new CustomProfilesStore();
        var resolver = new ProfileResolver(settings, customProfiles);

        var profile = resolver.Resolve(sched.ProfileId);
        if (profile is null)
        {
            Console.Error.WriteLine($"schedule {scheduleId} references unknown profile {sched.ProfileId}");
            return 5;
        }

        var history = new RunHistoryStore();
        var runner = new ProfileRunner(registry, history);

        try
        {
            var rec = await runner.RunAsync(device, profile,
                iperfPort: settings.Current.DefaultIperfPort,
                progress: new Progress<string>(s => Console.WriteLine($"[axperf] {s}")), ct: ct);
            Console.WriteLine($">> done. legs={rec.Legs.Count} errors={rec.Errors.Count}");
            return 0;  // even if rec.Errors.Count > 0, we recorded it; don't disable schedule
        }
        catch (Exception ex)
        {
            // Best-effort write a stub history record so the failure is visible.
            try
            {
                var rec = new History.RunRecord
                {
                    Camera = device.Ip,
                    GeneratedAt = DateTime.UtcNow.ToString("O"),
                    ProfileId = profile.Id,
                    ProfileName = profile.Name,
                };
                rec.Errors.Add($"unrecoverable: {ex.Message}");
                await history.WriteAsync(device, rec, CancellationToken.None);
            }
            catch { /* swallow; nothing else to do */ }

            Console.Error.WriteLine($"unrecoverable: {ex.Message}");
            return 0;  // still 0 — keep the schedule alive
        }
    }
}
