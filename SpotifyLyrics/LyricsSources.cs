using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace SpotifyLyrics;

public sealed record Track(string Title, string Artist, string Album, TimeSpan Duration);

/// <summary>Where lyrics come from: every source compared, or one source only.</summary>
public static class LyricsChoices
{
    public const string Auto = "auto";
    public const string Lrclib = "lrclib";
    public const string Unison = "unison";
    public const string LrcRed = "lrcred";

    // lrcmux's own source ids.
    public static readonly string[] Lrcmux = ["deezer", "kugou", "ytmusic"];

    public static readonly (string Id, string Label)[] All =
    [
        (Auto, "Automatic: compare every source"),
        ("deezer", "Deezer"),
        ("ytmusic", "YouTube Music"),
        (LrcRed, "lrc.red"),
        (Unison, "Unison"),
        (Lrclib, "LRCLIB"),
        ("kugou", "KuGou"),
    ];

    public static string Read(string? id) => All.Any(c => c.Id == id) ? id! : Auto;
}

/// <summary>Asks lrcmux (one request per source it searches) and lrclib, and checks each answer is this song.</summary>
public sealed class LyricsSources(ILogger logger) : IDisposable
{
    private readonly HttpClient _http = new()
    {
        Timeout = TimeSpan.FromSeconds(10),
        // lrcmux asks every client to name itself.
        DefaultRequestHeaders = { { "User-Agent", "SpotifyLyricsForMacroDeck" } },
    };

    /// <summary>Where picked lyrics are kept between plays; null until the plugin's storage is known.</summary>
    public LyricsCache? Cache { get; set; }

    /// <summary>
    /// Lyrics from the chosen source, or the version most sources agree on. Empty when no source has synced lyrics;
    /// throws when every source failed to answer, so the caller can try again later.
    /// </summary>
    public async Task<IReadOnlyList<LyricLine>> FetchAsync(Track track, string choice, CancellationToken token)
    {
        var cache = Cache;
        if (cache is not null && await TryCacheAsync(() => cache.ReadAsync(track, choice, DateTimeOffset.Now, token)) is { Count: > 0 } saved)
        {
            return saved;
        }

        var lines = await FetchFromSourcesAsync(track, choice, token);
        // "No synced lyrics" is not kept: a source may add them later.
        if (cache is not null && lines.Count > 0)
        {
            await TryCacheAsync(async () =>
            {
                await cache.WriteAsync(track, choice, lines, DateTimeOffset.Now, token);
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

    private async Task<IReadOnlyList<LyricLine>> FetchFromSourcesAsync(Track track, string choice, CancellationToken token)
    {
        string[] wanted = choice == LyricsChoices.Auto
            ? [.. LyricsChoices.Lrcmux, LyricsChoices.Lrclib, LyricsChoices.Unison, LyricsChoices.LrcRed]
            : [choice];
        var reference = choice == LyricsChoices.Auto ? FetchOriginalAsync(track, token) : Task.FromResult<IReadOnlyList<LyricLine>>([]);
        var answers = await Task.WhenAll(wanted.Select(source => TryFetchAsync(source, track, token)));
        var candidates = answers.OfType<LyricsCandidate>().ToList();
        if (candidates.Count == 0)
        {
            throw new HttpRequestException("No lyrics source could be reached.");
        }

        var picked = Lyrics.Pick(candidates, await reference);
        if (picked is null || !picked.Lines.Any(l => l.Text.Words is not null) || picked.Lines.Any(l => l.Text.AdLib.Length > 0))
        {
            return picked?.Lines ?? [];
        }

        // Word-timed lyrics with no ad-lib at all may have them as lines of their own: other sources mark them.
        var helpers = choice == LyricsChoices.Auto
            ? candidates
            : [.. (await Task.WhenAll(new[] { "ytmusic", "deezer", LyricsChoices.Lrclib }.Where(s => s != choice).Select(s => TryFetchAsync(s, track, token)))).OfType<LyricsCandidate>()];
        return Lyrics.BorrowAdLibs(picked.Lines, helpers
            .Where(c => c != picked && (Lyrics.Agree(c.Lines, picked.Lines) || Lyrics.Agree(picked.Lines, c.Lines)))
            .Select(c => c.Lines));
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
    private async Task<LyricsCandidate?> TryFetchAsync(string source, Track track, CancellationToken token)
    {
        try
        {
            if (source == LyricsChoices.Lrclib)
            {
                return await FetchLrclibAsync(track, token);
            }

            var lines = source switch
            {
                LyricsChoices.Unison => await FetchUnisonAsync(track, token),
                LyricsChoices.LrcRed => await FetchLrcRedAsync(track, token),
                _ => await FetchLrcmuxAsync(source, track, token),
            };
            return new LyricsCandidate(source, lines);
        }
        // Any failure, not only network and JSON ones: lyrics that are not valid XML or an LRC time too large to read
        // must cost this source only, or the whole fetch fails and the song never gets lyrics.
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        {
            logger.LogInformation(ex, "Lyrics source {Source} did not answer", source);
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

    public void Dispose() => _http.Dispose();
}
