using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using SpotifyLyrics;

namespace LyricsServer;

/// <summary>
/// Lyrics for every user: a song fixed by hand in overrides.json first, then the lyrics saved when someone played it
/// in the last 30 days, then the sources, asked once however many users play the song at the same moment.
/// </summary>
public sealed class LyricsStore(string directory, Func<Track, string, CancellationToken, Task<(IReadOnlyList<LyricLine> Lines, bool Complete)>> fetchLyrics, ILogger logger)
{
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(30);
    private readonly string _cache = Directory.CreateDirectory(Path.Combine(directory, "cache")).FullName;
    private readonly string _overrides = Path.Combine(directory, "overrides.json");
    private readonly ConcurrentDictionary<string, Lazy<Task<(IReadOnlyList<LyricLine> Lines, bool Complete)>>> _fetching = new();
    private FixFile? _fixes;

    /// <summary>The song's lines, and whether every source answered, so the plugin does not save them either when not.</summary>
    public async Task<(IReadOnlyList<LyricLine> Lines, bool Complete)> GetAsync(Track track, string choice, CancellationToken token)
    {
        if (Override(track) is { } fixedByHand)
        {
            return (fixedByHand, true);
        }

        var key = LyricsCache.KeyFor(track, choice);
        var path = Path.Combine(_cache, key + ".json");
        if (track.Duration > TimeSpan.Zero && Read(path) is { } saved)
        {
            return (saved, true);
        }

        // Its own time limit, not the request's: a user who gives up must not cancel the fetch others wait for.
        var fetch = _fetching.GetOrAdd(key, (string k) => new Lazy<Task<(IReadOnlyList<LyricLine> Lines, bool Complete)>>(async () =>
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var (lines, complete) = await fetchLyrics(track, choice, timeout.Token);
                // "No synced lyrics" is not kept: a source may add them later. Nor is a song without a length, which
                // matches every version of it, so it must not be what the next user of one version gets. Nor is a pick
                // made while a source did not answer, as when one limits how often this server may ask.
                if (lines.Count > 0 && complete && track.Duration > TimeSpan.Zero)
                {
                    var temporary = path + ".tmp";
                    await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(new Entry(DateTimeOffset.UtcNow, lines)), CancellationToken.None);
                    File.Move(temporary, path, overwrite: true);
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

    /// <summary>Deletes a song's saved lyrics, so its next play asks the sources again.</summary>
    public void Forget(Track track, string choice) => File.Delete(Path.Combine(_cache, LyricsCache.KeyFor(track, choice) + ".json"));

    /// <summary>How many songs are saved, and the bytes they take.</summary>
    public (int Songs, long Bytes) Saved()
    {
        var files = new DirectoryInfo(_cache).GetFiles("*.json");
        return (files.Length, files.Sum(f => f.Length));
    }

    /// <summary>Deletes saved lyrics older than 30 days once a day, so the folder holds only songs still played.</summary>
    public async Task PruneForeverAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var deleted = 0;
            foreach (var file in new DirectoryInfo(_cache).EnumerateFiles("*.json"))
            {
                if (DateTime.UtcNow - file.LastWriteTimeUtc > MaxAge)
                {
                    file.Delete();
                    deleted++;
                }
            }

            logger.LogInformation("Pruned {Deleted} saved songs", deleted);
            await Task.Delay(TimeSpan.FromDays(1), token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    // The newest fix for the song, so a fix saved again for a length a second off replaces the old one.
    private IReadOnlyList<LyricLine>? Override(Track track)
    {
        try
        {
            var seconds = track.Duration.TotalSeconds;
            return Fixes().LastOrDefault(f => Lyrics.SameSong(new LyricsUpload(f.Title, f.Artist, f.Duration, ""), track.Title, track.Artist)
                && Fix.SameLength(f.Duration, seconds)) is { } fix
                    ? Lines(fix)
                    : null;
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

    private static IReadOnlyList<LyricLine>? Read(string path)
    {
        try
        {
            return File.Exists(path) && JsonSerializer.Deserialize<Entry>(File.ReadAllText(path)) is { Lines: not null } entry
                && DateTimeOffset.UtcNow - entry.Saved < MaxAge
                    ? entry.Lines
                    : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null;
        }
    }

    private sealed record Entry(DateTimeOffset Saved, IReadOnlyList<LyricLine> Lines);
}

/// <summary>
/// A song fixed by hand: its lyrics, LRC or TTML, replace whatever the sources give, for this length within 3 s, or for
/// every length when it is 0.
/// </summary>
public sealed record Fix(string Title, string Artist, double Duration, string Lyrics)
{
    /// <summary>Whether a fix of this length covers a song of that one: within 3 s, or any when either is 0.</summary>
    public static bool SameLength(double fix, double song) => fix <= 0 || song <= 0 || Math.Abs(fix - song) <= 3;
}
