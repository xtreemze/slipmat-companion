using System.Security.Cryptography;
using Jellyfin.Plugin.AudioGateway.Services;
using Xunit;

namespace Jellyfin.Plugin.AudioGateway.Tests;

[Collection("Shared rclone recovery fence")]
public sealed class MusicImportProviderTests : IDisposable
{
    private const string Root = "cloud:Music";
    private const string Name = "Song.flac";
    private const string FileRow = """[{"Path":"Song.flac","Name":"Song.flac","IsDir":false,"Size":3}]""";
    private static readonly string Digest = Convert.ToHexStringLower(SHA256.HashData("abc"u8));
    private readonly DirectoryInfo _sandbox = Directory.CreateTempSubdirectory("music-provider-");
    private readonly string _staged;

    public MusicImportProviderTests()
    {
        _staged = Path.Combine(_sandbox.FullName, "staged");
        File.WriteAllBytes(_staged, "abc"u8.ToArray());
    }

    [Theory]
    [InlineData("cloud:Music", "../escape.flac")]
    [InlineData("cloud:Music", "/escape.flac")]
    [InlineData("cloud:Music", "Artist/ /Song.flac")]
    [InlineData("cloud:Music", "Artist/../Song.flac")]
    [InlineData("cloud:Music", "Album\\track.flac")]
    [InlineData("cloud:Music", "Album//track.flac")]
    [InlineData("cloud:Music", "Album/track.flac ")]
    [InlineData("cloud:Music", "Album/track\n.flac")]
    [InlineData(":local:/tmp", Name)]
    [InlineData("cloud,option=value:Music", Name)]
    [InlineData("cloud:Music/..", Name)]
    [InlineData("cloud:/tmp", Name)]
    [InlineData("C:", Name)]
    [InlineData("--config:Music", Name)]
    public async Task RejectsUnsafeNamesBeforeAnyCommand(string root, string path)
    {
        var runner = new Script();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new MusicImportProvider(runner).InspectAsync(root, path, Digest, 3, default));
        Assert.Empty(runner.Calls);
    }

    [Theory]
    [InlineData("song.flac", "case-conflict")]
    [InlineData("Song.flac/other.flac", "conflict")]
    public async Task RejectsClashesWithoutUploading(string path, string expected)
    {
        var runner = new Script(FileRow, FileRow);
        var provider = new MusicImportProvider(runner);
        Assert.Equal(expected, await provider.InspectAsync(Root, path, Digest, 3, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.PublishAsync(Root, path, _staged, Digest, 3, default));
        Assert.All(runner.Calls, args => Assert.Equal("lsjson", args[0]));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("[{}]")]
    [InlineData("""[{"Path":"wrong","Name":"Album","Size":0,"IsDir":true}]""")]
    [InlineData("""[{"Path":"Album","Name":"Album","Name":"Album","Size":0,"IsDir":true}]""")]
    [InlineData("""[{"Path":"Album","Name":"Album","Size":0,"IsDir":true},{"Path":"album","Name":"album","Size":0,"IsDir":true}]""")]
    public async Task InvalidAndAmbiguousListingsNeverImplyAbsence(string listing)
    {
        var runner = new Script(listing);
        await Assert.ThrowsAsync<InvalidOperationException>(() => new MusicImportProvider(runner)
            .PublishAsync(Root, "Album/Song.flac", _staged, Digest, 3, default));
        Assert.Single(runner.Calls);
    }

    [Fact]
    public async Task CancellationFailureOrTruncationIsNotAbsence()
    {
        foreach (var result in new RcloneCommandResult[]
        {
            new(true, 5, "[]", "private", false, false),
            new(true, 0, "[]", "private", false, true),
            new(true, 0, "[]", "private", true, false),
            new(false, null, "[]", "private", false, false),
        })
        {
            var runner = new Script { Failure = result };
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => new MusicImportProvider(runner)
                .PublishAsync(Root, Name, _staged, Digest, 3, default));
            Assert.Equal("music-import-provider-failed", error.Message);
            Assert.Single(runner.Calls);
        }

        var canceled = new Script();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new MusicImportProvider(canceled)
            .InspectAsync(Root, Name, Digest, 3, new CancellationToken(true)));
        Assert.Empty(canceled.Calls);
    }

    [Fact]
    public async Task SourceChangedOrDestinationOccupiedSincePreviewCannotPublish()
    {
        var runner = new Script("[]", FileRow, new string('a', 64) + "  " + Name);
        var provider = new MusicImportProvider(runner);
        Assert.Equal("new", await provider.InspectAsync(Root, Name, Digest, 3, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.PublishAsync(Root, Name, _staged, Digest, 3, default));
        await File.WriteAllTextAsync(_staged, "xyz");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.PublishAsync(Root, Name, _staged, Digest, 3, default));
        Assert.Equal("music-import-source-changed", error.Message);
        Assert.Equal(["lsjson", "lsjson", "hashsum"], runner.Calls.Select(a => a[0]));
    }

    [Fact]
    public async Task RequiresExactNameAndVerifiedReadbackEvenWhenCopySucceeds()
    {
        foreach (var output in new[] { Digest + "  other.flac", new string('a', 64) + "  " + Name, "", Digest + "  " + Name + "\nextra" })
        {
            var runner = new Script("[]", "", FileRow, output);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new MusicImportProvider(runner).PublishAsync(Root, Name, _staged, Digest, 3, default));
            Assert.Equal(["lsjson", "copyto", "lsjson", "hashsum"], runner.Calls.Select(a => a[0]));
            Assert.Contains("--ignore-existing", runner.Calls[1]);
            Assert.Contains("--immutable", runner.Calls[1]);
            Assert.Contains("--download", runner.Calls[3]);
            Assert.Contains("4B", runner.Calls[3]);
        }
    }

    [Fact]
    public async Task RetryVerifiesDuplicateWithoutSecondCopy()
    {
        var runner = new Script(FileRow, Digest + "  " + Name + "\n");
        await new MusicImportProvider(runner).PublishAsync("cloud:", Name, _staged, Digest, 3, default);
        Assert.Equal(["lsjson", "hashsum"], runner.Calls.Select(a => a[0]));
        Assert.Equal("cloud:Song.flac", runner.Calls[1][2]);
    }

    [Fact]
    public async Task RealRcloneAgainstIsolatedLocalDirectoryPreservesPriorFiles()
    {
        var binary = Environment.GetEnvironmentVariable("SLIPMAT_TEST_RCLONE");
        if (string.IsNullOrEmpty(binary) && !OperatingSystem.IsLinux()) return;
        Assert.True(Path.IsPathFullyQualified(binary!) && File.Exists(binary));
        var music = Directory.CreateDirectory(Path.Combine(_sandbox.FullName, "Music"));
        var provider = new MusicImportProvider(new LocalRunner(binary!, _sandbox.FullName));
        const string path = "Artist/Álbum One/Song.flac";
        Assert.Equal("new", await provider.InspectAsync(Root, path, Digest, 3, default));
        await provider.PublishAsync(Root, path, _staged, Digest, 3, default);
        Assert.Equal("duplicate", await provider.InspectAsync(Root, path, Digest, 3, default));
        Assert.Equal("case-conflict", await provider.InspectAsync(Root, "artist/Other/Song.flac", Digest, 3, default));
        await File.WriteAllTextAsync(_staged, "xyz");
        var changed = Convert.ToHexString(SHA256.HashData("xyz"u8));
        Assert.Equal("conflict", await provider.InspectAsync(Root, path, changed, 3, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.PublishAsync(Root, path, _staged, changed, 3, default));
        Assert.Equal("abc", await File.ReadAllTextAsync(Path.Combine(music.FullName, path)));
    }

    [Fact]
    public async Task RealRcloneVerifiesUnalignedMiBFileAndRejectsSameLengthConflict()
    {
        var binary = Environment.GetEnvironmentVariable("SLIPMAT_TEST_RCLONE");
        if (string.IsNullOrEmpty(binary) && !OperatingSystem.IsLinux()) return;
        Assert.True(Path.IsPathFullyQualified(binary!) && File.Exists(binary));
        Directory.CreateDirectory(Path.Combine(_sandbox.FullName, "Music"));
        var provider = new MusicImportProvider(new LocalRunner(binary!, _sandbox.FullName));
        var payload = new byte[1_146_407];
        await File.WriteAllBytesAsync(_staged, payload);
        var digest = Convert.ToHexStringLower(SHA256.HashData(payload));
        await provider.PublishAsync(Root, Name, _staged, digest, payload.Length, default);
        Assert.Equal("duplicate", await provider.InspectAsync(Root, Name, digest, payload.Length, default));
        payload[^1] = 1;
        var changed = Convert.ToHexStringLower(SHA256.HashData(payload));
        Assert.Equal("conflict", await provider.InspectAsync(Root, Name, changed, payload.Length, default));
    }

    internal sealed class LocalRunner(string binary, string sandbox) : IRcloneProcessRunner
    {
        public Task<RcloneCommandResult> RunAsync(string executable, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct)
        {
            var args = arguments.Select(arg => arg.StartsWith("cloud:", StringComparison.Ordinal)
                ? Path.Combine(sandbox, arg["cloud:".Length..]) : arg).Append("--config=/dev/null").ToArray();
            return new RcloneProcessRunner().RunAsync(binary, args, timeout, ct);
        }
    }

    private sealed class Script(params string[] replies) : IRcloneProcessRunner
    {
        public List<IReadOnlyList<string>> Calls { get; } = [];
        public RcloneCommandResult? Failure { get; init; }

        public Task<RcloneCommandResult> RunAsync(string executable, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct)
        {
            Calls.Add(arguments);
            return Task.FromResult(Failure ?? new RcloneCommandResult(true, 0, replies[Calls.Count - 1], "", false, false));
        }
    }

    public void Dispose() => _sandbox.Delete(true);
}
