using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Reflection;
namespace Axperf.Server.Monitoring.Screen;

/// <summary>8-bit luminance image, row-major.</summary>
public sealed class GrayImage(int width, int height, byte[] pixels)
{
    public int Width { get; } = width;
    public int Height { get; } = height;
    public byte[] Pixels { get; } = pixels.Length == width * height ? pixels : throw new ArgumentException("pixel count");
    public byte this[int x, int y] => Pixels[y * Width + x];

    public GrayImage Crop(int x, int y, int w, int h)
    {
        if (x < 0 || y < 0 || w <= 0 || h <= 0 || x + w > Width || y + h > Height) throw new ArgumentOutOfRangeException(nameof(w));
        var p = new byte[w * h];
        for (int r = 0; r < h; r++) Buffer.BlockCopy(Pixels, (y + r) * Width + x, p, r * w, w);
        return new(w, h, p);
    }

    /// <summary>Converts BGRA rows (any pitch) to luminance (Rec.601 integer weights).</summary>
    public static GrayImage FromBgra(ReadOnlySpan<byte> bgra, int width, int height, int pitch)
    {
        var p = new byte[width * height];
        for (int y = 0; y < height; y++)
        {
            var row = bgra.Slice(y * pitch, width * 4);
            for (int x = 0; x < width; x++) p[y * width + x] = (byte)((row[x * 4] * 29 + row[x * 4 + 1] * 150 + row[x * 4 + 2] * 77) >> 8);
        }
        return new(width, height, p);
    }

    /// <summary>Binary PGM (P5) reader, used for test fixtures.</summary>
    public static GrayImage ReadPgm(byte[] data)
    {
        int pos = 0;
        string Token()
        {
            while (pos < data.Length && (char.IsWhiteSpace((char)data[pos]) || data[pos] == '#')) { if (data[pos] == '#') while (pos < data.Length && data[pos] != '\n') pos++; else pos++; }
            int s = pos; while (pos < data.Length && !char.IsWhiteSpace((char)data[pos])) pos++;
            return System.Text.Encoding.ASCII.GetString(data, s, pos - s);
        }
        if (Token() != "P5") throw new InvalidDataException("not a binary PGM");
        int w = int.Parse(Token(), CultureInfo.InvariantCulture), h = int.Parse(Token(), CultureInfo.InvariantCulture), max = int.Parse(Token(), CultureInfo.InvariantCulture);
        if (max != 255) throw new InvalidDataException("8-bit PGM only");
        pos++;
        return new(w, h, data.AsSpan(pos, w * h).ToArray());
    }

    /// <summary>Minimal grayscale PNG encoder (for saving unreadable crops as evidence).</summary>
    public byte[] ToPng()
    {
        using var raw = new MemoryStream();
        using (var z = new ZLibStream(raw, CompressionLevel.Fastest, true))
            for (int y = 0; y < Height; y++) { z.WriteByte(0); z.Write(Pixels, y * Width, Width); }
        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13]; BinaryPrimitives.WriteInt32BigEndian(ihdr, Width); BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), Height); ihdr[8] = 8; ihdr[9] = 0;
        Chunk(png, "IHDR", ihdr); Chunk(png, "IDAT", raw.ToArray()); Chunk(png, "IEND", []);
        return png.ToArray();
    }
    private static void Chunk(Stream s, string type, byte[] data)
    {
        Span<byte> len = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(len, data.Length); s.Write(len);
        var t = System.Text.Encoding.ASCII.GetBytes(type); s.Write(t); s.Write(data);
        uint crc = Crc(Crc(0xFFFFFFFF, t), data) ^ 0xFFFFFFFF;
        BinaryPrimitives.WriteUInt32BigEndian(len, crc); s.Write(len);
    }
    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(n => { uint c = (uint)n; for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1; return c; }).ToArray();
    private static uint Crc(uint c, byte[] b) { foreach (var x in b) c = CrcTable[(c ^ x) & 0xFF] ^ (c >> 8); return c; }
}

/// <summary>
/// Reads an Axis text overlay of the form <c>HH:MM:SS.ff</c> (modifier <c>%H:%M:%S.%f</c>, white text on a
/// black box) from a screen crop by glyph segmentation and template matching. General-purpose OCR is not
/// used: Windows OCR ignores digit/time strings. Templates are normalized to a 12x20 grid, so they tolerate
/// different display sizes of the same Axis overlay font.
/// </summary>
public sealed class OverlayReader
{
    public const int NW = 12, NH = 20;
    public int Threshold { get; init; } = 140;
    /// <summary>Worst acceptable per-digit template distance. Small renderings (a ~20 px high overlay in a browser
    /// tile) land around 0.05–0.08 for correct reads; non-overlay text lands well above 0.15.</summary>
    public double LowConfidence { get; init; } = 0.12;
    /// <summary>Each digit's best match must be at most this fraction of the best match of any other digit,
    /// so a loose absolute limit can't accept an ambiguous glyph.</summary>
    public double MaxAmbiguity { get; init; } = 0.6;
    private readonly List<(char Label, float[] V)> templates = new();
    public int TemplateCount => templates.Count;

