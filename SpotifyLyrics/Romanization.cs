using System.Text;

namespace SpotifyLyrics;

/// <summary>
/// Lyrics in Latin letters, for the Romanization setting: a line's reading (romaji, pinyin) in place of its text, and
/// Korean, Cyrillic, Hindi and Punjabi spelled out by rule, each word's timing kept.
/// </summary>
public static class Romanization
{
    /// <summary>The lines in Latin letters; a line with nothing to spell out stays as it is.</summary>
    public static IReadOnlyList<LyricLine> Romanized(IReadOnlyList<LyricLine> lines)
    {
        // One language for the whole song: a line alone rarely has the letters that tell them apart.
        var tongue = Guess(string.Concat(lines.Select(l => l.Text.Main + l.Text.AdLib)));
        string Latin(string text) => Indic(Cyrillic(Hangul(text), tongue));
        return [.. lines.Select(l => l.Text.Reading.Length > 0
            ? WithReading(l)
            : (l.Text.Main + l.Text.AdLib).Any(c => IsHangul(c) || IsCyrillic(c) || IsIndic(c))
                ? l with
                {
                    Text = l.Text with
                    {
                        Main = Latin(l.Text.Main),
                        AdLib = Latin(l.Text.AdLib),
                        Words = l.Text.Words?.Select(w => w with { Text = Latin(w.Text) }).ToList(),
                        AdLibWords = l.Text.AdLibWords?.Select(w => w with { Text = Latin(w.Text) }).ToList(),
                    },
                }
                : l)];
    }

    // A reading replaces the line, and the line shows whole: romaji and pinyin do not split where the words do. The
    // server spells Hindi and Punjabi word for word, so there the words pair up by place and keep their timing.
    private static LyricLine WithReading(LyricLine line)
    {
        var text = Lyrics.Split(line.Text.Reading);
        if (!(line.Text.Main + line.Text.AdLib).Any(IsIndic))
        {
            return line with { Text = text };
        }

        return line with
        {
            Text = text with
            {
                Words = Paired(line.Text.Main, text.Main, line.Text.Words),
                AdLibWords = Paired(line.Text.AdLib, text.AdLib, line.Text.AdLibWords),
            },
        };
    }

    // Each Hindi or Punjabi word's spelling, read off the reading, where the rest of its token (punctuation, quotes)
    // is kept as it is; a timed word spells by them even when its text is not a whole token ("भगवान" of "भगवान,").
    private static List<LyricWord>? Paired(string original, string reading, IReadOnlyList<LyricWord>? words)
    {
        static bool Letter(char c) => IsIndic(c) && c is not ('।' or '॥' or (>= '०' and <= '९'));
        var from = original.Normalize().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var to = reading.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var spelled = new Dictionary<string, string>();
        for (var i = 0; i < from.Length && from.Length == to.Length; i++)
        {
            var start = from[i].ToList().FindIndex(Letter);
            var end = from[i].ToList().FindLastIndex(Letter) + 1;
            if (start < 0 || !from[i][start..end].All(Letter))
            {
                continue;
            }

            var (before, after) = (from[i][..start], from[i][end..]);
            if (to[i].Length >= before.Length + after.Length && to[i].StartsWith(before, StringComparison.Ordinal) && to[i].EndsWith(after, StringComparison.Ordinal))
            {
                spelled.TryAdd(from[i][start..end], to[i][before.Length..^after.Length]);
            }
        }

        return words?.Select(w => w with { Text = Indic(w.Text, k => spelled.GetValueOrDefault(k)) }).ToList();
    }

    /// <summary>The languages written in Cyrillic that are told apart, each spelled its own way.</summary>
    public enum Tongue { Russian, Ukrainian, Belarusian, Bulgarian, Serbian, Macedonian, Kyrgyz }

