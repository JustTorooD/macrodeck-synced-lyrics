using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SpotifyLyrics;

namespace LyricsServer;

/// <summary>
/// A Discord bot that sends the owner a direct message for each newly reported song, with buttons to dismiss its
/// reports or forget its saved lyrics; only the owner's presses count. Set up by DISCORD_BOT_TOKEN and DISCORD_OWNER_ID.
/// Discord lets a bot write only to someone who shares a server with it, so the owner adds it to one of theirs.
/// </summary>
public sealed partial class DiscordBot
{
    private const string AdminPage = "https://lyrics.solotoro.dev/admin";

    // Reports come 10 an hour from each user: a flood must not get the bot limited by Discord, or bury the owner.
    private const int MaxPerHour = 30;

    // Songs messaged and not yet dismissed. Kept in memory only: after a restart, the admin page deals with them.
    private const int MaxOpen = 500;

    private readonly string _token;
    private readonly string _owner;
    private readonly Reports _reports;
    private readonly LyricsStore _store;
    private readonly ILogger _logger;
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<int, Report> _open = new();
    private readonly Queue<DateTimeOffset> _sent = new();

    // Source alerts count apart from reports: a flood of reports must not hide that a source went down.
    private const int MaxAlertsPerHour = 10;
    private readonly Queue<DateTimeOffset> _alerts = new();
    private string? _channel;

    // Buttons carry these numbers, and messages outlive a restart: starting from the clock, an old button never gets the
    // number of a new report.
    private int _next = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    /// <param name="handler">Answers in Discord's place in a test.</param>
    public DiscordBot(string token, string owner, Reports reports, LyricsStore store, ILogger logger, HttpMessageHandler? handler = null)
    {
        _token = token;
        _owner = owner;
        _reports = reports;
        _store = store;
        _logger = logger;
        _http = new HttpClient(handler ?? new HttpClientHandler()) { BaseAddress = new Uri("https://discord.com/api/v10/"), Timeout = TimeSpan.FromSeconds(15) };
        _http.DefaultRequestHeaders.Authorization = new("Bot", token);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("DiscordBot (https://lyrics.solotoro.dev, 1.2)");
    }

    /// <summary>A Discord user id: what DISCORD_OWNER_ID must hold.</summary>
    [GeneratedRegex(@"^\d{17,20}$")]
    public static partial Regex UserId();

    // Discord's markdown and mentions, so a song named "**@everyone**" shows as written.
    [GeneratedRegex(@"[\\*_~`|>\[\]()#<@]")]
    private static partial Regex Markdown();

    /// <summary>Messages the owner about a report, unless the song is already waiting in their messages.</summary>
    public async Task NotifyAsync(Report report)
    {
        bool Same(Report r) => Reports.Same(r, report.Title, report.Artist, report.Duration);

        // Waiting only while an earlier report of it is still there: the admin page dismisses them too, and a song reported
        // again after a fix needs another look. This report is already in the file.
        if ((_open.Values.Any(Same) && (await _reports.ReadAsync()).Count(Same) > 1) || !MaySend())
        {
            return;
        }

        var id = Interlocked.Increment(ref _next);
        _open[id] = report;
        _open.TryRemove(id - MaxOpen, out _);
        try
        {
            _channel ??= (await PostAsync("users/@me/channels", new { recipient_id = _owner }))?["id"]?.GetValue<string>();
            var length = report.Duration is > 0 and var seconds ? $"{(int)(seconds / 60)}:{(int)(seconds % 60):00}" : "any length";
            await PostAsync($"channels/{_channel}/messages", new
            {
                content = $"Wrong lyrics reported: **{Markdown().Replace(report.Artist, @"\$0")} - {Markdown().Replace(report.Title, @"\$0")}** ({length}, {report.Choice})",
                allowed_mentions = new { parse = Array.Empty<string>() },
                components = new[]
                {
                    new
                    {
                        type = 1,
                        components = new object[]
                        {
                            new { type = 2, style = 4, label = "Dismiss", custom_id = $"dismiss:{id}" },
                            new { type = 2, style = 2, label = "Forget saved", custom_id = $"forget:{id}" },
                            new { type = 2, style = 5, label = "Open admin page", url = AdminPage },
                        },
                    },
                },
            });
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            _open.TryRemove(id, out _);
            _logger.LogWarning("Discord did not take the report message: {Error}", ex.Message);
        }
    }

