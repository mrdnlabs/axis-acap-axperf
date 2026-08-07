namespace Axperf.Server.Acap;

/// <summary>
/// Map a device's reported architecture to the bundled .eap path.
///
/// We bundle two architectures (aarch64, armv7hf).  Devices report values
/// like "aarch64" or "armv7hf" directly via basicdeviceinfo's
/// <c>Architecture</c> field, so the mapping is a straight lookup.
/// </summary>
public static class EapPicker
{
    public static string? PathFor(string? deviceArch)
    {
        if (string.IsNullOrWhiteSpace(deviceArch)) return null;
        var arch = deviceArch.ToLowerInvariant();
        var path = AppPaths.EapForArch(arch);
        return File.Exists(path) ? path : null;
    }

    public static IEnumerable<string> AvailableArchitectures()
    {
        if (!Directory.Exists(AppPaths.EapDir)) yield break;
        foreach (var f in Directory.EnumerateFiles(AppPaths.EapDir, "axperf_*.eap"))
        {
            var name = Path.GetFileNameWithoutExtension(f); // axperf_aarch64
            var underscore = name.IndexOf('_');
            if (underscore < 0) continue;
            yield return name.Substring(underscore + 1);
        }
    }
}
