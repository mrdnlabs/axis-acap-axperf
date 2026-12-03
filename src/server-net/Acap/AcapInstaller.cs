using System.Runtime.Versioning;
using System.Text.Json;
using Axperf.Server.Vapix;

namespace Axperf.Server.Acap;

/// <summary>
/// Compose VAPIX calls into the higher-level "make sure axperf is installed
/// at the bundled version on this device" operation.
///
/// Order of operations:
///   1. Probe device info (arch).
///   2. Pick the matching bundled .eap.  Surface a clear error if no .eap
///      matches the device's architecture.
///   3. Query applications/list.cgi.  Compare current axperf version to the
///      bundled version (semver compare).  If equal-or-newer, do nothing.
///   4. Otherwise upload + start.
///   5. Health-check via /local/axperf/api/version.
///
/// Caller surface: <see cref="EnsureInstalledAsync"/> returns a tagged result.
/// </summary>
[SupportedOSPlatform("windows")]
public static class AcapInstaller
{
    public const string AppName = "axperf";

    public sealed record Result(
        InstallAction Action,
        string ArchUsed,
        string? PreviousVersion,
        string? NewVersion,
        string? Notes);

    public enum InstallAction
    {
        AlreadyAtVersion,
        Installed,
        Upgraded,
        ArchUnsupported,
    }

    /// <summary>Bundled axperf version we'd ship to the device if installing.</summary>
    public static string BundledVersion => "0.4.0";

