using NAudio.Wave;
using NUnit.Framework;
using TaikoMapper.Audio.Decoding;

namespace TaikoMapper.Agent.Tests;

public class LinkedSongsTests
{
    [TestCase("Rick Astley - Never Gonna Give You Up (Official Music Video)", "RickAstleyVEVO", "Rick Astley", "Never Gonna Give You Up")]
    [TestCase("Vlent1 - Unwelcome School【Hardbass Remix】(feat. Kyureta)", "Vlent1", "Vlent1", "Unwelcome School【Hardbass Remix】(feat. Kyureta)")]
    [TestCase("YOASOBI「アイドル」 Official Music Video", "Ayase / YOASOBI", "YOASOBI", "アイドル")]
    [TestCase("Idol", "YOASOBI - Topic", "YOASOBI", "Idol")]
    [TestCase("【MV】Song Name", "Some Channel", "Some Channel", "Song Name")]
    [TestCase("Artist – \"Quoted Song\" [Lyrics]", "Uploader", "Artist", "Quoted Song")]
    [TestCase("Band - Song | Official Video", "Band", "Band", "Song")]
    [TestCase("Song - Remastered 2011 - Band", "Band - Topic", "Band", "Song - Remastered 2011 - Band")]
    [TestCase("(Official Video)", "Band", "Band", "(Official Video)")]
    public void Songs_are_named_after_their_video(string videoTitle, string channel, string artist, string title)
    {
        var named = SongNames.FromVideo(videoTitle, channel);
        Assert.That(named, Is.EqualTo((artist, title)));
    }

    [Test]
    public void Names_stay_within_the_sites_limit()
    {
        var (artist, title) = SongNames.FromVideo(new string('a', 300) + " - " + new string('b', 300), "c");
        Assert.Multiple(() =>
        {
            Assert.That(artist, Has.Length.EqualTo(200));
            Assert.That(title, Has.Length.EqualTo(200));
        });
    }

    [TestCase("https://example.com/watch?v=dQw4w9WgXcQ", "Only YouTube links")]
    [TestCase("https://www.youtube.com/feed/subscriptions", "isn't a YouTube video")]
    public void Only_youtube_videos_are_fetched(string link, string problem)
    {
        var path = Path.Combine(Path.GetTempPath(), $"taiko-link-{Guid.NewGuid():N}.mp3");
        var error = Assert.ThrowsAsync<InvalidOperationException>(() => LinkedSongs.FetchAsync(link, path, CancellationToken.None));
        Assert.Multiple(() =>
        {
            Assert.That(error!.Message, Does.Contain(problem));
            Assert.That(File.Exists(path), Is.False);
        });
    }

    // YouTube's audio is AAC: made here with Windows' own encoder, then made an .mp3 the way a fetched song is.
    [Test]
    [Platform("Win")]
    public void Aac_audio_becomes_an_mp3_the_mapper_decodes()
    {
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"taiko-link-{Guid.NewGuid():N}")).FullName;
        try
        {
            var wav = Path.Combine(folder, "tone.wav");
            var format = new WaveFormat(44100, 16, 2);
            using (var writer = new WaveFileWriter(wav, format))
            {
                for (var i = 0; i < 44100 * 3; i++)
                {
                    var sample = (short)(Math.Sin(2 * Math.PI * 440 * i / 44100.0) * 8000);
                    writer.WriteSample(sample / 32768f);
                    writer.WriteSample(sample / 32768f);
                }
            }
            var m4a = Path.Combine(folder, "tone.m4a");
            using (var reader = new WaveFileReader(wav))
                MediaFoundationEncoder.EncodeToAac(reader, m4a);

            var mp3 = Path.Combine(folder, "audio.mp3");
            LinkedSongs.ToMp3(m4a, mp3);
            var decoded = AudioDecoder.Decode(mp3);

            Assert.Multiple(() =>
            {
                Assert.That(decoded.DurationSeconds, Is.EqualTo(3.0).Within(0.15));
                Assert.That(decoded.Samples.Skip(decoded.SampleRate).Take(decoded.SampleRate).Max(), Is.GreaterThan(0.1f), "the tone is there");
            });
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
