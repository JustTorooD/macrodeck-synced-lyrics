using System.Globalization;
using System.Text.RegularExpressions;

namespace SpotifyLyrics;

/// <summary>One sung word: when it starts and ends, in seconds, and its text.</summary>
public sealed record LyricWord(double Start, double End, string Text);

/// <summary>
/// A line's main words, and its ad-libs (the words in parentheses). Either can be empty. Words and AdLibWords hold
/// each word's own timing when the source has it, else null. Reading is the line in Latin letters, ad-libs in
/// parentheses, when the source gives one for a line in another script; else empty.
/// </summary>
public sealed record LyricText(string Main, string AdLib, IReadOnlyList<LyricWord>? Words = null, IReadOnlyList<LyricWord>? AdLibWords = null, string Reading = "")
{
    public static LyricText Empty { get; } = new("", "");
}

public sealed record LyricLine(double Time, LyricText Text);

public sealed record LyricsUpload(string Title, string Artist, double Duration, string Synced);

/// <summary>
/// Timed lyrics one source has for the song, already checked to be this song at this length. Votes is how many
/// separate uploads behind it keep this timing: lrclib's community uploads each count, any other source counts once.
/// </summary>
public sealed record LyricsCandidate(string Source, IReadOnlyList<LyricLine> Lines, int Votes = 1);

/// <summary>
/// The lines around the current one, how far the slide to it has come (0 to 1),
/// how far the Spotify logo has replaced the lines (0 lyrics, 1 logo), and the song's position while the current
/// line's words are being sung (-1 once they all have been, or when the line has no word timing).
/// </summary>
public sealed record LyricsFrame(LyricText Outgoing, LyricText Previous, LyricText Current, LyricText Next, double Progress, double Logo = 0, double Clock = -1)
{
    public const double LogoSeconds = 0.6;

    /// <summary>Moves the logo amount toward its target by the time that has passed.</summary>
    public static double StepLogo(double logo, bool playing, TimeSpan elapsed)
    {
        var step = elapsed.TotalSeconds / LogoSeconds;
        return playing ? Math.Max(0, logo - step) : Math.Min(1, logo + step);
    }

    public static LyricsFrame Message(string text) => new(LyricText.Empty, LyricText.Empty, new(text, ""), LyricText.Empty, 1);
}

public static partial class Lyrics
{
    public const double SlideSeconds = 0.6;
    public const string Instrumental = "♪";

    // How long a sung word takes to grow, and to settle back after its end (see DESIGN.md, Motion).
    public const double WordGrowSeconds = 0.15;
    public const double WordSettleSeconds = 0.3;

    // The most words a line can have to be drawn word by word: each row of the widget has this many word slots.
    public const int MaxWordsByWord = 16;

    // Ad-libs under a line are short, and a line with both at full length would pass Macro Deck's 64 KB update limit.
    public const int MaxAdLibWordsByWord = 8;

    [GeneratedRegex(@"\[(\d+):(\d+(?:\.\d+)?)\]")]
    private static partial Regex Stamp();

    [GeneratedRegex(@"\(([^()]+)\)")]
    private static partial Regex Parentheses();

    [GeneratedRegex(@"\s+(?=[,.;:!?])|(?<=\s)\s+")]
    private static partial Regex ExtraSpace();

    /// <summary>
    /// Lines with their timed pieces (words or syllables, in seconds), sorted by time. A piece that neither ends nor
    /// the next one starts with a space is part of the same word, as lrc.red and Unison split "e" + "nough".
    /// </summary>
    public static IReadOnlyList<LyricLine> FromLines(IEnumerable<(double Seconds, string Text, IEnumerable<(double Start, double End, string Text)>? Pieces)> lines) =>
        [.. lines.Select(l =>
            {
                var text = Split(l.Text.Trim());
                return new LyricLine(l.Seconds, l.Pieces is null ? text : text with
                {
                    Words = Words(l.Pieces, text.Main),
                    AdLibWords = text.AdLib.Length > 0 ? Words(l.Pieces, text.AdLib, adLib: true) : null,
                });
            })
            .OrderBy(l => l.Time)];

