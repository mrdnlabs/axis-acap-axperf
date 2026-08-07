using Axperf.Server;

// Entry point — dispatches to web mode (no args) or CLI / scheduled-run mode.
//
//   axperf-server.exe                                   web UI on http://localhost:5202
//   axperf-server.exe --version                         print version
//   axperf-server.exe --extract-only                    extract resources, exit
//   axperf-server.exe --camera <ip> --password <pw>     CLI (see Cli/CliEntry.cs)
//                     [--user root] [--port 5201]
//                     [--profile quick|standard|thorough]
//                     [--out <dir>]
//   axperf-server.exe --run-saved <schedule-id>         headless scheduled run

if (args.Contains("--version") || args.Contains("-v"))
{
    Console.WriteLine($"axperf-server {ThisAssembly.Version}");
    Console.WriteLine($"   appdata    : {AppPaths.Roaming}");
    Console.WriteLine($"   localdata  : {AppPaths.Local}");
    return 0;
}

// Resource extraction is needed by every mode.
try
{
    var extracted = Bootstrap.ExtractAll();
    if (extracted.Count > 0)
    {
        Console.WriteLine($">> extracted {extracted.Count} embedded resource(s) to:");
        foreach (var p in extracted) Console.WriteLine($"     {p}");
    }
}
catch (Exception ex)
{
    Console.Error.WriteLine($"FATAL: bootstrap failed: {ex.Message}");
    return 2;
}

if (args.Contains("--extract-only"))
{
    Console.WriteLine(">> bootstrap complete; --extract-only requested, exiting.");
    return 0;
}

// --probe <ip> <user> <pass>  — Phase 4 smoke test:
//   1. probe basicdeviceinfo
//   2. list installed apps
//   3. ensure axperf is at the bundled version (install / upgrade if not)
//   4. add device to the registry; verify password roundtrips through DPAPI
if (args.Length >= 4 && args[0] == "--probe")
{
    var ip   = args[1];
    var user = args[2];
    var pass = args[3];

    var registry = new Axperf.Server.Devices.DeviceRegistry();
    using var vapix = new Axperf.Server.Vapix.VapixClient("https", ip, user, pass);

    Console.WriteLine($">> probing {ip} as {user}...");
    var info = await vapix.GetDeviceInfoAsync();
    Console.WriteLine($"   model      = {info.ProductFullName}");
    Console.WriteLine($"   soc        = {info.Soc}");
    Console.WriteLine($"   arch       = {info.Architecture}");
    Console.WriteLine($"   firmware   = {info.FirmwareVersion}");
    Console.WriteLine($"   serial     = {info.SerialNumber}");

    var apps = await vapix.ListApplicationsAsync();
    Console.WriteLine($">> {apps.Count} app(s) currently installed:");
    foreach (var a in apps.OrderBy(a => a.Name))
        Console.WriteLine($"   {a.Name,-20} v{a.Version,-10} {a.Status}");

    Console.WriteLine();
    Console.WriteLine($">> ensuring axperf {Axperf.Server.Acap.AcapInstaller.BundledVersion}...");
    var result = await Axperf.Server.Acap.AcapInstaller.EnsureInstalledAsync(
        vapix, info.Architecture ?? "");
    Console.WriteLine($"   action     = {result.Action}");
    Console.WriteLine($"   previous   = {result.PreviousVersion ?? "(none)"}");
    Console.WriteLine($"   now        = {result.NewVersion}");
    Console.WriteLine($"   notes      = {result.Notes}");

    var rec = new Axperf.Server.Devices.DeviceRecord
    {
        Ip            = ip,
        Username      = user,
        FriendlyName  = info.ProductShortName ?? ip,
        Model         = info.ProductFullName,
        Soc           = info.Soc,
        Arch          = info.Architecture,
        AxisOs        = info.FirmwareVersion,
        Serial        = info.SerialNumber,
        Scheme        = "https",
        LastSeenUtc   = DateTime.UtcNow,
    };
    registry.Upsert(rec, plainPassword: pass);

    var stored = registry.Get(rec.Id);
    var roundtrip = stored is null ? "(missing)" : registry.GetPassword(stored);
    var match = roundtrip == pass ? "OK" : "MISMATCH";
    Console.WriteLine();
    Console.WriteLine($">> registry: id={rec.Id}");
    Console.WriteLine($"   password roundtrip: {match}");
    Console.WriteLine($"   stored at: {AppPaths.DevicesJson}");
    return 0;
}

