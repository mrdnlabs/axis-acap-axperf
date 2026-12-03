using System.Runtime.Versioning;
using Axperf.Server.Acap;
using Axperf.Server.Devices;
using Axperf.Server.History;
using Axperf.Server.Profiles;
using Axperf.Server.Settings;
using Axperf.Server.Vapix;

namespace Axperf.Server.Cli;

/// <summary>
/// v0-compatible CLI entry point.  Preserves the .ps1 contract:
///   axperf-server.exe --camera 192.0.2.10 --password pass [--user root]
///                     [--profile quick|standard|thorough]
///                     [--out C:\reports]
///                     [--no-install]
///
/// Designed for compatibility with the existing axperf-server.ps1 invocations.
/// Output JSON/MD files match the v0 schema. Returns 0 on full success,
/// 2 if any leg recorded an error (leg.error is set or summary.ok is false).
/// </summary>
[SupportedOSPlatform("windows")]
public static class CliEntry
{
    public static bool Matches(string[] args) =>
        args.Any(a => a == "--camera" || a == "-c");

    public static async Task<int> RunAsync(string[] args, CancellationToken ct = default)
    {
        var settings = new SettingsStore();
        string? camera = null, password = null, user = null;
        var profile = settings.Current.DefaultProfileId;
        string? outDir = settings.Current.DefaultOutputDir;
        bool autoInstall = true;
        int iperfPort=settings.Current.DefaultIperfPort;

        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] != "--no-install" && i+1>=args.Length) {Console.Error.WriteLine("Missing option value");return 1;}
            switch (args[i])
            {
                case "-c": case "--camera":   camera   = args[++i]; break;
                case "-u": case "--user":     user     = args[++i]; break;
                case "-p": case "--password": password = args[++i]; break;
                case "--profile":             profile  = args[++i]; break;
                case "--iperf-port": if(!int.TryParse(args[++i],out iperfPort) || iperfPort<1024 || iperfPort>65535) return 1; break;
                case "--out":                 outDir   = args[++i]; break;
                case "--no-install":          autoInstall = false; break;
                default:
                    Console.Error.WriteLine($"unknown arg: {args[i]}");
                    return 1;
            }
        }

        if (string.IsNullOrEmpty(camera) || string.IsNullOrEmpty(password))
        {
            Console.Error.WriteLine("--camera and --password are required");
            return 1;
        }

        var registry = new DeviceRegistry();
        // Preserve any existing registry entry's metadata (friendly name,
        // model, etc) — CLI invocations are often one-shot and shouldn't
        // clobber what the UI's Add Camera flow had stored.
        var existing = registry.All().FirstOrDefault(d => d.Ip == camera);
        var rec = existing ?? new DeviceRecord
        {
            Ip            = camera,
            Username      = user ?? "root",
            FriendlyName  = camera,
            Scheme        = "https",
            TrustSelfSignedCert = true,
        };
        rec.Username = user ?? rec.Username;  // honor an explicit --user
        registry.Upsert(rec, plainPassword: password);

        try
        {
            using var vapix = VapixClient.ForDevice(rec, registry);
            var info = await vapix.GetDeviceInfoAsync(ct);
            rec.Model    = info.ProductFullName;
            rec.Soc      = info.Soc;
            rec.Arch     = info.Architecture;
            rec.AxisOs   = info.FirmwareVersion;
            rec.Serial   = info.SerialNumber;
            rec.LastSeenUtc = DateTime.UtcNow;
            registry.Upsert(rec);

            if (autoInstall)
            {
                var progress = new Progress<string>(s => Console.WriteLine($"[install] {s}"));
                var r = await AcapInstaller.EnsureInstalledAsync(
                    vapix, info.Architecture ?? "", progress, ct);
                Console.WriteLine($"[install] {r.Action} ({r.Notes})");
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"probe / install failed: {ex.Message}");
            return 2;
        }

        var customProfiles = new CustomProfilesStore();
        var resolver = new ProfileResolver(settings, customProfiles);
        var prof = resolver.Resolve(profile);
        if (prof is null)
        {
            var avail = string.Join(", ", resolver.All().Select(p => p.Profile.Id));
            Console.Error.WriteLine($"unknown profile: {profile} (available: {avail})");
            return 1;
        }

        var history = new RunHistoryStore();
        var runner  = new ProfileRunner(registry, history);
        var record  = await runner.RunAsync(rec, prof,
            iperfPort: iperfPort,
            progress: new Progress<string>(s => Console.WriteLine($"[axperf] {s}")),
            ct: ct);

        // Optional copy to user-supplied --out dir for v0 compatibility.
        if (!string.IsNullOrEmpty(outDir))
        {
            try
            {
                Directory.CreateDirectory(outDir);
                var src = record.JsonPath;
                if (src is not null)
                {
                    var name = Path.GetFileName(src);
                    File.Copy(src, Path.Combine(outDir, name), overwrite: true);
                    var md = Path.ChangeExtension(src, ".md");
                    if (File.Exists(md))
                        File.Copy(md, Path.Combine(outDir, Path.GetFileName(md)),
                                   overwrite: true);
                    Console.WriteLine($"[out] copied report to {outDir}");
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[out] copy failed: {ex.Message}");
            }
        }

        Console.WriteLine();
        Console.WriteLine($">> {record.Legs.Count} leg(s), {record.Errors.Count} error(s)");
        foreach (var (name, sum) in record.Summary)
        {
            var bps = sum?["bits_per_sec"]?.GetValue<double?>();
            Console.WriteLine(
                $"   {name,-22} {(bps is null ? "?" : (bps.Value / 1e6).ToString("N2") + " Mbps")}");
        }
        return record.Errors.Count == 0 ? 0 : 2;
    }
}
