using System.Security.Cryptography;
using System.Text.Json;
using Jellyfin.Plugin.AudioGateway.Configuration;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AudioGateway.Services;

internal sealed record MusicRecord(string Path, string State, DateTimeOffset Utc, string Sha256);
internal sealed record MusicReview(string State, string Sha256, string? ReviewId, string? Title, string? Artist,
    string? Album, string? PreviousPath = null);
internal sealed record MusicReceipt(string State, bool RefreshQueued);
internal sealed record MusicStatus(bool Ready, string Code, string Binding, string Destination, long CacheLimitBytes,
    long? CacheUsedBytes, long FreeBytes, long StagedBytes, MusicRecord[] History);

/// <summary>One private staging area and one queue per Jellyfin process. No file names from the client
/// are used for local writes. Only a reviewed, unexpired object can be published.</summary>
public sealed class MusicManagement : BackgroundService
{
    internal const long MaxFile = 256L << 20;
    private const long MaxStaging = 4L << 30;
    private const long Reserve = 512L << 20;
    private sealed record Stage(string Owner, MusicTarget Target, string Path, string File, string Hash,
        long Size, DateTimeOffset Expires);
    private readonly Dictionary<string, Stage> _staged = new();
    private readonly Dictionary<(MusicTarget Target, string Directory), DateTimeOffset> _pending = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly IMusicImportProvider _provider;
    internal IMusicLibraryTarget Targets { get; }
    private readonly string _directory;
    private readonly TimeProvider _clock;
    private readonly Action<string> _refresh;
    private readonly ILogger<MusicManagement> _logger;

    internal MusicManagement(IMusicLibraryTarget targets, IMusicImportProvider provider, string store,
        Action<string> refresh, TimeProvider clock, ILogger<MusicManagement> logger)
    {
        Targets = targets;
        _provider = provider;
        _directory = Path.Combine(store, "music-management");
        _clock = clock;
        _refresh = refresh;
        _logger = logger;
    }

    private long Free => new DriveInfo(_directory).AvailableFreeSpace;
    private long Staged => _staged.Values.Sum(s => s.Size);
    private MusicRecord[] History(MusicTarget target) => Read<MusicRecord>(target.Binding);

    private T[] Read<T>(string key)
    {
        CloudMigrationJournal.RejectLink(_directory);
        var path = Path.Combine(_directory, key + ".json");
        CloudMigrationJournal.RejectLink(path);
        if (!File.Exists(path)) return [];
        if (new FileInfo(path).Length > 8 * 1024 * 1024) throw new MusicFailure("history-invalid");
        return JsonSerializer.Deserialize<T[]>(File.ReadAllBytes(path)) ?? throw new MusicFailure("history-invalid");
    }

    private void EnsureDirectory()
    {
        CloudMigrationJournal.RejectLink(_directory);
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(_directory);
        else Directory.CreateDirectory(_directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private void Save<T>(string key, T[] entries)
    {
        EnsureDirectory();
        var path = Path.Combine(_directory, key + ".json");
        var temp = Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, entries);
                stream.Flush(true);
            }
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }

    private void Record(Stage stage)
    {
        var item = new MusicRecord(stage.Path, "imported", _clock.GetUtcNow(), stage.Hash);
        var history = History(stage.Target).Where(h => h.Path != stage.Path || h.Sha256 != stage.Hash)
            .Prepend(item).Take(500).ToArray();
        Save(stage.Target.Binding, history);
    }

    // One scoped file per edited track. Capture before changing Jellyfin so even a failed
    // acknowledgement leaves a recoverable snapshot. Reads see only atomic replacements.
    internal MusicSnapshot[] Snapshots(MusicTarget target, MusicEntry entry, bool capture = false)
    {
        var key = $"catalog-{target.Library:N}-{entry.Id:N}";
        var snapshots = Read<MusicSnapshot>(key);
        if (!capture) return snapshots;
        var current = new MusicSnapshot(_clock.GetUtcNow(), entry.Title, entry.Track, entry.Year);
        var updated = snapshots.Where(old => old with { Utc = current.Utc } != current)
            .Prepend(current).Take(10).ToArray();
        Save(key, updated);
        return updated;
    }

    private void Prune()
    {
        foreach (var (key, stage) in _staged.ToArray())
            if (stage.Expires <= _clock.GetUtcNow()) Remove(key, stage);
    }

    private void Remove(string key, Stage stage)
    {
        File.Delete(stage.File);
        _staged.Remove(key);
    }

    private async Task<T> Locked<T>(Func<Task<T>> work, CancellationToken ct)
    {
        if (!await _gate.WaitAsync(TimeSpan.FromSeconds(2), ct)) throw new MusicFailure("writer-busy");
        try
        {
            EnsureDirectory();
            Prune();
            return await work();
        }
        finally { _gate.Release(); }
    }

    internal Task<MusicStatus> StatusAsync(string profile, CancellationToken ct) => Locked(async () =>
    {
        var target = await Targets.ResolveAsync(profile, ct);
        await Targets.CheckImportAsync(target, ct);
        return new MusicStatus(true, "ready", target.Binding, target.Root, target.CacheLimit,
            CacheBytes(target.Cache), Free, Staged, History(target).Take(25).ToArray());
    }, ct);

