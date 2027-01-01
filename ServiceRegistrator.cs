using Jellyfin.Plugin.AudioGateway.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Jellyfin.Plugin.AudioGateway;

/// <summary>
/// Registers Audio Gateway host services in Jellyfin's dependency-injection container.
/// </summary>
public sealed class ServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(
        IServiceCollection serviceCollection,
        IServerApplicationHost applicationHost)
    {
        if (Environment.GetEnvironmentVariable("SLIPMAT_ALBUM_LIVE") == "1")
            serviceCollection.AddSingleton<Microsoft.AspNetCore.Hosting.IStartupFilter, AlbumWebIntegration>();
        serviceCollection.AddSingleton<SidecarLoader>();
        serviceCollection.AddSingleton<AnalysisArtifactRetentionService>();
        serviceCollection.AddSingleton(_ => new JellyfinAnalysisSubjectFactory(applicationHost));
        serviceCollection.AddSingleton<JellyfinMetadataAdapter>();
        serviceCollection.AddSingleton<ArtworkPaletteService>();
        serviceCollection.AddSingleton<PhysicalMediaMaterialStore>();
        serviceCollection.AddSingleton<IntegratedAudioAnalyzer>();
        serviceCollection.AddSingleton<IntegratedAnalysisWorker>();
        serviceCollection.AddSingleton<IHostedService>(
            services => services.GetRequiredService<IntegratedAnalysisWorker>());
        serviceCollection.AddSingleton<TrackPlaybackEventService>();
        serviceCollection.AddSingleton<IptvOrgCatalogService>();
        serviceCollection.AddSingleton<ILiveTvService, IptvOrgLiveTvService>();

        serviceCollection.AddSingleton<IRcloneProcessRunner, RcloneProcessRunner>();
        serviceCollection.AddSingleton<PluginCloudProjectionConfigurationSource>();
        serviceCollection.AddSingleton<ICloudProjectionConfigurationSource>(
            services => services.GetRequiredService<PluginCloudProjectionConfigurationSource>());
        serviceCollection.AddSingleton<ICloudProjectionConfigurationStore>(
            services => services.GetRequiredService<PluginCloudProjectionConfigurationSource>());
        serviceCollection.AddSingleton<ICloudLibraryProjection, JellyfinCloudLibraryProjection>();
        serviceCollection.AddSingleton<ICloudMountProbe, LinuxCloudMountProbe>();
        serviceCollection.AddSingleton<CloudProjectionService>();
        serviceCollection.AddSingleton<IMusicImportProvider, MusicImportProvider>();
        serviceCollection.AddSingleton<IMusicLibraryTarget, MusicLibraryTarget>();
        if (Environment.GetEnvironmentVariable("SLIPMAT_READONLY_MUSIC_PROFILE") is { Length: > 0 } profile)
        {
            serviceCollection.AddSingleton<IHostedService>(services =>
                ActivatorUtilities.CreateInstance<MusicRefreshPolicy>(services, profile));
        }
        serviceCollection.AddSingleton<MusicPathIndexer>();
        serviceCollection.AddSingleton(services => new MusicManagement(
            services.GetRequiredService<IMusicLibraryTarget>(),
            services.GetRequiredService<IMusicImportProvider>(),
            Configuration.RuntimeSettings.ResolveStoreRoot(services.GetRequiredService<ICloudProjectionConfigurationSource>().GetCurrent()),
            (target, path, ct) => services.GetRequiredService<MusicPathIndexer>().IndexAsync(target, path, ct),
            TimeProvider.System,
            services.GetRequiredService<Microsoft.Extensions.Logging.ILogger<MusicManagement>>()));
        serviceCollection.AddSingleton<IHostedService>(services => services.GetRequiredService<MusicManagement>());
        serviceCollection.AddSingleton<MusicCatalog>();
        serviceCollection.AddSingleton<CloudPreflightService>();
        serviceCollection.AddSingleton<CloudProjectionStartupReconciler>();
        serviceCollection.AddSingleton<IHostedService>(
            services => services.GetRequiredService<CloudProjectionStartupReconciler>());
        serviceCollection.AddSingleton<IScheduledTask, CloudProjectionRefreshTask>();
        serviceCollection.AddSingleton<IScheduledTask, AnalysisArtifactRetentionTask>();

        serviceCollection.AddSingleton<CloudMigrationStore>();
        serviceCollection.AddSingleton<CloudMigrationQueue>();
        serviceCollection.AddSingleton<CloudMigrationCoordinator>();
        serviceCollection.AddSingleton<CloudMigrationWorker>();
        serviceCollection.AddSingleton<IHostedService>(
            services => services.GetRequiredService<CloudMigrationWorker>());
    }
}
