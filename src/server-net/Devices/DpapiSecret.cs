using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace Axperf.Server.Devices;

/// <summary>
/// Wrap Windows DPAPI for storing device passwords on disk.
///
/// Uses <see cref="DataProtectionScope.CurrentUser"/> — the encrypted blob can
/// only be decrypted by the same Windows user account on the same machine.
/// This is intentional: a stolen devices.json on its own is useless without
/// the user's Windows credentials and machine.
///
/// Limitations: a profile migration without the master key invalidates the
/// blob. We document this and ask the user to re-add credentials. v2 may opt
/// into machine-scope DPAPI for shared workstations.
/// </summary>
[SupportedOSPlatform("windows")]
public static class DpapiSecret
{
    // Optional entropy mixed into both protect and unprotect calls. Anyone
    // with the same Windows user can still decrypt our blobs (DPAPI is
    // user-scoped), but adding entropy stops accidental cross-app reuse.
    private static readonly byte[] s_entropy = Encoding.UTF8.GetBytes("axperf/v1");

    public static string Protect(string plaintext)
    {
        if (string.IsNullOrEmpty(plaintext)) return string.Empty;
        var pt = Encoding.UTF8.GetBytes(plaintext);
        var ct = ProtectedData.Protect(pt, s_entropy, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(ct);
    }

    public static string Unprotect(string encryptedBase64)
    {
        if (string.IsNullOrEmpty(encryptedBase64)) return string.Empty;
        var ct = Convert.FromBase64String(encryptedBase64);
        var pt = ProtectedData.Unprotect(ct, s_entropy, DataProtectionScope.CurrentUser);
        return Encoding.UTF8.GetString(pt);
    }
}
