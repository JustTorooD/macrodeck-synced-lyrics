using System.Text;
using SpotifyLyrics;

namespace LyricsServer;

/// <summary>
/// Readings in pinyin for Chinese lyrics, which the plugin shows when Romanization is on. Added to each answer rather
/// than saved, so a better table applies to every song at once.
/// shortcut: each character gets its most frequent reading, so a few words read wrong (长城 comes out "zhǎng chéng",
/// not "cháng chéng"); a word list would fix them.
/// </summary>
public sealed class Pinyin(IReadOnlyDictionary<char, string> readings)
{
    private static readonly Dictionary<char, string> Punctuation = new()
    {
        ['，'] = ", ", ['。'] = ". ", ['！'] = "! ", ['？'] = "? ", ['、'] = ", ", ['：'] = ": ", ['；'] = "; ",
    };

    /// <summary>The table in pinyin.txt: a character, a tab and its reading on each line; # starts a comment.</summary>
    public static Pinyin Load(string path) =>
        new(File.ReadLines(path).Where(l => l.Length > 2 && l[0] != '#' && l[1] == '\t').ToDictionary(l => l[0], l => l[2..]));

    /// <summary>
    /// The lines with a reading for each line in Chinese that has none. A song with any kana is Japanese, whose kanji
    /// read otherwise, so it is left as it is.
    /// </summary>
    public IReadOnlyList<LyricLine> Fill(IReadOnlyList<LyricLine> lines) =>
        lines.Any(l => (l.Text.Main + l.Text.AdLib).Any(c => c is >= '぀' and <= 'ヿ'))
            ? lines
            : [.. lines.Select(l => l.Text.Reading.Length == 0 && (l.Text.Main + l.Text.AdLib).Any(readings.ContainsKey)
                ? l with { Text = l.Text with { Reading = Read(l.Text.Main) + (l.Text.AdLib.Length > 0 ? $" ({Read(l.Text.AdLib)})" : "") } }
                : l)];

    // One syllable for each character, spaced as words; other text is kept.
    private string Read(string text)
    {
        var result = new StringBuilder();
        foreach (var c in text)
        {
            if (readings.TryGetValue(c, out var syllable))
            {
                result.Append(result.Length > 0 && result[^1] != ' ' ? " " : "").Append(syllable).Append(' ');
            }
            else if (Punctuation.TryGetValue(c, out var mark))
            {
                result.Length -= result.Length > 0 && result[^1] == ' ' ? 1 : 0;
                result.Append(mark);
            }
            else
            {
                result.Append(c);
            }
        }

        return string.Join(' ', result.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }
}
