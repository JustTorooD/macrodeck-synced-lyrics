using System.Collections.Concurrent;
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

    /// <summary>Whether new reports are turned away until some are dismissed.</summary>
    public bool Full => File.Exists(path) && new FileInfo(path).Length > MaxBytes;

    /// <summary>False when the file is full.</summary>
    public async Task<bool> AddAsync(Report report)
    {
        await _gate.WaitAsync();
        try
        {
            if (Full)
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
/// Counts for the admin page: answers a day for the last 30 days, kept in stats.json, and when each source last
/// answered since the server started.
/// </summary>
public sealed class Stats
{
    private const int Days = 30;
    private readonly string _path;
    private readonly Lock _gate = new();
    private readonly SortedDictionary<string, Day> _days;
    private readonly ConcurrentDictionary<string, SourceState> _sources = new();

    public Stats(string path)
    {
        _path = path;
        try
        {
            _days = File.Exists(path) ? JsonSerializer.Deserialize<SortedDictionary<string, Day>>(File.ReadAllText(path), JsonSerializerOptions.Web) ?? [] : [];
        }
        // Counts are not worth stopping the server for: a broken file starts them over.
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            _days = [];
        }
    }

    /// <summary>One day's answers. Served: "fix", "saved" or "fetched"; Wins: the source each fetch picked.</summary>
    public sealed class Day
    {
        public long Asked { get; set; }
        public long Missing { get; set; }
        public long Failed { get; set; }
        public Dictionary<string, long> Served { get; set; } = [];
        public Dictionary<string, long> Wins { get; set; } = [];
    }

    public sealed record SourceState(DateTimeOffset? LastAnswer, DateTimeOffset? LastFailure, int FailuresInARow);

    private readonly Lock _sourceGate = new();

    public void Count(Action<Day> change)
    {
        lock (_gate)
        {
            var key = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (!_days.TryGetValue(key, out var day))
            {
                _days[key] = day = new Day();
                while (_days.Count > Days)
                {
                    _days.Remove(_days.Keys.First());
                }
            }

            change(day);
        }
    }

    public static void Add(Dictionary<string, long> counts, string key) => counts[key] = counts.GetValueOrDefault(key) + 1;

    /// <summary>Counts an answer or a failure; the failures in a row before and after it.</summary>
    public (int Before, int After) Source(string source, bool reached)
    {
        lock (_sourceGate)
        {
            var old = _sources.GetValueOrDefault(source) ?? new(null, null, 0);
            var now = reached ? old with { LastAnswer = DateTimeOffset.UtcNow, FailuresInARow = 0 } : old with { LastFailure = DateTimeOffset.UtcNow, FailuresInARow = old.FailuresInARow + 1 };
            _sources[source] = now;
            return (old.FailuresInARow, now.FailuresInARow);
        }
    }

    public IReadOnlyDictionary<string, SourceState> Sources => _sources;

    /// <summary>The days, newest first, as JSON for the page.</summary>
    public JsonElement Read()
    {
        lock (_gate)
        {
            return JsonSerializer.SerializeToElement(_days.Reverse().Select(d => new { date = d.Key, day = d.Value }), JsonSerializerOptions.Web);
        }
    }

    public void Save()
    {
        string json;
        lock (_gate)
        {
            json = JsonSerializer.Serialize(_days, JsonSerializerOptions.Web);
        }

        var temporary = _path + ".tmp";
        File.WriteAllText(temporary, json);
        File.Move(temporary, _path, overwrite: true);
    }

    /// <summary>Saves every five minutes; at most that much is lost when the server stops without warning.</summary>
    public async Task SaveForeverAsync(ILogger logger, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromMinutes(5), token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            // A full disk now and then must not end the saving for good.
            try
            {
                Save();
            }
            catch (IOException ex)
            {
                logger.LogWarning("The daily counts could not be saved: {Error}", ex.Message);
            }
        }
    }
}

/// <summary>
/// The owner's page at /admin: reported songs, the fixes in overrides.json, the saved songs, a look at any song, and
/// how the server is doing. Its API answers only with the token from the ADMIN_TOKEN setting; without that setting
/// there is no admin page at all.
/// </summary>
public static partial class Admin
{
    private const int MaxLyrics = 500_000;

    // One lyrics file for many songs: the album and single of a track, its remaster, its clean version.
    private const int MaxSongs = 50;

    // Earlier states of the fixes kept to go back to; the oldest goes first.
    private const int MaxHistory = 30;

