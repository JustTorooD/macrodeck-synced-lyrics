using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MacroDeck.Sdk.Storage;
using Microsoft.Extensions.Logging;

namespace SpotifyLyrics;

/// <summary>
/// A login to the user's own Spotify developer app, with PKCE so no client secret is needed.
/// Only a refresh token is kept, in this plugin's storage, and it can only read what is playing.
/// </summary>
/// <param name="handler">Answers in Spotify's place in a test.</param>
public sealed class SpotifyAccount(ILogger logger, HttpMessageHandler? handler = null) : IDisposable
{
    public const int CallbackPort = 43219;
    public static readonly string RedirectUri = $"http://127.0.0.1:{CallbackPort}/callback";
    private const string StorageKey = "spotify-login.json";
    private const string Scopes = "user-read-currently-playing user-read-playback-state";

    private readonly HttpClient _http = new(handler ?? new HttpClientHandler()) { Timeout = TimeSpan.FromSeconds(10) };
    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private readonly SemaphoreSlim _loginGate = new(1, 1);
    private IIntegrationStorage? _storage;
    private Login? _login;
    private string? _accessToken;
    private DateTimeOffset _accessExpires;

    // Set while a login waits: the address pasted from a browser on another device ends it like the callback would.
    private TaskCompletionSource<Dictionary<string, string>?>? _pasted;

    private sealed record Login(string ClientId, string RefreshToken);

    public bool IsConnected => _login is not null;

    public async Task LoadAsync(IIntegrationStorage storage, CancellationToken token)
    {
        _storage = storage;
        var read = await storage.ReadAsync(StorageKey, json => Parse(json) is not null, token);
        _login = read.Status == IntegrationStorageReadStatus.Found && read.Content is { } content ? Parse(content) : null;
    }

