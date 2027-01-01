using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.AudioGateway.Services;

/// <summary>Display-only fields. Neither the destination nor any command is derived from these values.</summary>
public sealed record MusicImportTags(string? Title, string? Artist, string? Album);

/// <summary>Bounded container and tag inspection for files in the server's private staging directory.
/// This checks structural signatures, not complete decodability of every sample.</summary>
public static class MusicImportMedia
{
    private const ulong MaxArtworkPixels = 25_000_000;
    private const int MaxHeader = 16 * 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly Regex Device = new(
        @"^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[0-9¹²³]|LPT[0-9¹²³]) *(\.|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex Stamp = new(@"\[[0-9]{1,4}:[0-5][0-9]([.:][0-9]{1,3})?\]", RegexOptions.NonBacktracking);

    /// <summary>Admit only portable canonical relative names. Never repair a path silently.</summary>
    public static void ValidatePath(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > 1024 || path.Any(char.IsControl)
            || path.IndexOfAny(['\\', ':', '*', '?', '"', '<', '>', '|']) >= 0)
            throw InvalidPath();

        try
        {
            if (StrictUtf8.GetByteCount(path) > 1024 || !path.IsNormalized(NormalizationForm.FormC))
                throw InvalidPath();
        }
        catch (ArgumentException) { throw InvalidPath(); }

        var parts = path.Split('/');
        if (parts.Length > 16) throw InvalidPath();
        foreach (var part in parts)
        {
            if (part.Length == 0 || part[0] == '.' || part[^1] == '.' || part.Trim() != part
                || part.IndexOfAny(['／', '＼', '：', '﹨', '∕', '⁄', '�']) >= 0
                || StrictUtf8.GetByteCount(part) > 255 || Device.IsMatch(part)
                || part.EnumerateRunes().Any(r => Rune.GetUnicodeCategory(r) is
                    UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator))
                throw InvalidPath();
        }

        if (Path.GetExtension(path).ToLowerInvariant() is not
            (".flac" or ".mp3" or ".m4a" or ".ogg" or ".opus" or ".wav" or ".jpg" or ".jpeg" or ".png" or ".lrc"))
            throw new InvalidOperationException("music-unsupported-type");
    }

