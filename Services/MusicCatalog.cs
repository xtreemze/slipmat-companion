using System.Security.Cryptography;
using System.Text.Json;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.AudioGateway.Services;

/// <summary>Only these fields may be changed. File paths and provider IDs are never editable.</summary>
public sealed record MusicEdit(string ProjectionId, Guid Id, string Revision, string Title, int? Track, int? Year);
internal sealed record MusicSnapshot(DateTimeOffset Utc, string Title, int? Track, int? Year);
internal sealed record MusicEntry(Guid Id, string Revision, string Title, string Artist, string Album,
    int? Track, int? Year, string Path, MusicSnapshot[]? Snapshots = null);

/// <summary>Catalog-only updates using Jellyfin's item API, scoped to indexed audio on the selected mount.</summary>
public sealed class MusicCatalog(MusicManagement music, ILibraryManager library, ICloudLibraryProjection projection)
{
    private readonly SemaphoreSlim _edit = new(1, 1);

    internal static MusicEntry Describe(Audio audio, MusicTarget target)
    {
        if (string.IsNullOrEmpty(audio.Path) || !Path.IsPathFullyQualified(audio.Path)
            || !Path.GetFullPath(audio.Path).StartsWith(Path.TrimEndingDirectorySeparator(target.Mount) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new MusicFailure("outside-library");
        var revision = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { target.Binding, audio.Id, audio.Path, audio.Name, audio.IndexNumber, audio.ProductionYear, audio.DateLastSaved })));
        return new(audio.Id, revision, audio.Name, string.Join(", ", audio.Artists), audio.Album ?? "",
            audio.IndexNumber, audio.ProductionYear, Path.GetRelativePath(target.Mount, audio.Path));
    }

    internal async Task<MusicEntry[]> SearchAsync(string profile, string query, CancellationToken ct)
    {
        if (query.Trim().Length is < 2 or > 120) throw new MusicFailure("invalid-query");
        var target = await music.Targets.ResolveAsync(profile, ct);
        return library.GetItemList(new InternalItemsQuery
        {
            ParentId = target.Library, Recursive = true, Limit = 30,
            IncludeItemTypes = [BaseItemKind.Audio], SearchTerm = query.Trim()
        }).OfType<Audio>().Select(item =>
        {
            var entry = Describe(item, target);
            var prior = music.Snapshots(target, entry);
            return prior.Length == 0 ? entry : entry with { Snapshots = prior };
        }).ToArray();
    }

    internal static void Validate(MusicEdit edit)
    {
        if (string.IsNullOrWhiteSpace(edit.Title) || edit.Title.Length > 256 || edit.Title.Any(char.IsControl)
            || edit.Track is < 1 or > 9999 || edit.Year is < 1 or > 9999 || edit.Id == Guid.Empty)
            throw new MusicFailure("invalid-edit");
    }

    internal async Task<MusicEntry> EditAsync(MusicEdit edit, CancellationToken ct)
    {
        Validate(edit);
        await _edit.WaitAsync(ct);
        try
        {
            var target = await music.Targets.ResolveAsync(edit.ProjectionId, ct);
            var folder = library.GetItemById<CollectionFolder>(target.Library) ?? throw new MusicFailure("outside-library");
            if (projection.IsScanRunning || projection.CaptureScanPolicy(folder.Name, target.Mount)?.SaveLocalMetadata != false)
                throw new MusicFailure("catalog-busy");
            var audio = library.GetItemById<Audio>(edit.Id) ?? throw new MusicFailure("outside-library");
            var original = Describe(audio, target);
            if (edit.Revision != original.Revision) throw new MusicFailure("catalog-changed");
            var prior = music.Snapshots(target, original, capture: true);
            audio.Name = edit.Title.Trim();
            audio.IndexNumber = edit.Track;
            audio.ProductionYear = edit.Year;
            try
            {
                await library.UpdateItemAsync(audio, audio.GetParent(), ItemUpdateType.MetadataEdit, ct);
            }
            catch
            {
                audio.Name = original.Title;
                audio.IndexNumber = original.Track;
                audio.ProductionYear = original.Year;
                throw;
            }
            return Describe(audio, target) with { Snapshots = prior };
        }
        finally { _edit.Release(); }
    }
}