    /// <summary>
    /// The main words of a line from its timed pieces, leaving out what is in parentheses; with <paramref name="adLib"/>,
    /// only what is in parentheses (the ad-libs). Null when the pieces do not spell <paramref name="text"/>, so a source
    /// whose words and line disagree shows the line only.
    /// </summary>
    public static IReadOnlyList<LyricWord>? Words(IEnumerable<(double Start, double End, string Text)> pieces, string text, bool adLib = false)
    {
        var words = new List<LyricWord>();
        var depth = 0;
        var open = false;
        // An opening quote or bracket timed on its own waits for the word it opens.
        var lead = "";
        foreach (var (start, end, raw) in pieces)
        {
            var kept = new System.Text.StringBuilder();
            foreach (var c in raw)
            {
                if (c is '(' or '（' || (c is ')' or '）' && depth > 0))
                {
                    depth += c is '(' or '（' ? 1 : -1;
                    // Each parenthesis ends an ad-lib word, so "(oh)(yeah)" is two.
                    kept.Append(adLib ? " " : "");
                }
                else if ((depth == 0) != adLib)
                {
                    kept.Append(c);
                }
            }

            var piece = kept.ToString();
            // Chinese and Japanese write no spaces, and their sources time a character at a time: each is a word of its
            // own, or the whole line would be one word too long to show, cut to "...".
            var glued = open && words.Count > 0 && piece.Length > 0 && !char.IsWhiteSpace(piece[0])
                && !IsCjk(piece[0]) && !IsCjk(words[^1].Text[^1]);
            var word = piece.Trim();
            // A censored word ("****") or "&" is a word of its own, not punctuation of the word before.
            var isWord = word.Any(char.IsLetterOrDigit) || word.Contains('*') || word == "&";
            // Quotes and brackets at the start of the line or after a space open the next word: glued to the word before,
            // "hello, "hello"" lit up as one word.
            var opening = !isWord && word.Length > 0 && word.All(c => Openers.Contains(c))
                && (words.Count == 0 || !open || char.IsWhiteSpace(piece[0]));
            if (opening)
            {
                lead += word;
                open = false;
                continue;
            }

            if (word.Length > 0)
            {
                if (lead.Length == 0 && (glued || (words.Count > 0 && !isWord)))
                {
                    // A syllable or trailing punctuation joins the word before it.
                    words[^1] = new LyricWord(words[^1].Start, Math.Max(words[^1].End, end), words[^1].Text + word);
                }
                else if (isWord)
                {
                    words.Add(new LyricWord(start, Math.Max(start, end), lead + word));
                    lead = "";
                }
            }

            open = word.Length > 0 ? !char.IsWhiteSpace(piece[^1]) : open && piece.Length == 0;
        }

        if (lead.Length > 0 && words.Count > 0)
        {
            words[^1] = words[^1] with { Text = words[^1].Text + lead };
        }

        return words.Count > 0 && Letters(string.Concat(words.Select(w => w.Text))) == Letters(text) ? words : null;
    }

    // Marks that open what follows them; a comma or "!" after a space (French spacing) still closes the word before.
    private const string Openers = "\"'“‘«„¿¡([{「『";

    /// <summary>A Chinese character, or Japanese kana or kanji: scripts written without spaces between words.</summary>
    public static bool IsCjk(char c) =>
        c is (>= '぀' and <= 'ヿ') or (>= '㐀' and <= '䶿') or (>= '一' and <= '鿿') or (>= '豈' and <= '﫿');

    /// <summary>
    /// Words split into at most <paramref name="rows"/> rows of about equal length, for a line drawn word by word.
    /// Fewer rows when there are fewer words.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<LyricWord>> Rows(IReadOnlyList<LyricWord> words, int rows)
    {
        var total = words.Sum(w => w.Text.Length + 1.0);
        var result = new List<IReadOnlyList<LyricWord>>();
        var row = new List<LyricWord>();
        double seen = 0;
        foreach (var word in words)
        {
            // A word goes on the next row once its middle passes this row's share of the text.
            if (row.Count > 0 && result.Count < rows - 1 && seen + ((word.Text.Length + 1) / 2.0) > total * (result.Count + 1) / rows)
            {
                result.Add(row);
                row = [];
            }

            row.Add(word);
            seen += word.Text.Length + 1;
        }

        if (row.Count > 0)
        {
            result.Add(row);
        }

        return result;
    }

    /// <summary>
    /// Rows for a line's main words in a layout of <paramref name="rows"/> rows: one while the line is no wider than a
    /// row of its ad-libs (at <paramref name="size"/> of the main text), since the ad-libs are then what needs the room,
    /// so a short "I do" never becomes "I" over "do".
    /// </summary>
    public static int MainRows(LyricText text, int rows, double size) =>
        rows > 1 && text.AdLib.Length > 0 && text.Main.Length <= text.AdLib.Length * size / Math.Min(2, text.AdLibWords?.Count ?? 2) ? 1 : rows;

    /// <summary>
    /// Rows for a line's ad-libs drawn word by word: one while they are no wider than a row of the main line, the same
    /// way round; two at most, as the subtitle wraps to two lines at most.
    /// </summary>
    public static int AdLibRows(LyricText text, int rows, double size) =>
        rows <= 1 || text.AdLib.Length * size <= (double)text.Main.Length / MainRows(text, rows, size) ? 1 : Math.Min(2, text.AdLibWords?.Count ?? 1);

    /// <summary>Whether <paramref name="colour"/> is #rrggbb or #rrggbbaa.</summary>
    public static bool IsColour(string colour) => HexColour().IsMatch(colour);

