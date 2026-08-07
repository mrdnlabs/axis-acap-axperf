namespace Axperf.Server.Scheduling;

/// <summary>
/// A persisted recurring test schedule.  Persisted in
/// %APPDATA%\axperf\schedules.json AND mirrored as a Windows Task Scheduler
/// entry under \axperf\.
///
/// The cron-like expression is converted into a Task Scheduler trigger
/// when the schedule is created.  We support a small subset:
///   "@hourly"        - every hour at :00
///   "@daily"         - every day at 03:00
///   "@weekly"        - Mondays at 03:00
///   "every 5m"       - every 5 minutes
///   "every 15m"      - every 15 minutes
///   "every 30m"      - every 30 minutes
///   "every 1h"       - every 1 hour
///   "every 6h"       - every 6 hours
///   "daily HH:MM"    - daily at the given time
/// </summary>
public sealed class Schedule
{
    public string Id          { get; set; } = "";
    public string DeviceId    { get; set; } = "";
    public string ProfileId   { get; set; } = "quick";
    public string Expression  { get; set; } = "@hourly";
    public bool   Enabled     { get; set; } = true;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public string? LastError  { get; set; }
}
