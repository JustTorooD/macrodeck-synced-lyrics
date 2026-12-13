using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using LyricsServer;
using NUnit.Framework;
using SpotifyLyrics;

/// <summary>
/// The real server on a free port with an empty data folder. Only fixed and saved songs are asked for, so no test
/// reaches a lyrics source.
/// </summary>
[TestFixture]
public sealed class ServerTests
{
    private const string Token = "0123456789abcdef0123456789abcdef";
    private static readonly string Data = Directory.CreateTempSubdirectory("lyrics-server-").FullName;
    private static HttpClient _http = null!;
    private static int _users;

    [OneTimeSetUp]
    public async Task Start()
    {
        using (var free = new TcpListener(IPAddress.Loopback, 0))
        {
            free.Start();
            _http = new HttpClient(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false })
            {
                BaseAddress = new Uri($"http://127.0.0.1:{((IPEndPoint)free.LocalEndpoint).Port}"),
            };
        }

        Environment.SetEnvironmentVariable("LYRICS_DATA", Data);
        Environment.SetEnvironmentVariable("ADMIN_TOKEN", Token);
        Environment.SetEnvironmentVariable("ASPNETCORE_URLS", _http.BaseAddress!.ToString());
        // A developer's own bot or romaji service must not be used by a test.
        foreach (var name in new[] { "DISCORD_BOT_TOKEN", "DISCORD_OWNER_ID", "DISCORD_CLIENT_ID", "DISCORD_CLIENT_SECRET", "ROMAJI_URL" })
        {
            Environment.SetEnvironmentVariable(name, null);
        }

