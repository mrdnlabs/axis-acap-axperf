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
        var runs          = new RunTracker();
        var installs      = new InstallJobTracker();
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
        builder.WebHost.ConfigureKestrel(o => o.ListenLocalhost(port));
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
        app.UseDefaultFiles();
        app.UseStaticFiles();

        // ---- JSON API ------------------------------------------------------------------
        app.MapGet("/api/health", () =>
            Results.Json(new { status = "ok", app = "axperf-server",
                               version = ThisAssembly.Version }));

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
                TrustSelfSignedCert = body.TrustSelfSignedCert ?? true,
            };
            registry.Upsert(rec, plainPassword: body.Password);

            var autoInstall = body.AutoInstall ?? true;
            var job = installs.Start(
                label: $"register {rec.Ip}",
                work:  async (progress, ct) => await ProbeAndInstallAsync(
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
                work:  async (progress, ct) => await ProbeAndInstallAsync(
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

        // Trigger and stream back the camera's built-in packet capture.
        // Used by the run-detail "Capture pcap" button as a live-fire
        // reference alongside an iperf3 run.  The body is streamed straight
        // through (no memory buffering) — observed 400 MB for a 5-second
        // capture on a busy multi-camera LAN.
        app.MapGet("/api/devices/{id}/pcap", async (string id, int? seconds, HttpContext http,
            ILoggerFactory lf) =>
        {
            var log = lf.CreateLogger("axperf.pcap");
            var rec = registry.Get(id);
            if (rec is null) return Results.NotFound();
            var dur = Math.Clamp(seconds ?? 60, 5, 300);

            // Inherit cancellation from the client/request only.  We deliberately
            // do NOT impose our own CancelAfter here: the camera's debug.tgz
            // streams while it captures and the body is observed at 1-2 MB/s
            // over HTTPS, so a 5-second pcap can produce ~400 MB and take
            // 3-5 minutes wall-clock.  An external deadline guarantees a tail
            // failure.  If the user navigates away the request is aborted via
            // http.RequestAborted naturally.
            using var vapix = VapixClient.ForDevice(rec, registry,
                timeout: Timeout.InfiniteTimeSpan);
            HttpResponseMessage? resp = null;

            try
            {
                log.LogInformation("pcap: requesting {dur}s capture from {ip}…", dur, rec.Ip);
                resp = await vapix.CapturePcapResponseAsync(dur, http.RequestAborted);
                log.LogInformation("pcap: camera responded {status} content-length {len}",
                    (int)resp.StatusCode, resp.Content.Headers.ContentLength);
                if (!resp.IsSuccessStatusCode)
                    return Results.Json(new { error = $"HTTP {(int)resp.StatusCode}" }, statusCode: 502);
            }
            catch (Exception ex)
            {
                resp?.Dispose();
                log.LogError(ex, "pcap: failed before response started");
                return Results.Json(new { error = ex.Message }, statusCode: 502);
            }

            // Response is about to start — past this point we can't change
            // status code.  Set headers, then stream until the camera ends
            // its body.  A mid-stream camera-side close is logged but not
            // re-thrown to the client (the partial body is what they get).
            using (resp)
            {
                var name = $"axperf-pcap-{rec.Id}-{DateTime.UtcNow:yyyyMMdd-HHmmss}.tgz";
                http.Response.ContentType =
                    resp.Content.Headers.ContentType?.MediaType ?? "application/gzip";
                http.Response.Headers["Content-Disposition"] =
                    $"attachment; filename=\"{name}\"";
                if (resp.Content.Headers.ContentLength is long len)
                    http.Response.ContentLength = len;

                long copied = 0;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    await using var src = await resp.Content.ReadAsStreamAsync(http.RequestAborted);
                    var buf = new byte[64 * 1024];
                    while (true)
                    {
                        var n = await src.ReadAsync(buf, http.RequestAborted);
                        if (n <= 0) break;
                        await http.Response.Body.WriteAsync(buf.AsMemory(0, n), http.RequestAborted);
                        copied += n;
                    }
                    log.LogInformation("pcap: streamed {bytes} bytes in {ms} ms",
                        copied, sw.ElapsedMilliseconds);
                }
                catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
                {
                    log.LogInformation("pcap: client disconnected after {bytes} bytes / {ms} ms",
                        copied, sw.ElapsedMilliseconds);
                }
                catch (Exception ex)
                {
                    log.LogWarning(ex, "pcap: stream interrupted after {bytes} bytes / {ms} ms",
                        copied, sw.ElapsedMilliseconds);
                    // Body has already started; can't change status.  Best we
                    // can do is end the response so the client sees the
                    // partial body and the connection close.
                }
            }
            return Results.Empty;
        });

        app.MapPost("/api/devices/{id}/refresh", async (string id) =>
        {
            var dev = registry.Get(id);
            if (dev is null) return Results.NotFound();
            try
            {
                using var vapix = VapixClient.ForDevice(dev, registry);
                var info = await vapix.GetDeviceInfoAsync();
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
        app.MapPost("/api/runs", async ([FromBody] StartRunDto body) =>
        {
            var dev = registry.Get(body.DeviceId);
            if (dev is null) return Results.NotFound(new { error = "unknown device" });

            var profile = profiles.Resolve(body.ProfileId);
            if (profile is null) return Results.BadRequest(new { error = "unknown profile" });

            var runId = runs.StartRun(dev, profile, runner,
                iperfPort: settings.Current.DefaultIperfPort);
            return Results.Json(new { run_id = runId, state = "running" });
        });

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

        app.MapGet("/api/devices/{id}/history/{file}", async (string id, string file) =>
        {
            var dev = registry.Get(id);
            if (dev is null) return Results.NotFound();
            var dir = Path.Combine(AppPaths.HistoryRoot, id);
            var path = Path.Combine(dir, Path.GetFileName(file));
            if (!File.Exists(path) || !path.StartsWith(dir, StringComparison.OrdinalIgnoreCase))
                return Results.NotFound();
            var bytes = await File.ReadAllBytesAsync(path);
            return Results.File(bytes, "application/json", Path.GetFileName(path));
        });

        // ---- flat run list across one or many devices ---------------------------------
        // GET /api/runs?scope=all|<deviceId>&range=14d   (range optional)
        app.MapGet("/api/runs", async (string? scope, string? range) =>
        {
            var since = ParseRangeSince(range);
            var devices = string.IsNullOrEmpty(scope) || scope == "all"
                ? (IEnumerable<DeviceRecord>)registry.All()
                : registry.Get(scope) is { } only ? new[] { only } : Array.Empty<DeviceRecord>();

            var rows = new List<RunListEntry>();
            foreach (var dev in devices)
            {
                foreach (var path in history.ListJsonReports(dev))
                {
                    var written = File.GetLastWriteTimeUtc(path);
                    if (since is { } s && written < s) continue;
                    var rec = await history.ReadAsync(path, default);
                    if (rec is null) continue;
                    rows.Add(RunListEntry.From(dev, Path.GetFileNameWithoutExtension(path), rec));
                }
            }
            // newest first
            rows.Sort((a, b) => string.CompareOrdinal(b.GeneratedAt, a.GeneratedAt));
            return Results.Json(rows);
        });

        // ---- single run by (deviceId, filename) — load detail or PATCH tag/notes -----
        app.MapGet("/api/runs/{deviceId}/{file}", async (string deviceId, string file) =>
        {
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
            var (path, rec) = await TryLoadRun(history, deviceId, file);
            if (rec is null || path is null) return Results.NotFound();

            // Only fields explicitly present in the body update; null leaves alone.
            if (body.Tag is not null)   rec.Tag   = string.IsNullOrWhiteSpace(body.Tag)   ? null : body.Tag.Trim();
            if (body.Notes is not null) rec.Notes = string.IsNullOrWhiteSpace(body.Notes) ? null : body.Notes;

            var json = System.Text.Json.JsonSerializer.Serialize(rec,
                new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(path, json);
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
            if (BuiltinProfiles.ById(s.ProfileId) is null)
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
        if (!int.TryParse(num, out var n) || n <= 0) return null;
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
        var dir = Path.Combine(AppPaths.HistoryRoot, deviceId);
        if (!Directory.Exists(dir)) return (null, null);
        var name = Path.GetFileName(file);
        if (!name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            name += ".json";
        var path = Path.Combine(dir, name);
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
    string? Scheme, bool? TrustSelfSignedCert, bool? AutoInstall);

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
        int?    rt  = ReadInt(r, "tcp_forward", "retransmits");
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
