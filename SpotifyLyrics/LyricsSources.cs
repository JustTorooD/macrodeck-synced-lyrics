using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace SpotifyLyrics;

public sealed record Track(string Title, string Artist, string Album, TimeSpan Duration);

/// <summary>Where lyrics come from: every source compared, first available in priority order, or one source only.</summary>
public static class LyricsChoices
{
    public const string Auto = "auto";
    public const string Priority = "priority";
    public const string Lrclib = "lrclib";
    public const string Unison = "unison";
    public const string LrcRed = "lrcred";
    public const string Netease = "netease";

    // lrcmux's own source ids.
    public static readonly string[] Lrcmux = ["deezer", "kugou", "ytmusic"];

    public static readonly (string Id, string Label)[] All =
    [
        (Auto, "Automatic: compare every source"),
        (Priority, "Priority order: first available source"),
        ("deezer", "Deezer"),
        ("ytmusic", "YouTube Music"),
        (LrcRed, "lrc.red"),
        (Unison, "Unison"),
        (Lrclib, "LRCLIB"),
        (Netease, "NetEase Cloud Music"),
        ("kugou", "KuGou"),
    ];

    public static string Read(string? id) => All.Any(c => c.Id == id) ? id! : Auto;

    public static readonly string[] DefaultPriority = [Lrclib, LrcRed, "deezer", "ytmusic", Unison, Netease, "kugou"];
    public static readonly string[] ProviderIds = [.. All.Where(c => c.Id != Auto && c.Id != Priority).Select(c => c.Id)];

    public static string? ReadPriority(IEnumerable<string?>? ids)
    {
        if (ids is null) return null;
        var selected = ids.Where(id => id is not null && ProviderIds.Contains(id, StringComparer.Ordinal)).Select(id => id!).Distinct(StringComparer.Ordinal).ToList();
        if (selected.Count == 0) return null;
        selected.AddRange(DefaultPriority.Where(id => !selected.Contains(id, StringComparer.Ordinal)));
        return string.Join(",", selected);
    }
}

/// <summary>Asks lrcmux (one request per source it searches) and lrclib, and checks each answer is this song.</summary>
public sealed partial class LyricsSources(ILogger logger) : IDisposable
{
    private readonly HttpClient _http = new()
    {
        Timeout = TimeSpan.FromSeconds(10),
        // Far above any lyrics answer: one broken or hostile source must not run the server's 256 MB out.
        MaxResponseContentBufferSize = 4 * 1024 * 1024,
        // lrcmux asks every client to name itself.
        DefaultRequestHeaders = { { "User-Agent", "SpotifyLyricsForMacroDeck" } },
    };

    // The lyrics server runs this same comparison: one fetch serves every user, and a song fixed there is fixed for all.
    // Longer than the sources can take, two requests of 10 s each, since on a song nobody has played yet the server asks
    // them itself: giving up sooner would ask every source twice.
    private readonly HttpClient _server = new()
    {
        Timeout = TimeSpan.FromSeconds(25),
        MaxResponseContentBufferSize = 2 * 1024 * 1024,
        DefaultRequestHeaders = { { "User-Agent", "SpotifyLyricsForMacroDeck" } },
    };

    /// <summary>The plugin's own lyrics server.</summary>
    public static readonly Uri DefaultServer = new("https://lyrics.solotoro.dev/");

    /// <summary>Where picked lyrics are kept between plays; null until the plugin's storage is known.</summary>
    public LyricsCache? Cache { get; set; }

    /// <summary>The lyrics server to ask before the sources, or null to ask the sources only.</summary>
    public Uri? Server { get; init; }

    /// <summary>
    /// Whether to ask MusicBrainz for a song's names in their original script when NetEase or lrclib has nothing under
    /// the player's. Only the lyrics server does: MusicBrainz allows one request a second for each address.
    /// </summary>
    public bool LookUpOriginalNames { get; init; }

    /// <summary>Told each time a source answers (true) or cannot be reached (false); the server's admin page shows it.</summary>
    public Action<string, bool>? Answered { get; init; }

    /// <summary>Told which source each pick from the sources came from.</summary>
    public Action<string>? Picked { get; init; }

    private readonly SemaphoreSlim _musicBrainz = new(1, 1);

