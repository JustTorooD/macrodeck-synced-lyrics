using System.Net;
using System.Net.Sockets;
using System.Threading.RateLimiting;
using LyricsServer;
using SpotifyLyrics;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    // Per user: a widget asks once per song, so 30 a minute is far more than playing music needs, and keeps the
    // server from being used to flood the lyrics sources. Cloudflare's tunnel is the only way in, and it names the user.
    options.AddPolicy("perUser", http => RateLimitPartition.GetFixedWindowLimiter(
        User(http), _ => new FixedWindowRateLimiterOptions { PermitLimit = 30, Window = TimeSpan.FromMinutes(1) }));
    // A report is a button press about a song heard: a few an hour is plenty, and keeps the file readable.
    // The owner's page: a bulk action sends one request per song, so it gets more; the token is too long to guess anyway.
    options.AddPolicy("admin", http => RateLimitPartition.GetFixedWindowLimiter(
        User(http), _ => new FixedWindowRateLimiterOptions { PermitLimit = 300, Window = TimeSpan.FromMinutes(1) }));
    options.AddPolicy("reports", http => RateLimitPartition.GetFixedWindowLimiter(
        User(http), _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromHours(1) }));

    static string User(HttpContext http)
    {
        var user = http.Request.Headers["CF-Connecting-IP"].FirstOrDefault() ?? http.Connection.RemoteIpAddress?.ToString() ?? "";
        // A home gets a whole IPv6 network, the first 64 bits: each of its countless addresses is the same user.
        return IPAddress.TryParse(user, out var address) && address is { AddressFamily: AddressFamily.InterNetworkV6, IsIPv4MappedToIPv6: false }
            ? Convert.ToHexString(address.GetAddressBytes(), 0, 8)
            : user;
    }
});

var app = builder.Build();
app.UseRateLimiter();

var data = Environment.GetEnvironmentVariable("LYRICS_DATA") ?? "/data";
var stats = new Stats(Path.Combine(data, "stats.json"));
_ = stats.SaveForeverAsync(app.Logger, app.Lifetime.ApplicationStopping);
app.Lifetime.ApplicationStopping.Register(stats.Save);
// Set below when admin.env names a Discord bot; a source that stops answering is messaged to the owner then.
DiscordBot? bot = null;
var sources = new LyricsSources(app.Logger)
{
    LookUpOriginalNames = true,
    Answered = (source, reached) =>
    {
        // Before and after in one step: two failures at the same moment must not both skip the third.
        var (before, after) = stats.Source(source, reached);
        var name = LyricsChoices.All.FirstOrDefault(c => c.Id == source).Label ?? source;
        // Once when it reaches three failures in a row, and once when it answers again after that.
        if (after == 3)
        {
            _ = bot?.TellAsync($"{name} has failed to answer 3 times in a row.");
        }
        else if (reached && before >= 3)
        {
            _ = bot?.TellAsync($"{name} answers again, after {before} failures in a row.");
        }
    },
    Picked = source => stats.Count(day => Stats.Add(day.Wins, source)),
};
var store = new LyricsStore(data, sources.FetchFromSourcesAsync, app.Logger, from => stats.Count(day => Stats.Add(day.Served, from)));
_ = store.PruneForeverAsync(app.Lifetime.ApplicationStopping);
var pinyin = Pinyin.Load(Path.Combine(AppContext.BaseDirectory, "pinyin.txt"));
var indic = Indic.Load(Path.Combine(AppContext.BaseDirectory, "indic.txt"));
// The romaji service next to this server in compose; without one, Japanese gets only the romaji its sources give.
var romajiAddress = Environment.GetEnvironmentVariable("ROMAJI_URL") is { Length: > 0 } romajiUrl ? new Uri(romajiUrl) : null;
var romaji = romajiAddress is null ? new Romaji(null) : Romaji.At(romajiAddress, app.Logger);
var reports = new Reports(Path.Combine(data, "reports.jsonl"));

