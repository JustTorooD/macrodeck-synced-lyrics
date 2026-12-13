using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using SpotifyLyrics;

namespace LyricsServer;

/// <summary>
/// Lyrics for every user: a song fixed by hand in overrides.json first, then the lyrics saved when someone played it
/// in the last 30 days, then the sources, asked once however many users play the song at the same moment.
/// </summary>
/// <param name="maxFetches">Songs looked up in a minute for all users together: past it the plugin asks the sources itself.</param>
/// <param name="maxSaved">Songs kept; the oldest saved go first.</param>
/// <param name="served">Told where each answer came from: "fix", "saved" or "fetched", for the admin page's counts.</param>
public sealed class LyricsStore(string directory, Func<Track, string, CancellationToken, Task<(IReadOnlyList<LyricLine> Lines, bool Complete)>> fetchLyrics, ILogger logger, Action<string>? served = null, int maxFetches = 120, int maxSaved = 50_000)
{
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(30);
    private readonly string _cache = Directory.CreateDirectory(Path.Combine(directory, "cache")).FullName;
    private readonly string _overrides = Path.Combine(directory, "overrides.json");

    // The song behind each saved file, whose name is only a hash, so the admin page can search them: one line per save.
    private readonly string _index = Path.Combine(directory, "saved.jsonl");
    private readonly Lock _indexGate = new();

    // Keys already in the index, read from it once; a song saved before the index existed is added the next time it is
    // served, since only the request names it.
    private HashSet<string>? _named;
    private readonly ConcurrentDictionary<string, Lazy<Task<(IReadOnlyList<LyricLine> Lines, bool Complete)>>> _fetching = new();
    private readonly Queue<DateTimeOffset> _fetches = new();
    private FixFile? _fixes;

