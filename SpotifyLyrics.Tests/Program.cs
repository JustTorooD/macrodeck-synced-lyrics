using SpotifyLyrics;

// Any failed check throws, so the run ends with a non-zero exit code.

// Ad-libs: words in parentheses become the subtitle.
Eq(Lyrics.Split("Hello there (yeah)"), new LyricText("Hello there", "yeah"));
Eq(Lyrics.Split("(Yeah)"), new LyricText("", "Yeah"));
Eq(Lyrics.Split("(Yeah), (uh)!"), new LyricText("", "Yeah, uh"));
Eq(Lyrics.Split("One (a), two (b) three"), new LyricText("One, two three", "a, b"));
Eq(Lyrics.Split("(Ooh) start"), new LyricText("start", "Ooh"));
Eq(Lyrics.Split("open (never closed"), new LyricText("open (never closed", ""));
Eq(Lyrics.Split("()"), new LyricText("()", ""));
Eq(Lyrics.Split(""), new LyricText(Lyrics.Instrumental, ""));
Eq(Lyrics.Split("..."), new LyricText("...", ""));

// LRC parsing and the frame shown at a position.
var l = Lyrics.Parse("[ar:X]\n[00:10.50]one (hey)\r\n[00:20.00][01:05.25]two\n[00:30.00]\nplain");
Eq(l.Count, 4);
Eq(l[2].Text, T(Lyrics.Instrumental));
Eq(Lyrics.FrameAt(l, 0), new LyricsFrame(LyricText.Empty, LyricText.Empty, T(Lyrics.Instrumental), new("one", "hey"), 1));
Eq(Lyrics.FrameAt(l, 15), new LyricsFrame(LyricText.Empty, T(Lyrics.Instrumental), new("one", "hey"), T("two"), 1));
Eq(Lyrics.FrameAt(l, 20).Progress, 0.0);
Eq(Lyrics.FrameAt(l, 99).Outgoing, T("two"));

// Lines from a source that already split them (lrcmux).
var fl = Lyrics.FromLines([(12.5, "b (yo)"), (3.0, "a"), (20, "")]);
Eq(fl.Count, 3);
Eq(fl[0].Text.Main, "a");
Eq(fl[1].Text, new LyricText("b", "yo"));
Eq(fl[2].Text.Main, Lyrics.Instrumental);

// Picking an upload: same song, same length, then most ad-libs.
var plain = new LyricsUpload("Song", "Art", 200, "[00:01]a");
var rich = new LyricsUpload("song", "Art", 201.5, "[00:01]a (b)\n[00:02]c (d)");
var remix = new LyricsUpload("Song", "Art", 260, "[00:01]a (b) (c) (d)");
var other = new LyricsUpload("Song Remix", "Art", 200, "[00:01](x) (y) (z)");
Eq(Lyrics.Best([plain, remix, other, rich], "Song", "Art", 200), rich);
Eq(Lyrics.Best([remix], "Song", "Art", 200), null);
Eq(Lyrics.Best([other], "Song", "Art", 200), null);
Eq(Lyrics.Best([], "Song", "Art", 200), null);
// Windows has not reported a length yet: the length cannot rule anything out.
Eq(Lyrics.Best([remix], "Song", "Art", 0), remix);

// The timing most uploads agree on wins over lyrics timed for a sped up version.
var right = new LyricsUpload("Song", "Art", 200, Lrc(1, 45, ""));
var rightAd = new LyricsUpload("Song", "Art", 201, Lrc(1, 45, " (x)"));
var fast = new LyricsUpload("Song", "Art", 200, Lrc(0.78, 45, " (x) (y)"));
Eq(Lyrics.Best([fast, right, rightAd, fast with { Duration = 199 }, right with { Duration = 202 }], "Song", "Art", 200), rightAd);
Eq(Lyrics.Best([new LyricsUpload("Song", "Art", 200, "no stamps")], "Song", "Art", 200), null);

// Two uploads of an edit that disagree: the one under the player's own title, reaching the end, beats more lines.
var cutShort = new LyricsUpload("Song (Edit)", "Art", 182, Lrc(0.8, 49, ""));    // 49 lines, stops at 157 s
var reachesEnd = new LyricsUpload("Song - Edit", "Art", 182, Lrc(1.05, 41, "")); // 41 lines, runs to 172 s
Eq(Lyrics.Best([cutShort, cutShort, reachesEnd, reachesEnd], "Song - Edit", "Art", 181.5), reachesEnd);
Eq(Lyrics.Best([cutShort, reachesEnd with { Title = "Song (Edit)" }], "Song - Edit", "Art", 181.5)?.Synced, reachesEnd.Synced);

