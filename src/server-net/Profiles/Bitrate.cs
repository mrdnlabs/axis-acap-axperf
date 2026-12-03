using System.Globalization;
using System.Text.RegularExpressions;
namespace Axperf.Server.Profiles;

public static partial class Bitrate
{
    [GeneratedRegex("^([0-9]+(?:\\.[0-9]+)?)([KMGT]?)$", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
    public static string Validate(string value)
    {
        value = value.Trim().ToUpperInvariant(); var m = Pattern().Match(value);
        if (!m.Success || !double.TryParse(m.Groups[1].Value, CultureInfo.InvariantCulture, out var number)) throw new ArgumentException("Bitrate must be a positive number, optionally followed by K, M or G");
        var factor = m.Groups[2].Value switch { "K" => 1e3, "M" => 1e6, "G" => 1e9, "T" => 1e12, _ => 1 };
        if (number * factor < 1000 || number * factor > 1e9) throw new ArgumentException("Bitrate must be 1 Kbit/s through 1 Gbit/s");
        return value;
    }
    public static string Scale(string value, double factor)
    {
        var m = Pattern().Match(Validate(value));
        var scaled = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * factor;
        var unit = m.Groups[2].Value switch { "K" => 1e3, "M" => 1e6, "G" => 1e9, "T" => 1e12, _ => 1 };
        scaled = Math.Min(scaled, 1e9 / unit);
        return Validate(scaled.ToString("0.###", CultureInfo.InvariantCulture) + m.Groups[2].Value);
    }
}
