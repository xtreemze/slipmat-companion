using System.Reflection;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.AudioGateway.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.IO;
using Xunit;

namespace Jellyfin.Plugin.AudioGateway.Tests;

public sealed class MusicPathIndexerTests
{
    private const string Song = "Artist/Album/Track.flac";
    private readonly MusicTarget _target = new("id", Guid.NewGuid(), "/music", "root", "binding", "cache", 0);
    private readonly List<BaseItem> _items = [new Folder { Path = "/music", Id = Guid.NewGuid() }];
    private readonly List<string> _probes = [];
    private readonly MusicPathIndexer _indexer;
    private int _albumUpdates, _durationWrites;
    private bool _failWrite;
    private bool _visible = true, _exists = true, _collision;
    private readonly MusicCatalogTests.FakeProjection _projection;

    public MusicPathIndexerTests()
    {
        var policy = DispatchProxy.Create<ICloudLibraryProjection, MusicCatalogTests.FakeProjection>();
        _projection = (MusicCatalogTests.FakeProjection)policy;
        _indexer = new(Create<ILibraryManager>(), Create<IFileSystem>(), Create<IDirectoryService>(),
            Create<IProviderManager>(), policy);
    }

    [Fact]
    public async Task ResolvesOnlyMissingDescendantsAndReadsEachNewTrackOnce()
    {
        Assert.True(await _indexer.IndexAsync(_target, Song, default));
        Assert.Equal(["/music", "/music/Artist", "/music/Artist/Album", "/music/" + Song], _items.Select(i => i.Path));
        _items[^1].Name = "Edited";
        Assert.True(await _indexer.IndexAsync(_target, Song, default));
        Assert.True(await _indexer.IndexAsync(_target, "Artist/Album/Second.wav", default));
        Assert.Equal("Edited", _items[3].Name);
        Assert.Equal(5, _items.Count);
        Assert.Equal(1, _albumUpdates);
        Assert.Equal(["/music/" + Song, "/music/Artist/Album/Second.wav"], _probes);
    }

    [Fact]
    public async Task RecountsAlbumAfterEachImportIncludingDiscsWithoutReplacingEditsOrCountingRetries()
    {
        Assert.True(await _indexer.IndexAsync(_target, Song, default));
        var album = Assert.IsType<MusicAlbum>(_items[2]);
        Assert.Equal(5000, album.RunTimeTicks);
        album.Name = "Edited album title";
        _items[3].RunTimeTicks = 9000;
        Assert.True(await _indexer.IndexAsync(_target, "Artist/Album/Second.wav", default));
        Assert.Equal(14000, album.RunTimeTicks);
        const string third = "Artist/Album/Disc 2/Third.flac";
        Assert.True(await _indexer.IndexAsync(_target, third, default));
        Assert.Equal(19000, album.RunTimeTicks);
        var writes = _durationWrites;
        Assert.True(await _indexer.IndexAsync(_target, third, default));
        Assert.Equal(writes, _durationWrites);
        Assert.Equal("Edited album title", album.Name);
        Assert.Equal(1, _albumUpdates);
    }

    [Fact]
    public async Task IncompleteCatalogAndFailedSaveKeepPreviousTotalUntilRetry()
    {
        Assert.True(await _indexer.IndexAsync(_target, Song, default));
        var album = Assert.IsType<MusicAlbum>(_items[2]);
        _items[3].RunTimeTicks = null;
        const string second = "Artist/Album/Second.wav";
        Assert.False(await _indexer.IndexAsync(_target, second, default));
        Assert.Equal(5000, album.RunTimeTicks);
        _items[3].RunTimeTicks = 7000;
        _failWrite = true;
        await Assert.ThrowsAsync<IOException>(() => _indexer.IndexAsync(_target, second, default));
        Assert.Equal(5000, album.RunTimeTicks);
        _failWrite = false;
        Assert.True(await _indexer.IndexAsync(_target, second, default));
        Assert.Equal(12000, album.RunTimeTicks);
        Assert.Equal(2, _probes.Count);
    }

    [Fact]
    public async Task RetriesUntilScopedCatalogQueryFindsTheExactItem()
    {
        _visible = false;
        Assert.False(await _indexer.IndexAsync(_target, Song, default));
        _visible = true;
        Assert.True(await _indexer.IndexAsync(_target, Song, default));
        Assert.Single(_probes);
        Assert.Equal(4, _items.Count);
    }