    /// <summary>Which language a song in Cyrillic is in, from the letters only some of them use.</summary>
    public static Tongue Guess(string text)
    {
        var lower = text.ToLowerInvariant();
        bool Has(string letters) => lower.IndexOfAny(letters.ToCharArray()) >= 0;
        return Has("ў") ? Tongue.Belarusian
            : Has("ѓќѕ") ? Tongue.Macedonian
            : Has("ђћ") ? Tongue.Serbian
            : Has("ңөү") ? Tongue.Kyrgyz
            : Has("їєґ") ? Tongue.Ukrainian
            : Has("і") ? (Has("ыэ") ? Tongue.Belarusian : Tongue.Ukrainian)
            : Has("јљњџ") ? Tongue.Serbian
            : Has("ыэё") ? Tongue.Russian
            : Has("ъ") ? Tongue.Bulgarian
            : Tongue.Russian;
    }

    private static bool IsCyrillic(char c) => c is >= 'Ѐ' and <= 'ӿ';

    private static readonly Dictionary<char, string> Russian = new()
    {
        ['а'] = "a", ['б'] = "b", ['в'] = "v", ['г'] = "g", ['д'] = "d", ['е'] = "e", ['ё'] = "yo", ['ж'] = "zh",
        ['з'] = "z", ['и'] = "i", ['й'] = "y", ['к'] = "k", ['л'] = "l", ['м'] = "m", ['н'] = "n", ['о'] = "o",
        ['п'] = "p", ['р'] = "r", ['с'] = "s", ['т'] = "t", ['у'] = "u", ['ф'] = "f", ['х'] = "kh", ['ц'] = "ts",
        ['ч'] = "ch", ['ш'] = "sh", ['щ'] = "shch", ['ъ'] = "", ['ы'] = "y", ['ь'] = "", ['э'] = "e", ['ю'] = "yu",
        ['я'] = "ya",
    };

    // Each language's own letters and the ones it says otherwise than Russian. Serbian is its own Latin alphabet;
    // Ukrainian and Bulgarian follow their governments' systems, the rest BGN/PCGN without marks where it has them.
    private static readonly Dictionary<Tongue, Dictionary<char, string>> Spellings = new()
    {
        [Tongue.Russian] = Russian,
        [Tongue.Ukrainian] = With(new() { ['г'] = "h", ['ґ'] = "g", ['и'] = "y", ['і'] = "i", ['ї'] = "yi", ['є'] = "ye", ['\''] = "", ['’'] = "" }),
        [Tongue.Belarusian] = With(new() { ['г'] = "h", ['і'] = "i", ['ў'] = "w", ['\''] = "", ['’'] = "" }),
        [Tongue.Bulgarian] = With(new() { ['х'] = "h", ['щ'] = "sht", ['ъ'] = "a", ['ь'] = "y" }),
        [Tongue.Serbian] = With(new()
        {
            ['ђ'] = "đ", ['ж'] = "ž", ['ј'] = "j", ['љ'] = "lj", ['њ'] = "nj", ['ћ'] = "ć", ['х'] = "h", ['ц'] = "c",
            ['ч'] = "č", ['џ'] = "dž", ['ш'] = "š",
        }),
        [Tongue.Macedonian] = With(new()
        {
            ['ѓ'] = "gj", ['ѕ'] = "dz", ['ј'] = "j", ['љ'] = "lj", ['њ'] = "nj", ['ќ'] = "kj", ['х'] = "h", ['ц'] = "c",
            ['џ'] = "dzh",
        }),
        [Tongue.Kyrgyz] = With(new() { ['ж'] = "j", ['ң'] = "ng", ['ө'] = "ö", ['ү'] = "ü" }),
    };

    private static Dictionary<char, string> With(Dictionary<char, string> own)
    {
        var all = new Dictionary<char, string>(Russian);
        foreach (var (letter, latin) in own)
        {
            all[letter] = latin;
        }

        return all;
    }

