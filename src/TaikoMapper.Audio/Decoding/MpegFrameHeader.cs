using NLayer;

namespace TaikoMapper.Audio.Decoding;

/// <summary>
/// The 4-byte header of an MPEG audio frame (Layer I, II or III; MPEG-1, 2 or 2.5): what the frame holds and how
/// long it is. Free-format frames (bitrate index 0), whose length the header does not give, are not supported.
/// </summary>
internal readonly struct MpegFrameHeader
{
    public const int Size = 4;

    // kbit/s by [MPEG-1 ? 0 : 1][layer - 1][bitrate index]
    private static readonly int[][][] Bitrates =
    [
        [
            [0, 32, 64, 96, 128, 160, 192, 224, 256, 288, 320, 352, 384, 416, 448],
            [0, 32, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384],
            [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320],
        ],
        [
            [0, 32, 48, 56, 64, 80, 96, 112, 128, 144, 160, 176, 192, 224, 256],
            [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160],
            [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160],
        ],
    ];

    private static readonly int[] Mpeg1Rates = [44100, 48000, 32000];

    private readonly uint _bits;

    private MpegFrameHeader(uint bits) => _bits = bits;

    public MpegVersion Version => ((_bits >> 19) & 3) switch
    {
        3 => MpegVersion.Version1,
        2 => MpegVersion.Version2,
        0 => MpegVersion.Version25,
        _ => MpegVersion.Unknown,
    };

    public MpegLayer Layer => (MpegLayer)(4 - ((_bits >> 17) & 3)); // 1 → III, 2 → II, 3 → I

    public bool HasCrc => (_bits & 0x10000) == 0;

    public int BitrateIndex => (int)(_bits >> 12) & 0xF;

    public int SampleRateIndex => (int)(_bits >> 10) & 3;

    public int Padding => (int)(_bits >> 9) & 1;

    public MpegChannelMode ChannelMode => (MpegChannelMode)((_bits >> 6) & 3);

    public int ChannelModeExtension => (int)(_bits >> 4) & 3;

    public bool IsCopyrighted => (_bits & 8) != 0;

    public int Channels => ChannelMode == MpegChannelMode.Mono ? 1 : 2;

    public int Bitrate => Bitrates[Version == MpegVersion.Version1 ? 0 : 1][(int)Layer - 1][BitrateIndex] * 1000;

    public int SampleRate => Mpeg1Rates[SampleRateIndex] / Version switch
    {
        MpegVersion.Version1 => 1,
        MpegVersion.Version2 => 2,
        _ => 4,
    };

    /// <summary>Samples per channel the frame decodes to.</summary>
    public int SampleCount => Layer switch
    {
        MpegLayer.LayerI => 384,
        MpegLayer.LayerIII when Version != MpegVersion.Version1 => 576,
        _ => 1152,
    };

    /// <summary>Bytes in the frame, header included.</summary>
    public int Length => Layer switch
    {
        MpegLayer.LayerI => (12 * Bitrate / SampleRate + Padding) * 4,
        MpegLayer.LayerIII when Version != MpegVersion.Version1 => 72 * Bitrate / SampleRate + Padding,
        _ => 144 * Bitrate / SampleRate + Padding,
    };

    /// <summary>Bytes of Layer III side information after the header (and CRC).</summary>
    public int SideInfoLength => (Version == MpegVersion.Version1, ChannelMode == MpegChannelMode.Mono) switch
    {
        (true, false) => 32,
        (false, true) => 9,
        _ => 17,
    };

    /// <summary>
    /// Bytes a Layer III frame adds to the decoder's bit reservoir: everything after the header, CRC and side
    /// information (the "main data" slots).
    /// </summary>
    public int MainDataLength => Length - Size - (HasCrc ? 2 : 0) - SideInfoLength;

    /// <summary>
    /// True if <paramref name="other"/> can belong to the same stream: same version, layer and sample rate. Checking
    /// it keeps a sync-like pattern in tag or junk data from being taken for a frame.
    /// </summary>
    public bool Matches(MpegFrameHeader other) => ((_bits ^ other._bits) & 0x001E0C00) == 0;

    /// <summary>Reads a header at the start of <paramref name="data"/>, if one is there.</summary>
    public static bool TryRead(ReadOnlySpan<byte> data, out MpegFrameHeader header)
    {
        header = default;
        if (data.Length < Size)
            return false;

        var bits = (uint)(data[0] << 24 | data[1] << 16 | data[2] << 8 | data[3]);
        if ((bits & 0xFFE00000) != 0xFFE00000 // frame sync
            || ((bits >> 19) & 3) == 1         // reserved version
            || ((bits >> 17) & 3) == 0         // reserved layer
            || ((bits >> 12) & 0xF) is 0 or 15 // free format, or invalid bitrate
            || ((bits >> 10) & 3) == 3)        // reserved sample rate
            return false;

        header = new MpegFrameHeader(bits);
        return true;
    }
}
