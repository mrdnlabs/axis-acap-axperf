using System.Text.Json;
using System.Text.RegularExpressions;

namespace Axperf.Server.Storage;

public static partial class SafeStorage
{
    [GeneratedRegex("^[A-Za-z0-9_-]{1,160}$", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();
    public static bool IsId(string? id) => id is not null && IdPattern().IsMatch(id);
    public static string DeviceDirectory(string id)
    {
        if (!IsId(id)) throw new ArgumentException("Invalid device identifier");
        return ContainedPath(AppPaths.HistoryRoot, id);
    }
    public static string ContainedPath(string root, string leaf)
    {
        if (string.IsNullOrWhiteSpace(leaf) || leaf.Contains('/') || leaf.Contains('\\') || Path.IsPathRooted(leaf) || leaf is "." or "..")
            throw new ArgumentException("Invalid file name");
        var prefix = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(Path.Combine(prefix, leaf));
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Path escapes storage root");
        return path;
    }
    public static async Task AtomicWriteAsync(string path, string contents, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { await File.WriteAllTextAsync(temp, contents, ct); File.Move(temp, path, true); }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    public static void AtomicWrite(string path, string contents) => AtomicWriteAsync(path, contents).GetAwaiter().GetResult();
    public static FileStream Acquire(string name, TimeSpan? timeout = null)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length>512 || name.Any(c=>char.IsControl(c) || c is '/' or '\\')) throw new ArgumentException("Invalid lock name");
        var key=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(name)));
        var dir = Path.Combine(AppPaths.Roaming, "locks"); Directory.CreateDirectory(dir);
        var until = System.Diagnostics.Stopwatch.StartNew();
        do {
            try { return new FileStream(Path.Combine(dir, key + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (until.Elapsed < (timeout ?? TimeSpan.Zero)) { Thread.Sleep(25); }
        } while (until.Elapsed < (timeout ?? TimeSpan.Zero));
        throw new IOException("Resource is busy");
    }
}