    /// <summary>Messages the owner a line of plain text, as a source that stopped answering; counted in the hourly limit.</summary>
    public async Task TellAsync(string text)
    {
        if (!MaySend(_alerts, MaxAlertsPerHour))
        {
            return;
        }

        try
        {
            _channel ??= (await PostAsync("users/@me/channels", new { recipient_id = _owner }))?["id"]?.GetValue<string>();
            await PostAsync($"channels/{_channel}/messages", new { content = text, allowed_mentions = new { parse = Array.Empty<string>() } });
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            _logger.LogWarning("Discord did not take the message: {Error}", ex.Message);
        }
    }

    /// <summary>Stays connected to Discord to hear the buttons, reconnecting when it drops, until the server stops.</summary>
    public async Task RunForeverAsync(CancellationToken stop)
    {
        var wait = TimeSpan.FromSeconds(5);
        while (!stop.IsCancellationRequested)
        {
            var connected = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                // 4004: Discord refused the token. Trying again cannot help, and gets the address limited.
                if (await ConnectAsync(stop) == (WebSocketCloseStatus)4004)
                {
                    _logger.LogError("Discord refused the bot token; the bot stays off until it is changed");
                    return;
                }

                wait = TimeSpan.FromSeconds(5);
            }
            catch (Exception ex) when (!stop.IsCancellationRequested)
            {
                _logger.LogWarning("The Discord connection dropped: {Error}", ex.Message);
                // Longer each time only while it keeps failing: a drop after a good connection starts over.
                wait = connected.Elapsed > TimeSpan.FromMinutes(5)
                    ? TimeSpan.FromSeconds(5)
                    : TimeSpan.FromTicks(Math.Min(wait.Ticks * 2, TimeSpan.FromMinutes(5).Ticks));
            }

            await Task.Delay(wait, stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    // One gateway session, as Discord describes it: hello, identify, heartbeats; asked to reconnect, it returns.
    // shortcut: a new session each time rather than resuming one, so a press made while it reconnects is lost; the
    // owner presses again.
    private async Task<WebSocketCloseStatus?> ConnectAsync(CancellationToken stop)
    {
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri("wss://gateway.discord.gg/?v=10&encoding=json"), stop);
        using var session = CancellationTokenSource.CreateLinkedTokenSource(stop);
        using var sending = new SemaphoreSlim(1, 1);
        int? sequence = null;
        var acknowledged = true;

        async Task SendAsync(object payload)
        {
            await sending.WaitAsync(session.Token);
            try
            {
                await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(payload), WebSocketMessageType.Text, true, session.Token);
            }
            finally
            {
                sending.Release();
            }
        }

        async Task BeatAsync(int interval)
        {
            await Task.Delay(Random.Shared.Next(interval), session.Token);
            while (!session.IsCancellationRequested)
            {
                // No answer to the last beat: the link is dead without having closed, so drop it and connect again.
                if (!acknowledged)
                {
                    socket.Abort();
                    return;
                }

                acknowledged = false;
                await SendAsync(new { op = 1, d = sequence });
                await Task.Delay(interval, session.Token);
            }
        }

        Task? heart = null;
        try
        {
            while (await ReceiveAsync(socket, session.Token) is { } message)
            {
                if (message["s"] is JsonValue s)
                {
                    sequence = s.GetValue<int>();
                }

                switch (message["op"]?.GetValue<int>())
                {
                    case 10:
                        heart = BeatAsync(message["d"]!["heartbeat_interval"]!.GetValue<int>());
                        // No intents: button presses reach a bot without any.
                        await SendAsync(new { op = 2, d = new { token = _token, intents = 0, properties = new { os = "linux", browser = "synced-lyrics", device = "synced-lyrics" } } });
                        break;
                    case 1:
                        await SendAsync(new { op = 1, d = sequence });
                        break;
                    case 11:
                        acknowledged = true;
                        break;
                    case 7 or 9:
                        return null;
                    case 0 when message["t"]?.GetValue<string>() == "INTERACTION_CREATE":
                        _ = PressedAsync(message["d"]!);
                        break;
                }

                if (heart is { IsFaulted: true })
                {
                    return null;
                }
            }

            return socket.CloseStatus;
        }
        finally
        {
            await session.CancelAsync();
        }
    }

