using System.Text.Json;
using MacroDeck.Ui.Runtime;
using Microsoft.Extensions.Logging;

namespace SpotifyLyrics;

/// <summary>Follows one song source with one lyrics choice while at least one widget using them is shown.</summary>
public sealed class LyricsEngine(ILogger logger, IPlaybackSource source, LyricsSources lyrics, string lyricsChoice) : IDisposable
{
    // Macro Deck accepts 30 updates per second for one widget; this stays just under it.
    private static readonly TimeSpan SlideTick = TimeSpan.FromMilliseconds(36);
    private static readonly TimeSpan IdleTick = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);
    private static readonly LyricsFrame NotPlaying = LyricsFrame.Message("") with { Logo = 1 };

    private readonly Lock _gate = new();
    private readonly System.Diagnostics.Stopwatch _frames = System.Diagnostics.Stopwatch.StartNew();
    private int _viewers;
    private CancellationTokenSource? _running;
    private TimeSpan _nextFrame;

    // Kept while no widget is shown, so coming back to the folder does not load the lyrics again.
    private string? _song;
    private IReadOnlyList<LyricLine> _lines = [];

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
            }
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
        var retryAt = DateTimeOffset.MaxValue;
        var logo = Frame.Peek().Logo;
        var clock = System.Diagnostics.Stopwatch.StartNew();

        // Keeps the logo where the animation has got to, whatever the lines show.
        void Show(LyricsFrame frame) => Frame.Value = frame with { Logo = logo };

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
                // A problem is text to read, so the logo makes way for it; plain silence shows the logo.
                var problem = source.Problem;
                logo = LyricsFrame.StepLogo(logo, playing: problem is not null, elapsed);
                Show(problem is not null ? LyricsFrame.Message(problem) : Frame.Peek());
                await Task.Delay(logo is > 0 and < 1 ? NextFrame() : TimeSpan.FromSeconds(1), token);
                continue;
            }

            var track = playback.Track;
            var key = $"{track.Artist}|{track.Title}";
            if (key != _song || DateTimeOffset.Now >= retryAt)
            {
                _song = key;
                _lines = [];
                retryAt = DateTimeOffset.MaxValue;
                // Not "♪": that mark means an instrumental break, and loading must not look like one.
                Show(LyricsFrame.Message("Loading lyrics"));
                // Windows can update the title before the duration, so read the song again once it has settled.
                await Task.Delay(800, token);
                if (await source.ReadAsync(token) is { } settled && $"{settled.Track.Artist}|{settled.Track.Title}" == key)
                {
                    track = settled.Track;
                }

                if (track.Title.Length > 0 && track.Artist.Length > 0)
                {
                    try
                    {
                        _lines = await lyrics.FetchAsync(track, lyricsChoice, token);
                        if (_lines.Count == 0)
                        {
                            Show(LyricsFrame.Message("No synced lyrics"));
                        }
                    }
                    catch (Exception ex) when (ex is HttpRequestException or JsonException
                        || (ex is TaskCanceledException && !token.IsCancellationRequested))
                    {
                        logger.LogWarning(ex, "Could not load lyrics; trying again");
                        Show(LyricsFrame.Message("Lyrics unavailable"));
                        retryAt = DateTimeOffset.Now + RetryDelay;
                    }
                }

                continue;
            }

            logo = LyricsFrame.StepLogo(logo, playback.Playing, elapsed);
            // Equal frames send nothing: the state compares records by value.
            Show(_lines.Count > 0 ? Lyrics.FrameAt(_lines, playback.Position.TotalSeconds) : Frame.Peek());

            var moving = Frame.Peek().Progress < 1 || logo != (playback.Playing ? 0 : 1);
            await Task.Delay(moving ? NextFrame() : IdleTick, token);
        }
    }

    // Windows timers tick every ~15.6 ms, so a plain 36 ms wait lasts ~47 ms. Waiting until the next point
    // on a 36 ms schedule mixes short and long waits that average out to 36 ms.
    private TimeSpan NextFrame()
    {
        var now = _frames.Elapsed;
        _nextFrame = now - _nextFrame > SlideTick * 3 ? now + SlideTick : _nextFrame + SlideTick;
        return _nextFrame > now ? _nextFrame - now : TimeSpan.Zero;
    }
}
