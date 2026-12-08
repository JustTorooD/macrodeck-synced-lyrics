using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MacroDeck.Sdk.Storage;

namespace SpotifyLyrics;

/// <summary>
/// The lyrics picked for each song, kept in the plugin's storage, so a song played before loads at once and even
/// when the sources are down. An entry older than 30 days is fetched again, so a source's later fix still arrives.
/// </summary>
public sealed class LyricsCache(IIntegrationStorage storage)
{
    // Storage cannot list its keys, so the saved ones are listed here for "Forget saved lyrics".
    private const string IndexKey = "lyrics-cache-index";
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(30);

    // Lyrics are saved after parsing, so a change to how they are parsed must not find the old ones: raise this then.
    private const int Format = 8;

    // Songs kept at most; the oldest saved goes first. A few MB of storage at most.
    public const int MaxSongs = 500;
    private readonly SemaphoreSlim _indexGate = new(1, 1);

    /// <summary>A storage key for this recording and lyrics choice: storage keys are at most 64 characters.</summary>
    public static string KeyFor(Track track, string choice, string? providerPriority = null) =>
        "lyrics-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            FormattableString.Invariant($"v{Format}|{choice}{(providerPriority is null ? "" : "|" + providerPriority)}|{track.Artist}|{track.Title}|{Math.Round(track.Duration.TotalSeconds)}"))))[..32];

    /// <summary>The saved lyrics, or null when none are saved or they are older than 30 days.</summary>
    public async Task<IReadOnlyList<LyricLine>?> ReadAsync(Track track, string choice, DateTimeOffset now, CancellationToken token, string? providerPriority = null)
    {
        var read = await storage.ReadAsync(KeyFor(track, choice, providerPriority), json => Parse(json) is not null, token);
        return read.Status == IntegrationStorageReadStatus.Found && read.Content is { } content
            && Parse(content) is { } entry && now - entry.Saved < MaxAge
                ? entry.Lines
                : null;
    }

    public async Task WriteAsync(Track track, string choice, IReadOnlyList<LyricLine> lines, DateTimeOffset now, CancellationToken token, string? providerPriority = null)
    {
        var key = KeyFor(track, choice, providerPriority);
        await _indexGate.WaitAsync(token);
        try
        {
            // Inside the lock: a song saved while another write deletes it as the oldest would be lost from the index.
            await storage.WriteAsync(key, JsonSerializer.Serialize(new Entry(now, lines)), token);
            // A song saved again counts as new, so its refreshed lyrics are not the next ones dropped.
            var keys = await ReadIndexAsync(token);
            keys.Remove(key);
            keys.Add(key);
            foreach (var oldest in keys.Take(keys.Count - MaxSongs).ToList())
            {
                await storage.DeleteAsync(oldest, token);
                keys.Remove(oldest);
            }

            await storage.WriteAsync(IndexKey, JsonSerializer.Serialize(keys), token);
        }
        finally
        {
            _indexGate.Release();
        }
    }

    /// <summary>Forgets one song's saved lyrics; it is fetched again the next time it plays.</summary>
    public async Task ForgetAsync(Track track, string choice, CancellationToken token, string? providerPriority = null) =>
        await storage.DeleteAsync(KeyFor(track, choice, providerPriority), token);

    /// <summary>Forgets every saved song; each is fetched again the next time it plays.</summary>
    public async Task ClearAsync(CancellationToken token)
    {
        await _indexGate.WaitAsync(token);
        try
        {
            foreach (var key in await ReadIndexAsync(token))
            {
                await storage.DeleteAsync(key, token);
            }

            await storage.DeleteAsync(IndexKey, token);
        }
        finally
        {
            _indexGate.Release();
        }
    }

    // In the order the songs were saved.
    private async Task<List<string>> ReadIndexAsync(CancellationToken token)
    {
        var read = await storage.ReadAsync(IndexKey, json => ParseIndex(json) is not null, token);
        return read.Status == IntegrationStorageReadStatus.Found && read.Content is { } content ? ParseIndex(content) ?? [] : [];
    }

    private static List<string>? ParseIndex(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static Entry? Parse(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<Entry>(json) is { Lines: not null } entry ? entry : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record Entry(DateTimeOffset Saved, IReadOnlyList<LyricLine> Lines);
}
