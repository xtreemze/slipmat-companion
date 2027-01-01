using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.AudioGateway.Services;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.AudioGateway.Api;

/// <summary>Elevated, session-bound dashboard actions for one saved Music profile.</summary>
[ApiController]
[Route("Plugins/AudioGateway/music")]
[Authorize(Policy = Policies.RequiresElevation)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class MusicManagementController(MusicManagement music, MusicCatalog catalog) : ControllerBase
{
    /// <summary>Check mount, migration, storage and recent verified imports for a saved profile.</summary>
    [HttpGet("status")]
    public Task<IActionResult> Status([FromQuery] string projectionId, CancellationToken ct) =>
        Run(_ => music.StatusAsync(projectionId, ct));

    /// <summary>Stage and inspect one file without writing to the cloud.</summary>
    [HttpPost("review")]
    [Consumes("application/octet-stream")]
    [RequestSizeLimit(MusicManagement.MaxFile)]
    public Task<IActionResult> Review([FromQuery] string projectionId, [FromQuery] string binding,
        [FromQuery] string path, CancellationToken ct) =>
        Run(owner => music.ReviewAsync(owner, projectionId, binding, path, Request.Body, Request.ContentLength ?? 0, ct));

    /// <summary>Publish a session-bound review after rechecking the file and destination.</summary>
    [HttpPost("import")]
    public Task<IActionResult> Import([FromQuery] string projectionId, [FromQuery] string binding,
        [FromQuery] string path, [FromQuery] string reviewId, [FromQuery] string sha256,
        [FromQuery] bool exclusiveWriter, CancellationToken ct) =>
        Run(owner => music.PublishAsync(owner, reviewId, projectionId, binding, path, sha256, exclusiveWriter, ct));

    /// <summary>Drop the temporary file for an outstanding review owned by this session.</summary>
    [HttpPost("discard")]
    public Task<IActionResult> Discard([FromQuery] string reviewId, CancellationToken ct) =>
        Run(owner => music.DiscardAsync(owner, reviewId, ct));

    /// <summary>Search indexed tracks or albums on the selected Music projection.</summary>
    [HttpGet("catalog")]
    public Task<IActionResult> Search([FromQuery] string projectionId, [FromQuery] string query,
        CancellationToken ct, [FromQuery] bool albumEdit = false) =>
        Run(_ => catalog.SearchAsync(projectionId, query, ct, albumEdit));

    /// <summary>Update editable Jellyfin fields if the track or album revision still matches.</summary>
    [HttpPost("catalog")]
    public Task<IActionResult> Edit([FromBody] MusicEdit edit, CancellationToken ct) =>
        Run(_ => catalog.EditAsync(edit, ct));

    private async Task<IActionResult> Run<T>(Func<string, Task<T>> action)
    {
        // Require an explicit header even if host authentication also accepts query credentials.
        var token = Request.Headers["Authorization"];
        if (token.Count != 1 || string.IsNullOrWhiteSpace(token[0])) return Forbid();
        try
        {
            var owner = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token[0]!)));
            return new JsonResult(await action(owner), JsonSerializerOptions.Web);
        }
        catch (MusicFailure error) { return Conflict(new { code = error.Message }); }
        catch (InvalidOperationException error) when (error.Message is
            "music-invalid-path" or "music-invalid-content" or "music-unsupported-type")
        { return BadRequest(new { code = error.Message }); }
        catch (InvalidOperationException error) when (error.Message == "cloud-recovery-fence-busy")
        { return Conflict(new { code = "writer-busy" }); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Provider stderr, credential paths and filenames must not escape this boundary.
            return StatusCode(502, new { code = "provider-failed" });
        }
    }
}
