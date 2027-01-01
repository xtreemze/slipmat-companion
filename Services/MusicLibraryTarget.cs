using System.Security.Cryptography;
using System.Text.Json;
using Jellyfin.Plugin.AudioGateway.Configuration;
using Jellyfin.Plugin.AudioGateway.Models;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.AudioGateway.Services;

internal sealed record MusicTarget(string Profile, Guid Library, string Mount, string Root,
    string Binding, string Cache, long CacheLimit);

internal interface IMusicLibraryTarget
{
    Task<MusicTarget> ResolveAsync(string profile, CancellationToken ct);
    MusicTarget? ResolveCatalog(string profile, string mount) => null;
    Task CheckImportAsync(MusicTarget target, CancellationToken ct);
    Task<T> ExclusiveAsync<T>(MusicTarget target, Func<Task<T>> write, CancellationToken ct);
}

internal sealed class MusicLibraryTarget(CloudProjectionService projections, ILibraryManager library,
    ICloudProjectionConfigurationSource configuration, CloudMigrationStore migrations) : IMusicLibraryTarget
{
    public async Task<MusicTarget> ResolveAsync(string profile, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(profile)) throw new MusicFailure("profile-required");
        var status = await projections.GetStatusAsync(profile, ct);
        if (status.Code == "remote-authentication-required") throw new MusicFailure(status.Code);
        if (!status.Enabled || !status.Configured || status.Health != "ready" ||
            !status.ProjectionPathReady || !status.LibraryReady || status.MountInProgress ||
            status.ProjectionPath is null || status.LibraryName is null || status.SelectedRemote is null)
            throw new MusicFailure("mount-not-ready");
        if (!string.Equals(status.CollectionType, "music", StringComparison.OrdinalIgnoreCase)
            || status.SelectedRemoteType != "jottacloud" || string.IsNullOrWhiteSpace(status.RemotePath))
            throw new MusicFailure("unsupported-music-profile");

        var saved = SavedProfile(profile);
        if (saved.LibraryName != status.LibraryName || RcloneCliHost.BuildRemoteSpec(status.SelectedRemote, status.RemotePath)
            != RcloneCliHost.BuildRemoteSpec(saved.RemoteName, saved.RemotePath))
            throw new MusicFailure("profile-changed");
        return Bind(saved, status.ProjectionPath);
    }

    // Refresh providers need the same local identity and read-only ownership checks,
    // without launching rclone during a library scan.
    public MusicTarget ResolveCatalog(string profile, string mount) => Bind(SavedProfile(profile), mount);

    private CloudLibraryProfile SavedProfile(string profile) =>
        RuntimeSettings.GetCloudLibraries(configuration.GetCurrent()).Single(x => x.Id == profile);

    private MusicTarget Bind(CloudLibraryProfile saved, string mount)
    {
        var profile = saved.Id;
        var config = RuntimeSettings.ProfileAsLegacyConfiguration(saved);
        var root = RcloneCliHost.BuildRemoteSpec(saved.RemoteName, saved.RemotePath);
        if (!saved.Enabled || root.Contains(',')) throw new MusicFailure("profile-changed");
        if (!OperatingSystem.IsLinux() || !LinuxCloudMountProbe.InspectMountInfo(
                File.ReadAllLines("/proc/self/mountinfo"), mount, root, null, requireReadOnly: true).Owned)
            throw new MusicFailure("mount-not-read-only");
        var folder = CloudMaintenanceAdmissionResolver.Resolve(library, saved.LibraryName, mount);
        var binding = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { profile, folder.LibraryId, folder.LocalPath, root, saved })));
        return new(profile, folder.LibraryId, folder.LocalPath, root, binding,
            RuntimeSettings.ResolveCloudCachePath(config, saved.RemoteName, saved.RemotePath),
            checked(saved.CacheMaxSizeGiB * 1073741824L));
    }

    internal static bool AllowsImport(CloudMigrationJob job) =>
        (job.Maintenance is null || job.Maintenance.Phase == CloudMaintenancePhase.Stable) &&
        (job.Phase is CloudMigrationPhases.Completed or CloudMigrationPhases.RolledBack ||
            job.Phase == CloudMigrationPhases.ReadyToFinalize &&
            job.Maintenance?.Phase == CloudMaintenancePhase.Stable &&
            job.Direction == CloudMigrationDirections.LocalToVfs &&
            job.Maintenance.Direction == CloudMaintenanceDirection.Promote &&
            job.VfsCertificationState is "observing" or "uncertified");

    public async Task CheckImportAsync(MusicTarget target, CancellationToken ct)
    {
        await using var journal = await migrations.AcquireRecoveryLeaseAsync(ct);
        await CheckJobsAsync(journal, target, ct);
    }

    private static async Task CheckJobsAsync(CloudMigrationJournalLease journal, MusicTarget target, CancellationToken ct)
    {
        var jobs = await journal.ReadAllAsync(ct);
        foreach (var snapshot in jobs)
        {
            var job = snapshot.Job;
            if (!AllowsImport(job) && (job.ProfileId.Equals(target.Profile, StringComparison.OrdinalIgnoreCase)
                || string.Equals(job.LocalPath, target.Mount, StringComparison.OrdinalIgnoreCase)
                || Overlap(target.Root, RcloneCliHost.BuildRemoteSpec(job.RemoteName, job.RemotePath))))
                throw new MusicFailure("migration-active");
        }
    }

    public async Task<T> ExclusiveAsync<T>(MusicTarget target, Func<Task<T>> write, CancellationToken ct)
    {
        await using var journal = await migrations.AcquireRecoveryLeaseAsync(ct);
        await CheckJobsAsync(journal, target, ct);
        await using var fence = await CloudConflictRecoveryFence.Shared.AcquireAsync(
            Guid.NewGuid().ToString("N"), target.Binding, ct);
        return await fence.RunAsync(async () =>
        {
            if (await ResolveAsync(target.Profile, ct) != target) throw new MusicFailure("profile-changed");
            return await write();
        });
    }

    private static bool Overlap(string a, string b) =>
        a.StartsWith(b.EndsWith(':') ? b : b + "/", StringComparison.OrdinalIgnoreCase)
        || b.StartsWith(a + "/", StringComparison.OrdinalIgnoreCase)
        || string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}

internal sealed class MusicFailure(string code) : Exception(code);
