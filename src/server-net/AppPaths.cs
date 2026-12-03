namespace Axperf.Server;

/// <summary>
/// Centralized path helper.  All on-disk state lives under predictable folders
/// so the user can find / back up / clear it.
///
///   %APPDATA%\axperf\          — persistent config (devices, schedules, settings, history)
///   %LOCALAPPDATA%\axperf\     — extracted resources (iperf3.exe, .eap files)
/// </summary>
public static class AppPaths
{
    public static string Roaming { get; } =
        Environment.GetEnvironmentVariable("AXPERF_DATA_DIR") ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "axperf");

    public static string Local { get; } =
        Environment.GetEnvironmentVariable("AXPERF_LOCAL_DIR") ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "axperf");

    public static string DevicesJson  => Path.Combine(Roaming, "devices.json");
    public static string SchedulesJson => Path.Combine(Roaming, "schedules.json");
    public static string SettingsJson  => Path.Combine(Roaming, "settings.json");
    public static string HistoryRoot   => Path.Combine(Roaming, "history");

    public static string BinDir       => Path.Combine(Local, "bin");
    public static string EapDir       => Path.Combine(Local, "eap");
    public static string LogDir       => Path.Combine(Local, "log");

    public static string Iperf3Exe    => Path.Combine(BinDir, "iperf3.exe");
    public static string Cygwin1Dll   => Path.Combine(BinDir, "cygwin1.dll");

    public static string EapForArch(string arch) =>
        Path.Combine(EapDir, $"axperf_{arch}.eap");

    /// <summary>Create every directory we use; safe to call repeatedly.</summary>
    public static void EnsureCreated()
    {
        Directory.CreateDirectory(Roaming);
        Directory.CreateDirectory(HistoryRoot);
        Directory.CreateDirectory(Local);
        Directory.CreateDirectory(BinDir);
        Directory.CreateDirectory(EapDir);
        Directory.CreateDirectory(LogDir);
    }
}
