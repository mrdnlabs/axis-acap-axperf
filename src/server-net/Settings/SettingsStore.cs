using System.Runtime.Versioning;
using System.Text.Json;

namespace Axperf.Server.Settings;

/// <summary>
/// Read/write persistence for <see cref="AppSettings"/>.  Mirrors the pattern
/// used by <see cref="Devices.DeviceRegistry"/>: in-memory cache backed by
/// an atomic temp-file-then-rename JSON write.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class SettingsStore
{
    private readonly object _gate = new();
    private AppSettings _current = new();
    private static readonly JsonSerializerOptions s_json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    public SettingsStore()
    {
        Load();
    }

    public AppSettings Current
    {
        get { lock (_gate) return _current; }
    }

    public AppSettings Save(AppSettings updated)
    {
        lock (_gate)
        {
            // Validate / normalize.
            if (updated.DefaultIperfPort < 1024 || updated.DefaultIperfPort > 65535)
                throw new ArgumentException("default_iperf_port must be 1024..65535");
            if (string.IsNullOrWhiteSpace(updated.DefaultUdpBitrate))
                updated.DefaultUdpBitrate = "8M";
            updated.DefaultUdpBitrate = Axperf.Server.Profiles.Bitrate.Validate(updated.DefaultUdpBitrate);
            if (string.IsNullOrWhiteSpace(updated.DefaultProfileId))
                updated.DefaultProfileId = "quick";
            updated.DefaultProfileId = updated.DefaultProfileId.Trim().ToLowerInvariant();
            if (updated.DefaultProfileId is not ("quick" or "standard" or "thorough"))
                throw new ArgumentException("default_profile_id must be quick|standard|thorough");
            if (updated.DefaultOutputDir is not null)
            {
                updated.DefaultOutputDir = updated.DefaultOutputDir.Trim();
                if (updated.DefaultOutputDir.Length == 0) updated.DefaultOutputDir = null;
            }

            AppPaths.EnsureCreated();
            var path = AppPaths.SettingsJson;
            using var disk=Axperf.Server.Storage.SafeStorage.Acquire("settings",TimeSpan.FromSeconds(5));
            Axperf.Server.Storage.SafeStorage.AtomicWrite(path,JsonSerializer.Serialize(updated,s_json));

            _current = updated;
            return _current;
        }
    }

    private void Load()
    {
        var path = AppPaths.SettingsJson;
        if (!File.Exists(path)) return;
        try
        {
            var json = File.ReadAllText(path);
            var parsed = JsonSerializer.Deserialize<AppSettings>(json, s_json);
            if (parsed is not null) { parsed.DefaultUdpBitrate=Axperf.Server.Profiles.Bitrate.Validate(parsed.DefaultUdpBitrate); _current=parsed; }
        }
        catch
        {
            // Corrupt file: leave defaults in place; rename aside so user can inspect.
            var bad = path + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss");
            try { File.Move(path, bad); } catch { /* swallow */ }
        }
    }
}
