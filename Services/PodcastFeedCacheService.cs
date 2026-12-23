using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AudioGateway.Models;

namespace Jellyfin.Plugin.AudioGateway.Services;

/// <summary>
/// Raw HTTP-response cache for public podcast feeds, layered over the hardened
/// fetch service. It stores the exact upstream bytes and validators only; feed
/// parsing, normalized snapshots, refresh generations and last-known-good
/// replacement stay client-owned. A cached feed is served immediately (fresh) or
/// served while a background conditional revalidation runs (stale), so a slow or
/// CORS-hostile feed host no longer gates the client.
///
/// Only credential-free, query-free feed URLs are cached. Signed or tokenised
/// URLs bypass the cache entirely because entries are shared across users.
/// </summary>
public static class PodcastFeedCacheService
{
    public static readonly TimeSpan FreshFor = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan MaxStale = TimeSpan.FromDays(7);

    public delegate Task<PodcastResourceFetchResponse> Upstream(
        PodcastResourceFetchRequest request,
        CancellationToken cancellationToken);

    internal sealed record Entry(
        string Url,
        string FinalUrl,
        string? ContentType,
        byte[] Body,
        string? ETag,
        string? LastModified,
        DateTimeOffset FetchedAt);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly ConcurrentDictionary<string, Entry> Memory = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> KeyLocks = new(StringComparer.Ordinal);

    /// <summary>Background revalidations, exposed so tests can await them.</summary>
    internal static readonly ConcurrentDictionary<string, Task> InFlight = new(StringComparer.Ordinal);

    internal static void ResetForTests()
    {
        Memory.Clear();
        InFlight.Clear();
    }

    public static bool IsCacheable(PodcastResourceFetchRequest request, out Uri? uri)
    {
        uri = null;
        if (!string.Equals(request.Kind?.Trim(), "feed", StringComparison.OrdinalIgnoreCase) ||
            !PodcastResourceFetchService.TryValidateTargetUri(request.Url, out uri) ||
            uri is null)
        {
            return false;
        }

        return string.IsNullOrEmpty(uri.Query);
    }

    public static async Task<PodcastResourceFetchResponse> GetAsync(
        string storeRoot,
        PodcastResourceFetchRequest request,
        Upstream upstream,
        CancellationToken cancellationToken,
        Func<DateTimeOffset>? now = null)
    {
        var clock = now ?? (() => DateTimeOffset.UtcNow);
        if (!IsCacheable(request, out var uri) || uri is null)
        {
            return await upstream(request, cancellationToken).ConfigureAwait(false);
        }

        var key = KeyFor(uri);
        var entry = await LoadAsync(storeRoot, key, cancellationToken).ConfigureAwait(false);
        if (entry is not null)
        {
            var age = clock() - entry.FetchedAt;
            if (age < MaxStale)
            {
                if (age >= FreshFor)
                {
                    StartBackgroundRevalidation(storeRoot, key, uri, upstream, clock);
                }

                return Respond(entry, request);
            }
        }

        var refreshed = await RefreshAsync(storeRoot, key, uri, upstream, clock, cancellationToken)
            .ConfigureAwait(false);
        return Respond(refreshed, request);
    }

    private static void StartBackgroundRevalidation(
        string storeRoot,
        string key,
        Uri uri,
        Upstream upstream,
        Func<DateTimeOffset> clock)
    {
        InFlight.GetOrAdd(key, _ => Task.Run(async () =>
        {
            try
            {
                await RefreshAsync(storeRoot, key, uri, upstream, clock, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch
            {
                // The stale entry keeps serving; the next request retries.
            }
            finally
            {
                InFlight.TryRemove(key, out Task? _);
            }
        }));
    }

    private static async Task<Entry> RefreshAsync(
        string storeRoot,
        string key,
        Uri uri,
        Upstream upstream,
        Func<DateTimeOffset> clock,
        CancellationToken cancellationToken)
    {
        var gate = KeyLocks.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var previous = await LoadAsync(storeRoot, key, cancellationToken).ConfigureAwait(false);
            if (previous is not null && clock() - previous.FetchedAt < FreshFor)
            {
                return previous; // A concurrent caller already refreshed it.
            }

            var response = await upstream(
                    new PodcastResourceFetchRequest(
                        uri.AbsoluteUri,
                        "feed",
                        previous?.ETag,
                        previous?.LastModified),
                    cancellationToken)
                .ConfigureAwait(false);

            Entry next;
            if (response.Status == "not-modified" && previous is not null)
            {
                next = previous with
                {
                    ETag = response.ETag ?? previous.ETag,
                    LastModified = response.LastModified ?? previous.LastModified,
                    FetchedAt = clock()
                };
            }
            else if (response.Status == "updated" && response.BodyBase64 is not null)
            {
                next = new Entry(
                    uri.AbsoluteUri,
                    response.FinalUrl,
                    response.ContentType,
                    Convert.FromBase64String(response.BodyBase64),
                    response.ETag,
                    response.LastModified,
                    clock());
            }
            else
            {
                throw new PodcastResourceFetchService.FetchException(
                    "invalid-upstream-response",
                    System.Net.HttpStatusCode.BadGateway,
                    "Podcast feed upstream returned an unusable response.");
            }

            Memory[key] = next;
            await PersistAsync(storeRoot, key, next, cancellationToken).ConfigureAwait(false);
            return next;
        }
        finally
        {
            gate.Release();
        }
    }

    private static PodcastResourceFetchResponse Respond(Entry entry, PodcastResourceFetchRequest request)
    {
        if (ValidatorsMatch(entry, request))
        {
            return new PodcastResourceFetchResponse(
                "not-modified", entry.FinalUrl, entry.ContentType, null, 0, entry.ETag, entry.LastModified);
        }

        return new PodcastResourceFetchResponse(
            "updated",
            entry.FinalUrl,
            entry.ContentType,
            Convert.ToBase64String(entry.Body),
            entry.Body.LongLength,
            entry.ETag,
            entry.LastModified);
    }

    private static bool ValidatorsMatch(Entry entry, PodcastResourceFetchRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.ETag))
        {
            return string.Equals(request.ETag, entry.ETag, StringComparison.Ordinal);
        }

        return !string.IsNullOrWhiteSpace(request.LastModified) &&
               string.Equals(request.LastModified, entry.LastModified, StringComparison.Ordinal);
    }

    private static string KeyFor(Uri uri)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(uri.AbsoluteUri))).ToLowerInvariant();

    private static string PathFor(string storeRoot, string key)
        => Path.Combine(storeRoot, "podcast-feeds", key + ".json");

    private static async Task<Entry?> LoadAsync(string storeRoot, string key, CancellationToken cancellationToken)
    {
        if (Memory.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var path = PathFor(storeRoot, key);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            await using var stream = File.OpenRead(path);
            var entry = await JsonSerializer.DeserializeAsync<Entry>(stream, JsonOptions, cancellationToken)
                .ConfigureAwait(false);
            if (entry is not null)
            {
                Memory[key] = entry;
            }

            return entry;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null;
        }
    }

    private static async Task PersistAsync(string storeRoot, string key, Entry entry, CancellationToken cancellationToken)
    {
        try
        {
            var path = PathFor(storeRoot, key);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await File.WriteAllBytesAsync(
                    temp,
                    JsonSerializer.SerializeToUtf8Bytes(entry, JsonOptions),
                    cancellationToken)
                .ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The in-memory entry still serves; a read-only store only loses restart persistence.
        }
    }
}
