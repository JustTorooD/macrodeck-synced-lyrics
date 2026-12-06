using System.Text;
using NMeCab.Specialized;
using SpotifyLyrics;

namespace LyricsServer;

/// <summary>
/// Readings in romaji for Japanese lyrics, which the plugin shows when Romanization is on: each word's kana from the
/// IPADIC dictionary through NMeCab, spelled in Hepburn. Added to each answer rather than saved, like pinyin.
/// shortcut: the dictionary's reading, not the singer's, so a word sung another way (a furigana pun, a name) comes out
/// as the dictionary reads it; a source's own romaji, or a fix with romaji in parentheses, wins over it.
/// </summary>
public sealed class Romaji(MeCabIpaDicTagger tagger)
{
    private static readonly Dictionary<char, string> Punctuation = new()
    {
        ['、'] = ",", ['。'] = ".", ['！'] = "!", ['？'] = "?", ['，'] = ",", ['：'] = ":", ['；'] = ";", ['～'] = "~",
        ['「'] = "", ['」'] = "", ['『'] = "", ['』'] = "", ['（'] = "(", ['）'] = ")", ['・'] = "", ['　'] = "",
    };

    private static readonly Dictionary<char, string> Kana = Table(
        "アa イi ウu エe オo カka キki クku ケke コko ガga ギgi グgu ゲge ゴgo サsa シshi スsu セse ソso ザza ジji ズzu ゼze ゾzo " +
        "タta チchi ツtsu テte トto ダda ヂji ヅzu デde ドdo ナna ニni ヌnu ネne ノno ハha ヒhi フfu ヘhe ホho バba ビbi ブbu ベbe " +
        "ボbo パpa ピpi プpu ペpe ポpo マma ミmi ムmu メme モmo ヤya ユyu ヨyo ラra リri ルru レre ロro ワwa ヰi ヱe ヲo ンn ヴvu " +
        "ァa ィi ゥu ェe ォo ャya ュyu ョyo ヮwa");

    /// <summary>
    /// The lines with a reading for each Japanese line that has none. Only a song with kana is Japanese: kanji alone
    /// are Chinese, which <see cref="Pinyin"/> reads.
    /// </summary>
    public IReadOnlyList<LyricLine> Fill(IReadOnlyList<LyricLine> lines) =>
        !lines.Any(l => (l.Text.Main + l.Text.AdLib).Any(IsKana))
            ? lines
            : [.. lines.Select(l => l.Text.Reading.Length == 0 && (l.Text.Main + l.Text.AdLib).Any(Lyrics.IsCjk)
                ? l with { Text = l.Text with { Reading = (Read(l.Text.Main) + (l.Text.AdLib.Length > 0 ? $" ({Read(l.Text.AdLib)})" : "")).Trim() } }
                : l)];

    /// <summary>Kana in Hepburn romaji: っ doubles the next consonant, ー lengthens the vowel before it.</summary>
    public static string Spell(string kana)
    {
        var result = new StringBuilder();
        var doubled = false;
        for (var i = 0; i < kana.Length; i++)
        {
            var c = Katakana(kana[i]);
            if (c == 'ッ')
            {
                doubled = true;
                continue;
            }

            if (c == 'ー')
            {
                if (result.Length > 0 && "aiueo".Contains(result[^1]))
                {
                    result.Append(result[^1]);
                }

                continue;
            }

            if (!Kana.TryGetValue(c, out var syllable))
            {
                result.Append(c);
                doubled = false;
                continue;
            }

            // A small kana after another joins it: キャ kya, シャ sha, ファ fa, ティ ti, ウィ wi.
            var next = i + 1 < kana.Length ? Katakana(kana[i + 1]) : '\0';
            if (next is 'ャ' or 'ュ' or 'ョ' && syllable.Length > 1 && syllable[^1] == 'i')
            {
                var stem = syllable[..^1];
                syllable = stem is "sh" or "ch" or "j" ? stem + Kana[next][1..] : stem + Kana[next];
                i++;
            }
            else if (next is 'ァ' or 'ィ' or 'ゥ' or 'ェ' or 'ォ' && syllable.Length > 1)
            {
                syllable = syllable.TrimEnd('a', 'i', 'u', 'e', 'o') + Kana[next];
                i++;
            }
            else if (next is 'ィ' or 'ェ' or 'ォ' && c == 'ウ')
            {
                syllable = "w" + Kana[next];
                i++;
            }

            if (doubled && syllable[0] is not ('a' or 'i' or 'u' or 'e' or 'o' or 'n'))
            {
                result.Append(syllable.StartsWith("ch", StringComparison.Ordinal) ? 't' : syllable[0]);
            }

            doubled = false;
            result.Append(syllable);
        }

        return result.ToString();
    }

