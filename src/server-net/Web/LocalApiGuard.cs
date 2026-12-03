using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
namespace Axperf.Server.Web;

public static class LocalApiGuard
{
    public static void UseLocalApiGuard(this WebApplication app, int port)
    {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        app.Use(async (http, next) =>
        {
            var host = http.Request.Host.Host;
            if (host is not ("localhost" or "127.0.0.1" or "[::1]" or "::1") || http.Request.Host.Port != port) { http.Response.StatusCode = 403; return; }
            if (http.Request.Headers.TryGetValue("Origin", out var origin) && (!Uri.TryCreate(origin.ToString(), UriKind.Absolute, out var uri) || uri.Scheme != "http" || uri.Port != port || uri.Host is not ("localhost" or "127.0.0.1" or "[::1]" or "::1"))) { http.Response.StatusCode = 403; return; }
            if (http.Request.Headers["Sec-Fetch-Site"] == "cross-site") { http.Response.StatusCode = 403; return; }
            http.Response.Headers.XContentTypeOptions = "nosniff";
            http.Response.Headers.XFrameOptions = "DENY";
            http.Response.Headers["Referrer-Policy"] = "no-referrer";
            http.Response.Headers["Content-Security-Policy"] = "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline' https://fonts.googleapis.com; font-src 'self' https://fonts.gstatic.com; img-src 'self' data:; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; object-src 'none'; form-action 'self'";
            if (http.Request.Path.StartsWithSegments("/api"))
            {
                http.Response.Headers.CacheControl = "no-store";
                if (http.Request.Method is not ("GET" or "HEAD") && http.Request.Headers["X-Axperf-Token"] != token) { http.Response.StatusCode = 403; return; }
            }
            try { await next(); }
            catch (ArgumentException ex) when (!http.Response.HasStarted) { http.Response.StatusCode = 400; await http.Response.WriteAsJsonAsync(new { error = ex.Message }); }
            catch (InvalidOperationException ex) when (!http.Response.HasStarted) { http.Response.StatusCode = 409; await http.Response.WriteAsJsonAsync(new { error = ex.Message }); }
            catch (IOException ex) when (!http.Response.HasStarted) { http.Response.StatusCode = 409; await http.Response.WriteAsJsonAsync(new { error = ex.Message }); }
        });
        app.MapGet("/api/session", () => Results.Json(new { token }));
    }
}