    [GeneratedRegex("^#([0-9a-fA-F]{6}|[0-9a-fA-F]{8})$")]
    private static partial Regex HexColour();

    /// <summary>How much bigger a word is drawn at this point in the song: it grows as it is sung, then settles back.</summary>
    public static double WordGrowth(LyricWord word, double clock)
    {
        if (clock < word.Start)
        {
            return 0;
        }

        static double EaseOut(double t) => 1 - Math.Pow(1 - Math.Clamp(t, 0, 1), 3);
        return clock < word.End
            ? EaseOut((clock - word.Start) / WordGrowSeconds)
            : EaseOut((clock - word.Start) / WordGrowSeconds) * (1 - EaseOut((clock - word.End) / WordSettleSeconds));
    }

    /// <summary>
    /// Lines of a TTML document (Apple Music's format, used by Unison): one per paragraph, at its begin time.
    /// Background vocals become ad-libs. Paragraphs without a readable begin time are left out.
    /// </summary>
    public static IReadOnlyList<LyricLine> ParseTtml(string ttml)
    {
        var document = System.Xml.Linq.XDocument.Parse(ttml, System.Xml.Linq.LoadOptions.PreserveWhitespace);
        return FromLines(document.Descendants().Where(e => e.Name.LocalName == "p")
            .Select(p => (Seconds: TtmlSeconds((string?)p.Attribute("begin")), Text: TtmlText(p), Pieces: TtmlPieces(p)))
            .Where(l => l.Seconds is not null)
            .Select(l => (l.Seconds!.Value, l.Text, l.Pieces.Count > 0 ? (IEnumerable<(double, double, string)>?)l.Pieces : null)));

        // Timed spans in order, each with the space that follows it. Background vocals are put in parentheses, as in
        // TtmlText, so they become the ad-lib's words.
        static List<(double, double, string)> TtmlPieces(System.Xml.Linq.XElement element)
        {
            var pieces = new List<(double Start, double End, string Text)>();
            Walk(element);
            return pieces;

            void Walk(System.Xml.Linq.XElement parent)
            {
                foreach (var node in parent.Nodes())
                {
                    if (node is System.Xml.Linq.XText text && pieces.Count > 0)
                    {
                        pieces[^1] = pieces[^1] with { Text = pieces[^1].Text + text.Value };
                    }
                    else if (node is System.Xml.Linq.XElement background && IsBackground(background))
                    {
                        var first = pieces.Count;
                        Walk(background);
                        if (pieces.Count > first && !TtmlText(background).Trim().StartsWith('('))
                        {
                            pieces[first] = pieces[first] with { Text = " (" + pieces[first].Text };
                            pieces[^1] = pieces[^1] with { Text = pieces[^1].Text.TrimEnd() + ") " };
                        }
                    }
                    else if (node is System.Xml.Linq.XElement span)
                    {
                        if (span.Elements().Any())
                        {
                            Walk(span);
                        }
                        else if (TtmlSeconds((string?)span.Attribute("begin")) is { } start)
                        {
                            pieces.Add((start, TtmlSeconds((string?)span.Attribute("end")) ?? start, span.Value));
                        }
                    }
                }
            }
        }

        static string TtmlText(System.Xml.Linq.XElement element) => string.Concat(element.Nodes().Select(node => node switch
        {
            System.Xml.Linq.XText text => text.Value,
            System.Xml.Linq.XElement span when IsBackground(span)
                => TtmlText(span).Trim() is { Length: > 0 } bg && !bg.StartsWith('(') ? $" ({bg}) " : $" {TtmlText(span)} ",
            System.Xml.Linq.XElement span => TtmlText(span),
            _ => "",
        })).ReplaceLineEndings(" ");

        static bool IsBackground(System.Xml.Linq.XElement span) => span.Attributes().Any(a => a.Name.LocalName == "role" && a.Value == "x-bg");
    }

    /// <summary>
    /// Text colours that stay readable (WCAG AA, 4.5:1) on a background the user picked: the stronger of near-white
    /// and near-black for the main line, and the softest grey that still passes for the lines around it.
    /// Null for "transparent", a mostly see-through colour, or an unreadable value, where the colour behind is unknown.
    /// </summary>
    public static (string Primary, string Secondary)? ReadableText(string background)
    {
        if (!IsColour(background)
            || (background.Length == 9 && Convert.ToInt32(background[7..9], 16) < 153))
        {
            return null;
        }

        // Pure white or pure black: for every colour one of them reaches 4.5:1 (near-black does not on mid greys).
        var light = Contrast("#ffffff", background) >= Contrast("#000000", background);
        string[] greys = light
            ? ["#a0a0a0", "#b4b4b4", "#c8c8c8", "#dcdcdc", "#ffffff"]
            : ["#666666", "#555555", "#444444", "#333333", "#000000"];
        return (light ? "#ffffff" : "#000000", greys.FirstOrDefault(g => Contrast(g, background) >= 4.5) ?? greys[^1]);
    }

