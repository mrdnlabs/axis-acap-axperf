using System.Diagnostics;
using System.Text;
using System.Text.Json;
namespace Axperf.Server.Iperf;

public static class Iperf3Runner
{
    public static async Task<Iperf3Result> RunAsync(string path, IReadOnlyList<string> args,
        CancellationToken ct = default, TimeSpan? timeout = null)
    {
        if (!File.Exists(path)) throw new FileNotFoundException(path);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout ?? TimeSpan.FromMinutes(11));
        var psi = new ProcessStartInfo(path) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var proc = new Process { StartInfo = psi };
        proc.Start();
        using var readers = new CancellationTokenSource();
        var stdout = ReadBoundedAsync(proc.StandardOutput, 8 * 1024 * 1024,readers.Token);
        var stderr = ReadBoundedAsync(proc.StandardError, 64 * 1024,readers.Token);
        try { await proc.WaitForExitAsync(deadline.Token); await Task.WhenAll(stdout,stderr).WaitAsync(deadline.Token); }
        catch (OperationCanceledException)
        {
            try { if (!proc.HasExited) proc.Kill(true); } catch (InvalidOperationException) { }
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await proc.WaitForExitAsync(cleanup.Token); await Task.WhenAll(stdout, stderr).WaitAsync(cleanup.Token); }
            catch (OperationCanceledException) {readers.Cancel();try{await Task.WhenAll(stdout,stderr);}catch(OperationCanceledException){} }
            if (ct.IsCancellationRequested) throw;
            throw new TimeoutException("iperf client deadline exceeded");
        }
        var output = await stdout; var errors = await stderr;
        return new Iperf3Result(proc.ExitCode, output.Text, errors.Text, args.ToArray(), output.Truncated);
    }
    private static async Task<(string Text, bool Truncated)> ReadBoundedAsync(StreamReader stream, int cap,CancellationToken ct)
    {
        var result = new StringBuilder(); var buf = new char[8192]; bool truncated = false;
        int n;
        while ((n = await stream.ReadAsync(buf.AsMemory(),ct)) > 0)
        {
            var take = Math.Min(n, cap - result.Length); result.Append(buf, 0, take);
            if (take < n) truncated = true;
        }
        return (result.ToString(), truncated);
    }
}
public sealed record Iperf3Result(int ExitCode, string Stdout, string Stderr, string[] Argv, bool OutputTruncated = false)
{
    public JsonElement? AsJson()
    {
        if (OutputTruncated) return null;
        try { using var doc = JsonDocument.Parse(Stdout); return doc.RootElement.Clone(); }
        catch (JsonException) { return null; }
    }
}
