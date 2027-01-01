using System.Reflection;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.AudioGateway.Api;
using Jellyfin.Plugin.AudioGateway.Models;
using Jellyfin.Plugin.AudioGateway.Services;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.AudioGateway.Tests;

public sealed class MusicCatalogTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("music-catalog-");
    private readonly MusicManagement _music;
    private readonly MusicCatalog _catalog;
    private readonly MusicTarget _target;
    private readonly FakeLibrary _library;
    private readonly FakeProjection _projection;
    private Audio Track => _library.Track;
    private MusicEntry Current => MusicCatalog.Describe(Track, _target);
    private MusicEdit Edit => new(_target.Profile, Track.Id, Current.Revision, "  New title  ", 2, 2001);

    public MusicCatalogTests()
    {
        _target = new MusicTarget("fixture", Guid.NewGuid(), Path.Combine(_root.FullName, "Music"),
            "fixture:Music", new string('a', 64), Path.Combine(_root.FullName, "cache"), 1L << 30);
        _music = new MusicManagement(new Target(_target), null!, _root.FullName, (_, _, _) => throw new NotSupportedException(),
            TimeProvider.System, NullLogger<MusicManagement>.Instance);
        var library = DispatchProxy.Create<ILibraryManager, FakeLibrary>();
        _library = (FakeLibrary)(object)library;
        _library.Folder = new CollectionFolder { Id = _target.Library, Name = "Music" };
        _library.Track = new Audio
        {
            Id = Guid.NewGuid(), Name = "Old title", Path = Path.Combine(_target.Mount, "A", "B", "01.flac"),
            Artists = ["A"], Album = "B", IndexNumber = 1, ProductionYear = 1999
        };
        _library.Album = new MusicAlbum
        {
            Id = Guid.NewGuid(), Name = "Album title", Path = Path.Combine(_target.Mount, "A", "B"),
            AlbumArtists = ["Album artist"], Artists = ["Track artist"], IndexNumber = 7,
            ProductionYear = 1999, RunTimeTicks = 90000000
        };
        var projection = DispatchProxy.Create<ICloudLibraryProjection, FakeProjection>();
        _projection = (FakeProjection)projection;
        _catalog = new MusicCatalog(_music, library, projection);
    }

    [Fact]
    public void ValidatesOnlyEditableFieldsAndPermitsClearingOptionalValues()
    {
        var edit = Edit;
        MusicCatalog.Validate(edit with { Track = null, Year = null });
        MusicCatalog.Validate(edit with { Title = new string('t', 256), Track = 9999, Year = 1 });
        foreach (var invalid in new[]
        {
            edit with { Id = Guid.Empty }, edit with { Title = "  " }, edit with { Title = "a\tb" },
            edit with { Title = new string('t', 257) }, edit with { Track = 0 }, edit with { Track = 10000 },
            edit with { Year = -1 }, edit with { Year = 10000 }
        })
            Assert.Equal("invalid-edit", Assert.Throws<MusicFailure>(() => MusicCatalog.Validate(invalid)).Message);
    }

    [Fact]
    public async Task SearchQueriesOnlyAudioInTheSelectedLibraryAndReturnsRelativePaths()
    {
        var result = Assert.Single(await _catalog.SearchAsync(_target.Profile, "  Old title  ", default));
        Assert.Equal(Current, result);
        Assert.Equal(Path.Combine("A", "B", "01.flac"), result.Path);
        var query = Assert.IsType<InternalItemsQuery>(_library.Query);
        Assert.Equal(_target.Library, query.ParentId);
        Assert.Equal(BaseItemKind.Audio, Assert.Single(query.IncludeItemTypes));
        Assert.True(query.Recursive);
        Assert.Equal(30, query.Limit);
        Assert.Equal("Old title", query.SearchTerm);
    }

    [Fact]
    public async Task AlbumSearchAndEditAreExplicitScopedAndPreserveTrackAndDuration()
    {
        var controller = Controller();
        controller.Request.Headers["Authorization"] = "synthetic";
        var results = Assert.IsType<JsonResult>(await controller.Search(_target.Profile, "Album", default, albumEdit: true));
        var entry = Assert.Single(Assert.IsType<MusicEntry[]>(results.Value));
        Assert.Equal(_library.Album.Id, entry.Id);
        Assert.Equal("Album artist", entry.Artist);
        Assert.Equal("Album title", entry.Title);
        Assert.Null(entry.Track);
        Assert.Equal(Path.Combine("A", "B"), entry.Path);
        Assert.Equal(BaseItemKind.MusicAlbum, Assert.Single(_library.Query!.IncludeItemTypes));
        Assert.Equal(_target.Library, _library.Query.ParentId);

        var request = new MusicEdit(_target.Profile, entry.Id, entry.Revision, "  New album  ", null, 2002, true);
        var trackBefore = Current;
        var response = Assert.IsType<JsonResult>(await controller.Edit(request, default));
        var saved = Assert.IsType<MusicEntry>(response.Value);
        Assert.Equal(_target.Library, _library.Query!.ParentId);
        Assert.Equal(entry.Id, Assert.Single(_library.Query.ItemIds));
        Assert.Equal("New album", saved.Title);
        Assert.Equal(2002, saved.Year);
        Assert.Null(saved.Track);
        Assert.NotEqual(entry.Revision, saved.Revision);
        Assert.Equal(7, _library.Album.IndexNumber);
        Assert.Equal(90000000, _library.Album.RunTimeTicks);
        Assert.Equal(trackBefore, Current);
        await ExpectFailure(request, "catalog-changed");

        var found = Assert.Single(await _catalog.SearchAsync(_target.Profile, "New album", default, albumEdit: true));
        var prior = Assert.Single(found.Snapshots!);
        Assert.Equal(entry.Title, prior.Title);
        Assert.Null(prior.Track);
        var restored = await _catalog.EditAsync(request with
        {
            Revision = found.Revision, Title = prior.Title, Year = prior.Year
        }, default);
        Assert.Equal(entry.Title, restored.Title);
        Assert.Equal(entry.Year, restored.Year);
        Assert.Equal(2, _library.Updates);
    }

    [Fact]
    public async Task RejectsWrongKindAlbumTrackNumberAndUnscopedAlbumId()
    {
        var album = MusicCatalog.Describe(_library.Album, _target);
        var edit = new MusicEdit(_target.Profile, album.Id, album.Revision, "Changed", null, null, true);
        await ExpectFailure(edit with { Track = 1 }, "invalid-edit");
        await ExpectFailure(edit with { AlbumEdit = false }, "outside-library");
        await ExpectFailure(Edit with { AlbumEdit = true, Track = null }, "outside-library");
        _library.AlbumInScope = false;
        await ExpectFailure(edit, "outside-library");
        _library.AlbumInScope = true;
        _library.Album.Path = _target.Mount + ".foreign/album";
        await ExpectFailure(edit, "outside-library");
        Assert.Equal(0, _library.Updates);
    }

    [Fact]
    public async Task AlbumWaitsForIndexerAndChecksRevisionUnderSharedLock()
    {
        var album = MusicCatalog.Describe(_library.Album, _target);
        var edit = new MusicEdit(_target.Profile, album.Id, album.Revision, "Changed", null, null, true);
        Task<MusicEntry> pending;
        await MusicCatalog.WriteLock.WaitAsync();
        try
        {
            pending = _catalog.EditAsync(edit, default);
            Assert.False(pending.IsCompleted);
            _library.Album.DateLastSaved = _library.Album.DateLastSaved.AddMinutes(1);
        }
        finally { MusicCatalog.WriteLock.Release(); }
        Assert.Equal("catalog-changed", (await Assert.ThrowsAsync<MusicFailure>(() => pending)).Message);
        Assert.Equal(0, _library.Updates);

        var before = MusicCatalog.Describe(_library.Album, _target);
        _library.FailUpdate = true;
        await Assert.ThrowsAsync<IOException>(() => _catalog.EditAsync(edit with { Revision = before.Revision }, default));
        Assert.Equal(before, MusicCatalog.Describe(_library.Album, _target));
        Assert.Equal(7, _library.Album.IndexNumber);
    }

    private async Task<MusicEntry> AlbumEntry() =>
        Assert.Single(await _catalog.SearchAsync(_target.Profile, "Album", default, albumEdit: true));

    private MusicEdit AlbumEdit(MusicEntry album, bool? protect) =>
        new(_target.Profile, album.Id, album.Revision, "Protected title", null, 2005, true, protect);

    [Theory]
    [InlineData(2005)]
    [InlineData(null)]
    public async Task ProviderRestoresOnlyProtectedFieldsAndRespectsOptOut(int? year)
    {
        var provider = new MusicAlbumMetadataProvider(_music);
        var album = _library.Album;
        album.LockedFields = [MetadataField.Overview];
        album.PremiereDate = new DateTime(1999, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var original = await AlbumEntry();
        Assert.Null(original.ProtectAlbumEdits);
        var saved = await _catalog.EditAsync(AlbumEdit(original, true) with { Year = year }, default);
        Assert.True(saved.ProtectAlbumEdits);
        Assert.True((await AlbumEntry()).ProtectAlbumEdits);
        album.Name = "Original tag";
        album.ProductionYear = 1999;
        Assert.True(provider.HasChanged(album, null!));
        Assert.Equal(ItemUpdateType.MetadataEdit, await provider.FetchAsync(album, null!, default));
        Assert.Equal(saved.Title, album.Name);
        Assert.Equal(year, album.ProductionYear);
        Assert.Equal(1999, album.PremiereDate?.Year);
        Assert.Equal(MetadataField.Overview, Assert.Single(album.LockedFields));
        Assert.False(album.IsLocked);
        Assert.Equal(90000000, album.RunTimeTicks);
        Assert.False(provider.HasChanged(album, null!));
        Assert.Equal(ItemUpdateType.None, await provider.FetchAsync(album, null!, default));
        Assert.Equal(1, _library.Updates);

        var legacy = await _catalog.EditAsync(AlbumEdit(saved, null) with { Year = year }, default);
        Assert.True(legacy.ProtectAlbumEdits);
        var disabled = await _catalog.EditAsync(AlbumEdit(legacy, false) with { Year = year }, default);
        Assert.False(disabled.ProtectAlbumEdits);
        Assert.False((await AlbumEntry()).ProtectAlbumEdits);
        Assert.NotEqual(legacy.Revision, disabled.Revision);
        await ExpectFailure(AlbumEdit(legacy, true), "catalog-changed");
        album.Name = "From tags";
        Assert.Equal(ItemUpdateType.None, await provider.FetchAsync(album, null!, default));
        Assert.Equal("From tags", album.Name);
        await ExpectFailure(Edit with { ProtectAlbumEdits = false }, "invalid-edit");
    }

    [Fact]
    public async Task ProtectionFollowsScopeAndFailedEditsRestoreThePreviousSetting()
    {
        var provider = new MusicAlbumMetadataProvider(_music);
        var album = _library.Album;
        var original = await AlbumEntry();
        _library.FailUpdate = true;
        await Assert.ThrowsAsync<IOException>(() => _catalog.EditAsync(AlbumEdit(original, true), default));
        Assert.Equal(original.Revision, (await AlbumEntry()).Revision);
        Assert.Null(_music.AlbumProtection(album.Id));
        _library.FailUpdate = false;
        var saved = await _catalog.EditAsync(AlbumEdit(original, true), default);
        _library.FailUpdate = true;
        await Assert.ThrowsAsync<IOException>(() => _catalog.EditAsync(AlbumEdit(saved, false), default));
        Assert.Equal(saved.Revision, (await AlbumEntry()).Revision);

        album.Name = "Derived title";
        var protection = Assert.IsType<MusicAlbumProtection>(_music.AlbumProtection(album.Id));
        foreach (var other in new[]
        {
            protection with { Profile = "other" }, protection with { Library = Guid.NewGuid() },
            protection with { Mount = "/elsewhere" }, protection with { Binding = "changed" },
            protection with { Id = Guid.NewGuid() }, protection with { Path = "/changed" },
            protection with { Year = 10000 }, protection with { Title = " " }
        })
        {
            _music.SaveAlbumProtection(album.Id, other);
            Assert.Equal(ItemUpdateType.None, await provider.FetchAsync(album, null!, default));
            Assert.Equal("Derived title", album.Name);
        }
        _music.SaveAlbumProtection(album.Id, protection);
        album.IsLocked = true;
        Assert.False(provider.HasChanged(album, null!));
        Assert.Equal(ItemUpdateType.None, await provider.FetchAsync(album, null!, default));
    }

    [Fact]
    public async Task RefreshRechecksOptOutAfterWaitingForWriteLock()
    {
        var provider = new MusicAlbumMetadataProvider(_music);
        var album = _library.Album;
        await _catalog.EditAsync(AlbumEdit(await AlbumEntry(), true), default);
        album.Name = "Tag";
        await MusicCatalog.WriteLock.WaitAsync();
        Task<ItemUpdateType> pending;
        try
        {
            pending = provider.FetchAsync(album, null!, default);
            Assert.False(pending.IsCompleted);
            _music.SaveAlbumProtection(album.Id, _music.AlbumProtection(album.Id)! with { Enabled = false });
        }
        finally { MusicCatalog.WriteLock.Release(); }
        Assert.Equal(ItemUpdateType.None, await pending);
        Assert.Equal("Tag", album.Name);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("[{},{}]")]
    [InlineData(null)]
    public async Task BadOrMissingOverrideDoesNotBreakRefresh(string? data)
    {
        var provider = new MusicAlbumMetadataProvider(_music);
        var album = _library.Album;
        await _catalog.EditAsync(AlbumEdit(await AlbumEntry(), true), default);
        var path = Path.Combine(_root.FullName, "music-management", $"album-{album.Id:N}.json");
        if (data is null) File.Delete(path);
        else File.WriteAllText(path, data);
        album.Name = "From tags";
        Assert.False(provider.HasChanged(album, null!));
        Assert.Equal(ItemUpdateType.None, await provider.FetchAsync(album, null!, default));
        Assert.Equal("From tags", album.Name);
    }

    [Fact]
    public async Task InvalidSearchDoesNotEnumerateTheLibrary()
    {
        foreach (var query in new[] { " ", " a ", new string('x', 121) })
            Assert.Equal("invalid-query", (await Assert.ThrowsAsync<MusicFailure>(() =>
                _catalog.SearchAsync(_target.Profile, query, default))).Message);
        Assert.Null(_library.Query);
    }

    [Fact]
    public async Task RejectsMissingItemsAndPathsOutsideTheSelectedMountBeforeUpdating()
    {
        var request = Edit;
        await ExpectFailure(request with { Id = Guid.NewGuid() }, "outside-library");
        foreach (var path in new[]
        {
            "relative.flac", _target.Mount + ".backup/song.flac", _target.Mount + "/../Elsewhere/song.flac",
            _target.Mount, Path.Combine(_root.FullName, "music", "song.flac")
        })
        {
            Track.Path = path;
            await ExpectFailure(request, "outside-library");
        }
        Assert.Equal(0, _library.Updates);
    }

    [Fact]
    public async Task RevisionBindsProfilePathIdAndEditableValuesAndRejectsStaleEdits()
    {
        var request = Edit;
        Assert.Equal(request.Revision, Current.Revision);
        Assert.NotEqual(request.Revision, MusicCatalog.Describe(Track, _target with { Binding = "different" }).Revision);
        Track.Id = Guid.NewGuid();
        Assert.NotEqual(request.Revision, Current.Revision);
        Track.Id = request.Id;
        Track.Path = Path.Combine(_target.Mount, "A", "B", "01.FLAC");
        await ExpectFailure(request, "catalog-changed");
        request = Edit;
        Track.Name = "Another editor";
        await ExpectFailure(request, "catalog-changed");
        request = Edit;
        Track.IndexNumber = 3;
        await ExpectFailure(request, "catalog-changed");
        request = Edit;
        Track.ProductionYear = 2020;
        await ExpectFailure(request, "catalog-changed");
        request = Edit;
        Track.DateLastSaved = Track.DateLastSaved.AddMinutes(1);
        await ExpectFailure(request, "catalog-changed");
        Assert.Equal("Another editor", Track.Name);
        Assert.Equal(0, _library.Updates);
    }

    [Fact]
    public async Task WillNotUpdateWhileScanningOrWhenMetadataCanBeWrittenBesideMedia()
    {
        _projection.Scanning = true;
        await ExpectFailure(Edit, "catalog-busy");
        _projection.Scanning = false;
        _projection.Policy = _projection.Policy! with { SaveLocalMetadata = true };
        await ExpectFailure(Edit, "catalog-busy");
        _projection.Policy = null;
        await ExpectFailure(Edit, "catalog-busy");
        Assert.Equal(0, _library.Updates);
    }

    [Fact]
    public async Task FailedPersistenceRestoresAllEditedValuesAndSuccessfulSaveChangesRevision()
    {
        var before = Current;
        var request = Edit;
        _library.FailUpdate = true;
        await Assert.ThrowsAsync<IOException>(() => _catalog.EditAsync(request, default));
        Assert.Equal(before, Current);
        _library.FailUpdate = false;
        var after = await _catalog.EditAsync(request, default);
        Assert.Equal("New title", after.Title);
        Assert.Equal(request.Year, after.Year);
        Assert.Equal(request.Track, after.Track);
        Assert.Equal(before.Path, after.Path);
        Assert.Equal(before.Id, after.Id);
        Assert.NotEqual(before.Revision, after.Revision);
        await ExpectFailure(request, "catalog-changed");
        Assert.Equal(2, _library.Updates);
    }

    [Fact]
    public async Task EarlierFieldsCanBeReviewedAndRestoredWithCurrentRevision()
    {
        var original = Current;
        await _catalog.EditAsync(Edit, default);
        var found = Assert.Single(await _catalog.SearchAsync(_target.Profile, "New title", default));
        var old = Assert.Single(found.Snapshots!);
        Assert.Equal(original.Title, old.Title);
        var restored = await _catalog.EditAsync(new MusicEdit(_target.Profile, found.Id, found.Revision,
            old.Title, old.Track, old.Year), default);
        Assert.Equal(original.Title, restored.Title);
        Assert.Equal(original.Year, restored.Year);
        Assert.Equal(original.Track, restored.Track);
        Assert.Equal("New title", restored.Snapshots![0].Title);
    }

    [Fact]
    public void AllMusicEndpointsRequireElevationAndReviewsLimitRawUploadSize()
    {
        var controller = typeof(MusicManagementController);
        Assert.Equal(Policies.RequiresElevation, controller.GetCustomAttribute<AuthorizeAttribute>()?.Policy);
        Assert.True(controller.GetCustomAttribute<ResponseCacheAttribute>()?.NoStore);
        Assert.Null(controller.GetCustomAttribute<AllowAnonymousAttribute>());
        foreach (var method in controller.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly))
            Assert.Null(method.GetCustomAttribute<AllowAnonymousAttribute>());
        var review = controller.GetMethod(nameof(MusicManagementController.Review))!;
        var limit = Assert.IsAssignableFrom<IRequestSizeLimitMetadata>(review.GetCustomAttribute<RequestSizeLimitAttribute>());
        Assert.Equal(256L << 20, limit.MaxRequestBodySize);
        Assert.Equal("application/octet-stream", Assert.Single(review.GetCustomAttribute<ConsumesAttribute>()!.ContentTypes));
    }

    [Fact]
    public async Task QueryCredentialsCannotReplaceAnExplicitSingleSessionHeader()
    {
        var controller = Controller();
        var request = controller.Request;
        request.QueryString = new QueryString("?api_key=synthetic");
        Assert.IsType<ForbidResult>(await controller.Status(_target.Profile, default));
        Assert.IsType<ForbidResult>(await controller.Review(_target.Profile, _target.Binding, "song.flac", default));
        Assert.IsType<ForbidResult>(await controller.Import(_target.Profile, _target.Binding, "song.flac", "id", "hash", true, default));
        Assert.IsType<ForbidResult>(await controller.Discard("id", default));
        Assert.IsType<ForbidResult>(await controller.Search(_target.Profile, "song", default));
        Assert.IsType<ForbidResult>(await controller.Edit(Edit, default));
        request.Headers["Authorization"] = "   ";
        Assert.IsType<ForbidResult>(await controller.Status(_target.Profile, default));
        request.Headers["Authorization"] = new[] { "test-1", "test-2" };
        Assert.IsType<ForbidResult>(await controller.Status(_target.Profile, default));
        Assert.Equal(0, _library.Updates);
        Assert.Null(_library.Query);
    }

    [Fact]
    public async Task OversizeOrMissingLengthIsRejectedBeforeReadingAnyBody()
    {
        var controller = Controller();
        controller.Request.Headers["Authorization"] = "synthetic";
        using var stream = new MemoryStream([1, 2]);
        controller.Request.Body = stream;
        foreach (var size in new long?[] { null, 0, (256L << 20) + 1 })
        {
            controller.Request.ContentLength = size;
            var result = await controller.Review(_target.Profile, _target.Binding, "song.flac", default);
            var conflict = Assert.IsType<ConflictObjectResult>(result);
            Assert.Contains("invalid-size", conflict.Value!.ToString());
            Assert.Equal(0, stream.Position);
        }
    }

    [Fact]
    public async Task InternalFailuresExposeOnlyThePublicErrorCode()
    {
        var controller = Controller();
        controller.Request.Headers["Authorization"] = "synthetic";
        _library.FailUpdate = true;
        var result = Assert.IsType<ObjectResult>(await controller.Edit(Edit, default));
        Assert.Equal(502, result.StatusCode);
        Assert.Equal("{\"code\":\"provider-failed\"}", System.Text.Json.JsonSerializer.Serialize(result.Value));
        Assert.Equal(1, _library.Updates);
        Assert.Equal("Old title", Track.Name);
    }

    private MusicManagementController Controller() => new(_music, _catalog)
    {
        ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
    };

    private async Task ExpectFailure(MusicEdit edit, string code)
        => Assert.Equal(code, (await Assert.ThrowsAsync<MusicFailure>(() => _catalog.EditAsync(edit, default))).Message);

    private sealed class Target(MusicTarget target) : IMusicLibraryTarget
    {
        public MusicTarget? ResolveCatalog(string profile, string mount) =>
            profile == target.Profile && mount == target.Mount ? target : null;

        public Task CheckImportAsync(MusicTarget target, CancellationToken ct) => Task.CompletedTask;

        public Task<MusicTarget> ResolveAsync(string profile, CancellationToken ct)
        {
            Assert.Equal(target.Profile, profile);
            return Task.FromResult(target);
        }

        public Task<T> ExclusiveAsync<T>(MusicTarget current, Func<Task<T>> write, CancellationToken ct)
            => throw new InvalidOperationException("Catalog edits cannot publish files.");
    }

    public class FakeProjection : DispatchProxy
    {
        public bool Scanning { get; set; }
        public CloudLibraryScanPolicy? Policy { get; set; } = new(false, false, false, false, false, false, false, false, false, false);
        protected override object? Invoke(MethodInfo? method, object?[]? args) => method?.Name switch
        {
            "get_IsScanRunning" => Scanning,
            "CaptureScanPolicy" => Policy,
            _ => throw new NotSupportedException(method?.Name)
        };
    }

    public class FakeLibrary : DispatchProxy
    {
        public Audio Track { get; set; } = null!;
        public MusicAlbum Album { get; set; } = null!;
        public bool AlbumInScope { get; set; } = true;
        public CollectionFolder Folder { get; set; } = null!;
        public InternalItemsQuery? Query { get; set; }
        public int Updates { get; private set; }
        public bool FailUpdate { get; set; }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method?.Name)
            {
                case "GetItemById":
                    var id = (Guid)args![0]!;
                    return id == Folder.Id ? Folder : id == Track.Id ? Track : null;
                case "GetItemList":
                    Query = (InternalItemsQuery)args![0]!;
                    Assert.Equal(Folder.Id, Query.ParentId);
                    Assert.True(Query.Recursive);
                    BaseItem item = Assert.Single(Query.IncludeItemTypes) == BaseItemKind.MusicAlbum ? Album : Track;
                    if ((item == Album && !AlbumInScope) || (Query.ItemIds.Length > 0 && !Query.ItemIds.Contains(item.Id)))
                        return new List<BaseItem>();
                    return new List<BaseItem> { item };
                case "UpdateItemAsync":
                    Assert.True(args![0] == Track || args[0] == Album);
                    Assert.Equal(ItemUpdateType.MetadataEdit, args[2]);
                    Updates++;
                    return FailUpdate ? Task.FromException(new IOException("write failed")) : Task.CompletedTask;
                default: throw new NotSupportedException(method?.Name);
            }
        }
    }

    public void Dispose()
    {
        _music.Dispose();
        _root.Delete(true);
    }
}