    /// <summary>The WCAG contrast ratio of two #rrggbb colours (any alpha digits are ignored).</summary>
    public static double Contrast(string a, string b)
    {
        var (la, lb) = (Luminance(a), Luminance(b));
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);

        static double Luminance(string hex)
        {
            double Channel(int at)
            {
                var c = Convert.ToInt32(hex.Substring(at, 2), 16) / 255.0;
                return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
            }

            return (0.2126 * Channel(1)) + (0.7152 * Channel(3)) + (0.0722 * Channel(5));
        }
    }

    /// <summary>"01:02:03.456", "02:03.456", "3.456" or "3.456s" in seconds; null when unreadable.</summary>
    public static double? TtmlSeconds(string? clock)
    {
        if (clock is null)
        {
            return null;
        }

        double total = 0;
        foreach (var part in clock.TrimEnd('s').Split(':'))
        {
            if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
            {
                return null;
            }

            total = (total * 60) + value;
        }

        return total;
    }

    /// <summary>
    /// Lines sorted by time. One LRC line may carry several timestamps. When most Chinese or Japanese lines end in
    /// their romaji or translation in parentheses, as "ゆびきり (Yubikiri)", that is the line's reading, not an ad-lib.
    /// </summary>
    public static IReadOnlyList<LyricLine> Parse(string lrc)
    {
        var stamped = Stamped(lrc).Select(l => (l.Time, l.Text, Reading: ReadingOf(l.Text))).ToList();
        var cjk = stamped.Count(l => l.Text.Any(IsCjk));
        var readings = cjk > 0 && stamped.Count(l => l.Reading is not null) * 2 >= cjk;
        return [.. stamped.Select(l => new LyricLine(l.Time, readings && l.Reading is { } r ? Split(r.Main) with { Reading = r.Reading } : Split(l.Text)))];
    }

    // Each timestamp of each line with the line's text, sorted by time.
    private static IEnumerable<(double Time, string Text)> Stamped(string lrc) =>
        lrc.Split('\n')
            .SelectMany(raw =>
            {
                var text = Stamp().Replace(raw, "").Trim();
                return Stamp().Matches(raw).Select(m => (
                    Time: (int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * 60) + double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture),
                    Text: text));
            })
            .OrderBy(l => l.Time);

    // The line before its last part in Latin letters in parentheses, and that part; null when it has none. An ad-lib like
    // "(yeah)" looks the same, so Parse takes these only when most lines have one.
    private static (string Main, string Reading)? ReadingOf(string text)
    {
        for (var at = text.IndexOf('('); at >= 0; at = text.IndexOf('(', at + 1))
        {
            var before = text[..at].Trim();
            var after = text[(at + 1)..];
            // At least a letter for each character of the line: "(Yubikiri)" reads "ゆびきり", "(yeah)" is an echo.
            if (before.Any(IsCjk) && !after.Any(IsCjk) && after.Count(char.IsLetter) >= before.Count(IsCjk))
            {
                var reading = after.Count(c => c == ')') > after.Count(c => c == '(') ? after[..after.LastIndexOf(')')] : after;
                // Some uploads wrote the reading over the line's own closing parenthesis: "あなたがいい（いい (... (ii))".
                var open = before.Count(c => c is '(' or '（') - before.Count(c => c is ')' or '）');
                return (before + new string('）', Math.Max(0, open)), reading.Trim());
            }
        }

        return null;
    }

    /// <summary>
    /// The song's title in its original script from the artist's recordings near its length (title, milliseconds off),
    /// else <paramref name="title"/>. A prolific artist has several songs within a second of each other, so the closest
    /// is taken only when it is clearly closer than any other title. Only a title in another script, judged by its
    /// letters ("Don’t" is Latin): a Latin one is the player's own or another song ("Nothing Without You" for "Blinding Lights").
    /// </summary>
    public static string OriginalTitle(string title, IEnumerable<(string Title, double Off)> recordings)
    {
        var near = recordings.Where(r => r.Title.Length > 0).OrderBy(r => r.Off).ToList();
        return near is [var best, ..] && best.Off <= 1000 && !best.Title.Where(char.IsLetter).All(c => c < 'ʰ')
            && near.FirstOrDefault(r => !string.Equals(r.Title, best.Title, StringComparison.OrdinalIgnoreCase)) is var other
            && (other.Title is null || other.Off >= 2 * best.Off)
                ? best.Title
                : title;
    }

    /// <summary>
    /// Readings for lines that have none, from another source's line with the same words: an lrclib upload with romaji
    /// can lend them to word-timed lyrics picked from another source.
    /// </summary>
    public static IReadOnlyList<LyricLine> BorrowReadings(IReadOnlyList<LyricLine> lines, IEnumerable<IReadOnlyList<LyricLine>> others)
    {
        var readings = others.SelectMany(o => o)
            .Where(l => l.Text.Reading.Length > 0 && Letters(l.Text.Main).Length > 0)
            .GroupBy(l => Letters(l.Text.Main))
            .ToDictionary(g => g.Key, g => g.First().Text.Reading);
        return readings.Count == 0
            ? lines
            : [.. lines.Select(l => l.Text.Reading.Length == 0 && readings.TryGetValue(Letters(l.Text.Main), out var r) ? l with { Text = l.Text with { Reading = r } } : l)];
    }

    /// <summary>
    /// The lines to show in Latin letters: a line's reading in place of its text, and Korean spelled out by rule.
    /// A line with neither stays as it is.
    /// </summary>
    public static IReadOnlyList<LyricLine> Romanized(IReadOnlyList<LyricLine> lines) =>
        [.. lines.Select(l => l.Text.Reading.Length > 0
            ? l with { Text = Split(l.Text.Reading) }
            : (l.Text.Main + l.Text.AdLib).Any(IsHangul)
                ? l with
                {
                    Text = l.Text with
                    {
                        Main = Hangul(l.Text.Main),
                        AdLib = Hangul(l.Text.AdLib),
                        Words = l.Text.Words?.Select(w => w with { Text = Hangul(w.Text) }).ToList(),
                        AdLibWords = l.Text.AdLibWords?.Select(w => w with { Text = Hangul(w.Text) }).ToList(),
                    },
                }
                : l)];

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

    /// <summary>
    /// NetEase Cloud Music's lyrics: word by word from its YRC when it has one, else its LRC lines. Without the credits
    /// it opens with ("词：...", "Title - Artist"), and none for a song it marks as music without words. Its romaji
    /// are not used: they come a syllable at a time ("ko n se i ki"), with no word breaks.
    /// </summary>
    public static IReadOnlyList<LyricLine> ParseNetease(string lrc, string yrc)
    {
        // Its words sometimes drop the space between two ("how" + "to"); its LRC line with the same words keeps it.
        var spaced = lrc.Split('\n')
            .Select(raw => Stamp().Replace(raw, "").Trim())
            .Where(t => Letters(t).Length > 0)
            .GroupBy(Letters)
            .ToDictionary(g => g.Key, g => g.First());
        var timed = yrc.Split('\n')
            .Select(raw => YrcLine().Match(raw.TrimEnd('\r')))
            .Where(m => m.Success)
            .Select(m =>
            {
                var body = m.Groups[2].Value;
                var marks = YrcWord().Matches(body);
                var pieces = marks.Select((w, i) => (
                    Start: long.Parse(w.Groups[1].Value, CultureInfo.InvariantCulture) / 1000.0,
                    End: (long.Parse(w.Groups[1].Value, CultureInfo.InvariantCulture) + long.Parse(w.Groups[2].Value, CultureInfo.InvariantCulture)) / 1000.0,
                    Text: body[(w.Index + w.Length)..(i + 1 < marks.Count ? marks[i + 1].Index : body.Length)]))
                    .ToList();
                var said = string.Concat(pieces.Select(p => p.Text));
                var text = spaced.GetValueOrDefault(Letters(said)) ?? said;
                return (Time: long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) / 1000.0, Text: text, Pieces: (IEnumerable<(double, double, string)>?)Spaced(pieces, text));
            })
            .OrderBy(l => l.Time)
            .ToList();
        var lines = timed.Count > 0 ? FromLines(timed) : Parse(lrc);
        return lines.Any(l => l.Text.Main.StartsWith("纯音乐，请欣赏", StringComparison.Ordinal))
            ? []
            : [.. lines.SkipWhile(l => l.Text.Main is "" or Instrumental || Credit().IsMatch(l.Text.Main))];
    }

    // The pieces with a space added after each one that ends a word in text; unchanged when they spell other words.
    private static List<(double Start, double End, string Text)> Spaced(List<(double Start, double End, string Text)> pieces, string text)
    {
        var result = new List<(double Start, double End, string Text)>(pieces.Count);
        var at = 0;
        foreach (var piece in pieces)
        {
            foreach (var c in piece.Text.Where(c => !char.IsWhiteSpace(c)))
            {
                while (at < text.Length && char.IsWhiteSpace(text[at]))
                {
                    at++;
                }

                if (at == text.Length || text[at] != c)
                {
                    return pieces;
                }

                at++;
            }

            result.Add(at < text.Length && char.IsWhiteSpace(text[at]) && !piece.Text.EndsWith(' ') ? piece with { Text = piece.Text + " " } : piece);
        }

        return result;
    }

    [GeneratedRegex(@"^\[(\d+),\d+\](.*)$")]
    private static partial Regex YrcLine();

    [GeneratedRegex(@"\((\d+),(\d+),-?\d+\)")]
    private static partial Regex YrcWord();

    [GeneratedRegex(@"^[^:：]{1,20}[:：]|\s-\s")]
    private static partial Regex Credit();

    /// <summary>
    /// The upload to show: of the timing most uploads for this recording agree on, the one with the most ad-libs.
    /// The duration alone is not enough, because lyrics timed for a sped up version are uploaded under it too.
    /// Null when no upload is for this recording: a search also returns the artist's other songs, never shown.
    /// </summary>
    public static LyricsUpload? Best(IEnumerable<LyricsUpload> uploads, string title, string artist, double seconds) =>
        BestWithVotes(uploads, title, artist, seconds)?.Upload;

    /// <summary>The upload <see cref="Best"/> picks, with how many separate uploads keep its timing.</summary>
    public static (LyricsUpload Upload, int Votes)? BestWithVotes(IEnumerable<LyricsUpload> uploads, string title, string artist, double seconds)
    {
        var candidates = uploads
            // A length of 0 means Windows has not reported one yet, so it cannot rule anything out.
            .Where(u => (seconds <= 0 || Math.Abs(u.Duration - seconds) <= 3) && SameSong(u, title, artist))
            // The same lines at the same times are one upload copied around, not uploaders agreeing: count each once.
            // Copies differ in tags and spacing, so compare what would be shown.
            .OrderByDescending(u => string.Equals(u.Title, title, StringComparison.OrdinalIgnoreCase))
            .Select(u => (Upload: u, Lines: Parse(u.Synced)))
            .DistinctBy(u => string.Join('\n', u.Lines.Select(l => FormattableString.Invariant($"{l.Time:0.00}|{l.Text}"))))
            .Select(u => (u.Upload, Times: u.Lines.Where(l => l.Text.Main != Instrumental).Select(l => l.Time).ToArray()))
            .Where(c => c.Times.Length > 0)
            .ToList();

        // Each upload with the ones that share its timing. With equal support: an upload under the player's own
        // title, then the one reaching nearest the song's end (an edit's lyrics that stop 23 s early miss the end),
        // then the one with more lines. Lines after the song's end belong to a longer version, so that ranks last.
        var cluster = candidates
            .Select(c => candidates.Where(o => SameTiming(c.Times, o.Times)).ToList())
            .OrderByDescending(c => c.Count)
            .ThenByDescending(c => c.Any(o => string.Equals(o.Upload.Title, title, StringComparison.OrdinalIgnoreCase)))
            .ThenBy(c => c.Min(o => EndGap(o.Times)))
            .ThenByDescending(c => c.Max(o => o.Times.Length))
            .FirstOrDefault() ?? [];
        return cluster
            .Select(c => c.Upload)
            .OrderByDescending(u => Parentheses().Count(u.Synced))
            .ThenBy(u => Math.Abs(u.Duration - seconds))
            .FirstOrDefault() is { } best ? (best, cluster.Count) : null;

        // Seconds from the last sung line to the song's end; unknown lengths and lines past the end rank last.
        double EndGap(double[] times) =>
            times.Length == 0 || seconds <= 0 ? double.MaxValue
            : times[^1] > seconds + 2 ? double.MaxValue / 2
            : seconds - times[^1];
    }

    /// <summary>Same title and at least one shared artist, ignoring case, punctuation, features and remaster tags.</summary>
    public static bool SameSong(LyricsUpload upload, string title, string artist) =>
        TitleKey(upload.Title) == TitleKey(title) && Artists(upload.Artist).Overlaps(Artists(artist));

    private static string TitleKey(string title) => Letters(Tags().Replace(title, ""));

    private static HashSet<string> Artists(string artist) =>
        [.. ArtistSeparators().Split(artist).Select(Letters).Where(a => a.Length > 0)];

    private static string Letters(string text) =>
        string.Concat(text.ToLowerInvariant().Where(char.IsLetterOrDigit));

    // "(feat. X)", "[with X]", " - Remastered 2011", "(Remastered 2011)" and " - From "Film"" style tags that one
    // service adds and another leaves out.
    [GeneratedRegex(@"[(\[](feat\.?|ft\.?|with)\s[^)\]]*[)\]]|\s*[(\[][^)\]]*\b(remaster(ed)?|mono|stereo|radio edit|single version|album version)\b[^)\]]*[)\]]|\s-\s.*\b(remaster(ed)?|mono|stereo|radio edit|single version|album version|from)\b.*$", RegexOptions.IgnoreCase)]
    private static partial Regex Tags();

    [GeneratedRegex(@",|&|;|/|\s(feat\.?|ft\.?|with|x|and)\s", RegexOptions.IgnoreCase)]
    private static partial Regex ArtistSeparators();

    /// <summary>
    /// The candidate most other sources keep time with. Any one source can be timed for another edit of the song
    /// or stop early, as KuGou did 40 s before the end, so agreement decides. When no two keep time, the words decide:
    /// a version whose lines barely appear in any other, nor in <paramref name="reference"/> (the original song's
    /// lyrics, for a remix), is another song's lyrics uploaded under this title. Null when there is none.
    /// </summary>
    public static LyricsCandidate? Pick(IReadOnlyList<LyricsCandidate> candidates, IReadOnlyList<LyricLine>? reference = null)
    {
        var usable = candidates.Where(c => c.Lines.Count > 0).ToList();
        // Sources split lines differently, so one version fitting the other's timing is enough to agree. Each upload
        // counts: KuGou and YouTube Music once had the 0:18 timing of a longer edit under the 1:54 "soak city (do it)",
        // against four lrclib uploads that kept its real 0:08.
        var scored = usable
            .Select(c => (Candidate: c, Agreeing: usable.Where(o => o != c && (Agree(c.Lines, o.Lines) || Agree(o.Lines, c.Lines))).ToList()))
            .Select(s => (s.Candidate, s.Agreeing, Support: s.Candidate.Votes - 1 + s.Agreeing.Sum(o => o.Votes)))
            .ToList();
        if (scored.Any(s => s.Agreeing.Count > 0))
        {
            // With support, the best text wins ties.
            return scored
                .OrderByDescending(s => s.Support)
                // Of versions that keep the same time, one with each word's timing can be drawn word by word.
                .ThenByDescending(s => s.Candidate.Lines.Count(l => l.Text.Words is not null) * 2 >= s.Candidate.Lines.Count(l => l.Text.Main != Instrumental))
                .ThenBy(s => Rank(s.Candidate.Source, ["deezer", "ytmusic", "lrcred", "unison", "lrclib", "netease", "kugou"]))
                .First().Candidate;
        }

        var others = (LyricsCandidate c) => usable.Where(o => o != c).Select(o => o.Lines).Append(reference ?? []);
        var words = usable.Select(c => (Candidate: c, Share: others(c).Max(o => TextShare(c.Lines, o)))).ToList();
        var trusted = words.Any(w => w.Share >= 0.5) ? words.Where(w => w.Share >= 0.3).Select(w => w.Candidate) : usable;
        // Without agreement, lrclib first, since several of its uploads already agree on its pick; then lrc.red,
        // matched to the exact recording by its length. Unison's answers carry no length, so they come late.
        return trusted.OrderBy(c => Rank(c.Source, ["lrclib", "lrcred", "deezer", "ytmusic", "unison", "netease", "kugou"])).FirstOrDefault();

        static int Rank(string source, string[] order) => Array.IndexOf(order, source) is >= 0 and var i ? i : order.Length;
    }

    /// <summary>
    /// Lines that another source has as an ad-lib at that time become the timed ad-lib of the line before them:
    /// KuGou, the only source with word timing for some songs, writes "(pop out)" as a line of its own and without
    /// parentheses. <paramref name="others"/> must keep time with <paramref name="lines"/>.
    /// </summary>
    public static IReadOnlyList<LyricLine> BorrowAdLibs(IReadOnlyList<LyricLine> lines, IEnumerable<IReadOnlyList<LyricLine>> others)
    {
        // An ad-lib can be sung anywhere until the next line of its source, and sources start lines up to a second apart.
        var adLibs = others
            .SelectMany(o => o.Select((l, i) => (From: l.Time - 1, To: (i + 1 < o.Count ? o[i + 1].Time : l.Time + 10) + 1, Words: WordKeys(l.Text.AdLib))))
            .Where(a => a.Words.Length > 0)
            .ToList();
        var result = new List<LyricLine>(lines.Count);
        foreach (var line in lines)
        {
            var words = WordKeys(line.Text.Main);
            if (result.Count > 0 && result[^1] is { Text: { AdLib.Length: 0, Main.Length: > 0 } and not { Main: Instrumental } } last
                && line.Text.AdLib.Length == 0 && words.Length > 0
                && adLibs.Any(a => line.Time >= a.From && line.Time <= a.To && SameWords(words, a.Words)))
            {
                result[^1] = last with { Text = last.Text with { AdLib = line.Text.Main, AdLibWords = line.Text.Words } };
                continue;
            }

            result.Add(line);
        }

        return result;

        // A censored word, "****" or "f**k", stands for any word.
        static string[] WordKeys(string text) =>
            [.. text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(w => w.Contains('*') ? "*" : Letters(w)).Where(k => k.Length > 0)];

        static bool SameWords(string[] a, string[] b) =>
            a.Length == b.Length && a.Zip(b).All(p => p.First == p.Second || p.First == "*" || p.Second == "*");
    }

    /// <summary>The share of one version's distinct lines that also appear in another, ignoring case and punctuation.</summary>
    public static double TextShare(IReadOnlyList<LyricLine> lyrics, IReadOnlyList<LyricLine> other)
    {
        var mine = Keys(lyrics);
        if (mine.Count == 0)
        {
            return 0;
        }

        var theirs = Keys(other);
        return mine.Count(theirs.Contains) / (double)mine.Count;

        // Short lines like "Oh" or "Yeah" appear in every song, so they say nothing about which song this is.
        static HashSet<string> Keys(IReadOnlyList<LyricLine> lines) =>
            [.. lines.Select(l => Letters(l.Text.Main)).Where(k => k.Length > 5)];
    }

    /// <summary>The title without version tags, "Song - X Remix" or "Song (Live)" becoming "Song"; the title when it has none.</summary>
    public static string BaseTitle(string title) => VersionTags().Replace(title, "").Trim() is { Length: > 0 } bare ? bare : title;

    [GeneratedRegex(@"\s-\s.*$|\s*[(\[][^)\]]*[)\]]")]
    private static partial Regex VersionTags();

    /// <summary>
    /// Whether lyrics from one source keep time with another's: most lines within a second, and not ending well before.
    /// Instrumental breaks are left out, because sources mark them differently.
    /// </summary>
    public static bool Agree(IReadOnlyList<LyricLine> lyrics, IReadOnlyList<LyricLine> reference)
    {
        var a = Sung(lyrics);
        var b = Sung(reference);
        return a.Length > 0 && b.Length > 0 && MatchShare(a, b, 1) >= 0.85 && a[^1] >= b[^1] - 10;

        static double[] Sung(IReadOnlyList<LyricLine> lines) =>
            [.. lines.Where(l => l.Text.Main != Instrumental).Select(l => l.Time)];
    }

    private static bool SameTiming(double[] a, double[] b) =>
        a.Length > 0 && b.Length > 0 && MatchShare(a, b, 0.75) >= 0.85 && MatchShare(b, a, 0.75) >= 0.85;

    private static double MatchShare(double[] a, double[] b, double seconds) =>
        a.Count(x => b.Any(y => Math.Abs(x - y) <= seconds)) / (double)a.Length;

    public static LyricText Split(string text)
    {
        if (text.Length == 0)
        {
            return new LyricText(Instrumental, "");
        }

        // Chinese and Japanese write parentheses full width.
        text = text.Replace('（', '(').Replace('）', ')');
        var adLib = string.Join(", ", Parentheses().Matches(text).Select(m => m.Groups[1].Value.Trim()));
        var main = ExtraSpace().Replace(Parentheses().Replace(text, " "), "").Trim();
        // Punctuation left over around a line of only ad-libs is not worth a line of its own.
        return new LyricText(adLib.Length > 0 && !main.Any(char.IsLetterOrDigit) ? "" : main, adLib);
    }

    /// <summary>
    /// An instrumental break after each word-timed line whose last word ends 6 s or more before the next line, or the
    /// song ends, so the sung line steps back instead of staying current through the music. Lines timed by their start
    /// only have no known end and are left as they are; the 6 s keep short pauses between lines from flickering.
    /// </summary>
    public static IReadOnlyList<LyricLine> WithBreaks(IReadOnlyList<LyricLine> lines)
    {
        var result = new List<LyricLine>(lines.Count);
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            result.Add(line);
            LyricWord[] timed = [.. line.Text.Words ?? [], .. line.Text.AdLibWords ?? []];
            var next = i + 1 < lines.Count ? lines[i + 1] : null;
            if (timed.Length > 0 && next?.Text.Main != Instrumental)
            {
                var end = timed.Max(w => w.End) + WordSettleSeconds;
                if (next is null || next.Time - end >= 6)
                {
                    result.Add(new LyricLine(end, new LyricText(Instrumental, "")));
                }
            }
        }

        return result;
    }

    public static LyricsFrame FrameAt(IReadOnlyList<LyricLine> lines, double seconds)
    {
        var index = -1;
        while (index + 1 < lines.Count && lines[index + 1].Time <= seconds)
        {
            index++;
        }

        var t = index < 0 ? 1 : Math.Clamp((seconds - lines[index].Time) / SlideSeconds, 0, 1);
        var eased = 1 - Math.Pow(1 - t, 3);
        // The song's position only while a word of this line is still growing or settling, so a finished line stops sending updates.
        LyricWord[] timed = index >= 0 ? [.. lines[index].Text.Words ?? [], .. lines[index].Text.AdLibWords ?? []] : Array.Empty<LyricWord>();
        var clock = timed.Length > 0 && seconds < timed.Max(w => w.End) + WordSettleSeconds ? seconds : -1;
        return new LyricsFrame(At(index - 2), At(index - 1), At(index), At(index + 1), eased, Clock: clock);

        // The slot just before the first line is the intro.
        LyricText At(int i) =>
            i == -1 ? new LyricText(Instrumental, "") : i >= 0 && i < lines.Count ? lines[i].Text : LyricText.Empty;
    }
}