    private static readonly HttpClient SpotifyPages = new()
    {
        Timeout = TimeSpan.FromSeconds(10),
        MaxResponseContentBufferSize = 4 * 1024 * 1024,
        DefaultRequestHeaders = { { "User-Agent", "SyncedLyricsServer/1.2 (+https://lyrics.solotoro.dev)" } },
    };

    private static readonly HttpClient Probe = new() { Timeout = TimeSpan.FromSeconds(3) };

    public sealed record SongRequest(string Title, string Artist, double? Duration, string? Choice);

    /// <param name="Replaces">Songs whose fix goes in the same change: those taken out of a fix being edited.</param>
    public sealed record FixRequest(IReadOnlyList<SongRequest> Songs, string? Lyrics, string? Source, IReadOnlyList<SongRequest>? Replaces);

    public sealed record TextRequest(string Lyrics, double Seconds);

    /// <param name="Owner">The only Discord user id let in.</param>
    public sealed record DiscordLogin(string ClientId, string ClientSecret, string Owner);

    // A track's id from its link or URI; only that id is ever fetched, so no other address can be asked for.
    [GeneratedRegex(@"(?:open\.spotify\.com/(?:intl-[a-z-]+/)?track/|spotify:track:)([A-Za-z0-9]{22})")]
    private static partial Regex TrackId();

    [GeneratedRegex(@"<meta (?:name|property)=""([^""]+)"" content=""([^""]*)""")]
    private static partial Regex Meta();

    private const string StateCookie = "admin_discord_state";

    private static readonly HttpClient DiscordApi = new() { Timeout = TimeSpan.FromSeconds(10) };

