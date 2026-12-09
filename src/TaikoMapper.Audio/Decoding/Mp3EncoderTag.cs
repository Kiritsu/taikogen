namespace TaikoMapper.Audio.Decoding;

/// <summary>
/// Finds whether an MP3's first frame carries an encoder tag: the "Xing"/"Info" frame that LAME (and ffmpeg, which
/// writes the same layout) puts first, with the encoder's name and the padding it added. osu!'s player removes that
/// padding when the tag is there, so the song starts earlier on its timeline than on a file without one.
/// </summary>
internal static class Mp3EncoderTag
{
    private const int ScanBytes = 256 * 1024; // past any ID3v2 tag, the first frame is near the start

    private static readonly int[] Mpeg1Bitrates = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
    private static readonly int[] Mpeg2Bitrates = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];
    private static readonly int[] Mpeg1Rates = [44100, 48000, 32000];

    /// <summary>True if the file's first MP3 frame is an info frame with a LAME-style encoder tag.</summary>
    public static bool IsPresent(string path)
    {
        using var stream = File.OpenRead(path);
        var start = Id3v2Length(stream);
        stream.Position = start;
        var buffer = new byte[ScanBytes];
        var read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        return IsPresent(buffer.AsSpan(0, read));
    }

    /// <summary>True if the first frame in <paramref name="data"/> (an MP3 stream after any ID3v2 tag) is a tagged info frame.</summary>
    internal static bool IsPresent(ReadOnlySpan<byte> data)
    {
        for (var pos = 0; pos + 4 <= data.Length; pos++)
        {
            if (FrameLength(data, pos) is not { } length)
                continue;
            // A real frame is followed by another: two in a row rule out a stray sync pattern in other data.
            if (pos + length + 4 <= data.Length && FrameLength(data, pos + length) is null)
                continue;
            return HasTag(data, pos);
        }
        return false;
    }

    /// <summary>Bytes taken by an ID3v2 tag at the start of the stream (0 if none).</summary>
    private static long Id3v2Length(Stream stream)
    {
        Span<byte> header = stackalloc byte[10];
        if (stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) < header.Length || header[0] != 'I' || header[1] != 'D' || header[2] != '3')
            return 0;
        var size = (header[6] & 0x7F) << 21 | (header[7] & 0x7F) << 14 | (header[8] & 0x7F) << 7 | (header[9] & 0x7F);
        var footer = (header[5] & 0x10) != 0 ? 10 : 0;
        return 10L + size + footer;
    }

    /// <summary>The length of a Layer III frame whose header starts at <paramref name="pos"/>, or null if there is none there.</summary>
    private static int? FrameLength(ReadOnlySpan<byte> d, int pos)
    {
        if (pos + 4 > d.Length || d[pos] != 0xFF || (d[pos + 1] & 0xE0) != 0xE0)
            return null;
        var version = (d[pos + 1] >> 3) & 3; // 3 MPEG-1, 2 MPEG-2, 0 MPEG-2.5
        var layer = (d[pos + 1] >> 1) & 3;   // 1 = Layer III
        var bitrateIndex = d[pos + 2] >> 4;
        var rateIndex = (d[pos + 2] >> 2) & 3;
        if (version == 1 || layer != 1 || bitrateIndex is 0 or 15 || rateIndex == 3)
            return null;

        var mpeg1 = version == 3;
        var bitrate = (mpeg1 ? Mpeg1Bitrates : Mpeg2Bitrates)[bitrateIndex] * 1000;
        var rate = Mpeg1Rates[rateIndex] / (mpeg1 ? 1 : version == 2 ? 2 : 4);
        var padding = (d[pos + 2] >> 1) & 1;
        return (mpeg1 ? 144 : 72) * bitrate / rate + padding;
    }

    private static bool HasTag(ReadOnlySpan<byte> d, int pos)
    {
        var mpeg1 = ((d[pos + 1] >> 3) & 3) == 3;
        var mono = (d[pos + 3] >> 6) == 3;
        var crc = (d[pos + 1] & 1) == 0 ? 2 : 0;
        var x = pos + 4 + crc + (mpeg1 ? (mono ? 17 : 32) : (mono ? 9 : 17));
        if (!(Is(d, x, "Xing") || Is(d, x, "Info")) || x + 8 > d.Length)
            return false;

        // The encoder tag follows the info fields the flags say are present: frames, bytes, table of contents, quality.
        var flags = d[x + 7];
        var tag = x + 8 + ((flags & 1) != 0 ? 4 : 0) + ((flags & 2) != 0 ? 4 : 0) + ((flags & 4) != 0 ? 100 : 0) + ((flags & 8) != 0 ? 4 : 0);
        return Is(d, tag, "LAME") || Is(d, tag, "Lavc") || Is(d, tag, "Lavf") || Is(d, tag, "L3.9");
    }

    private static bool Is(ReadOnlySpan<byte> d, int at, string text)
    {
        if (at < 0 || at + text.Length > d.Length)
            return false;
        for (var i = 0; i < text.Length; i++)
            if (d[at + i] != text[i])
                return false;
        return true;
    }
}
