using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Axperf.Server.Profiles;

/// <summary>
/// Persistent store for user-defined test profiles.  Same atomic-write
/// pattern as <see cref="Devices.DeviceRegistry"/> and
/// <see cref="Settings.SettingsStore"/>.  Stored at
/// <c>%APPDATA%\axperf\profiles.json</c>.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class CustomProfilesStore
{
    private readonly object _gate = new();
    private List<CustomProfile> _profiles = new();
    private static readonly JsonSerializerOptions s_json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    public CustomProfilesStore() { Load(); }

    public IReadOnlyList<CustomProfile> All()
    {
        lock (_gate) return _profiles.ToList();
    }

    public CustomProfile? Get(string id)
    {
        lock (_gate)
            return _profiles.FirstOrDefault(p =>
                string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    public CustomProfile Upsert(CustomProfile p)
    {
        Validate(p);
        lock (_gate)
        {
            _profiles.RemoveAll(x =>
                string.Equals(x.Id, p.Id, StringComparison.OrdinalIgnoreCase));
            _profiles.Add(p);
            Save();
            return p;
        }
    }

    public bool Remove(string id)
    {
        lock (_gate)
        {
            var n = _profiles.RemoveAll(p =>
                string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
            if (n == 0) return false;
            Save();
            return true;
        }
    }

    /// <summary>Convert a stored CustomProfile to a runtime TestProfile.</summary>
    public static TestProfile ToTestProfile(CustomProfile p) => new()
    {
        Id = p.Id,
        Name = string.IsNullOrWhiteSpace(p.Name) ? p.Id : p.Name,
        Description = p.Description ?? "(custom profile)",
        Legs = p.Legs.Select(l => new ProfileLeg
        {
            Name = string.IsNullOrWhiteSpace(l.Name)
                   ? $"{l.Kind.ToString().ToLowerInvariant()}_{l.DurationS}s"
                   : l.Name,
            Kind = l.Kind,
            DurationS = l.DurationS,
            Parallel = l.Parallel <= 0 ? 1 : l.Parallel,
            Reverse = l.Reverse,
            Bitrate = string.IsNullOrWhiteSpace(l.Bitrate) ? null : l.Bitrate,
        }).ToArray(),
    };

    private static void Validate(CustomProfile p)
    {
        if (string.IsNullOrWhiteSpace(p.Id))
            throw new ArgumentException("id is required");
        if (BuiltinProfiles.ById(p.Id) is not null)
            throw new ArgumentException($"id '{p.Id}' is reserved by a built-in profile");
        if (p.Legs is null || p.Legs.Count == 0)
            throw new ArgumentException("at least one leg is required");
        foreach (var l in p.Legs)
        {
            if (l.DurationS <= 0 || l.DurationS > 600)
                throw new ArgumentException("each leg duration must be 1..600 seconds");
            if (l.Parallel < 1 || l.Parallel > 16)
                throw new ArgumentException("each leg parallel must be 1..16");
        }
    }

    private void Load()
    {
        var path = AppPaths.Roaming + "/profiles.json";
        if (!File.Exists(path)) return;
        try
        {
            var json = File.ReadAllText(path);
            var parsed = JsonSerializer.Deserialize<List<CustomProfile>>(json, s_json);
            if (parsed is not null) _profiles = parsed;
        }
        catch
        {
            var bad = path + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss");
            try { File.Move(path, bad); } catch { /* ignored */ }
        }
    }

    private void Save()
    {
        AppPaths.EnsureCreated();
        var path = AppPaths.Roaming + "/profiles.json";
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_profiles, s_json));
        if (File.Exists(path)) File.Replace(tmp, path, path + ".bak");
        else File.Move(tmp, path);
    }
}

/// <summary>Persisted shape of a user-defined profile.</summary>
public sealed class CustomProfile
{
    [JsonPropertyName("id")]          public string Id          { get; set; } = "";
    [JsonPropertyName("name")]        public string Name        { get; set; } = "";
    [JsonPropertyName("description")] public string? Description { get; set; }
    [JsonPropertyName("legs")]        public List<CustomLeg> Legs { get; set; } = new();
}

public sealed class CustomLeg
{
    [JsonPropertyName("name")]       public string  Name      { get; set; } = "";
    [JsonPropertyName("kind")]       public LegKind Kind      { get; set; } = LegKind.Tcp;
    [JsonPropertyName("duration_s")] public int     DurationS { get; set; } = 10;
    [JsonPropertyName("parallel")]   public int     Parallel  { get; set; } = 1;
    [JsonPropertyName("reverse")]    public bool    Reverse   { get; set; }
    [JsonPropertyName("bitrate")]    public string? Bitrate   { get; set; }
}
