using System.Runtime.CompilerServices;
using Xunit;

namespace Jellyfin.Plugin.AudioGateway.Tests;

public sealed class DashboardCacheTests
{
    [Fact]
    public void SettingsUsesReleaseSpecificPageBeforeLegacyBookmark()
    {
        // Only exercise page registration; a real plugin constructor needs the host's data paths.
        var plugin = (Plugin)RuntimeHelpers.GetUninitializedObject(typeof(Plugin));
        var assembly = typeof(Plugin).Assembly;
        var pages = plugin.GetPages().ToArray();
        Assert.Equal(2, pages.Length);
        Assert.Equal($"Audio Gateway {assembly.GetName().Version}", pages[0].Name);
        Assert.Equal("Audio Gateway", pages[0].DisplayName);
        Assert.Equal("Audio Gateway", pages[1].Name);
        Assert.Equal(pages[0].EmbeddedResourcePath, pages[1].EmbeddedResourcePath);
        Assert.Contains(pages[0].EmbeddedResourcePath, assembly.GetManifestResourceNames());
        Assert.Contains("Jellyfin.Plugin.AudioGateway.Configuration.album-live.js", assembly.GetManifestResourceNames());
        Assert.All(pages, page => Assert.False(page.EnableInMainMenu));
    }
}
