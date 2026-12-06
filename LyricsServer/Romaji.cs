using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using SpotifyLyrics;

namespace LyricsServer;

/// <summary>
/// Readings in romaji for Japanese lyrics, which the plugin shows when Romanization is on, from the romaji service
/// (cutlet, in LyricsServer/romaji). Added to each answer rather than saved, like pinyin, and left out when the service
/// does not answer: the lyrics matter more than their reading.
/// shortcut: the dictionary's reading, not the singer's, so a word sung another way (a furigana pun, a name) comes out
/// as the dictionary reads it; a source's own romaji, or a fix with romaji in parentheses, wins over it.
/// </summary>
/// <param name="read">The lines in romaji, one for each line given; null when there is no romaji service.</param>
public sealed class Romaji(Func<IReadOnlyList<string>, CancellationToken, Task<IReadOnlyList<string>?>>? read, ILogger? logger = null)
{
    /// <summary>The romaji service at <paramref name="address"/>, as compose names it on its own network.</summary>
    public static Romaji At(Uri address, ILogger logger)
    {
        // Short: a reading is only worth waiting for briefly, the lyrics are ready.
        var client = new HttpClient { BaseAddress = address, Timeout = TimeSpan.FromSeconds(5) };
        return new Romaji(
            async (lines, token) =>
            {
                // A whole body with its length: Python's own HTTP server does not read chunked requests.
                using var body = new StringContent(JsonSerializer.Serialize(lines), System.Text.Encoding.UTF8, "application/json");
                using var response = await client.PostAsync("romaji", body, token);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<List<string>>(token);
            },
            logger);
    }

    /// <summary>
    /// Whether a song is Japanese: kana are a tenth or more of its CJK characters. Kanji alone are Chinese, which
    /// <see cref="Pinyin"/> reads, and so is a Chinese song with a stray の (a shop name, a title).
    /// </summary>
    public static bool IsJapanese(IReadOnlyList<LyricLine> lines)
    {
        var cjk = lines.SelectMany(l => l.Text.Main + l.Text.AdLib).Where(Lyrics.IsCjk).ToList();
        return cjk.Count > 0 && cjk.Count(c => c is >= '぀' and <= 'ヿ') * 10 >= cjk.Count;
    }

    /// <summary>The lines with a reading for each line of a Japanese song that has none.</summary>
    public async Task<IReadOnlyList<LyricLine>> FillAsync(IReadOnlyList<LyricLine> lines, CancellationToken token)
    {
        var todo = lines.Where(l => l.Text.Reading.Length == 0 && (l.Text.Main + l.Text.AdLib).Any(Lyrics.IsCjk)).ToList();
        if (read is null || todo.Count == 0 || !IsJapanese(lines))
        {
            return lines;
        }

        // One request for the song: each line's words, then its ad-libs.
        IReadOnlyList<string>? romaji;
        try
        {
            romaji = await read([.. todo.SelectMany(l => new[] { l.Text.Main, l.Text.AdLib })], token);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException || (ex is TaskCanceledException && !token.IsCancellationRequested))
        {
            logger?.LogWarning("The romaji service did not answer: {Error}", ex.Message);
            return lines;
        }

        if (romaji?.Count != todo.Count * 2)
        {
            return lines;
        }

        var readings = new Dictionary<LyricLine, string>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < todo.Count; i++)
        {
            readings[todo[i]] = (romaji[2 * i] + (romaji[(2 * i) + 1].Length > 0 ? $" ({romaji[(2 * i) + 1]})" : "")).Trim();
        }

        return [.. lines.Select(l => readings.TryGetValue(l, out var r) && r.Length > 0 ? l with { Text = l.Text with { Reading = r } } : l)];
    }
}