// --run-saved <schedule-id>  — invoked by Windows Task Scheduler.
if (args.Length >= 2 && args[0] == "--run-saved")
{
    return await Axperf.Server.Cli.RunSavedRunner.RunAsync(args[1]);
}

// v0-compatible CLI: --camera / --password / --profile / --out
if (Axperf.Server.Cli.CliEntry.Matches(args))
{
    return await Axperf.Server.Cli.CliEntry.RunAsync(args);
}

// --run <device-id> <profile>  — Phase 5 smoke test:
//   load registered device, run a profile, write history.
if (args.Length >= 3 && args[0] == "--run")
{
    var deviceId  = args[1];
    var profileId = args[2];

    var registry = new Axperf.Server.Devices.DeviceRegistry();
    var device   = registry.Get(deviceId);
    if (device is null)
    {
        Console.Error.WriteLine($"unknown device id: {deviceId}");
        Console.Error.WriteLine("registered devices:");
        foreach (var d in registry.All()) Console.Error.WriteLine($"  {d.Id}  {d.FriendlyName}  {d.Ip}");
        return 3;
    }

    var profile = Axperf.Server.Profiles.BuiltinProfiles.ById(profileId);
    if (profile is null)
    {
        Console.Error.WriteLine($"unknown profile: {profileId}");
        Console.Error.WriteLine("available: quick | standard | thorough");
        return 4;
    }

    var history = new Axperf.Server.History.RunHistoryStore();
    var runner  = new Axperf.Server.Profiles.ProfileRunner(registry, history);

    var progress = new Progress<string>(s => Console.WriteLine($"[axperf] {s}"));
    var record = await runner.RunAsync(device, profile, progress: progress);

    Console.WriteLine();
    Console.WriteLine($">> {record.Legs.Count} leg(s), {record.Errors.Count} error(s)");
    foreach (var (name, sum) in record.Summary)
    {
        var bps = sum?["bits_per_sec"]?.GetValue<double?>();
        var bpsStr = bps is null ? "?" : $"{bps.Value / 1e6:N2} Mbps";
        Console.WriteLine($"   {name,-22} {bpsStr}");
    }
    return record.Errors.Count == 0 ? 0 : 2;
}

// No args (or only --port <n> / --no-browser) → start the local web UI.
{
    var port       = Axperf.Server.Web.WebApp.DefaultPort;
    var openBrowser = true;
    for (var i = 0; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "--port":       port = int.Parse(args[++i]); break;
            case "--no-browser": openBrowser = false; break;
            default:
                Console.Error.WriteLine($"unknown arg: {args[i]}");
                Console.Error.WriteLine("usage: axperf-server.exe");
                Console.Error.WriteLine("         [--version | --extract-only | --no-browser | --port <n>");
                Console.Error.WriteLine("          | --probe <ip> <user> <pass>");
                Console.Error.WriteLine("          | --run <device-id> <profile>]");
                return 1;
        }
    }
    await Axperf.Server.Web.WebApp.RunAsync(port, openBrowser);
    return 0;
}
Console.WriteLine($"iperf3.exe   : {AppPaths.Iperf3Exe} (exists={File.Exists(AppPaths.Iperf3Exe)})");
Console.WriteLine($"eap aarch64  : {AppPaths.EapForArch("aarch64")} (exists={File.Exists(AppPaths.EapForArch("aarch64"))})");
Console.WriteLine($"eap armv7hf  : {AppPaths.EapForArch("armv7hf")} (exists={File.Exists(AppPaths.EapForArch("armv7hf"))})");

return 0;

internal static class ThisAssembly
{
    public static string Version =>
        typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
}
