using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.IO;

namespace Jellyfin.Plugin.AudioGateway.Services;

/// <summary>Add just the path of a verified import. Validating the parent folder would
/// reconcile siblings too, including deleting entries missing from a stale VFS listing.</summary>
internal sealed class MusicPathIndexer(ILibraryManager library, IFileSystem files, IDirectoryService directories,
    IProviderManager providers, ICloudLibraryProjection projection)
{
    private readonly MusicDirectoryCache _cache = new();

    public async Task<bool> IndexAsync(MusicTarget target, string relativePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        MusicImportMedia.ValidatePath(relativePath);
        if (Path.GetExtension(relativePath).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".lrc")
            return false;

        // The collection is the query scope. Jellyfin parents items under its physical folder.
        if (projection.IsScanRunning || library.GetItemById<CollectionFolder>(target.Library) is not { } collection
            || projection.CaptureScanPolicy(collection.Name, target.Mount)?.SaveLocalMetadata != false
            || library.FindByPath(target.Mount, true) is not Folder parent
            || parent.Path != target.Mount || parent.Id == Guid.Empty)
            return false;

        var leaf = Path.Combine(target.Mount, relativePath);
        var file = files.GetFileSystemInfo(leaf);
        if (!file.Exists) _cache.TryFlush(target);
        if (!file.Exists || file.IsDirectory || file.FullName != leaf) return false;

        // The artist resolver can inspect its album directory. Clear cached descendants first.
        var entry = leaf;
        while (entry.Length > target.Mount.Length)
        {
            directories.Invalidate(entry);
            entry = Path.GetDirectoryName(entry)!;
        }

        // A catalog edit and an import can otherwise save two different versions of the same album.
        await MusicCatalog.WriteLock.WaitAsync(ct).ConfigureAwait(false);
        try { return await IndexVisibleAsync(target, relativePath, parent, leaf, file, ct).ConfigureAwait(false); }
        finally { MusicCatalog.WriteLock.Release(); }
    }

    private async Task<bool> IndexVisibleAsync(MusicTarget target, string relativePath, Folder parent, string leaf,
        FileSystemMetadata file, CancellationToken ct)
    {
        MusicAlbum? enclosingAlbum = null;
        Folder? albumParent = null;
        var createdAlbum = false;
        var path = target.Mount;
        foreach (var segment in relativePath.Split('/'))
        {
            ct.ThrowIfCancellationRequested();
            path = Path.Combine(path, segment);
            var item = library.FindByPath(path, null);
            var missing = item is null;
            if (missing)
            {
                var info = path == leaf ? file : files.GetFileSystemInfo(path);
                if (!info.Exists || info.FullName != path || info.IsDirectory != (path != leaf)) return false;
                item = library.ResolvePath(info, parent, directories, CollectionType.music);
            }

            if (item is null || item.Id == Guid.Empty || item.Path != path || item.ParentId != parent.Id
                || (path == leaf ? item is not Audio : item is not Folder)) return false;
            if (missing)
            {
                if (projection.IsScanRunning || library.GetItemById(item.Id) is not null) return false;
                library.CreateItems([item], parent, ct);
            }
            if (item is MusicAlbum album)
            {
                enclosingAlbum = album;
                albumParent = parent;
                createdAlbum = missing;
            }
            if (item is Folder folder)
            {
                parent = folder;
                continue;
            }

            // Resume a first probe interrupted after creation. Leave existing catalog edits intact.
            if (missing || item.DateLastRefreshed == default && item.RunTimeTicks is null)
                await providers.RefreshSingleItem(item, new MetadataRefreshOptions(directories)
                {
                    IsAutomated = true, ImageRefreshMode = MetadataRefreshMode.None, ForceSave = true
                }, ct).ConfigureAwait(false);

            // Populate the new album's artist links from indexed tracks without fetching
            // providers. Recomputing an existing album can overwrite an edited album title.
            if (createdAlbum && enclosingAlbum is not null)
                await providers.RefreshSingleItem(enclosingAlbum, new MetadataRefreshOptions(directories)
                {
                    IsAutomated = true, MetadataRefreshMode = MetadataRefreshMode.None,
                    ImageRefreshMode = MetadataRefreshMode.None, ForceSave = true
                }, ct).ConfigureAwait(false);

            var matches = library.GetItemList(new InternalItemsQuery
            {
                ParentId = target.Library, Recursive = true, IncludeItemTypes = [BaseItemKind.Audio],
                Path = leaf, Limit = 2
            });
            if (matches is not [Audio visible] || visible.Id != item.Id || visible.Path != leaf) return false;
            if (enclosingAlbum is null) return true;
            return await UpdateDurationAsync(enclosingAlbum, albumParent!, visible, ct).ConfigureAwait(false);
        }
        return false;
    }

    // Recompute from the catalog, including disc subfolders. Adding the incoming duration
    // to the old value would double count a retried receipt or perpetuate an old total.
    private async Task<bool> UpdateDurationAsync(MusicAlbum album, Folder parent, Audio imported, CancellationToken ct)
    {
        if (projection.IsScanRunning) return false;
        var tracks = library.GetItemList(new InternalItemsQuery
        {
            ParentId = album.Id, Recursive = true, IncludeItemTypes = [BaseItemKind.Audio]
        });
        if (!tracks.Any(t => t.Id == imported.Id) || tracks.Any(t => t.RunTimeTicks is null or <= 0))
            return false;

        var total = tracks.Sum(t => t.RunTimeTicks!.Value);
        var previous = album.RunTimeTicks;
        if (previous == total) return true;
        if (projection.IsScanRunning) return false;
        album.RunTimeTicks = total;
        try
        {
            await library.UpdateItemAsync(album, parent, ItemUpdateType.MetadataImport, ct).ConfigureAwait(false);
            return true;
        }
        catch
        {
            if (album.RunTimeTicks == total) album.RunTimeTicks = previous;
            throw;
        }
    }
}