    /// <summary>
    /// The song under its artist's name in its own script, and its title too when one of that artist's recordings is
    /// clearly the one at this length: "Lemon" by 米津玄師 for Kenshi Yonezu. Null when MusicBrainz knows no other
    /// names; throws when it is busy or fails.
    /// </summary>
    private async Task<Track?> OriginalNamesAsync(Track track, CancellationToken token)
    {
            var artist = ArtistSeparator().Split(track.Artist)[0].Trim();
            using var artists = await MusicBrainzAsync($"artist?limit=1&query={Uri.EscapeDataString(Phrase(artist))}", token);
            if (artists.RootElement.GetProperty("artists").EnumerateArray().FirstOrDefault() is not { ValueKind: JsonValueKind.Object } found
                || found.GetProperty("score").GetInt32() < 100
                || found.GetProperty("name").GetString() is not { Length: > 0 } name)
            {
                return null;
            }

            var title = track.Title;
            var ms = Math.Round(track.Duration.TotalMilliseconds);
            if (ms > 0)
            {
                var query = FormattableString.Invariant($"arid:{found.GetProperty("id").GetString()} AND dur:[{ms - 2000} TO {ms + 2000}]");
                using var recordings = await MusicBrainzAsync($"recording?limit=25&query={Uri.EscapeDataString(query)}", token);
                title = Lyrics.OriginalTitle(title, recordings.RootElement.GetProperty("recordings").EnumerateArray()
                    .Where(r => r.TryGetProperty("length", out var length) && length.ValueKind == JsonValueKind.Number)
                    .Select(r => (r.GetProperty("title").GetString() ?? "", Math.Abs(r.GetProperty("length").GetDouble() - ms))));
            }

            return name == artist && title == track.Title ? null : track with { Title = title, Artist = name };

        static string Phrase(string text) => "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    }

    // One request at a time, each a second after the last. A song that waits more than 2 s does without, so the server
    // answers within its time limit however many songs are waiting.
    private async Task<JsonDocument> MusicBrainzAsync(string path, CancellationToken token)
    {
        if (!await _musicBrainz.WaitAsync(TimeSpan.FromSeconds(2), token))
        {
            throw new TimeoutException("MusicBrainz is busy with other songs.");
        }

        try
        {
            // It answers "busy" now and then; one more try after a pause, then this song does without.
            for (var attempt = 0; ; attempt++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, $"https://musicbrainz.org/ws/2/{path}&fmt=json");
                // MusicBrainz asks every client to name itself and a way to reach its maker.
                request.Headers.Add("User-Agent", "SpotifyLyricsForMacroDeck/1.2 ( https://lyrics.solotoro.dev )");
                using var response = await _http.SendAsync(request, token);
                if (response.StatusCode == HttpStatusCode.ServiceUnavailable && attempt == 0)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1.5), token);
                    continue;
                }

