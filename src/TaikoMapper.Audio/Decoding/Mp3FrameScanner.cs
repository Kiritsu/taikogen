using System.Buffers.Binary;
using NLayer;

namespace TaikoMapper.Audio.Decoding;

/// <summary>
/// Finds the audio frames of an MP3 file, in order, skipping tags (ID3v2, ID3v1, APE), the encoder's info frame
/// and junk between frames.
/// </summary>
/// <remarks>
/// Frames are taken the way NLayer's own reader takes them, so decoded audio starts on the same sample as before
/// (the MP3 start-delay trim in <see cref="AudioDecoder"/> was tuned on that): the first frame's "Xing"/"Info"/"VBRI"
/// info frame is skipped, the frames after it are all kept. Where NLayer accepts any one sync-like header, this
/// also asks that a frame found after junk be followed by another of the same version, layer and sample rate.
/// </remarks>
internal static class Mp3FrameScanner
{
    /// <summary>An audio frame: where it starts in the file, and its header.</summary>
    public readonly record struct Frame(int Offset, MpegFrameHeader Header);

    public static List<Frame> Scan(ReadOnlySpan<byte> data)
    {
        var frames = new List<Frame>(data.Length / 400 + 1); // ~one frame per 400 bytes at 128 kbps
        MpegFrameHeader? first = null;
        var pos = 0;
        var next = -1; // where the frame after the last one found starts

        while (pos + MpegFrameHeader.Size <= data.Length)
        {
            var rest = data[pos..];
            var tag = TagLength(rest);
            if (tag > 0)
            {
                pos += tag;
                continue;
            }

            if (MpegFrameHeader.TryRead(rest, out var header)
                && (first is null || first.Value.Matches(header))
                && header.Length <= rest.Length
                && (pos == next || FollowedByFrame(data, pos + header.Length, header)))
            {
                var isInfo = first is null && IsInfoFrame(rest[..header.Length], header);
                first ??= header;
                if (!isInfo)
                    frames.Add(new Frame(pos, header));
                pos = next = pos + header.Length;
                continue;
            }

            pos++;
        }

        return frames;
    }

    /// <summary>True if a frame like <paramref name="header"/> (or a tag, or the end of the file) starts at <paramref name="at"/>.</summary>
    private static bool FollowedByFrame(ReadOnlySpan<byte> data, int at, MpegFrameHeader header)
    {
        if (at + MpegFrameHeader.Size > data.Length)
            return true;
        var rest = data[at..];
        return TagLength(rest) > 0 || (MpegFrameHeader.TryRead(rest, out var nextHeader) && header.Matches(nextHeader));
    }

    /// <summary>The first frame's "Xing"/"Info" (LAME, ffmpeg) or "VBRI" (Fraunhofer) block: stream info, not audio.</summary>
    private static bool IsInfoFrame(ReadOnlySpan<byte> frame, MpegFrameHeader header)
    {
        if (header.Layer != MpegLayer.LayerIII)
            return false;
        var xing = MpegFrameHeader.Size + (header.HasCrc ? 2 : 0) + header.SideInfoLength;
        return Is(frame, xing, "Xing") || Is(frame, xing, "Info") || Is(frame, 36, "VBRI");
    }

    /// <summary>Bytes taken by an ID3v2, ID3v1 or APE tag starting at the start of <paramref name="data"/> (0 if none).</summary>
    private static int TagLength(ReadOnlySpan<byte> data)
    {
        if (Is(data, 0, "ID3") && data.Length >= 10 && data[3] is >= 2 and <= 4 && data[4] != 0xFF
            && ((data[6] | data[7] | data[8] | data[9]) & 0x80) == 0)
        {
            var size = data[6] << 21 | data[7] << 14 | data[8] << 7 | data[9];
            var footer = (data[5] & 0x10) != 0 ? 10 : 0;
            return 10 + size + footer;
        }
        if (Is(data, 0, "TAG+"))
            return 227; // extended ID3v1 block, followed by the plain ID3v1 tag
        if (Is(data, 0, "TAG"))
            return 128;
        if (Is(data, 0, "APETAGEX") && data.Length >= 32)
        {
            var isHeader = (data[23] & 0x20) != 0; // a header is followed by the items and a footer; a footer ends the tag
            var size = BinaryPrimitives.ReadInt32LittleEndian(data[12..]); // items + footer
            return isHeader && size > 0 && size <= data.Length - 32 ? 32 + size : 32;
        }
        return 0;
    }

    private static bool Is(ReadOnlySpan<byte> data, int at, string text)
    {
        if (at < 0 || at + text.Length > data.Length)
            return false;
        for (var i = 0; i < text.Length; i++)
            if (data[at + i] != text[i])
                return false;
        return true;
    }
}
