using MacroDeck.Ui.Runtime;
using Microsoft.Extensions.Logging;

namespace SpotifyLyrics;

/// <summary>
/// How much the widget animates, which is how many updates it sends: Smooth at the full frame rate, Balanced at about
/// half, Light only when a line changes or a word lights up, with nothing sliding or growing.
/// </summary>
public static class Animations
{
    public const string Smooth = "smooth";
    public const string Balanced = "balanced";
    public const string Light = "light";

    public static string Read(string? id) => id is Balanced or Light ? id : Smooth;
}

/// <summary>
/// Follows one song source with one lyrics choice while at least one widget using them is shown, showing the lyrics
/// <paramref name="delay"/> seconds later than the song's position (earlier when negative).
/// </summary>
public sealed class LyricsEngine(ILogger logger, IPlaybackSource source, LyricsSources lyrics, string lyricsChoice, double delay = 0, LyricsVariables? variables = null, bool romanize = false, string animation = Animations.Smooth, TimeSpan? retry = null) : IDisposable
{
    // Macro Deck accepts 30 updates per second for one widget; Smooth stays just under it, Balanced at about 15.
    private readonly TimeSpan _tick = TimeSpan.FromMilliseconds(animation == Animations.Balanced ? 67 : 36);
    private readonly bool _light = animation == Animations.Light;
    private static readonly TimeSpan IdleTick = TimeSpan.FromMilliseconds(100);
    private readonly TimeSpan _retryDelay = retry ?? TimeSpan.FromSeconds(30);
    private static readonly LyricsFrame NotPlaying = LyricsFrame.Message("") with { Logo = 1 };

    // A changed setting closes the widget's old session around when it opens the new one, in either order.
    private static readonly TimeSpan HandOverTime = TimeSpan.FromSeconds(5);

    private readonly Lock _gate = new();
    private readonly System.Diagnostics.Stopwatch _frames = System.Diagnostics.Stopwatch.StartNew();
    private int _viewers;
    private DateTimeOffset _stoppedAt = DateTimeOffset.MinValue;
    private CancellationTokenSource? _running;
    private TimeSpan _nextFrame;

    // Kept while no widget is shown, so coming back to the folder does not load the lyrics again.
    private string? _song;
    private IReadOnlyList<LyricLine> _lines = [];
    private Track? _prefetched;

    // Kept as well: a widget closed and opened again before the retry must still get it.
    private DateTimeOffset _retryAt = DateTimeOffset.MaxValue;

    // The last song looked up again because a source did not answer: once each, or a source down for days would have
    // every widget ask every 30 s.
    private string? _askedAgain;

    public UiState<LyricsFrame> Frame { get; } = new(NotPlaying);

    public void AddViewer()
    {
        lock (_gate)
        {
            if (_viewers++ > 0)
            {
                return;
            }

            _running = new CancellationTokenSource();
            variables?.Claim(this);
            var token = _running.Token;
            _ = Task.Run(() => RunAsync(token), token);
        }
    }

    public void RemoveViewer()
    {
        lock (_gate)
        {
            if (--_viewers == 0)
            {
                _running?.Cancel();
                _stoppedAt = DateTimeOffset.UtcNow;
                variables?.Release(this);
            }
        }
    }

    /// <summary>True when no widget has shown this engine for a minute, so it can be dropped.</summary>
    public bool Idle
    {
        get
        {
            lock (_gate)
            {
                return _viewers == 0 && _stoppedAt != DateTimeOffset.MinValue && DateTimeOffset.UtcNow - _stoppedAt > TimeSpan.FromMinutes(1);
            }
        }
    }

    /// <summary>Fetches the song's lyrics again, after the saved ones were forgotten.</summary>
    public void Reload() => _song = null;

    public string Choice => lyricsChoice;

    /// <summary>The song lyrics were last loaded for while it plays, for a report of wrong lyrics; null when none.</summary>
    public Track? Playing { get; private set; }

    private bool Romanize => romanize;

    /// <summary>
    /// Takes over the song <paramref name="other"/> shows lyrics for, so a widget whose settings just changed keeps
    /// its lyrics instead of showing the logo and loading them again. Only while this engine is stopped, and only when
    /// the other uses the same lyrics source and shows lyrics now or did a moment ago.
    /// </summary>
    public void ContinueFrom(LyricsEngine other)
    {
        if (other == this || other.Choice != lyricsChoice || other.Romanize != romanize)
        {
            return;
        }

        lock (other._gate)
        {
            if (other._viewers == 0 && DateTimeOffset.UtcNow - other._stoppedAt > HandOverTime)
            {
                return;
            }
        }

        // Song first: the loop clears the lines before it changes the song, so a song read here never gets the
        // lines of the next one.
        var song = other._song;
        var lines = other._lines;
        if (song is null || lines.Count == 0)
        {
            return;
        }

        lock (_gate)
        {
            if (_viewers > 0)
            {
                return;
            }

            _song = song;
            _lines = lines;
            _retryAt = DateTimeOffset.MaxValue;
            Frame.Value = other.Frame.Peek();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _running?.Cancel();
        }
    }