                response.EnsureSuccessStatusCode();
                return JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
            }
        }
        finally
        {
            _ = Task.Delay(TimeSpan.FromSeconds(1.1), CancellationToken.None).ContinueWith(_ => _musicBrainz.Release(), TaskScheduler.Default);
        }
    }

    [System.Text.RegularExpressions.GeneratedRegex(@",|&|\s(feat\.?|ft\.?|x)\s", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex ArtistSeparator();

    /// <summary>
    /// Lyrics from the chosen source, the first available in priority order, or the version most sources agree on. Empty when no source has synced lyrics;
    /// throws when every source failed to answer, so the caller can try again later.
    /// </summary>
    public async Task<IReadOnlyList<LyricLine>> FetchAsync(Track track, string choice, CancellationToken token, string? providerPriority = null)
    {
        providerPriority = choice == LyricsChoices.Priority
            ? LyricsChoices.ReadPriority(providerPriority?.Split(',')) ?? string.Join(",", LyricsChoices.DefaultPriority)
            : choice == LyricsChoices.Auto ? LyricsChoices.ReadPriority(providerPriority?.Split(',')) : null;
        var cache = Cache;
        if (cache is not null && await TryCacheAsync(() => cache.ReadAsync(track, choice, DateTimeOffset.Now, token, providerPriority)) is { Count: > 0 } saved)
        {
            return saved;
        }

        var (lines, complete) = await FetchFromServerAsync(track, choice, token, providerPriority) ?? await FetchFromSourcesAsync(track, choice, providerPriority, token);
        // "No synced lyrics" is not kept: a source may add them later. Nor is a pick made while a source did not answer.
        if (cache is not null && lines.Count > 0 && complete)
        {
            await TryCacheAsync(async () =>
            {
                await cache.WriteAsync(track, choice, lines, DateTimeOffset.Now, token, providerPriority);
                return lines;
            });
        }

        return lines;
    }

    // A storage problem must never cost the lyrics: it is logged and the sources are used instead.
    private async Task<IReadOnlyList<LyricLine>?> TryCacheAsync(Func<Task<IReadOnlyList<LyricLine>?>> use)
    {
        try
        {
            return await use();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogInformation(ex, "Saved lyrics could not be used");
            return null;
        }
    }

    /// <summary>
    /// The server's lines, empty when it found none, or null when it did not answer, so the sources are asked. Not
    /// complete when the server picked them while a source did not answer.
    /// </summary>
    private async Task<(IReadOnlyList<LyricLine> Lines, bool Complete)?> FetchFromServerAsync(Track track, string choice, CancellationToken token, string? providerPriority)
    {
        if (Server is null)
        {
            return null;
        }

        try
        {
            using var response = await _server.GetAsync(ServerUri(Server, "v1/lyrics", track, choice, providerPriority), token);
            if (choice == LyricsChoices.Priority && (!response.Headers.TryGetValues("X-Lyrics-Choice", out var serverChoice) || serverChoice.SingleOrDefault() != choice))
            {
                return null;
            }

            if (providerPriority is not null && (!response.Headers.TryGetValues("X-Lyrics-Priority", out var applied) || applied.SingleOrDefault() != providerPriority))
            {
                return null;
            }

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return ([], true);
            }

            response.EnsureSuccessStatusCode();
            return JsonSerializer.Deserialize<List<LyricLine>>(await response.Content.ReadAsStringAsync(token), JsonSerializerOptions.Web) is { } lines
                && lines.All(l => l?.Text is { Main: not null, AdLib: not null, Reading: not null } text
                    && text.Words?.All(w => w?.Text is { Length: > 0 }) != false && text.AdLibWords?.All(w => w?.Text is { Length: > 0 }) != false)
                    ? ([.. lines.OrderBy(l => l.Time)], response.Headers.CacheControl?.NoStore != true)
                    : null;
        }
        // Any failure: the server is a shortcut, and the sources still answer without it.
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        {
            logger.LogInformation(ex, "The lyrics server did not answer; asking the sources");
            return null;
        }
    }

    /// <summary>
    /// Tells the lyrics server this song's lyrics are wrong, so they can be fixed for everyone, and forgets the saved
    /// ones so a fix shows the next time it plays. Throws when the server does not take the report.
    /// </summary>
    public async Task ReportAsync(Track track, string choice, CancellationToken token, string? providerPriority = null)
    {
        providerPriority = choice == LyricsChoices.Priority
            ? LyricsChoices.ReadPriority(providerPriority?.Split(',')) ?? string.Join(",", LyricsChoices.DefaultPriority)
            : choice == LyricsChoices.Auto ? LyricsChoices.ReadPriority(providerPriority?.Split(',')) : null;
        using var response = await _server.PostAsync(ServerUri(Server ?? DefaultServer, "v1/report", track, choice, providerPriority), null, token);
        response.EnsureSuccessStatusCode();
        if (Cache is { } cache)
        {
            await TryCacheAsync(async () =>
            {
                await cache.ForgetAsync(track, choice, token, providerPriority);
                return null;
            });
        }
    }

    private static Uri ServerUri(Uri server, string path, Track track, string choice, string? providerPriority = null) => new(server, FormattableString.Invariant(
        $"{path}?title={Uri.EscapeDataString(track.Title)}&artist={Uri.EscapeDataString(track.Artist)}&duration={track.Duration.TotalSeconds:0.###}&choice={Uri.EscapeDataString(choice)}{(providerPriority is null ? "" : "&priority=" + Uri.EscapeDataString(providerPriority))}"));

    /// <summary>
    /// The sources' pick, as <see cref="FetchAsync"/> without the saved lyrics and the server. Not complete when a source
    /// did not answer: one blocked or down for a while must not decide what is saved for a month.
    /// </summary>
    public Task<(IReadOnlyList<LyricLine> Lines, bool Complete)> FetchFromSourcesAsync(Track track, string choice, CancellationToken token) => FetchFromSourcesAsync(track, choice, null, token);

    public async Task<(IReadOnlyList<LyricLine> Lines, bool Complete)> FetchFromSourcesAsync(Track track, string choice, string? providerPriority, CancellationToken token)
    {
        providerPriority = choice == LyricsChoices.Priority
            ? LyricsChoices.ReadPriority(providerPriority?.Split(',')) ?? string.Join(",", LyricsChoices.DefaultPriority)
            : choice == LyricsChoices.Auto ? LyricsChoices.ReadPriority(providerPriority?.Split(',')) : null;
        string[] wanted = choice is LyricsChoices.Auto or LyricsChoices.Priority
            ? [.. LyricsChoices.Lrcmux, LyricsChoices.Lrclib, LyricsChoices.Unison, LyricsChoices.LrcRed, LyricsChoices.Netease]
            : [choice];
        var reference = choice == LyricsChoices.Auto ? FetchOriginalAsync(track, token) : Task.FromResult<IReadOnlyList<LyricLine>>([]);
        var answers = await Task.WhenAll(wanted.Select(source => TryFetchAsync(source, track, token)));
        var complete = answers.All(a => a is not null);

        // Sources that list a song only under its original script, as NetEase lists "Lemon" under 米津玄師 and not
        // Kenshi Yonezu, are asked again under those names.
        string[] byName = [LyricsChoices.Netease, LyricsChoices.Lrclib];
        Track? original = null;
        if (LookUpOriginalNames && answers.Any(a => a is { Lines.Count: 0 } && byName.Contains(a.Source)))
        {
            try
            {
                original = await OriginalNamesAsync(track, token);
            }
            // As a source that did not answer: the pick is shown but not saved, so the song is looked up again.
            catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
            {
                logger.LogInformation(ex, "MusicBrainz did not answer");
                complete = false;
            }
        }

        if (original is not null)
        {
            answers = await Task.WhenAll(answers.Select(async a => a is { Lines.Count: 0 } && byName.Contains(a.Source)
                ? await TryFetchAsync(a.Source, original, token) ?? a
                : a));
        }

        var candidates = answers.OfType<LyricsCandidate>().ToList();
        if (candidates.Count == 0)
        {
            throw new HttpRequestException("No lyrics source could be reached.");
        }

        var picked = choice == LyricsChoices.Priority
            ? Lyrics.PickFirstAvailable(candidates, providerPriority!.Split(','))
            : Lyrics.Pick(candidates, await reference, providerPriority?.Split(','));
        if (picked is not null)
        {
            Picked?.Invoke(picked.Source);
        }

        if (picked is null || !picked.Lines.Any(l => l.Text.Words is not null) || picked.Lines.Any(l => l.Text.AdLib.Length > 0))
        {
            return (Lyrics.BorrowReadings(picked?.Lines ?? [], candidates.Select(c => c.Lines)), complete);
        }

        // Word-timed lyrics with no ad-lib at all may have them as lines of their own: other sources mark them.
        var helpers = choice is LyricsChoices.Auto or LyricsChoices.Priority
            ? candidates
            : [.. (await Task.WhenAll(new[] { "ytmusic", "deezer", LyricsChoices.Lrclib }.Where(s => s != choice).Select(s => TryFetchAsync(s, track, token)))).OfType<LyricsCandidate>()];
        var lines = Lyrics.BorrowAdLibs(picked.Lines, helpers
            .Where(c => c != picked && (Lyrics.Agree(c.Lines, picked.Lines) || Lyrics.Agree(picked.Lines, c.Lines)))
            .Select(c => c.Lines));
        return (Lyrics.BorrowReadings(lines, candidates.Select(c => c.Lines)), complete);
    }

    /// <summary>
    /// For a remix, live take or other version, the original song's most uploaded lyrics on lrclib, only to check
    /// which version's words belong to this song. Empty for an original, or when lrclib has nothing or fails.
    /// </summary>
    private async Task<IReadOnlyList<LyricLine>> FetchOriginalAsync(Track track, CancellationToken token)
    {
        var original = Lyrics.BaseTitle(track.Title);
        if (original == track.Title)
        {
            return [];
        }

        try
        {
            var query = $"track_name={Uri.EscapeDataString(original)}&artist_name={Uri.EscapeDataString(track.Artist)}";
            using var search = await _http.GetAsync($"https://lrclib.net/api/search?{query}", token);
            search.EnsureSuccessStatusCode();
            using var results = JsonDocument.Parse(await search.Content.ReadAsStringAsync(token));
            return results.RootElement.EnumerateArray().Select(ReadUpload).OfType<LyricsUpload>()
                .Where(u => Lyrics.SameSong(u, original, track.Artist))
                .GroupBy(u => u.Synced)
                .OrderByDescending(g => g.Count())
                .Select(g => Lyrics.Parse(g.Key))
                .FirstOrDefault() ?? [];
        }
        // Any failure, as in TryFetchAsync: a broken upload of the original must not cost this song its lyrics.
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        {
            logger.LogInformation(ex, "Could not load the original song's lyrics to compare with");
            return [];
        }
    }

    /// <summary>The source's lyrics, an empty candidate when it has none, or null when it could not be reached.</summary>
    public async Task<LyricsCandidate?> TryFetchAsync(string source, Track track, CancellationToken token)
    {
        try
        {
            var candidate = source == LyricsChoices.Lrclib
                ? await FetchLrclibAsync(track, token)
                : new LyricsCandidate(source, source switch
                {
                    LyricsChoices.Unison => await FetchUnisonAsync(track, token),
                    LyricsChoices.LrcRed => await FetchLrcRedAsync(track, token),
                    LyricsChoices.Netease => await FetchNeteaseAsync(track, token),
                    _ => await FetchLrcmuxAsync(source, track, token),
                });
            Answered?.Invoke(source, true);
            return candidate;
        }
        // Any failure, not only network and JSON ones: lyrics that are not valid XML or an LRC time too large to read
        // must cost this source only, or the whole fetch fails and the song never gets lyrics.
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        {
            logger.LogInformation(ex, "Lyrics source {Source} did not answer", source);
            Answered?.Invoke(source, false);
            return null;
        }
    }

    /// <summary>
    /// One of lrcmux's sources. It can answer with another song, so the result must be this song at this length,
    /// from the source asked for, with timed lines.
    /// </summary>
    private async Task<IReadOnlyList<LyricLine>> FetchLrcmuxAsync(string source, Track track, CancellationToken token)
    {
        var seconds = Math.Round(track.Duration.TotalSeconds);
        var url = $"https://api.lrcmux.dev/get?title={Uri.EscapeDataString(track.Title)}&artist={Uri.EscapeDataString(track.Artist)}"
            + (track.Album.Length > 0 ? $"&album={Uri.EscapeDataString(track.Album)}" : "")
            + (seconds > 0 ? $"&duration={seconds}" : "")
            + $"&sources={source}";
        using var response = await _http.GetAsync(url, token);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return [];
        }

        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        var root = json.RootElement;
        var meta = root.GetProperty("meta");
        var found = root.GetProperty("track");
        var upload = new LyricsUpload(found.GetProperty("title").GetString() ?? "", found.GetProperty("artist").GetString() ?? "", found.GetProperty("duration").GetDouble(), "");
        if (meta.GetProperty("level").GetString() is not ("line" or "word")
            || (meta.TryGetProperty("source", out var by) && by.GetProperty("id").GetString() != source)
            || !Lyrics.SameSong(upload, track.Title, track.Artist)
            || (seconds > 0 && Math.Abs(upload.Duration - seconds) > 3)
            || root.GetProperty("lines").ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return Lyrics.FromLines(root.GetProperty("lines").EnumerateArray()
            .Where(l => l.TryGetProperty("start", out var start) && start.ValueKind == JsonValueKind.Number)
            .Select(l => (
                l.GetProperty("start").GetInt64() / 1000.0,
                l.GetProperty("text").GetString() ?? "",
                l.TryGetProperty("words", out var words) && words.ValueKind == JsonValueKind.Array
                    ? words.EnumerateArray()
                        .Where(w => w.TryGetProperty("start", out var s) && s.ValueKind == JsonValueKind.Number
                            && w.TryGetProperty("end", out var e) && e.ValueKind == JsonValueKind.Number)
                        .Select(w => (w.GetProperty("start").GetInt64() / 1000.0, w.GetProperty("end").GetInt64() / 1000.0, w.GetProperty("text").GetString() ?? ""))
                        .ToList()
                    : (IEnumerable<(double, double, string)>?)null)));
    }

    /// <summary>
    /// Unison's community lyrics, in TTML. Its answers carry no song length, so lyrics running past the end of
    /// this recording are another version's; the rest is left to agreement with the other sources.
    /// </summary>
    private async Task<IReadOnlyList<LyricLine>> FetchUnisonAsync(Track track, CancellationToken token)
    {
        using var response = await _http.GetAsync(
            $"https://unison.boidu.dev/lyrics?song={Uri.EscapeDataString(track.Title)}&artist={Uri.EscapeDataString(track.Artist)}", token);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return [];
        }

        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        var data = json.RootElement.GetProperty("data");
        var found = new LyricsUpload(data.GetProperty("song").GetString() ?? "", data.GetProperty("artist").GetString() ?? "", 0, "");
        if ((data.TryGetProperty("hidden", out var hidden) && hidden.ValueKind == JsonValueKind.True)
            || !Lyrics.SameSong(found, track.Title, track.Artist)
            || data.GetProperty("lyrics").GetString() is not { Length: > 0 } ttml)
        {
            return [];
        }

        var lines = Lyrics.ParseTtml(ttml);
        var seconds = track.Duration.TotalSeconds;
        return seconds > 0 && lines.Count > 0 && lines[^1].Time > seconds + 2 ? [] : lines;
    }

    /// <summary>
    /// lrc.red's lyrics for the exact recording: its search lists recordings with their length, and only one of
    /// this song at this length is used.
    /// </summary>
    private async Task<IReadOnlyList<LyricLine>> FetchLrcRedAsync(Track track, CancellationToken token)
    {
        var seconds = track.Duration.TotalSeconds;
        string? isrc;
        using (var search = await _http.GetAsync($"https://lrc.red/search.json?q={Uri.EscapeDataString($"{track.Title} {track.Artist}")}", token))
        {
            search.EnsureSuccessStatusCode();
            using var hits = JsonDocument.Parse(await search.Content.ReadAsStringAsync(token));
            isrc = hits.RootElement.GetProperty("hits").EnumerateArray()
                .Where(h => Lyrics.SameSong(
                    new LyricsUpload(h.GetProperty("title").GetString() ?? "", h.GetProperty("artist").GetString() ?? "", 0, ""),
                    track.Title,
                    track.Artist))
                .Where(h => seconds <= 0
                    || (h.TryGetProperty("duration", out var length) && length.ValueKind == JsonValueKind.Number && Math.Abs(length.GetDouble() - seconds) <= 3))
                .Select(h => h.GetProperty("isrc").GetString())
                .FirstOrDefault(id => id is { Length: > 0 } && id.All(char.IsAsciiLetterOrDigit));
        }

        if (isrc is null)
        {
            return [];
        }

        using var response = await _http.GetAsync($"https://lrc.red/s/{isrc}.song.json", token);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return [];
        }

        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        if (!json.RootElement.TryGetProperty("lyrics", out var lyrics) || lyrics.ValueKind != JsonValueKind.Object
            || !lyrics.TryGetProperty("lines", out var lines) || lines.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return Lyrics.FromLines(lines.EnumerateArray()
            .Where(l => (!l.TryGetProperty("timed", out var timed) || timed.ValueKind != JsonValueKind.False)
                && l.TryGetProperty("begin", out var begin) && begin.ValueKind == JsonValueKind.Number)
            .Select(l => (
                l.GetProperty("begin").GetDouble(),
                l.GetProperty("text").GetString() ?? "",
                l.TryGetProperty("words", out var words) && words.ValueKind == JsonValueKind.Array ? (IEnumerable<(double, double, string)>?)LrcRedPieces(words) : null)));
    }

    /// <summary>
    /// NetEase Cloud Music's lyrics for the recording of this song at this length: its search lists covers and
    /// remixes first as often as the song itself.
    /// </summary>
    private async Task<IReadOnlyList<LyricLine>> FetchNeteaseAsync(Track track, CancellationToken token)
    {
        var seconds = track.Duration.TotalSeconds;
        long? id;
        using (var search = await _http.GetAsync($"https://music.163.com/api/cloudsearch/pc?type=1&limit=10&s={Uri.EscapeDataString($"{track.Title} {track.Artist}")}", token))
        {
            search.EnsureSuccessStatusCode();
            using var hits = JsonDocument.Parse(await search.Content.ReadAsStringAsync(token));
            id = hits.RootElement.TryGetProperty("result", out var result) && result.TryGetProperty("songs", out var songs) && songs.ValueKind == JsonValueKind.Array
                ? songs.EnumerateArray()
                    .Where(s => Lyrics.SameSong(
                        new LyricsUpload(s.GetProperty("name").GetString() ?? "", string.Join(", ", s.GetProperty("ar").EnumerateArray().Select(a => a.GetProperty("name").GetString())), 0, ""),
                        track.Title,
                        track.Artist))
                    .Where(s => seconds <= 0 || Math.Abs(s.GetProperty("dt").GetDouble() / 1000 - seconds) <= 3)
                    .Select(s => (long?)s.GetProperty("id").GetInt64())
                    .FirstOrDefault()
                : null;
        }

        if (id is null)
        {
            return [];
        }

        using var response = await _http.GetAsync($"https://music.163.com/api/song/lyric/v1?id={id}&lv=-1&yv=-1", token);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        return Lyrics.ParseNetease(Lyric(json.RootElement, "lrc"), Lyric(json.RootElement, "yrc"));

        static string Lyric(JsonElement e, string name) =>
            e.TryGetProperty(name, out var part) && part.ValueKind == JsonValueKind.Object
                && part.TryGetProperty("lyric", out var text) && text.ValueKind == JsonValueKind.String
                ? text.GetString()!
                : "";
    }

    // lrc.red's words are lists of syllables; the last syllable of each word gets the space that ends it.
    private static List<(double Start, double End, string Text)> LrcRedPieces(JsonElement words) =>
        [.. words.EnumerateArray()
            .Where(w => w.ValueKind == JsonValueKind.Array)
            .SelectMany(w =>
            {
                var syllables = w.EnumerateArray()
                    .Where(s => s.TryGetProperty("begin", out var b) && b.ValueKind == JsonValueKind.Number
                        && s.TryGetProperty("end", out var e) && e.ValueKind == JsonValueKind.Number)
                    .Select(s => (s.GetProperty("begin").GetDouble(), s.GetProperty("end").GetDouble(), s.TryGetProperty("text", out var t) ? t.GetString() ?? "" : ""))
                    .ToList();
                if (syllables.Count > 0)
                {
                    syllables[^1] = syllables[^1] with { Item3 = syllables[^1].Item3 + " " };
                }

                return syllables;
            })];

    private async Task<LyricsCandidate> FetchLrclibAsync(Track track, CancellationToken token)
    {
        var seconds = track.Duration.TotalSeconds;
        var query = $"track_name={Uri.EscapeDataString(track.Title)}&artist_name={Uri.EscapeDataString(track.Artist)}";
        using (var search = await _http.GetAsync($"https://lrclib.net/api/search?{query}", token))
        {
            search.EnsureSuccessStatusCode();
            using var results = JsonDocument.Parse(await search.Content.ReadAsStringAsync(token));
            var uploads = results.RootElement.EnumerateArray().Select(ReadUpload).OfType<LyricsUpload>();
            if (Lyrics.BestWithVotes(uploads, track.Title, track.Artist, seconds) is { } best)
            {
                return new LyricsCandidate(LyricsChoices.Lrclib, Lyrics.Parse(best.Upload.Synced), best.Votes);
            }
        }

        // No upload in the search: lrclib's own pick, but only if it is this song at about this length.
        using var response = await _http.GetAsync($"https://lrclib.net/api/get?{query}", token);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return new LyricsCandidate(LyricsChoices.Lrclib, []);
        }

        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        // A length of 0 means the player has not reported one yet, so it cannot rule anything out.
        return new LyricsCandidate(LyricsChoices.Lrclib, ReadUpload(json.RootElement) is { } upload
            && Lyrics.SameSong(upload, track.Title, track.Artist)
            && (seconds <= 0 || Math.Abs(upload.Duration - seconds) <= 5)
                ? Lyrics.Parse(upload.Synced)
                : []);
    }

    private static LyricsUpload? ReadUpload(JsonElement e) =>
        e.TryGetProperty("syncedLyrics", out var synced) && synced.ValueKind == JsonValueKind.String
            && synced.GetString() is { Length: > 0 } lrc
            && e.TryGetProperty("trackName", out var name) && name.ValueKind == JsonValueKind.String
            && e.TryGetProperty("artistName", out var by) && by.ValueKind == JsonValueKind.String
            && e.TryGetProperty("duration", out var length) && length.ValueKind == JsonValueKind.Number
            ? new LyricsUpload(name.GetString()!, by.GetString()!, length.GetDouble(), lrc)
            : null;

    public void Dispose()
    {
        _http.Dispose();
        _server.Dispose();
    }
}
