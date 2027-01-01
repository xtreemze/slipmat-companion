using System.Diagnostics;
using Jellyfin.Plugin.AudioGateway.Services;
using Xunit;

namespace Jellyfin.Plugin.AudioGateway.Tests;

public sealed class MusicImportMediaTests : IDisposable
{
    private readonly DirectoryInfo _scratch = Directory.CreateTempSubdirectory("slipmat-import-test-");
    private string Staged => Path.Combine(_scratch.FullName, "private.tmp");
    public void Dispose() => _scratch.Delete(true);

    [Theory]
    [InlineData("../album.flac")]
    [InlineData("artist/../album.flac")]
    [InlineData("Artist/./track.mp3")]
    [InlineData("Artist\\song.mp3")]
    [InlineData("cloud:root/song.mp3")]
    [InlineData("NUL.flac")]
    [InlineData("COM1/album.m4a")]
    [InlineData("Track./file.flac")]
    [InlineData("Track /file.flac")]
    [InlineData("a//b.flac")]
    [InlineData("a/.b.flac")]
    [InlineData("/b.flac")]
    [InlineData("b?.flac")]
    [InlineData("a*.flac")]
    [InlineData("folder／song.flac")]
    [InlineData("folder：song.flac")]
    [InlineData("b\u202E.flac")]
    [InlineData("a\u0000.flac")]
    [InlineData("a\u0308.flac")]
    public void RejectsNonCanonicalAndNonPortablePaths(string path)
        => Assert.Equal("music-invalid-path", Assert.Throws<InvalidOperationException>(() => MusicImportMedia.ValidatePath(path)).Message);

    [Fact]
    public void AdmitsCanonicalNamesAndRejectsUnsupportedFiles()
    {
        MusicImportMedia.ValidatePath("Björk/Album/01 - Músic.FLAC");
        MusicImportMedia.ValidatePath("Artist/Live (2024)/cover.jpg");
        Assert.Throws<InvalidOperationException>(() => MusicImportMedia.ValidatePath(new string('ö', 150) + ".flac"));
        Assert.Throws<InvalidOperationException>(() => MusicImportMedia.ValidatePath(string.Concat(Enumerable.Repeat("a/", 16)) + "a.flac"));
        Assert.Equal("music-unsupported-type", Assert.Throws<InvalidOperationException>(() => MusicImportMedia.ValidatePath("a.flac.exe")).Message);
        Assert.Throws<InvalidOperationException>(() => MusicImportMedia.ValidatePath("playlist.m3u"));
    }

    [Theory]
    [InlineData("mp3", "ID3")]
    [InlineData("flac", "fLaC")]
    [InlineData("flac", "fLaC\0\0\0\"")]
    [InlineData("opus", "OggS")]
    [InlineData("ogg", "#EXTM3U")]
    [InlineData("m4a", "\0\0\0\u0010ftypM4A ")]
    [InlineData("wav", "RIFF")]
    [InlineData("jpg", "<svg></svg>")]
    [InlineData("png", "not a PNG")]
    [InlineData("lrc", "missing timestamps")]
    public async Task RejectsTruncatedAndSpoofedContent(string extension, string content)
    {
        await File.WriteAllTextAsync(Staged, content);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => MusicImportMedia.InspectAsync(Staged, "a." + extension, default));
        Assert.Equal("music-invalid-content", ex.Message);
    }

    [Fact]
    public async Task ReadsLyricsAndHonoursCancellation()
    {
        await File.WriteAllTextAsync(Staged, "[00:01.00]Test");
        Assert.Equal(new MusicImportTags(null, null, null), await MusicImportMedia.InspectAsync(Staged, "song.lrc", default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            MusicImportMedia.InspectAsync(Staged, "song.lrc", new CancellationToken(true)));
    }

    [Theory]
    [InlineData("mp3", "libmp3lame")]
    [InlineData("flac", "flac")]
    [InlineData("m4a", "aac")]
    [InlineData("m4a", "alac")]
    [InlineData("opus", "libopus")]
    [InlineData("ogg", "libopus")]
    [InlineData("wav", "pcm_s16le")]
    [InlineData("jpg", "mjpeg")]
    [InlineData("png", "png")]
    public async Task AcceptsGeneratedFixturesAndPreviewsTags(string extension, string codec)
    {
        // Use the same FFmpeg as the existing parity corpus, only to generate tiny synthetic test inputs.
        var ffmpeg = Environment.GetEnvironmentVariable("SLIPMAT_PARITY_FFMPEG");
        Assert.False(string.IsNullOrEmpty(ffmpeg), "Set SLIPMAT_PARITY_FFMPEG to the FFmpeg parity binary.");
        var file = Path.Combine(_scratch.FullName, "fixture." + extension);
        var image = extension is "png" or "jpg";
        var start = new ProcessStartInfo(ffmpeg) { UseShellExecute = false };
        foreach (var arg in new[]
        {
            "-nostdin", "-v", "error", "-f", "lavfi", "-i", image ? "color=black:s=16x16" : "anullsrc=r=48000:cl=stereo",
            "-t", "0.12", "-metadata", "title=Silence", "-metadata", "artist=Test", "-metadata", "album=Fixture",
            "-c", codec, "-threads", "1"
        }) start.ArgumentList.Add(arg);
        if (image)
        {
            start.ArgumentList.Add("-frames:v");
            start.ArgumentList.Add("1");
        }
        start.ArgumentList.Add(file);
        using var process = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try { await process.WaitForExitAsync(timeout.Token); }
        finally { if (!process.HasExited) process.Kill(true); }
        Assert.Equal(0, process.ExitCode);
        File.Move(file, Staged);
        if (image)
        {
            using var stream = File.OpenRead(Staged);
            Assert.False(extension == "png"
                ? CloudConflictLocalContent.ValidatePng(stream, stream.Length, default, 255)
                : CloudConflictLocalContent.ValidateJpeg(stream, stream.Length, default, 255));
        }
        var tags = await MusicImportMedia.InspectAsync(Staged, "Artist/Album/track." + extension, default);
        if (!image && extension != "wav") Assert.Equal(new MusicImportTags("Silence", "Test", "Fixture"), tags);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            MusicImportMedia.InspectAsync(Staged, extension == "flac" ? "wrong.mp3" : "wrong.flac", default));
    }
}
