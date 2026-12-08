using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace SpotifyLyrics;

/// <summary>Reads local Spotify playback from the loopback state endpoint exposed by SpicetifyDeck.</summary>
public sealed class SpicetifyPlayback(int firstPort) : IPlaybackSource
{
    private const int PortScanCount = 10;
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMilliseconds(700) };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTimeOffset _lastPollAt;
    private DateTimeOffset _capturedAt;
    private Playback? _last;
    private int? _connectedPort;

    public string? Problem { get; private set; } =
        "Waiting for the SpicetifyDeck bridge. Install SpicetifyDeck 2.0.4 or later and restart Spotify.";

    public Track? Next => null;

    public async Task<Playback?> ReadAsync(CancellationToken token)
    {
        if (DateTimeOffset.UtcNow - _lastPollAt < PollInterval)
        {
            return Current();
        }

        await _gate.WaitAsync(token);
        try
        {
            if (DateTimeOffset.UtcNow - _lastPollAt >= PollInterval)
            {
                await PollAsync(token);
            }

            return Current();
        }
        finally
        {
            _gate.Release();
        }
    }

    private Playback? Current()
    {
        if (_last is not { } playback || !playback.Playing)
        {
            return _last;
        }

        var position = playback.Position + (DateTimeOffset.UtcNow - _capturedAt);
        if (playback.Track.Duration > TimeSpan.Zero && position > playback.Track.Duration)
        {
            position = playback.Track.Duration;
        }

        return playback with { Position = position };
    }

    private async Task PollAsync(CancellationToken token)
    {
        _lastPollAt = DateTimeOffset.UtcNow;
        try
        {
            var ports = _connectedPort is { } port
                ? new[] { port }
                : Enumerable.Range(firstPort, Math.Min(PortScanCount, 65536 - firstPort));

            foreach (var candidate in ports)
            {
                using var response = await Http.GetAsync(StateUri(candidate), token);
                if (!response.IsSuccessStatusCode)
                {
                    continue;
                }

                var state = await response.Content.ReadFromJsonAsync<StateResponse>(cancellationToken: token);
                if (state is null)
                {
                    continue;
                }

                _connectedPort = candidate;
                _capturedAt = DateTimeOffset.UtcNow;
                if (!state.BridgeConnected)
                {
                    _last = null;
                    Problem = "SpicetifyDeck is running, but Spotify is not connected. Restart Spotify.";
                    return;
                }

                Problem = null;
                if (string.IsNullOrWhiteSpace(state.TrackName) || string.IsNullOrWhiteSpace(state.ArtistName))
                {
                    _last = null;
                    return;
                }

                _last = new Playback(
                    new Track(state.TrackName, state.ArtistName, state.AlbumName ?? "", state.Duration ?? TimeSpan.Zero),
                    state.CurrentPosition,
                    state.IsPlaying);
                return;
            }

            _connectedPort = null;
            _last = null;
            Problem = "SpicetifyDeck bridge not found. Install SpicetifyDeck 2.0.4 or later and install its bridge.";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            _connectedPort = null;
            _last = null;
            Problem = "Could not read the SpicetifyDeck bridge. Check its status in Macro Deck.";
        }
    }

    private static Uri StateUri(int port) => new($"http://127.0.0.1:{port}/spicetify/bridge/state");

    private sealed class StateResponse
    {
        [JsonPropertyName("bridgeConnected")]
        public bool BridgeConnected { get; init; }

        [JsonPropertyName("isPlaying")]
        public bool IsPlaying { get; init; }

        [JsonPropertyName("currentPosition")]
        public TimeSpan CurrentPosition { get; init; }

        [JsonPropertyName("duration")]
        public TimeSpan? Duration { get; init; }

        [JsonPropertyName("trackName")]
        public string? TrackName { get; init; }

        [JsonPropertyName("artistName")]
        public string? ArtistName { get; init; }

        [JsonPropertyName("albumName")]
        public string? AlbumName { get; init; }
    }
}
