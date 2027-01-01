using System.Security.Cryptography;
using Jellyfin.Plugin.AudioGateway.Api;
using Jellyfin.Plugin.AudioGateway.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Jellyfin.Plugin.AudioGateway.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.AudioGateway.Tests;

[Collection("Shared rclone recovery fence")]
public sealed class MusicManagementTests : IDisposable
{
    private const string Owner = "admin";
    private const string Profile = "library";
    private const string Song = "Artist/Album/01.wav";
    private const string Remote = "fixture:Music";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("music-management-");
    private readonly Clock _clock = new();
    private readonly Target _target;
    private readonly Provider _cloud;
    private readonly MusicManagement _service;
    private readonly List<string> _refreshes = [];
    private string Binding => _target.Current.Binding;
    private string Stage => Path.Combine(_root.FullName, "music-management");

    public MusicManagementTests()
    {
        _target = new Target(new MusicTarget(Profile, Guid.NewGuid(), Path.Combine(_root.FullName, "mount"),
            Remote, new string('a', 64), Path.Combine(_root.FullName, "cache"), 1L << 30));
        _cloud = new Provider(_target);
        _service = new MusicManagement(_target, _cloud, _root.FullName, (_, path, _) => { _refreshes.Add(path); return Task.FromResult(true); }, _clock,
            NullLogger<MusicManagement>.Instance);
    }

    // One PCM frame in a tiny mono WAV, never a real recording.
    private static byte[] Audio(byte sample = 0)
    {
        var file = Convert.FromHexString("524946462600000057415645666D74201000000001000100401F0000803E00000200100064617461020000000000");
        file[^2] = sample;
        return file;
    }

    private async Task<MusicReview> Review(string path = Song, byte sample = 0, long? length = null)
    {
        using var stream = new MemoryStream(Audio(sample));
        return await _service.ReviewAsync(Owner, Profile, Binding, path, stream, length ?? stream.Length, default);
    }

    private Task<MusicReceipt> Publish(MusicReview review, string path = Song) =>
        _service.PublishAsync(Owner, review.ReviewId!, Profile, Binding, path, review.Sha256, true, default);

    private Task<MusicStatus> Status() => _service.StatusAsync(Profile, default);

    [Fact]
    public async Task DashboardActionsStageAndReadBackSyntheticWavWithoutTouchingTheMount()
    {
        var binary = Environment.GetEnvironmentVariable("SLIPMAT_TEST_RCLONE");
        if (string.IsNullOrEmpty(binary) && !OperatingSystem.IsLinux()) return;
        Assert.True(Path.IsPathFullyQualified(binary!) && File.Exists(binary));
        var store = Directory.CreateDirectory(Path.Combine(_root.FullName, "Music"));
        _target.Current = _target.Current with { Root = "cloud:Music" };
        var provider = new MusicImportProvider(new MusicImportProviderTests.LocalRunner(binary!, _root.FullName));
        using var music = new MusicManagement(_target, provider, _root.FullName, (_, path, _) => { _refreshes.Add(path); return Task.FromResult(true); }, _clock,
            NullLogger<MusicManagement>.Instance);
        var controller = new MusicManagementController(music, null!)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.Request.Headers.Authorization = "MediaBrowser synthetic";
        using var body = new MemoryStream(Audio());
        controller.Request.Body = body;
        controller.Request.ContentLength = body.Length;
        var review = Assert.IsType<MusicReview>(Assert.IsType<JsonResult>(
            await controller.Review(Profile, Binding, Song, default)).Value);
        Assert.Equal("new", review.State);
        Assert.Empty(store.EnumerateFileSystemInfos());
        var result = await controller.Import(Profile, Binding, Song, review.ReviewId!, review.Sha256, true, default);
        Assert.Equal(new MusicReceipt("imported", true), Assert.IsType<JsonResult>(result).Value);
        Assert.Equal(Audio(), await File.ReadAllBytesAsync(Path.Combine(store.FullName, Song)));
        Assert.False(Directory.Exists(_target.Current.Mount));
        body.Position = 0;
        var retry = Assert.IsType<MusicReview>(Assert.IsType<JsonResult>(
            await controller.Review(Profile, Binding, Song, default)).Value);
        Assert.Equal("duplicate", retry.State);
        Assert.Null(retry.ReviewId);
    }