// Reports in the owner's Discord messages, set in admin.env like the admin token; never logged.
if (Environment.GetEnvironmentVariable("DISCORD_BOT_TOKEN") is { Length: > 0 } botToken
    && Environment.GetEnvironmentVariable("DISCORD_OWNER_ID") is { } owner && DiscordBot.UserId().IsMatch(owner))
{
    bot = new DiscordBot(botToken, owner, reports, store, app.Logger);
    _ = bot.RunForeverAsync(app.Lifetime.ApplicationStopping);
}

app.MapGet("/health", () => "ok");

// The picked lines for a song, as the plugin saves them; 404 when no source has synced lyrics, 502 when none answered.
// No album: it changes what lrcmux answers but is not part of the saved song's key, so a wrong one sent on purpose would
// fill everyone's copy of the song with another album's lyrics.
app.MapGet("/v1/lyrics", async (HttpResponse response, string? title, string? artist, double? duration, string? choice, CancellationToken token) =>
{
    if (!Valid(title, artist, duration))
    {
        return Results.BadRequest();
    }

    var track = new Track(title!, artist!, "", TimeSpan.FromSeconds(duration ?? 0));
    stats.Count(day => day.Asked++);
    try
    {
        var (lines, complete) = await store.GetAsync(track, LyricsChoices.Read(choice), token);
        if (!complete)
        {
            // Picked while a source did not answer: the plugin shows it but does not save it.
            response.Headers.CacheControl = "no-store";
        }

        if (lines.Count == 0)
        {
            stats.Count(day => day.Missing++);
            return Results.NotFound();
        }

        // Pinyin reads only songs without kana, romaji only songs with them.
        return Results.Ok(await romaji.FillAsync(pinyin.Fill(indic.Fill(lines)), token));
    }
    catch (HttpRequestException)
    {
        stats.Count(day => day.Failed++);
        return Results.StatusCode(StatusCodes.Status502BadGateway);
    }
}).RequireRateLimiting("perUser");

// A song a user marked as having wrong lyrics, for the owner to fix in overrides.json; nothing changes until then.
app.MapPost("/v1/report", async (string? title, string? artist, double? duration, string? choice) =>
{
    if (!Valid(title, artist, duration))
    {
        return Results.BadRequest();
    }

    var report = new Report(DateTimeOffset.UtcNow, title!, artist!, duration, LyricsChoices.Read(choice));
    if (!await reports.AddAsync(report))
    {
        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }

    app.Logger.LogInformation("Wrong lyrics reported: {Artist} - {Title}", artist, title);
    if (bot is not null)
    {
        _ = bot.NotifyAsync(report);
    }

    return Results.NoContent();
}).RequireRateLimiting("reports");

// A long random token, or no admin page: a guessable one would let anyone change every user's lyrics.
if (Environment.GetEnvironmentVariable("ADMIN_TOKEN") is { Length: >= 32 } adminToken)
{
    // Signing in with the owner's Discord account too, when admin.env sets the Discord app's OAuth2 client.
    var discordLogin = Environment.GetEnvironmentVariable("DISCORD_CLIENT_ID") is { Length: > 0 } clientId
        && Environment.GetEnvironmentVariable("DISCORD_CLIENT_SECRET") is { Length: > 0 } clientSecret
        && Environment.GetEnvironmentVariable("DISCORD_OWNER_ID") is { } ownerId && DiscordBot.UserId().IsMatch(ownerId)
            ? new Admin.DiscordLogin(clientId, clientSecret, ownerId)
            : null;
    app.MapAdmin(adminToken, data, reports, store, sources, stats, romajiAddress, discordLogin);
}

app.Run();

static bool Valid(string? title, string? artist, double? duration) =>
    title is { Length: > 0 and <= 300 } && artist is { Length: > 0 and <= 300 } && duration is null or (>= 0 and <= 7200);
