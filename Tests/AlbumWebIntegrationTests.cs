using System.Text;
using Jellyfin.Plugin.AudioGateway.Services;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Jellyfin.Plugin.AudioGateway.Tests;

public sealed class AlbumWebIntegrationTests
{
    private static DefaultHttpContext Request(string path)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "GET";
        ctx.Request.Path = path;
        ctx.Request.Headers.AcceptEncoding = "gzip";
        ctx.Request.Headers.IfNoneMatch = "\"previous-package\"";
        ctx.Response.Body = new MemoryStream();
        return ctx;
    }

    private static string Text(HttpContext ctx) => Encoding.UTF8.GetString(((MemoryStream)ctx.Response.Body).ToArray());

    [Theory]
    [InlineData("/web/")]
    [InlineData("/web/index.html")]
    public async Task AlwaysTransformsCurrentPackageWithoutReusingOldValidators(string path)
    {
        foreach (var version in new[] { "one", "two" })
        {
            var ctx = Request(path);
            var document = $"<html><head><title>{version} 🎵</title></head><body></body></html>";
            await AlbumWebIntegration.InvokeAsync(ctx, async c =>
            {
                Assert.False(c.Request.Headers.ContainsKey("Accept-Encoding"));
                Assert.False(c.Request.Headers.ContainsKey("If-None-Match"));
                c.Response.ContentType = "text/html; charset=utf-8";
                c.Response.ContentLength = Encoding.UTF8.GetByteCount(document);
                c.Response.Headers.ETag = "\"package\"";
                c.Response.Headers.AcceptRanges = "bytes";
                c.Response.Headers.LastModified = "Tue, 01 Jan 2019 00:00:00 GMT";
                await c.Response.WriteAsync(document);
            });
            Assert.Equal(document.Replace("</head>", AlbumWebIntegration.Script + "</head>"), Text(ctx));
            Assert.Equal(ctx.Response.Body.Length, ctx.Response.ContentLength);
            Assert.Equal("no-store", ctx.Response.Headers.CacheControl.ToString());
            Assert.False(ctx.Response.Headers.ContainsKey("ETag"));
            Assert.False(ctx.Response.Headers.ContainsKey("Accept-Ranges"));
            Assert.False(ctx.Response.Headers.ContainsKey("Last-Modified"));
        }
    }

    [Theory]
    [InlineData("/web/index.html", 403, "text/html")]
    [InlineData("/web/index.html", 200, "application/json")]
    [InlineData("/web/other.html", 200, "text/html")]
    [InlineData("/Audio/1/stream", 200, "audio/flac")]
    public async Task LeavesOtherResponsesAlone(string path, int status, string type)
    {
        var ctx = Request(path);
        await AlbumWebIntegration.InvokeAsync(ctx, async c =>
        {
            c.Response.StatusCode = status;
            c.Response.ContentType = type;
            await c.Response.WriteAsync("<head></head>");
        });
        Assert.Equal(status, ctx.Response.StatusCode);
        Assert.Equal("<head></head>", Text(ctx));
    }

    [Theory]
    [InlineData("GET", true)]
    [InlineData("HEAD", false)]
    public async Task PreservesNonDocumentRequests(string method, bool range)
    {
        var ctx = Request("/web/index.html");
        ctx.Request.Method = method;
        if (range) ctx.Request.Headers.Range = "bytes=0-4";
        var stream = ctx.Response.Body;
        await AlbumWebIntegration.InvokeAsync(ctx, c =>
        {
            Assert.Same(stream, c.Response.Body);
            Assert.Equal("gzip", c.Request.Headers.AcceptEncoding.ToString());
            Assert.Equal("\"previous-package\"", c.Request.Headers.IfNoneMatch.ToString());
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task RestoresHostStreamOnFailure()
    {
        var ctx = Request("/web/");
        var stream = ctx.Response.Body;
        await Assert.ThrowsAsync<IOException>(() =>
            AlbumWebIntegration.InvokeAsync(ctx, _ => throw new IOException()));
        Assert.Same(stream, ctx.Response.Body);
    }

    [Fact]
    public async Task ExistingManualReferenceIsNotDuplicated()
    {
        var ctx = Request("/web/");
        var html = "<head>" + AlbumWebIntegration.Script + "</head>";
        await AlbumWebIntegration.InvokeAsync(ctx, async c =>
        {
            c.Response.ContentType = "text/html";
            await c.Response.WriteAsync(html);
        });
        Assert.Equal(html, Text(ctx));
    }
}
