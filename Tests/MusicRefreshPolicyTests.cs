using System.Reflection;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Jellyfin.Plugin.AudioGateway.Services;
using MediaBrowser.Model.Configuration;
using Xunit;

namespace Jellyfin.Plugin.AudioGateway.Tests;

public sealed class MusicRefreshPolicyTests
{
    private static LibraryOptions Options() => new()
    {
        PathInfos = [new MediaPathInfo("/music")],
        MetadataSavers = ["Nfo", "Other"],
        LocalMetadataReaderOrder = ["Nfo"],
        TypeOptions =
        [
            new TypeOptions
            {
                Type = "MusicAlbum",
                MetadataFetchers = ["Discogs", "MusicBrainz", "TheAudioDB", "VGMdb"],
                MetadataFetcherOrder = ["MusicBrainz", "Discogs"],
                ImageFetchers = ["Slipmat Packaging", "VGMdb", "Fanart"]
            },
            new TypeOptions { Type = "MusicArtist", MetadataFetchers = ["MusicBrainz", "VGMdb"] }
        ]
    };

    [Fact]
    public void SuppressesOnlyNfoWritesAndPreservesAllProviders()
    {
        var options = Options();
        for (var i = 0; i < 2; i++)
            Assert.True(MusicRefreshPolicy.Apply(options, "/music"));
        Assert.Equal(["Other"], options.MetadataSavers!);
        Assert.Equal(["Nfo"], options.LocalMetadataReaderOrder);
        var album = options.TypeOptions[0];
        Assert.Equal(["Discogs", "MusicBrainz", "TheAudioDB", "VGMdb"], album.MetadataFetchers);
        Assert.Equal(["Slipmat Packaging", "VGMdb", "Fanart"], album.ImageFetchers);
        Assert.Equal(["MusicBrainz", "Discogs"], album.MetadataFetcherOrder);
        Assert.Equal(["MusicBrainz", "VGMdb"], options.TypeOptions[1].MetadataFetchers);
    }

    [Fact]
    public void NoGlobalSaverFallbackAndNoImplicitProviderExclusions()
    {
        var options = Options();
        options.MetadataSavers = null;
        Assert.True(MusicRefreshPolicy.Apply(options, "/music"));
        Assert.Empty(options.MetadataSavers!);
        Assert.Equal(4, options.TypeOptions[0].MetadataFetchers.Length);
    }

    [Fact]
    public void LeavesWrongPathsMultipleRootsAndWritableLibrariesUntouched()
    {
        var options = Options();
        Assert.False(MusicRefreshPolicy.Apply(options, "/Music"));
        options.SaveLocalMetadata = true;
        Assert.False(MusicRefreshPolicy.Apply(options, "/music"));
        options.SaveLocalMetadata = false;
        options.PathInfos = [new MediaPathInfo("/music"), new MediaPathInfo("/local")];
        Assert.False(MusicRefreshPolicy.Apply(options, "/music"));
        Assert.Contains("Nfo", options.MetadataSavers!);
        Assert.Contains("Discogs", options.TypeOptions[0].MetadataFetchers);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReconcileDoesNotSaveRuntimeOverridesInEitherStartupOrder(bool overlayFirst)
    {
        var options = Options();
        options.SaveSubtitlesWithMedia = false;
        JellyfinCloudLibraryProjection.DisableEmbeddedAudioImageExtraction(options);
        var manager = DispatchProxy.Create<ILibraryManager, CloudMaintenanceAdmissionResolverTests.FakeLibrary>();
        var fake = (CloudMaintenanceAdmissionResolverTests.FakeLibrary)(object)manager;
        // No collection item is available for persistence. A save attempt fails the test.
        fake.Folders = [new VirtualFolderInfo { Name = "Music", ItemId = Guid.NewGuid().ToString("N"),
            Locations = ["/music"], LibraryOptions = options }];
        var projection = new JellyfinCloudLibraryProjection(manager);
        if (!overlayFirst) Assert.True(projection.ApplyCloudSafeScanPolicy("Music", "/music"));
        Assert.True(MusicRefreshPolicy.Apply(options, "/music"));
        Assert.True(projection.ApplyCloudSafeScanPolicy("Music", "/music"));
        Assert.Equal(["Other"], options.MetadataSavers!);
    }

    [Fact]
    public void UnsafeOptionsStillRequireReconciliation()
    {
        var options = Options();
        options.SaveSubtitlesWithMedia = false;
        Assert.False(JellyfinCloudLibraryProjection.IsCloudSafe(options));
        JellyfinCloudLibraryProjection.DisableEmbeddedAudioImageExtraction(options);
        Assert.True(JellyfinCloudLibraryProjection.IsCloudSafe(options));
        options.SaveLyricsWithMedia = true;
        Assert.False(JellyfinCloudLibraryProjection.IsCloudSafe(options));
    }
}
