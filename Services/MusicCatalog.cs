using System.Security.Cryptography;
using System.Text.Json;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;

namespace Jellyfin.Plugin.AudioGateway.Services;

/// <summary>Only these fields may be changed. File paths and provider IDs are never editable.</summary>
public sealed record MusicEdit(string ProjectionId, Guid Id, string Revision, string Title, int? Track, int? Year, bool AlbumEdit = false,
    bool? ProtectAlbumEdits = null);
internal sealed record MusicSnapshot(DateTimeOffset Utc, string Title, int? Track, int? Year);
internal sealed record MusicEntry(Guid Id, string Revision, string Title, string Artist, string Album,
    int? Track, int? Year, string Path, MusicSnapshot[]? Snapshots = null, bool? ProtectAlbumEdits = null);

internal sealed record MusicAlbumProtection(string Profile, Guid Library, string Mount, string Binding,
    Guid Id, string Path, bool Enabled, string Title, int? Year)
{
    internal bool Matches(MusicTarget target, BaseItem item) => item is MusicAlbum && Id == item.Id
        && Path == item.Path && Profile == target.Profile && Library == target.Library
        && Mount == target.Mount && Binding == target.Binding;
}

/// <summary>Catalog-only updates using Jellyfin's item API, scoped to indexed tracks and albums on the selected mount.</summary>
public sealed class MusicCatalog(MusicManagement music, ILibraryManager library, ICloudLibraryProjection projection)
{
    // Jellyfin saves the entire item. Serialize with the indexer's duration update.
    internal static SemaphoreSlim WriteLock { get; } = new(1, 1);

    internal static MusicEntry Describe(BaseItem item, MusicTarget target, MusicAlbumProtection? setting = null)
    {
        if (string.IsNullOrEmpty(item.Path) || !Path.IsPathFullyQualified(item.Path)
            || !Path.GetFullPath(item.Path).StartsWith(Path.TrimEndingDirectorySeparator(target.Mount) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new MusicFailure("outside-library");
        bool? protect = setting?.Matches(target, item) == true ? setting.Enabled : null;
        var track = (item as Audio)?.IndexNumber;
        var revision = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { target.Binding, item.Id, item.Path, item.Name, IndexNumber = track, item.ProductionYear, item.DateLastSaved })));
        if (protect.HasValue)
            revision = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { revision, setting })));
        var (artists, album) = item switch
        {
            Audio song => (song.Artists, song.Album ?? ""),
            MusicAlbum record => (record.AlbumArtists.Count > 0 ? record.AlbumArtists : record.Artists, record.Name),
            _ => throw new MusicFailure("outside-library")
        };
        return new(item.Id, revision, item.Name, string.Join(", ", artists), album,
            track, item.ProductionYear, Path.GetRelativePath(target.Mount, item.Path), ProtectAlbumEdits: protect);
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
            var entry = Describe(item, target, albumEdit ? music.AlbumProtection(item.Id) : null);
            var prior = music.Snapshots(target, entry);
            return prior.Length == 0 ? entry : entry with { Snapshots = prior };
        }).ToArray();
    }

    internal static void Validate(MusicEdit edit)
    {
        if (string.IsNullOrWhiteSpace(edit.Title) || edit.Title.Length > 256 || edit.Title.Any(char.IsControl)
            || (edit.AlbumEdit ? edit.Track.HasValue : edit.ProtectAlbumEdits.HasValue) || edit.Track is < 1 or > 9999 || edit.Year is < 1 or > 9999 || edit.Id == Guid.Empty)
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
            var previous = edit.AlbumEdit ? music.AlbumProtection(item.Id) : null;
            var original = Describe(item, target, previous);
            if (edit.Revision != original.Revision) throw new MusicFailure("catalog-changed");
            var prior = music.Snapshots(target, original, capture: true);
            var title = edit.Title.Trim();
            var setting = previous;
            if ((edit.ProtectAlbumEdits ?? original.ProtectAlbumEdits) is bool enabled)
            {
                setting = new MusicAlbumProtection(target.Profile, target.Library, target.Mount, target.Binding,
                    item.Id, item.Path, enabled, title, edit.Year);
                if (setting != previous) music.SaveAlbumProtection(item.Id, setting);
            }
            item.Name = title;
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
                if (setting != previous) music.SaveAlbumProtection(item.Id, previous);
                throw;
            }
            return Describe(item, target, setting) with { Snapshots = prior };
        }
        finally { WriteLock.Release(); }
    }
}

/// <summary>Jellyfin runs custom providers after deriving album metadata from tracks.
/// Apply only explicitly protected fields to the pending save, never a second write.</summary>
public sealed class MusicAlbumMetadataProvider(MusicManagement music) : ICustomMetadataProvider<MusicAlbum>, IHasItemChangeMonitor
{
    /// <inheritdoc />
    public string Name => "Slipmat album edits";

    /// <inheritdoc />
    public bool HasChanged(BaseItem item, IDirectoryService directoryService) =>
        item is MusicAlbum album && Pending(album) is not null;

    private MusicAlbumProtection? Pending(MusicAlbum album)
    {
        if (album.Id == Guid.Empty || album.IsLocked || string.IsNullOrEmpty(album.Path)) return null;
        try
        {
            var value = music.AlbumProtection(album.Id);
            if (value is not { Enabled: true } || value.Id != album.Id || value.Path != album.Path
                || string.IsNullOrWhiteSpace(value.Profile) || string.IsNullOrWhiteSpace(value.Binding)
                || string.IsNullOrEmpty(value.Mount) || !Path.IsPathFullyQualified(value.Mount)
                || (value.Title == album.Name && value.Year == album.ProductionYear)) return null;
            MusicCatalog.Validate(new(value.Profile, value.Id, "", value.Title, null, value.Year, AlbumEdit: true));
            return value;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException
            or MusicFailure or InvalidOperationException)
        {
            // Optional overrides must not block a Jellyfin scan if their record is unreadable.
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<ItemUpdateType> FetchAsync(MusicAlbum item, MetadataRefreshOptions options, CancellationToken cancellationToken)
    {
        if (Pending(item) is null) return ItemUpdateType.None;
        await MusicCatalog.WriteLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Pending(item) is not { } value) return ItemUpdateType.None;
            var target = music.Targets.ResolveCatalog(value.Profile, value.Mount);
            if (target is null || !value.Matches(target, item)) return ItemUpdateType.None;
            item.Name = value.Title;
            item.ProductionYear = value.Year;
            return ItemUpdateType.MetadataEdit;
        }
        catch (Exception ex) when (ex is MusicFailure or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            // A disabled, unmounted or rebound profile no longer authorizes an override.
            return ItemUpdateType.None;
        }
        finally { MusicCatalog.WriteLock.Release(); }
    }
}
