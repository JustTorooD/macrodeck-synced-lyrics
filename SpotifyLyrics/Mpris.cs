using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace SpotifyLyrics;

/// <summary>
/// The Spotify app on this PC under Linux, through MPRIS on the session D-Bus. Asks with gdbus, which every
/// GLib desktop ships, so no D-Bus package is needed.
/// </summary>
public sealed partial class MprisPlayback(ILogger logger) : IPlaybackSource
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    // While Spotify reports position 0 all the time, the song's start is only known from when it was first seen.
    private static readonly TimeSpan BlindPollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan CallLimit = TimeSpan.FromSeconds(2);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private Seen _seen = new(null, DateTimeOffset.MinValue);
    private DateTimeOffset _nextPoll;
    private Task? _polling;
    private bool _warned;

    private sealed record Seen(Playback? Playback, DateTimeOffset At);

    public string? Problem { get; private set; }

    // MPRIS shows only the song playing now.
    public Track? Next => null;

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

    private async Task PollAsync(CancellationToken token)
    {
        try
        {
            using var gdbus = Process.Start(new ProcessStartInfo("gdbus")
            {
                ArgumentList =
                {
                    "call", "--session", "--dest", "org.mpris.MediaPlayer2.spotify", "--object-path", "/org/mpris/MediaPlayer2",
                    "--method", "org.freedesktop.DBus.Properties.GetAll", "org.mpris.MediaPlayer2.Player",
                },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            })!;
            var output = gdbus.StandardOutput.ReadToEndAsync(token);
            _ = gdbus.StandardError.ReadToEndAsync(token);
            try
            {
                await gdbus.WaitForExitAsync(token).WaitAsync(CallLimit, token);
            }
            catch (TimeoutException)
            {
                gdbus.Kill();
                return;
            }

            // Spotify not running: no one owns its MPRIS name, so gdbus fails. That is nothing playing.
            var now = DateTimeOffset.Now;
            var playback = gdbus.ExitCode == 0 ? Parse(await output) : null;
            Problem = null;
            var previous = _seen;
            if (playback is { Playing: true, Position.Ticks: 0 })
            {
                _nextPoll = now + BlindPollInterval;
            }

            _seen = new Seen(playback is null ? null : Placed(playback, previous.Playback, now - previous.At), now);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (!_warned)
            {
                logger.LogWarning(ex, "Could not run gdbus to read Spotify over MPRIS");
                _warned = true;
            }

            (_seen, Problem) = (new Seen(null, DateTimeOffset.Now), "Can't run gdbus to read Spotify");
        }
    }

    /// <summary>
    /// The answer with a position to go by: Spotify's Linux app often reports 0 all the time, so then it is counted on
    /// from <paramref name="before"/>, the answer <paramref name="since"/> ago.
    /// </summary>
    public static Playback Placed(Playback now, Playback? before, TimeSpan since)
    {
        if (now.Position > TimeSpan.Zero || before is null)
        {
            return now;
        }

        if (before.Track != now.Track)
        {
            // It started somewhere between the two answers: the middle is at most half of that off.
            return now.Playing && before.Playing && since < PollInterval * 2 ? now with { Position = since / 2 } : now;
        }

        var position = before.Position + (before.Playing ? since : TimeSpan.Zero);
        // Past its end the same song is on repeat.
        var length = now.Track.Duration;
        return now with { Position = length > TimeSpan.Zero ? TimeSpan.FromTicks(position.Ticks % length.Ticks) : position };
    }

    /// <summary>
    /// Reads gdbus's answer to GetAll on org.mpris.MediaPlayer2.Player, in GVariant text form. Null when it holds
    /// no song, such as an ad, or no title.
    /// </summary>
    public static Playback? Parse(string variant)
    {
        var title = Text(variant, "xesam:title");
        if (title.Length == 0 || Text(variant, "mpris:trackid").Contains("/ad/", StringComparison.Ordinal))
        {
            return null;
        }

        var artists = StringValue().Matches(Value(variant, "xesam:artist")).Select(Unescape).ToList();
        var track = new Track(title, string.Join(", ", artists), Text(variant, "xesam:album"),
            TimeSpan.FromTicks(Micros(Value(variant, "mpris:length")) * 10));
        var playing = Text(variant, "PlaybackStatus") == "Playing";
        return new Playback(track, TimeSpan.FromTicks(Micros(Value(variant, "Position")) * 10), playing);
    }

    // The text between '<' and its '>' after a key, which is where GVariant puts each value.
    private static string Value(string variant, string key)
    {
        var at = variant.IndexOf($"'{key}': <", StringComparison.Ordinal);
        if (at < 0)
        {
            return "";
        }

        var match = ValueBody().Match(variant, at + key.Length + 5);
        return match.Success ? match.Groups[1].Value : "";
    }

    private static string Text(string variant, string key) =>
        StringValue().Match(Value(variant, key)) is { Success: true } match ? Unescape(match) : "";

    private static long Micros(string value) =>
        NumberValue().Match(value) is { Success: true } match && long.TryParse(match.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var micros)
            ? Math.Max(0, micros)
            : 0;

    // GVariant writes a character its GLib does not know, as a new emoji, as "\U0001fae8", which Regex.Unescape refuses.
    private static string Unescape(Match match) => Regex.Unescape(LongEscape().Replace(
        match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value,
        m => m.Groups[1].Success ? char.ConvertFromUtf32(int.Parse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture)) : m.Value));

    // An escaped backslash is matched too, and kept, so the "U" after one is not taken for an escape.
    [GeneratedRegex(@"\\\\|\\U([0-9a-fA-F]{8})")]
    private static partial Regex LongEscape();

    // A value runs to its closing '>' outside quotes: strings may hold '>' themselves.
    [GeneratedRegex("""\G((?:'(?:[^'\\]|\\.)*'|"(?:[^"\\]|\\.)*"|[^'">])*)>""")]
    private static partial Regex ValueBody();

    // GVariant quotes a string in single quotes, or in double quotes when it holds a single quote.
    [GeneratedRegex(@"'((?:[^'\\]|\\.)*)'|""((?:[^""\\]|\\.)*)""")]
    private static partial Regex StringValue();

    // The number after the type, as in "int64 1000".
    [GeneratedRegex(@"-?\d+(?=\s*$)")]
    private static partial Regex NumberValue();
}