    /// <summary>The song's lines, and whether every source answered, so the plugin does not save them either when not.</summary>
    public async Task<(IReadOnlyList<LyricLine> Lines, bool Complete)> GetAsync(Track track, string choice, CancellationToken token)
    {
        // A fix that names a source instead of lyrics answers with that source's pick, saved under its own choice.
        switch (Override(track))
        {
            case { Source: { Length: > 0 } source }:
                choice = LyricsChoices.Read(source);
                break;
            case { } fix:
                served?.Invoke("fix");
                return (Lines(fix), true);
        }

        var key = LyricsCache.KeyFor(track, choice);
        var path = Path.Combine(_cache, key + ".json");
        if (track.Duration > TimeSpan.Zero && Read(path) is { } saved)
        {
            served?.Invoke("saved");
            Name(key, track, choice, saved.Saved);
            return (saved.Lines, true);
        }

        // Its own time limit, not the request's: a user who gives up must not cancel the fetch others wait for.
        var fetch = _fetching.GetOrAdd(key, (string k) => new Lazy<Task<(IReadOnlyList<LyricLine> Lines, bool Complete)>>(async () =>
        {
            try
            {
                if (!MayFetch())
                {
                    throw new HttpRequestException("Too many songs are being looked up.");
                }

                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                served?.Invoke("fetched");
                var (lines, complete) = await fetchLyrics(track, choice, timeout.Token);
                // "No synced lyrics" is not kept: a source may add them later. Nor is a song without a length, which
                // matches every version of it, so it must not be what the next user of one version gets. Nor is a pick
                // made while a source did not answer, as when one limits how often this server may ask.
                if (lines.Count > 0 && complete && track.Duration > TimeSpan.Zero)
                {
                    var temporary = path + ".tmp";
                    await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(new Entry(DateTimeOffset.UtcNow, lines)), CancellationToken.None);
                    File.Move(temporary, path, overwrite: true);
                    Name(key, track, choice, DateTimeOffset.UtcNow, again: true);
                }

                return (lines, complete);
            }
            finally
            {
                _fetching.TryRemove(key, out _);
            }
        }));
        return await fetch.Value.WaitAsync(token);
    }

    // However many addresses ask: one user can have more of them than a limit for each can hold back.
    private bool MayFetch()
    {
        lock (_fetches)
        {
            var now = DateTimeOffset.UtcNow;
            while (_fetches.Count > 0 && now - _fetches.Peek() > TimeSpan.FromMinutes(1))
            {
                _fetches.Dequeue();
            }

            if (_fetches.Count >= maxFetches)
            {
                return false;
            }

            _fetches.Enqueue(now);
            return true;
        }
    }

    /// <summary>Deletes a song's saved lyrics, so its next play asks the sources again.</summary>
    public void Forget(Track track, string choice) => File.Delete(Path.Combine(_cache, LyricsCache.KeyFor(track, choice) + ".json"));

    /// <summary>
    /// Saved songs whose title or artist holds the text, newest first; every saved song when it is empty. Songs saved
    /// before the index existed are not in it until they are saved again.
    /// </summary>
    public IReadOnlyList<SavedSong> Search(string text)
    {
        lock (_indexGate)
        {
            return [.. Indexed()
                .Where(s => text.Length == 0 || $"{s.Title} {s.Artist}".Contains(text, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(s => s.Saved)];
        }
    }

    // Adds the song to the index: when saved again, or when served from a file the index does not name yet.
    private void Name(string key, Track track, string choice, DateTimeOffset saved, bool again = false)
    {
        try
        {
            lock (_indexGate)
            {
                _named ??= [.. Indexed().Select(s => s.Key)];
                if (_named.Add(key) || again)
                {
                    File.AppendAllText(_index, JsonSerializer.Serialize(new SavedSong(key, track.Title, track.Artist, track.Duration.TotalSeconds, choice, saved), JsonSerializerOptions.Web) + "\n");
                }
            }
        }
        // The list is for the admin page: a full disk must not cost a user the lyrics.
        catch (IOException ex)
        {
            logger.LogWarning("A saved song could not be added to the index: {Error}", ex.Message);
        }
    }

    // The newest line for each song still saved; a line that does not read is skipped.
    private IEnumerable<SavedSong> Indexed()
    {
        if (!File.Exists(_index))
        {
            return [];
        }

        var songs = new Dictionary<string, SavedSong>();
        foreach (var line in File.ReadLines(_index))
        {
            try
            {
                if (JsonSerializer.Deserialize<SavedSong>(line, JsonSerializerOptions.Web) is { Key.Length: > 0 } song)
                {
                    songs[song.Key] = song;
                }
            }
            catch (JsonException)
            {
            }
        }

        return songs.Values.Where(s => File.Exists(Path.Combine(_cache, s.Key + ".json"))).ToList();
    }

    /// <summary>When the song's lyrics were saved, or null when they are not.</summary>
    public DateTimeOffset? SavedAt(Track track, string choice)
    {
        var path = Path.Combine(_cache, LyricsCache.KeyFor(track, choice) + ".json");
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<Entry>(File.ReadAllText(path))?.Saved : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null;
        }
    }

    /// <summary>How many songs are saved, and the bytes they take.</summary>
    public (int Songs, long Bytes) Saved()
    {
        var files = new DirectoryInfo(_cache).GetFiles("*.json");
        return (files.Length, files.Sum(f => f.Length));
    }

    /// <summary>Prunes every hour, so a flood of new songs cannot fill the disk between two rounds.</summary>
    public async Task PruneForeverAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                Prune();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning("The saved songs could not be tidied: {Error}", ex.Message);
            }

            await Task.Delay(TimeSpan.FromHours(1), token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>Deletes saved lyrics older than 30 days, and the oldest past the most kept.</summary>
    public void Prune()
    {
        var files = new DirectoryInfo(_cache).GetFiles("*.json").OrderByDescending(f => f.LastWriteTimeUtc).ToList();
        var old = files.Where((f, i) => i >= maxSaved || DateTime.UtcNow - f.LastWriteTimeUtc > MaxAge).ToList();
        foreach (var file in old)
        {
            file.Delete();
        }

        // The index keeps only songs whose file is still there, once each.
        lock (_indexGate)
        {
            var kept = Indexed().ToList();
            File.WriteAllText(_index + ".tmp", string.Concat(kept.Select(s => JsonSerializer.Serialize(s, JsonSerializerOptions.Web) + "\n")));
            File.Move(_index + ".tmp", _index, overwrite: true);
            _named = [.. kept.Select(s => s.Key)];
        }

        logger.LogInformation("Pruned {Deleted} saved songs", old.Count);
    }

    /// <summary>The newest fix for the song, so a fix saved again for a length a second off replaces the old one.</summary>
    public Fix? Override(Track track)
    {
        try
        {
            var seconds = track.Duration.TotalSeconds;
            return Fixes().LastOrDefault(f => Lyrics.SameSong(new LyricsUpload(f.Title, f.Artist, f.Duration, ""), track.Title, track.Artist)
                && Fix.SameLength(f.Duration, seconds));
        }
        catch (Exception ex) when (ex is JsonException or IOException or System.Xml.XmlException)
        {
            logger.LogWarning(ex, "overrides.json could not be read");
            return null;
        }
    }

    // Decoded again only when the file changes: each fix holds a copy of its lyrics for every song it covers, so the file
    // can grow to megabytes, and a fix still applies the moment it is saved.
    private List<Fix> Fixes()
    {
        var file = new FileInfo(_overrides);
        if (!file.Exists)
        {
            return [];
        }

        if (_fixes is { } known && known.Written == file.LastWriteTimeUtc && known.Length == file.Length)
        {
            return known.Fixes;
        }

        var fixes = JsonSerializer.Deserialize<List<Fix>>(File.ReadAllText(_overrides), JsonSerializerOptions.Web) ?? [];
        _fixes = new FixFile(file.LastWriteTimeUtc, file.Length, fixes);
        return fixes;
    }

    private sealed record FixFile(DateTime Written, long Length, List<Fix> Fixes);

    /// <summary>A fix's lines: TTML when it starts with a tag, as Apple Music's word-timed lyrics, else LRC.</summary>
    public static IReadOnlyList<LyricLine> Lines(Fix fix) =>
        (fix.Lyrics ?? "").TrimStart().StartsWith('<') ? Lyrics.ParseTtml(fix.Lyrics!) : Lyrics.Parse(fix.Lyrics ?? "");

    private static Entry? Read(string path)
    {
        try
        {
            return File.Exists(path) && JsonSerializer.Deserialize<Entry>(File.ReadAllText(path)) is { Lines: not null } entry
                && DateTimeOffset.UtcNow - entry.Saved < MaxAge
                    ? entry
                    : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null;
        }
    }

    private sealed record Entry(DateTimeOffset Saved, IReadOnlyList<LyricLine> Lines);
}

