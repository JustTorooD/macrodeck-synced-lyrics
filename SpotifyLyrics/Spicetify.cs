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

/// <summary>
/// Puts this plugin's extension into Spicetify, or takes it out, through the user's own spicetify CLI: the same steps
/// the README lists, so nothing in Spotify changes that the user could not undo with spicetify restore.
/// </summary>
public sealed class SpicetifyExtension(ILogger logger)
{
    public const string FileName = "synced-lyrics.js";

    // apply rebuilds Spotify's files and restarts it, which takes a while on a slow disk.
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(3);

    public static string Script { get; } = ReadScript();

    private static string ReadScript()
    {
        using var stream = typeof(SpicetifyExtension).Assembly.GetManifestResourceStream(FileName)
            ?? throw new InvalidOperationException("The Spicetify extension is missing from the plugin.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    public const string NotFound = "Spicetify was not found on this PC. Install it from spicetify.app first, then press Install again.";

    /// <summary>Writes the extension, turns it on and applies it; the answer is shown to the user as it is.</summary>
    public async Task<string> InstallAsync(CancellationToken token)
    {
        if (Find(SearchFolders()) is not { } cli)
        {
            return NotFound;
        }

        var where = await RunAsync(cli, ["path", "userdata"], token);
        if (UserData(where.Output) is not { } folder)
        {
            return "Spicetify did not say where its folder is. " + Summary(where.Output);
        }

        try
        {
            var extensions = Directory.CreateDirectory(Path.Combine(folder, "Extensions")).FullName;
            await File.WriteAllTextAsync(Path.Combine(extensions, FileName), Script, token);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not write the Spicetify extension");
            return "Could not write the extension into Spicetify's folder: " + ex.Message;
        }

        var turnOn = await RunAsync(cli, ["config", "extensions", FileName], token);
        if (!turnOn.Succeeded)
        {
            return "Spicetify did not add the extension. " + Summary(turnOn.Output);
        }

        var apply = await RunAsync(cli, ["apply"], token);
        return apply.Succeeded
            ? "Installed. Spotify restarts with the extension; the lyrics follow it within a few seconds."
            : "The extension is in place, but spicetify apply failed. " + Summary(apply.Output);
    }

    /// <summary>Turns the extension off, keeping the user's other extensions, deletes it and applies.</summary>
    public async Task<string> RemoveAsync(CancellationToken token)
    {
        if (Find(SearchFolders()) is not { } cli)
        {
            return NotFound;
        }

        // A name ending in "-" is how the CLI takes one extension out of its list.
        var turnOff = await RunAsync(cli, ["config", "extensions", FileName + "-"], token);
        if (!turnOff.Succeeded)
        {
            return "Spicetify did not remove the extension. " + Summary(turnOff.Output);
        }

        if (UserData((await RunAsync(cli, ["path", "userdata"], token)).Output) is { } folder)
        {
            try
            {
                File.Delete(Path.Combine(folder, "Extensions", FileName));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogInformation(ex, "Could not delete the Spicetify extension file");
            }
        }

        var apply = await RunAsync(cli, ["apply"], token);
        return apply.Succeeded
            ? "Removed. Spotify restarts without the extension."
            : "The extension is off, but spicetify apply failed, so Spotify keeps it until it is applied. " + Summary(apply.Output);
    }

    /// <summary>The spicetify program in the first of these folders that has it, or null.</summary>
    public static string? Find(IEnumerable<string> folders)
    {
        var name = OperatingSystem.IsWindows() ? "spicetify.exe" : "spicetify";
        return folders.Select(f => Path.Combine(f, name)).FirstOrDefault(File.Exists);
    }

    // Macro Deck may have started before Spicetify was put on PATH, so the installers' own folders are looked at too.
    private static IEnumerable<string> SearchFolders()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return [
            .. (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(f => f.Trim('"')).Where(f => f.IndexOfAny(Path.GetInvalidPathChars()) < 0),
            Path.Combine(local, "spicetify"),
            Path.Combine(home, "scoop", "shims"),
            Path.Combine(local, "Microsoft", "WinGet", "Links"),
            Path.Combine(home, ".spicetify"),
            Path.Combine(home, ".local", "bin"),
            "/usr/local/bin",
            "/usr/bin",
        ];
    }

    /// <summary>The folder "spicetify path userdata" printed: its last line that is a full path, or null.</summary>
    public static string? UserData(string output) =>
        output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault(Path.IsPathFullyQualified);

    // The CLI's own words, a few lines at most, for the message the user sees.
    private static string Summary(string output)
    {
        var lines = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => !l.StartsWith("spicetify v", StringComparison.OrdinalIgnoreCase)).TakeLast(3);
        return string.Join(" ", lines) is { Length: > 0 } text ? text : "It gave no reason.";
    }

    private async Task<(bool Succeeded, string Output)> RunAsync(string cli, string[] arguments, CancellationToken token)
    {
        var start = new System.Diagnostics.ProcessStartInfo(cli)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(Limit);
        try
        {
            using var process = System.Diagnostics.Process.Start(start)!;
            // The CLI asks before some steps; a closed input answers no instead of waiting forever.
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                token.ThrowIfCancellationRequested();
                return (false, "spicetify did not finish within 3 minutes.");
            }

            var text = (await output) + "\n" + (await error);
            logger.LogInformation("spicetify {Arguments} exited with {Code}", string.Join(' ', arguments), process.ExitCode);
            return (process.ExitCode == 0, text);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            logger.LogWarning(ex, "Could not run spicetify");
            return (false, "Could not run spicetify: " + ex.Message);
        }
    }
}
