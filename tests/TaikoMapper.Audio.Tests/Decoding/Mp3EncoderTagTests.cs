using NUnit.Framework;
using TaikoMapper.Audio.Decoding;

namespace TaikoMapper.Audio.Tests.Decoding;

public class Mp3EncoderTagTests
{
    private readonly List<string> _tempFiles = [];

    [TearDown]
    public void Cleanup()
    {
        foreach (var f in _tempFiles)
            File.Delete(f);
        _tempFiles.Clear();
    }

    // MPEG-1 Layer III, no CRC, 128 kbps, 44.1 kHz, no padding, joint stereo: 417-byte frames.
    private static readonly byte[] FrameHeader = [0xFF, 0xFB, 0x90, 0x44];
    private const int FrameBytes = 417;
    private const int TagOffset = 4 + 32; // header + stereo side info

    private static byte[] Frame(string? infoTag = null, string? encoder = null)
    {
        var frame = new byte[FrameBytes];
        FrameHeader.CopyTo(frame, 0);
        if (infoTag is null)
            return frame;
        Write(frame, TagOffset, infoTag);
        frame[TagOffset + 7] = 0x0F; // frames, bytes, table of contents and quality all present
        if (encoder is not null)
            Write(frame, TagOffset + 8 + 4 + 4 + 100 + 4, encoder);
        return frame;
    }

    private static void Write(byte[] into, int at, string text)
    {
        for (var i = 0; i < text.Length; i++)
            into[at + i] = (byte)text[i];
    }

    private string Mp3File(params byte[][] parts)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".mp3");
        File.WriteAllBytes(path, [.. parts.SelectMany(p => p)]);
        _tempFiles.Add(path);
        return path;
    }

    private static byte[] Id3(int size)
    {
        var tag = new byte[10 + size];
        Write(tag, 0, "ID3");
        tag[3] = 4;
        tag[6] = (byte)((size >> 21) & 0x7F);
        tag[7] = (byte)((size >> 14) & 0x7F);
        tag[8] = (byte)((size >> 7) & 0x7F);
        tag[9] = (byte)(size & 0x7F);
        tag[20] = 0xFF; // a sync-like byte inside the tag must not be taken for a frame
        tag[21] = 0xFB;
        return tag;
    }

    [Test]
    public void A_lame_info_frame_is_found_after_an_id3_tag()
    {
        var path = Mp3File(Id3(300_000), Frame("Info", "LAME3.100"), Frame(), Frame());

        Assert.That(Mp3EncoderTag.IsPresent(path), Is.True);
    }

    [Test]
    public void Ffmpeg_tags_count_too()
    {
        Assert.That(Mp3EncoderTag.IsPresent(Mp3File(Frame("Xing", "Lavc58.91"), Frame())), Is.True);
    }

    [Test]
    public void An_info_frame_without_an_encoder_tag_or_no_info_frame_is_not_tagged()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Mp3EncoderTag.IsPresent(Mp3File(Frame("Info"), Frame())), Is.False, "info frame without an encoder name");
            Assert.That(Mp3EncoderTag.IsPresent(Mp3File(Frame(), Frame(), Frame())), Is.False, "plain audio frames");
            Assert.That(Mp3EncoderTag.IsPresent(Mp3File([1, 2, 3])), Is.False, "not an MP3 at all");
        });
    }
}
