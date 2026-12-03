using System.Reflection;
using System.Security.Cryptography;

namespace Axperf.Server;

/// <summary>
/// Extract embedded resources (iperf3.exe, cygwin1.dll, the bundled .eap files)
/// to predictable filesystem paths under %LOCALAPPDATA%\axperf\ on first launch.
///
/// Idempotent: SHA-256-gated.  If a target file already has the right hash,
/// extraction is skipped.  This keeps startup fast and means an antivirus
/// quarantine of an old extracted file won't be silently re-created.
/// </summary>
public static class Bootstrap
{
    private static readonly Assembly Asm = typeof(Bootstrap).Assembly;

    /// <summary>
    /// Extract everything we know about.  Call once at startup, before
    /// anything tries to spawn iperf3 or read an .eap.
    /// </summary>
    public static IReadOnlyList<string> ExtractAll()
    {
        AppPaths.EnsureCreated();
        using var extraction = Storage.SafeStorage.Acquire("bootstrap",TimeSpan.FromSeconds(30));
        var extracted = new List<string>();

        // Map of "logical suffix" → destination path.  Resource names from
        // %(RecursiveDir) on Windows can use either / or \; we match by the
        // tail of the path, separator-insensitive.
        var wantedFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["iperf3-win/iperf3.exe"]  = AppPaths.Iperf3Exe,
            ["iperf3-win/cygwin1.dll"] = AppPaths.Cygwin1Dll,
        };

        foreach (var (suffix, dest) in wantedFiles)
        {
            var resourceName = FindBySuffix(suffix)
                ?? throw new InvalidOperationException(
                    $"embedded resource missing: {suffix}");
            ExtractByLogicalName(resourceName, dest, extracted);
        }

        // Walk all resources whose normalized path is under "eap/" and extract each.
        foreach (var name in Asm.GetManifestResourceNames())
        {
            var norm = name.Replace('\\', '/');
            const string marker = "/eap/";
            var idx = norm.IndexOf(marker, StringComparison.Ordinal);
            if (idx < 0) continue;

            var leaf = norm.Substring(idx + marker.Length);   // axperf_0.3.1_aarch64.eap
            string arch = ExtractArch(leaf);
            var dest = AppPaths.EapForArch(arch);
            ExtractByLogicalName(name, dest, extracted);
        }

        return extracted;
    }

    /// <summary>
    /// Find a manifest resource by path suffix, treating / and \ as equivalent.
    /// Returns the actual manifest name (verbatim) or null.
    /// </summary>
    private static string? FindBySuffix(string suffix)
    {
        var s = suffix.Replace('\\', '/');
        return Asm.GetManifestResourceNames()
            .FirstOrDefault(n => n.Replace('\\', '/')
                                  .EndsWith(s, StringComparison.OrdinalIgnoreCase));
    }

    private static string ExtractArch(string leaf)
    {
        // leaf: axperf_<version>_<arch>.eap → take token before .eap
        var stem = Path.GetFileNameWithoutExtension(leaf); // axperf_0.3.1_aarch64
        var idx = stem.LastIndexOf('_');
        return idx < 0 ? "unknown" : stem.Substring(idx + 1);
    }

    private static void ExtractByLogicalName(string logicalName, string destPath,
                                              List<string> log)
    {
        using var src = Asm.GetManifestResourceStream(logicalName)
            ?? throw new InvalidOperationException(
                $"embedded resource missing: {logicalName}");

        // Compute hashes; only write if the destination is missing or differs.
        byte[] expectedHash;
        byte[] resourceBytes;
        using (var ms = new MemoryStream())
        {
            src.CopyTo(ms);
            resourceBytes = ms.ToArray();
            expectedHash = SHA256.HashData(resourceBytes);
        }

        if (File.Exists(destPath))
        {
            var existing = SHA256.HashData(File.ReadAllBytes(destPath));
            if (existing.AsSpan().SequenceEqual(expectedHash))
                return; // already current
        }

        var dir = Path.GetDirectoryName(destPath)!;
        Directory.CreateDirectory(dir);
        var temp=destPath+"."+Guid.NewGuid().ToString("N")+".tmp";
        try {File.WriteAllBytes(temp,resourceBytes);File.Move(temp,destPath,true);}
        finally {if(File.Exists(temp)) File.Delete(temp);}
        log.Add(destPath);
    }
}