    [Theory]
    [InlineData("ro,nosuid", "cloud:Music", true)]
    [InlineData("rw,nosuid", "cloud:Music", false)]
    [InlineData("ro,rw", "cloud:Music", false)]
    [InlineData("ro", "other:Music", false)]
    public void ManagementRequiresTheExpectedReadOnlyMount(string flags, string source, bool allowed)
    {
        var line = $"55 32 0:52 / /music {flags} - fuse.rclone {source} rw";
        var result = LinuxCloudMountProbe.InspectMountInfo([line], "/music", "cloud:Music", null, requireReadOnly: true);
        Assert.Equal(allowed, result.Owned);
    }

    [Fact]
    public async Task PrivateReviewPublishesOnceAndNeverWritesToMount()
    {
        var review = await Review();
        Assert.Equal("new", review.State);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Audio())), review.Sha256);
        Assert.Empty(_cloud.Files);
        Assert.Equal(Audio().Length, (await Status()).StagedBytes);
        Assert.Equal(review.ReviewId + ".part", Path.GetFileName(Assert.Single(Directory.GetFiles(Stage))));
        Assert.Equal(new MusicReceipt("imported", true), await Publish(review));
        Assert.Equal(review.Sha256, _cloud.Files[Song]);
        var status = await Status();
        Assert.Equal(0, status.StagedBytes);
        Assert.Equal(Song, Assert.Single(status.History).Path);
        Assert.Empty(Directory.GetFiles(Stage, "*.part"));
        Assert.False(Directory.Exists(_target.Current.Mount));
        Assert.Empty(_refreshes);
        await Assert.ThrowsAsync<MusicFailure>(() => Publish(review));
        Assert.Equal(1, _cloud.Writes);
    }

    [Fact]
    public async Task ChangedOrUnownedReviewCannotPublish()
    {
        var review = await Review();
        foreach (var field in new[] { "owner", "profile", "binding", "id", "path", "hash", "writer" })
        {
            var failure = await Assert.ThrowsAsync<MusicFailure>(() => _service.PublishAsync(
                field == "owner" ? "other" : Owner, field == "id" ? "invalid" : review.ReviewId!,
                field == "profile" ? "other" : Profile, field == "binding" ? "stale" : Binding,
                field == "path" ? "renamed.wav" : Song, field == "hash" ? "changed" : review.Sha256,
                field != "writer", default));
            Assert.Equal(field == "writer" ? "exclusive-writer-required" : "review-expired", failure.Message);
        }
        Assert.Equal(0, _target.Leases);
        Assert.Empty(_cloud.Files);
        await Publish(review);
    }

    [Fact]
    public async Task ReboundProfileAtCommitCannotRedirectAReviewedObject()
    {
        var review = await Review();
        _target.Current = _target.Current with { Root = "fixture:Other" };
        await Assert.ThrowsAsync<MusicFailure>(() => Publish(review));
        Assert.Empty(_cloud.Files);
        Assert.Empty((await Status()).History);
    }

    [Fact]
    public async Task ShortOrOversizedBodiesNeverReachProviderAndLeaveNoStagedData()
    {
        foreach (var length in new[] { 0L, Audio().Length - 1, Audio().Length + 1, MusicManagement.MaxFile + 1 })
            await Assert.ThrowsAsync<MusicFailure>(() => Review(length: length));
        Assert.Empty(Directory.GetFiles(Stage));
        Assert.Equal(0, _cloud.Inspections);
    }

    [Fact]
    public async Task OnlyOwnerCanDiscardAndExpiredReviewIsPruned()
    {
        var review = await Review();
        await _service.DiscardAsync("other", review.ReviewId!, default);
        Assert.Equal(Audio().Length, (await Status()).StagedBytes);
        await _service.DiscardAsync(Owner, review.ReviewId!, default);
        await Assert.ThrowsAsync<MusicFailure>(() => Publish(review));
        Assert.Empty(Directory.GetFiles(Stage));

        var next = await Review();
        _clock.Advance(120);
        await _service.TickAsync(default);
        await Assert.ThrowsAsync<MusicFailure>(() => Publish(next));
        Assert.Empty(Directory.GetFiles(Stage));
        Assert.Empty(_cloud.Files);
    }

    [Fact]
    public async Task LostAcknowledgementKeepsReviewAndRetryVerifiesWithoutRewriting()
    {
        var review = await Review();
        _cloud.LoseAcknowledgement = true;
        await Assert.ThrowsAsync<IOException>(() => Publish(review));
        Assert.Equal(1, _cloud.Writes);
        Assert.Empty((await Status()).History);
        Assert.Empty(_refreshes);
        Assert.Equal(Audio().Length, (await Status()).StagedBytes);
        await Publish(review);
        Assert.Equal(1, _cloud.Writes);
        Assert.Single((await Status()).History);
        Assert.Equal(0, (await Status()).StagedBytes);
    }

    [Fact]
    public async Task FailedVerificationNeverRecordsSuccessOrQueuesRefresh()
    {
        var review = await Review();
        _cloud.CorruptNextWrite = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => Publish(review));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Publish(review));
        Assert.Equal(1, _cloud.Writes);
        Assert.Empty((await Status()).History);
        _clock.Advance(10);
        await _service.TickAsync(default);
        Assert.Empty(_refreshes);
        await _service.DiscardAsync(Owner, review.ReviewId!, default);
        Assert.Single(_cloud.Files);
    }

    [Fact]
    public async Task DeduplicationRechecksHistoryAndDoesNotTrustAStaleReceipt()
    {
        await Publish(await Review());
        var duplicate = await Review();
        Assert.Equal("duplicate", duplicate.State);
        Assert.Null(duplicate.ReviewId);
        var conflict = await Review(sample: 1);
        Assert.Equal("conflict", conflict.State);
        Assert.Null(conflict.ReviewId);
        var renamed = await Review("Elsewhere.wav");
        Assert.Equal("duplicate", renamed.State);
        Assert.Equal(Song, renamed.PreviousPath);
        Assert.Null(renamed.ReviewId);
        Assert.Equal(0, (await Status()).StagedBytes);
        _cloud.Files.Clear();
        var replacement = await Review("Elsewhere.wav");
        Assert.Equal("new", replacement.State);
        Assert.NotNull(replacement.ReviewId);
    }

    [Fact]
    public async Task DuplicateAcrossOutstandingReviewsIsCaughtUnderLeaseBeforeSecondCopy()
    {
        const string other = "Other/Album/02.wav";
        var first = await Review();
        var second = await Review(other);
        Assert.Equal("new", second.State);
        await Publish(first);
        Assert.Equal(new MusicReceipt("duplicate", false), await Publish(second, other));
        Assert.Equal(1, _cloud.Writes);
        Assert.Single(_cloud.Files);
        Assert.Equal(0, (await Status()).StagedBytes);
        Assert.Single((await Status()).History);
        _clock.Advance(7);
        await _service.TickAsync(default);
        Assert.Equal(Song, Assert.Single(_refreshes));
    }

    [Fact]
    public async Task TwoReviewsForTheSameFileProduceOneRecordAndOneWrite()
    {
        var first = await Review();
        var second = await Review();
        await Publish(first);
        await Publish(second);
        Assert.Equal(1, _cloud.Writes);
        Assert.Single((await Status()).History);
    }

    [Fact]
    public async Task SharedLyricsAreAllowedAlongsideDifferentTracks()
    {
        foreach (var path in new[] { "Artist/Album/01.lrc", "Artist/Live/03.lrc" })
        {
            using var stream = new MemoryStream("[00:00.01]Instrumental"u8.ToArray());
            var review = await _service.ReviewAsync(Owner, Profile, Binding, path, stream, stream.Length, default);
            Assert.Equal("new", review.State);
            await Publish(review, path);
        }
        Assert.Equal(2, _cloud.Writes);
    }

    [Fact]
    public async Task HistorySurvivesRestartButAnUnpublishedReviewDoesNot()
    {
        await Publish(await Review());
        var pending = await Review("Pending.wav", 2);
        using var restarted = new MusicManagement(_target, _cloud, _root.FullName, (_, path, _) => { _refreshes.Add(path); return Task.FromResult(true); }, _clock,
            NullLogger<MusicManagement>.Instance);
        restarted.RestorePending();
        await restarted.TickAsync(default);
        Assert.Equal(Song, Assert.Single(_refreshes));
        var status = await restarted.StatusAsync(Profile, default);
        Assert.Equal(Song, Assert.Single(status.History).Path);
        await Assert.ThrowsAsync<MusicFailure>(() => restarted.PublishAsync(Owner, pending.ReviewId!, Profile,
            Binding, "Pending.wav", pending.Sha256, true, default));
        Assert.Single(_cloud.Files);
    }

    [Fact]
    public void DirectoryFlushRequiresManagedServiceAndExactReadOnlyMount()
    {
        var t = _target.Current;
        var unit = $"slipmat-vfs-{Guid.NewGuid():N}.service";
        var group = "0::/system.slice/" + unit;
        const string exe = "/usr/bin/rclone";
        string[] args = [exe, "mount", t.Root, t.Mount, "--read-only", "--devname=" + t.Root];
        Assert.True(MusicDirectoryCache.Matches(t, unit, group, exe, args));
        Assert.False(MusicDirectoryCache.Matches(t, unit, group, exe, [.. args, "--read-only=false"]));
        Assert.False(MusicDirectoryCache.Matches(t, unit, group, "/bin/other", args));
        Assert.False(MusicDirectoryCache.Matches(t, unit, "foreign", exe, args));
        Assert.False(MusicDirectoryCache.Matches(t with { Mount = "/other" }, unit, group, exe, args));
    }

    [Fact]
    public async Task DelayedVisibilityRetriesWithoutRepublishing()
    {
        int calls = 0;
        using var worker = new MusicManagement(_target, _cloud, _root.FullName, (_, _, _) => Task.FromResult(++calls > 1),
            _clock, NullLogger<MusicManagement>.Instance);
        using var stream = new MemoryStream(Audio());
        var r = await worker.ReviewAsync(Owner, Profile, Binding, Song, stream, stream.Length, default);
        await worker.PublishAsync(Owner, r.ReviewId!, Profile, Binding, Song, r.Sha256, true, default);
        await worker.TickAsync(default);
        Assert.Equal("pending", Assert.Single((await Status()).History).IndexState);
        _clock.Advance(1);
        await worker.TickAsync(default);
        Assert.Equal("indexed", Assert.Single((await Status()).History).IndexState);
        Assert.Equal(1, _cloud.Writes);
    }

    [Fact]
    public async Task IndexesEachTrackPromptlyAndSkipsChangedTarget()
    {
        const string second = "Artist/Album/02.wav";
        const string other = "Other/Album/01.wav";
        await Publish(await Review());
        await Publish(await Review(other, 2), other);
        _clock.Advance(4);
        await Publish(await Review(second, 1), second);
        _clock.Advance(2);
        await _service.TickAsync(default);
        Assert.Equal([Song, other, second], _refreshes);
        Assert.All((await Status()).History, h => Assert.Equal("indexed", h.IndexState));
        await _service.TickAsync(default);
        await Publish(await Review("Extra.wav", 3), "Extra.wav");
        _target.Current = _target.Current with { Binding = new string('b', 64) };
        _clock.Advance(7);
        await _service.TickAsync(default);
        Assert.Equal(3, _refreshes.Count);
        Assert.Empty((await Status()).History);
    }

    [Fact]
    public void MigrationGuardAcceptsObservedPromotedMusicButRejectsUnstableCustodyAndCertification()
    {
        const string id = "77777777777777777777777777777777";
        var intent = new CloudMaintenanceIntent(id, CloudMaintenanceDirection.Promote, CloudMaintenancePhase.Stable,
            "source", "mounted", new(_target.Current.Library.ToString("N"), "Music", _target.Current.Mount, "backup",
                Profile, "fixture", "Music", new string('e', 64), "verified", new string('f', 64)));
        var job = new CloudMigrationJob(id, Profile, "Music", CloudMigrationDirections.LocalToVfs,
            CloudMigrationPhases.ReadyToFinalize, "ready", _target.Current.Mount, null, "backup", "fixture", "Music",
            "", false, "verified", _clock.GetUtcNow(), _clock.GetUtcNow(), Maintenance: intent, VfsCertificationState: "observing");
        Assert.True(MusicLibraryTarget.AllowsImport(job));
        Assert.False(MusicLibraryTarget.AllowsImport(job with { Maintenance = null }));
        Assert.False(MusicLibraryTarget.AllowsImport(job with { VfsCertificationState = "passed" }));
        Assert.False(MusicLibraryTarget.AllowsImport(job with { VfsCertificationState = "unexpected" }));
        Assert.False(MusicLibraryTarget.AllowsImport(job with { Maintenance = intent with { Direction = CloudMaintenanceDirection.Rollback } }));
        Assert.False(MusicLibraryTarget.AllowsImport(job with { Direction = CloudMigrationDirections.VfsToLocal }));
        Assert.False(MusicLibraryTarget.AllowsImport(job with { Maintenance = intent with { Phase = CloudMaintenancePhase.Mounted } }));
        foreach (var phase in new[] { CloudMigrationPhases.Copying, CloudMigrationPhases.Failed,
            CloudMigrationPhases.QueuedConflictRecovery, CloudMigrationPhases.RollingBack, CloudMigrationPhases.Finalizing })
            Assert.False(MusicLibraryTarget.AllowsImport(job with { Phase = phase }));
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(int minutes) => _now = _now.AddMinutes(minutes);
    }

    private sealed class Target(MusicTarget current) : IMusicLibraryTarget
    {
        public MusicTarget Current = current;
        public bool Held;
        public int Leases;

        public Task CheckImportAsync(MusicTarget target, CancellationToken ct) => Task.CompletedTask;

        public Task<MusicTarget> ResolveAsync(string profile, CancellationToken ct)
        {
            Assert.Equal(Current.Profile, profile);
            return Task.FromResult(Current);
        }

        public async Task<T> ExclusiveAsync<T>(MusicTarget target, Func<Task<T>> write, CancellationToken ct)
        {
            if (target != Current) throw new MusicFailure("profile-changed");
            Assert.False(Held);
            Held = true;
            Leases++;
            try { return await write(); }
            finally { Held = false; }
        }
    }

    private sealed class Provider(Target target) : IMusicImportProvider
    {
        public readonly Dictionary<string, string> Files = [];
        public int Writes;
        public int Inspections;
        public bool LoseAcknowledgement;
        public bool CorruptNextWrite;

        public Task<string> InspectAsync(string root, string relativePath, string sha256, long size, CancellationToken ct)
        {
            Assert.Equal(Remote, root);
            Inspections++;
            return Task.FromResult(!Files.TryGetValue(relativePath, out var value) ? "new" :
                value == sha256 ? "duplicate" : "conflict");
        }

        public async Task PublishAsync(string root, string relativePath, string localFile, string sha256, long size, CancellationToken ct)
        {
            Assert.True(target.Held);
            Assert.Equal(Remote, root);
            var bytes = await File.ReadAllBytesAsync(localFile, ct);
            Assert.Equal(size, bytes.LongLength);
            Assert.Equal(sha256, Convert.ToHexStringLower(SHA256.HashData(bytes)));
            if (Files.TryAdd(relativePath, CorruptNextWrite ? "corruption" : sha256)) Writes++;
            if (LoseAcknowledgement)
            {
                LoseAcknowledgement = false;
                throw new IOException("lost acknowledgment");
            }
            if (Files[relativePath] != sha256) throw new InvalidOperationException("music-import-verification-failed");
        }
    }

    public void Dispose()
    {
        _service.Dispose();
        _root.Delete(true);
    }
}
