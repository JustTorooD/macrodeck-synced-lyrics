using System.Globalization;
using System.Text.RegularExpressions;

namespace SpotifyLyrics;

/// <summary>A line's main words, and its ad-libs (the words in parentheses). Either can be empty.</summary>
public sealed record LyricText(string Main, string AdLib)
{
    public static LyricText Empty { get; } = new("", "");
}

public sealed record LyricLine(double Time, LyricText Text);

public sealed record LyricsUpload(string Title, string Artist, double Duration, string Synced);

/// <summary>Timed lyrics one source has for the song, already checked to be this song at this length.</summary>
public sealed record LyricsCandidate(string Source, IReadOnlyList<LyricLine> Lines);

/// <summary>
/// The lines around the current one, how far the slide to it has come (0 to 1),
/// and how far the Spotify logo has replaced the lines (0 lyrics, 1 logo).
/// </summary>
public sealed record LyricsFrame(LyricText Outgoing, LyricText Previous, LyricText Current, LyricText Next, double Progress, double Logo = 0)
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

    [GeneratedRegex(@"\[(\d+):(\d+(?:\.\d+)?)\]")]
    private static partial Regex Stamp();

    [GeneratedRegex(@"\(([^()]+)\)")]
    private static partial Regex Parentheses();

    [GeneratedRegex(@"\s+(?=[,.;:!?])|(?<=\s)\s+")]
    private static partial Regex ExtraSpace();

    /// <summary>Lines from a source that already split them, sorted by time. An empty text is a break.</summary>
    public static IReadOnlyList<LyricLine> FromLines(IEnumerable<(double Seconds, string Text)> lines) =>
        [.. lines.Select(l => new LyricLine(l.Seconds, Split(l.Text.Trim()))).OrderBy(l => l.Time)];

    /// <summary>
    /// Lines of a TTML document (Apple Music's format, used by Unison): one per paragraph, at its begin time.
    /// Background vocals become ad-libs. Paragraphs without a readable begin time are left out.
    /// </summary>
    public static IReadOnlyList<LyricLine> ParseTtml(string ttml)
    {
        var document = System.Xml.Linq.XDocument.Parse(ttml, System.Xml.Linq.LoadOptions.PreserveWhitespace);
        return FromLines(document.Descendants().Where(e => e.Name.LocalName == "p")
            .Select(p => (Seconds: TtmlSeconds((string?)p.Attribute("begin")), Text: TtmlText(p)))
            .Where(l => l.Seconds is not null)
            .Select(l => (l.Seconds!.Value, l.Text)));

        static string TtmlText(System.Xml.Linq.XElement element) => string.Concat(element.Nodes().Select(node => node switch
        {
            System.Xml.Linq.XText text => text.Value,
            System.Xml.Linq.XElement span when span.Attributes().Any(a => a.Name.LocalName == "role" && a.Value == "x-bg")
                => TtmlText(span).Trim() is { Length: > 0 } bg && !bg.StartsWith('(') ? $" ({bg}) " : $" {TtmlText(span)} ",
            System.Xml.Linq.XElement span => TtmlText(span),
            _ => "",
        })).ReplaceLineEndings(" ");
    }

    /// <summary>
    /// Text colours that stay readable (WCAG AA, 4.5:1) on a background the user picked: the stronger of near-white
    /// and near-black for the main line, and the softest grey that still passes for the lines around it.
    /// Null for "transparent", a mostly see-through colour, or an unreadable value, where the colour behind is unknown.
    /// </summary>
    public static (string Primary, string Secondary)? ReadableText(string background)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(background, "^#([0-9a-fA-F]{6}|[0-9a-fA-F]{8})$")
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

    /// <summary>Lines sorted by time. One LRC line may carry several timestamps.</summary>
    public static IReadOnlyList<LyricLine> Parse(string lrc) =>
        [.. lrc.Split('\n')
            .SelectMany(raw =>
            {
                var text = Split(Stamp().Replace(raw, "").Trim());
                return Stamp().Matches(raw).Select(m => new LyricLine(
                    (int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * 60)
                        + double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture),
                    text));
            })
            .OrderBy(l => l.Time)];

    /// <summary>
    /// The upload to show: of the timing most uploads for this recording agree on, the one with the most ad-libs.
    /// The duration alone is not enough, because lyrics timed for a sped up version are uploaded under it too.
    /// Null when no upload is for this recording: a search also returns the artist's other songs, never shown.
    /// </summary>
    public static LyricsUpload? Best(IEnumerable<LyricsUpload> uploads, string title, string artist, double seconds)
    {
        var candidates = uploads
            // A length of 0 means Windows has not reported one yet, so it cannot rule anything out.
            .Where(u => (seconds <= 0 || Math.Abs(u.Duration - seconds) <= 3) && SameSong(u, title, artist))
            // The same lines at the same times are one upload copied around, not uploaders agreeing: count each once.
            // Copies differ in tags and spacing, so compare what would be shown.
            .OrderByDescending(u => string.Equals(u.Title, title, StringComparison.OrdinalIgnoreCase))
            .DistinctBy(u => string.Join('\n', Parse(u.Synced).Select(l => FormattableString.Invariant($"{l.Time:0.00}|{l.Text}"))))
            .Select(u => (Upload: u, Times: Parse(u.Synced).Where(l => l.Text.Main != Instrumental).Select(l => l.Time).ToArray()))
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
            .ThenByDescending(c => c.Count == 0 ? 0 : c.Max(o => o.Times.Length))
            .FirstOrDefault() ?? [];
        return cluster
            .Select(c => c.Upload)
            .OrderByDescending(u => Parentheses().Count(u.Synced))
            .ThenBy(u => Math.Abs(u.Duration - seconds))
            .FirstOrDefault();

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
        var scored = usable
            // Sources split lines differently, so one version fitting the other's timing is enough to agree.
            .Select(c => (Candidate: c, Support: usable.Count(o => o != c && (Agree(c.Lines, o.Lines) || Agree(o.Lines, c.Lines)))))
            .ToList();
        if (scored.Any(s => s.Support > 0))
        {
            // With support, the best text wins ties.
            return scored
                .OrderByDescending(s => s.Support)
                .ThenBy(s => Rank(s.Candidate.Source, ["deezer", "ytmusic", "lrcred", "unison", "lrclib", "kugou"]))
                .First().Candidate;
        }

        var others = (LyricsCandidate c) => usable.Where(o => o != c).Select(o => o.Lines).Append(reference ?? []);
        var words = usable.Select(c => (Candidate: c, Share: others(c).Max(o => TextShare(c.Lines, o)))).ToList();
        var trusted = words.Any(w => w.Share >= 0.5) ? words.Where(w => w.Share >= 0.3).Select(w => w.Candidate) : usable;
        // Without agreement, lrclib first, since several of its uploads already agree on its pick; then lrc.red,
        // matched to the exact recording by its length. Unison's answers carry no length, so they come late.
        return trusted.OrderBy(c => Rank(c.Source, ["lrclib", "lrcred", "deezer", "ytmusic", "unison", "kugou"])).FirstOrDefault();

        static int Rank(string source, string[] order) => Array.IndexOf(order, source) is >= 0 and var i ? i : order.Length;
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

        var adLib = string.Join(", ", Parentheses().Matches(text).Select(m => m.Groups[1].Value.Trim()));
        var main = ExtraSpace().Replace(Parentheses().Replace(text, " "), "").Trim();
        // Punctuation left over around a line of only ad-libs is not worth a line of its own.
        return new LyricText(adLib.Length > 0 && !main.Any(char.IsLetterOrDigit) ? "" : main, adLib);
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
        return new LyricsFrame(At(index - 2), At(index - 1), At(index), At(index + 1), eased);

        // The slot just before the first line is the intro.
        LyricText At(int i) =>
            i == -1 ? new LyricText(Instrumental, "") : i >= 0 && i < lines.Count ? lines[i].Text : LyricText.Empty;
    }
}
