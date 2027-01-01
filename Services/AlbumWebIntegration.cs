using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.AudioGateway.Services;

/// <summary>Opt-in response transformation for the Jellyfin Web shell. Package files stay untouched.</summary>
internal sealed class AlbumWebIntegration : IStartupFilter
{
    internal const string Script = "<script defer src=\"../Plugins/AudioGateway/web/album-live.js\"></script>";

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(InvokeAsync);
        next(app);
    };

    internal static async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        var request = context.Request;
        if (!HttpMethods.IsGet(request.Method) || request.Path.Value is not ("/web/" or "/web/index.html")
            || request.Headers.ContainsKey("Range"))
        {
            await next(context);
            return;
        }

        // Let the host choose the document and apply its own access controls. Old package
        // validators cannot be reused for a different representation.
        request.Headers.Remove("Accept-Encoding");
        request.Headers.Remove("If-Modified-Since");
        request.Headers.Remove("If-None-Match");
        var response = context.Response;
        var output = response.Body;
        using var buffer = new MemoryStream();
        response.Body = buffer;
        try { await next(context); }
        finally { response.Body = output; }

        var bytes = buffer.GetBuffer().AsMemory(0, (int)buffer.Length);
        if (!response.HasStarted && response.StatusCode == 200 &&
            response.ContentType?.Split(';')[0].Equals("text/html", StringComparison.OrdinalIgnoreCase) == true &&
            !response.Headers.ContainsKey("Content-Encoding"))
        {
            var html = Encoding.UTF8.GetString(bytes.Span);
            var head = html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
            if (head >= 0 && !html.Contains("Plugins/AudioGateway/web/album-live.js", StringComparison.Ordinal))
            {
                bytes = Encoding.UTF8.GetBytes(html.Insert(head, Script));
                response.ContentLength = bytes.Length;
                response.Headers.Remove("ETag");
                response.Headers.Remove("Last-Modified");
                response.Headers.Remove("Accept-Ranges");
                response.Headers.CacheControl = "no-store";
            }
        }
        await output.WriteAsync(bytes, context.RequestAborted);
    }
}
