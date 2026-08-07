using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Axperf.Server.Iperf;

/// <summary>
/// Spawn the bundled iperf3.exe as a client.  Captures stdout (the JSON
/// report) and stderr (errors / warnings).  Cancellation kills the child.
/// </summary>
public static class Iperf3Runner
{
    /// <summary>
    /// Run a single iperf3 client invocation.  Returns the captured stdout
    /// and exit code.  The .NET caller is responsible for parsing the JSON.
    /// </summary>
    public static async Task<Iperf3Result> RunAsync(
        string iperf3Path,
        IReadOnlyList<string> args,
        CancellationToken ct = default)
    {
        if (!File.Exists(iperf3Path))
            throw new FileNotFoundException(iperf3Path);

        var psi = new ProcessStartInfo
        {
            FileName               = iperf3Path,
            UseShellExecute        = false,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            CreateNoWindow         = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();

        using var proc = new Process { StartInfo = psi };
        proc.OutputDataReceived += (_, e) => { if (e.Data is not null) stdout.AppendLine(e.Data); };
        proc.ErrorDataReceived  += (_, e) => { if (e.Data is not null) stderr.AppendLine(e.Data); };

        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        try
        {
            await proc.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            throw;
        }

        return new Iperf3Result(
            ExitCode: proc.ExitCode,
            Stdout:   stdout.ToString(),
            Stderr:   stderr.ToString(),
            Argv:     args.ToArray());
    }
}

public sealed record Iperf3Result(int ExitCode, string Stdout, string Stderr, string[] Argv)
{
    /// <summary>Try to parse stdout as JSON; null on failure.</summary>
    public JsonElement? AsJson()
    {
        try
        {
            using var doc = JsonDocument.Parse(Stdout);
            return doc.RootElement.Clone();
        }
        catch
        {
            return null;
        }
    }
}
