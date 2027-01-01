using System;
using System.Collections.Generic;
using Jellyfin.Plugin.AudioGateway.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.AudioGateway;

/// <summary>
/// Optional Slipmat acceleration/enrichment plugin entry point.
/// Product semantics and authoritative state remain client/Rust-owned.
/// </summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    /// <summary>
    /// Stable plugin ID — do not change after first release.
    /// </summary>
    public static readonly Guid StaticId = new("d3a2b1c0-e4f5-6789-abcd-ef0123456789");

    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        HostApplicationPaths = applicationPaths;
        Instance = this;
    }

    /// <inheritdoc />
    public override string Name => "Audio Gateway";

    /// <inheritdoc />
    public override Guid Id => StaticId;

    /// <inheritdoc />
    public override string Description =>
        "Optional Slipmat metadata batching and precomputed audio-artifact acceleration. " +
        "Slipmat remains fully functional without this plugin.";

    /// <summary>Gets the Jellyfin-owned application paths used for managed storage.</summary>
    public IApplicationPaths HostApplicationPaths { get; }

    /// <summary>Gets the singleton instance.</summary>
    public static Plugin? Instance { get; private set; }

    /// <inheritdoc />
    public IEnumerable<PluginPageInfo> GetPages()
    {
        // Jellyfin Web selects the first page here. A reverse proxy can mark its URL
        // immutable, so change the key on upgrade and keep the original bookmark.
        var resource = $"{typeof(Plugin).Namespace}.Configuration.configPage.html";
        return
        [
            new PluginPageInfo
            {
                Name = $"{Name} {typeof(Plugin).Assembly.GetName().Version}",
                DisplayName = Name,
                EmbeddedResourcePath = resource
            },
            new PluginPageInfo { Name = Name, EmbeddedResourcePath = resource }
        ];
    }
}