// A search also returns the artist's other songs: never take one.
Eq(Lyrics.Best([U("Other Song", "Art"), U("Another One", "Art")], "Song", "Art", 200), null);
Eq(Lyrics.Best([U("Other Song", "Art"), U("song", "ART")], "Song", "Art", 200)?.Title, "song");

// Same song despite tags one service adds and another leaves out.
Eq(Lyrics.SameSong(U("Song (feat. Guest)", "Art"), "Song", "Art"), true);
Eq(Lyrics.SameSong(U("Song", "Art"), "Song - Remastered 2011", "Art"), true);
Eq(Lyrics.SameSong(U("Let It Go", "Idina Menzel"), "Let It Go - From \"Frozen\"/Soundtrack Version", "Idina Menzel"), true);
Eq(Lyrics.SameSong(U("Song", "Art & Guest"), "Song", "Guest, Art"), true);
Eq(Lyrics.SameSong(U("Canción", "Artista"), "canción!", "ARTISTA"), true);
Eq(Lyrics.SameSong(U("Song", "Someone Else"), "Song", "Art"), false);
Eq(Lyrics.SameSong(U("Song (Live)", "Art"), "Song", "Art"), false);
Eq(Lyrics.SameSong(U("Song II", "Art"), "Song", "Art"), false);

// Two sources keep time only if most lines match and one does not stop early.
var reference = Lyrics.Parse(Lrc(1, 50, ""));                 // lines every 4 s up to 200 s
Eq(Lyrics.Agree(Lyrics.Parse(Lrc(1, 50, " (x)")), reference), true);
Eq(Lyrics.Agree(Lyrics.Parse(Lrc(1, 40, "")), reference), false); // stops 40 s early, as KuGou did
Eq(Lyrics.Agree(Lyrics.Parse(Lrc(0.9, 55, "")), reference), false); // timed for a faster edit
Eq(Lyrics.Agree([], reference), false);

// Picking among sources: the version most others agree with wins.
LyricsCandidate C(string source, IReadOnlyList<LyricLine> lines) => new(source, lines);
var full = Lyrics.Parse(Lrc(1, 50, ""));
var early = Lyrics.Parse(Lrc(1, 40, ""));                    // stops 40 s early, as KuGou did
Eq(Lyrics.Pick([C("kugou", early), C("ytmusic", full), C("lrclib", Lyrics.Parse(Lrc(1, 50, " (x)")))])?.Source, "ytmusic");
Eq(Lyrics.Pick([C("kugou", early), C("deezer", []), C("lrclib", full)])?.Source, "lrclib"); // no agreement: lrclib first
Eq(Lyrics.Pick([C("kugou", early)])?.Source, "kugou");                                      // a chosen single source is used
Eq(Lyrics.Pick([C("deezer", []), C("lrclib", [])]), null);
// No timing agreement: words decide. Another song's lyrics uploaded under a remix's title must lose.
var remixWords = Lyrics.Parse("[00:02]first line of the song\n[00:06]second line of the song\n[00:10]third line of the song\n[00:14]fourth line goes here");
var otherSong = Lyrics.Parse("[00:03]completely different words\n[00:30]nothing shared at all\n[00:40]another unrelated sentence");
var originalSong = Lyrics.Parse("[00:20]first line of the song\n[00:24]second line of the song\n[00:28]third line of the song");
Eq(Lyrics.Pick([C("lrclib", otherSong), C("ytmusic", remixWords)], originalSong)?.Source, "ytmusic");
Eq(Lyrics.Pick([C("lrclib", otherSong), C("ytmusic", remixWords)])?.Source, "lrclib"); // no reference: no basis to doubt lrclib
Eq(Lyrics.TextShare(remixWords, originalSong), 0.75);
Eq(Lyrics.TextShare(otherSong, originalSong), 0.0);
Eq(Lyrics.BaseTitle("Song Name - Someone's Remix"), "Song Name");
Eq(Lyrics.BaseTitle("Song Name (Live) [2011 Remaster]"), "Song Name");
Eq(Lyrics.BaseTitle("Song Name"), "Song Name");
Eq(Lyrics.BaseTitle("(Intro)"), "(Intro)");
Eq(LyricsChoices.Read("ytmusic"), "ytmusic");
Eq(LyricsChoices.Read("nonsense"), LyricsChoices.Auto);
Eq(LyricsChoices.Read(null), LyricsChoices.Auto);