    public static async Task<Result> EnsureInstalledAsync(
        VapixClient client,
        string deviceArch,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        progress?.Report($"Picking .eap for arch '{deviceArch}'…");
        var eap = EapPicker.PathFor(deviceArch);
        if (eap is null)
        {
            var available = string.Join(", ", EapPicker.AvailableArchitectures());
            var msg = $"no bundled .eap for arch '{deviceArch}'. available: [{available}]";
            progress?.Report("ERR: " + msg);
            return new Result(
                InstallAction.ArchUnsupported,
                deviceArch,
                null, null, msg);
        }
        progress?.Report($"Bundled .eap: {Path.GetFileName(eap)}");

        progress?.Report("Listing installed ACAPs on device…");
        var apps = await client.ListApplicationsAsync(ct);
        var existing = apps.FirstOrDefault(a =>
            string.Equals(a.Name, AppName, StringComparison.OrdinalIgnoreCase));

        if (existing is not null && CompareVersions(existing.Version, BundledVersion) >= 0)
        {
            await client.StartAppAsync(AppName, ct);
            await WaitForReadyAsync(client,ct);
            progress?.Report($"axperf {existing.Version} is responding — no install needed");
            return new Result(
                InstallAction.AlreadyAtVersion,
                deviceArch,
                existing.Version, existing.Version,
                $"device already running axperf {existing.Version}");
        }

        if (existing is null) progress?.Report($"axperf not present — uploading .eap ({new FileInfo(eap).Length / 1024} KB)…");
        else                  progress?.Report($"upgrading axperf {existing.Version} → {BundledVersion}…");

        // Phase 1: HTTP upload returns 200 OK as soon as the camera has the
        // file in /tmp.  The actual install (Apache reload, manifest parsing,
        // reverse-proxy registration, redis ACL update) happens asynchronously
        // on the camera and can take 20-40 s on slower / older firmware
        // (verified on AXIS OS 12.1.65 / P3748).  If we send the start
        // command before the install settles, the camera replies "OK" with
        // body "No such ACAP application: axperf" in syslog, the start
        // silently no-ops, and we end up with the .eap installed-but-stopped.
        //
        // Worse: the camera can return 200/"OK" while internally logging
        // "[CRIT] upload.cgi: Upload failed: ''", typically on the first
        // upload after a fresh uninstall.  The only reliable detection is
        // polling applications/list.cgi.  We retry the upload once if the
        // first attempt doesn't register, with a short backoff.
        InstalledAcap? registered = null;
        for (var attempt = 1; attempt <= 2 && registered is null; attempt++)
        {
            if (attempt > 1)
            {
                progress?.Report("Camera didn't register the .eap — backing off 5 s and retrying upload…");
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
            var uploadBody = await client.UploadEapAsync(eap, ct);
            if (!string.Equals(uploadBody, "OK", StringComparison.OrdinalIgnoreCase))
                progress?.Report($"Upload responded with unexpected body: '{Truncate(uploadBody, 80)}'");
            else
                progress?.Report("Upload accepted; waiting for camera to register axperf (up to 60 s)…");

            registered = await WaitForAppRegisteredAsync(
                client, AppName,
                timeout:   TimeSpan.FromSeconds(60), expectedVersion: BundledVersion,
                progress:  progress, ct);
        }

        if (registered is null)
        {
            // Fall back to surfacing the camera's own syslog tail so the user
            // has something concrete to act on.
            var slog = await client.GetSystemLogAsync(tail: 30, ct);
            var hint = SummarizeUploadFailure(slog);
            var msg = $"axperf still not in applications/list.cgi after 2 upload attempts — install did not complete{(hint is null ? "" : " (" + hint + ")")}";
            progress?.Report("ERR: " + msg);
            throw new VapixException(msg);
        }
        progress?.Report($"axperf registered (Status={registered.Status})");

        // Phase 2: start the app (idempotent — already-running is a no-op).
        progress?.Report("Starting axperf…");
        await client.StartAppAsync(AppName, ct);

        // Phase 3: verify the ACAP's own /api/version endpoint answers.  This
        // is the real "healthy" gate.  Apache may need another 1-2 s to wire
        // up the reverse-proxy after start, so we poll up to ~30 s.
        progress?.Report("Verifying ACAP responds to /api/version (up to 30 s)…");
        string? newVersion = null;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        var attempts = 0;
        while (DateTime.UtcNow < deadline)
        {
            attempts++;
            try
            {
                using var doc = await client.AcapApiGetAsync(AppName, "/version", ct);
                if (doc.RootElement.TryGetProperty("version", out var v))
                {
                    newVersion = v.GetString();
                    if (newVersion is not null && CompareVersions(newVersion, BundledVersion) >= 0) break;
                    newVersion = null;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (attempts == 1 || attempts % 5 == 0)
            {
                progress?.Report($"  (still waiting; last response: {Truncate(ex.Message, 80)})");
            }
            catch { /* swallow other intermediate errors */ }
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }

        var action = existing is null ? InstallAction.Installed : InstallAction.Upgraded;
        if (newVersion is null)
        {
            var msg = $"axperf installed but /api/version did not respond after 30 s (status on device was {registered.Status})";
            progress?.Report("ERR: " + msg);
            throw new VapixException(msg);
        }

        progress?.Report(action == InstallAction.Installed
            ? $"Installed axperf {newVersion} — healthy"
            : $"Upgraded to axperf {newVersion} — healthy");
        return new Result(action, deviceArch, existing?.Version, newVersion,
            $"action={action} previous={existing?.Version ?? "(none)"} new={newVersion}");
    }

    /// <summary>
    /// Poll <c>applications/list.cgi</c> until the named app appears.  Reports
    /// each poll's progress via <paramref name="progress"/>.  Returns the
    /// matched <see cref="InstalledAcap"/> or null on timeout.
    /// </summary>
    private static async Task<InstalledAcap?> WaitForAppRegisteredAsync(
        VapixClient client, string appName,
        TimeSpan timeout, string expectedVersion,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        var attempts = 0;
        while (DateTime.UtcNow < deadline)
        {
            attempts++;
            try
            {
                var apps = await client.ListApplicationsAsync(ct);
                var match = apps.FirstOrDefault(a =>
                    string.Equals(a.Name, appName, StringComparison.OrdinalIgnoreCase));
                if (match is not null && CompareVersions(match.Version, expectedVersion) >= 0) return match;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (attempts == 1 || attempts % 5 == 0)
            {
                progress?.Report($"  (poll {attempts} failed: {Truncate(ex.Message, 80)})");
            }
            catch { /* swallow */ }
            // Long-poll cadence: every 3 s.  Slow cameras (P3748 / older OS)
            // take ~28 s; fast ones (Q3538 / OS 12.9) take a couple seconds.
            await Task.Delay(TimeSpan.FromSeconds(3), ct);
        }
        return null;
    }

    private static string Truncate(string s, int max)
        => s.Length <= max ? s : s.Substring(0, max - 1) + "…";

    private static async Task WaitForReadyAsync(VapixClient client,CancellationToken ct)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        while(true){
            try{
                using var doc=await client.AcapApiGetAsync(AppName,"/version",deadline.Token);
                var r=doc.RootElement;
                if(r.TryGetProperty("abort_ownership",out var owned) && owned.GetString()=="run_id" &&
                   r.TryGetProperty("version",out var version) && CompareVersions(version.GetString() ?? "0",BundledVersion)>=0 &&
                   r.TryGetProperty("iperf3_executable",out var executable) && executable.ValueKind==JsonValueKind.True)return;
            }catch(HttpRequestException){}
            await Task.Delay(500,deadline.Token);
        }
    }

    /// <summary>
    /// Pull a one-line summary out of the camera's syslog if it contains
    /// an "Upload failed" or similar diagnostic.  Returns null if nothing
    /// actionable was found.
    /// </summary>
    private static string? SummarizeUploadFailure(string? syslog)
    {
        if (string.IsNullOrEmpty(syslog)) return null;
        // Newest-first scan for the most recent failure marker.
        var lines = syslog.Split('\n').Reverse();
        foreach (var line in lines)
        {
            if (line.Contains("upload.cgi", StringComparison.OrdinalIgnoreCase) &&
                (line.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
                 line.Contains("CRIT",   StringComparison.OrdinalIgnoreCase)))
            {
                return Truncate(line.Trim(), 200);
            }
        }
        return null;
    }

    /// <summary>
    /// Compare two dotted versions (e.g. "0.3.0" vs "0.3.1").  Returns -1, 0, +1.
    /// Falls back to string compare if a segment isn't numeric.
    /// </summary>
    public static int CompareVersions(string a, string b)
    {
        var aa = a.Split('.');
        var bb = b.Split('.');
        var n = Math.Max(aa.Length, bb.Length);
        for (var i = 0; i < n; i++)
        {
            var ai = i < aa.Length ? aa[i] : "0";
            var bi = i < bb.Length ? bb[i] : "0";
            if (int.TryParse(ai, out var ax) && int.TryParse(bi, out var bx))
            {
                var c = ax.CompareTo(bx);
                if (c != 0) return c;
            }
            else
            {
                var c = string.Compare(ai, bi, StringComparison.Ordinal);
                if (c != 0) return c;
            }
        }
        return 0;
    }
}