    /// <summary>Read the staged object only. Never resolve external references or open embedded URLs.</summary>
    public static async Task<MusicImportTags> InspectAsync(string localFile, string relativePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ValidatePath(relativePath);
        var ext = Path.GetExtension(relativePath).ToLowerInvariant();
        await using var file = new FileStream(localFile, FileMode.Open, FileAccess.Read, FileShare.Read, 8192, true);
        Require(file.Length is > 0 and <= 256 * 1024 * 1024);
        var tags = new Tags();
        try
        {
            if (ext is ".jpg" or ".jpeg" or ".png")
            {
                Require(file.Length <= MaxHeader);
                Require(ext == ".png"
                    ? CloudConflictLocalContent.ValidatePng(file, file.Length, ct, MaxArtworkPixels)
                    : CloudConflictLocalContent.ValidateJpeg(file, file.Length, ct, MaxArtworkPixels));
            }
            else if (ext == ".m4a")
            {
                await InspectMp4Async(file, tags, ct).ConfigureAwait(false);
            }
            else
            {
                if (ext == ".lrc") Require(file.Length <= 1024 * 1024);
                var header = new byte[Math.Min(file.Length, MaxHeader)];
                await file.ReadExactlyAsync(header, ct).ConfigureAwait(false);
                switch (ext)
                {
                    case ".flac": Flac(header, tags); break;
                    case ".mp3": Mp3(header, tags); break;
                    case ".wav": Wave(header, file.Length); break;
                    case ".opus":
                    case ".ogg": Ogg(header, tags, ext == ".opus"); break;
                    case ".lrc":
                        var text = StrictUtf8.GetString(header);
                        Require(!text.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')) && Stamp.IsMatch(text));
                        break;
                    default: throw InvalidContent();
                }
            }
        }
        catch (Exception ex) when (ex is ArgumentException or OverflowException or EndOfStreamException)
        {
            throw InvalidContent();
        }
        ct.ThrowIfCancellationRequested();
        return new(tags.Title, tags.Artist, tags.Album);
    }

    private sealed class Tags
    {
        public string? Title, Artist, Album;

        public void Set(string key, string value)
        {
            value = value.Trim('\0', '\uFEFF', ' ', '\r', '\n');
            if (value.Length is 0 or > 512 || value.Any(char.IsControl) || value.EnumerateRunes().Any(r => Rune.GetUnicodeCategory(r) == UnicodeCategory.Format)) return;
            switch (key.ToUpperInvariant())
            {
                case "TITLE": case "TIT2": case "©NAM": Title ??= value; break;
                case "ARTIST": case "TPE1": case "©ART": Artist ??= value; break;
                case "ALBUM": case "TALB": case "©ALB": Album ??= value; break;
            }
        }
    }

    private static void Flac(ReadOnlySpan<byte> data, Tags tags)
    {
        Require(data.StartsWith("fLaC"u8));
        data = data[4..];
        for (var i = 0; i < 256; i++)
        {
            Require(data.Length >= 4);
            var type = data[0] & 127;
            var last = (data[0] & 128) != 0;
            var length = Be(data) & 0x00ffffff;
            var body = data.Slice(4, length);
            if (i == 0)
                Require(type == 0 && length == 34 && BinaryPrimitives.ReadUInt16BigEndian(body) >= 16
                    && (BinaryPrimitives.ReadUInt32BigEndian(body[10..]) >> 12) > 0);
            else if (type == 4) Vorbis(body, tags);
            else Require(type is > 0 and < 127);
            data = data[(4 + length)..];
            if (last)
            {
                Require(data.Length >= 8 && data[0] == 255 && (data[1] & 254) == 248 && data[2] >= 16 && (data[3] & 1) == 0);
                return;
            }
        }
        throw InvalidContent();
    }

    private static void Vorbis(ReadOnlySpan<byte> data, Tags tags)
    {
        var offset = checked(4 + Le(data));
        var count = Le(data[offset..]);
        Require(count is >= 0 and <= 4096);
        offset += 4;
        for (var i = 0; i < count; i++)
        {
            var length = Le(data[offset..]);
            var field = data.Slice(offset + 4, length);
            offset += 4 + length;
            var split = field.IndexOf((byte)'=');
            if (split is > 0 and <= 16 && length <= 2048)
                tags.Set(Encoding.ASCII.GetString(field[..split]), Encoding.UTF8.GetString(field[(split + 1)..]));
        }
    }

    private static void Ogg(ReadOnlySpan<byte> data, Tags tags, bool opusOnly)
    {
        var opus = false;
        var serial = 0;
        var packet = 0;
        using var buffer = new MemoryStream();
        for (var page = 0; page < 256; page++)
        {
            Require(data.Length >= 27 && data.StartsWith("OggS"u8) && data[4] == 0 && Le(data[18..]) == page);
            if (page == 0)
            {
                Require(data[5] == 2);
                serial = Le(data[14..]);
            }
            Require(Le(data[14..]) == serial);
            var segments = data.Slice(27, data[26]);
            data = data[(27 + segments.Length)..];
            foreach (var size in segments)
            {
                buffer.Write(data[..size]);
                data = data[size..];
                if (size == 255) continue;
                var body = buffer.GetBuffer().AsSpan(0, (int)buffer.Length);
                if (packet == 0)
                {
                    opus = body.StartsWith("OpusHead"u8);
                    Require(opus ? body.Length >= 19 && body[9] > 0 :
                        !opusOnly && body.Length >= 30 && body.StartsWith("\x01vorbis"u8) && body[11] > 0);
                }
                else if (packet == 1)
                {
                    Require(opus ? body.StartsWith("OpusTags"u8) : body.StartsWith("\x03vorbis"u8));
                    Vorbis(body[(opus ? 8 : 7)..], tags);
                }
                else if (!opus && packet == 2) Require(body.StartsWith("\x05vorbis"u8));
                else { Require(!body.IsEmpty); return; }
                packet++;
                buffer.SetLength(0);
            }
        }
        throw InvalidContent();
    }

    private static void Wave(ReadOnlySpan<byte> data, long size)
    {
        Require(data.StartsWith("RIFF"u8) && Le(data[4..]) == size - 8 && data[8..].StartsWith("WAVE"u8));
        data = data[12..];
        size -= 12;
        var format = false;
        for (var i = 0; i < 256; i++)
        {
            var length = Le(data[4..]);
            Require(length >= 0);
            if (data.StartsWith("fmt "u8))
            {
                Require(length >= 16 && BinaryPrimitives.ReadUInt16LittleEndian(data[8..]) is 1 or 3 or 65534
                    && BinaryPrimitives.ReadUInt16LittleEndian(data[10..]) > 0 && Le(data[12..]) > 0);
                format = true;
            }
            if (data.StartsWith("data"u8))
            {
                Require(format && length > 0 && length <= size - 8);
                return;
            }
            data = data[checked(8 + length + (length & 1))..];
            size -= 8 + length + (length & 1);
        }
        throw InvalidContent();
    }

    private static int Synchsafe(ReadOnlySpan<byte> bytes)
    {
        Require((Be(bytes) & 0x80808080) == 0);
        return (bytes[0] << 21) | (bytes[1] << 14) | (bytes[2] << 7) | bytes[3];
    }

    private static void Mp3(ReadOnlySpan<byte> data, Tags tags)
    {
        if (data.StartsWith("ID3"u8))
        {
            Require(data.Length >= 10 && data[3] is 2 or 3 or 4);
            var length = Synchsafe(data[6..]);
            var frames = data.Slice(10, length);
            if (data[3] >= 3 && data[5] == 0)
            {
                for (var i = 0; i < 1024 && frames.Length >= 10 && frames[0] != 0; i++)
                {
                    var key = Encoding.ASCII.GetString(frames[..4]);
                    var size = data[3] == 4 ? Synchsafe(frames[4..]) : Be(frames[4..]);
                    var value = frames.Slice(10, size);
                    if (key is "TIT2" or "TPE1" or "TALB" && size is > 1 and <= 2048 && frames[9] == 0)
                    {
                        var encoding = value[0] switch
                        {
                            0 => Encoding.Latin1,
                            1 when value[1..].StartsWith(new byte[] { 254, 255 }) => Encoding.BigEndianUnicode,
                            1 => Encoding.Unicode,
                            2 => Encoding.BigEndianUnicode,
                            3 => Encoding.UTF8,
                            _ => throw InvalidContent()
                        };
                        tags.Set(key, encoding.GetString(value[1..]));
                    }
                    frames = frames[(10 + size)..];
                }
            }
            data = data[(10 + length + (data[3] == 4 && (data[5] & 16) != 0 ? 10 : 0))..];
        }
        ReadOnlySpan<int> rates = [44100, 48000, 32000];
        ReadOnlySpan<int> high = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
        ReadOnlySpan<int> low = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];
        for (var i = 0; i < 2; i++)
        {
            Require(data.Length >= 4 && data[0] == 255 && (data[1] & 230) == 226);
            var version = (data[1] >> 3) & 3;
            var rate = (data[2] >> 2) & 3;
            var bits = data[2] >> 4;
            Require(version != 1 && rate < 3 && bits is > 0 and < 15);
            var hz = rates[rate] / (version == 3 ? 1 : version == 2 ? 2 : 4);
            var bytes = (version == 3 ? 144000 * high[bits] : 72000 * low[bits]) / hz + ((data[2] >> 1) & 1);
            data = data[bytes..];
        }
    }

