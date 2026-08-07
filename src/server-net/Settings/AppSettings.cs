using System.Text.Json.Serialization;

namespace Axperf.Server.Settings;

/// <summary>
/// Persisted app-wide defaults.  Editable via <c>GET/PUT /api/settings</c>
/// from the Settings page; stored at <c>%APPDATA%\axperf\settings.json</c>.
///
/// All fields nullable / have a default so a missing settings.json yields a
/// sensible config without manual setup.
/// </summary>
public sealed class AppSettings
{
    /// <summary>iperf3 server port the camera-side ACAP listens on.</summary>
    [JsonPropertyName("default_iperf_port")]
    public int DefaultIperfPort { get; set; } = 5201;

    /// <summary>UDP bitrate fed to <c>iperf3 -u -b</c> for the UDP leg in profiles.</summary>
    [JsonPropertyName("default_udp_bitrate")]
    public string DefaultUdpBitrate { get; set; } = "8M";

    /// <summary>"quick" | "standard" | "thorough" — preselected in the dashboard.</summary>
    [JsonPropertyName("default_profile_id")]
    public string DefaultProfileId { get; set; } = "quick";

    /// <summary>Where CLI runs drop their JSON+MD reports when --out is omitted.</summary>
    [JsonPropertyName("default_output_dir")]
    public string? DefaultOutputDir { get; set; }

    /// <summary>
    /// Default value for the per-device "Trust self-signed cert" flag in the
    /// Add Camera modal.  Stored separately on each device after registration
    /// so a global flip doesn't retroactively change persisted records.
    /// </summary>
    [JsonPropertyName("trust_all_device_certs")]
    public bool TrustAllDeviceCerts { get; set; } = true;
}
