using Axperf.Server.Storage;
using Axperf.Server.Monitoring;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Axperf.Server.Acap;
using Axperf.Server.Devices;
using Axperf.Server.History;
using Axperf.Server.Profiles;
using Axperf.Server.Scheduling;
using Axperf.Server.Settings;
using Axperf.Server.Vapix;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Axperf.Server.Web;

/// <summary>
/// Wire up the local HTTP server.  Static UI from embedded resources,
/// JSON Minimal API on /api/*.  Bound to localhost only.
/// </summary>
[SupportedOSPlatform("windows")]
public static class WebApp
{
    public const int DefaultPort = 5202;

    public static async Task RunAsync(int port = DefaultPort, bool openBrowser = true,
                                       CancellationToken ct = default)
    {
        var registry      = new DeviceRegistry();
        var history       = new RunHistoryStore();
        var runner        = new ProfileRunner(registry, history);
        await using var runs = new RunTracker();
        await using var installs = new InstallJobTracker();
        await using var captures = new CaptureJobs(registry);
        await using var monitors = new MonitorManager(registry);
        var schedules     = new TaskSchedulerService();
        var settings      = new SettingsStore();
        var customProfiles = new CustomProfilesStore();
        var profiles      = new ProfileResolver(settings, customProfiles);

        // PublishSingleFile + IncludeAllContentForSelfExtract makes the app's
        // ContentRoot point at the temp extraction dir, which doesn't contain
        // our wwwroot/.  Pin both ContentRoot and WebRoot to the directory
        // containing the .exe so we serve the wwwroot/ that ships alongside.
        var exeDir = Path.GetDirectoryName(Environment.ProcessPath
                        ?? typeof(WebApp).Assembly.Location)
                     ?? AppContext.BaseDirectory;
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = exeDir,
            WebRootPath     = Path.Combine(exeDir, "wwwroot"),
        });
        // Keep ASP.NET's default Console logger so exceptions surface in the
        // process stdout — invaluable when debugging stream proxy paths.
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(o =>
        {
            o.SingleLine = true;
            o.IncludeScopes = false;
            o.TimestampFormat = "HH:mm:ss ";
        });
        builder.Logging.SetMinimumLevel(LogLevel.Information);
        builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Information);
        builder.WebHost.ConfigureKestrel(o => { o.ListenLocalhost(port); o.Limits.MaxRequestBodySize=1024*1024; });
        builder.Services.ConfigureHttpJsonOptions(o =>
        {
            o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
            o.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
            // Accept enum values (LegKind) as case-insensitive strings on input,
            // emit them as strings on output.  Without this the custom-profile
            // editor's POST body fails 400 because "Tcp"/"Udp" don't deserialize
            // into the underlying numeric enum.
            o.SerializerOptions.Converters.Add(
                new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false));
        });

        var app = builder.Build();

        // ---- static UI from embedded resources ----------------------------------------
        // wwwroot/ is bundled by Microsoft.NET.Sdk.Web; UseDefaultFiles +
        // UseStaticFiles uses it automatically (no explicit FileProvider).
        app.UseLocalApiGuard(port);
        EmbeddedWeb.Map(app);
        app.Lifetime.ApplicationStopping.Register(runs.CancelAll);
        app.Lifetime.ApplicationStopping.Register(installs.CancelAll);

        // ---- JSON API ------------------------------------------------------------------
        app.MapGet("/api/health", () =>
            Results.Json(new { status = "ok", app = "axperf-server",
                               version = ThisAssembly.Version }));

        app.MapGet("/api/monitors",()=>Results.Json(monitors.All()));
        app.MapPost("/api/monitors",([FromBody] MonitorOptions options)=>Results.Json(monitors.Start(options),statusCode:202));
        app.MapGet("/api/monitors/{id}",(string id)=>monitors.Get(id) is {} session?Results.Json(session.Snapshot()):Results.NotFound());
        app.MapDelete("/api/monitors/{id}",(string id)=>{var session=monitors.Get(id);if(session is null)return Results.NotFound();session.Stop();return Results.Accepted();});
        app.MapPost("/api/monitors/{id}/reconnect",(string id)=>{var session=monitors.Get(id);if(session is null)return Results.NotFound();session.RequestReconnect();return Results.Accepted();});
        app.MapPatch("/api/monitors/{id}",(string id,[FromBody] RecoveryOptions options)=>{var session=monitors.Get(id);if(session is null)return Results.NotFound();session.SetRecovery(options.Enabled);return Results.Json(session.Snapshot());});
        app.MapPost("/api/monitors/{id}/frames",(string id,[FromBody] ViewerFrame frame)=>{var session=monitors.Get(id);if(session is null)return Results.NotFound();session.Ingest(frame);return Results.Accepted();});
        app.MapPost("/api/monitors/{id}/events",(string id,[FromBody] IncidentNote note)=>{var session=monitors.Get(id);if(session is null)return Results.NotFound();session.Mark(note.Message);return Results.Accepted();});
        app.MapPost("/api/monitors/{id}/export",(string id)=>{var session=monitors.Get(id);return session is null?Results.NotFound():Results.Json(new {download=$"/api/monitors/{id}/export",file=Path.GetFileName(session.Export())});});
        app.MapGet("/api/monitors/{id}/export",(string id)=>{if(monitors.Get(id) is null)return Results.NotFound();var path=Path.Combine(AppPaths.Roaming,"monitoring",id+".zip");return File.Exists(path)?Results.File(path,"application/zip","axperf-monitor-"+id+".zip"):Results.NotFound();});

        app.MapGet("/api/devices", () =>
        {
            var list = registry.All().Select(d => DeviceDto.From(d)).ToArray();
            return Results.Json(list);
        });

        // Async add — returns 202 + job_id immediately; client polls /api/jobs/{id}.
        app.MapPost("/api/devices", ([FromBody] AddDeviceDto body) =>
        {
            if (string.IsNullOrWhiteSpace(body.Ip) ||
                string.IsNullOrWhiteSpace(body.Password))
                return Results.BadRequest(new { error = "ip and password are required" });

            var rec = new DeviceRecord
            {
                Ip                  = body.Ip,
                Username            = string.IsNullOrWhiteSpace(body.Username) ? "root" : body.Username,
                FriendlyName        = body.FriendlyName ?? body.Ip,
                Scheme              = body.Scheme ?? "https",
                ManagementPort      = body.ManagementPort,
                TrustSelfSignedCert = body.TrustSelfSignedCert ?? true,
            };
            registry.Upsert(rec, plainPassword: body.Password);

            var autoInstall = body.AutoInstall ?? true;
            var job = installs.Start(
                label: $"register {rec.Ip}",
                action:  async (progress, ct) => await ProbeAndInstallAsync(
                    rec, registry, autoInstall, progress, ct));

            return Results.Json(new { job_id = job.JobId, device = DeviceDto.From(rec) },
                                statusCode: 202);
        });

        // Reinstall (or refresh+install) for an existing device.
        app.MapPost("/api/devices/{id}/reinstall", (string id) =>
        {
            var rec = registry.Get(id);
            if (rec is null) return Results.NotFound();
            var job = installs.Start(
                label: $"reinstall {rec.Ip}",
                action:  async (progress, ct) => await ProbeAndInstallAsync(
                    rec, registry, autoInstall: true, progress, ct));
            return Results.Json(new { job_id = job.JobId }, statusCode: 202);
        });

        // GET job state — polled by the modal during install.
        app.MapGet("/api/jobs/{jobId}", (string jobId) =>
        {
            var j = installs.Get(jobId);
            return j is null ? Results.NotFound() : Results.Json(j);
        });

        // Lightweight ACAP-readiness probe — used by the dashboard for the
        // per-card status pill.  Hits /local/axperf/api/version with a short
        // timeout; doesn't touch the registry.
        app.MapGet("/api/devices/{id}/health", async (string id) =>
        {
            var rec = registry.Get(id);
            if (rec is null) return Results.NotFound();
            var status = await ProbeAcapHealthAsync(rec, registry);
            return Results.Json(status);
        });

        app.MapDelete("/api/devices/{id}", (string id) =>
        {
            return registry.Remove(id) ? Results.NoContent() : Results.NotFound();
        });

        // Partial edit — username, password, trust-cert, friendly name.
        // Any field omitted (or null) is preserved from the existing record.
        // Password specifically: empty string = "keep current password",
        // distinct from null which has the same meaning.
        app.MapPatch("/api/devices/{id}", (string id, [FromBody] PatchDeviceDto body) =>
        {
            var rec = registry.Get(id);
            if (rec is null) return Results.NotFound();

            if (!string.IsNullOrWhiteSpace(body.FriendlyName)) rec.FriendlyName = body.FriendlyName.Trim();
            if (!string.IsNullOrWhiteSpace(body.Username))     rec.Username     = body.Username.Trim();
            if (body.TrustSelfSignedCert is bool t)            rec.TrustSelfSignedCert = t;

            // Update password only when the body carries a non-empty value;
            // empty/null = keep current.
            var changedPassword = !string.IsNullOrEmpty(body.Password);
            registry.Upsert(rec, plainPassword: changedPassword ? body.Password : null);
            return Results.Json(DeviceDto.From(rec));
        });

        // Stream profiles on the device (e.g. the ones ACS created), so a probe can use production encoder settings.
        app.MapGet("/api/devices/{id}/stream-profiles", async (string id, CancellationToken ct) =>
        {
            var dev = registry.Get(id);
            if (dev is null) return Results.NotFound();
            try
            {
                using var vapix = VapixClient.ForDevice(dev, registry, TimeSpan.FromSeconds(8));
                using var doc = await vapix.PostJsonAsync("/axis-cgi/streamprofile.cgi", new { apiVersion = "1.0", method = "list", @params = new { streamProfileName = Array.Empty<object>() } }, ct);
                var list = doc.RootElement.TryGetProperty("data", out var data) && data.TryGetProperty("streamProfile", out var sp) && sp.ValueKind == JsonValueKind.Array
                    ? sp.EnumerateArray().Take(100).Select(p => new
                    {
                        name = p.TryGetProperty("name", out var n) ? n.GetString() : null,
                        description = p.TryGetProperty("description", out var d) ? d.GetString() : null,
                        parameters = p.TryGetProperty("parameters", out var q) ? q.GetString() : null,
                    }).Where(p => p.name is not null).ToArray()
                    : [];
                return Results.Json(list);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
            {
                return Results.Json(new { error = "Could not list stream profiles: " + ex.Message }, statusCode: 502);
            }
        });

        // Finds the HH:MM:SS.ff overlay box on this PC's screen (for the screen-reading monitor method).
        app.MapPost("/api/screen/locate", (int? output) =>
        {
            var index = output ?? 0;
            if (index is < 0 or > 15) return Results.BadRequest(new { error = "output must be 0..15" });
            try
            {
                using var dup = new Axperf.Server.Monitoring.Screen.DesktopDuplication(index);
                var reader = Axperf.Server.Monitoring.Screen.OverlayReader.WithDefaultTemplates();
                for (int attempt = 0; attempt < 10; attempt++)
                {
                    var full = dup.Grab(0, 0, dup.Width, dup.Height, 300);
                    if (full is null) continue;
                    if (reader.Locate(full) is { } region)
                    {
                        var text = reader.Read(full.Crop(region[0], region[1], region[2], region[3]), out var worst);
                        return Results.Json(new { region, text, confidence_distance = Math.Round(worst, 4), screen = new[] { dup.Width, dup.Height } });
                    }
                }
                return Results.NotFound(new { error = "No HH:MM:SS.ff overlay box found on this screen. Bring the live view to the front, unobstructed." });
            }
            catch (System.Runtime.InteropServices.COMException ex)
            {
                return Results.Json(new { error = $"Screen capture unavailable (0x{ex.HResult:X8}). Run axperf in the interactive desktop session that shows the viewer." }, statusCode: 503);
            }
        });

        app.MapPost("/api/devices/{id}/pcap", (string id, int? seconds) => {
            var device=registry.Get(id);
            return device is null ? Results.NotFound() : Results.Json(captures.Start(device,seconds ?? 10),statusCode:202);
        });
        app.MapGet("/api/captures/{id}",(string id)=> captures.Get(id) is {} job ? Results.Json(job) : Results.NotFound());
        app.MapGet("/api/captures/{id}/download",(string id)=> {
            var job=captures.Get(id);
            return job?.State=="done" && File.Exists(job.Path) ? Results.File(job.Path,"application/gzip",$"axperf-pcap-{job.DeviceId}-{job.Id}.tgz") : Results.NotFound();
        });

        app.MapPost("/api/devices/{id}/refresh", async (string id, CancellationToken ct) =>
        {
            var dev = registry.Get(id);
            if (dev is null) return Results.NotFound();
            try
            {
                using var vapix = VapixClient.ForDevice(dev, registry);
                var info = await vapix.GetDeviceInfoAsync(ct);
                dev.Model    = info.ProductFullName;
                dev.Soc      = info.Soc;
                dev.Arch     = info.Architecture;
                dev.AxisOs   = info.FirmwareVersion;
                dev.Serial   = info.SerialNumber;
                dev.LastSeenUtc = DateTime.UtcNow;
                dev.LastError = null;
                registry.Upsert(dev);
                return Results.Json(DeviceDto.From(dev));
            }
            catch (Exception ex)
            {
                dev.LastError = ex.Message;
                registry.Upsert(dev);
                return Results.Json(new { error = ex.Message }, statusCode: 502);
            }
        });

        app.MapGet("/api/profiles", () =>
            Results.Json(profiles.All().Select(item => new
            {
                id = item.Profile.Id,
                name = item.Profile.Name,
                description = item.Profile.Description,
                is_custom = item.IsCustom,
                legs = item.Profile.Legs.Select(l => new
                {
                    name = l.Name, kind = l.Kind.ToString().ToLowerInvariant(),
                    duration_s = l.DurationS, parallel = l.Parallel,
                    reverse = l.Reverse, bitrate = l.Bitrate
                })
            })));

        app.MapPost("/api/profiles", ([FromBody] CustomProfile body) =>
        {
            try   { return Results.Json(customProfiles.Upsert(body)); }
            catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });
        app.MapPut("/api/profiles/{id}", (string id, [FromBody] CustomProfile body) =>
        {
            // Allow rename (ignore body.id; force the URL id).
            body.Id = id;
            try   { return Results.Json(customProfiles.Upsert(body)); }
            catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });
        app.MapDelete("/api/profiles/{id}", (string id) =>
            customProfiles.Remove(id) ? Results.NoContent() : Results.NotFound());

        // ---- runs (start, status, list) -----------------------------------------------
        app.MapPost("/api/runs", ([FromBody] StartRunDto body) =>
        {
            var dev = registry.Get(body.DeviceId);
            if (dev is null) return Results.NotFound(new { error = "unknown device" });

            var profile = profiles.Resolve(body.ProfileId);
            if (profile is null) return Results.BadRequest(new { error = "unknown profile" });

            var runId = runs.StartRun(dev, profile, runner,
                iperfPort: settings.Current.DefaultIperfPort);
            return Results.Json(new { run_id = runId, state = "running" });
        });

        app.MapGet("/api/runs/active",()=>Results.Json(runs.Active()));
        app.MapDelete("/api/runs/{runId}",(string runId)=>runs.Cancel(runId)?Results.Accepted():Results.NotFound());
        app.MapGet("/api/runs/{runId}", (string runId) =>
        {
            var r = runs.Get(runId);
            return r is null ? Results.NotFound() : Results.Json(r);
        });

        app.MapGet("/api/devices/{id}/history", (string id) =>
        {
            var dev = registry.Get(id);
            if (dev is null) return Results.NotFound();
            var list = history.ListJsonReports(dev)
                .Select(p => new HistoryListEntry(
                    File: Path.GetFileName(p),
                    GeneratedAt: File.GetLastWriteTimeUtc(p)))
                .Take(100)
                .ToList();
            return Results.Json(list);
        });

        app.MapGet("/api/devices/{id}/history/{file}", (string id, string file) =>
        {
            var dev = registry.Get(id);
            if (dev is null) return Results.NotFound();
            var dir = SafeStorage.DeviceDirectory(id);
            var path = SafeStorage.ContainedPath(dir, file);
            if (!File.Exists(path) || !path.StartsWith(dir, StringComparison.OrdinalIgnoreCase))
                return Results.NotFound();
            return Results.File(path, "application/json", Path.GetFileName(path));
        });

        // ---- flat run list across one or many devices ---------------------------------
        // GET /api/runs?scope=all|<deviceId>&range=14d   (range optional)
        app.MapGet("/api/runs", async (string? scope, string? range, int? limit, int? offset, CancellationToken ct) =>
        {
            var since = ParseRangeSince(range);
            var devices = string.IsNullOrEmpty(scope) || scope == "all"
                ? (IEnumerable<DeviceRecord>)registry.All()
                : registry.Get(scope) is { } only ? new[] { only } : Array.Empty<DeviceRecord>();

            var rows = new List<RunListEntry>();
            var candidates=devices.SelectMany(dev=>history.ListJsonReports(dev).Select(path=>(dev,path)))
                .Where(item=>since is null || File.GetLastWriteTimeUtc(item.path)>=since)
                .OrderByDescending(item=>File.GetLastWriteTimeUtc(item.path))
                .Skip(Math.Clamp(offset ?? 0,0,10000)).Take(Math.Clamp(limit ?? 200,1,500));
            foreach(var (dev,path) in candidates) {
                var record=await history.ReadSummaryAsync(path,ct);
                if(record is not null) rows.Add(RunListEntry.From(dev,Path.GetFileNameWithoutExtension(path),record));
            }
            // newest first
            rows.Sort((a, b) => string.CompareOrdinal(b.GeneratedAt, a.GeneratedAt));
            return Results.Json(rows);
        });

        // ---- single run by (deviceId, filename) — load detail or PATCH tag/notes -----
        app.MapGet("/api/runs/{deviceId}/{file}", async (string deviceId, string file) =>
        {
            if (registry.Get(deviceId) is null) return Results.NotFound();
            var (path, rec) = await TryLoadRun(history, deviceId, file);
            if (rec is null) return Results.NotFound();
            // Surface the path-based id back to the client for navigation.
            var idStem = Path.GetFileNameWithoutExtension(path!);
            var dev = registry.Get(deviceId);
            return Results.Json(new {
                id          = $"{deviceId}/{idStem}",
                device_id   = deviceId,
                device_name = dev?.FriendlyName ?? deviceId,
                run         = rec,
            });
        });

        app.MapPatch("/api/runs/{deviceId}/{file}", async (
            string deviceId, string file,
            [FromBody] PatchRunDto body) =>
        {
            if (registry.Get(deviceId) is null) return Results.NotFound();
            using var editLock = SafeStorage.Acquire("edit-"+deviceId,TimeSpan.FromSeconds(5));
            var (path, rec) = await TryLoadRun(history, deviceId, file);
            if (rec is null || path is null) return Results.NotFound();

            // Only fields explicitly present in the body update; null leaves alone.
            if (body.Tag is not null)   rec.Tag   = string.IsNullOrWhiteSpace(body.Tag)   ? null : body.Tag.Trim();
            if (body.Notes is not null) rec.Notes = string.IsNullOrWhiteSpace(body.Notes) ? null : body.Notes;

            var json = System.Text.Json.JsonSerializer.Serialize(rec,
                new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            if ((body.Tag?.Length ?? 0)>256 || (body.Notes?.Length ?? 0)>8192) return Results.BadRequest(new {error="Tag or notes too long"});
            await SafeStorage.AtomicWriteAsync(path, json);
            await history.WriteSummaryAsync(path,rec);
            return Results.Json(new { ok = true, tag = rec.Tag, notes = rec.Notes });
        });

        // ---- POST /api/devices/{id}/runs   — alias of /api/runs but device in URL ----
        app.MapPost("/api/devices/{id}/runs", ([FromBody] StartRunByDeviceDto body, string id) =>
        {
            var dev = registry.Get(id);
            if (dev is null) return Results.NotFound(new { error = "unknown device" });
            var profileId = body.ProfileId ?? settings.Current.DefaultProfileId;
            var profile = profiles.Resolve(profileId);
            if (profile is null) return Results.BadRequest(new { error = "unknown profile" });
            var runId = runs.StartRun(dev, profile, runner,
                iperfPort: settings.Current.DefaultIperfPort);
            return Results.Json(new { run_id = runId, state = "running" });
        });

        // ---- schedules CRUD -----------------------------------------------------------
        app.MapGet("/api/schedules", () => Results.Json(schedules.All()));

        app.MapPost("/api/schedules", ([FromBody] Schedule s) =>
        {
            if (string.IsNullOrWhiteSpace(s.DeviceId) || registry.Get(s.DeviceId) is null)
                return Results.BadRequest(new { error = "unknown device_id" });
            if (profiles.Resolve(s.ProfileId) is null)
                return Results.BadRequest(new { error = "unknown profile_id" });
            var saved = schedules.Upsert(s);
            return saved.LastError is null
                ? Results.Json(saved)
                : Results.Json(saved, statusCode: 500);
        });

        app.MapDelete("/api/schedules/{id}", (string id) =>
            schedules.Remove(id) ? Results.NoContent() : Results.NotFound());

        // ---- settings ----------------------------------------------------------------
        app.MapGet("/api/settings", () =>
            Results.Json(new
            {
                current      = settings.Current,
                registry_path = AppPaths.Roaming,
                history_path  = AppPaths.HistoryRoot,
                bin_path      = AppPaths.BinDir,
            }));

        app.MapPut("/api/settings", ([FromBody] AppSettings body) =>
        {
            try
            {
                var saved = settings.Save(body);
                return Results.Json(saved);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        // ---- run, then quietly hand back ----------------------------------------------
        app.Lifetime.ApplicationStarted.Register(() =>
        {
            Console.WriteLine();
            Console.WriteLine($"axperf-server listening: http://localhost:{port}");
            Console.WriteLine($"  state dir: {AppPaths.Roaming}");
            Console.WriteLine($"  press Ctrl+C to stop.");
            if (openBrowser) TryOpenBrowser($"http://localhost:{port}");
        });

        await app.RunAsync(ct);
    }

    private static void TryOpenBrowser(string url)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true,
            });
        }
        catch { /* best-effort */ }
    }

    /// <summary>
    /// The shared "probe + (optional) install" routine used by both the Add
    /// Camera flow and the Reinstall action.  Reports each step via IProgress
    /// so the UI can show live status.  Returns an <see cref="InstallJobResult"/>
    /// describing whether the device is now usable.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static async Task<InstallJobResult> ProbeAndInstallAsync(
        DeviceRecord rec, DeviceRegistry registry, bool autoInstall,
        IProgress<string> progress, CancellationToken ct)
    {
        try
        {
            progress.Report($"Reaching {rec.Ip}…");
            using var vapix = VapixClient.ForDevice(rec, registry);
            var info = await vapix.GetDeviceInfoAsync(ct);

            rec.Model       = info.ProductFullName;
            rec.Soc         = info.Soc;
            rec.Arch        = info.Architecture;
            rec.AxisOs      = info.FirmwareVersion;
            rec.Serial      = info.SerialNumber;
            rec.LastSeenUtc = DateTime.UtcNow;
            rec.LastError   = null;
            registry.Upsert(rec);
            progress.Report($"Found {info.ProductShortName} · {info.Architecture} · OS {info.FirmwareVersion}");

            if (autoInstall)
            {
                var result = await AcapInstaller.EnsureInstalledAsync(
                    vapix, info.Architecture ?? "", progress, ct);
                if (result.Action == AcapInstaller.InstallAction.ArchUnsupported)
                {
                    rec.LastError = result.Notes;
                    registry.Upsert(rec);
                    return new InstallJobResult(false, DeviceDto.From(rec), result.Notes);
                }
            }
            else
            {
                progress.Report("Skipped auto-install (per request)");
            }

            return new InstallJobResult(true, DeviceDto.From(rec), null);
        }
        catch (Exception ex)
        {
            rec.LastError = ex.Message;
            registry.Upsert(rec);
            progress.Report("ERR: " + ex.Message);
            return new InstallJobResult(false, DeviceDto.From(rec), ex.Message);
        }
    }

    /// <summary>
    /// Quick probe: reach the camera's <c>/local/axperf/api/version</c> with
    /// a short timeout.  Doesn't mutate the registry.  Returns
    /// <c>{reachable, acap_installed, acap_version, error?}</c>.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static async Task<object> ProbeAcapHealthAsync(DeviceRecord rec, DeviceRegistry registry)
    {
        try
        {
            using var vapix = VapixClient.ForDevice(rec, registry, timeout: TimeSpan.FromSeconds(8));
            using var doc = await vapix.AcapApiGetAsync(AcapInstaller.AppName, "/version");
            var version = doc.RootElement.TryGetProperty("version", out var v)
                ? v.GetString() : null;
            return new
            {
                reachable = true,
                acap_installed = !string.IsNullOrEmpty(version),
                acap_version = version,
            };
        }
        catch (Exception ex)
        {
            // Distinguish "device unreachable" from "ACAP just not installed/running".
            // We can't perfectly tell them apart from one round-trip; the simplest
            // useful signal is: 404/401 against /local/axperf/api/version means
            // "device reachable but ACAP not running"; anything else means
            // "couldn't reach device".
            var msg = ex.Message ?? "unknown";
            var looksLikeAcapMissing = msg.Contains("404") || msg.Contains("Not Found");
            return new
            {
                reachable = looksLikeAcapMissing,
                acap_installed = false,
                acap_version = (string?)null,
                error = msg,
            };
        }
    }

    private static DateTime? ParseRangeSince(string? range)
    {
        if (string.IsNullOrEmpty(range)) return null;
        // "14d" / "24h" / "30m"
        var s = range.Trim().ToLowerInvariant();
        if (s.Length < 2) return null;
        var num = s[..^1];
        var unit = s[^1];
        if (!int.TryParse(num, out var n) || n <= 0 || n > 10080) throw new ArgumentException("Invalid history range");
        if (unit == 'd' && n > 365) throw new ArgumentException("History range is limited to 365 days");
        return unit switch
        {
            'd' => DateTime.UtcNow - TimeSpan.FromDays(n),
            'h' => DateTime.UtcNow - TimeSpan.FromHours(n),
            'm' => DateTime.UtcNow - TimeSpan.FromMinutes(n),
            _   => null,
        };
    }

    /// <summary>
    /// Resolve a (deviceId, file) pair to the on-disk path and parsed RunRecord.
    /// `file` may be passed with or without the .json extension.  Path traversal
    /// is rejected.
    /// </summary>
    private static async Task<(string? Path, RunRecord? Rec)> TryLoadRun(
        RunHistoryStore history, string deviceId, string file)
    {
        if (!SafeStorage.IsId(deviceId)) return (null,null);
        var dir = SafeStorage.DeviceDirectory(deviceId);
        if (!Directory.Exists(dir)) return (null, null);
        if (file.Contains('/') || file.Contains('\\')) return (null,null);
        var name = file;
        if (!name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            name += ".json";
        var path = SafeStorage.ContainedPath(dir, name);
        var rooted = Path.GetFullPath(path);
        var dirRooted = Path.GetFullPath(dir);
        if (!rooted.StartsWith(dirRooted, StringComparison.OrdinalIgnoreCase) || !File.Exists(rooted))
            return (null, null);
        var rec = await history.ReadAsync(rooted, default);
        return (rooted, rec);
    }
}

