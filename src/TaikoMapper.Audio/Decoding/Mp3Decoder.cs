using NLayer;

namespace TaikoMapper.Audio.Decoding;

/// <summary>
/// Decodes an MP3 file to interleaved float PCM with every frame in place: each frame found by
/// <see cref="Mp3FrameScanner"/> becomes exactly its own length of audio, so nothing after a bad frame moves in time.
/// Frames are decoded one at a time by NLayer's <see cref="MpegFrameDecoder"/>.
/// </summary>
/// <remarks>
/// <para>
/// NLayer's own reader (<c>MpegFile</c>) silently loses frames. Its Layer III decoder keeps the main data of recent
/// frames in an 8 KiB ring (the bit reservoir) and marks the ring empty with the same index it wraps to after writing
/// the ring's last byte. When the main data fed in since the decoder was last reset adds up to an exact multiple of
/// 8,192 bytes, the next frame sees an "empty" reservoir: if its data begins in an earlier frame, as most do, it
/// decodes to nothing and <c>MpegFile</c> moves on, so everything after it plays one frame (~24 ms) early. Frames of
/// a constant-bitrate 48 kHz stereo file all add a multiple of 4 bytes, so this happens every 2,048 frames (~49 s);
/// at 44.1 kHz, padding varies the frame size and it strikes now and then.
/// </para>
/// <para>
/// Here the bytes fed are counted, and before such a frame the decoder is reset and re-primed with the frames just
/// before it. That rebuilds its reservoir and filter state exactly as they were, so the frame decodes as it would
/// have. A frame that still yields nothing or throws (damaged data, or the stream's first frame borrowing from a frame
/// that was cut away) becomes silence of its own length.
/// </para>
/// </remarks>
internal static class Mp3Decoder
{
    private const int ReservoirBytes = 8192; // NLayer's BitReservoir ring size

    // Re-priming replays at least this much main data before the frame (a frame may reach back up to 511 bytes),
    // and at least this many frames, so the frame before it decodes with its own reservoir intact.
    private const int PrimeBytes = 1024;
    private const int PrimeFrames = 4;

    /// <summary>Decodes a whole MP3 file held in memory.</summary>
    /// <exception cref="InvalidDataException">No MPEG audio frames found.</exception>
    public static (float[] Interleaved, int Channels, int SampleRate) Decode(byte[] file)
    {
        var frames = Mp3FrameScanner.Scan(file);
        if (frames.Count == 0)
            throw new InvalidDataException("No MPEG audio frames found.");

        var channels = frames[0].Header.Channels;
        var samples = 0L;
        foreach (var f in frames)
            samples += f.Header.SampleCount;

        var output = new float[samples * channels];
        new Run(file, frames, output, channels).DecodeAll();
        return (output, channels, frames[0].Header.SampleRate);
    }

    private sealed class Run(byte[] file, List<Mp3FrameScanner.Frame> frames, float[] output, int channels)
    {
        private readonly MpegFrameDecoder _decoder = new();
        private readonly FrameReader _frame = new(file);
        private readonly float[] _decoded = new float[2 * 1152]; // one frame, interleaved
        private long _fed; // main-data bytes NLayer's reservoir has taken since the decoder was last reset

        public void DecodeAll()
        {
            var at = 0L;
            for (var i = 0; i < frames.Count; i++)
            {
                var header = frames[i].Header;
                var primed = false;
                if (header.Layer == MpegLayer.LayerIII && _fed > 0 && _fed % ReservoirBytes == 0)
                {
                    Prime(i);
                    primed = true;
                }

                var n = TryDecode(i);
                if (n == 0 && !primed && i > 0)
                {
                    Prime(i);
                    n = TryDecode(i);
                }

                Write(n, header.Channels, at, header.SampleCount); // n == 0 leaves the frame's silence
                at += (long)header.SampleCount * channels;
            }
        }

        /// <summary>Resets the decoder and replays the frames before frame <paramref name="i"/>, discarding their audio.</summary>
        private void Prime(int i)
        {
            _decoder.Reset();
            _fed = 0;

            var start = i;
            var bytes = 0;
            while (start > 0 && (bytes < PrimeBytes || i - start < PrimeFrames))
                bytes += frames[--start].Header.MainDataLength;
            for (var k = start; k < i; k++)
                TryDecode(k);
        }

        /// <summary>Decodes frame <paramref name="i"/> into the scratch buffer; returns the floats written (0 if it failed).</summary>
        private int TryDecode(int i)
        {
            var (offset, header) = frames[i];
            _frame.Point(offset, header);
            try
            {
                return _decoder.DecodeFrame(_frame, _decoded, 0);
            }
            catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or IndexOutOfRangeException
                                           or ArgumentException or InvalidOperationException)
            {
                return 0; // damaged frame
            }
            finally
            {
                // A complete frame always gets its main data into the reservoir: the side info that precedes it is fixed-size.
                if (header.Layer == MpegLayer.LayerIII)
                    _fed += header.MainDataLength;
            }
        }

        /// <summary>Copies one decoded frame to the output, converting mono ↔ stereo if the frame differs from the stream.</summary>
        private void Write(int n, int frameChannels, long at, int sampleCount)
        {
            if (n == 0)
                return;
            if (frameChannels == channels)
            {
                Array.Copy(_decoded, 0, output, at, n);
                return;
            }

            for (var s = 0; s < sampleCount; s++)
            {
                var o = at + (long)s * channels;
                if (frameChannels == 1)
                    output[o] = output[o + 1] = _decoded[s];
                else
                    output[o] = 0.5f * (_decoded[2 * s] + _decoded[2 * s + 1]);
            }
        }
    }

    /// <summary>One frame of the file as NLayer's decoder reads it: its header, then its bits after the header and CRC.</summary>
    private sealed class FrameReader(byte[] file) : IMpegFrame
    {
        private MpegFrameHeader _header;
        private int _offset;
        private int _readOffset;
        private ulong _bitBucket;
        private int _bitsInBucket;

        public void Point(int offset, MpegFrameHeader header)
        {
            _offset = offset;
            _header = header;
            Reset();
        }

        public int SampleRate => _header.SampleRate;
        public int SampleRateIndex => _header.SampleRateIndex;
        public int FrameLength => _header.Length;
        public int BitRate => _header.Bitrate;
        public MpegVersion Version => _header.Version;
        public MpegLayer Layer => _header.Layer;
        public MpegChannelMode ChannelMode => _header.ChannelMode;
        public int ChannelModeExtension => _header.ChannelModeExtension;
        public int SampleCount => _header.SampleCount;
        public int BitRateIndex => _header.BitrateIndex;
        public bool IsCopyrighted => _header.IsCopyrighted;
        public bool HasCrc => _header.HasCrc;
        public bool IsCorrupted => false;

        public void Reset()
        {
            _readOffset = MpegFrameHeader.Size + (_header.HasCrc ? 2 : 0);
            _bitBucket = 0;
            _bitsInBucket = 0;
        }

        public int ReadBits(int bitCount)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(bitCount, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(bitCount, 32);
            while (_bitsInBucket < bitCount)
            {
                if (_readOffset >= _header.Length)
                    throw new EndOfStreamException("Read past the end of the MP3 frame.");
                _bitBucket = _bitBucket << 8 | file[_offset + _readOffset++];
                _bitsInBucket += 8;
            }

            _bitsInBucket -= bitCount;
            return (int)((_bitBucket >> _bitsInBucket) & ((1UL << bitCount) - 1));
        }
    }
}