    private static async Task InspectMp4Async(FileStream file, Tags tags, CancellationToken ct)
    {
        var header = new byte[8];
        var media = false;
        var audio = false;
        for (var i = 0; file.Position < file.Length; i++)
        {
            Require(i < 256);
            await file.ReadExactlyAsync(header, ct).ConfigureAwait(false);
            var size = Be(header) - 8L;
            Require(size >= 0 && size <= file.Length - file.Position);
            if (i == 0) Require(header.AsSpan(4).SequenceEqual("ftyp"u8) && size >= 8);
            if (header.AsSpan(4).SequenceEqual("moov"u8))
            {
                Require(!audio && size <= MaxHeader);
                var body = new byte[size];
                await file.ReadExactlyAsync(body, ct).ConfigureAwait(false);
                var budget = 8192;
                WalkAtoms(body, tags, ref audio, ref budget, "");
                Require(audio);
            }
            else
            {
                media |= header.AsSpan(4).SequenceEqual("mdat"u8) && size > 0;
                file.Position += size;
            }
        }
        Require(audio && media);
    }

    private static void WalkAtoms(ReadOnlySpan<byte> atoms, Tags tags, ref bool audio, ref int budget, string parent)
    {
        while (!atoms.IsEmpty)
        {
            Require(--budget >= 0);
            var size = Be(atoms);
            Require(size >= 8 && size <= atoms.Length);
            var type = Encoding.Latin1.GetString(atoms.Slice(4, 4));
            var body = atoms[8..size];
            switch (parent, type)
            {
                case ("", "trak") or ("trak", "mdia") or ("mdia", "minf") or ("minf", "stbl")
                    or ("minf", "dinf") or ("", "udta") or ("meta", "ilst")
                    or ("ilst", "©nam" or "©ART" or "©alb"):
                    WalkAtoms(body, tags, ref audio, ref budget, type);
                    break;
                case ("udta", "meta"):
                    WalkAtoms(body[4..], tags, ref audio, ref budget, type);
                    break;
                case ("dinf", "dref"):
                    Require(body.Length == 20 && Be(body[4..]) == 1 && body[12..16].SequenceEqual("url "u8) && Be(body[16..]) == 1);
                    break;
                case ("mdia", "hdlr"):
                    Require(!body[8..12].SequenceEqual("vide"u8));
                    break;
                case ("stbl", "stsd"):
                    Require(body.Length >= 44 && Be(body[4..]) == 1);
                    audio |= body[12..16].SequenceEqual("mp4a"u8) || body[12..16].SequenceEqual("alac"u8);
                    break;
                case ("©nam" or "©ART" or "©alb", "data") when body.Length is > 8 and <= 2056:
                    tags.Set(parent, Encoding.UTF8.GetString(body[8..]));
                    break;
            }
            atoms = atoms[size..];
        }
    }

    private static int Be(ReadOnlySpan<byte> data) => BinaryPrimitives.ReadInt32BigEndian(data);
    private static int Le(ReadOnlySpan<byte> data) => BinaryPrimitives.ReadInt32LittleEndian(data);
    private static void Require(bool ok) { if (!ok) throw InvalidContent(); }
    private static InvalidOperationException InvalidContent() => new("music-invalid-content");
    private static InvalidOperationException InvalidPath() => new("music-invalid-path");
}
