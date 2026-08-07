using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Win32.TaskScheduler;

namespace Axperf.Server.Scheduling;

/// <summary>
/// Persist and apply <see cref="Schedule"/> entries.
///
/// Two storage layers:
///   1. <c>%APPDATA%\axperf\schedules.json</c> — source of truth for the UI.
///   2. Windows Task Scheduler — actually fires the runs even with the .exe
///      not running. Each Task invokes
///      <c>axperf-server.exe --run-saved &lt;schedule-id&gt;</c>
///
/// The two are kept in sync: a registry write triggers a Task Scheduler
/// upsert; a registry delete triggers a Task Scheduler delete.
///
/// Task Scheduler tasks run as the current interactive user, only when
/// logged on.  This is required so the task can decrypt the device's DPAPI
/// password (DPAPI CurrentUser is per-user).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class TaskSchedulerService
{
    private const string TaskNamePrefix = "axperf-";
    private static readonly JsonSerializerOptions s_json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    private readonly object _gate = new();

    public IReadOnlyList<Schedule> All() => Load();

    public Schedule? Get(string id) => Load().FirstOrDefault(s => s.Id == id);

    public Schedule Upsert(Schedule s)
    {
        if (string.IsNullOrWhiteSpace(s.Id))
            s.Id = $"{s.DeviceId}-{s.ProfileId}-{DateTime.UtcNow.Ticks}";

        var all = Load();
        all.RemoveAll(x => x.Id == s.Id);
        all.Add(s);
        Save(all);

        try
        {
            ApplyToWindows(s);
            s.LastError = null;
        }
        catch (Exception ex)
        {
            // Capture full stack so we can see WHERE the NRE actually fires.
            s.LastError = $"{ex.GetType().Name}: {ex.Message}\n" +
                          (ex.StackTrace ?? "(no stack)");
            all.RemoveAll(x => x.Id == s.Id);
            all.Add(s);
            Save(all);
        }
        return s;
    }

    public bool Remove(string id)
    {
        var all = Load();
        var removed = all.RemoveAll(x => x.Id == id) > 0;
        if (!removed) return false;
        Save(all);
        try { RemoveFromWindows(id); } catch { /* best-effort */ }
        return true;
    }

    // ---- persistence ----------------------------------------------------------

    private List<Schedule> Load()
    {
        lock (_gate)
        {
            var path = AppPaths.SchedulesJson;
            if (!File.Exists(path)) return new List<Schedule>();
            try
            {
                var json = File.ReadAllText(path);
                return JsonSerializer.Deserialize<List<Schedule>>(json, s_json)
                       ?? new List<Schedule>();
            }
            catch
            {
                return new List<Schedule>();
            }
        }
    }

    private void Save(List<Schedule> list)
    {
        lock (_gate)
        {
            AppPaths.EnsureCreated();
            var path = AppPaths.SchedulesJson;
            var tmp  = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(list, s_json));
            if (File.Exists(path)) File.Replace(tmp, path, path + ".bak");
            else File.Move(tmp, path);
        }
    }

    // ---- Windows Task Scheduler -----------------------------------------------

    private static string TaskName(string scheduleId) => TaskNamePrefix + scheduleId;

    private void ApplyToWindows(Schedule s)
    {
        using var ts = new TaskService();
        // Register tasks at the root folder.  Trying to use a sub-folder
        // (\axperf\) hit a NullReferenceException on
        // ts.GetFolder("\\axperf") returning null even after CreateFolder.
        // The names already share the "axperf-" prefix so they cluster
        // alphabetically anyway.
        var folder = ts.RootFolder;
        var exePath = GetSelfExePath();

        var td = ts.NewTask();
        td.RegistrationInfo.Description =
            $"axperf scheduled run: {s.ProfileId} on device {s.DeviceId}";
        td.RegistrationInfo.Author = "axperf-server";
        td.Settings.AllowDemandStart = true;
        td.Settings.DisallowStartIfOnBatteries = false;
        td.Settings.StopIfGoingOnBatteries = false;
        td.Settings.MultipleInstances = TaskInstancesPolicy.IgnoreNew;
        td.Settings.Enabled = s.Enabled;

        var (trigger, repeatEvery) = BuildTrigger(s.Expression);
        if (repeatEvery is TimeSpan rep)
        {
            // RepetitionPattern is initialised lazily by the library; assign it
            // AFTER the trigger is added to the task (some versions require this).
            trigger.Repetition.Interval = rep;
        }
        td.Triggers.Add(trigger);

        var action = new ExecAction(
            path: $"\"{exePath}\"",
            arguments: $"--run-saved {s.Id}",
            workingDirectory: Path.GetDirectoryName(exePath));
        td.Actions.Add(action);

        folder.RegisterTaskDefinition(
            path: TaskName(s.Id),
            definition: td,
            createType: TaskCreation.CreateOrUpdate,
            userId: null,
            password: null,
            logonType: TaskLogonType.InteractiveToken);
    }

    private static void RemoveFromWindows(string scheduleId)
    {
        using var ts = new TaskService();
        ts.RootFolder.DeleteTask(TaskName(scheduleId), exceptionOnNotExists: false);
    }

    /// <summary>
    /// Returns (trigger, optional repetition interval).  The Repetition
    /// pattern is applied AFTER the trigger is added to the task because some
    /// versions of TaskScheduler lazy-init the RepetitionPattern.
    /// </summary>
    private static (Trigger trigger, TimeSpan? repeatEvery) BuildTrigger(string expr)
    {
        var e = expr.Trim();
        var lower = e.ToLowerInvariant();

        switch (lower)
        {
            case "@hourly":
                return (new TimeTrigger { StartBoundary = NextRoundHour() },
                        TimeSpan.FromHours(1));
            case "@daily":
                return (new DailyTrigger(1) { StartBoundary = NextDailyAt(3, 0) }, null);
            case "@weekly":
                return (new WeeklyTrigger(DaysOfTheWeek.Monday)
                            { StartBoundary = NextDailyAt(3, 0) }, null);
        }

        if (lower.StartsWith("every "))
        {
            var rest = lower.Substring(6).Trim();
            if (rest.EndsWith("m") &&
                int.TryParse(rest[..^1], out var minutes) && minutes > 0)
            {
                return (new TimeTrigger { StartBoundary = DateTime.Now.AddSeconds(15) },
                        TimeSpan.FromMinutes(minutes));
            }
            if (rest.EndsWith("h") &&
                int.TryParse(rest[..^1], out var hours) && hours > 0)
            {
                return (new TimeTrigger { StartBoundary = NextRoundHour() },
                        TimeSpan.FromHours(hours));
            }
        }

        if (lower.StartsWith("daily "))
        {
            var rest = lower.Substring(6).Trim();
            if (TimeOnly.TryParse(rest, CultureInfo.InvariantCulture, out var t))
                return (new DailyTrigger(1) { StartBoundary = NextDailyAt(t.Hour, t.Minute) }, null);
        }

        throw new ArgumentException($"unrecognised schedule expression: '{expr}'");
    }

    private static DateTime NextRoundHour()
    {
        var now = DateTime.Now;
        var next = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0).AddHours(1);
        return next;
    }

    private static DateTime NextDailyAt(int hour, int minute)
    {
        var now = DateTime.Now;
        var t = new DateTime(now.Year, now.Month, now.Day, hour, minute, 0);
        return t > now ? t : t.AddDays(1);
    }

    private static string GetSelfExePath()
    {
        var p = Environment.ProcessPath;
        if (string.IsNullOrEmpty(p))
            throw new InvalidOperationException("cannot determine self exe path");
        return p;
    }
}