    public static OverlayReader WithDefaultTemplates()
    {
        var r = new OverlayReader();
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("axperf-glyphs/glyph_templates.csv")
            ?? throw new InvalidOperationException("Embedded glyph templates missing");
        using var reader = new StreamReader(s);
        r.LoadTemplates(reader.ReadToEnd());
        return r;
    }

    public void LoadTemplates(string csv)
    {
        templates.Clear();
        foreach (var line in csv.Split('\n'))
        {
            var t = line.Trim(); if (t.Length < 3) continue;
            var p = t.Split(',');
            if (p.Length != NW * NH + 1 || p[0].Length != 1 || !char.IsAsciiDigit(p[0][0])) throw new InvalidDataException("Bad glyph template row");
            templates.Add((p[0][0], p.Skip(1).Select(v => float.Parse(v, CultureInfo.InvariantCulture)).ToArray()));
        }
        if (templates.Select(t => t.Label).Distinct().Count() != 10) throw new InvalidDataException("Templates must cover digits 0-9");
    }

    public sealed record Glyph(int X, int W, int Y, int H, float[] V);

    /// <summary>Column-projection segmentation of bright glyph pixels. Rows containing a bright run longer than
    /// the crop height (another window's edge, a progress bar) are ignored: no glyph stroke is that long.</summary>
    public List<Glyph> Segment(GrayImage img)
    {
        int w = img.Width, h = img.Height; var l = (byte[])img.Pixels.Clone();
        for (int y = 0; y < h; y++)
        {
            int run = 0, maxRun = 0;
            for (int x = 0; x < w; x++) { if (l[y * w + x] >= Threshold) { if (++run > maxRun) maxRun = run; } else run = 0; }
            if (maxRun > h) Array.Clear(l, y * w, w);
        }
        var col = new int[w];
        for (int x = 0; x < w; x++) for (int y = 0; y < h; y++) if (l[y * w + x] >= Threshold) col[x]++;
        var res = new List<Glyph>(); int xs = -1;
        for (int x = 0; x <= w; x++)
        {
            bool on = x < w && col[x] > 0;
            if (on && xs < 0) xs = x;
            if (!on && xs >= 0)
            {
                int xe = x - 1, ys = h, ye = -1;
                for (int yy = 0; yy < h; yy++) for (int xx = xs; xx <= xe; xx++) if (l[yy * w + xx] >= Threshold) { if (yy < ys) ys = yy; if (yy > ye) ye = yy; }
                if (ye >= ys) res.Add(new(xs, xe - xs + 1, ys, ye - ys + 1, Normalize(l, w, xs, ys, xe - xs + 1, ye - ys + 1)));
                xs = -1;
            }
        }
        return res;
    }

    private static float[] Normalize(byte[] l, int w, int x0, int y0, int gw, int gh)
    {
        var v = new float[NW * NH];
        for (int ny = 0; ny < NH; ny++)
            for (int nx = 0; nx < NW; nx++)
            {
                int sx0 = x0 + nx * gw / NW, sx1 = Math.Max(sx0 + 1, x0 + (nx + 1) * gw / NW);
                int sy0 = y0 + ny * gh / NH, sy1 = Math.Max(sy0 + 1, y0 + (ny + 1) * gh / NH);
                float s = 0; int n = 0;
                for (int yy = sy0; yy < sy1; yy++) for (int xx = sx0; xx < sx1; xx++) { s += l[yy * w + xx]; n++; }
                v[ny * NW + nx] = s / (n * 255f);
            }
        return v;
    }

    private static float Dist(float[] a, float[] b) { float s = 0; for (int i = 0; i < a.Length; i++) { var d = a[i] - b[i]; s += d * d; } return s / a.Length; }

    private char Classify(float[] v, out float best, out float otherBest)
    {
        // best distance per digit label (several templates per digit)
        Span<float> perLabel = stackalloc float[10]; perLabel.Fill(float.MaxValue);
        foreach (var (label, t) in templates) { var d = Dist(v, t); var i = label - '0'; if (d < perLabel[i]) perLabel[i] = d; }
        int bi = 0; for (int i = 1; i < 10; i++) if (perLabel[i] < perLabel[bi]) bi = i;
        best = perLabel[bi]; otherBest = float.MaxValue;
        for (int i = 0; i < 10; i++) if (i != bi && perLabel[i] < otherBest) otherBest = perLabel[i];
        return (char)('0' + bi);
    }

