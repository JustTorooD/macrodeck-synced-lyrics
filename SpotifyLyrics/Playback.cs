using Windows.Media.Control;

namespace SpotifyLyrics;

/// <summary>What is playing and where in the song playback is now.</summary>
public sealed record Playback(Track Track, TimeSpan Position, bool Playing);

/// <summary>Where the widget learns what is playing.</summary>
public interface IPlaybackSource
{
    /// <summary>Null when nothing is playing, or when <see cref="Problem"/> says why it cannot tell.</summary>
    Task<Playback?> ReadAsync(CancellationToken token);

    /// <summary>A short message for the widget when the source cannot be read, otherwise null.</summary>
    string? Problem { get; }
}

public static class SongSources
{
    public const string Pc = "pc";
    public const string Spotify = "spotify";

    public static string Read(string? id) => id == Spotify ? Spotify : Pc;
}

/// <summary>The Spotify app on this PC, through the media controls Windows shows for it.</summary>
public sealed class WindowsPlayback : IPlaybackSource
{
    private GlobalSystemMediaTransportControlsSessionManager? _manager;

    public string? Problem => null;

    public async Task<Playback?> ReadAsync(CancellationToken token)
    {
        _manager ??= await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
        var session = _manager.GetSessions()
            .FirstOrDefault(s => s.SourceAppUserModelId.Contains("Spotify", StringComparison.OrdinalIgnoreCase));
        if (session is null)
        {
            return null;
        }

        var media = await session.TryGetMediaPropertiesAsync();
        var timeline = session.GetTimelineProperties();
        var playing = session.GetPlaybackInfo().PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
        var position = timeline.Position;
        if (playing)
        {
            // Spotify reports its position only now and then, so add the time since that report.
            position += DateTimeOffset.Now - timeline.LastUpdatedTime;
        }

        return new Playback(new Track(media.Title, media.Artist, media.AlbumTitle, timeline.EndTime), position, playing);
    }
}