internal sealed record DeviceDto(
    string Id, string FriendlyName, string Ip, string Username, string Scheme,
    bool TrustSelfSignedCert,
    string? Model, string? Soc, string? Arch, string? AxisOs, string? Serial,
    DateTime CreatedUtc, DateTime? LastSeenUtc, string? LastError)
{
    public static DeviceDto From(DeviceRecord d) => new(
        d.Id, d.FriendlyName, d.Ip, d.Username, d.Scheme, d.TrustSelfSignedCert,
        d.Model, d.Soc, d.Arch, d.AxisOs, d.Serial,
        d.CreatedUtc, d.LastSeenUtc, d.LastError);
}

internal sealed record AddDeviceDto(
    string Ip, string Password,
    string? Username, string? FriendlyName,
    string? Scheme, bool? TrustSelfSignedCert, bool? AutoInstall, int? ManagementPort);

/// <summary>
/// Partial-edit body for an existing registered device. Any field left
/// null/blank is preserved.  Password specifically: empty string = "keep
/// current"; the editor surfaces this with a placeholder, so the user
/// doesn't need to retype to change something else.
/// </summary>
internal sealed record PatchDeviceDto(
    string? FriendlyName,
    string? Username,
    string? Password,
    bool?   TrustSelfSignedCert);

