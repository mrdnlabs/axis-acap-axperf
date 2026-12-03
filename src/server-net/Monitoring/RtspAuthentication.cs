using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
namespace Axperf.Server.Monitoring;

public static partial class RtspAuthentication
{
    [GeneratedRegex("([a-zA-Z0-9_-]+)\\s*=\\s*(?:\"([^\"]*)\"|([^,\\s]+))")]
    private static partial Regex Parameters();
    public static string Digest(string challenge, string user, string password, string method, string uri, int count = 1)
    {
        if (!challenge.StartsWith("Digest ", StringComparison.OrdinalIgnoreCase)) throw new NotSupportedException("RTSP Digest authentication required");
        var fields = Parameters().Matches(challenge).ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value, StringComparer.OrdinalIgnoreCase);
        string Get(string key) => fields.TryGetValue(key, out var val) ? val : "";
        var algorithm = Get("algorithm"); if (algorithm == "") algorithm = "MD5";
        if (algorithm is not ("MD5" or "SHA-256")) throw new NotSupportedException("Unsupported RTSP Digest algorithm");
        string Hash(string input) => Convert.ToHexString(algorithm == "MD5" ? MD5.HashData(Encoding.UTF8.GetBytes(input)) : SHA256.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();
        string Quote(string v) => "\"" + v.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "").Replace("\n", "") + "\"";
        var cnonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)); var nc = count.ToString("x8");
        var qop = Get("qop"); var useQop = qop.Split(',').Any(x => x.Trim() == "auth");
        if (qop != "" && !useQop) throw new NotSupportedException("RTSP Digest auth qop unavailable");
        var ha1 = Hash($"{user}:{Get("realm")}:{password}"); var ha2 = Hash($"{method}:{uri}");
        var response = Hash(useQop ? $"{ha1}:{Get("nonce")}:{nc}:{cnonce}:auth:{ha2}" : $"{ha1}:{Get("nonce")}:{ha2}");
        return $"Digest username={Quote(user)}, realm={Quote(Get("realm"))}, nonce={Quote(Get("nonce"))}, uri={Quote(uri)}, response={Quote(response)}, algorithm={algorithm}" +
            (useQop ? $", qop=auth, nc={nc}, cnonce={Quote(cnonce)}" : "") + (Get("opaque") != "" ? $", opaque={Quote(Get("opaque"))}" : "");
    }
}