    /// <summary>
    /// Discord's OAuth2 sign-in: only the owner's account gets a session, in the same cookie a token sign-in sets.
    /// </summary>
    private static void MapDiscordLogin(this WebApplication app, DiscordLogin discord, Sessions sessions)
    {
        // Must match a Redirect in the Discord app exactly; Cloudflare's tunnel says the visitor came over https.
        static string Back(HttpRequest request) =>
            $"{request.Headers["X-Forwarded-Proto"].FirstOrDefault() ?? request.Scheme}://{request.Host}/admin/discord";

        app.MapGet("/admin/discord/start", (HttpContext context) =>
        {
            var back = Back(context.Request);
            var state = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            context.Response.Cookies.Append(StateCookie, state, new CookieOptions
            {
                HttpOnly = true,
                Secure = back.StartsWith("https:", StringComparison.Ordinal),
                SameSite = SameSiteMode.Lax,
                Path = "/admin/discord",
                MaxAge = TimeSpan.FromMinutes(10),
            });
            return Results.Redirect("https://discord.com/oauth2/authorize?response_type=code&scope=identify&prompt=none"
                + $"&client_id={Uri.EscapeDataString(discord.ClientId)}&state={state}&redirect_uri={Uri.EscapeDataString(back)}");
        }).RequireRateLimiting("perUser");

        app.MapGet("/admin/discord", async (HttpContext context, string? code, string? state, CancellationToken token) =>
        {
            var started = context.Request.Cookies[StateCookie];
            context.Response.Cookies.Delete(StateCookie, new CookieOptions { Path = "/admin/discord" });
            // The state ties Discord's answer to a sign-in this browser started, so a link sent by someone else cannot.
            if (code is not { Length: > 0 } || state is null || started is null
                || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(state), Encoding.UTF8.GetBytes(started)))
            {
                return Results.Redirect("/admin#denied");
            }

            try
            {
                using var answer = await DiscordApi.PostAsync("https://discord.com/api/v10/oauth2/token", new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "authorization_code",
                    ["code"] = code,
                    ["redirect_uri"] = Back(context.Request),
                    ["client_id"] = discord.ClientId,
                    ["client_secret"] = discord.ClientSecret,
                }), token);
                if (!answer.IsSuccessStatusCode)
                {
                    app.Logger.LogWarning("Discord refused the admin sign-in: {Status}", (int)answer.StatusCode);
                    return Results.Redirect("/admin#denied");
                }

                using var doc = JsonDocument.Parse(await answer.Content.ReadAsStringAsync(token));
                using var me = new HttpRequestMessage(HttpMethod.Get, "https://discord.com/api/v10/users/@me");
                me.Headers.Authorization = new("Bearer", doc.RootElement.GetProperty("access_token").GetString());
                using var who = await DiscordApi.SendAsync(me, token);
                who.EnsureSuccessStatusCode();
                using var user = JsonDocument.Parse(await who.Content.ReadAsStringAsync(token));
                if (user.RootElement.GetProperty("id").GetString() != discord.Owner)
                {
                    app.Logger.LogWarning("A Discord account that is not the owner's tried the admin page");
                    return Results.Redirect("/admin#denied");
                }

                SetSession(context.Response, sessions.Create(DateTimeOffset.UtcNow));
                return Results.Redirect("/admin");
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or KeyNotFoundException or InvalidOperationException
                || (ex is TaskCanceledException && !token.IsCancellationRequested))
            {
                app.Logger.LogWarning(ex, "The Discord admin sign-in failed");
                return Results.Redirect("/admin#failed");
            }
        }).RequireRateLimiting("perUser");
    }

    private const string SessionCookie = "admin_session";

    // HttpOnly keeps it from the page's script; Strict keeps other sites from sending it; Secure since Cloudflare
    // serves the page over https even though the tunnel reaches this server over http.
    private static void SetSession(HttpResponse response, string session) =>
        response.Cookies.Append(SessionCookie, session, new CookieOptions
        {
            HttpOnly = true,
            Secure = true,
            SameSite = SameSiteMode.Strict,
            Path = "/admin",
            MaxAge = Sessions.Lifetime,
        });

    /// <param name="romaji">The romaji service, to tell whether it is up; null when there is none.</param>
    /// <param name="discord">Signing in with the owner's Discord account too; null when only the token works.</param>
    public static void MapAdmin(this WebApplication app, string token, string data, Reports reports, LyricsStore store, LyricsSources sources, Stats stats, Uri? romaji, DiscordLogin? discord)
    {
        var page = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "admin.html"));
        var sessions = new Sessions(Path.Combine(data, "sessions.json"));
        var overrides = Path.Combine(data, "overrides.json");
        // The fixes as they were before the last change, so one change can be undone.
        var backup = overrides + ".bak";
        // The fixes before each change, as history/<ticks>.json, so any of the last few can be brought back.
        var history = Directory.CreateDirectory(Path.Combine(data, "history")).FullName;
        var fixing = new SemaphoreSlim(1, 1);

        // The page holds no data: it asks the API below with the token typed into it.
        app.MapGet("/admin", (HttpResponse response) =>
        {
            response.Headers["Content-Security-Policy"] = "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; connect-src 'self'; frame-ancestors 'none'";
            response.Headers["Referrer-Policy"] = "no-referrer";
            return Results.Content(page, "text/html; charset=utf-8");
        });

        if (discord is not null)
        {
            page = page.Replace("id=\"discord\" hidden", "id=\"discord\"", StringComparison.Ordinal);
            app.MapDiscordLogin(discord, sessions);
        }

        var api = app.MapGroup("/admin/api")
            .RequireRateLimiting("admin")
            .AddEndpointFilter(async (context, next) =>
            {
                var request = context.HttpContext.Request;
                return sessions.Allowed(request.Headers.Authorization.ToString(), request.Cookies[SessionCookie], token, DateTimeOffset.UtcNow)
                    ? await next(context)
                    : Results.Unauthorized();
            });

        // Signed in with the token: a cookie keeps the browser signed in, so the token is typed once a month. Only the
        // token makes one: a cookie that could make another would never run out.
        api.MapPost("/session", (HttpContext context) =>
        {
            if (!Sessions.HasToken(context.Request.Headers.Authorization.ToString(), token))
            {
                return Results.Unauthorized();
            }

            SetSession(context.Response, sessions.Create(DateTimeOffset.UtcNow));
            return Results.NoContent();
        });

        api.MapPost("/signout", (HttpContext context) =>
        {
            sessions.Remove(context.Request.Cookies[SessionCookie]);
            context.Response.Cookies.Delete(SessionCookie, new CookieOptions { Path = "/admin" });
            return Results.NoContent();
        });

        api.MapGet("/state", async () =>
        {
            // One row for what Dismiss removes together: the first report's song, as Reports.Same matches it.
            var groups = new List<List<Report>>();
            foreach (var report in await reports.ReadAsync())
            {
                if (groups.Find(g => Reports.Same(g[0], report.Title, report.Artist, report.Duration)) is { } group)
                {
                    group.Add(report);
                }
                else
                {
                    groups.Add([report]);
                }
            }

            var reported = groups
                .Select(g => new
                {
                    title = g[0].Title,
                    artist = g[0].Artist,
                    duration = g[0].Duration,
                    choice = g[^1].Choice,
                    count = g.Count,
                    last = g.Max(r => r.At),
                })
                .OrderByDescending(r => r.last);
            // Songs that share one lyrics file are one fix, as they were saved together.
            var fixes = ReadFixes(overrides).GroupBy(f => (f.Lyrics, Source: f.Source ?? "")).Select(g =>
            {
                IReadOnlyList<LyricLine> lines = g.Key.Source.Length > 0 ? [] : Parsed(g.First()) ?? [];
                return new
                {
                    songs = g.Select(f => new { f.Title, f.Artist, f.Duration }),
                    source = g.Key.Source,
                    lines = lines.Count,
                    words = lines.Any(l => l.Text.Words is not null),
                };
            });
            var (songs, bytes) = store.Saved();
            var drive = new DriveInfo(Path.GetFullPath(data));
            return Results.Ok(new
            {
                reports = reported,
                reportsFull = reports.Full,
                fixes,
                canUndo = File.Exists(backup),
                saved = new { songs, bytes },
                disk = new { free = drive.AvailableFreeSpace, total = drive.TotalSize },
                sources = LyricsChoices.All.Where(c => c.Id is not (LyricsChoices.Auto or LyricsChoices.Priority)).Select(c => new { c.Id, c.Label, state = stats.Sources.GetValueOrDefault(c.Id) }),
                romaji = romaji is null ? (bool?)null : await RomajiUpAsync(romaji),
                days = stats.Read(),
            });
        });

        // The server's saved lyrics for the song go, so its next play asks the sources again; without a choice, those
        // of every choice, custom priority orders too, as the saved songs list names them.
        api.MapPost("/forget", (SongRequest song) =>
        {
            var track = new Track(song.Title, song.Artist, "", TimeSpan.FromSeconds(song.Duration ?? 0));
            var every = LyricsChoices.All.Select(c => c.Id)
                .Concat(store.Search(song.Title).Where(s => s.Title == song.Title && s.Artist == song.Artist).Select(s => s.Choice))
                .Distinct();
            foreach (var choice in song.Choice is null ? every : [LyricsChoices.Read(song.Choice)])
            {
                store.Forget(track, choice);
            }

            return Results.NoContent();
        });

        api.MapPost("/dismiss", async (SongRequest song) =>
        {
            await reports.DismissAsync(song.Title, song.Artist, song.Duration);
            return Results.NoContent();
        });

        // Songs fixed by hand, then saved songs, by title or artist: every song the server answers without asking the
        // sources. A fix is served before any saved copy, so it comes first.
        api.MapGet("/saved", (string? q, int? page) =>
        {
            var text = (q ?? "").Trim();
            var fixedSongs = ReadFixes(overrides)
                .Where(f => text.Length == 0 || $"{f.Title} {f.Artist}".Contains(text, StringComparison.OrdinalIgnoreCase))
                .Select(f => new { title = f.Title, artist = f.Artist, duration = f.Duration, choice = f.Source ?? "", saved = (DateTimeOffset?)null, fix = true });
            var savedSongs = store.Search(text)
                .Select(s => new { title = s.Title, artist = s.Artist, duration = s.Duration, choice = s.Choice, saved = (DateTimeOffset?)s.Saved, fix = false });
            var all = fixedSongs.Concat(savedSongs).ToList();
            return Results.Ok(new { total = all.Count, songs = all.Skip((Math.Clamp(page ?? 1, 1, 100_000) - 1) * 20).Take(20) });
        });

        api.MapGet("/history", () => Results.Ok(
            new DirectoryInfo(history).GetFiles("*.json")
                .OrderByDescending(f => f.Name)
                .Select(f =>
                {
                    try
                    {
                        var entry = JsonSerializer.Deserialize<HistoryEntry>(File.ReadAllText(f.FullName), JsonSerializerOptions.Web);
                        return entry is null ? null : new { id = Path.GetFileNameWithoutExtension(f.Name), entry.At, entry.Change, fixes = entry.Fixes.Count };
                    }
                    catch (JsonException)
                    {
                        return null;
                    }
                })
                .OfType<object>()));

        // Puts the fixes back as they were before that change; the fixes now go into the history first.
        api.MapPost("/restore", async (RestoreRequest restore) =>
        {
            if (!HistoryId().IsMatch(restore.Id ?? "") || !File.Exists(Path.Combine(history, restore.Id + ".json")))
            {
                return Results.Text("That earlier state is not kept any more.", statusCode: StatusCodes.Status404NotFound);
            }

            HistoryEntry? entry;
            try
            {
                entry = JsonSerializer.Deserialize<HistoryEntry>(File.ReadAllText(Path.Combine(history, restore.Id + ".json")), JsonSerializerOptions.Web);
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                entry = null;
            }

            if (entry?.Fixes is null)
            {
                return Results.Text("That earlier state could not be read.", statusCode: StatusCodes.Status409Conflict);
            }

            await UpdateFixesAsync("Went back to before: " + entry.Change, _ => [.. entry.Fixes]);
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

        // What the server knows of a song, and what each source answers for it now: the page's look at any song.
        // shortcut: the pick here leaves out what only a real fetch does (the original of a remix, names in their
        // original script, borrowed ad-libs), so it can differ from the served answer; the page shows both.
        api.MapPost("/lookup", async (SongRequest song, CancellationToken token) =>
        {
            if (!ValidSong(song))
            {
                return Results.Text("A song needs a title, an artist and a length of 0 to 7200 seconds.", statusCode: StatusCodes.Status400BadRequest);
            }

            var track = new Track(song.Title, song.Artist, "", TimeSpan.FromSeconds(song.Duration ?? 0));
            var answers = await Task.WhenAll(LyricsChoices.All.Where(c => c.Id is not (LyricsChoices.Auto or LyricsChoices.Priority))
                .Select(async c => (c.Id, c.Label, Answer: await sources.TryFetchAsync(c.Id, track, token))));
            var picked = Lyrics.Pick([.. answers.Select(a => a.Answer).OfType<LyricsCandidate>()]);
            var fix = store.Override(track);
            return Results.Ok(new
            {
                fix = fix is null ? null : new { fix.Title, fix.Artist, fix.Duration, fix.Source },
                savedAt = store.SavedAt(track, LyricsChoices.Read(song.Choice)),
                picked = picked?.Source,
                sources = answers.Select(a => new
                {
                    a.Id,
                    a.Label,
                    reached = a.Answer is not null,
                    lines = a.Answer?.Lines.Count ?? 0,
                    words = a.Answer?.Lines.Any(l => l.Text.Words is not null) ?? false,
                    lrc = a.Answer is { Lines.Count: > 0 } answer ? FixText.ToLrc(answer.Lines) : "",
                }),
            });
        });

        // The lines a fix would give, for the page's check and preview; 400 when they do not read.
        api.MapPost("/check", (TextRequest text) =>
            text.Lyrics is { Length: > 0 and <= MaxLyrics } && Parsed(new Fix("", "", 0, text.Lyrics)) is { Count: > 0 } lines
                ? Results.Ok(lines)
                : Results.Text("The lyrics must be LRC with timed lines, or TTML with timed paragraphs.", statusCode: StatusCodes.Status400BadRequest));

        api.MapPost("/shift", (TextRequest text) =>
            text.Lyrics is { Length: > 0 and <= MaxLyrics } && Math.Abs(text.Seconds) <= 600
                ? Results.Ok(new { lyrics = FixText.Shift(text.Lyrics, text.Seconds) })
                : Results.Text("Give lyrics and a shift of at most 600 seconds either way.", statusCode: StatusCodes.Status400BadRequest));

        // One lyrics file, or one source, for each song given; a fix replaces any earlier one for its song, and the
        // song's reports are dismissed, since they are dealt with.
        api.MapPost("/fix", async (FixRequest fix) =>
        {
            if (fix.Songs is not { Count: > 0 and <= MaxSongs } songs || !songs.All(ValidSong))
            {
                return Results.Text($"Give 1 to {MaxSongs} songs, each with a title, an artist and a length of 0 to 7200 seconds.", statusCode: StatusCodes.Status400BadRequest);
            }

            var source = fix.Source is { Length: > 0 } named ? named : null;
            if (source is not null && (source == LyricsChoices.Auto || LyricsChoices.Order(source) is not null || LyricsChoices.Read(source) != source))
            {
                return Results.Text("That is not one of the sources.", statusCode: StatusCodes.Status400BadRequest);
            }

            var text = source is null ? fix.Lyrics ?? "" : "";
            if (source is null && (text is not { Length: > 0 and <= MaxLyrics } || Parsed(new Fix("", "", 0, text)) is not { Count: > 0 }))
            {
                return Results.Text("The lyrics must be LRC with timed lines, or TTML with timed paragraphs.", statusCode: StatusCodes.Status400BadRequest);
            }

            // One write, so Undo takes back the whole edit.
            var gone = songs.Concat((fix.Replaces ?? []).Where(ValidSong)).ToList();
            await UpdateFixesAsync((source is null ? "Fixed " : "Always " + source + " for ") + string.Join(", ", songs.Select(s => s.Title)), fixes => [
                .. fixes.Where(f => !gone.Any(s => SameFix(f, s.Title, s.Artist, s.Duration!.Value))),
                .. songs.Select(s => new Fix(s.Title, s.Artist, s.Duration!.Value, text, source)),
            ]);
            foreach (var song in songs)
            {
                await reports.DismissAsync(song.Title, song.Artist, song.Duration);
            }

            return Results.NoContent();
        });

        // A fix's lyrics or source, with every song that shares them, so editing it changes them all.
        api.MapPost("/lyrics", (SongRequest song) =>
            ReadFixes(overrides) is var fixes && fixes.FirstOrDefault(f => SameFix(f, song.Title, song.Artist, song.Duration ?? 0)) is { } fix
                ? Results.Ok(new
                {
                    lyrics = fix.Lyrics,
                    source = fix.Source,
                    songs = fixes.Where(f => f.Lyrics == fix.Lyrics && f.Source == fix.Source).Select(f => new { f.Title, f.Artist, f.Duration }),
                })
                : Results.NotFound());

        api.MapPost("/unfix", async (SongRequest[] songs) =>
        {
            await UpdateFixesAsync("Removed the fix for " + string.Join(", ", songs.Select(s => s.Title)), fixes => [.. fixes.Where(f => !songs.Any(s => SameFix(f, s.Title, s.Artist, s.Duration ?? 0)))]);
            return Results.NoContent();
        });

        // Swaps the fixes with the backup, so undoing twice brings the change back.
        api.MapPost("/undo", async () =>
        {
            await fixing.WaitAsync();
            try
            {
                if (!File.Exists(backup))
                {
                    return Results.Text("There is no change to undo.", statusCode: StatusCodes.Status409Conflict);
                }

                var before = ReadFixes(overrides);
                var swap = overrides + ".swap";
                File.Copy(backup, swap, overwrite: true);
                if (File.Exists(overrides))
                {
                    File.Copy(overrides, backup, overwrite: true);
                }

                File.Move(swap, overrides, overwrite: true);
                Remember("Undo", before);
                return Results.NoContent();
            }
            finally
            {
                fixing.Release();
            }
        });

        // The fixes before a change, kept under it once it is saved, so a failed change leaves no entry; only inside the
        // fixing lock.
        void Remember(string change, List<Fix> before)
        {
            var temporary = Path.Combine(history, "next.tmp");
            File.WriteAllText(temporary, JsonSerializer.Serialize(new HistoryEntry(DateTimeOffset.UtcNow, change, before), JsonSerializerOptions.Web));
            File.Move(temporary, Path.Combine(history, DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture) + ".json"), overwrite: true);
            foreach (var old in new DirectoryInfo(history).GetFiles("*.json").OrderByDescending(f => f.Name).Skip(MaxHistory))
            {
                old.Delete();
            }
        }

        async Task UpdateFixesAsync(string label, Func<List<Fix>, List<Fix>> change)
        {
            await fixing.WaitAsync();
            try
            {
                var before = ReadFixes(overrides);
                var changed = change(before);
                if (File.Exists(overrides))
                {
                    File.Copy(overrides, backup, overwrite: true);
                }

                // Replaced whole: the store reads the file on every request and must never see half of it.
                var temporary = overrides + ".tmp";
                await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(changed, new JsonSerializerOptions(JsonSerializerOptions.Web) { WriteIndented = true }));
                File.Move(temporary, overrides, overwrite: true);
                Remember(label, before);
            }
            finally
            {
                fixing.Release();
            }
        }
    }

    public sealed record RestoreRequest(string? Id);

    /// <param name="Change">What replaced these fixes.</param>
    private sealed record HistoryEntry(DateTimeOffset At, string Change, List<Fix> Fixes);

    [GeneratedRegex(@"^\d{1,20}$")]
    private static partial Regex HistoryId();

    private static bool ValidSong(SongRequest? song) =>
        song?.Title is { Length: > 0 and <= 300 } && song.Artist is { Length: > 0 and <= 300 } && song.Duration is >= 0 and <= 7200;

    private static async Task<bool> RomajiUpAsync(Uri romaji)
    {
        try
        {
            using var body = new StringContent("[\"あ\"]", Encoding.UTF8, "application/json");
            using var response = await Probe.PostAsync(new Uri(romaji, "romaji"), body);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return false;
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