    // Hiragana sit 0x60 below their katakana.
    private static char Katakana(char c) => c is >= 'ぁ' and <= 'ゖ' ? (char)(c + 0x60) : c;

    private static bool IsKana(char c) => c is >= '぀' and <= 'ヿ';

    private static Dictionary<char, string> Table(string pairs) =>
        pairs.Split(' ').ToDictionary(p => p[0], p => p[1..]);

    private static bool Japanese(char c) => Lyrics.IsCjk(c) || c == 'ー' || Punctuation.ContainsKey(c);

    // Japanese runs go through the dictionary; other text, as an English "baby" between them, stays as written, since
    // the dictionary splits "don't" into three words.
    private string Read(string text)
    {
        var words = new List<string>();
        var start = 0;
        for (var i = 1; i <= text.Length; i++)
        {
            if (i < text.Length && Japanese(text[i]) == Japanese(text[start]))
            {
                continue;
            }

            var run = text[start..i];
            if (Japanese(run[0]))
            {
                ReadJapanese(run, words);
            }
            else
            {
                words.AddRange(run.Split(' ', StringSplitOptions.RemoveEmptyEntries));
            }

            start = i;
        }

        return string.Join(' ', words);
    }

    private void ReadJapanese(string run, List<string> words)
    {
        MeCabIpaDicNode[] nodes;
        lock (tagger)
        {
            nodes = tagger.Parse(run);
        }

        // Words are gathered in kana and spelled whole, so a っ at the end of one part doubles the next: yokatta.
        var kanaWords = new List<string>();
        var previous = "";
        foreach (var node in nodes)
        {
            if (string.IsNullOrEmpty(node.Surface))
            {
                continue;
            }

            if (node.Surface.Length == 1 && Punctuation.TryGetValue(node.Surface[0], out var mark))
            {
                if (mark is "(" || kanaWords.Count == 0)
                {
                    kanaWords.Add(mark);
                }
                else
                {
                    kanaWords[^1] += mark;
                }

                previous = "";
                continue;
            }

            // The particles は and へ are said "wa" and "e"; a word the dictionary does not know is spelled as written.
            var kana = node.PartsOfSpeech == "助詞" && node.Surface is "は" or "へ"
                ? (node.Surface == "は" ? "ワ" : "エ")
                : node.Reading is { Length: > 0 } reading && reading != "*" ? reading : node.Surface;

            // Endings stay on their word, as romaji lyrics write them: tabete iru, aishiteru, yokatta, naraba. Not after a
            // noun (yume da), not da, desu and deshou (yokatta deshou), not nouns that only lean on another (koto, mono,
            // you), and not a suffix in kanji (ijou). A helper verb after te or de is a word of its own; contracted, as
            // "teru", it is not.
            var ending = (node.PartsOfSpeech == "助動詞" && previous != "名詞" && node.OriginalForm is not ("だ" or "です"))
                || (node.PartsOfSpeechSection1 == "非自立" && node.PartsOfSpeech is "動詞" or "形容詞")
                || (node.PartsOfSpeechSection1 == "接尾" && node.Surface.All(IsKana))
                || (node.PartsOfSpeechSection1 == "接続助詞" && node.Surface is "て" or "で" or "ば");
            var helper = node.PartsOfSpeech == "動詞" && kanaWords.Count > 0 && kanaWords[^1].Length > 0
                && Katakana(kanaWords[^1][^1]) is 'テ' or 'デ';
            if (ending && !helper && kanaWords.Count > 0 && kanaWords[^1] is not "(")
            {
                kanaWords[^1] += kana;
            }
            else
            {
                kanaWords.Add(kana);
            }

            previous = node.PartsOfSpeech;
        }

        words.AddRange(kanaWords.Select(Spell).Where(w => w.Length > 0));
    }
}
