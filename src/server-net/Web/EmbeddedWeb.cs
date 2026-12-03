using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
namespace Axperf.Server.Web;

public static class EmbeddedWeb
{
    public static void Map(WebApplication app)
    {
        var asm = typeof(EmbeddedWeb).Assembly;
        foreach (var resource in asm.GetManifestResourceNames().Where(n => n.StartsWith("axperf-web/")))
        {
            var name = resource["axperf-web/".Length..].Replace('\\', '/');
            using var source = asm.GetManifestResourceStream(resource)!; using var mem = new MemoryStream(); source.CopyTo(mem); var bytes = mem.ToArray();
            var mime = Path.GetExtension(name) switch { ".html" => "text/html; charset=utf-8", ".js" => "text/javascript; charset=utf-8", ".css" => "text/css; charset=utf-8", _ => "application/octet-stream" };
            app.MapGet("/" + name, () => Results.Bytes(bytes, mime));
            if (name == "index.html") app.MapGet("/", () => Results.Bytes(bytes, mime));
        }
    }
}
