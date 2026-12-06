using SpotifyLyrics;

namespace LyricsServer;

/// <summary>
/// Readings for Hindi and Punjabi lyrics: each word as people type it, from indic.txt (Google's Dakshina lexicons),
/// and the plugin's own rules for a word it does not have. Added to each answer rather than saved, like pinyin; while
/// the server is down the plugin spells by its rules alone.
/// </summary>
public sealed class Indic(IReadOnlyDictionary<string, string> words)
{
    /// <summary>The words in indic.txt: a word, a tab and its spelling on each line; # starts a comment.</summary>
    public static Indic Load(string path) =>
        new(File.ReadLines(path)
            .Where(l => l.Length > 0 && l[0] != '#')
            .Select(l => l.Split('\t'))
            .Where(f => f.Length == 2)
            .ToDictionary(f => f[0].Normalize(), f => f[1]));

    /// <summary>The lines with a reading for each line in Hindi or Punjabi that has none.</summary>
    public IReadOnlyList<LyricLine> Fill(IReadOnlyList<LyricLine> lines) =>
        [.. lines.Select(l => l.Text.Reading.Length == 0 && (l.Text.Main + l.Text.AdLib).Any(Romanization.IsIndic)
            ? l with { Text = l.Text with { Reading = Read(l.Text.Main) + (l.Text.AdLib.Length > 0 ? $" ({Read(l.Text.AdLib)})" : "") } }
            : l)];

    // Word for word, spaces kept, so the plugin pairs each spelling with its word's timing.
    private string Read(string text) => Romanization.Indic(text, w => words.GetValueOrDefault(w.Normalize()));
}