    private async Task RunAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await FollowAsync(token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Following the song failed; trying again");
                await Task.Delay(TimeSpan.FromSeconds(2), token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    private async Task FollowAsync(CancellationToken token)
    {
        var logo = Frame.Peek().Logo;
        var clock = System.Diagnostics.Stopwatch.StartNew();

        // Keeps the logo where the animation has got to, whatever the lines show.
        void Show(LyricsFrame frame) => Frame.Value = (_light ? frame.Still() : frame) with { Logo = logo };

        // Light swaps the logo and the lyrics at once instead of fading between them.
        double StepLogo(bool playing, TimeSpan elapsed) => _light ? (playing ? 0 : 1) : LyricsFrame.StepLogo(logo, playing, elapsed);

        while (true)
        {
            token.ThrowIfCancellationRequested();
            var elapsed = clock.Elapsed;
            clock.Restart();
            var playback = await source.ReadAsync(token);
            if (playback is null)
            {
                _song = null;
                _lines = [];
                Playing = null;
                variables?.Publish(this, "", "", "", "");
                // A problem is text to read, so the logo makes way for it; plain silence shows the logo.
                var problem = source.Problem;
                logo = StepLogo(playing: problem is not null, elapsed);
                Show(problem is not null ? LyricsFrame.Message(problem) : Frame.Peek());
                await Task.Delay(logo is > 0 and < 1 ? NextFrame() : TimeSpan.FromSeconds(1), token);
                continue;
            }

            var track = playback.Track;
            // Windows and MPRIS can update the title before the duration; Spotify's API and the Spicetify extension give
            // both at once, so there two versions of a song under one name count as two songs.
            var settles = source is not (SpotifyPlayback or SpicetifyPlayback);
            var key = settles ? $"{track.Artist}|{track.Title}" : FormattableString.Invariant($"{track.Artist}|{track.Title}|{Math.Round(track.Duration.TotalSeconds)}");
            if (key != _song || DateTimeOffset.Now >= _retryAt)
            {
                // Lines before song, for ContinueFrom.
                _lines = [];
                _song = key;
                Playing = null;
                _retryAt = DateTimeOffset.MaxValue;
                // Not "♪": that mark means an instrumental break, and loading must not look like one.
                Show(LyricsFrame.Message("Loading lyrics"));
                try
                {
                    // Read the song again once its duration has settled.
                    if (settles)
                    {
                        await Task.Delay(800, token);
                        if (await source.ReadAsync(token) is { } settled && $"{settled.Track.Artist}|{settled.Track.Title}" == key)
                        {
                            track = settled.Track;
                        }
                    }

                    if (track.Title.Length == 0 || track.Artist.Length == 0)
                    {
                        Show(LyricsFrame.Message("No synced lyrics"));
                        continue;
                    }

                    Playing = track;
                    try
                    {
                        var (fetched, complete) = await lyrics.FetchAsync(track, lyricsChoice, token);
                        var withBreaks = Lyrics.WithBreaks(fetched);
                        _lines = romanize ? Romanization.Romanized(withBreaks) : withBreaks;
                        if (_lines.Count == 0)
                        {
                            Show(LyricsFrame.Message("No synced lyrics"));
                            if (!complete && _askedAgain != key)
                            {
                                _askedAgain = key;
                                _retryAt = DateTimeOffset.Now + _retryDelay;
                            }
                        }
                    }
                    // Any failure, not only network ones: the song is already marked as loaded, so an error let through
                    // here would leave "Loading lyrics" up until the next song.
                    catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
                    {
                        logger.LogWarning(ex, "Could not load lyrics; trying again");
                        Show(LyricsFrame.Message("Lyrics unavailable"));
                        _retryAt = DateTimeOffset.Now + _retryDelay;
                    }
                }
                // Stopped mid-load, as when the widget closes: the song is not loaded, so the next start loads it.
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    _song = null;
                    throw;
                }

                continue;
            }

            logo = StepLogo(playback.Playing, elapsed);
            // Equal frames send nothing: the state compares records by value.
            Show(_lines.Count > 0 ? Lyrics.FrameAt(_lines, playback.Position.TotalSeconds - delay) : Frame.Peek());
            var shown = _lines.Count > 0 ? Frame.Peek() : null;
            variables?.Publish(this, track.Title, track.Artist, Words(shown?.Current), Words(shown?.Next));

            if (source.Next is { } next && next != _prefetched && next != track)
            {
                _prefetched = next;
                _ = PrefetchAsync(next, token);
            }

            // A line being sung word by word keeps its words growing and settling at the full frame rate.
            var moving = (playback.Playing && (Frame.Peek().Progress < 1 || Frame.Peek().Clock >= 0)) || logo != (playback.Playing ? 0 : 1);
            await Task.Delay(moving ? NextFrame() : IdleTick, token);
        }
    }

    // Saved by the fetch, so the next song's lyrics show the moment it starts.
    private async Task PrefetchAsync(Track next, CancellationToken token)
    {
        try
        {
            await lyrics.FetchAsync(next, lyricsChoice, token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        {
            logger.LogInformation(ex, "Could not load the next song's lyrics early");
        }
    }

    // A line that is only an ad-lib, as "(Von)", is its ad-lib.
    private static string Words(LyricText? text) => text is null ? "" : text.Main.Length > 0 ? text.Main : text.AdLib;

    // Windows timers tick every ~15.6 ms, so a plain 36 ms wait lasts ~47 ms. Waiting until the next point
    // on a fixed schedule mixes short and long waits that average out to the tick.
    private TimeSpan NextFrame()
    {
        var now = _frames.Elapsed;
        _nextFrame = now - _nextFrame > _tick * 3 ? now + _tick : _nextFrame + _tick;
        return _nextFrame > now ? _nextFrame - now : TimeSpan.Zero;
    }
}
