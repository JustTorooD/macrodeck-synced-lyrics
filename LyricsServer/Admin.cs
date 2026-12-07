using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SpotifyLyrics;

namespace LyricsServer;

/// <summary>A song a user marked as having wrong lyrics.</summary>
public sealed record Report(DateTimeOffset At, string Title, string Artist, double? Duration, string Choice);

/// <summary>Reports, one JSON line each in reports.jsonl, kept until the owner dismisses them.</summary>
public sealed class Reports(string path)
{
    // More than anyone reads by hand: past a megabyte, a flood of reports cannot fill the disk.
    private const long MaxBytes = 1_000_000;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>False when the file is full.</summary>
    public async Task<bool> AddAsync(Report report)
    {
        await _gate.WaitAsync();
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length > MaxBytes)
            {
                return false;
            }

            await File.AppendAllTextAsync(path, JsonSerializer.Serialize(report, JsonSerializerOptions.Web) + "\n");
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<List<Report>> ReadAsync()
    {
        await _gate.WaitAsync();
        try
        {
            return Read();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Removes every report of this song, as <see cref="Same"/> tells.</summary>
    public async Task DismissAsync(string title, string artist, double? duration)
    {
        await _gate.WaitAsync();
        try
        {
            var kept = Read().Where(r => !Same(r, title, artist, duration)).Select(r => JsonSerializer.Serialize(r, JsonSerializerOptions.Web) + "\n");
            var temporary = path + ".tmp";
            await File.WriteAllTextAsync(temporary, string.Concat(kept));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>One song: the same names, and lengths within 3 s, as a fix matches a song; Spotify's page rounds them.</summary>
    public static bool Same(Report report, string title, string artist, double? duration) =>
        report.Title == title && report.Artist == artist && Math.Abs((report.Duration ?? 0) - (duration ?? 0)) <= 3;

    // A line that does not read, as one cut short by a full disk, is skipped rather than hiding the rest.
    private List<Report> Read() =>
        File.Exists(path)
            ? [.. File.ReadLines(path).Select(line =>
                {
                    try
                    {
                        return JsonSerializer.Deserialize<Report>(line, JsonSerializerOptions.Web);
                    }
                    catch (JsonException)
                    {
                        return null;
                    }
                })
                .OfType<Report>()]
            : [];
}

/// <summary>
/// The owner's page at /admin: reported songs, the fixes in overrides.json, and the saved songs. Its API answers only
/// with the token from the ADMIN_TOKEN setting; without that setting there is no admin page at all.
/// </summary>
public static partial class Admin
{
    private const int MaxLyrics = 500_000;

    // One lyrics file for many songs: the album and single of a track, its remaster, its clean version.
    private const int MaxSongs = 50;

    private static readonly HttpClient SpotifyPages = new()
    {
        Timeout = TimeSpan.FromSeconds(10),
        MaxResponseContentBufferSize = 4 * 1024 * 1024,
        DefaultRequestHeaders = { { "User-Agent", "SyncedLyricsServer/1.2 (+https://lyrics.solotoro.dev)" } },
    };

    public sealed record SongRequest(string Title, string Artist, double? Duration, string? Choice);

    public sealed record FixRequest(IReadOnlyList<SongRequest> Songs, string Lyrics);

    // A track's id from its link or URI; only that id is ever fetched, so no other address can be asked for.
    [GeneratedRegex(@"(?:open\.spotify\.com/(?:intl-[a-z-]+/)?track/|spotify:track:)([A-Za-z0-9]{22})")]
    private static partial Regex TrackId();

    [GeneratedRegex(@"<meta (?:name|property)=""([^""]+)"" content=""([^""]*)""")]
    private static partial Regex Meta();

    public static void MapAdmin(this WebApplication app, string token, string data, Reports reports, LyricsStore store)
    {
        var page = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "admin.html"));
        var expected = Encoding.UTF8.GetBytes("Bearer " + token);
        var overrides = Path.Combine(data, "overrides.json");
        var fixing = new SemaphoreSlim(1, 1);

        // The page holds no data: it asks the API below with the token typed into it.
        app.MapGet("/admin", (HttpResponse response) =>
        {
            response.Headers["Content-Security-Policy"] = "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; connect-src 'self'; frame-ancestors 'none'";
            response.Headers["Referrer-Policy"] = "no-referrer";
            return Results.Content(page, "text/html; charset=utf-8");
        });

        var api = app.MapGroup("/admin/api")
            .RequireRateLimiting("perUser")
            .AddEndpointFilter(async (context, next) =>
                CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(context.HttpContext.Request.Headers.Authorization.ToString()), expected)
                    ? await next(context)
                    : Results.Unauthorized());

        api.MapGet("/state", async () =>
        {
            var reported = (await reports.ReadAsync())
                .GroupBy(r => (r.Title, r.Artist, Seconds: Math.Round(r.Duration ?? 0)))
                .Select(g => new
                {
                    title = g.Key.Title,
                    artist = g.Key.Artist,
                    duration = g.Last().Duration,
                    choice = g.Last().Choice,
                    count = g.Count(),
                    last = g.Max(r => r.At),
                })
                .OrderByDescending(r => r.last);
            var fixes = ReadFixes(overrides).Select(f => Parsed(f) is { } lines
                ? new { f.Title, f.Artist, f.Duration, lines = lines.Count, words = lines.Any(l => l.Text.Words is not null) }
                : new { f.Title, f.Artist, f.Duration, lines = 0, words = false });
            var (songs, bytes) = store.Saved();
            return Results.Ok(new { reports = reported, fixes, saved = new { songs, bytes } });
        });

        // The server's saved lyrics for the song go, so its next play asks the sources again.
        api.MapPost("/forget", (SongRequest song) =>
        {
            store.Forget(new Track(song.Title, song.Artist, "", TimeSpan.FromSeconds(song.Duration ?? 0)), LyricsChoices.Read(song.Choice));
            return Results.NoContent();
        });

        api.MapPost("/dismiss", async (SongRequest song) =>
        {
            await reports.DismissAsync(song.Title, song.Artist, song.Duration);
            return Results.NoContent();
        });

        // The title, artist and length Spotify's own page gives a track, as the player reports them.
        api.MapGet("/spotify", async (string? url, CancellationToken token) =>
        {
            if (TrackId().Match(url ?? "") is not { Success: true } id)
            {
                return Results.Text("That is not a Spotify track link.", statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                var html = await SpotifyPages.GetStringAsync($"https://open.spotify.com/track/{id.Groups[1].Value}", token);
                var meta = Meta().Matches(html).GroupBy(m => m.Groups[1].Value).ToDictionary(g => g.Key, g => WebUtility.HtmlDecode(g.First().Groups[2].Value));
                return meta.GetValueOrDefault("og:title") is { Length: > 0 } title
                    && meta.GetValueOrDefault("music:musician_description") is { Length: > 0 } artist
                    && double.TryParse(meta.GetValueOrDefault("music:duration"), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
                        ? Results.Ok(new { title, artist, duration = seconds })
                        : Results.Text("Spotify's page did not name the song.", statusCode: StatusCodes.Status502BadGateway);
            }
            catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !token.IsCancellationRequested))
            {
                return Results.Text("Spotify did not answer.", statusCode: StatusCodes.Status502BadGateway);
            }
        });

        // One lyrics file for each song given; a fix replaces any earlier one for its song, and the song's reports are
        // dismissed, since they are dealt with.
        api.MapPost("/fix", async (FixRequest fix) =>
        {
            if (fix.Songs is not { Count: > 0 and <= MaxSongs } songs
                || songs.Any(s => s?.Title is not { Length: > 0 and <= 300 } || s.Artist is not { Length: > 0 and <= 300 } || s.Duration is null or < 0 or > 7200))
            {
                return Results.Text($"Give 1 to {MaxSongs} songs, each with a title, an artist and a length of 0 to 7200 seconds.", statusCode: StatusCodes.Status400BadRequest);
            }

            if (fix.Lyrics is not { Length: > 0 and <= MaxLyrics } text || Parsed(new Fix("", "", 0, text)) is not { Count: > 0 })
            {
                return Results.Text("The lyrics must be LRC with timed lines, or TTML with timed paragraphs.", statusCode: StatusCodes.Status400BadRequest);
            }

            await UpdateFixesAsync(fixes => [
                .. fixes.Where(f => !songs.Any(s => SameFix(f, s.Title, s.Artist, s.Duration!.Value))),
                .. songs.Select(s => new Fix(s.Title, s.Artist, s.Duration!.Value, text)),
            ]);
            foreach (var song in songs)
            {
                await reports.DismissAsync(song.Title, song.Artist, song.Duration);
            }

            return Results.NoContent();
        });

        // A fix's lyrics, with every song that shares them, so editing it changes them all.
        api.MapPost("/lyrics", (SongRequest song) =>
            ReadFixes(overrides) is var fixes && fixes.FirstOrDefault(f => SameFix(f, song.Title, song.Artist, song.Duration ?? 0)) is { } fix
                ? Results.Ok(new
                {
                    lyrics = fix.Lyrics,
                    songs = fixes.Where(f => f.Lyrics == fix.Lyrics).Select(f => new { f.Title, f.Artist, f.Duration }),
                })
                : Results.NotFound());

        api.MapPost("/unfix", async (SongRequest song) =>
        {
            await UpdateFixesAsync(fixes => [.. fixes.Where(f => !SameFix(f, song.Title, song.Artist, song.Duration ?? 0))]);
            return Results.NoContent();
        });

        async Task UpdateFixesAsync(Func<List<Fix>, List<Fix>> change)
        {
            await fixing.WaitAsync();
            try
            {
                // Replaced whole: the store reads the file on every request and must never see half of it.
                var temporary = overrides + ".tmp";
                await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(change(ReadFixes(overrides)), new JsonSerializerOptions(JsonSerializerOptions.Web) { WriteIndented = true }));
                File.Move(temporary, overrides, overwrite: true);
            }
            finally
            {
                fixing.Release();
            }
        }
    }

    // Null when the lyrics do not read: TTML that is not XML.
    private static IReadOnlyList<LyricLine>? Parsed(Fix fix)
    {
        try
        {
            return LyricsStore.Lines(fix);
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
    }

    private static bool SameFix(Fix fix, string title, string artist, double duration) =>
        fix.Title == title && fix.Artist == artist && (fix.Duration <= 0) == (duration <= 0) && Fix.SameLength(fix.Duration, duration);

    // A file broken by hand must not be overwritten with an empty list: the error stops the change instead.
    private static List<Fix> ReadFixes(string path) =>
        File.Exists(path) ? JsonSerializer.Deserialize<List<Fix>>(File.ReadAllText(path), JsonSerializerOptions.Web) ?? [] : [];
}
