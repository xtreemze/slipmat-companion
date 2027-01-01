using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Jellyfin.Plugin.AudioGateway.Services;

/// <summary>Inspect and add individual staged files to the server-selected cloud root.</summary>
public interface IMusicImportProvider
{
    /// <summary>Return new, duplicate, conflict or case-conflict. Failed reads never indicate absence.</summary>
    Task<string> InspectAsync(string root, string relativePath, string sha256, long size, CancellationToken ct);

    /// <summary>Add once under an exclusive writer lease and verify the resulting object.</summary>
    Task PublishAsync(string root, string relativePath, string localFile, string sha256, long size, CancellationToken ct);
}

/// <summary>
/// Direct rclone operations, never writes through the VFS. The caller must enforce sole writer
/// ownership. Rclone flags cannot provide atomic conditional creation against external writers.
/// </summary>
public sealed class MusicImportProvider(IRcloneProcessRunner runner) : IMusicImportProvider
{
    private static readonly TimeSpan ListingTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan ObjectTimeout = TimeSpan.FromMinutes(45);
    private readonly string _executable = Environment.GetEnvironmentVariable(RcloneCliHost.ExecutableEnvironmentVariable)
        ?.Trim() is { Length: > 0 } configured ? configured : "rclone";

    /// <inheritdoc />
    public async Task<string> InspectAsync(string root, string relativePath, string sha256, long size, CancellationToken ct)
    {
        Validate(root, relativePath, sha256, size);
        var parent = root;
        var segments = relativePath.Split('/');
        for (var i = 0; i < segments.Length; i++)
        {
            var name = segments[i];
            var output = await RunAsync(["lsjson", parent, "--no-modtime", "--no-mimetype", "--max-depth", "1"],
                ListingTimeout, ct).ConfigureAwait(false);
            var match = Match(output, name);
            if (match is null) return "new";
            if (match.Name != name) return "case-conflict";
            parent = Append(parent, name);
            if (i < segments.Length - 1)
            {
                if (!match.IsDir) return "conflict";
                continue;
            }

            if (match.IsDir || match.Size != size) return "conflict";
            // Do not infer identity from timestamps, sizes, or the provider's native checksums.
            // rclone 1.74.4 can round a byte limit down at MiB scale (e.g. 1,146,408 B).
            // Reserve one KiB for rounding. Exact listed size and SHA-256 remain mandatory.
            var limit = size + (size >= 1 << 20 ? 1024 : 1);
            var hash = await RunAsync(["hashsum", "SHA256", parent, "--download", "--max-depth", "1",
                "--max-transfer", FormattableString.Invariant($"{limit}B"), "--cutoff-mode", "hard"],
                ObjectTimeout, ct).ConfigureAwait(false);
            var line = hash.TrimEnd('\r', '\n');
            if (line.Length < 67 || !CloudConflictRecoveryPlanner.Digest(line[..64]) || line[64..] != "  " + name)
                throw new InvalidOperationException("music-import-invalid-hash");
            return CloudConflictRecoveryPlanner.EqualDigest(line[..64], sha256) ? "duplicate" : "conflict";
        }

        throw new InvalidOperationException("music-import-invalid-path");
    }

    /// <inheritdoc />
    public async Task PublishAsync(string root, string relativePath, string localFile, string sha256, long size, CancellationToken ct)
    {
        Validate(root, relativePath, sha256, size);
        if (!Path.IsPathFullyQualified(localFile) || (File.GetAttributes(localFile) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidOperationException("music-import-invalid-source");
        await using var file = new FileStream(localFile, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);
        if (file.Length != size || !CloudConflictRecoveryPlanner.EqualDigest(
            Convert.ToHexString(await SHA256.HashDataAsync(file, ct).ConfigureAwait(false)), sha256))
            throw new InvalidOperationException("music-import-source-changed");

        var status = await InspectAsync(root, relativePath, sha256, size, ct).ConfigureAwait(false);
        if (status == "duplicate") return;
        if (status != "new") throw new InvalidOperationException("music-import-" + status);

        await RunAsync(["copyto", localFile, Append(root, relativePath), "--immutable", "--ignore-existing",
            "--checksum", "--retries", "1"], ObjectTimeout, ct).ConfigureAwait(false);
        if (await InspectAsync(root, relativePath, sha256, size, ct).ConfigureAwait(false) != "duplicate")
            throw new InvalidOperationException("music-import-verification-failed");
    }

    private static void Validate(string root, string path, string sha256, long size)
    {
        MusicImportMedia.ValidatePath(path);
        var colon = root.IndexOf(':');
        if (colon < 2 || root[0] == '-' || root[..colon].Any(c => !char.IsAsciiLetterOrDigit(c) && !"._ -".Contains(c))
            || root[..colon].Trim() != root[..colon] || root[(colon + 1)..].Contains(':')
            || root.Any(char.IsControl) || size is <= 0 or > 256 * 1024 * 1024
            || !CloudConflictRecoveryPlanner.Digest(sha256))
            throw new InvalidOperationException("music-import-invalid-path");
        try
        {
            if (RcloneCliHost.BuildRemoteSpec(root[..colon], root[(colon + 1)..]) != root)
                throw new InvalidOperationException("music-import-invalid-path");
        }
        catch (ArgumentException)
        {
            throw new InvalidOperationException("music-import-invalid-path");
        }
    }

    private static string Append(string root, string name) => root.EndsWith(':') ? root + name : root + "/" + name;

    private static Entry? Match(string output, string name)
    {
        if (Encoding.UTF8.GetByteCount(output) > 2 * 1024 * 1024) throw BadListing();
        Entry[] rows;
        try
        {
            rows = JsonSerializer.Deserialize<Entry[]>(output, ListingOptions) ?? throw BadListing();
        }
        catch (JsonException)
        {
            throw BadListing();
        }

        Entry? match = null;
        var key = Fold(name);
        foreach (var row in rows)
        {
            if (row is null || string.IsNullOrEmpty(row.Name) || row.Name is "." or ".." || row.Path != row.Name
                || row.Name.IndexOfAny(['/', '\\', '\uFFFD']) >= 0 || row.Name.Any(char.IsControl)
                || (!row.IsDir && row.Size < 0))
                throw BadListing();
            if (!string.Equals(row.Name, name, StringComparison.OrdinalIgnoreCase) && Fold(row.Name) != key) continue;
            if (match is not null) throw new InvalidOperationException("music-import-ambiguous-path");
            match = row;
        }
        return match;
    }

    private static string Fold(string name)
    {
        var result = new StringBuilder(name.Length);
        foreach (var rune in name.Normalize().EnumerateRunes()) result.Append(CloudConflictNamespace.RcloneLower(rune));
        return result.ToString();
    }

    private async Task<string> RunAsync(string[] args, TimeSpan timeout, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var result = await runner.RunAsync(_executable, args, timeout, ct).ConfigureAwait(false);
        if (!result.StartSucceeded || result.ExitCode != 0 || result.TimedOut || result.OutputTruncated || result.ErrorCode is not null)
            throw new InvalidOperationException("music-import-provider-failed");
        return result.StandardOutput;
    }

    private static InvalidOperationException BadListing() => new("music-import-invalid-listing");
    private static readonly JsonSerializerOptions ListingOptions = new()
    {
        MaxDepth = 8, RespectRequiredConstructorParameters = true, AllowDuplicateProperties = false,
    };

    private sealed record Entry(string Name, string Path, bool IsDir, long Size);
}