    [Fact]
    public async Task BusyUnknownPolicyStaleMountAndIdCollisionDoNotCreateItems()
    {
        _projection.Scanning = true;
        Assert.False(await _indexer.IndexAsync(_target, Song, default));
        _projection.Scanning = false;
        _exists = false;
        Assert.False(await _indexer.IndexAsync(_target, Song, default));
        _exists = true;
        _collision = true;
        Assert.False(await _indexer.IndexAsync(_target, Song, default));
        _collision = false;
        _projection.Policy = null;
        Assert.False(await _indexer.IndexAsync(_target, Song, default));
        Assert.Single(_items);
    }

    [Fact]
    public async Task RejectsWrongParentAndTraversal()
    {
        _items.Add(new Folder { Id = Guid.NewGuid(), Path = "/music/Artist" });
        Assert.False(await _indexer.IndexAsync(_target, Song, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _indexer.IndexAsync(_target, "../track.wav", default));
        Assert.Equal(2, _items.Count);
        Assert.Empty(_probes);
    }

    private T Create<T>() where T : class
    {
        var proxy = DispatchProxy.Create<T, Adapter>();
        ((Adapter)(object)proxy).Call = Invoke;
        return proxy;
    }

    public class Adapter : DispatchProxy
    {
        public Func<string, object?[], object?> Call { get; set; } = null!;
        protected override object? Invoke(MethodInfo? method, object?[]? args) => Call(method!.Name, args!);
    }

    private object? Invoke(string method, object?[] args)
    {
        switch (method)
        {
            case "GetItemById":
                var id = (Guid)args[0]!;
                return id == _target.Library ? new CollectionFolder { Id = id, Name = "Music" } : _items.Find(i => i.Id == id);
            case "FindByPath": return _items.Find(i => i.Path == (string)args[0]!);
            case "Invalidate": return null;
            case "GetFileSystemInfo":
                var path = (string)args[0]!;
                return new FileSystemMetadata { FullName = path, IsDirectory = !Path.HasExtension(path), Exists = _exists };
            case "ResolvePath":
                Assert.Equal(CollectionType.music, args[3]);
                var info = (FileSystemMetadata)args[0]!;
                BaseItem item = !info.IsDirectory ? new Audio() : info.FullName == "/music/Artist/Album" ? new MusicAlbum() : new Folder();
                item.Path = info.FullName;
                item.Id = _collision ? _items[0].Id : Guid.NewGuid();
                item.SetParent((Folder)args[1]!);
                return item;
            case "CreateItems":
                var child = Assert.Single((IReadOnlyList<BaseItem>)args[0]!);
                Assert.Equal(((Folder)args[1]!).Id, child.ParentId);
                _items.Add(child);
                return null;
            case "RefreshSingleItem":
                var options = Assert.IsType<MetadataRefreshOptions>(args[1]);
                Assert.False(options.ReplaceAllMetadata);
                Assert.Equal(MetadataRefreshMode.None, options.ImageRefreshMode);
                if (args[0] is MusicAlbum album)
                {
                    Assert.Equal("/music/Artist/Album", album.Path);
                    Assert.Equal(MetadataRefreshMode.None, options.MetadataRefreshMode);
                    Assert.Single(_probes);
                    _albumUpdates++;
                    return Task.FromResult(ItemUpdateType.None);
                }
                var track = Assert.IsType<Audio>(args[0]);
                track.RunTimeTicks = 5000;
                _probes.Add(track.Path);
                return Task.FromResult(ItemUpdateType.None);
            case "UpdateItemAsync":
                Assert.Same(_items[2], args[0]);
                Assert.Same(_items[1], args[1]);
                Assert.Equal(ItemUpdateType.MetadataImport, args[2]);
                if (_failWrite) throw new IOException();
                _durationWrites++;
                return Task.CompletedTask;
            case "GetItemList":
                var query = Assert.IsType<InternalItemsQuery>(args[0]);

                Assert.Equal(BaseItemKind.Audio, Assert.Single(query.IncludeItemTypes));
                Assert.True(query.Recursive);
                if (query.ParentId == _items[2].Id)
                {
                    Assert.Null(query.Limit);
                    return _items.Where(i => i is Audio && i.Path.StartsWith("/music/Artist/Album/", StringComparison.Ordinal)).ToList();
                }
                Assert.Equal(_target.Library, query.ParentId);
                Assert.Equal(2, query.Limit);
                return _items.Where(i => _visible && i.Path == query.Path).ToList();
            default: throw new NotSupportedException(method);
        }
    }
}
