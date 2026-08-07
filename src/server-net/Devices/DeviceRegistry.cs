using System.Collections.Concurrent;
using System.Runtime.Versioning;
using System.Text.Json;

namespace Axperf.Server.Devices;

/// <summary>
/// JSON-file-backed CRUD store for <see cref="DeviceRecord"/>.
///
/// Stored at <see cref="AppPaths.DevicesJson"/>.  In-memory cache is the source
/// of truth during a process lifetime; writes go to disk via an atomic
/// temp-file-then-rename to avoid torn writes if the process crashes mid-save.
///
/// Concurrency: registrations and lookups can race during a multi-tab UI.  We
/// guard with a single lock; throughput is not a concern (operations are
/// rare and small).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DeviceRegistry
{
    private readonly object _gate = new();
    private readonly ConcurrentDictionary<string, DeviceRecord> _byId = new();
    private static readonly JsonSerializerOptions s_json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    public DeviceRegistry()
    {
        LoadFromDisk();
    }

    public IReadOnlyList<DeviceRecord> All() =>
        _byId.Values.OrderBy(d => d.FriendlyName, StringComparer.OrdinalIgnoreCase).ToList();

    public DeviceRecord? Get(string id) =>
        _byId.TryGetValue(id, out var r) ? r : null;

    /// <summary>
    /// Add or replace a device.  Encrypts <paramref name="plainPassword"/> with
    /// DPAPI before persisting.  Generates a stable id from IP if missing.
    /// </summary>
    public DeviceRecord Upsert(DeviceRecord rec, string? plainPassword = null)
    {
        if (string.IsNullOrWhiteSpace(rec.Ip))
            throw new ArgumentException("ip required", nameof(rec));
        if (string.IsNullOrWhiteSpace(rec.Id))
            rec.Id = MakeIdFromIp(rec.Ip);
        if (string.IsNullOrWhiteSpace(rec.FriendlyName))
            rec.FriendlyName = rec.Ip;
        if (plainPassword is not null)
            rec.EncryptedPassword = DpapiSecret.Protect(plainPassword);

        _byId[rec.Id] = rec;
        Save();
        return rec;
    }

    public bool Remove(string id)
    {
        var ok = _byId.TryRemove(id, out _);
        if (ok) Save();
        return ok;
    }

    /// <summary>Decrypt the password for a given device. Caller must not log it.</summary>
    public string GetPassword(DeviceRecord rec) =>
        string.IsNullOrEmpty(rec.EncryptedPassword)
            ? string.Empty
            : DpapiSecret.Unprotect(rec.EncryptedPassword);

    private static string MakeIdFromIp(string ip) =>
        ip.Replace('.', '-').Replace(':', '-');

    private void LoadFromDisk()
    {
        var path = AppPaths.DevicesJson;
        if (!File.Exists(path)) return;
        try
        {
            var json = File.ReadAllText(path);
            var arr = JsonSerializer.Deserialize<DeviceRecord[]>(json, s_json);
            if (arr is null) return;
            _byId.Clear();
            foreach (var rec in arr) _byId[rec.Id] = rec;
        }
        catch (Exception ex)
        {
            // Corrupt file: rename it aside and start fresh.
            var bad = path + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss");
            try { File.Move(path, bad); } catch { /* ignored */ }
            Console.Error.WriteLine($"WARN: devices.json corrupt ({ex.Message}); moved to {bad}");
        }
    }

    private void Save()
    {
        lock (_gate)
        {
            AppPaths.EnsureCreated();
            var path = AppPaths.DevicesJson;
            var tmp  = path + ".tmp";
            var arr  = _byId.Values.OrderBy(d => d.Id).ToArray();
            File.WriteAllText(tmp, JsonSerializer.Serialize(arr, s_json));
            // Atomic replace (Move with overwrite).
            if (File.Exists(path)) File.Replace(tmp, path, path + ".bak");
            else File.Move(tmp, path);
        }
    }
}
