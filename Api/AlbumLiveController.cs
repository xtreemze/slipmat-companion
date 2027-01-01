using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.AudioGateway.Api;

/// <summary>Optional same-origin script for Jellyfin Web. No user or library data is served.</summary>
[ApiController]
[Route("Plugins/AudioGateway/web")]
public sealed class AlbumLiveController : ControllerBase
{
    /// <summary>Serve only the embedded album view integration.</summary>
    [HttpGet("album-live.js")]
    [AllowAnonymous]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public IActionResult Script() => File(typeof(AlbumLiveController).Assembly
        .GetManifestResourceStream("Jellyfin.Plugin.AudioGateway.Configuration.album-live.js")!,
        "text/javascript; charset=utf-8");
}
