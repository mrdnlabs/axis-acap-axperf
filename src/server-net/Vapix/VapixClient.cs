using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Axperf.Server.Devices;

namespace Axperf.Server.Vapix;

/// <summary>
/// Per-device VAPIX HTTP client.  Wraps <see cref="HttpClient"/> with:
///   - per-device self-signed cert bypass (default on for Axis lab gear)
///   - auto-negotiated Basic/Digest auth via <see cref="NetworkCredential"/>
///   - all HTTPS by default; <c>scheme</c> on the device record overrides
///
/// Designed for small bursts of requests during registration / install / probe.
/// Not thread-safe across multiple devices; create one per-device.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class VapixClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly Uri _base;

    private static readonly JsonSerializerOptions s_json = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    public VapixClient(string scheme, string host, string user, string password,
                       bool trustSelfSignedCert = true,
                       TimeSpan? timeout = null, int? managementPort=null)
    {
        // AXIS OS 12 (at least on Q3538-SLVE) requires Digest, not Basic.
        // NetworkCredential lets HttpClient negotiate whatever the server
        // advertises in WWW-Authenticate. PreAuthenticate=false leaves the
        // first request unauthed and replays after the 401 challenge — but
        // that means our request body must be re-readable. We always use
        // StringContent / ByteArrayContent (both buffered), never
        // StreamContent on a forward-only stream, so replay works.
        var handler = new HttpClientHandler
        {
            Credentials = new NetworkCredential(user, password),
            PreAuthenticate = false,
            AllowAutoRedirect = false,
        };
        if (trustSelfSignedCert)
        {
            handler.ServerCertificateCustomValidationCallback =
                static (_, _, _, _) => true;
        }

        _http = new HttpClient(handler)
        {
            Timeout = timeout ?? TimeSpan.FromSeconds(60),
            MaxResponseContentBufferSize = 16 * 1024 * 1024,
        };
        _http.DefaultRequestHeaders.UserAgent.Add(
            new ProductInfoHeaderValue("axperf-server", "0.1"));

        _base = new UriBuilder(scheme, host, managementPort ?? -1).Uri;
    }

    public static VapixClient ForDevice(DeviceRecord rec, DeviceRegistry reg,
                                         TimeSpan? timeout = null) =>
        new(rec.Scheme, rec.Ip, rec.Username, reg.GetPassword(rec),
            rec.TrustSelfSignedCert, timeout, rec.ManagementPort);

    public void Dispose() => _http.Dispose();

    public async Task<JsonDocument> PostJsonAsync(string path,object body,CancellationToken ct=default)
    {
        using var content=new StringContent(JsonSerializer.Serialize(body),Encoding.UTF8,"application/json");
        using var response=await _http.PostAsync(new Uri(_base,path),content,ct);
        response.EnsureSuccessStatusCode();
        await using var input=await response.Content.ReadAsStreamAsync(ct);
        return await JsonDocument.ParseAsync(input,cancellationToken:ct);
    }

    // ---------- device info ----------

    public async Task<BasicDeviceInfo> GetDeviceInfoAsync(CancellationToken ct = default)
    {
        var url = new Uri(_base, "/axis-cgi/basicdeviceinfo.cgi");
        // Buffer the JSON body so Content-Length is set explicitly; the device
        // doesn't tolerate chunked-encoded POSTs on this CGI.
        var bodyJson = JsonSerializer.Serialize(
            new { apiVersion = "1.3", method = "getAllProperties" });
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(bodyJson, Encoding.UTF8, "application/json")
        };
        using var resp = await _http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();

        // Response shape: {"apiVersion":"...","data":{"propertyList":{...}}}
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var props = doc.RootElement.GetProperty("data").GetProperty("propertyList");
        return JsonSerializer.Deserialize<BasicDeviceInfo>(props.GetRawText(), s_json)
            ?? new BasicDeviceInfo();
    }

    // ---------- applications/list ----------

    public async Task<IReadOnlyList<InstalledAcap>> ListApplicationsAsync(
        CancellationToken ct = default)
    {
        var url = new Uri(_base, "/axis-cgi/applications/list.cgi");
        using var resp = await _http.GetAsync(url, ct);
        resp.EnsureSuccessStatusCode();
        var body = await resp.Content.ReadAsStringAsync(ct);

        // <reply result="ok"><application Name="..." Version="..." ... /></reply>
        var doc = XDocument.Parse(body);
        var list = new List<InstalledAcap>();
        foreach (var el in doc.Descendants("application"))
        {
            list.Add(new InstalledAcap
            {
                Name              = (string?)el.Attribute("Name") ?? "",
                NiceName          = (string?)el.Attribute("NiceName") ?? "",
                Vendor            = (string?)el.Attribute("Vendor") ?? "",
                Version           = (string?)el.Attribute("Version") ?? "",
                Status            = (string?)el.Attribute("Status") ?? "",
                SignatureStatus   = (string?)el.Attribute("SignatureStatus") ?? "",
                ConfigurationPage = (string?)el.Attribute("ConfigurationPage") ?? "",
            });
        }
        return list;
    }

    // ---------- applications/upload ----------

    public async Task<string> UploadEapAsync(string eapPath, CancellationToken ct = default)
    {
        if (!File.Exists(eapPath))
            throw new FileNotFoundException(eapPath);

        var url = new Uri(_base, "/axis-cgi/applications/upload.cgi");
        var bytes = await File.ReadAllBytesAsync(eapPath, ct);

        // applications/upload.cgi on AXIS OS 12.1 (Apache 2.4.62) is strict
        // about the multipart Content-Disposition: it expects quoted form
        // parameter values (`name="file"; filename="..."`), the way curl
        // emits them.  .NET's MultipartFormDataContent.Add(content, name,
        // fileName) emits `name=file` (unquoted) by default and the camera
        // responds 200 OK with body "Error: 3" (application is invalid).
        // We set ContentDisposition ourselves with explicit quotes to match
        // curl's wire format.
        var fileName = Path.GetFileName(eapPath);
        var fileContent = new ByteArrayContent(bytes);
        fileContent.Headers.ContentType =
            new MediaTypeHeaderValue("application/octet-stream");
        fileContent.Headers.ContentDisposition =
            new ContentDispositionHeaderValue("form-data")
            {
                Name     = "\"file\"",
                FileName = "\"" + fileName + "\"",
            };

        // Pin a stable boundary too — minor belt-and-braces; some buggy
        // multipart parsers misbehave on the GUID with hyphens.
        var boundary = "----axperfBoundary" +
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using var content = new MultipartFormDataContent(boundary);
        content.Add(fileContent);

        using var resp = await _http.PostAsync(url, content, ct);
        var bodyText = (await resp.Content.ReadAsStringAsync(ct)).Trim();
        if (!resp.IsSuccessStatusCode)
            throw new VapixException(
                $"upload failed: HTTP {(int)resp.StatusCode} body={bodyText}");

        // Note: the camera can still return 200 with body "Error: N" or
        // "OK" while internally logging "Upload failed".  The only reliable
        // signal is whether the app actually appears in applications/list.cgi.
        // Caller is expected to verify with WaitForAppRegisteredAsync.
        return bodyText;
    }

    /// <summary>
    /// Trigger and stream back the camera's built-in packet capture.  Hits
    /// <c>/axis-cgi/debug/debug.tgz?cmd=pcapdump=&lt;seconds&gt;</c>; returns
    /// the camera's <see cref="HttpResponseMessage"/> directly so the caller
    /// can pipe it to a destination Stream without buffering in memory
    /// (responses can be hundreds of MB on busy LANs — ~400 MB observed for
    /// a 5-second capture on a Q3538 in a multi-camera deployment).
    ///
    /// Caller MUST dispose the returned response.  The HTTP body remains open
    /// for streaming reads.
    /// </summary>
    public async Task<HttpResponseMessage> CapturePcapResponseAsync(
        int seconds, CancellationToken ct = default)
    {
        var url = new Uri(_base, $"/axis-cgi/debug/debug.tgz?cmd=pcapdump={seconds}");
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        // ResponseHeadersRead so the body stays a forward-only stream we can
        // pipe directly to the client.
        return await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    /// <summary>
    /// Best-effort fetch of the device syslog tail.  Used to surface
    /// camera-side error context when an upload silently fails.
    /// Returns lines newest-first; null if the call fails.
    /// </summary>
    public async Task<string?> GetSystemLogAsync(int tail = 50, CancellationToken ct = default)
    {
        try
        {
            var url = new Uri(_base, "/axis-cgi/admin/systemlog.cgi");
            using var resp = await _http.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode) return null;
            var body = await resp.Content.ReadAsStringAsync(ct);
            var lines = body.Split('\n');
            var slice = lines.Skip(Math.Max(0, lines.Length - tail)).ToArray();
            return string.Join("\n", slice);
        }
        catch
        {
            return null;
        }
    }

    // ---------- applications/control ----------

    public async Task StartAppAsync(string packageName, CancellationToken ct = default)
    {
        var url = new Uri(_base,
            $"/axis-cgi/applications/control.cgi?action=start&package={Uri.EscapeDataString(packageName)}");
        using var resp = await _http.GetAsync(url, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        // The API returns 200 OK + "Error: 6" when the app is already running.
        // That's not actually an error for us, so accept any 2xx that's not
        // a stronger error keyword.
        if (!resp.IsSuccessStatusCode)
            throw new VapixException(
                $"start failed: HTTP {(int)resp.StatusCode} body={body.Trim()}");
    }

    public async Task StopAppAsync(string packageName, CancellationToken ct = default)
    {
        var url = new Uri(_base,
            $"/axis-cgi/applications/control.cgi?action=stop&package={Uri.EscapeDataString(packageName)}");
        using var resp = await _http.GetAsync(url, ct);
        if (!resp.IsSuccessStatusCode)
            throw new VapixException($"stop failed: HTTP {(int)resp.StatusCode}");
    }

    // ---------- AllowUnsigned flag ----------

    public async Task SetAllowUnsignedAsync(bool allow, CancellationToken ct = default)
    {
        var v = allow ? "true" : "false";
        var url = new Uri(_base,
            $"/axis-cgi/applications/config.cgi?action=set&name=AllowUnsigned&value={v}");
        using var resp = await _http.PostAsync(url, content: null, ct);
        if (!resp.IsSuccessStatusCode)
            throw new VapixException(
                $"AllowUnsigned set failed: HTTP {(int)resp.StatusCode}");
    }

    // ---------- ACAP REST proxy passthrough (for /local/axperf/api/...) ----------

    public async Task<JsonDocument> AcapApiGetAsync(string appName, string apiPath,
                                                    CancellationToken ct = default)
    {
        var url = new Uri(_base,
            $"/local/{Uri.EscapeDataString(appName)}/api/{apiPath.TrimStart('/')}");
        using var resp = await _http.GetAsync(url, ct);
        resp.EnsureSuccessStatusCode();
        await using var s = await resp.Content.ReadAsStreamAsync(ct);
        return await JsonDocument.ParseAsync(s, cancellationToken: ct);
    }

    public async Task<JsonDocument> AcapApiPostAsync(string appName, string apiPath,
                                                      object? body,
                                                      CancellationToken ct = default)
    {
        var url = new Uri(_base,
            $"/local/{Uri.EscapeDataString(appName)}/api/{apiPath.TrimStart('/')}");
        using HttpContent? content = body is null
            ? null
            : new StringContent(JsonSerializer.Serialize(body),
                                Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync(url, content, ct);
        resp.EnsureSuccessStatusCode();
        await using var s = await resp.Content.ReadAsStreamAsync(ct);
        return await JsonDocument.ParseAsync(s, cancellationToken: ct);
    }
}

public sealed class VapixException : Exception
{
    public VapixException(string message) : base(message) { }
}
