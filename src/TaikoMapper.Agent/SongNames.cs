using System.Text.RegularExpressions;
using TaikoMapper.Remote;

namespace TaikoMapper.Agent;

/// <summary>
/// Names a song after the YouTube video it comes from. "Artist - Title" splits at the dash; a YouTube Music
/// "Artist - Topic" channel is the artist; "Artist「Title」" (Japanese titles) splits at the brackets; otherwise the
/// channel is the artist and the video's title the song's. Video noise — "(Official Video)", "【MV】", "[Lyrics]"… — is
/// dropped; what only names the song ("(feat. …)", "【… Remix】") stays.
/// </summary>
public static partial class SongNames
{
    public static (string Artist, string Title) FromVideo(string videoTitle, string channel)
    {
        ArgumentNullException.ThrowIfNull(videoTitle);
        ArgumentNullException.ThrowIfNull(channel);
        var title = Clean(videoTitle);
        var isTopic = channel.EndsWith(" - Topic", StringComparison.Ordinal);
        var channelArtist = Tidy(isTopic ? channel[..^" - Topic".Length] : Vevo().Replace(channel, ""));

        if (!isTopic)
        {
            if (Dash().Match(title) is { Success: true } dash && Unquote(title[(dash.Index + dash.Length)..]) is { Length: > 0 } afterDash)
                return Named(title[..dash.Index], afterDash, channelArtist);
            if (Quoted().Match(title) is { Success: true } quoted)
                return Named(quoted.Groups["artist"].Value, quoted.Groups["title"].Value, channelArtist);
        }
        return Named(channelArtist, title.Length > 0 ? title : Tidy(videoTitle), channelArtist);
    }

    private static (string Artist, string Title) Named(string artist, string title, string fallbackArtist)
    {
        var a = Tidy(artist);
        var t = Unquote(title);
        return (Cap(a.Length > 0 ? a : fallbackArtist.Length > 0 ? fallbackArtist : "Unknown artist"), Cap(t.Length > 0 ? t : "Unknown title"));
    }

    // Brackets that only say what kind of video it is, and a trailing "| Official Video".
    private static string Clean(string text) => Tidy(Pipe().Replace(Noise().Replace(text, " "), ""));

    private static string Unquote(string text) => Tidy(text).Trim('"', '\'', '“', '”', '‘', '’').Trim();

    private static string Tidy(string text) => Spaces().Replace(text, " ").Trim();

    private static string Cap(string text) => text.Length <= JobLimits.MaxTextLength ? text : text[..JobLimits.MaxTextLength].TrimEnd();

    private const string NoiseWords =
        @"official|video|audio|lyrics?|mv|m/v|pv|visuali[sz]er|hd|hq|4k|full\s*ver(?:sion|\.)?|music\s*clip|live\s*clip";

    [GeneratedRegex(@"[\(\[【（][^\)\]】）]*\b(?:" + NoiseWords + @")\b[^\)\]】）]*[\)\]】）]", RegexOptions.IgnoreCase)]
    private static partial Regex Noise();

    [GeneratedRegex(@"\s+[|｜]\s*[^|｜]*\b(?:" + NoiseWords + @")\b[^|｜]*$", RegexOptions.IgnoreCase)]
    private static partial Regex Pipe();

    [GeneratedRegex(@"\s+[-–—]\s+")]
    private static partial Regex Dash();

    [GeneratedRegex(@"^(?<artist>[^「『]+?)\s*[「『](?<title>[^」』]+)[」』]")]
    private static partial Regex Quoted();

    [GeneratedRegex(@"VEVO$")]
    private static partial Regex Vevo();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