    // Logical file lengths only. Sparse VFS files may occupy fewer blocks on disk.
    private static long? CacheBytes(string cache)
    {
        try
        {
            CloudMigrationJournal.RejectLink(cache);
            var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 16,
                AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
            long bytes = 0;
            int visited = 0;
            foreach (var entry in new DirectoryInfo(cache).EnumerateFileSystemInfos("*", options))
            {
                if (++visited > 10000) return null;
                if (entry is FileInfo file) bytes = checked(bytes + file.Length);
            }
            return bytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OverflowException) { return null; }
    }

    internal Task<MusicReview> ReviewAsync(string owner, string profile, string binding, string path,
        Stream body, long length, CancellationToken ct) => Locked(async () =>
    {
        MusicImportMedia.ValidatePath(path);
        if (length is <= 0 or > MaxFile) throw new MusicFailure("invalid-size");
        if (_staged.Count >= 512 || Staged + length > MaxStaging || Free < Reserve + length)
            throw new MusicFailure("staging-full");
        var target = await Targets.ResolveAsync(profile, ct);
        if (target.Binding != binding) throw new MusicFailure("profile-changed");
        var key = Guid.NewGuid().ToString("N");
        var file = Path.Combine(_directory, key + ".part");
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            {
                var buffer = new byte[65536];
                long total = 0;
                int read;
                while ((read = await body.ReadAsync(buffer, ct)) != 0)
                {
                    if ((total += read) > length) throw new MusicFailure("invalid-size");
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                }
                if (total != length) throw new MusicFailure("invalid-size");
            }
            var digest = Convert.ToHexStringLower(hash.GetHashAndReset());
            var tags = await MusicImportMedia.InspectAsync(file, path, ct);
            var state = await _provider.InspectAsync(target.Root, path, digest, length, ct);
            var previous = state == "new" ? await PreviousAsync(target, path, digest, length, ct) : null;
            if (previous != null) state = "duplicate";
            if (state == "new")
                _staged.Add(key, new(owner, target, path, file, digest, length, _clock.GetUtcNow().AddHours(2)));
            return new MusicReview(state, digest, state == "new" ? key : null, tags.Title, tags.Artist, tags.Album, previous);
        }
        finally { if (!_staged.ContainsKey(key)) File.Delete(file); }
    }, ct);

    private async Task<string?> PreviousAsync(MusicTarget target, string path, string digest, long size, CancellationToken ct)
    {
        if (Path.GetExtension(path).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".lrc") return null;
        var known = History(target).FirstOrDefault(h => h.Sha256 == digest && h.Path != path);
        if (known is null) return null;
        MusicImportMedia.ValidatePath(known.Path);
        return await _provider.InspectAsync(target.Root, known.Path, digest, size, ct) == "duplicate" ? known.Path : null;
    }

    internal Task<bool> DiscardAsync(string owner, string key, CancellationToken ct) => Locked(() =>
    {
        if (_staged.TryGetValue(key, out var item) && owner == item.Owner) Remove(key, item);
        return Task.FromResult(true);
    }, ct);

    internal Task<MusicReceipt> PublishAsync(string owner, string key, string profile, string binding,
        string path, string digest, bool exclusiveWriter, CancellationToken ct) => Locked(async () =>
    {
        if (!exclusiveWriter) throw new MusicFailure("exclusive-writer-required");
        if (!_staged.TryGetValue(key, out var stage) || owner != stage.Owner ||
            stage.Target.Profile != profile || stage.Target.Binding != binding || stage.Path != path || stage.Hash != digest)
            throw new MusicFailure("review-expired");
        var target = stage.Target;
        var added = await Targets.ExclusiveAsync(target, async () =>
        {
            if (await PreviousAsync(target, path, digest, stage.Size, ct) != null) return false;
            await _provider.PublishAsync(target.Root, path, stage.File, digest, stage.Size, ct);
            Record(stage);
            return true;
        }, ct);
        if (!added)
        {
            Remove(key, stage);
            return new MusicReceipt("duplicate", false);
        }
        var parent = Path.GetDirectoryName(Path.Combine(target.Mount, path))!;
        _pending[(target, parent)] = _clock.GetUtcNow().AddMinutes(6);
        Remove(key, stage);
        return new MusicReceipt("imported", true);
    }, ct);

    internal async Task TickAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            Prune();
            foreach (var (key, due) in _pending.ToArray())
            {
                if (due > _clock.GetUtcNow()) continue;
                try
                {
                    if (await Targets.ResolveAsync(key.Target.Profile, ct) == key.Target) _refresh(key.Directory);
                }
                finally { _pending.Remove(key); }
            }
        }
        finally { _gate.Release(); }
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Review handles are process-local. A restart invalidates them; remove only our generated stages.
        await _gate.WaitAsync(stoppingToken);
        try
        {
            CloudMigrationJournal.RejectLink(_directory);
            if (Directory.Exists(_directory))
                foreach (var path in Directory.EnumerateFiles(_directory, "*.part"))
                    if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out _) &&
                        !_staged.ContainsKey(Path.GetFileNameWithoutExtension(path))) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { _logger.LogWarning("Music staging cleanup unavailable"); }
        finally { _gate.Release(); }
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), _clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { await TickAsync(stoppingToken); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            { _logger.LogWarning("Music refresh or cleanup unavailable. Scan Music manually if needed."); }
        }
    }
}