    private static async Task<JsonNode?> ReceiveAsync(ClientWebSocket socket, CancellationToken token)
    {
        using var message = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var part = await socket.ReceiveAsync(buffer, token);
            if (part.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }

            message.Write(buffer, 0, part.Count);
            if (part.EndOfMessage)
            {
                return JsonNode.Parse(message.ToArray());
            }

            if (message.Length > 4 * 1024 * 1024)
            {
                throw new InvalidOperationException("Discord sent a message over 4 MB.");
            }
        }
    }

    private async Task PressedAsync(JsonNode press)
    {
        try
        {
            // 3: a button.
            if (press["type"]?.GetValue<int>() != 3)
            {
                return;
            }

            var user = (press["user"] ?? press["member"]?["user"])?["id"]?.GetValue<string>();
            var button = (press["data"]?["custom_id"]?.GetValue<string>() ?? "").Split(':');
            object answer;
            if (user != _owner)
            {
                answer = Private("Only the owner can do that.");
            }
            else if (button.Length != 2 || !int.TryParse(button[1], CultureInfo.InvariantCulture, out var id) || !_open.TryGetValue(id, out var report))
            {
                answer = Private("Already dismissed, or sent before the server restarted: use the admin page.");
            }
            else if (button[0] == "dismiss")
            {
                await _reports.DismissAsync(report.Title, report.Artist, report.Duration);
                _open.TryRemove(id, out _);
                // 7: the message changes in place, its buttons gone.
                answer = new { type = 7, data = new { content = press["message"]?["content"]?.GetValue<string>() + "\nDismissed.", components = Array.Empty<object>() } };
            }
            else
            {
                _store.Forget(new Track(report.Title, report.Artist, "", TimeSpan.FromSeconds(report.Duration ?? 0)), report.Choice);
                answer = Private("Forgot the saved lyrics: the next play asks the sources again.");
            }

            await PostAsync($"interactions/{press["id"]}/{press["token"]}/callback", answer);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or IOException)
        {
            _logger.LogWarning("A Discord button press could not be answered: {Error}", ex.Message);
        }
    }

    // 4 with flag 64: a reply only the presser sees.
    private static object Private(string text) => new { type = 4, data = new { content = text, flags = 64 } };

    private bool MaySend() => MaySend(_sent, MaxPerHour);

    private static bool MaySend(Queue<DateTimeOffset> sent, int max)
    {
        lock (sent)
        {
            while (sent.Count > 0 && DateTimeOffset.UtcNow - sent.Peek() > TimeSpan.FromHours(1))
            {
                sent.Dequeue();
            }

            if (sent.Count >= max)
            {
                return false;
            }

            sent.Enqueue(DateTimeOffset.UtcNow);
            return true;
        }
    }

    // Never logs the address or body: an interaction's address holds its token.
    private async Task<JsonNode?> PostAsync(string path, object body)
    {
        using var response = await _http.PostAsJsonAsync(path, body);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Discord answered {(int)response.StatusCode}.");
        }

        return response.StatusCode == HttpStatusCode.NoContent ? null : await response.Content.ReadFromJsonAsync<JsonNode>();
    }
}
