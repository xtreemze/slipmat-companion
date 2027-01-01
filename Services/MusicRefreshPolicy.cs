using Jellyfin.Plugin.AudioGateway.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AudioGateway.Services;

/// <summary>Apply a service-scoped policy to Jellyfin's cached options without rewriting
/// the options.xml sealed by the offline maintenance runner.</summary>
internal sealed class MusicRefreshPolicy(
    string profileId, ICloudProjectionConfigurationSource configuration,
    IMusicLibraryTarget targets, ILibraryManager library, ILogger<MusicRefreshPolicy> logger) : BackgroundService
{
    internal static bool Apply(LibraryOptions options, string mount)
    {
        if (options.PathInfos is not [var path] || path.Path != mount || options.SaveLocalMetadata)
            return false;

        // A null list lets Jellyfin fall back to global savers for existing files.
        // An explicit list overrides SaveLocalMetadata even when it is false.
        options.MetadataSavers = (options.MetadataSavers ?? [])
            .Where(name => !string.Equals(name, "Nfo", StringComparison.OrdinalIgnoreCase)).ToArray();

        return true;
    }

    private (CollectionFolder Folder, LibraryOptions Options)? Bind()
    {
        var profile = RuntimeSettings.GetCloudLibraries(configuration.GetCurrent()).SingleOrDefault(p => p.Id == profileId);
        if (profile is not { Enabled: true } || !profile.CollectionType.Equals("music", StringComparison.OrdinalIgnoreCase)
            || !Path.IsPathFullyQualified(profile.ProjectionPath)) return null;
        var target = targets.ResolveCatalog(profile.Id, profile.ProjectionPath);
        if (target is null || target.Profile != profile.Id || target.Mount != profile.ProjectionPath
            || library.GetItemById<CollectionFolder>(target.Library) is not { } folder) return null;
        var options = library.GetLibraryOptions(folder);
        // Reconciliation may be running concurrently. Only overlay a policy
        // that is already safe and therefore needs no persisted changes.
        lock (JellyfinCloudLibraryProjection.PolicyGate)
        {
            return JellyfinCloudLibraryProjection.IsCloudSafe(options) && Apply(options, target.Mount)
                ? (folder, options) : null;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        bool? active = null;
        (CollectionFolder Folder, LibraryOptions Options)? binding = null;
        do
        {
            bool applied;
            try
            {
                // Checking the cached reference avoids enumerating libraries on each tick.
                if (binding is { } current && ReferenceEquals(current.Options, library.GetLibraryOptions(current.Folder)))
                    continue;
                binding = Bind();
                applied = binding.HasValue;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or MusicFailure or ArgumentException)
            {
                binding = null;
                applied = false;
            }
            if (active != applied)
            {
                if (applied) logger.LogInformation("Read-only Music refresh policy active for {Profile}", profileId);
                else logger.LogWarning("Waiting for a verified read-only Music library for {Profile}", profileId);
                active = applied;
            }
            // Jellyfin replaces the cache on library changes. Rebind before touching any new options.
        } while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }
}
