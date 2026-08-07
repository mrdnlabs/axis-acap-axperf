using System.Runtime.Versioning;
using Axperf.Server.Settings;

namespace Axperf.Server.Profiles;

/// <summary>
/// Single lookup point for any profile reference (built-in id, custom id) into
/// a runtime <see cref="TestProfile"/>.  Honours <see cref="AppSettings"/>
/// for the UDP bitrate so changing it in Settings re-flows through every
/// profile that has a UDP leg.
///
/// Rule precedence:
///   1. Custom profile by id (verbatim).
///   2. Built-in profile by id, instantiated with the settings' default UDP bitrate.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ProfileResolver
{
    private readonly SettingsStore _settings;
    private readonly CustomProfilesStore _custom;

    public ProfileResolver(SettingsStore settings, CustomProfilesStore custom)
    {
        _settings = settings;
        _custom = custom;
    }

    /// <summary>
    /// Look up a profile by id.  Returns null if the id is unknown.
    /// </summary>
    public TestProfile? Resolve(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;

        var custom = _custom.Get(id);
        if (custom is not null) return CustomProfilesStore.ToTestProfile(custom);

        return BuiltinProfiles.ById(id, _settings.Current.DefaultUdpBitrate);
    }

    /// <summary>Returns built-ins (instantiated with current settings) + customs.</summary>
    public IReadOnlyList<(TestProfile Profile, bool IsCustom)> All()
    {
        var bitrate = _settings.Current.DefaultUdpBitrate;
        var list = BuiltinProfiles.All(bitrate)
            .Select(p => (Profile: p, IsCustom: false))
            .ToList();
        foreach (var c in _custom.All())
            list.Add((CustomProfilesStore.ToTestProfile(c), true));
        return list;
    }
}
