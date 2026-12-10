using NUnit.Framework;
using TaikoMapper.Audio.Decoding;

namespace TaikoMapper.Audio.Tests.Decoding;

/// <summary>
/// MP3 decoding keeps every frame in its place: the decoded length is the frame count × 1,152, and a click
/// put in frame k comes out at the same offset from k × 1,152 all through the song.
/// </summary>
public class Mp3DecoderTests
{
    private readonly List<string> _tempFiles = [];

    [TearDown]
    public void Cleanup()
    {
        foreach (var f in _tempFiles)
            File.Delete(f);
        _tempFiles.Clear();
    }

    [Test]
    public void Every_frame_is_decoded_across_the_reservoir_wrap()
    {
        // 540 bytes of main data a frame: after 2,048 frames exactly 4 × 8,192 bytes have gone into NLayer's
        // reservoir ring, the point where its MpegFile reader lost frame 2,048 and played the rest 24 ms early.
        const int frames = 2100;
        int[] clicks = [10, 1000, 2000, 2045, 2048, 2051, 2090]; // 3 frames apart or more: each click decodes alone
        var mp3 = SyntheticMp3.Frames(frames, clicks.ToHashSet());

        var (pcm, channels, sampleRate) = Mp3Decoder.Decode(mp3);

        Assert.Multiple(() =>
        {
            Assert.That(sampleRate, Is.EqualTo(SyntheticMp3.SampleRate));
            Assert.That(channels, Is.EqualTo(2));
            Assert.That(pcm.Length / channels, Is.EqualTo(frames * SyntheticMp3.FrameSamples), "one frame of audio per MP3 frame");
        });

        var reference = Click(pcm, channels, clicks[0]);
        Assert.That(reference.Peak, Is.GreaterThan(0.01f), "the synthetic click decodes to sound");
        foreach (var k in clicks)
        {
            var click = Click(pcm, channels, k);
            Assert.Multiple(() =>
            {
                Assert.That(click.Offset, Is.EqualTo(reference.Offset), $"click in frame {k} is where its frame is");
                Assert.That(click.Peak, Is.EqualTo(reference.Peak).Within(1e-5), $"click in frame {k} is decoded, not silenced");
            });
        }
    }

    [Test]
    public void Tags_and_the_info_frame_are_not_audio()
    {
        // NLayer skips the encoder's info frame too, so songs start on the same sample as before (the MP3 start trim
        // was tuned on that).
        const int frames = 20;
        var mp3 = Concat(SyntheticMp3.Id3v2(3000), SyntheticMp3.InfoFrame(), SyntheticMp3.Frames(frames, new HashSet<int> { 0, 5 }), SyntheticMp3.Id3v1());

        var (pcm, channels, _) = Mp3Decoder.Decode(mp3);

        Assert.Multiple(() =>
        {
            Assert.That(pcm.Length / channels, Is.EqualTo(frames * SyntheticMp3.FrameSamples));
            Assert.That(Click(pcm, channels, 5).Offset, Is.EqualTo(Click(pcm, channels, 0).Offset), "the first audio frame starts the output");
        });
    }

    [Test]
    public void Junk_between_frames_is_skipped_without_moving_later_frames()
    {
        var head = SyntheticMp3.Frames(30, new HashSet<int> { 5 });
        var junk = new byte[777];
        junk[100] = 0xFF; // a lone sync-like pattern in the junk is not a frame
        junk[101] = 0xFB;
        junk[102] = 0xB4;
        var tail = SyntheticMp3.Frames(30, new HashSet<int> { 5 });

        var (pcm, channels, _) = Mp3Decoder.Decode(Concat(head, junk, tail));

        Assert.Multiple(() =>
        {
            Assert.That(pcm.Length / channels, Is.EqualTo(60 * SyntheticMp3.FrameSamples));
            Assert.That(Click(pcm, channels, 35).Offset, Is.EqualTo(Click(pcm, channels, 5).Offset));
        });
    }

    [Test]
    public void A_frame_whose_borrowed_data_is_missing_becomes_silence_of_its_own_length()
    {
        // A stream cut out of a longer one: the first frame's main data began in a frame that is not there.
        const int frames = 12;
        var mp3 = SyntheticMp3.Frames(frames, new HashSet<int> { 3 }, firstBorrow: 300);

        var (pcm, channels, _) = Mp3Decoder.Decode(mp3);

        Assert.Multiple(() =>
        {
            Assert.That(pcm.Length / channels, Is.EqualTo(frames * SyntheticMp3.FrameSamples));
            Assert.That(pcm.AsSpan(0, SyntheticMp3.FrameSamples * channels).ToArray(), Is.All.EqualTo(0f), "first frame silent");
            Assert.That(Click(pcm, channels, 3).Peak, Is.GreaterThan(0.01f), "later frames decode");
        });
    }

    [Test]
    public void A_file_without_mpeg_frames_is_rejected()
    {
        Assert.That(() => Mp3Decoder.Decode(new byte[5000]), Throws.TypeOf<InvalidDataException>());
    }

    [Test]
    public void AudioDecoder_decodes_every_frame_and_trims_the_mp3_start_delay()
    {
        const int frames = 2100;
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".mp3");
        File.WriteAllBytes(path, SyntheticMp3.Frames(frames, new HashSet<int>()));
        _tempFiles.Add(path);

        var audio = AudioDecoder.Decode(path, targetSampleRate: SyntheticMp3.SampleRate);

        // No encoder tag: the 22 ms untagged trim, 1,056 samples at 48 kHz.
        Assert.That(audio.Length, Is.EqualTo(frames * SyntheticMp3.FrameSamples - 1056));
    }

    /// <summary>Where the loudest sample of the click in frame <paramref name="k"/> lands, relative to the frame's start.</summary>
    private static (int Offset, float Peak) Click(float[] pcm, int channels, int k)
    {
        var start = k * SyntheticMp3.FrameSamples;
        var end = Math.Min(pcm.Length / channels, start + 3 * SyntheticMp3.FrameSamples);
        var best = start;
        var peak = 0f;
        for (var i = start; i < end; i++)
        {
            var v = Math.Abs(pcm[i * channels]);
            if (v > peak)
            {
                peak = v;
                best = i;
            }
        }

        return (best - start, peak);
    }

    private static byte[] Concat(params byte[][] parts) => [.. parts.SelectMany(p => p)];
}
