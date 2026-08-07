namespace Axperf.Server.Profiles;

/// <summary>
/// Three preset profiles.
///
///   Quick    (~30 s)  : TCP forward + TCP reverse, 10 s each.
///   Standard (~3 min) : Single + parallel TCP both directions, UDP at the
///                       configured production bitrate.
///   Thorough (~8 min) : Standard + UDP reverse + UDP at 1.5x bitrate +
///                       sustained 60 s TCP forward.
///
/// The default UDP bitrate parameter ("8M") is exposed so the user can pass
/// a different value through Settings.
/// </summary>
public static class BuiltinProfiles
{
    public static TestProfile Quick(string udpBitrate = "8M") => new()
    {
        Id = "quick",
        Name = "Quick",
        Description = "TCP forward + reverse, 10 s each. ~30 s total.",
        Legs = new[]
        {
            new ProfileLeg { Name = "tcp_forward", Kind = LegKind.Tcp, DurationS = 10 },
            new ProfileLeg { Name = "tcp_reverse", Kind = LegKind.Tcp, DurationS = 10, Reverse = true },
        }
    };

    public static TestProfile Standard(string udpBitrate = "8M") => new()
    {
        Id = "standard",
        Name = "Standard",
        Description = "TCP fwd/rev (single + 4-parallel) + UDP at production bitrate. ~3 min.",
        Legs = new[]
        {
            new ProfileLeg { Name = "tcp_forward",      Kind = LegKind.Tcp, DurationS = 20 },
            new ProfileLeg { Name = "tcp_reverse",      Kind = LegKind.Tcp, DurationS = 20, Reverse = true },
            new ProfileLeg { Name = "tcp_forward_p4",   Kind = LegKind.Tcp, DurationS = 20, Parallel = 4 },
            new ProfileLeg { Name = "tcp_reverse_p4",   Kind = LegKind.Tcp, DurationS = 20, Parallel = 4, Reverse = true },
            new ProfileLeg { Name = $"udp_{udpBitrate}",Kind = LegKind.Udp, DurationS = 30, Bitrate = udpBitrate },
        }
    };

    public static TestProfile Thorough(string udpBitrate = "8M")
    {
        var bumped = BumpBitrate(udpBitrate, 1.5);
        return new()
        {
            Id = "thorough",
            Name = "Thorough",
            Description = "Standard + UDP reverse + UDP at 1.5x + 60 s sustained TCP. ~8 min.",
            Legs = new[]
            {
                new ProfileLeg { Name = "tcp_forward",        Kind = LegKind.Tcp, DurationS = 30 },
                new ProfileLeg { Name = "tcp_reverse",        Kind = LegKind.Tcp, DurationS = 30, Reverse = true },
                new ProfileLeg { Name = "tcp_forward_p4",     Kind = LegKind.Tcp, DurationS = 30, Parallel = 4 },
                new ProfileLeg { Name = "tcp_reverse_p4",     Kind = LegKind.Tcp, DurationS = 30, Parallel = 4, Reverse = true },
                new ProfileLeg { Name = $"udp_{udpBitrate}",  Kind = LegKind.Udp, DurationS = 30, Bitrate = udpBitrate },
                new ProfileLeg { Name = $"udp_{udpBitrate}_R",Kind = LegKind.Udp, DurationS = 30, Bitrate = udpBitrate, Reverse = true },
                new ProfileLeg { Name = $"udp_{bumped}",      Kind = LegKind.Udp, DurationS = 30, Bitrate = bumped },
                new ProfileLeg { Name = "tcp_forward_60s",    Kind = LegKind.Tcp, DurationS = 60 },
            }
        };
    }

    public static IReadOnlyList<TestProfile> All(string udpBitrate = "8M") =>
        new[] { Quick(udpBitrate), Standard(udpBitrate), Thorough(udpBitrate) };

    public static TestProfile? ById(string id, string udpBitrate = "8M") =>
        All(udpBitrate).FirstOrDefault(p =>
            string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>"8M" → "12M" at 1.5x; preserve the suffix.</summary>
    public static string BumpBitrate(string b, double factor)
    {
        if (string.IsNullOrEmpty(b)) return b;
        var i = 0;
        while (i < b.Length && (char.IsDigit(b[i]) || b[i] == '.')) i++;
        if (i == 0) return b;
        var num = double.Parse(b[..i], System.Globalization.CultureInfo.InvariantCulture);
        var suffix = b[i..];
        return $"{num * factor:0.##}{suffix}";
    }
}