// lrc.red writes remaster tags in brackets, Spotify after a dash.
Eq(Lyrics.SameSong(U("Song (Remastered 2011)", "Art"), "Song - Remastered 2011", "Art"), true);
Eq(Lyrics.SameSong(U("Song (A Cappella Mix)", "Art"), "Song", "Art"), false);

// TTML (Unison): one line per paragraph, background vocals as ad-libs, several clock formats.
var ttml = Lyrics.ParseTtml("""
    <tt xmlns="http://www.w3.org/ns/ttml" xmlns:ttm="http://www.w3.org/ns/ttml#metadata"><body><div>
    <p begin="00:00:03.500" end="00:00:05"><span begin="3.5">Hello</span> <span begin="4">there</span><span ttm:role="x-bg"><span>yeah</span></span></p>
    <p begin="1:02.25"><span>Second line</span></p>
    <p><span>no time</span></p>
    </div></body></tt>
    """);
Eq(ttml.Count, 2);
Eq(ttml[0].Time, 3.5);
Eq(ttml[0].Text, new LyricText("Hello there", "yeah"));
Eq(ttml[1].Time, 62.25);
Eq(Lyrics.TtmlSeconds("01:00:01.5"), 3601.5);
Eq(Lyrics.TtmlSeconds("4.2s"), 4.2);
Eq(Lyrics.TtmlSeconds("soon"), null);

// Text colours on a background the user picked always pass WCAG AA (4.5:1), for the main and the softer lines.
foreach (var bg in new[] { "#000000", "#ffffff", "#1c1c1e", "#f5e6c8", "#808080", "#1ed760", "#2b6cee", "#ff3b30", "#777777ff" })
{
    var colours = Lyrics.ReadableText(bg) ?? throw new InvalidOperationException($"no colours for {bg}");
    if (Lyrics.Contrast(colours.Primary, bg) < 4.5 || Lyrics.Contrast(colours.Secondary, bg) < 4.5)
    {
        throw new InvalidOperationException($"{bg}: {colours.Primary} {Lyrics.Contrast(colours.Primary, bg):n2}, {colours.Secondary} {Lyrics.Contrast(colours.Secondary, bg):n2}");
    }
}

Eq(Lyrics.ReadableText("#ffffff")?.Primary, "#000000");
// Every grey from black to white gets a readable pair, including the mid greys where near-black fails.
for (var v = 0; v <= 255; v++)
{
    var grey = $"#{v:x2}{v:x2}{v:x2}";
    var pair = Lyrics.ReadableText(grey)!.Value;
    Eq(Lyrics.Contrast(pair.Primary, grey) >= 4.5 && Lyrics.Contrast(pair.Secondary, grey) >= 4.5, true);
}
Eq(Lyrics.ReadableText("#000000")?.Primary, "#ffffff");
Eq(Lyrics.ReadableText("transparent"), null);  // unknown colour behind: the widget adds a text shadow instead
Eq(Lyrics.ReadableText("#ffffff40"), null);    // mostly see-through
Eq(Lyrics.Contrast("#ffffff", "#000000") > 20.9, true);

// The logo moves toward its target by the time that passed.
Eq(LyricsFrame.StepLogo(0, false, TimeSpan.FromSeconds(0.3)), 0.5);
Eq(LyricsFrame.StepLogo(0.9, false, TimeSpan.FromSeconds(1)), 1.0);
Eq(LyricsFrame.StepLogo(0.1, true, TimeSpan.FromSeconds(1)), 0.0);

Console.WriteLine("All checks passed.");

static void Eq<TValue>(TValue actual, TValue expected)
{
    if (!Equals(actual, expected))
    {
        throw new InvalidOperationException($"expected {expected}, got {actual}");
    }
}

static LyricText T(string text) => new(text, "");

static LyricsUpload U(string title, string artist) => new(title, artist, 200, "[00:01]x");

// Lines every 4 seconds, stretched by speed, so a sped up version has the same words at other times.
static string Lrc(double speed, int count, string extra) => string.Join("\n", Enumerable.Range(1, count).Select(i =>
    FormattableString.Invariant($"[{(int)(i * 4 * speed) / 60:00}:{i * 4 * speed % 60:00.00}]w{i}{extra}")));
