using NAudio.Wave;
using TaikoMapper.Remote;
using YoutubeExplode;
using YoutubeExplode.Exceptions;
using YoutubeExplode.Videos;
using YoutubeExplode.Videos.Streams;

namespace TaikoMapper.Agent;

/// <summary>The names a song fetched from a link goes by.</summary>
public sealed record LinkedSong(string Artist, string Title);

/// <summary>
/// Fetches a song from a link to a YouTube video, with YoutubeExplode (https://github.com/Tyrrrz/YoutubeExplode, MIT):
/// the video's best AAC audio, made an .mp3 by Windows' Media Foundation (osu! plays .mp3 and .ogg, not .m4a), and
/// the names its video gives it (<see cref="SongNames"/>).
/// </summary>
public static class LinkedSongs
{
    public static async Task<LinkedSong> FetchAsync(string link, string mp3Path, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(link);
        ArgumentException.ThrowIfNullOrEmpty(mp3Path);
        if (JobLimits.LinkProblem(link) is { } problem)
            throw new InvalidOperationException(problem);
        if (VideoId.TryParse(link.Trim()) is not { } id)
            throw new InvalidOperationException("That link isn't a YouTube video's.");

        var youtube = new YoutubeClient();
        try
        {
            var video = await youtube.Videos.GetAsync(id, cancellationToken);
            if (video.Duration is not { } duration)
                throw new InvalidOperationException("Live streams can't be used: choose a video.");
            if (duration > TimeSpan.FromMinutes(JobLimits.MaxLinkedSongMinutes))
                throw new InvalidOperationException($"The video is longer than {JobLimits.MaxLinkedSongMinutes} minutes.");

            // AAC (in .mp4), which Windows decodes; the video's own language first when it has dubbed tracks.
            var manifest = await youtube.Videos.Streams.GetManifestAsync(id, cancellationToken);
            var audio = manifest.GetAudioOnlyStreams()
                            .Where(s => s.Container == Container.Mp4)
                            .OrderByDescending(s => s.IsAudioLanguageDefault != false)
                            .ThenByDescending(s => s.Bitrate.BitsPerSecond)
                            .FirstOrDefault()
                        ?? throw new InvalidOperationException("YouTube offers no audio this PC can read for that video.");

            var source = Path.ChangeExtension(mp3Path, ".m4a");
            await youtube.Videos.Streams.DownloadAsync(audio, source, null, cancellationToken);
            await Task.Run(() => ToMp3(source, mp3Path), cancellationToken);
            File.Delete(source);

            var (artist, title) = SongNames.FromVideo(video.Title, video.Author.ChannelTitle);
            return new LinkedSong(artist, title);
        }
        catch (YoutubeExplodeException ex)
        {
            throw new InvalidOperationException($"YouTube wouldn't give that video: {ex.Message}", ex);
        }
    }

    /// <summary>Makes any audio Windows decodes (.m4a, .wav…) an .mp3 (192 kbps), with Media Foundation.</summary>
    public static void ToMp3(string input, string mp3Path)
    {
        using var reader = new MediaFoundationReader(input);
        try
        {
            MediaFoundationEncoder.EncodeToMp3(reader, mp3Path, 192_000);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException("Windows can't make MP3s on this PC (Windows N editions need the Media Feature Pack).", ex);
        }
    }
}