        // Runs until the test process ends.
        Exception? failed = null;
        new Thread(() =>
        {
            try
            {
                typeof(Admin).Assembly.EntryPoint!.Invoke(null, [Array.Empty<string>()]);
            }
            catch (Exception ex)
            {
                failed = ex;
            }
        }) { IsBackground = true }.Start();
        for (var tries = 0; ; tries++)
        {
            try
            {
                if (await _http.GetStringAsync("/health") == "ok")
                {
                    return;
                }
            }
            catch (HttpRequestException) when (tries < 100 && failed is null)
            {
                await Task.Delay(100);
            }
        }
    }

    [OneTimeTearDown]
    public void Stop()
    {
        _http.Dispose();
        Directory.Delete(Data, recursive: true);
    }

    // A user of their own for each call without one, so one test's requests never use up another's limit.
    private static async Task<HttpResponseMessage> Send(HttpMethod method, string path, object? body = null, string? bearer = null, string? cookie = null, string? user = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add("CF-Connecting-IP", user ?? "user " + Interlocked.Increment(ref _users));
        if (bearer is not null)
        {
            request.Headers.Add("Authorization", "Bearer " + bearer);
        }

        if (cookie is not null)
        {
            request.Headers.Add("Cookie", cookie);
        }

        request.Content = body is null ? null : JsonContent.Create(body);
        return await _http.SendAsync(request);
    }

    private static async Task<HttpStatusCode> Post(string path, object body)
    {
        using var response = await Send(HttpMethod.Post, "/admin/api/" + path, body, Token);
        return response.StatusCode;
    }

    private static async Task<JsonElement> Get(string path)
    {
        using var response = await Send(HttpMethod.Get, "/admin/api/" + path, bearer: Token);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), path);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static object Song(string title, string? choice = null) => new { title, artist = "Artist", duration = 100, choice };

    private static object Fix(string title, string text) => new { songs = new[] { Song(title) }, lyrics = "[00:01.00]" + text };

    private static async Task<string> Served(string title)
    {
        using var response = await Send(HttpMethod.Get, $"/v1/lyrics?title={Uri.EscapeDataString(title)}&artist=Artist&duration=100");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), title);
        return await response.Content.ReadAsStringAsync();
    }

    private static async Task<string[]> FixedTitles() =>
        [.. (await Get("state")).GetProperty("fixes").EnumerateArray().SelectMany(f => f.GetProperty("songs").EnumerateArray()).Select(s => s.GetProperty("title").GetString()!)];

    [Test]
    public async Task Every_admin_request_needs_the_token_or_a_session()
    {
        foreach (var (method, path) in new[]
        {
            (HttpMethod.Get, "state"), (HttpMethod.Get, "saved"), (HttpMethod.Get, "history"), (HttpMethod.Get, "spotify"),
            (HttpMethod.Post, "session"), (HttpMethod.Post, "signout"), (HttpMethod.Post, "forget"), (HttpMethod.Post, "dismiss"),
            (HttpMethod.Post, "restore"), (HttpMethod.Post, "lookup"), (HttpMethod.Post, "check"), (HttpMethod.Post, "shift"),
            (HttpMethod.Post, "fix"), (HttpMethod.Post, "lyrics"), (HttpMethod.Post, "unfix"), (HttpMethod.Post, "undo"),
        })
        {
            foreach (var (bearer, cookie) in new (string?, string?)[] { (null, null), ("wrong", null), (null, "admin_session=" + new string('A', 64)), (null, "admin_session=" + Token) })
            {
                // "unfix" takes a list; the others an object.
                using var response = await Send(method, "/admin/api/" + path, method == HttpMethod.Get ? null : path == "unfix" ? new[] { Song("x") } : Song("x"), bearer, cookie);
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), $"{path}, token {bearer}, cookie {cookie}");
            }
        }
    }

    [Test]
    public async Task A_session_lasts_until_sign_out_and_cannot_make_another()
    {
        using var signedIn = await Send(HttpMethod.Post, "/admin/api/session", new { }, Token);
        var set = signedIn.Headers.GetValues("Set-Cookie").Single();
        foreach (var part in new[] { "httponly", "secure", "samesite=strict", "path=/admin", "max-age=2592000" })
        {
            Assert.That(set, Does.Contain(part).IgnoreCase);
        }

        var cookie = set.Split(';')[0];
        using var state = await Send(HttpMethod.Get, "/admin/api/state", cookie: cookie);
        Assert.That(state.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        using var another = await Send(HttpMethod.Post, "/admin/api/session", new { }, cookie: cookie);
        Assert.That(another.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(another.Headers.Contains("Set-Cookie"), Is.False);
        using var signedOut = await Send(HttpMethod.Post, "/admin/api/signout", new { }, cookie: cookie);
        Assert.That(signedOut.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        using var after = await Send(HttpMethod.Get, "/admin/api/state", cookie: cookie);
        Assert.That(after.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task A_fix_is_served_and_can_be_undone_restored_and_removed()
    {
        Assert.That(await Post("fix", Fix("First", "first words")), Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That(await Served("First"), Does.Contain("first words"));
        Assert.That(await Post("fix", Fix("Second", "second words")), Is.EqualTo(HttpStatusCode.NoContent));
        var beforeSecond = (await Get("history"))[0];
        Assert.That(beforeSecond.GetProperty("change").GetString(), Is.EqualTo("Fixed Second"));

        // Undo takes back the last change only, and undoing again brings it back.
        Assert.That(await Post("undo", new { }), Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That(await FixedTitles(), Does.Contain("First").And.Not.Contain("Second"));
        Assert.That(await Post("undo", new { }), Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That(await FixedTitles(), Does.Contain("First").And.Contain("Second"));

        Assert.That(await Post("restore", new { id = beforeSecond.GetProperty("id").GetString() }), Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That(await FixedTitles(), Does.Contain("First").And.Not.Contain("Second"));
        Assert.That(await Post("unfix", new[] { Song("First") }), Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That(await FixedTitles(), Does.Not.Contain("First"));
    }

    [Test]
    public async Task A_refused_change_leaves_the_fixes_and_history_alone()
    {
        await Post("fix", Fix("Kept", "kept words"));
        var changes = (await Get("history")).GetArrayLength();
        Assert.That(await Post("fix", new { songs = new[] { Song("Kept") }, lyrics = "no times here" }), Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await Post("fix", new { songs = Array.Empty<object>(), lyrics = "[00:01.00]x" }), Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await Post("fix", new { songs = new[] { Song("Kept") }, source = "nobody" }), Is.EqualTo(HttpStatusCode.BadRequest));
        foreach (var id in new[] { "../overrides", "123", "" })
        {
            Assert.That(await Post("restore", new { id }), Is.EqualTo(HttpStatusCode.NotFound), id);
        }

        File.WriteAllText(Path.Combine(Data, "history", "1.json"), "{broken");
        Assert.That(await Post("restore", new { id = "1" }), Is.EqualTo(HttpStatusCode.Conflict));
        File.Delete(Path.Combine(Data, "history", "1.json"));
        Assert.That((await Get("history")).GetArrayLength(), Is.EqualTo(changes));
        Assert.That(await Served("Kept"), Does.Contain("kept words"));
    }

    [Test]
    public async Task Only_the_last_thirty_changes_are_kept()
    {
        for (var i = 0; i < 32; i++)
        {
            await Post("fix", Fix("Changed", "version " + i));
        }

        Assert.That((await Get("history")).GetArrayLength(), Is.EqualTo(30));
        Assert.That(await Served("Changed"), Does.Contain("version 31"));
    }

    [Test]
    public async Task Forgetting_a_song_forgets_every_choice_and_no_other_song()
    {
        var custom = LyricsChoices.Read("priority:netease,lrclib");
        Assert.That(custom, Does.StartWith("priority:"));
        var store = new LyricsStore(Data, (_, _, _) => Task.FromResult((Lyrics.Parse("[00:01.00]saved words"), true)), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        static Track Saved(string title) => new(title, "Artist", "", TimeSpan.FromSeconds(100));
        foreach (var (title, choice) in new[] { ("Forgotten", LyricsChoices.Auto), ("Forgotten", custom), ("Remembered", LyricsChoices.Auto) })
        {
            await store.GetAsync(Saved(title), choice, CancellationToken.None);
            Assert.That(store.SavedAt(Saved(title), choice), Is.Not.Null);
        }

        Assert.That(await Post("forget", Song("Forgotten")), Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That(store.SavedAt(Saved("Forgotten"), LyricsChoices.Auto), Is.Null);
        Assert.That(store.SavedAt(Saved("Forgotten"), custom), Is.Null);
        Assert.That(await Served("Remembered"), Does.Contain("saved words"));
    }

    [Test]
    public async Task Saved_songs_come_in_pages_of_twenty()
    {
        await Post("fix", new { songs = Enumerable.Range(1, 25).Select(i => Song("Paged " + i)), lyrics = "[00:01.00]x" });
        var first = await Get("saved?q=paged");
        var second = await Get("saved?q=paged&page=2");
        Assert.That((first.GetProperty("total").GetInt32(), first.GetProperty("songs").GetArrayLength(), second.GetProperty("songs").GetArrayLength()), Is.EqualTo((25, 20, 5)));
        Assert.That(first.GetProperty("songs").EnumerateArray().Concat(second.GetProperty("songs").EnumerateArray()).Select(s => s.GetProperty("title").GetString()), Is.Unique);
    }

    [Test]
    public async Task A_report_shows_until_the_song_is_fixed()
    {
        using var reported = await Send(HttpMethod.Post, "/v1/report?title=Wrong&artist=Artist&duration=100");
        Assert.That(reported.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That(await Reported(), Does.Contain("Wrong"));
        await Post("fix", Fix("Wrong", "right words"));
        Assert.That(await Reported(), Does.Not.Contain("Wrong"));

        static async Task<string[]> Reported() =>
            [.. (await Get("state")).GetProperty("reports").EnumerateArray().Select(r => r.GetProperty("title").GetString()!)];
    }

    [Test]
    public async Task A_user_is_limited_and_the_admin_page_has_room_for_bulk_actions()
    {
        await Post("fix", Fix("Limited", "limited words"));
        Assert.That(await Codes(31, HttpMethod.Get, "/v1/lyrics?title=Limited&artist=Artist&duration=100", null), Is.EqualTo((30, 1)));
        Assert.That(await Codes(11, HttpMethod.Post, "/v1/report?title=Flood&artist=Artist&duration=100", null), Is.EqualTo((10, 1)));
        Assert.That(await Codes(100, HttpMethod.Get, "/admin/api/history", Token), Is.EqualTo((100, 0)));

        // How many of one user's requests were answered, and how many were one too many. A user's minute starts with
        // their first request, and these take well under one.
        static async Task<(int Answered, int Limited)> Codes(int requests, HttpMethod method, string path, string? bearer)
        {
            var codes = new List<HttpStatusCode>();
            var user = "limited " + path;
            for (var i = 0; i < requests; i++)
            {
                using var response = await Send(method, path, bearer: bearer, user: user);
                codes.Add(response.StatusCode);
            }

            return (codes.Count(c => (int)c < 300), codes.Count(c => c == HttpStatusCode.TooManyRequests));
        }
    }

    [Test]
    public async Task One_ipv6_network_is_one_user()
    {
        await Post("fix", Fix("Network", "network words"));
        Assert.That(await Limited(i => $"2001:db8:1:2::{i:x}"), Is.EqualTo(1));
        Assert.That(await Limited(i => $"2001:db8:1:{i + 16:x}::1"), Is.Zero);
        Assert.That(await Limited(i => $"192.0.2.{i}"), Is.Zero);

        static async Task<int> Limited(Func<int, string> user)
        {
            var limited = 0;
            for (var i = 0; i < 31; i++)
            {
                using var response = await Send(HttpMethod.Get, "/v1/lyrics?title=Network&artist=Artist&duration=100", user: user(i));
                limited += response.StatusCode == HttpStatusCode.TooManyRequests ? 1 : 0;
            }

            return limited;
        }
    }

    [Test]
    public async Task Lookups_are_limited_for_all_users_and_the_oldest_saved_songs_go()
    {
        var folder = Directory.CreateTempSubdirectory("lyrics-limits-").FullName;
        var asked = 0;
        var store = new LyricsStore(folder, (_, _, _) =>
        {
            asked++;
            return Task.FromResult((Lyrics.Parse("[00:01.00]words"), true));
        }, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, maxFetches: 3, maxSaved: 2);
        static Track Song(int i) => new("Song " + i, "Artist", "", TimeSpan.FromSeconds(100));
        for (var i = 1; i <= 3; i++)
        {
            await store.GetAsync(Song(i), LyricsChoices.Auto, CancellationToken.None);
            File.SetLastWriteTimeUtc(Path.Combine(folder, "cache", LyricsCache.KeyFor(Song(i), LyricsChoices.Auto) + ".json"), DateTime.UtcNow.AddMinutes(i - 10));
        }

        Assert.ThrowsAsync<HttpRequestException>(() => store.GetAsync(Song(4), LyricsChoices.Auto, CancellationToken.None));
        // A saved song needs no lookup.
        await store.GetAsync(Song(1), LyricsChoices.Auto, CancellationToken.None);
        Assert.That(asked, Is.EqualTo(3));

        store.Prune();
        Assert.That(store.Search("").Select(s => s.Title), Is.EquivalentTo(new[] { "Song 2", "Song 3" }));
        Directory.Delete(folder, recursive: true);
    }

    [Test]
    public async Task Bad_song_requests_are_refused()
    {
        foreach (var query in new[] { "", "title=a", "title=a&artist=", "title=a&artist=b&duration=-1", "title=a&artist=b&duration=7201", "title=" + new string('a', 301) + "&artist=b" })
        {
            using var response = await Send(HttpMethod.Get, "/v1/lyrics?" + query);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), query);
        }
    }

    // Many songs can fail at the same moment: exactly one of them must see the third failure, which sends the alert.
    [Test]
    public void The_third_failure_in_a_row_is_seen_once()
    {
        for (var round = 0; round < 200; round++)
        {
            var stats = new Stats(Path.Combine(Data, "no-stats.json"));
            var third = 0;
            Parallel.For(0, 16, new ParallelOptions { MaxDegreeOfParallelism = 16 }, _ =>
            {
                if (stats.Source("lrclib", reached: false).After == 3)
                {
                    Interlocked.Increment(ref third);
                }
            });
            Assert.That(third, Is.EqualTo(1));
            Assert.That(stats.Source("lrclib", reached: true), Is.EqualTo((16, 0)));
        }
    }
    // Messages outlive a restart of the server: an old button must not act on a new report. And a song dismissed on the
    // admin page and reported again is messaged again, while one still waiting is not.
    [Test]
    public async Task The_bot_never_reuses_a_button_and_messages_a_song_reported_again()
    {
        var folder = Directory.CreateDirectory(Path.Combine(Data, "bot")).FullName;
        var reports = new Reports(Path.Combine(folder, "reports.jsonl"));
        var log = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        var store = new LyricsStore(folder, (_, _, _) => throw new InvalidOperationException("no source is asked"), log);
        var discord = new Discord();

        var bot = new DiscordBot("token", "12345678901234567", reports, store, log, discord);
        await ReportAsync("First");
        await ReportAsync("First");
        Assert.That(discord.Buttons, Has.Count.EqualTo(1), "still waiting");
        await reports.DismissAsync("First", "Artist", 100);
        await ReportAsync("First");
        Assert.That(discord.Buttons, Has.Count.EqualTo(2), "reported again after it was dismissed");

        // Numbers start from the clock, in seconds.
        await Task.Delay(2100);
        bot = new DiscordBot("token", "12345678901234567", reports, store, log, discord);
        await ReportAsync("Second");
        Assert.That(discord.Buttons, Has.Count.EqualTo(3));
        Assert.That(discord.Buttons, Is.Unique);

        async Task ReportAsync(string title)
        {
            var report = new Report(DateTimeOffset.UtcNow, title, "Artist", 100, "auto");
            await reports.AddAsync(report);
            await bot.NotifyAsync(report);
        }
    }

    // Takes the bot's messages in Discord's place and keeps each one's Dismiss button.
    private sealed class Discord : HttpMessageHandler
    {
        public List<string> Buttons { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
            if (body.TryGetProperty("components", out var rows))
            {
                Buttons.Add(rows[0].GetProperty("components")[0].GetProperty("custom_id").GetString()!);
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { id = "1" }) };
        }
    }
}