internal sealed record StartRunDto(string DeviceId, string ProfileId);
internal sealed record RecoveryOptions(bool Enabled);
internal sealed record IncidentNote(string Message);

internal sealed record HistoryListEntry(string File, DateTime GeneratedAt);

internal sealed record PatchRunDto(string? Tag, string? Notes);
internal sealed record StartRunByDeviceDto(string? ProfileId);

/// <summary>
/// Flat row used by GET /api/runs.  Joins a device with the summary fields the
/// dashboard table and timeline need, without requiring the client to load
/// every full RunRecord.
/// </summary>
internal sealed record RunListEntry(
    string  Id,
    string  DeviceId,
    string  CameraName,
    string  Ip,
    string  Profile,
    string  Status,
    string  GeneratedAt,
    string? Tag,
    double? FwdMbps,
    double? RevMbps,
    double? UdpMbps,
    double? UdpJitterMs,
    double? UdpLossPct,
    int?    Retransmits,
    string? Error)
{
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static RunListEntry From(DeviceRecord dev, string idStem, RunRecord r)
    {
        var id = $"{dev.Id}/{idStem}";
        var status = DeriveStatus(r);

        double? fwd = ReadBps(r, "tcp_forward");
        double? rev = ReadBps(r, "tcp_reverse");
        double? udp = ReadBps(r, "udp_forward") ?? ReadBpsByPrefix(r, "udp_");
        double? jit = ReadDouble(r, "udp_forward", "jitter_ms") ?? ReadDoubleByPrefix(r, "udp_", "jitter_ms");
        double? loss = ReadDouble(r, "udp_forward", "lost_percent") ?? ReadDoubleByPrefix(r, "udp_", "lost_percent");
        int?    rt  = ReadInt(r, "tcp_reverse", "retransmits");
        var err = r.Errors.FirstOrDefault();

        return new RunListEntry(
            id, dev.Id, dev.FriendlyName, dev.Ip,
            r.ProfileName ?? r.ProfileId ?? "?",
            status, r.GeneratedAt, r.Tag,
            fwd, rev, udp, jit, loss, rt, err);
    }

    private static string DeriveStatus(RunRecord r)
    {
        if (r.Errors.Count == 0) return "done";
        var first = r.Errors[0] ?? "";
        if (first.Contains("aborted", StringComparison.OrdinalIgnoreCase)) return "aborted";
        return "error";
    }

    private static double? ReadBps(RunRecord r, string leg)
    {
        if (!r.Summary.TryGetValue(leg, out var node) || node is null) return null;
        var bps = node["bits_per_sec"]?.GetValue<double?>();
        return bps is null ? null : Math.Round(bps.Value / 1e6, 2);
    }

    private static double? ReadDouble(RunRecord r, string leg, string field)
    {
        if (!r.Summary.TryGetValue(leg, out var node) || node is null) return null;
        return node[field]?.GetValue<double?>();
    }

    private static int? ReadInt(RunRecord r, string leg, string field)
    {
        if (!r.Summary.TryGetValue(leg, out var node) || node is null) return null;
        return node[field]?.GetValue<int?>();
    }

    private static double? ReadBpsByPrefix(RunRecord r, string prefix)
    {
        foreach (var (key, node) in r.Summary)
            if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && node is not null)
                return node["bits_per_sec"]?.GetValue<double?>() is double bps
                    ? Math.Round(bps / 1e6, 2) : null;
        return null;
    }

    private static double? ReadDoubleByPrefix(RunRecord r, string prefix, string field)
    {
        foreach (var (key, node) in r.Summary)
            if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && node is not null)
                return node[field]?.GetValue<double?>();
        return null;
    }
}