    /// <summary>
    /// Cyrillic in Latin letters, the way <paramref name="tongue"/> spells it: "Привет" is "Privet", "Ще" in Ukrainian
    /// "Shche", "Љубав" in Serbian "Ljubav". Other text is kept.
    /// </summary>
    public static string Cyrillic(string text, Tongue tongue)
    {
        var spelling = Spellings[tongue];
        var result = new StringBuilder();
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            var lower = char.ToLowerInvariant(c);
            // An apostrophe is a letter only between two Cyrillic ones (Ukrainian "м'ята").
            var apostrophe = lower is '\'' or '’' && i > 0 && i + 1 < text.Length && IsCyrillic(text[i - 1]) && IsCyrillic(text[i + 1]);
            if ((!IsCyrillic(c) && !apostrophe) || !spelling.TryGetValue(lower, out var latin))
            {
                result.Append(c);
                continue;
            }

            var start = i == 0 || !char.IsLetter(text[i - 1]);
            var afterVowel = !start && "аеёиоуыэюяіїєөүъь'’".Contains(char.ToLowerInvariant(text[i - 1]));
            latin = (tongue, lower) switch
            {
                // Said with a "y" before it at the start of a word and after a vowel: "ель" "yel'", "её" "yeyo".
                (Tongue.Russian or Tongue.Belarusian or Tongue.Kyrgyz, 'е') when start || afterVowel => "ye",
                // Ukraine's own system writes these with "i" inside a word: "ти є" "ty ye", "моє" "moie".
                (Tongue.Ukrainian, 'є' or 'ю' or 'я') when !start => lower switch { 'є' => "ie", 'ю' => "iu", _ => "ia" },
                (Tongue.Ukrainian, 'ї' or 'й') when !start => "i",
                // Bulgarian's "-ия" at the end of a word is "-ia": "България" "Bulgaria".
                (Tongue.Bulgarian, 'я') when i > 0 && char.ToLowerInvariant(text[i - 1]) == 'и' && (i + 1 == text.Length || !char.IsLetter(text[i + 1])) => "a",
                _ => latin,
            };

            if (char.IsUpper(c) && latin.Length > 0)
            {
                // A capital in a word in capitals stays all capitals: "ЩАСТЯ" "SHCHASTIA", "Щастя" "Shchastia".
                var shouting = (i + 1 < text.Length && char.IsUpper(text[i + 1])) || (i > 0 && char.IsUpper(text[i - 1]));
                latin = shouting ? latin.ToUpperInvariant() : char.ToUpperInvariant(latin[0]) + latin[1..];
            }

            result.Append(latin);
        }

