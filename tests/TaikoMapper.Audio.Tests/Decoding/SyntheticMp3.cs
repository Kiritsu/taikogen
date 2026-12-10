namespace TaikoMapper.Audio.Tests.Decoding;

/// <summary>
/// Builds valid MP3 streams bit by bit, so decoder tests need no encoder and no recorded audio. Frames are
/// MPEG-1 Layer III, 48 kHz, 192 kbps, plain stereo, no CRC, no padding: 576 bytes, of which 540 are main data
/// (the bit reservoir's share), and 1,152 samples. Each frame's main data starts some bytes back in the frames
/// before it, as encoders do with the reservoir. A frame is silent, or holds a click: one spectral line, the
/// same in every click frame, so each click decodes to the same waveform at the same place in its frame.
/// </summary>
internal static class SyntheticMp3
{
    public const int SampleRate = 48000;
    public const int FrameSamples = 1152;
    public const int FrameBytes = 576;
    public const int MainDataBytes = FrameBytes - 4 - SideInfoBytes;

    private const int SideInfoBytes = 32;
    private const int ClickGain = 230; // global gain: 2^((230 - 210) / 4) = 32× the unit amplitude

    /// <summary>MPEG-1 Layer III, no CRC, 192 kbps, 48 kHz, no padding, stereo.</summary>
    private static readonly byte[] Header = [0xFF, 0xFB, 0xB4, 0x00];

    /// <summary>
    /// <paramref name="count"/> audio frames. Every frame's main data begins <paramref name="borrow"/> bytes before
    /// the frame, the first frame's <paramref name="firstBorrow"/> bytes before it (more than 0 is a stream cut out
    /// of a longer one: those bytes are not there).
    /// </summary>
    public static byte[] Frames(int count, IReadOnlySet<int> clicks, int borrow = 200, int firstBorrow = 0)
    {
        // The main data of all frames as one stream: frame k's share of it is bytes [k * 540, (k + 1) * 540).
        var mainData = new byte[count * MainDataBytes];
        foreach (var k in clicks)
        {
            var start = k * MainDataBytes - (k == 0 ? firstBorrow : borrow);
            var bits = new BitWriter(mainData, start * 8);
            // Granule 0, both channels: no scale factors (scalefac_compress 0), then the count1 region with table B,
            // where the quadruple (1, 0, 0, 0) is the code 0111, followed by its sign bit (0 = positive).
            bits.Write(0b0111_0, 5);
            bits.Write(0b0111_0, 5);
        }

        var stream = new byte[count * FrameBytes];
        for (var k = 0; k < count; k++)
        {
            var frame = stream.AsSpan(k * FrameBytes, FrameBytes);
            Header.CopyTo(frame);
            SideInfo(k == 0 ? firstBorrow : borrow, clicks.Contains(k)).CopyTo(frame[4..]);
            mainData.AsSpan(k * MainDataBytes, MainDataBytes).CopyTo(frame[(4 + SideInfoBytes)..]);
        }

        return stream;
    }

    /// <summary>A first frame carrying a LAME-style "Info" block, as encoders write ahead of the audio.</summary>
    public static byte[] InfoFrame()
    {
        var frame = new byte[FrameBytes];
        Header.CopyTo(frame, 0);
        "Info"u8.CopyTo(frame.AsSpan(4 + SideInfoBytes));
        return frame;
    }

    /// <summary>An ID3v2.4 tag of <paramref name="size"/> bytes of body, holding a frame-sync-like pattern.</summary>
    public static byte[] Id3v2(int size)
    {
        var tag = new byte[10 + size];
        "ID3"u8.CopyTo(tag);
        tag[3] = 4;
        tag[6] = (byte)((size >> 21) & 0x7F);
        tag[7] = (byte)((size >> 14) & 0x7F);
        tag[8] = (byte)((size >> 7) & 0x7F);
        tag[9] = (byte)(size & 0x7F);
        Header.CopyTo(tag, 20); // a whole frame header inside the tag must not be taken for audio
        return tag;
    }

    /// <summary>A 128-byte ID3v1 tag, as found at the end of files.</summary>
    public static byte[] Id3v1()
    {
        var tag = new byte[128];
        "TAG"u8.CopyTo(tag);
        return tag;
    }

    private static byte[] SideInfo(int mainDataBegin, bool click)
    {
        var side = new byte[SideInfoBytes];
        var bits = new BitWriter(side, 0);
        bits.Write(mainDataBegin, 9);
        bits.Write(0, 3); // private bits
        bits.Write(0, 8); // scfsi, both channels
        for (var granule = 0; granule < 2; granule++)
        {
            for (var channel = 0; channel < 2; channel++)
            {
                var sound = click && granule == 0;
                bits.Write(sound ? 5 : 0, 12);         // part2_3_length: the bits of main data used
                bits.Write(0, 9);                      // big_values
                bits.Write(sound ? ClickGain : 0, 8);  // global_gain
                bits.Write(0, 4);                      // scalefac_compress
                bits.Write(0, 1);                      // window_switching_flag: long blocks
                bits.Write(0, 15);                     // table_select ×3
                bits.Write(0, 4);                      // region0_count
                bits.Write(0, 3);                      // region1_count
                bits.Write(0, 1);                      // preflag
                bits.Write(0, 1);                      // scalefac_scale
                bits.Write(1, 1);                      // count1table_select: table B
            }
        }

        return side;
    }

    private sealed class BitWriter(byte[] target, int bitPosition)
    {
        private int _position = bitPosition;

        public void Write(int value, int bitCount)
        {
            for (var b = bitCount - 1; b >= 0; b--, _position++)
                if (((value >> b) & 1) != 0)
                    target[_position >> 3] |= (byte)(0x80 >> (_position & 7));
        }
    }
}
