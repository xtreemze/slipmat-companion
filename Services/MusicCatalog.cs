using System.Security.Cryptography;
using System.Text.Json;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.AudioGateway.Services;

/// <summary>Only these fields may be changed. File paths and provider IDs are never editable.</summary>
public sealed record MusicEdit(string ProjectionId, Guid Id, string Revision, string Title, int? Track, int? Year, bool AlbumEdit = false);
internal sealed record MusicSnapshot(DateTimeOffset Utc, string Title, int? Track, int? Year);
internal sealed record MusicEntry(Guid Id, string Revision, string Title, string Artist, string Album,
    int? Track, int? Year, string Path, MusicSnapshot[]? Snapshots = null);

/// <summary>Catalog-only updates using Jellyfin's item API, scoped to indexed tracks and albums on the selected mount.</summary>
public sealed class MusicCatalog(MusicManagement music, ILibraryManager library, ICloudLibraryProjection projection)
{
    // Jellyfin saves the entire item. Serialize with the indexer's duration update.
    internal static SemaphoreSlim WriteLock { get; } = new(1, 1);

    internal static MusicEntry Describe(BaseItem item, MusicTarget target)
    {
        if (string.IsNullOrEmpty(item.Path) || !Path.IsPathFullyQualified(item.Path)
            || !Path.GetFullPath(item.Path).StartsWith(Path.TrimEndingDirectorySeparator(target.Mount) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new MusicFailure("outside-library");
        var track = (item as Audio)?.IndexNumber;
        var revision = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { target.Binding, item.Id, item.Path, item.Name, IndexNumber = track, item.ProductionYear, item.DateLastSaved })));
        var (artists, album) = item switch
        {
            Audio song => (song.Artists, song.Album ?? ""),
            MusicAlbum record => (record.AlbumArtists.Count > 0 ? record.AlbumArtists : record.Artists, record.Name),
            _ => throw new MusicFailure("outside-library")
        };
        return new(item.Id, revision, item.Name, string.Join(", ", artists), album,
            track, item.ProductionYear, Path.GetRelativePath(target.Mount, item.Path));
    }

    private static InternalItemsQuery Scope(MusicTarget target, bool albumEdit) => new()
    {
        ParentId = target.Library, Recursive = true,
        IncludeItemTypes = [albumEdit ? BaseItemKind.MusicAlbum : BaseItemKind.Audio]
    };

    internal async Task<MusicEntry[]> SearchAsync(string profile, string query, CancellationToken ct, bool albumEdit = false)
    {
        if (query.Trim().Length is < 2 or > 120) throw new MusicFailure("invalid-query");
        var target = await music.Targets.ResolveAsync(profile, ct);
        var search = Scope(target, albumEdit);
        search.SearchTerm = query.Trim();
        search.Limit = 30;
        return library.GetItemList(search).Where(item => albumEdit ? item is MusicAlbum : item is Audio).Select(item =>
        {
            var entry = Describe(item, target);
            var prior = music.Snapshots(target, entry);
            return prior.Length == 0 ? entry : entry with { Snapshots = prior };
        }).ToArray();
    }

    internal static void Validate(MusicEdit edit)
    {
        if (string.IsNullOrWhiteSpace(edit.Title) || edit.Title.Length > 256 || edit.Title.Any(char.IsControl)
            || (edit.AlbumEdit && edit.Track.HasValue) || edit.Track is < 1 or > 9999 || edit.Year is < 1 or > 9999 || edit.Id == Guid.Empty)
            throw new MusicFailure("invalid-edit");
    }

    internal async Task<MusicEntry> EditAsync(MusicEdit edit, CancellationToken ct)
    {
        Validate(edit);
        await WriteLock.WaitAsync(ct);
        try
        {
            var target = await music.Targets.ResolveAsync(edit.ProjectionId, ct);
            var folder = library.GetItemById<CollectionFolder>(target.Library) ?? throw new MusicFailure("outside-library");
            if (projection.IsScanRunning || projection.CaptureScanPolicy(folder.Name, target.Mount)?.SaveLocalMetadata != false)
                throw new MusicFailure("catalog-busy");
            var lookup = Scope(target, edit.AlbumEdit);
            lookup.ItemIds = [edit.Id];
            lookup.Limit = 2;
            if (library.GetItemList(lookup) is not [var item] || item.Id != edit.Id
                || (edit.AlbumEdit ? item is not MusicAlbum : item is not Audio))
                throw new MusicFailure("outside-library");
            var original = Describe(item, target);
            if (edit.Revision != original.Revision) throw new MusicFailure("catalog-changed");
            var prior = music.Snapshots(target, original, capture: true);
            item.Name = edit.Title.Trim();
            if (item is Audio track) track.IndexNumber = edit.Track;
            item.ProductionYear = edit.Year;
            try
            {
                await library.UpdateItemAsync(item, item.GetParent(), ItemUpdateType.MetadataEdit, ct);
            }
            catch
            {
                item.Name = original.Title;
                if (item is Audio song) song.IndexNumber = original.Track;
                item.ProductionYear = original.Year;
                throw;
            }
            return Describe(item, target) with { Snapshots = prior };
        }
        finally { WriteLock.Release(); }
    }
}