        return result.ToString();
    }

    public static bool IsIndic(char c) => c is (>= 'ऀ' and <= 'ॿ') or (>= '਀' and <= '੿');

    // Devanagari from क (U+0915) to ह (U+0939), then the letters with a dot below, from U+0958.
    private static readonly string[] Consonants =
    [
        "k", "kh", "g", "gh", "n", "ch", "chh", "j", "jh", "n", "t", "th", "d", "dh", "n", "t", "th", "d", "dh", "n", "n",
        "p", "ph", "b", "bh", "m", "y", "r", "r", "l", "l", "l", "v", "sh", "sh", "s", "h",
    ];

    // From अ (U+0904) to औ (U+0914), and the vowel signs from ा (U+093E) to ौ (U+094C).
    private static readonly string[] VowelLetters = ["a", "a", "aa", "i", "ee", "u", "oo", "ri", "li", "e", "e", "e", "ai", "o", "o", "o", "au"];
    private static readonly string[] VowelSigns = ["aa", "i", "ee", "u", "oo", "ri", "ri", "e", "e", "e", "ai", "o", "o", "o", "au"];

    private sealed class Syllable
    {
        public string Consonant = "";
        public string Vowel = "a";
        public bool Letter;     // a vowel letter, not a consonant
        public bool Inherent = true;
        public bool Dropped;
        public bool Nasal;
        public string Tail = "";
    }

    /// <summary>
    /// Hindi (Devanagari) and Punjabi (Gurmukhi) the way songs are written in Latin letters online: "प्यार" is
    /// "pyaar", "समझना" "samajhna", "ਦਿਲ" "dil". The "a" every consonant carries is dropped where Hindi drops it.
    /// Other text is kept.
    /// The dropped "a" follows the usual rule (the end of a word, and between a vowel and a consonant with its own
    /// vowel), which misses some words borrowed from Sanskrit; <paramref name="known"/> spells the words it knows, as
    /// the server does from its word list.
    /// </summary>
    public static string Indic(string text, Func<string, string?>? known = null)
    {
        var result = new StringBuilder();
        var word = new StringBuilder();
        var original = new StringBuilder();
        var punjabi = false;
        // One form for the letters with a dot below: the letter and the dot, as Unicode normalizes them.
        foreach (var c in text.Normalize() + " ")
        {
            // Gurmukhi's letters sit where Devanagari's do, 0x100 further on; its own signs are read as Devanagari's.
            var d = c switch
            {
                'ੰ' => 'ं',
                'ੲ' or 'ੳ' => 'अ',
                >= '਀' and <= '੯' => (char)(c - 0x100),
                _ => c,
            };
            if (d is (>= 'ँ' and <= 'ॏ') or 'ੱ' || (word.Length > 0 && d is '\u200C' or '\u200D'))
            {
                word.Append(d);
                original.Append(c);
                punjabi |= c is >= '਀' and <= '੿';
                continue;
            }

            result.Append((original.Length > 0 ? known?.Invoke(original.ToString()) : null) ?? Word(word.ToString(), punjabi));
            word.Clear();
            original.Clear();
            punjabi = false;
            result.Append(d switch
            {
                '।' or '॥' => ".",
                >= '०' and <= '९' => ((char)('0' + (d - '०'))).ToString(),
                'ॐ' => "om",
                _ => d.ToString(),
            });
        }

        return result.ToString(0, result.Length - 1);
    }

    private static string Word(string word, bool punjabi)
    {
        var syllables = new List<Syllable>();
        var doubled = false;
        foreach (var c in word)
        {
            var last = syllables.Count > 0 ? syllables[^1] : null;
            switch (c)
            {
                case >= 'क' and <= 'ह':
                    var consonant = Consonants[c - 'क'];
                    // ज्ञ is said "gy": "ज्ञान" "gyaan".
                    if (c == 'ञ' && last is { Consonant: "j", Inherent: false, Vowel: "" })
                    {
                        last.Consonant = "g";
                        consonant = "y";
                    }

                    // Punjabi's addak doubles the consonant after it: "ਪੱਕਾ" "pakka", "ਪੱਥਰ" "patthar".
                    syllables.Add(new Syllable { Consonant = doubled ? consonant[0] + consonant : consonant });
                    doubled = false;
                    break;
                case '\u093C' when last is { Letter: false }:
                    // A dot below makes a sound from Persian or Arabic: "ज़िंदगी" "zindagi".
                    last.Consonant = last.Consonant switch { "k" => "q", "kh" => "kh", "g" => "gh", "j" => "z", "d" => "r", "dh" => "rh", "ph" => "f", "s" => "sh", var other => other };
                    break;
                case >= 'ा' and <= 'ौ' when last is not null:
                    last.Vowel = VowelSigns[c - 'ा'];
                    last.Inherent = false;
                    break;
                case '्' when last is not null:
                    last.Vowel = "";
                    last.Inherent = false;
                    break;
                case 'ँ' or 'ं' when last is not null:
                    last.Nasal = true;
                    break;
                case 'ः' when last is not null:
                    last.Tail += "h";
                    break;
                case >= 'ऄ' and <= 'औ':
                    syllables.Add(new Syllable { Letter = true, Vowel = VowelLetters[c - 'ऄ'] });
                    break;
                case 'ੱ':
                    doubled = true;
                    break;
            }
        }

        // The carried "a" goes at the end of a word of more than one sound, unless a cluster comes before it ("मित्र"
        // "mitra"), and, from the end back, between a vowel and a consonant with one: "समझना" "samajhna"; not after a
        // nasal, which closes the sound before: "ज़िंदगी" "zindagi".
        var n = syllables.Count;
        for (var i = 1; i < n; i++)
        {
            // Punjabi's ਹਿ after a consonant is said "eh": "ਰਹਿ" "reh", "ਜ਼ਹਿਰ" "zehr", "ਪਹਿਲਾਂ" "pehlan".
            if (punjabi && syllables[i] is { Consonant: "h", Vowel: "i", Letter: false } && syllables[i - 1] is { Letter: false, Inherent: true })
            {
                syllables[i - 1].Vowel = "e";
                syllables[i - 1].Inherent = false;
                syllables[i].Dropped = true;
            }
        }

        bool Carried(Syllable s) => !s.Letter && s.Inherent;
        bool Voiced(Syllable s) => s.Letter || (s.Vowel.Length > 0 && !s.Dropped);
        if (n > 1 && Carried(syllables[^1]) && syllables[^2].Vowel.Length > 0)
        {
            syllables[^1].Dropped = true;
        }

        for (var i = n - 2; i >= 1; i--)
        {
            if (Carried(syllables[i]) && Voiced(syllables[i - 1]) && !syllables[i - 1].Nasal && !syllables[i + 1].Letter && Voiced(syllables[i + 1]))
            {
                syllables[i].Dropped = true;
            }
        }

        var result = new StringBuilder();
        for (var i = 0; i < n; i++)
        {
            var s = syllables[i];
            var vowel = s.Dropped ? "" : s.Vowel;
            if (i == n - 1)
            {
                // Long vowels at the end of a word are written short: "मेरा" "mera", "तेरी" "teri", "तू" "tu"; "में" "mein".
                // Punjabi writes its final "ਨੂੰ" "nu", "ਤੈਨੂੰ" "tainu", Hindi "हूँ" "hoon".
                vowel = vowel switch { "aa" => "a", "ee" => "i", "oo" when s.Nasal => punjabi ? "u" : "oon", "oo" => "u", "e" when s.Nasal => "ei", var other => other };
                if (s.Nasal && s.Vowel == "oo")
                {
                    result.Append(s.Consonant).Append(vowel).Append(s.Tail);
                    continue;
                }
            }
            else if (syllables[i + 1].Letter && vowel is "i" or "ee")
            {
                // An "i" before a vowel glides into it: "ਕਿਉਂ" "kiyun", "ਦੁਨੀਆ" "duniya", "लिए" "liye".
                vowel = "iy";
            }

            result.Append(s.Consonant).Append(vowel);
            if (s.Nasal)
            {
                // Before p, b and m the nasal is said "m": "चंपा" "champa".
                result.Append(i + 1 < n && syllables[i + 1].Consonant is ['p' or 'b' or 'm', ..] ? "m" : "n");
            }

            result.Append(s.Tail);
        }

        return result.ToString();
    }

    private static bool IsHangul(char c) => c is >= '가' and <= '힣';

    private static readonly string[] Initials = ["g", "kk", "n", "d", "tt", "r", "m", "b", "pp", "s", "ss", "", "j", "jj", "ch", "k", "t", "p", "h"];
    private static readonly string[] Vowels = ["a", "ae", "ya", "yae", "eo", "e", "yeo", "ye", "o", "wa", "wae", "oe", "yo", "u", "wo", "we", "wi", "yu", "eu", "ui", "i"];
    // Each final consonant at the end of a word or before another consonant, and carried over to a next syllable that
    // starts with a vowel.
    private static readonly string[] Finals = ["", "k", "k", "k", "n", "n", "n", "t", "l", "k", "m", "l", "l", "l", "p", "l", "m", "p", "p", "t", "t", "ng", "t", "t", "k", "t", "p", "t"];
    // A silent ㅎ is dropped: 좋아 "joa", 괜찮아 "gwaenchana", 싫어 "sireo".
    private static readonly string[] Carried = ["", "g", "kk", "ks", "n", "nj", "n", "d", "r", "lg", "lm", "lb", "ls", "lt", "lp", "r", "m", "b", "ps", "s", "ss", "ng", "j", "ch", "k", "t", "p", ""];

    /// <summary>
    /// Korean in the Revised Romanization, as it is said where two syllables of a word meet: "감사합니다" is
    /// "gamsahamnida", "같이" is "gachi". Other text is kept.
    /// shortcut: compounds that add a sound the spelling does not show (솜이불 "somnibul") come out as spelled; that needs a word list.
    /// </summary>
    public static string Hangul(string text)
    {
        var result = new System.Text.StringBuilder();
        string? changed = null;
        for (var i = 0; i < text.Length; i++)
        {
            if (!IsHangul(text[i]))
            {
                result.Append(text[i]);
                changed = null;
                continue;
            }

            var syllable = text[i] - '가';
            var final = syllable % 28;
            result.Append(changed ?? Initials[syllable / 588]).Append(Vowels[syllable / 28 % 21]);
            changed = null;
            if (i + 1 < text.Length && IsHangul(text[i + 1]))
            {
                var next = text[i + 1] - '가';
                (var coda, changed) = Meet(final, next / 588, next / 28 % 21);
                result.Append(coda);
            }
            else
            {
                result.Append(Finals[final]);
            }
        }

        return result.ToString();
    }

    // How a syllable's last consonant and the next syllable's first one are said together: the last one, and the next
    // one when it changes. Indexes are Unicode's: final 6 ㄶ, 7 ㄷ, 15 ㅀ, 22 ㅈ, 23 ㅊ, 25 ㅌ, 27 ㅎ; initial 0 ㄱ,
    // 2 ㄴ, 3 ㄷ, 5 ㄹ, 6 ㅁ, 11 ㅇ (none), 12 ㅈ, 18 ㅎ; vowel 20 ㅣ.
    private static (string Final, string? Initial) Meet(int final, int initial, int vowel)
    {
        if (final == 0)
        {
            return ("", null);
        }

        if (initial == 11)
        {
            // ㄷ and ㅌ before 이 are said ㅈ and ㅊ: 같이 "gachi".
            return final is 7 or 25 && vowel == 20 ? ("", final == 7 ? "j" : "ch") : ("", Carried[final]);
        }

        // ㅎ makes ㄱ, ㄷ, ㅈ next to it aspirated: 좋다 "jota", 많고 "manko", 축하 "chuka".
        var withH = final is 6 or 15 or 27;
        var rest = final switch { 6 => "n", 15 => "l", _ => "" };
        if (withH && initial is 0 or 3 or 12)
        {
            return (rest, initial switch { 0 => "k", 3 => "t", _ => "ch" });
        }

        if (withH)
        {
            // 놓는 "nonneun", 싫네 "sille".
            return initial == 2 ? (final == 15 ? ("l", "l") : ("n", null)) : (rest, null);
        }

        var sound = Finals[final];
        if (initial == 18 && sound is "k" or "t" or "p")
        {
            return ("", final is 22 or 23 ? "ch" : sound);
        }

        // ㄴ and ㄹ together are said ㄹㄹ: 신라 "silla", 설날 "seollal".
        if ((sound == "n" && initial == 5) || (sound == "l" && initial is 2 or 5))
        {
            return ("l", "l");
        }

        // Stops before ㄴ or ㅁ are said through the nose: 합니다 "hamnida", 먹는 "meongneun", 있는 "inneun".
        var nasal = sound switch { "k" => "ng", "t" => "n", "p" => "m", _ => sound };
        if (initial is 2 or 6)
        {
            return (nasal, null);
        }

        // ㄹ after any other consonant is said ㄴ: 종로 "jongno", 국립 "gungnip".
        return initial == 5 ? (nasal, "n") : (sound, null);
    }
}
