using Microsoft.Extensions.Logging;
#if WINDOWS
using Windows.Media.Control;
#endif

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

    /// <summary>The song queued after this one, once known, so its lyrics can be fetched early; null when unknown.</summary>
    Track? Next { get; }
}

public static class SongSources
{
    public const string Pc = "pc";
    public const string Spotify = "spotify";
    public const string Spicetify = "spicetify";

    public static string Read(string? id)
    {
#if WINDOWS
        return id == Spotify ? Spotify : id == Spicetify ? Spicetify : Pc;
#else
        return id == Spicetify ? Spicetify : Spotify;
#endif
    }
}

/// <summary>The Spotify app on this PC, through the media controls Windows shows for it.</summary>
#if WINDOWS
public sealed class WindowsPlayback(ILogger logger) : IPlaybackSource
{
    // The song's details are a call to another process; the engine reads playback every frame, the details change
    // once a song. shortcut: a new song can show the old one's lines for up to 250 ms; read every frame if that shows.
    private static readonly TimeSpan MediaMaxAge = TimeSpan.FromMilliseconds(250);

    // Windows' media controls can take seconds to answer (a song change, a busy Spotify), and every frame waits on
    // this read: a slow answer keeps the last song's details so the lines keep moving.
    private static readonly TimeSpan CallLimit = TimeSpan.FromSeconds(1);

    // Slow answers in a row before asking Windows for the media controls afresh.
    private const int SlowBeforeReconnect = 3;

    // Every PC-source widget shares this reader: one read at a time, so a slow answer counts once.
    private readonly SemaphoreSlim _gate = new(1, 1);
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private int _slow;
    private GlobalSystemMediaTransportControlsSessionMediaProperties? _media;
    private DateTimeOffset _mediaAt;

    public string? Problem { get; private set; }

    // Windows shows only the song playing now.
    public Track? Next => null;

    public async Task<Playback?> ReadAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            return await ReadOnceAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<Playback?> ReadOnceAsync()
    {
        try
        {
            var playback = await ReadMediaAsync();
            Problem = null;
            return playback;
        }
        // Nothing to go on yet: shown as not playing until Windows answers, not as a problem.
        catch (TimeoutException)
        {
            Slow();
            return null;
        }
        // Windows without its media features (an N edition) cannot be read at all; say so instead of looking idle.
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (Problem is null)
            {
                logger.LogWarning(ex, "Could not read the Windows media controls");
            }

            (_manager, _media, Problem) = (null, null, "Can't read Windows media controls");
            return null;
        }
    }

    private async Task<Playback?> ReadMediaAsync()
    {
        _manager ??= await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask().WaitAsync(CallLimit);
        var session = _manager.GetSessions()
            .FirstOrDefault(s => s.SourceAppUserModelId.Contains("Spotify", StringComparison.OrdinalIgnoreCase));
        if (session is null)
        {
            return null;
        }

        if (_media is null || DateTimeOffset.Now - _mediaAt > MediaMaxAge)
        {
            try
            {
                (_media, _mediaAt) = (await session.TryGetMediaPropertiesAsync().AsTask().WaitAsync(CallLimit), DateTimeOffset.Now);
                _slow = 0;
            }
            catch (TimeoutException) when (_media is not null)
            {
                _mediaAt = DateTimeOffset.Now;
                Slow();
            }
        }

        var media = _media;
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

    private void Slow()
    {
        _slow++;
        if (_slow == 1)
        {
            logger.LogWarning("The Windows media controls took over {Seconds} s to answer", CallLimit.TotalSeconds);
        }

        if (_slow >= SlowBeforeReconnect)
        {
            logger.LogWarning("The Windows media controls did not answer {Count} times in a row; connecting again", _slow);
            (_manager, _media, _slow) = (null, null, 0);
        }
    }
}
#else
public sealed class WindowsPlayback(ILogger logger) : IPlaybackSource
{
    public string? Problem => "Local Spotify playback is available on Windows. Choose Spotify account on Linux.";

    public Track? Next => null;

    public Task<Playback?> ReadAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        logger.LogDebug("Windows media controls are unavailable on this platform");
        return Task.FromResult<Playback?>(null);
    }
}
#endif