    /// <summary>Reads "HH:MM:SS.ff". Null when the layout doesn't match. Worst = worst per-digit distance (lower is better).</summary>
    public string? Read(GrayImage crop, out double worst)
    {
        worst = 0;
        var gs = Segment(crop);
        if (gs.Count != 11) return null;
        // separators are narrow and short compared with digits
        double digitH = gs.Where((_, i) => i is not (2 or 5 or 8)).Average(g => g.H);
        if (gs[2].H > digitH * 0.9 || gs[5].H > digitH * 0.9 || gs[8].H > digitH * 0.5) return null;
        var chars = new char[11];
        for (int i = 0; i < 11; i++)
        {
            if (i is 2 or 5) { chars[i] = ':'; continue; }
            if (i == 8) { chars[i] = '.'; continue; }
            chars[i] = Classify(gs[i].V, out var d, out var other); if (d > worst) worst = d;
            if (d > other * MaxAmbiguity) return null; // two digits fit about equally well: not a trustworthy read
        }
        var text = new string(chars);
        return TimeSpan.TryParseExact(text, @"hh\:mm\:ss\.ff", CultureInfo.InvariantCulture, out _) ? text : null;
    }

    /// <summary>Converts an overlay reading (device local time of day) to UTC, using the observer's local date and
    /// time zone and picking the day that puts the source closest to the observation (handles midnight).</summary>
    public static DateTimeOffset? SourceUtc(string text, DateTimeOffset observedUtc, TimeZoneInfo zone)
    {
        if (!TimeSpan.TryParseExact(text, @"hh\:mm\:ss\.ff", CultureInfo.InvariantCulture, out var tod)) return null;
        var localObserved = TimeZoneInfo.ConvertTime(observedUtc, zone);
        DateTimeOffset? best = null;
        foreach (var dayShift in new[] { -1, 0, 1 })
        {
            var local = localObserved.Date.AddDays(dayShift) + tod;
            var utc = new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUniversalTime();
            if (best is null || Math.Abs((utc - observedUtc).Ticks) < Math.Abs((best.Value - observedUtc).Ticks)) best = utc;
        }
        return best;
    }

    /// <summary>
    /// Finds the overlay box on a full-screen image: horizontal runs of near-black pixels at least
    /// <paramref name="minWidth"/> wide that repeat over several rows (the box's top margin) are candidate boxes;
    /// each candidate's height is grown while rows stay "black box with white text", and the first one that
    /// reads as a valid timestamp wins. Returns x,y,w,h or null.
    /// </summary>
    public int[]? Locate(GrayImage screen, int minWidth = 80)
    {
        int W = screen.Width, H = screen.Height; var p = screen.Pixels;
        var seen = new HashSet<(int, int)>();
        for (int y = 0; y < H - 10; y++)
        {
            int x = 0;
            while (x < W)
            {
                if (p[y * W + x] >= 40) { x++; continue; }
                int s = x; while (x < W && p[y * W + x] < 40) x++;
                int e = x - 1;
                if (e - s + 1 < minWidth) continue;
                // round the start to 4 px so neighbouring rows don't retry the same box
                if (!seen.Add((s / 4, e / 4))) continue;
                var region = Grow(screen, s, y, e - s + 1);
                if (region is null) continue;
                var crop = screen.Crop(region[0], region[1], region[2], region[3]);
                if (Read(crop, out var worst) is not null && worst <= LowConfidence) return region;
            }
        }
        return null;
    }

    private int[]? Grow(GrayImage img, int x0, int y0, int w)
    {
        int W = img.Width, H = img.Height; var p = img.Pixels; int y = y0; bool sawText = false;
        while (y < H)
        {
            int dark = 0, bright = 0;
            for (int x = x0; x < x0 + w; x++) { var v = p[y * W + x]; if (v < 40) dark++; else if (v >= Threshold) bright++; }
            // antialiased glyph edges are mid-gray: a text row is ~55-80 % black and >= ~74 % black-or-white
            bool boxRow = dark >= w * 0.40 && dark + bright >= w * 0.65 && p[y * W + x0] < 40;
            if (!boxRow) break;
            if (bright > 0) sawText = true;
            y++;
        }
        int h = y - y0;
        return sawText && h >= 12 && h <= 1000 && w <= h * 12 ? [x0, y0, w, h] : null;
    }
}