    /// <summary>
    /// Opens Spotify's consent page and waits for its answer on this PC. Returns a message for the settings panel.
    /// </summary>
    public async Task<string> LoginAsync(string clientId, Func<Uri, Task<bool>> openUrl, CancellationToken token)
    {
        clientId = clientId.Trim();
        if (clientId.Length == 0)
        {
            return "Enter your Spotify app's Client ID first.";
        }

        if (!await _loginGate.WaitAsync(0, token))
        {
            return "A login is already waiting for Spotify.";
        }

        try
        {
            var verifier = RandomText(64);
            var state = RandomText(24);
            var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
            var url = new Uri("https://accounts.spotify.com/authorize?response_type=code"
                + $"&client_id={Uri.EscapeDataString(clientId)}&scope={Uri.EscapeDataString(Scopes)}"
                + $"&redirect_uri={Uri.EscapeDataString(RedirectUri)}&state={state}"
                + $"&code_challenge_method=S256&code_challenge={challenge}");

            using var listener = new TcpListener(IPAddress.Loopback, CallbackPort);
            try
            {
                listener.Start();
            }
            catch (SocketException)
            {
                return $"Port {CallbackPort} on this PC is in use, so Spotify cannot answer. Close what uses it and try again.";
            }

            var pasted = new TaskCompletionSource<Dictionary<string, string>?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pasted = pasted;
            if (!await openUrl(url))
            {
                return "Could not open the browser. Press Connect from the Macro Deck app on this PC.";
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            var callback = WaitForCallbackAsync(listener, timeout.Token);
            var query = await Task.WhenAny(callback, pasted.Task) == pasted.Task ? pasted.Task.Result : await callback;
            await timeout.CancelAsync();
            if (query is null)
            {
                return "Spotify did not answer within 5 minutes. Try again.";
            }

            if (query.GetValueOrDefault("state") != state)
            {
                return "Spotify's answer did not match this login. Try again.";
            }

            if (query.GetValueOrDefault("code") is not { Length: > 0 } code)
            {
                return $"Spotify refused the login: {query.GetValueOrDefault("error") ?? "no reason given"}.";
            }

            var answer = await RequestTokenAsync(new()
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["redirect_uri"] = RedirectUri,
                ["client_id"] = clientId,
                ["code_verifier"] = verifier,
            }, token);
            if (answer?.RefreshToken is not { Length: > 0 } refresh)
            {
                return "Spotify did not hand out a login. Check that the Redirect URI in your Spotify app is exactly " + RedirectUri;
            }

            await SaveAsync(new Login(clientId, refresh), token);
            SetAccess(answer);
            return "Connected to Spotify.";
        }
        // SocketException: the browser's connection to the login page can drop while it is answered.
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or SocketException
            || (ex is OperationCanceledException && !token.IsCancellationRequested))
        {
            logger.LogWarning(ex, "Spotify login failed");
            return "The Spotify login failed. Try again.";
        }
        finally
        {
            _pasted = null;
            _loginGate.Release();
        }
    }

    /// <summary>
    /// Ends a waiting login with the address a browser on another device was sent to: there, Spotify's answer
    /// goes to that device's own 127.0.0.1 and never reaches this PC. Returns a message for the settings panel.
    /// </summary>
    public string Paste(string address)
    {
        if (_pasted is not { } waiting)
        {
            return "Press Connect Spotify first, then paste the address the browser ends on.";
        }

        if (!Uri.TryCreate(address.Trim(), UriKind.Absolute, out var uri) || uri.AbsolutePath != "/callback")
        {
            return "That is not the address Spotify sent the browser to. Copy the whole address from its address bar.";
        }

        waiting.TrySetResult(Query(uri.Query));
        return "Finishing the login.";
    }

    public async Task DisconnectAsync(CancellationToken token)
    {
        _login = null;
        _accessToken = null;
        if (_storage is not null)
        {
            await _storage.DeleteAsync(StorageKey, token);
        }
    }

    /// <summary>A valid access token, refreshed when needed; null when not logged in or Spotify refused the login.</summary>
    public async Task<string?> AccessTokenAsync(CancellationToken token)
    {
        await _tokenGate.WaitAsync(token);
        try
        {
            if (_login is not { } login)
            {
                return null;
            }

            if (_accessToken is not null && DateTimeOffset.Now < _accessExpires)
            {
                return _accessToken;
            }

            // Not stopped with the widget: Spotify may have replaced the refresh token already, and an answer dropped here
            // would lose the login. The request has its own 10 s limit.
            var answer = await RequestTokenAsync(new()
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = login.RefreshToken,
                ["client_id"] = login.ClientId,
            }, CancellationToken.None);
            // Disconnected, or logged in again, while Spotify answered: that answer belongs to a login that is gone,
            // and saving it would bring the old login back.
            if (_login != login)
            {
                return null;
            }

            if (answer is null)
            {
                // Spotify no longer accepts this login, for example because access was removed in the account.
                await DisconnectAsync(CancellationToken.None);
                return null;
            }

            if (answer.RefreshToken is { Length: > 0 } rotated && rotated != login.RefreshToken)
            {
                await SaveAsync(login with { RefreshToken = rotated }, CancellationToken.None);
            }

            SetAccess(answer);
            return _accessToken;
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    /// <summary>Makes the next request fetch a new access token, after Spotify said the current one is not valid.</summary>
    public void ForgetAccessToken() => _accessToken = null;

    private sealed record TokenAnswer(string AccessToken, string? RefreshToken, int ExpiresIn);

    /// <summary>Null when Spotify refused the request; throws when it could not be reached.</summary>
    private async Task<TokenAnswer?> RequestTokenAsync(Dictionary<string, string> form, CancellationToken token)
    {
        using var response = await _http.PostAsync("https://accounts.spotify.com/api/token", new FormUrlEncodedContent(form), token);
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        var root = json.RootElement;
        return new TokenAnswer(
            root.GetProperty("access_token").GetString()!,
            root.TryGetProperty("refresh_token", out var refresh) ? refresh.GetString() : null,
            root.TryGetProperty("expires_in", out var expires) ? expires.GetInt32() : 3600);
    }

    private void SetAccess(TokenAnswer answer)
    {
        _accessToken = answer.AccessToken;
        // Renew a minute early so a request never goes out with a token that expires on the way.
        _accessExpires = DateTimeOffset.Now.AddSeconds(Math.Max(60, answer.ExpiresIn - 60));
    }

    private async Task SaveAsync(Login login, CancellationToken token)
    {
        _login = login;
        if (_storage is not null)
        {
            await _storage.WriteAsync(StorageKey, JsonSerializer.Serialize(new { clientId = login.ClientId, refreshToken = login.RefreshToken }), token);
        }
    }

    private static Login? Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.GetProperty("clientId").GetString() is { Length: > 0 } id
                && doc.RootElement.GetProperty("refreshToken").GetString() is { Length: > 0 } refresh
                    ? new Login(id, refresh)
                    : null;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Answers the one browser request Spotify redirects to and returns its query, or null on timeout.
    /// Requests for other paths, such as a favicon, get a 404 and are skipped.
    /// </summary>
    private static async Task<Dictionary<string, string>?> WaitForCallbackAsync(TcpListener listener, CancellationToken token)
    {
        try
        {
            while (true)
            {
                using var client = await listener.AcceptTcpClientAsync(token);
                var target = "";
                // Browsers open extra connections and may say nothing on them: each gets a moment, then the next one its turn.
                using var moment = CancellationTokenSource.CreateLinkedTokenSource(token);
                moment.CancelAfter(TimeSpan.FromSeconds(2));
                try
                {
                    await using var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    var requestLine = await reader.ReadLineAsync(moment.Token) ?? "";
                    target = requestLine.Split(' ') is [_, var path, ..] ? path : "";
                    var body = target.StartsWith("/callback", StringComparison.Ordinal)
                        ? "<!doctype html><meta charset=utf-8><title>Synced Lyrics for Spotify</title><body style=\"font-family:sans-serif\"><p>Synced Lyrics for Spotify: you can close this tab and go back to Macro Deck.</p>"
                        : "";
                    var head = body.Length > 0 ? "200 OK" : "404 Not Found";
                    var bytes = Encoding.UTF8.GetBytes($"HTTP/1.1 {head}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}");
                    await stream.WriteAsync(bytes, moment.Token);
                }
                // One connection breaking or staying silent must not end the wait for the real callback, and a callback
                // already read still counts when only the thank-you page could not be sent.
                catch (Exception ex) when (ex is IOException || (ex is OperationCanceledException && !token.IsCancellationRequested))
                {
                }

                if (target.StartsWith("/callback", StringComparison.Ordinal))
                {
                    var question = target.IndexOf('?');
                    return Query(question < 0 ? "" : target[question..]);
                }
            }
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    private static Dictionary<string, string> Query(string query) =>
        query.TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('=', 2))
            .GroupBy(p => Uri.UnescapeDataString(p[0]))
            .ToDictionary(g => g.Key, g => g.First() is { Length: > 1 } p ? Uri.UnescapeDataString(p[1]) : "");

    private static string RandomText(int length)
    {
        const string letters = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
        return RandomNumberGenerator.GetString(letters, length);
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public void Dispose()
    {
        _http.Dispose();
        _tokenGate.Dispose();
        _loginGate.Dispose();
    }
}

/// <summary>
/// What plays on the user's Spotify account on any device, from Spotify's API. Spotify is asked at most once a
/// second, every few seconds while nothing plays; in between, the position moves on with the clock.
/// </summary>
/// <param name="handler">Answers in Spotify's place in a test.</param>
public sealed class SpotifyPlayback(SpotifyAccount account, ILogger logger, HttpMessageHandler? handler = null) : IPlaybackSource, IDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    // Paused or stopped: a slower pace spares the user's Spotify app limit, and pressing play shows within it.
    private static readonly TimeSpan IdlePollInterval = TimeSpan.FromSeconds(3);

    // A failed answer or two keep the song: one slow or refused request must not blank the lyrics and load them again.
    private static readonly TimeSpan KeepThroughFailures = TimeSpan.FromSeconds(5);

    private readonly HttpClient _http = new(handler ?? new HttpClientHandler()) { Timeout = TimeSpan.FromSeconds(10) };
    private readonly SemaphoreSlim _gate = new(1, 1);

    // The answer and when it came, swapped as one, since a poll writes them while a frame reads them.
    private Seen _seen = new(null, DateTimeOffset.MinValue);
    private DateTimeOffset _nextPoll;
    private Task? _polling;
    private bool _failing;
    private string? _trackId;
    private bool _queueRead;

    private sealed record Seen(Playback? Playback, DateTimeOffset At);

    public string? Problem { get; private set; }

    public Track? Next { get; private set; }

    /// <summary>The last answer, moved on by the clock. A poll due runs in the background: frames never wait on it.</summary>
    public async Task<Playback?> ReadAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            if (DateTimeOffset.Now >= _nextPoll && _polling is not { IsCompleted: false })
            {
                _nextPoll = DateTimeOffset.Now + PollInterval;
                _polling = Task.Run(() => PollAsync(token), token);
            }

            var seen = _seen;
            return seen.Playback is { Playing: true } last ? last with { Position = last.Position + (DateTimeOffset.Now - seen.At) } : seen.Playback;
        }
        finally
        {
            _gate.Release();
        }
    }

    private void Answer(Playback? playback, string? problem)
    {
        (_seen, Problem, _failing) = (new Seen(playback, DateTimeOffset.Now), problem, false);
        if (playback is not { Playing: true })
        {
            _nextPoll = DateTimeOffset.Now + IdlePollInterval;
        }
    }

    private async Task PollAsync(CancellationToken token)
    {
        if (!account.IsConnected)
        {
            Answer(null, "Connect Spotify in this widget's settings");
            return;
        }

        try
        {
            if (await account.AccessTokenAsync(token) is not { } access)
            {
                Answer(null, "Spotify login expired: connect again in the settings");
                return;
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.spotify.com/v1/me/player/currently-playing");
            request.Headers.Authorization = new("Bearer", access);
            using var response = await _http.SendAsync(request, token);
            switch (response.StatusCode)
            {
                case HttpStatusCode.NoContent:
                    Answer(null, null);
                    return;
                case HttpStatusCode.Unauthorized:
                    account.ForgetAccessToken();
                    return;
                case HttpStatusCode.TooManyRequests:
                    var wait = response.Headers.RetryAfter?.Delta ?? KeepThroughFailures;
                    // It can be hours: the song on screen would move on long after Spotify plays another.
                    if (wait > KeepThroughFailures)
                    {
                        Answer(null, "Spotify is limiting requests; waiting");
                    }

                    _nextPoll = DateTimeOffset.Now + wait;
                    return;
            }

            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
            var root = json.RootElement;
            // Podcasts and ads have no lyrics, so they count as nothing playing.
            if (!root.TryGetProperty("item", out var item) || item.ValueKind != JsonValueKind.Object
                || root.GetProperty("currently_playing_type").GetString() != "track")
            {
                Answer(null, null);
                return;
            }

            var track = TrackOf(item);
            var playback = new Playback(
                track,
                TimeSpan.FromMilliseconds(root.TryGetProperty("progress_ms", out var progress) && progress.ValueKind == JsonValueKind.Number ? progress.GetInt64() : 0),
                root.GetProperty("is_playing").GetBoolean());
            Answer(playback, null);

            // A local file has no id.
            var id = item.TryGetProperty("id", out var trackId) && trackId.GetString() is { } known ? known : $"{track.Artist}|{track.Title}";
            if (id != _trackId)
            {
                (_trackId, Next, _queueRead) = (id, null, false);
            }

            // Half way through, once a song queued during it is likely there, and still well before it ends. Not
            // awaited: the widget reads playback every frame and must not wait on it.
            if (!_queueRead && playback.Position * 2 >= track.Duration)
            {
                _queueRead = true;
                _ = Task.Run(async () =>
                {
                    var next = await NextAsync(access, token);
                    if (_trackId == id)
                    {
                        Next = next;
                    }
                }, token);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or KeyNotFoundException or InvalidOperationException
            || (ex is TaskCanceledException && !token.IsCancellationRequested))
        {
            // Once per run of failures: offline all day would otherwise log every second.
            if (!_failing)
            {
                logger.LogInformation(ex, "Could not read Spotify's playback");
                _failing = true;
            }

            if (DateTimeOffset.Now - _seen.At >= KeepThroughFailures)
            {
                (_seen, Problem) = (new Seen(null, _seen.At), "Can't reach Spotify");
            }
        }
    }

    private async Task<Track?> NextAsync(string access, CancellationToken token)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.spotify.com/v1/me/player/queue");
            request.Headers.Authorization = new("Bearer", access);
            using var response = await _http.SendAsync(request, token);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
            return json.RootElement.GetProperty("queue").EnumerateArray().FirstOrDefault() is { ValueKind: JsonValueKind.Object } item
                && item.TryGetProperty("type", out var type) && type.GetString() == "track"
                    ? TrackOf(item)
                    : null;
        }
        // Only a head start: without it the next song loads when it starts, as before.
        catch (Exception ex) when (ex is HttpRequestException or JsonException or KeyNotFoundException or InvalidOperationException
            || (ex is TaskCanceledException && !token.IsCancellationRequested))
        {
            logger.LogInformation(ex, "Could not read Spotify's queue");
            return null;
        }
    }

    private static Track TrackOf(JsonElement item) => new(
        item.GetProperty("name").GetString() ?? "",
        string.Join(", ", item.GetProperty("artists").EnumerateArray().Select(a => a.GetProperty("name").GetString())),
        item.GetProperty("album").GetProperty("name").GetString() ?? "",
        TimeSpan.FromMilliseconds(item.GetProperty("duration_ms").GetInt64()));

    public void Dispose()
    {
        _http.Dispose();
        _gate.Dispose();
    }
}
