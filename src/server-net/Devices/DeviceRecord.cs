namespace Axperf.Server.Devices;

/// <summary>
/// Persistent registry entry for a single Axis device.
///
/// The <see cref="EncryptedPassword"/> field is a DPAPI-encrypted base64
/// string; never expose the plaintext via API responses.
/// </summary>
public sealed class DeviceRecord
{
    public DeviceRecord Snapshot() => (DeviceRecord)MemberwiseClone();
    /// <summary>Stable opaque id (used for paths under history\, schedules, etc).</summary>
    public string Id { get; set; } = "";

    public string FriendlyName    { get; set; } = "";
    public string Ip              { get; set; } = "";
    public string Username        { get; set; } = "root";
    public string EncryptedPassword { get; set; } = "";

    /// <summary>"http" or "https".  Q3538 on AXIS OS 12.9 is HTTPS-only.</summary>
    public string Scheme { get; set; } = "https";
    public int? ManagementPort {get;set;}

    /// <summary>Trust the device's TLS cert even if self-signed.</summary>
    public bool TrustSelfSignedCert { get; set; } = true;

    // Probed on register / refresh; informational.
    public string? Model     { get; set; }
    public string? Soc       { get; set; }
    public string? Arch      { get; set; }
    public string? AxisOs    { get; set; }
    public string? Serial    { get; set; }

    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? LastSeenUtc { get; set; }
    public string? LastError { get; set; }
}
