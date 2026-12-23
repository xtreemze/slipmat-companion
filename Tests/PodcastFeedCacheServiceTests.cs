using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AudioGateway.Models;
using Jellyfin.Plugin.AudioGateway.Services;
using Xunit;

namespace Jellyfin.Plugin.AudioGateway.Tests;

[Collection("PodcastFeedCache")]
public class PodcastFeedCacheServiceTests : IDisposable
{
    private const string FeedUrl = "https://feeds.example.com/show.xml";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "feedcache-" + Guid.NewGuid().ToString("N"));
    private DateTimeOffset _now = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

    public PodcastFeedCacheServiceTests() => PodcastFeedCacheService.ResetForTests();

    public void Dispose()
    {
        PodcastFeedCacheService.ResetForTests();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static PodcastResourceFetchResponse Updated(string body, string etag = "\"v1\"") =>
        new("updated", FeedUrl, "application/rss+xml",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(body)), Encoding.UTF8.GetByteCount(body), etag, null);

    private static PodcastResourceFetchRequest Req(string url = FeedUrl, string? etag = null) =>
        new(url, "feed", etag);

    private Task<PodcastResourceFetchResponse> Get(
        PodcastResourceFetchRequest request, PodcastFeedCacheService.Upstream upstream) =>
        PodcastFeedCacheService.GetAsync(_root, request, upstream, CancellationToken.None, () => _now);

    [Fact]
    public async Task FreshEntry_IsServedWithoutUpstreamCall()
    {
        var calls = 0;
        PodcastFeedCacheService.Upstream upstream = (_, _) => { calls++; return Task.FromResult(Updated("<rss/>")); };
        await Get(Req(), upstream);
        _now += TimeSpan.FromMinutes(2);
        var second = await Get(Req(), upstream);
        Assert.Equal(1, calls);
        Assert.Equal("updated", second.Status);
    }

    [Fact]
    public async Task MatchingClientValidator_GetsNotModified()
    {
        PodcastFeedCacheService.Upstream upstream = (_, _) => Task.FromResult(Updated("<rss/>"));
        await Get(Req(), upstream);
        var response = await Get(Req(etag: "\"v1\""), upstream);
        Assert.Equal("not-modified", response.Status);
        Assert.Null(response.BodyBase64);
    }

    [Fact]
    public async Task StaleEntry_ServesImmediatelyThenRevalidatesWithServerValidators()
    {
        PodcastResourceFetchRequest? seen = null;
        var first = true;
        PodcastFeedCacheService.Upstream upstream = (request, _) =>
        {
            if (first) { first = false; return Task.FromResult(Updated("old")); }
            seen = request;
            return Task.FromResult(Updated("new", "\"v2\""));
        };
        await Get(Req(), upstream);
        _now += TimeSpan.FromHours(1);
        var stale = await Get(Req(), upstream);
        Assert.Equal("old", Encoding.UTF8.GetString(Convert.FromBase64String(stale.BodyBase64!)));
        await Task.WhenAll(PodcastFeedCacheService.InFlight.Values);
        Assert.Equal("\"v1\"", seen?.ETag);
        var after = await Get(Req(), upstream);
        Assert.Equal("new", Encoding.UTF8.GetString(Convert.FromBase64String(after.BodyBase64!)));
    }

    [Fact]
    public async Task FailedRevalidation_KeepsServingStaleEntry()
    {
        var first = true;
        PodcastFeedCacheService.Upstream upstream = (_, _) =>
        {
            if (first) { first = false; return Task.FromResult(Updated("kept")); }
            throw new InvalidOperationException("down");
        };
        await Get(Req(), upstream);
        _now += TimeSpan.FromHours(1);
        var stale = await Get(Req(), upstream);
        await Task.WhenAll(PodcastFeedCacheService.InFlight.Values);
        Assert.Equal("kept", Encoding.UTF8.GetString(Convert.FromBase64String(stale.BodyBase64!)));
    }

    [Fact]
    public async Task QueryBearingAndNonFeedRequests_BypassTheCache()
    {
        var calls = 0;
        PodcastFeedCacheService.Upstream upstream = (_, _) => { calls++; return Task.FromResult(Updated("x")); };
        await Get(Req(FeedUrl + "?token=secret"), upstream);
        await Get(Req(FeedUrl + "?token=secret"), upstream);
        await Get(new PodcastResourceFetchRequest(FeedUrl, "chapters"), upstream);
        await Get(new PodcastResourceFetchRequest(FeedUrl, "chapters"), upstream);
        Assert.Equal(4, calls);
        Assert.False(Directory.Exists(Path.Combine(_root, "podcast-feeds")));
    }

    [Fact]
    public async Task Entry_SurvivesRestartViaDisk()
    {
        var calls = 0;
        PodcastFeedCacheService.Upstream upstream = (_, _) => { calls++; return Task.FromResult(Updated("disk")); };
        await Get(Req(), upstream);
        PodcastFeedCacheService.ResetForTests();
        var again = await Get(Req(), upstream);
        Assert.Equal(1, calls);
        Assert.Equal("disk", Encoding.UTF8.GetString(Convert.FromBase64String(again.BodyBase64!)));
    }
}
