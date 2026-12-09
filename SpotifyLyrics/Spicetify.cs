using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace SpotifyLyrics;

/// <summary>
/// The Spotify app with Spicetify and this plugin's extension (spicetify/synced-lyrics.js), which reports the song
/// over a WebSocket on this PC. Works wherever Spotify and Spicetify run, with the position to the millisecond.
/// </summary>
public sealed class SpicetifyPlayback(ILogger logger, int port = SpicetifyPlayback.DefaultPort) : IPlaybackSource, IDisposable
{
    public const int DefaultPort = 43220;

    // A report is one song's details; anything larger is not from the extension.
    private const int MaxMessage = 16 * 1024;

    // A taken port is tried again after this, so closing whatever held it is enough.
    private static readonly TimeSpan RetryStart = TimeSpan.FromSeconds(10);

    private readonly Lock _gate = new();
    private WebApplication? _server;
    private DateTimeOffset _startAt;
    private bool _disposed;
    private int _connections;
    private bool _everConnected;

    // The last report and when it came, swapped as one, since a socket writes them while a frame reads them.
    private Seen _seen = new(null, DateTimeOffset.MinValue);

    private sealed record Seen(Playback? Playback, DateTimeOffset At);

    public string? Problem { get; private set; } = "Waiting for Spotify with Spicetify";

    public Track? Next { get; private set; }

    /// <summary>The last report, moved on by the clock while playing. The listener starts on the first read.</summary>
    public Task<Playback?> ReadAsync(CancellationToken token)
    {
        lock (_gate)
        {
            if (_server is null && !_disposed && DateTimeOffset.Now >= _startAt)
            {
                _startAt = DateTimeOffset.MaxValue;
                _ = StartAsync();
            }
        }

        var seen = _seen;
        return Task.FromResult(seen.Playback is { Playing: true } last
            ? last with { Position = last.Position + (DateTimeOffset.Now - seen.At) }
            : seen.Playback);
    }

    /// <summary>
    /// Takes one report from the extension: the song, where it is and whether it plays, and the song queued next.
    /// No title means nothing to show (an ad, a podcast, nothing playing). Returns false when it cannot be read.
    /// </summary>
    public bool Accept(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var track = TrackOf(root);
            var playback = track is null
                ? null
                : new Playback(track, TimeSpan.FromMilliseconds(Number(root, "position")), Bool(root, "playing"));
            (_seen, Next) = (new Seen(playback, DateTimeOffset.Now), root.TryGetProperty("next", out var next) ? TrackOf(next) : null);
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// Browsers send their page's origin with every WebSocket, so only the Spotify app is let in: a web page
    /// must not feed the widget songs. Programs on this PC send none and are trusted like the PC itself.
    /// </summary>
    public static bool Allowed(string? origin) =>
        string.IsNullOrEmpty(origin)
        || origin.StartsWith("sp://", StringComparison.OrdinalIgnoreCase)
        || origin.Equals("https://xpui.app.spotify.com", StringComparison.OrdinalIgnoreCase);

    private static Track? TrackOf(JsonElement element) =>
        element.ValueKind == JsonValueKind.Object && Text(element, "title") is { Length: > 0 } title
            ? new Track(title, Text(element, "artist"), Text(element, "album"), TimeSpan.FromMilliseconds(Number(element, "duration")))
            : null;

    private static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";

    private static double Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? Math.Max(0, value.GetDouble()) : 0;

    private static bool Bool(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private async Task StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        // This PC only: the extension runs in the Spotify app beside Macro Deck.
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, port));
        var app = builder.Build();
        app.UseWebSockets();
        app.Run(ServeAsync);
        try
        {
            await app.StartAsync();
            lock (_gate)
            {
                if (_disposed)
                {
                    _ = app.DisposeAsync().AsTask();
                    return;
                }

                _server = app;
            }

            if (!_everConnected)
            {
                Problem = "Waiting for Spotify with Spicetify";
            }
        }
        catch (Exception ex)
        {
            if (Problem?.StartsWith("Port", StringComparison.Ordinal) != true)
            {
                logger.LogWarning(ex, "Could not listen for Spicetify on port {Port}", port);
            }

            Problem = $"Port {port} is in use, so Spicetify can't connect";
            await app.DisposeAsync();
            lock (_gate)
            {
                _startAt = DateTimeOffset.Now + RetryStart;
            }
        }
    }

    private async Task ServeAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest || !Allowed(context.Request.Headers.Origin))
        {
            logger.LogInformation("Turned away a connection to the Spicetify port from origin {Origin}", context.Request.Headers.Origin.ToString());
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        logger.LogDebug("Spicetify connected from origin {Origin}", context.Request.Headers.Origin.ToString());
        var token = context.RequestAborted;
        Interlocked.Increment(ref _connections);
        (_everConnected, Problem) = (true, null);
        try
        {
            var buffer = new byte[MaxMessage];
            while (socket.State == WebSocketState.Open)
            {
                var length = 0;
                ValueWebSocketReceiveResult received;
                do
                {
                    if (length == buffer.Length)
                    {
                        await socket.CloseAsync(WebSocketCloseStatus.MessageTooBig, "Too big", token);
                        return;
                    }

                    received = await socket.ReceiveAsync(buffer.AsMemory(length), token);
                    length += received.Count;
                }
                while (!received.EndOfMessage && received.MessageType != WebSocketMessageType.Close);

                if (received.MessageType == WebSocketMessageType.Close)
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, token);
                    return;
                }

                if (received.MessageType == WebSocketMessageType.Text && !Accept(Encoding.UTF8.GetString(buffer, 0, length)))
                {
                    logger.LogDebug("Skipped a Spicetify report that is not JSON");
                }
            }
        }
        // Spotify closed or reloaded: the socket just drops.
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException)
        {
        }
        finally
        {
            // Spotify closed: nothing plays any more, unless another Spotify window is still connected.
            if (Interlocked.Decrement(ref _connections) == 0)
            {
                (_seen, Next) = (new Seen(null, DateTimeOffset.Now), null);
            }
        }
    }

    public void Dispose()
    {
        WebApplication? server;
        lock (_gate)
        {
            (_disposed, server, _server) = (true, _server, null);
        }

        server?.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
