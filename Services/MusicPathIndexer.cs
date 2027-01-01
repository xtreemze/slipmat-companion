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

        MusicAlbum? createdAlbum = null;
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
                if (item is MusicAlbum album) createdAlbum = album;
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
            if (createdAlbum is not null)
                await providers.RefreshSingleItem(createdAlbum, new MetadataRefreshOptions(directories)
                {
                    IsAutomated = true, MetadataRefreshMode = MetadataRefreshMode.None,
                    ImageRefreshMode = MetadataRefreshMode.None, ForceSave = true
                }, ct).ConfigureAwait(false);

            return library.GetItemList(new InternalItemsQuery
            {
                ParentId = target.Library, Recursive = true, IncludeItemTypes = [BaseItemKind.Audio],
                Path = leaf, Limit = 2
            }) is [Audio visible] && visible.Id == item.Id && visible.Path == leaf;
        }
        return false;
    }
}