/// <summary>A song the server saved lyrics for, as the admin page lists it; the key names its file.</summary>
public sealed record SavedSong(string Key, string Title, string Artist, double Duration, string Choice, DateTimeOffset Saved);

/// <summary>
/// A song fixed by hand: its lyrics, LRC or TTML, replace whatever the sources give, for this length within 3 s, or for
/// every length when it is 0. A fix with a source instead takes that source's lyrics, and its own corrections later.
/// </summary>
public sealed record Fix(string Title, string Artist, double Duration, string Lyrics, string? Source = null)
{
    /// <summary>Whether a fix of this length covers a song of that one: within 3 s, or any when either is 0.</summary>
    public static bool SameLength(double fix, double song) => fix <= 0 || song <= 0 || Math.Abs(fix - song) <= 3;
}

/// <summary>Changes to a fix's text on the admin page.</summary>
public static partial class FixText
{
    [GeneratedRegex(@"([\[<])([0-9]{1,4}):([0-9]{1,4}(?:\.[0-9]+)?)([\]>])")]
    private static partial Regex LrcStamp();

    [GeneratedRegex(@"\b(begin|end)=""([^""]+)""")]
    private static partial Regex TtmlTime();

    /// <summary>Every time in LRC or TTML moved by <paramref name="seconds"/>, none before 0; other tags stay as written.</summary>
    public static string Shift(string lyrics, double seconds) =>
        lyrics.TrimStart().StartsWith('<')
            ? TtmlTime().Replace(lyrics, m => Lyrics.TtmlSeconds(m.Groups[2].Value) is { } at
                ? $"{m.Groups[1].Value}=\"{Math.Max(0, at + seconds).ToString("0.000", CultureInfo.InvariantCulture)}s\""
                : m.Value)
            : LrcStamp().Replace(lyrics, m => m.Groups[1].Value + Clock(Math.Max(0,
                (int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) * 60) + double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture) + seconds)) + m.Groups[4].Value);

    /// <summary>Lines as LRC, each word stamped when they have word timing, ad-libs in parentheses.</summary>
    public static string ToLrc(IReadOnlyList<LyricLine> lines) =>
        string.Concat(lines.Select(l =>
        {
            // Words are kept without their spaces; Chinese and Japanese write none between characters.
            var main = l.Text.Words is { Count: > 0 } words
                ? string.Concat(words.Select((w, i) => (i > 0 && !(Lyrics.IsCjk(words[i - 1].Text[^1]) && Lyrics.IsCjk(w.Text[0])) ? " " : "") + $"<{Clock(w.Start)}>{w.Text}"))
                : l.Text.Main;
            return $"[{Clock(l.Time)}]{main}{(l.Text.AdLib.Length > 0 ? $" ({l.Text.AdLib})" : "")}\n";
        }));

    // Rounded to hundredths first, so 59.999 s is "01:00.00" and not "00:60.00".
    private static string Clock(double seconds)
    {
        var hundredths = (long)Math.Round(seconds * 100);
        return $"{hundredths / 6000:00}:{(hundredths % 6000 / 100.0).ToString("00.00", CultureInfo.InvariantCulture)}";
    }
}
