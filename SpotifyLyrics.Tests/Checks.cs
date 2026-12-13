using NUnit.Framework;
using SpotifyLyrics;

/// <summary>The lyrics rules and the widget's messages, as the Store build runs them with dotnet test.</summary>
[TestFixture]
public sealed class Checks
{
    // One test for every check: a failed check throws with what it expected and what it got.
    [Test]
    public async Task All_checks_pass()
    {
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

        // One upload with a time no number holds, or in other digits, does not cost the song its other uploads.
        foreach (var bad in new[] { "[99999999999:00.00]x", "[00:01.00]<99999999999:00.00>x", "[\u0660\u0661:\u0662\u0663.00]x" })
        {
            const string good = "[00:10.00]one\n[00:20.00]two\n[00:30.00]three";
            Eq(Lyrics.Best([new("Song", "Artist", 100, bad), new("Song", "Artist", 100, good)], "Song", "Artist", 100)?.Synced, good);
        }

        // LRC parsing and the frame shown at a position.
        var l = Lyrics.Parse("[ar:X]\n[00:10.50]one (hey)\r\n[00:20.00][01:05.25]two\n[00:30.00]\nplain");
        Eq(l.Count, 4);
        Eq(l[2].Text, T(Lyrics.Instrumental));
        static LyricsFrame Near(LyricsFrame f) => f with { Line = -1, Back5 = LyricText.Empty, Back4 = LyricText.Empty, Back3 = LyricText.Empty, Ahead2 = LyricText.Empty, Ahead3 = LyricText.Empty, Ahead4 = LyricText.Empty };
        Eq(Near(Lyrics.FrameAt(l, 0)), new LyricsFrame(LyricText.Empty, LyricText.Empty, T(Lyrics.Instrumental), new("one", "hey")));
        Eq(Near(Lyrics.FrameAt(l, 15)), new LyricsFrame(LyricText.Empty, T(Lyrics.Instrumental), new("one", "hey"), T("two")));
        // A line slides in just before its time; its words still light at their own times.
        Eq(Lyrics.FrameAt(l, 20 - Lyrics.LineLeadSeconds).Arriving, true);
        Eq(Lyrics.FrameAt(l, 20 - Lyrics.LineLeadSeconds + Lyrics.SlideSeconds + 0.01).Arriving, false);
        Eq(Lyrics.FrameAt(l, 19.7).Current, new("one", "hey"));
        Eq(Lyrics.FrameAt(l, 19.8).Current, T("two"));
        Eq(Lyrics.FrameAt([new(0, T("a")), new(1, new LyricText("b", "", [new LyricWord(1, 1.5, "b")]))], 0.9).Clock, 0.9);
        Eq(Lyrics.FrameAt(l, 99).Outgoing, T("two"));
        // The Install button writes the extension bundled in the plugin, and finds Spicetify's folder in what the CLI prints.
        Eq(SpicetifyExtension.Script.Contains(SpicetifyPlayback.DefaultPort.ToString(System.Globalization.CultureInfo.InvariantCulture)), true);
        Eq(SpicetifyExtension.Script, File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "spicetify", "synced-lyrics.js")));
        var userData = Path.Combine(Path.GetTempPath(), "spicetify");
        Eq(SpicetifyExtension.UserData("spicetify v2.46.7\r\n" + userData + "\r\n"), userData);
        Eq(SpicetifyExtension.UserData("error: no config"), null);
        Eq(SpicetifyExtension.Find([Path.Combine(Path.GetTempPath(), "no-spicetify-here")]), null);
        // Lines further out, for a widget showing more than three.
        Eq(Lyrics.FrameAt(l, 0).At(2), T("two"));
        Eq(Lyrics.FrameAt(l, 99).At(-3), l[^4].Text);
        Eq(Lyrics.FrameAt(l, 99).At(-5), LyricText.Empty);

        // Enhanced LRC: "<mm:ss>" before a word is when it starts; a stamp out of order never goes back, the last word
        // ends with the next line or a second after it starts, and a stamp closing the line ends its last word.
        var en = Lyrics.Parse("[length: 03:59]\n[00:01.00]red <00:01.50>blue, <00:01.40>green (oh <00:02.50>yeah)\n[00:05.00]one <00:05.20>two <00:05.60>\n[00:05.80]last <00:06.00>word");
        Eq(en.Count, 3);
        Eq(en[0].Text with { Words = null, AdLibWords = null }, new LyricText("red blue, green", "oh yeah"));
        Eq(string.Join(" ", en[0].Text.Words!.Select(w => FormattableString.Invariant($"{w.Text}@{w.Start}-{w.End}"))), "red@1-1.5 blue,@1.5-1.5 green@1.5-2.5");
        Eq(string.Join(" ", en[0].Text.AdLibWords!.Select(w => FormattableString.Invariant($"{w.Text}@{w.Start}-{w.End}"))), "oh@1.5-2.5 yeah@2.5-3.5");
        Eq(en[1].Text.Main, "one two");
        Eq(en[1].Text.Words![^1], new LyricWord(5.2, 5.6, "two"));
        Eq(en[2].Text.Words![^1], new LyricWord(6, 7, "word"));

        // Lyrics escaped for a web page, once or twice, read as written.
        var escaped = Lyrics.Parse("[00:01.00]I&#39;m <00:01.50>&quot;in&quot; &amp;#39;\n[00:03.00]end");
        Eq(escaped[0].Text.Main, "I'm \"in\" '");
        Eq(escaped[0].Text.Words![0], new LyricWord(1, 1.5, "I'm"));
        Eq(Lyrics.ParseTtml("<tt><body><p begin=\"1.0\">it&amp;#39;s</p></body></tt>")[0].Text.Main, "it's");

        // A break stamped inside the words of the line before it, or under a second long, is left out.
        var shortBreaks = Lyrics.Parse("[00:01.00]first line\n[00:05.40]\n[00:05.00]one <00:06.00>two <00:07.00>three\n[00:09.00]\n[00:09.50]after\n[00:12.00]\n[00:20.00]end");
        Eq(string.Join("|", shortBreaks.Select(b => FormattableString.Invariant($"{b.Time}:{b.Text.Main}"))), $"1:first line|5:one two three|9.5:after|12:{Lyrics.Instrumental}|20:end");

        // Animation modes: anything unknown is Smooth; Light keeps a frame the same until the next word lights up.
        Eq(Animations.Read(null), Animations.Smooth);
        Eq(Animations.Read("fast"), Animations.Smooth);
        Eq(Animations.Read(Animations.Light), Animations.Light);
        var timedLine = new LyricText("red blue green", "", [new(1, 2, "red"), new(2, 3, "blue"), new(3, 4, "green")]);
        var sliding = new LyricsFrame(LyricText.Empty, LyricText.Empty, timedLine, LyricText.Empty, true, Clock: 2.1);
        Eq(sliding.Still(), sliding with { Arriving = false, Clock = 2 });
        Eq((sliding with { Clock = 2.9 }).Still(), sliding.Still());
        Eq((sliding with { Clock = 0.5 }).Still().Clock, 0.0);
        Eq((sliding with { Clock = -1 }).Still().Clock, -1.0);

        // Lines from a source that already split them (lrcmux).
        var fl = Lyrics.FromLines([Line(12.5, "b (yo)"), Line(3.0, "a"), Line(20, "")]);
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
        // Copies of one upload count once: right and its copy at 202 s are one vote, rightAd the other.
        Eq(Lyrics.BestWithVotes([fast, right, rightAd, fast with { Duration = 199 }, right with { Duration = 202 }], "Song", "Art", 200)?.Votes, 2);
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
        // Priority order: the first source in the order with synced lyrics, whatever the others agree on.
        Eq(Lyrics.First([C("lrclib", []), C("kugou", early), C("ytmusic", full)], ["lrclib", "kugou", "ytmusic"])?.Source, "kugou");
        Eq(Lyrics.First([C("lrclib", [])], LyricsChoices.DefaultOrder), null);
        // A custom order travels in the choice and tries only its sources; the default order, an unknown source or a repeat
        // reads back the same way every time.
        Eq(LyricsChoices.Read("priority:netease,lrclib,netease,nope"), "priority:netease,lrclib");
        Eq(LyricsChoices.Read("priority:" + string.Join(",", LyricsChoices.DefaultOrder)), LyricsChoices.Priority);
        Eq(LyricsChoices.Read("priority:nope"), LyricsChoices.Priority);
        Eq(LyricsChoices.Ordered(["kugou"]), "priority:kugou");
        Eq(LyricsChoices.Ordered([]), LyricsChoices.Priority);
        Eq(string.Join(",", LyricsChoices.Order("priority:kugou,lrclib,lrcred,deezer,ytmusic,unison,netease")!), "kugou,lrclib,lrcred,deezer,ytmusic,unison,netease");
        Eq(LyricsChoices.Order(LyricsChoices.Auto), null);
        // The widget reads its order from the one list, or before that was saved, from the contributor's build's seven fields.
        {
            var choiceFor = typeof(LyricsIntegration).GetMethod("ChoiceFor", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            string Choice(string json) => (string)choiceFor.Invoke(null, [System.Text.Json.JsonDocument.Parse(json).RootElement, null])!;
            Eq(Choice("""{"lyricsSource":"priority","providerOrder":["netease","deezer"]}"""), "priority:netease,deezer");
            Eq(Choice("""{"lyricsSource":"priority","providerPriority1":"kugou","providerPriority2":"kugou"}"""), "priority:kugou,lrclib,lrcred,deezer,ytmusic,unison,netease");
            Eq(Choice("""{"lyricsSource":"priority"}"""), LyricsChoices.Priority);
            Eq(Choice("""{"lyricsSource":"auto","providerOrder":["netease"]}"""), LyricsChoices.Auto);
        }
        Eq(LyricsCache.KeyFor(new Track("a", "b", "", TimeSpan.FromSeconds(1)), LyricsChoices.Read("priority:kugou")) != LyricsCache.KeyFor(new Track("a", "b", "", TimeSpan.FromSeconds(1)), LyricsChoices.Priority), true);
        Eq(Lyrics.Pick([C("deezer", []), C("lrclib", [])]), null);
        // Each lrclib upload keeping the timing is a vote: four outweigh two sources sharing another edit's timing,
        // as for "soak city (do it)"; a single upload does not.
        IReadOnlyList<LyricLine> otherEdit = [.. full.Select(l => l with { Time = l.Time + 10 })];
        Eq(Lyrics.Pick([C("kugou", otherEdit), C("ytmusic", otherEdit), new("lrclib", full, 4)])?.Source, "lrclib");
        Eq(Lyrics.Pick([C("kugou", otherEdit), C("ytmusic", otherEdit), C("lrclib", full)])?.Source, "ytmusic");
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
        Eq(ttml[0].Text with { Words = null, AdLibWords = null }, new LyricText("Hello there", "yeah"));
        Eq(string.Join("|", ttml[0].Text.Words!.Select(x => x.Text)), "Hello|there");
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

        // Word timing: syllables join their word, ad-libs in parentheses are left out, and words must spell the line.
        // The ad-libs get their own words, each parenthesis ending one.
        var w = Lyrics.Words([(1, 1.2, "long "), (1.2, 1.3, "e"), (1.3, 1.8, "nough "), (1.8, 2, "(oh) "), (2, 2.5, "now,")], "long enough now,");
        Eq(string.Join("|", w!.Select(x => $"{x.Text}@{x.Start}-{x.End}")), "long@1-1.2|enough@1.2-1.8|now,@2-2.5");
        Eq(string.Join("|", Lyrics.Words([(1, 1.2, "long "), (1.8, 2, "(oh) "), (2, 2.5, "now")], "oh", adLib: true)!.Select(x => $"{x.Text}@{x.Start}")), "oh@1.8");
        Eq(string.Join("|", Lyrics.Words([(1, 1.2, "go"), (1.2, 1.4, "(yeah"), (1.4, 1.6, "ah)"), (1.6, 2, "(oh)")], "yeahah, oh", adLib: true)!.Select(x => x.Text)), "yeahah|oh");
        // Chinese and Japanese, timed a character at a time with no spaces, give a word per character, punctuation kept on.
        Eq(string.Join("|", Lyrics.Words([(1, 1.2, "故"), (1.2, 1.4, "事"), (1.4, 1.6, "的"), (1.6, 1.8, "花、")], "故事的花、")!.Select(x => x.Text)), "故|事|的|花、");
        Eq(string.Join("|", Lyrics.Words([(1, 1.2, "夢"), (1.2, 1.4, "な"), (1.4, 1.6, "ら"), (1.6, 1.8, "ba ")], "夢ならba")!.Select(x => x.Text)), "夢|な|ら|ba");
        // NetEase: credits dropped, the space its words leave out taken from the LRC line, and none for music without words.
        var netease = Lyrics.ParseNetease(
            "{\"t\":0,\"c\":[{\"tx\":\"作词: \"}]}\n[00:00.00]晴天 - 周杰伦\n[00:02.25]词：周杰伦\n[00:34.62]Show me how to love\n",
            "{\"t\":0,\"c\":[{\"tx\":\"作词: \"}]}\n[33900,1740](33900,330,0)Show (34230,390,0)me (34620,120,0)how(34740,0,0)to (34740,900,0)love\r\n");
        Eq(netease.Count, 1);
        Eq(string.Join("|", netease[0].Text.Words!.Select(w => $"{w.Text}@{w.Start}")), "Show@33.9|me@34.23|how@34.62|to@34.74|love@34.74");
        Eq(string.Join("|", Lyrics.ParseNetease("[00:00.00]词：周杰伦\n[00:00.00]\n[00:25.24]这一路上走走停停\n[00:30.00]Verse: two", "").Select(l => l.Text.Main)), "这一路上走走停停|Verse: two");
        Eq(Lyrics.ParseNetease("[00:00.00]纯音乐，请欣赏", "").Count, 0);
        // Romaji in parentheses under nearly every line is a reading, not an ad-lib; an English ad-lib now and then stays.
        // It becomes the line's reading, also when the upload wrote it over the line's own closing parenthesis.
        var readings = Lyrics.Parse("[00:01.00]ゆびきり (Yubikiri)\n[00:02.00]はりでも Monday (Hari demo Monday)\n[00:03.00]へい\n[00:04.00]しぬのがいいわ（しぬのがいいわ (Shinu no ga ii wa (shinu no ga ii wa))");
        Eq(string.Join("|", readings.Select(l => l.Text.Main + "/" + l.Text.AdLib + "/" + l.Text.Reading)), "ゆびきり//Yubikiri|はりでも Monday//Hari demo Monday|へい//|しぬのがいいわ/しぬのがいいわ/Shinu no ga ii wa (shinu no ga ii wa)");
        Eq(string.Join("|", Romanization.Romanized(readings).Select(l => l.Text.Main + "/" + l.Text.AdLib)), "Yubikiri/|Hari demo Monday/|へい/|Shinu no ga ii wa/shinu no ga ii wa");
        Eq(string.Join("|", Lyrics.Parse("[00:01.00]ゆびきり (yeah)\n[00:02.00]はりでも\n[00:03.00]へい").Select(l => l.Text.AdLib + "/" + l.Text.Reading)), "yeah/|/|/");
        // An echo under every line is too short to read the line: it stays an ad-lib.
        Eq(string.Join("|", Lyrics.Parse("[00:01.00]しぬのがいいわ (yeah)\n[00:02.00]はりでもいいわ (oh)").Select(l => l.Text.AdLib + "/" + l.Text.Reading)), "yeah/|oh/");
        // The original title only when it is in another script and clearly the closest of the artist's recordings.
        Eq(Lyrics.OriginalTitle("Shinunoga E-Wa", [("Be Alright", 400), ("死ぬのがいいわ", 73)]), "死ぬのがいいわ");
        Eq(Lyrics.OriginalTitle("Blinding Lights", [("Nothing Without You", 100)]), "Blinding Lights");
        Eq(Lyrics.OriginalTitle("Don't Start Now", [("Don’t Start Now", 50)]), "Don't Start Now");
        Eq(Lyrics.OriginalTitle("Lemon", [("馬と鹿", 300), ("感電", 400)]), "Lemon");
        Eq(Lyrics.OriginalTitle("Lemon", [("Lemon", 20), ("レモン", 50)]), "Lemon");
        // Korean is spelled out by rule, word timing kept; a final consonant carries over to a syllable starting with a vowel.
        Eq(Romanization.Hangul("사랑해 (oh) 영어"), "saranghae (oh) yeongeo");
        Eq(Romanization.Hangul("먹어"), "meogeo");
        // Where two syllables meet, as said: nasal stops, ㄴ with ㄹ, ㄹ turned ㄴ, ㅎ, ㄷ/ㅌ before 이, silent ㅎ, double finals.
        Eq(string.Join(" ", new[] { "감사합니다", "먹는", "있는", "신라", "설날", "종로", "국립", "좋다", "많고", "축하해", "같이", "굳이", "좋아", "괜찮아", "싫어", "없어", "읽어", "놓는" }.Select(Romanization.Hangul)),
            "gamsahamnida meongneun inneun silla seollal jongno gungnip jota manko chukahae gachi guji joa gwaenchana sireo eopseo ilgeo nonneun");
        var korean = Romanization.Romanized([new LyricLine(1, new LyricText("사랑해", "", [new LyricWord(1, 2, "사랑해")]))]);
        Eq(korean[0].Text.Main + "/" + korean[0].Text.Words![0].Text, "saranghae/saranghae");
        // Cyrillic: the song's language from the letters only it uses, then that language's own spelling.
        Eq(string.Join(" ", new[] { "Я тебя люблю", "Привіт, як справи", "Як справы, ўсё", "Обичам те, във", "Љубав и ћерка", "Ѓавол ќе", "Мен сени сүйөм" }.Select(Romanization.Guess)),
            "Russian Ukrainian Belarusian Bulgarian Serbian Macedonian Kyrgyz");
        Eq(Romanization.Cyrillic("Я тебя люблю, её ЩИТ (oh)", Romanization.Tongue.Russian), "Ya tebya lyublyu, yeyo SHCHIT (oh)");
        Eq(Romanization.Cyrillic("Ще не вмерла моя, Україна, м'ята", Romanization.Tongue.Ukrainian), "Shche ne vmerla moia, Ukraina, myata");
        Eq(Romanization.Cyrillic("Беларусь, ўсё", Romanization.Tongue.Belarusian), "Belarus, wsyo");
        Eq(Romanization.Cyrillic("Щастие в България, път", Romanization.Tongue.Bulgarian), "Shtastie v Balgaria, pat");
        Eq(Romanization.Cyrillic("Љубав, ЊЕГОВ, ђак, ћерка, џеп", Romanization.Tongue.Serbian), "Ljubav, NJEGOV, đak, ćerka, džep");
        Eq(Romanization.Cyrillic("Ѓавол, ќе, ѕвезда, џеб, цвет", Romanization.Tongue.Macedonian), "Gjavol, kje, dzvezda, dzheb, cvet");
        Eq(Romanization.Cyrillic("Жүрөгүм, өң, мен", Romanization.Tongue.Kyrgyz), "Jürögüm, öng, men");
        // Hindi and Punjabi as written online: the carried "a" dropped where it is not said, long vowels short at the end.
        Eq(string.Join(" ", new[] { "प्यार", "समझना", "दिल", "मेरा", "तेरी", "तू", "ज़िंदगी", "कमल", "मित्र", "में", "हैं", "ज्ञान", "चंपा", "अपना", "न", "दिलबर", "नहीं" }.Select(w => Romanization.Indic(w))),
            "pyaar samajhna dil mera teri tu zindagi kamal mitra mein hain gyaan champa apna na dilbar nahin");
        Eq(Romanization.Indic("ਦਿਲ ਪੱਕਾ ਬੱਚਾ ਸੋਹਣਾ ਜ਼ਿੰਦਗੀ ਤੇਰੇ ਨਾਲ।"), "dil pakka baccha sohna zindagi tere naal.");
        Eq(Romanization.Indic("ਤੂੰ ਕਿਉਂ ਦੁਨੀਆ ਰਹਿ ਜ਼ਹਿਰ ਪਹਿਲਾਂ ਮੈਨੂੰ लिए हूँ"), "tu kiyun duniya reh zehr pehlan mainu liye hoon");
        var cyrillic = Romanization.Romanized([new LyricLine(1, new LyricText("Привет мир", "", [new LyricWord(1, 2, "Привет"), new LyricWord(2, 3, "мир")]))]);
        Eq(cyrillic[0].Text.Main + "/" + string.Join("|", cyrillic[0].Text.Words!.Select(w => w.Text)), "Privet mir/Privet|mir");
        // A word-timed line steps back for a break of 6 s or more after its last word, and after the last line; a short
        // pause, a break the lyrics already mark, and a line without word timing are left alone.
        LyricLine Sung(double at, double end) => new(at, new LyricText("go", "", [new LyricWord(at, end, "go")]));
        var breaks = Lyrics.WithBreaks([Sung(1, 2), Sung(5, 6), Sung(20, 21), new(30, new LyricText(Lyrics.Instrumental, "")), new(40, new LyricText("plain", "")), Sung(41, 42)]);
        Eq(string.Join("|", breaks.Select(l => FormattableString.Invariant($"{l.Time}{(l.Text.Main == Lyrics.Instrumental ? "~" : "")}"))), "1|5|6.3~|20|30~|40|41|42.3~");
        // Readings come over from another source's line with the same words, whatever its spacing or punctuation.
        var borrowed = Lyrics.BorrowReadings([new(1, new LyricText("夢ならば", "")), new(2, new LyricText("未だに", ""))], [[new(9, new LyricText("夢 ならば。", "", Reading: "yu me na ra ba"))]]);
        Eq(string.Join("|", borrowed.Select(l => l.Text.Reading)), "yu me na ra ba|");
        // The server reads Chinese lines in pinyin, ad-libs and full-width punctuation included; a line with its own
        // reading keeps it, and a song with kana is Japanese and keeps its lines.
        var pinyin = new LyricsServer.Pinyin(new Dictionary<char, string> { ['我'] = "wǒ", ['爱'] = "ài", ['你'] = "nǐ" });
        var chinese = pinyin.Fill([new(1, new LyricText("我爱你，baby", "爱你")), new(2, new LyricText("你", "", Reading: "ni")), new(3, new LyricText("oh", ""))]);
        Eq(string.Join("|", chinese.Select(l => l.Text.Reading)), "wǒ ài nǐ, baby (ài nǐ)|ni|");
        Eq(pinyin.Fill([new(1, new LyricText("我", "")), new(2, new LyricText("あい", ""))])[0].Text.Reading, "");
        // One stray の in a Chinese song keeps it Chinese.
        LyricLine[] stray = [.. Enumerable.Range(1, 4).Select(i => new LyricLine(i, new LyricText("我爱你", ""))), new(5, new LyricText("の", ""))];
        Eq(pinyin.Fill(stray)[0].Text.Reading, "wǒ ài nǐ");
        Eq(LyricsServer.Romaji.IsJapanese(stray), false);
        // The server asks the romaji service once per Japanese song, for each line's words and ad-libs, and fills only
        // lines without a reading; a song without kana is not Japanese, and a service that fails leaves the lines as they were.
        IReadOnlyList<string>? asked = null;
        var romaji = new LyricsServer.Romaji((lines, _) =>
        {
            asked = lines;
            return Task.FromResult<IReadOnlyList<string>?>([.. lines.Select(l => l.Length == 0 ? "" : $"r({l})")]);
        });
        var japanese = await romaji.FillAsync([
            new(1, new LyricText("君の名は。", "")), new(2, new LyricText("baby 愛してる", "東京")),
            new(3, new LyricText("夢", "", Reading: "yume")), new(4, new LyricText("oh", ""))], default);
        Eq(string.Join("|", asked!), "君の名は。||baby 愛してる|東京");
        Eq(string.Join("|", japanese.Select(l => l.Text.Reading)), "r(君の名は。)|r(baby 愛してる) (r(東京))|yume|");
        Eq((await romaji.FillAsync([new(1, new LyricText("我爱你", ""))], default))[0].Text.Reading, "");
        var down = new LyricsServer.Romaji((_, _) => throw new HttpRequestException("down"));
        Eq((await down.FillAsync([new(1, new LyricText("あい", ""))], default))[0].Text.Reading, "");
        // The server spells Hindi and Punjabi words from its word list, the rules for the rest, dotted letters matched
        // either way they are written; the plugin pairs each spelling with its word, so the line keeps its timing.
        var indic = new LyricsServer.Indic(new Dictionary<string, string> { ["प्यार"] = "pyar", ["ज़िंदगी".Normalize()] = "zindagi" });
        var hindi = indic.Fill([new(1, new LyricText("मेरा प्यार, oh", "ज़िंदगी", [new(1, 2, "मेरा"), new(2, 3, "प्यार,"), new(3, 4, "oh")], [new(4, 5, "ज़िंदगी")]))]);
        Eq(hindi[0].Text.Reading, "mera pyar, oh (zindagi)");
        var paired = Romanization.Romanized(hindi)[0].Text;
        Eq(paired.Main + "/" + string.Join("|", paired.Words!.Select(w => w.Text)) + "/" + paired.AdLib + "/" + paired.AdLibWords![0].Text, "mera pyar, oh/mera|pyar,|oh/zindagi/zindagi");
        // A timed word without its token's comma still gets the word list's spelling; a dotted letter written as one
        // character or two reads the same.
        var bhagwan = new LyricsServer.Indic(new Dictionary<string, string> { ["भगवान"] = "bhagwan" }).Fill([new(1, new LyricText("मेरा भगवान,", "", [new(1, 2, "मेरा"), new(2, 3, "भगवान")]))]);
        Eq(string.Join("|", Romanization.Romanized(bhagwan)[0].Text.Words!.Select(w => w.Text)), "mera|bhagwan");
        Eq(Romanization.Indic("ਸ਼ਾਮ ਸ਼ਾਮ ज़रा"), "shaam shaam zara");
        var table = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "LyricsServer", "indic.txt");
        // The word list as shipped: its spellings are the ones most of Dakshina's annotators typed.
        Eq(LyricsServer.Indic.Load(table).Fill([new(1, new LyricText("दिल नहीं ਤੂੰ", ""))])[0].Text.Reading, "dil nahin tun");
        // A line that opens with a quote timed on its own.
        Eq(string.Join("|", Lyrics.Words([(1, 1.1, "\""), (1.1, 1.5, "Goodnight"), (1.5, 1.6, "\" "), (1.6, 2, "you")], "\"Goodnight\" you")!.Select(x => x.Text)), "\"Goodnight\"|you");
        // An opening quote timed on its own opens the next word, with or without the space before it in its piece, and
        // in ad-libs; it no longer glues two words into one.
        Eq(string.Join("|", Lyrics.Words([(1, 1.4, "hello, "), (1.4, 1.5, "\""), (1.5, 2, "hello\"")], "hello, \"hello\"")!.Select(x => x.Text)), "hello,|\"hello\"");
        Eq(string.Join("|", Lyrics.Words([(1, 1.4, "hello,"), (1.4, 1.5, " \""), (1.5, 2, "hello\"")], "hello, \"hello\"")!.Select(x => x.Text)), "hello,|\"hello\"");
        Eq(string.Join("|", Lyrics.Words([(1, 1.4, "hello, "), (1.4, 1.5, "(\""), (1.5, 2, "hello\")")], "\"hello\"", adLib: true)!.Select(x => x.Text)), "\"hello\"");
        Eq(Lyrics.Words([(1, 2, "other ")], "long enough"), null);
        Eq(Lyrics.Words([(1, 2, "Yeah"), (2, 3, "!")], "Yeah!")?.Count, 1);
        Eq(Lyrics.Words([(1, 1.5, "Lyin' "), (1.5, 2, "****")], "Lyin' ****")?.Count, 2);
        var wl = Lyrics.FromLines([(1.0, "a b (c)", (IEnumerable<(double, double, string)>?)[(1, 1.5, "a "), (1.5, 2, "b "), (2, 3, "(c)")])]);
        Eq(wl[0].Text.AdLib, "c");
        Eq(wl[0].Text.Words?.Count, 2);
        Eq(string.Join("|", wl[0].Text.AdLibWords!.Select(x => $"{x.Text}@{x.Start}")), "c@2");

        // TTML word spans, background vocals as an ad-lib with its own word timing, in parentheses or not.
        var tt = Lyrics.ParseTtml("""<tt><body><div><p begin="1.0"><span begin="1.0" end="1.4">Hel</span><span begin="1.4" end="1.8">lo</span> <span begin="1.8" end="2.5">you</span> <span ttm:role="x-bg" xmlns:ttm="m"><span begin="2" end="3">(ooh)</span></span></p></div></body></tt>""");
        Eq(tt[0].Text.Main, "Hello you");
        Eq(tt[0].Text.AdLib, "ooh");
        Eq(string.Join("|", tt[0].Text.Words!.Select(x => x.Text)), "Hello|you");
        Eq(string.Join("|", tt[0].Text.AdLibWords!.Select(x => $"{x.Text}@{x.Start}")), "ooh@2");
        var backing = Lyrics.ParseTtml("""<tt><body><div><p begin="1.0"><span begin="1.0" end="1.5">Go</span> <span ttm:role="x-bg" xmlns:ttm="m"><span begin="1.5" end="1.8">oh</span> <span begin="1.8" end="2">yeah</span></span></p></div></body></tt>""");
        Eq(backing[0].Text.AdLib, "oh yeah");
        Eq(string.Join("|", backing[0].Text.Words!.Select(x => x.Text)), "Go");
        Eq(string.Join("|", backing[0].Text.AdLibWords!.Select(x => x.Text)), "oh|yeah");

        // Rows of about equal length; the frame carries the song position only while words still move.
        var ws = "I've been on my own for long enough".Split(' ').Select((t, i) => new LyricWord(i, i + 1, t)).ToList();
        Eq(string.Join("/", Lyrics.Rows(ws, 2).Select(r => string.Join(" ", r.Select(x => x.Text)))), "I've been on my own/for long enough");
        Eq(Lyrics.Rows(ws, 1).Count, 1);
        Eq(Lyrics.Rows(ws[..1], 3).Count, 1);

        // A short ad-lib stays on one row under a line split in two; one wider than a row of its line takes two.
        var ido = new LyricText("I've been on my own for long enough", "I do", ws, [new(0, 1, "I"), new(1, 2, "do")]);
        Eq(Lyrics.AdLibRows(ido, 2, 0.65), 1);
        Eq(Lyrics.AdLibRows(ido with { Main = "Oh" }, 2, 0.65), 2);
        Eq(Lyrics.AdLibRows(ido with { Main = "Oh" }, 1, 0.65), 1);
        // The other way round: a short line over a long ad-lib stays on one row, and the line split in two still splits.
        var brief = new LyricText("I do", "Say it again, say it again, say it", ws[..2], ws);
        Eq(Lyrics.MainRows(brief, 2, 0.65), 1);
        Eq(Lyrics.AdLibRows(brief, 2, 0.65), 2);
        Eq(Lyrics.MainRows(ido, 2, 0.65), 2);
        Eq(Lyrics.MainRows(ido with { AdLib = "" }, 2, 0.65), 2);
        Eq(Lyrics.IsColour("#1a2b3c"), true);
        Eq(Lyrics.IsColour("#1a2b3cff"), true);
        Eq(Lyrics.IsColour("red"), false);
        Eq(Lyrics.WordGrowth(ws[0], -0.1), 0.0);
        Eq(Lyrics.WordGrowth(ws[0], 0.5), 1.0);
        Eq(Lyrics.WordGrowth(ws[0], 1 + Lyrics.WordSettleSeconds), 0.0);
        var timed = new List<LyricLine> { new(0, new LyricText("I've been", "", ws[..2])), new(5, T("next")) };
        Eq(Lyrics.FrameAt(timed, 1.5).Clock, 1.5);
        Eq(Lyrics.FrameAt(timed, 2.5).Clock, -1.0);
        Eq(Lyrics.FrameAt(timed, 6).Clock, -1.0);

        // Sources that keep the same time: the one with word timing wins.
        var lineOnly = new LyricsCandidate("deezer", Lyrics.FromLines([Line(1.0, "a"), Line(5.0, "b")]));
        var byWord = new LyricsCandidate("kugou", Lyrics.FromLines([(1.0, "a", (IEnumerable<(double, double, string)>?)[(1, 2, "a")]), (5.0, "b", [(5, 6, "b")])]));
        Eq(Lyrics.Pick([lineOnly, byWord])?.Source, "kugou");

        // KuGou writes ad-libs as lines of their own: another source's parentheses at that time fold them back, censored
        // words included; a line that only looks like an ad-lib elsewhere in the song stays.
        var kugou = Lyrics.FromLines([
            (1.0, "Go get it", (IEnumerable<(double, double, string)>?)[(1, 1.5, "Go "), (1.5, 2, "get "), (2, 2.5, "it")]),
            (3.0, "**** that", [(3, 3.5, "**** "), (3.5, 4, "that")]),
            (5.0, "Next line", [(5, 6, "Next "), (6, 7, "line")]),
            (20.0, "fuck that", [(20, 21, "fuck "), (21, 22, "that")])]);
        var folded = Lyrics.BorrowAdLibs(kugou, [Lyrics.FromLines([Line(1.2, "Go get it (fuck that)"), Line(5.1, "Next line"), Line(20, "Last")])]);
        Eq(folded.Count, 3);
        Eq(folded[0].Text.AdLib, "**** that");
        Eq(folded[0].Text.AdLibWords?.Count, 2);
        Eq(folded[2].Text.Main, "fuck that");

        // Saved lyrics: a round trip keeps the words, entries expire after 30 days, and forgetting removes them all.
        var store = new MemoryStorage();
        var cache = new LyricsCache(store);
        var song = new Track("Blinding Lights", "The Weeknd", "After Hours", TimeSpan.FromSeconds(200));
        var now = DateTimeOffset.Parse("2026-12-04T20:00:00+01:00", System.Globalization.CultureInfo.InvariantCulture);
        await cache.WriteAsync(song, "auto", wl, now, default);
        var back = await cache.ReadAsync(song, "auto", now.AddDays(29), default);
        Eq(back![0].Text with { Words = null, AdLibWords = null }, wl[0].Text with { Words = null, AdLibWords = null });
        Eq(string.Join("|", back[0].Text.Words!.Select(x => $"{x.Text}@{x.Start}")), "a@1|b@1.5");
        Eq(string.Join("|", back[0].Text.AdLibWords!.Select(x => $"{x.Text}@{x.Start}")), "c@2");
        Eq(await cache.ReadAsync(song, "auto", now.AddDays(31), default), null);
        Eq(await cache.ReadAsync(song, "lrclib", now, default), null);
        await cache.ClearAsync(default);
        Eq(await cache.ReadAsync(song, "auto", now, default), null);
        Eq(store.Count, 0);
        Eq(MacroDeck.Sdk.Storage.IntegrationStorageKeys.IsValid(LyricsCache.KeyFor(song, "auto")), true);
        Eq(LyricsVariables.Names.All(MacroDeck.Sdk.Variables.VariableNames.IsValid), true);

        // At most MaxSongs songs are kept: one more pushes out the first saved.
        var first = song with { Title = "Song 0" };
        for (var i = 0; i <= LyricsCache.MaxSongs; i++)
        {
            await cache.WriteAsync(song with { Title = $"Song {i}" }, "auto", wl, now, default);
        }

        Eq(await cache.ReadAsync(first, "auto", now, default), null);
        Eq((await cache.ReadAsync(song with { Title = "Song 1" }, "auto", now, default))?.Count, wl.Count);
        Eq(store.Count, LyricsCache.MaxSongs + 1);

        // A song saved again counts as new: the next one pushed out is the oldest of the others.
        await cache.WriteAsync(song with { Title = "Song 1" }, "auto", wl, now, default);
        await cache.WriteAsync(song with { Title = "Song new" }, "auto", wl, now, default);
        Eq((await cache.ReadAsync(song with { Title = "Song 1" }, "auto", now, default))?.Count, wl.Count);
        Eq(await cache.ReadAsync(song with { Title = "Song 2" }, "auto", now, default), null);

        // An engine stopped in the middle of loading a song loads it when it starts again, instead of showing "Loading
        // lyrics" until the next song.
        {
            var held = new MemoryStorage();
            var playing = new Track("Held", "Artist", "", TimeSpan.FromSeconds(100));
            await new LyricsCache(held).WriteAsync(playing, "auto", Lyrics.Parse("[00:01.00]held line"), DateTimeOffset.Now, default);
            var release = new TaskCompletionSource();
            held.Hold = release.Task;
            using var sources = new LyricsSources(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance) { Cache = new LyricsCache(held) };
            using var engine = new LyricsEngine(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
                new FakePlayback(new Playback(playing, TimeSpan.FromSeconds(2), true)), sources, "auto");
            engine.AddViewer();
            await Until(() => engine.Frame.Peek().Current.Main == "Loading lyrics");
            engine.RemoveViewer();
            await Task.Delay(200);
            held.Hold = null;
            release.SetResult();
            engine.AddViewer();
            await Until(() => engine.Frame.Peek().Current.Main == "held line");
            engine.RemoveViewer();
        }

        static async Task Until(Func<bool> condition, int limit = 5000)
        {
            for (var waited = 0; !condition(); waited += 20)
            {
                if (waited > limit)
                {
                    throw new InvalidOperationException($"it did not get there in {limit / 1000} s");
                }

                await Task.Delay(20);
            }
        }

        // Lyrics that failed to load are tried again although the widget was closed and opened in between.
        {
            var log = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
            var playing = new Track("Retried", "Artist", "", TimeSpan.FromSeconds(100));
            var storage = new MemoryStorage();
            var sources = new LyricsSources(log) { Cache = new LyricsCache(storage) };
            // Its HTTP clients gone, every source fails at once without reaching the network; saved lyrics still work.
            sources.Dispose();
            using var engine = new LyricsEngine(log, new FakePlayback(new Playback(playing, TimeSpan.FromSeconds(2), true)), sources, "auto", retry: TimeSpan.FromSeconds(1));
            engine.AddViewer();
            await Until(() => engine.Frame.Peek().Current.Main == "Lyrics unavailable");
            engine.RemoveViewer();
            await new LyricsCache(storage).WriteAsync(playing, "auto", Lyrics.Parse("[00:01.00]found line"), DateTimeOffset.Now, default);
            engine.AddViewer();
            await Until(() => engine.Frame.Peek().Current.Main == "found line");
            engine.RemoveViewer();
        }

        // No lyrics while a source did not answer, as the server says with "no-store": looked up once more, not forever.
        // A full answer without lyrics is not.
        foreach (var (control, lookups) in new[] { ("no-store", 2), ("no-cache", 1) })
        {
            var log = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
            using var server = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            server.Start();
            var requests = 0;
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    using var client = await server.AcceptTcpClientAsync();
                    var stream = client.GetStream();
                    using var reader = new StreamReader(stream, leaveOpen: true);
                    while (await reader.ReadLineAsync() is { Length: > 0 })
                    {
                    }

                    requests++;
                    await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes($"HTTP/1.1 404 Not Found\r\nCache-Control: {control}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
                }
            });
            using var sources = new LyricsSources(log) { Server = new Uri($"http://{server.LocalEndpoint}/") };
            using var engine = new LyricsEngine(log, new FakePlayback(new Playback(new Track("Missing", "Artist", "", TimeSpan.FromSeconds(100)), TimeSpan.FromSeconds(2), true)), sources, "auto", retry: TimeSpan.FromMilliseconds(300));
            engine.AddViewer();
            await Until(() => requests == lookups && engine.Frame.Peek().Current.Main == "No synced lyrics");
            // Each lookup waits 0.8 s for the song's length to settle: time for one more than allowed.
            await Task.Delay(2000);
            engine.RemoveViewer();
            Eq((control, requests), (control, lookups));
        }

        // Paused in the middle of a word-timed line, nothing moves, so the widget slows down; playing, it does not.
        foreach (var isPlaying in new[] { true, false })
        {
            var log = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
            var storage = new MemoryStorage();
            var playing = new Track("Paused", "Artist", "", TimeSpan.FromSeconds(100));
            await new LyricsCache(storage).WriteAsync(playing, "auto", Lyrics.Parse("[00:01.00]<00:01.00>one <00:05.00>two <00:30.00>"), DateTimeOffset.Now, default);
            using var sources = new LyricsSources(log) { Cache = new LyricsCache(storage) };
            var source = new CountingPlayback(new Playback(playing, TimeSpan.FromSeconds(3), isPlaying));
            using var engine = new LyricsEngine(log, source, sources, "auto");
            engine.AddViewer();
            await Until(() => engine.Frame.Peek() is { Current.Main: "one two" } shown && shown.Logo != isPlaying);
            var before = source.Reads;
            await Task.Delay(1000);
            engine.RemoveViewer();
            Eq((isPlaying, source.Reads - before > 14), (isPlaying, isPlaying));
        }

        // A new line is sent one slot low once, then in its place, also when it repeats the line before it. Nothing else is
        // sent while it slides: the client draws the way.
        {
            var log = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
            var storage = new MemoryStorage();
            var playing = new Track("Slide", "Artist", "", TimeSpan.FromSeconds(100));
            await new LyricsCache(storage).WriteAsync(playing, "auto", Lyrics.Parse("[00:01.00]same\n[00:05.00]same\n[00:09.00]same\n[00:20.00]end"), DateTimeOffset.Now, default);
            using var sources = new LyricsSources(log) { Cache = new LyricsCache(storage) };
            var source = new CountingPlayback(new Playback(playing, TimeSpan.FromSeconds(3), true));
            using var engine = new LyricsEngine(log, source, sources, "auto");
            engine.AddViewer();
            await Until(() => engine.Frame.Peek() is { Line: 0, Logo: false });
            var sent = new List<(int, bool)>();
            source.Now = new Playback(playing, TimeSpan.FromSeconds(5), true);
            var last = engine.Frame.Peek();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < 600)
            {
                if (engine.Frame.Peek() is var shown && !ReferenceEquals(shown, last))
                {
                    sent.Add((shown.Line, shown.Arriving));
                    last = shown;
                }

                await Task.Delay(1);
            }

            engine.RemoveViewer();
            Eq(string.Join(" ", sent), "(1, True) (1, False)");
        }

        // The jump one slot down carries no transition, or the line would slide down first; the way back up does.
        // Reduce motion keeps the line in place and only fades, and Light does not even fade.
        foreach (var (setting, jumps, slides, fades) in new[] { ("", true, true, true), (",\"reduceMotion\":true", false, false, true), (",\"animation\":\"light\"", false, false, false) })
        {
            var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
            var surface = System.Text.Json.JsonSerializer.Deserialize<MacroDeck.Ui.Model.Surfaces.UiSurface>(
                "{\"kind\":\"widget\",\"sessionMode\":\"shared\",\"attributes\":{\"widgetType\":\"x\",\"data\":{\"visibleLines\":3" + setting + "}}}", options)!;
            var state = new MacroDeck.Ui.Runtime.UiState<LyricsFrame>(new(T("a"), T("b"), T("c"), T("d"), Arriving: true));
            var tile = typeof(LyricsIntegration).GetMethod("Tile", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                .Invoke(null, [surface, (Func<LyricsFrame>)(() => state.Value)])!;
            using var view = new MacroDeck.Ui.Runtime.UiView(surface, (MacroDeck.Ui.Dsl.UiElement)tile);
            string Tree() => System.Text.Json.JsonSerializer.Serialize(view.Tree, options);
            var arriving = Tree();
            state.Value = state.Value with { Arriving = false };
            view.DrainPatches();
            var placed = Tree();
            Eq((setting, arriving != placed), (setting, jumps));
            // Only the fades of the two lines that keep their strength stay on.
            Eq((setting, arriving.Split("easeOut").Length - 1), (setting, jumps ? 2 : fades ? 4 : 0));
            Eq((setting, placed.Split("easeOut").Length - 1), (setting, (slides ? 4 : 0) + (fades ? 4 : 0)));
            Eq((setting, placed.Split("easeInOut").Length - 1), (setting, (slides ? 1 : 0) + (fades ? 1 : 0)));
        }

        // Two versions of a song under one name, told apart by their length, each get their own lyrics.
        {
            var log = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
            var storage = new MemoryStorage();
            var edit = new Track("Same", "Artist", "", TimeSpan.FromSeconds(100));
            await new LyricsCache(storage).WriteAsync(edit, "auto", Lyrics.Parse("[00:01.00]short version"), DateTimeOffset.Now, default);
            await new LyricsCache(storage).WriteAsync(edit with { Duration = TimeSpan.FromSeconds(200) }, "auto", Lyrics.Parse("[00:01.00]long version"), DateTimeOffset.Now, default);
            using var sources = new LyricsSources(log) { Cache = new LyricsCache(storage) };
            using var spicetify = new SpicetifyPlayback(log, port: 0);
            using var engine = new LyricsEngine(log, spicetify, sources, "auto");
            spicetify.Accept("""{"title":"Same","artist":"Artist","duration":100000,"position":2000,"playing":true}""");
            engine.AddViewer();
            await Until(() => engine.Frame.Peek().Current.Main == "short version");
            spicetify.Accept("""{"title":"Same","artist":"Artist","duration":200000,"position":2000,"playing":true}""");
            await Until(() => engine.Frame.Peek().Current.Main == "long version");
            engine.RemoveViewer();
        }

        // Spotify's API, answered by a stand-in.
        {
            var log = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
            var storage = new MemoryStorage();
            const string login = "spotify-login.json";
            await storage.WriteAsync(login, """{"clientId":"c","refreshToken":"old"}""", default);

            // The widget closing while Spotify replaces the refresh token: the new one is still saved.
            var renewal = new TaskCompletionSource();
            var answer = new TaskCompletionSource();
            using var account = new SpotifyAccount(log, new StandIn(async (_, token) =>
            {
                renewal.TrySetResult();
                await answer.Task.WaitAsync(token);
                return new(System.Net.HttpStatusCode.OK) { Content = new StringContent("""{"access_token":"a","refresh_token":"new","expires_in":3600}""") };
            }));
            await account.LoadAsync(storage, default);
            using (var closing = new CancellationTokenSource())
            {
                var renewing = account.AccessTokenAsync(closing.Token);
                await renewal.Task;
                await closing.CancelAsync();
                answer.SetResult();
                await Task.WhenAny(renewing);
            }

            Eq((await storage.ReadAsync(login, null, default)).Content!.Contains("\"new\""), true);

            // Told to wait for an hour: the song on screen goes, with the reason, instead of playing on.
            var limited = false;
            using var playback = new SpotifyPlayback(account, log, new StandIn((_, _) =>
            {
                var response = new HttpResponseMessage(limited ? System.Net.HttpStatusCode.TooManyRequests : System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"currently_playing_type":"track","progress_ms":1000,"is_playing":true,"item":{"id":"1","name":"T","artists":[{"name":"A"}],"album":{"name":"B"},"duration_ms":100000}}"""),
                };
                response.Headers.RetryAfter = limited ? new(TimeSpan.FromHours(1)) : null;
                return Task.FromResult(response);
            }));
            await Until(() => playback.ReadAsync(default).Result is not null);
            limited = true;
            await Until(() => playback.ReadAsync(default).Result is null);
            Eq(playback.Problem, "Spotify is limiting requests; waiting");
        }

        // What the widget sends must pass Macro Deck's own message checks: at most 32 levels deep, and each update well under
        // the 64 KB limit ("session.ping" is any type the reader knows; it checks every message alike). A new line of sixteen long words (Lyrics.MaxWordsByWord) with eight ad-lib words (Lyrics.MaxAdLibWordsByWord), in a picked font and colour, is the largest.
        // More lines add more, each long with an ad-lib, all changing at once as the lines slide: five is the most with
        // three layouts for the lines around the current one, nine the most with one.
        foreach (var visible in new[] { 3, 5, 9 })
        {
            var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
            var surface = System.Text.Json.JsonSerializer.Deserialize<MacroDeck.Ui.Model.Surfaces.UiSurface>(
                """{"kind":"widget","sessionMode":"shared","attributes":{"widgetType":"x","data":{"fontFaceId":"arial-400-5-oblique","textColor":"#22c55e","backgroundColor":"transparent","fontSize":21,"visibleLines":"""
                + visible + "}}}",
                options)!;
            IReadOnlyList<LyricWord> Each(string text, double at) => [.. text.Split(' ').Select((w, i) => new LyricWord(at + (i * 0.3), at + (i * 0.3) + 0.3, w))];
            LyricText Timed(string text, double at) => new(text, "", Each(text, at));
            const string adLibs = "everybody together tonight yeah whatever remember forever beautiful";
            const string aloneLibs = "everybody together tonight yeah whatever remember forever beautiful somewhere happened wanted yesterday wonderful understand everywhere celebrate";
            var longest = Timed("everything everybody wanted somewhere tonight beautiful remember forever together whatever happened yesterday wonderful understand everywhere celebrate", 8)
                with { AdLib = adLibs, AdLibWords = Each(adLibs, 8.1) };
            var shorter = Timed("I've been on my own for long enough", 0);
            var outer = 0;
            LyricsFrame Full(LyricsFrame f)
            {
                if (visible == 3)
                {
                    return f;
                }

                var o = new LyricText((outer++ % 2 == 0 ? "everything everybody wanted somewhere tonight beautiful " : "remember forever together whatever happened yesterday ")
                    + "wonderful understand everywhere celebrate everything everybody wanted somewhere", adLibs);
                return f with { Back5 = o, Back4 = o, Back3 = o, Ahead2 = o, Ahead3 = o, Ahead4 = o, Outgoing = f.Outgoing.Main.Length > 0 ? f.Outgoing : o };
            }

            var state = new MacroDeck.Ui.Runtime.UiState<LyricsFrame>(Full(new(LyricText.Empty, LyricText.Empty, shorter, longest, Clock: 0.5)));
            var tile = typeof(LyricsIntegration).GetMethod("Tile", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                .Invoke(null, [surface, (Func<LyricsFrame>)(() => state.Value)])!;
            using var view = new MacroDeck.Ui.Runtime.UiView(surface, (MacroDeck.Ui.Dsl.UiElement)tile);
            Sendable(new { sessionId = "s", tree = view.Tree });
            view.DrainPatches();
            // Then a line that is only an ad-lib, timed word by word, drawn at the line's own size.
            var alone = new LyricText("", aloneLibs, null, Each(aloneLibs, 20));
            foreach (var frame in new[] { state.Value with { Clock = 1.0 }, new LyricsFrame(LyricText.Empty, shorter, longest, LyricText.Empty, true, Clock: 8.2), new LyricsFrame(shorter, longest, alone, LyricText.Empty, true, Clock: 20.2) })
            {
                state.Value = Full(frame);
                Send();
                // The second update of a new line, which slides it into place.
                state.Value = state.Value with { Arriving = false };
                Send();
            }

            void Send()
            {
                foreach (var patch in view.DrainPatches())
                {
                    Sendable(new { sessionId = "s", patch });
                }
            }

            void Sendable(object arguments)
            {
                var envelope = new MacroDeck.Plugin.Protocol.Envelope.ProtocolEnvelope
                {
                    Type = "session.ping", Id = "1", ProtocolVersion = 1, SentAt = DateTimeOffset.UtcNow,
                    Payload = System.Text.Json.JsonSerializer.SerializeToElement(new { kind = "k", operation = "o", arguments }, options),
                };
                var bytes = MacroDeck.Plugin.Protocol.Envelope.ProtocolEnvelopeWriter.WriteToUtf8Bytes(envelope);
                var read = MacroDeck.Plugin.Protocol.Envelope.ProtocolEnvelopeReader.Read(bytes);
                Eq(read.Succeeded ? "" : read.Error?.ToString(), "");
                // 62 KB: the five layouts put this worst case near 60 KB, and 2 KB stay spare under the hard limit.
                Eq(bytes.Length < 62 * 1024, true);
            }
        }

        // At every setting the fields allow: no line touches the next at any point of a slide, a line a little too wide for
        // one layout drops to at most 1.55 times smaller text and never to a size already tried, and all lines stay in the tile.
        {
            var type = typeof(LyricsIntegration).GetNestedType("Look", System.Reflection.BindingFlags.NonPublic)!;
            object Look(int lines, double spacing, int font) => Activator.CreateInstance(type, [null, null, false, false, true, null, font / 14.0, "center", lines, spacing, true])!;
            (string Key, double Size, int Rows)[] Layouts(object look, string name) => ((string, double, int)[])type.GetProperty(name)!.GetValue(look)!;
            double Get(object look, string name) => Convert.ToDouble(type.GetProperty(name)!.GetValue(look));
            double Call(object look, string name, params object[] with) => (double)type.GetMethod(name)!.Invoke(look, with)!;

            foreach (var lines in Enumerable.Range(3, 7))
            {
                foreach (var spacing in Enumerable.Range(17, 14).Select(s => s / 20.0))
                {
                    foreach (var font in Enumerable.Range(7, 15))
                    {
                        var at = $"{lines} lines, {spacing} spacing, font size {font}";
                        var look = Look(lines, spacing, font);
                        var (current, around) = (Layouts(look, "Current"), Layouts(look, "Around"));
                        var position = (double offset) => Call(look, "Position", offset);
                        // Rows are 1.2 times their size apart, and the letters of the last one need no more than their size.
                        double Tall(double size, double rows) => size * ((1.2 * rows) - 0.2);
                        double Half(int slot, double slide) =>
                            (slot == 0 ? current : around).Max(l => Tall(l.Size, l.Rows)) / 2 * Call(look, "Zoom", slot, Math.Abs(slot + slide));
                        var (above, below) = ((int)Get(look, "Above"), (int)Get(look, "Below"));
                        foreach (var slide in new[] { 0, 0.25, 0.5, 0.75, 1 })
                        {
                            for (var slot = -above - 1; slot < below; slot++)
                            {
                                Eq((at, slot, slide, position(slot + 1 + slide) - position(slot + slide) >= Half(slot, slide) + Half(slot + 1, slide) - 1e-9), (at, slot, slide, true));
                            }
                        }

                        var line = position(2) - position(1);
                        // A line with an ad-lib still fits with the ad-lib's row past three lines.
                        var zoom = Call(look, "AdLibZoom", new LyricText("a", "b"), 0);
                        Eq((at, lines == 3 || current.Max(l => Tall(l.Size, l.Rows + 0.65)) * zoom <= (2 * position(1)) - line + 1e-9), (at, true));
                        var middle = Get(look, "Middle");
                        Eq((at, spacing > 1 || (position(above) - middle + (line / 2) <= 0.5 && position(below) + middle + (line / 2) <= 0.5)), (at, true));

                        Eq((at, current.Length, current.Select(l => l.Key).Distinct().Count()), (at, 5, 5));
                        foreach (var (larger, smaller) in current.Zip(current.Skip(1)))
                        {
                            // 1.55: three rows at the closest spacing need 3.4 times their size, two rows 2.2 times.
                            Eq((at, smaller.Key, larger.Size / smaller.Size <= 1.55), (at, smaller.Key, true));
                            Eq((at, smaller.Key, smaller.Size < larger.Size || smaller.Rows > larger.Rows), (at, smaller.Key, true));
                        }
                    }
                }

                // A short line keeps the three-line size with any count, and closer lines shrink wrapped ones by a ninth at most.
                Eq((lines, Layouts(Look(lines, 1, 14), "Current")[0].Size), (lines, 0.11));
                foreach (var name in new[] { "Current", "Around" })
                {
                    Eq((lines, name, Layouts(Look(lines, 0.85, 21), name).Zip(Layouts(Look(lines, 1, 21), name)).All(p => p.First.Size >= p.Second.Size * 0.88)), (lines, name, true));
                }
            }

            // The font size field works with many lines too: at seven lines, 21 once drew the same text as 14.
            Eq(Layouts(Look(7, 0.85, 21), "Current")[0].Size >= 0.16, true);
            Eq(Layouts(Look(7, 0.85, 21), "Around")[0].Size * 0.75 >= 0.06, true);
            // A widget saved with closer lines than the field allows now is shown at its lowest.
            var read = typeof(LyricsIntegration).GetMethod("ReadLineSpacing", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            Eq(read.Invoke(null, [System.Text.Json.JsonDocument.Parse("""{"lineSpacingPercent":70}""").RootElement]), 0.85);
        }

        // Words grow in full while the row's spare holds their growth, and less, by one share, past it,
        // so overlapping words never widen the row: a wider row made the layout switch and the line flicker.
        {
            var scale = typeof(LyricsIntegration).GetMethod("GrowthScale", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            double Scaled(double grown) => (double)scale.Invoke(null, [grown])!;
            Eq(Scaled(0), 1.0);
            Eq(Scaled(1.5), 1.0);
            Eq(new[] { 1.6, 2.0, 4.0 }.All(g => Scaled(g) < 1 && Math.Abs((g * Scaled(g)) - 1.5) < 1e-9), true);
            // Widths by letter: "attention" is narrower than "mmmmmmmmm", and kana as wide as a full em.
            var width = typeof(LyricsIntegration).GetMethod("Width", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            double Wide(string t) => (double)width.Invoke(null, [t])!;
            Eq(Wide("attention") < Wide("mmmmmmmmm") * 0.6, true);
            Eq(Wide("あい"), 2.0);
            Eq(Wide("사랑"), 2.0);
        }

        // The lyrics server saves a song once, never one without a length (it matches every version, so one user could
        // fill it with another version's lyrics), and a fix by hand applies within 3 s of its length only.
        {
            var data = Directory.CreateTempSubdirectory().FullName;
            try
            {
                var fetches = 0;
                var complete = true;
                var server = new LyricsServer.LyricsStore(data, (_, _, _) =>
                {
                    fetches++;
                    return Task.FromResult((Lyrics.Parse("[00:01.00]fetched"), complete));
                }, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
                var played = new Track("Song", "Artist", "", TimeSpan.FromSeconds(100));
                await server.GetAsync(played, LyricsChoices.Auto, CancellationToken.None);
                await server.GetAsync(played, LyricsChoices.Auto, CancellationToken.None);
                Eq(fetches, 1);
                await server.GetAsync(played with { Duration = TimeSpan.Zero }, LyricsChoices.Auto, CancellationToken.None);
                await server.GetAsync(played with { Duration = TimeSpan.Zero }, LyricsChoices.Auto, CancellationToken.None);
                Eq(fetches, 3);
                // Nor a pick made while a source did not answer.
                complete = false;
                await server.GetAsync(played with { Duration = TimeSpan.FromSeconds(200) }, LyricsChoices.Auto, CancellationToken.None);
                Eq((await server.GetAsync(played with { Duration = TimeSpan.FromSeconds(200) }, LyricsChoices.Auto, CancellationToken.None)).Complete, false);
                Eq(fetches, 5);
                // Only the song saved is in the admin page's search, once however often it is saved, and gone when forgotten.
                Eq(server.Search("").Count, 1);
                Eq(server.Search("artist")[0].Title, "Song");
                Eq(server.Search("nothing").Count, 0);
                // A song saved before the index existed is named the next time it is served.
                File.Delete(Path.Combine(data, "saved.jsonl"));
                var older = new LyricsServer.LyricsStore(data, (_, _, _) => throw new InvalidOperationException("served from the file"), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
                Eq(older.Search("").Count, 0);
                await older.GetAsync(played, LyricsChoices.Auto, CancellationToken.None);
                await older.GetAsync(played, LyricsChoices.Auto, CancellationToken.None);
                Eq(older.Search("").Count, 1);
                Eq(File.ReadAllLines(Path.Combine(data, "saved.jsonl")).Length, 1);
                server.Forget(played, LyricsChoices.Auto);
                Eq(server.Search("").Count, 0);

                // Admin sign-ins outlive a restart, end after 30 days or on sign-out, and the file holds no session.
                var signedAt = DateTimeOffset.UtcNow;
                var signIns = Path.Combine(data, "sessions.json");
                var session = new LyricsServer.Sessions(signIns).Create(signedAt);
                Eq(new LyricsServer.Sessions(signIns).Valid(session, signedAt.AddDays(29)), true);
                Eq(new LyricsServer.Sessions(signIns).Valid(session, signedAt.AddDays(31)), false);
                Eq(new LyricsServer.Sessions(signIns).Valid(session[..63] + (session[63] == 'A' ? 'B' : 'A'), signedAt), false);
                Eq(File.ReadAllText(signIns).Contains(session, StringComparison.Ordinal), false);
                // The admin API's door: the token or a live session, nothing else; only the token makes a session.
                const string adminToken = "0123456789abcdef0123456789abcdef";
                var door = new LyricsServer.Sessions(signIns);
                Eq(door.Allowed("", null, adminToken, signedAt), false);
                Eq(door.Allowed("Bearer wrong", null, adminToken, signedAt), false);
                Eq(door.Allowed("", new string('A', 64), adminToken, signedAt), false);
                Eq(door.Allowed("Bearer " + adminToken, null, adminToken, signedAt), true);
                Eq(door.Allowed("", session, adminToken, signedAt), true);
                Eq(LyricsServer.Sessions.HasToken("", adminToken), false);
                var leaving = new LyricsServer.Sessions(signIns);
                leaving.Remove(session);
                Eq(new LyricsServer.Sessions(signIns).Valid(session, signedAt), false);
                File.WriteAllText(Path.Combine(data, "overrides.json"), """[{"title":"Song","artist":"Artist","duration":100,"lyrics":"[00:01.00]fixed"}]""");
                Eq((await server.GetAsync(played with { Duration = TimeSpan.FromSeconds(102) }, LyricsChoices.Auto, CancellationToken.None)).Lines[0].Text.Main, "fixed");
                Eq((await server.GetAsync(played with { Duration = TimeSpan.FromSeconds(105) }, LyricsChoices.Auto, CancellationToken.None)).Lines[0].Text.Main, "fetched");
                // A fix in TTML keeps each word's timing.
                File.WriteAllText(Path.Combine(data, "overrides.json"), """[{"title":"Song","artist":"Artist","duration":0,"lyrics":"<tt><body><div><p begin=\"1.0\"><span begin=\"1.0\" end=\"1.4\">fixed</span> <span begin=\"1.4\" end=\"2\">words</span></p></div></body></tt>"}]""");
                Eq((await server.GetAsync(played, LyricsChoices.Auto, CancellationToken.None)).Lines[0].Text.Words?.Count, 2);
                // Two fixes for one song, their lengths a second apart: the newer one is served.
                File.WriteAllText(Path.Combine(data, "overrides.json"), """[{"title":"Song","artist":"Artist","duration":100.4,"lyrics":"[00:01.00]older"},{"title":"Song","artist":"Artist","duration":101.2,"lyrics":"[00:01.00]newer"}]""");
                Eq((await server.GetAsync(played, LyricsChoices.Auto, CancellationToken.None)).Lines[0].Text.Main, "newer");
                // A fix that names a source asks for that source's pick, whatever the widget chose.
                string? pinnedChoice = null;
                var pinned = new LyricsServer.LyricsStore(data, (_, choice, _) =>
                {
                    pinnedChoice = choice;
                    return Task.FromResult((Lyrics.Parse("[00:01.00]pinned"), true));
                }, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
                File.WriteAllText(Path.Combine(data, "overrides.json"), """[{"title":"Pinned","artist":"Artist","duration":0,"lyrics":"","source":"deezer"}]""");
                Eq((await pinned.GetAsync(new Track("Pinned", "Artist", "", TimeSpan.FromSeconds(100)), LyricsChoices.Auto, CancellationToken.None)).Lines[0].Text.Main, "pinned");
                Eq(pinnedChoice, "deezer");
            }
            finally
            {
                Directory.Delete(data, recursive: true);
            }
        }

        // The admin page's shift moves every LRC and TTML time, none before 0; its LRC of a source's lines reads back the same.
        {
            Eq(LyricsServer.FixText.Shift("[00:01.00]a <00:01.50>b\n[01:59.99]c", 0.5), "[00:01.50]a <00:02.00>b\n[02:00.49]c");
            Eq(LyricsServer.FixText.Shift("[00:00.20]a", -1), "[00:00.00]a");
            Eq(LyricsServer.FixText.Shift("<p begin=\"00:01.000\" end=\"2s\">", 1), "<p begin=\"2.000s\" end=\"3.000s\">");
            var exported = Lyrics.Parse("[00:01.00]<00:01.00>one <00:01.50>two\n[00:03.00]three (yeah)");
            var again = Lyrics.Parse(LyricsServer.FixText.ToLrc(exported));
            Eq(again[0].Text.Words?.Count, 2);
            Eq(again[0].Text.Words?[1].Start, 1.5);
            Eq(again[1].Text, exported[1].Text);
        }

        // The variables follow one engine: a second widget's engine waits until the first one stops.
        {
            var api = System.Reflection.DispatchProxy.Create<MacroDeck.Sdk.Variables.IVariableApi, FakeVariables>();
            var sent = ((FakeVariables)(object)api).Sent;
            var variables = new LyricsVariables(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            await variables.AttachAsync(api);
            object a = new(), b = new();
            variables.Claim(a);
            variables.Publish(b, "B", "", "", "");
            Eq(sent.Contains("B"), false);
            variables.Publish(a, "A", "", "", "");
            Eq(sent.Contains("A"), true);
            variables.Release(a);
            variables.Publish(b, "B", "", "", "");
            Eq(sent.Contains("B"), true);
        }


        // Spotify login from another device: the pasted address ends the wait like the callback, and is checked like it.
        {
            using var account = new SpotifyAccount(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            Eq(account.Paste("http://127.0.0.1:43219/callback?code=x"), "Press Connect Spotify first, then paste the address the browser ends on.");
            string? refused = null;
            var result = await account.LoginAsync("client", _ =>
            {
                refused = account.Paste("https://example.com/");
                Eq(account.Paste($"{SpotifyAccount.RedirectUri}?code=x&state=not-this-login"), "Finishing the login.");
                return Task.FromResult(true);
            }, CancellationToken.None);
            Eq(refused, "That is not the address Spotify sent the browser to. Copy the whole address from its address bar.");
            Eq(result, "Spotify's answer did not match this login. Try again.");

            // A connection the browser opened and says nothing on must not hold up the real answer behind it.
            using var silent = new System.Net.Sockets.TcpClient();
            using var real = new System.Net.Sockets.TcpClient();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            result = await account.LoginAsync("client", async _ =>
            {
                await silent.ConnectAsync("127.0.0.1", SpotifyAccount.CallbackPort);
                await real.ConnectAsync("127.0.0.1", SpotifyAccount.CallbackPort);
                await real.GetStream().WriteAsync("GET /callback?code=x&state=not-this-login HTTP/1.1\r\n\r\n"u8.ToArray());
                return true;
            }, limit.Token);
            Eq(result, "Spotify's answer did not match this login. Try again.");
        }

        // MPRIS on Linux: gdbus's GVariant text, quotes and '>' inside strings, several artists, and ads skipped.
        {
            var answer = """({'CanPlay': <true>, 'Metadata': <{'mpris:trackid': <'/com/spotify/track/1'>, 'mpris:length': <uint64 215000000>, 'xesam:album': <"It's > Album">, 'xesam:artist': <['One', "Two's"]>, 'xesam:title': <'Say \'hi\' "now"'>}>, 'PlaybackStatus': <'Playing'>, 'Position': <int64 12500000>, 'Volume': <1.0>},)""";
            Eq(MprisPlayback.Parse(answer), new Playback(new Track("Say 'hi' \"now\"", "One, Two's", "It's > Album", TimeSpan.FromSeconds(215)), TimeSpan.FromSeconds(12.5), true));
            Eq(MprisPlayback.Parse("({'Metadata': <{'mpris:trackid': <'/com/spotify/ad/9'>, 'xesam:title': <'Ad'>}>, 'PlaybackStatus': <'Playing'>},)"), null);
            Eq(MprisPlayback.Parse(@"({'Metadata': <{'xesam:title': <'New \U0001fae8 \u00e9 \\U0001fae8'>}>, 'PlaybackStatus': <'Playing'>},)")!.Track.Title, "New \U0001fae8 \u00e9 \\U0001fae8");
            Eq(MprisPlayback.Parse("({'Metadata': <@a{sv} {}>, 'PlaybackStatus': <'Stopped'>},)"), null);
            Eq(MprisPlayback.Parse("({'Metadata': <{'xesam:title': <'T'>}>, 'PlaybackStatus': <'Paused'>, 'Position': <int64 0>},)")!.Playing, false);
        }

        // Spotify's Linux app often reports position 0 all the time: the position is counted on from the answer before.
        {
            Playback At(string title, double seconds, bool playing = true) => new(new Track(title, "Artist", "", TimeSpan.FromSeconds(100)), TimeSpan.FromSeconds(seconds), playing);
            double Placed(Playback now, Playback? before, double since) => MprisPlayback.Placed(now, before, TimeSpan.FromSeconds(since)).Position.TotalSeconds;
            Eq(Placed(At("a", 0), At("a", 10), 1), 11.0);
            Eq(Placed(At("a", 0, playing: false), At("a", 10, playing: false), 1), 10.0);
            // On repeat it starts again after its end.
            Eq(Placed(At("a", 0), At("a", 99.5), 1), 0.5);
            // A new song started somewhere since the last answer; after a long gap, or from a pause, that says nothing.
            Eq(Placed(At("b", 0), At("a", 50), 0.25), 0.125);
            Eq(Placed(At("b", 0), At("a", 50), 30), 0.0);
            Eq(Placed(At("b", 0), At("a", 50, playing: false), 0.25), 0.0);
            Eq(Placed(At("b", 0), null, 1), 0.0);
            // A real position is taken as it is.
            Eq(Placed(At("a", 42), At("a", 10), 1), 42.0);
        }

        // Spicetify: the extension's reports, who may connect, and a song cleared when Spotify goes.
        {
            using var spicetify = new SpicetifyPlayback(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, 43299);
            Eq(SpicetifyPlayback.Allowed(null), true);
            Eq(SpicetifyPlayback.Allowed("https://xpui.app.spotify.com"), true);
            Eq(SpicetifyPlayback.Allowed("https://example.com"), false);
            Eq(spicetify.Accept("not json"), false);
            Eq(spicetify.Accept("""{"title":"Song","artist":"Artist","album":"Album","duration":200000,"position":1000,"playing":false,"next":{"title":"After","artist":"B","duration":"x"}}"""), true);
            var paused = await spicetify.ReadAsync(CancellationToken.None);
            Eq(paused, new Playback(new Track("Song", "Artist", "Album", TimeSpan.FromSeconds(200)), TimeSpan.FromSeconds(1), false));
            Eq(spicetify.Next, new Track("After", "B", "", TimeSpan.Zero));
            spicetify.Accept("""{"title":"Song","position":1000,"playing":true}""");
            await Task.Delay(120);
            Eq((await spicetify.ReadAsync(CancellationToken.None))!.Position > TimeSpan.FromMilliseconds(1100), true);
            spicetify.Accept("{}");
            Eq(await spicetify.ReadAsync(CancellationToken.None), null);
            Eq(spicetify.Next, null);

            // Over the socket: the first read starts the listener; a web page's origin is turned away.
            for (var waited = 0; spicetify.Problem != "Waiting for Spotify with Spicetify" || !await Listening(); waited += 50)
            {
                if (waited > 5000)
                {
                    throw new InvalidOperationException("the Spicetify listener did not start in 5 s: " + spicetify.Problem);
                }

                await Task.Delay(50);
            }

            using (var page = new System.Net.WebSockets.ClientWebSocket())
            {
                page.Options.SetRequestHeader("Origin", "https://example.com");
                var refused = false;
                try
                {
                    await page.ConnectAsync(new Uri("ws://127.0.0.1:43299"), CancellationToken.None);
                }
                catch (System.Net.WebSockets.WebSocketException)
                {
                    refused = true;
                }

                Eq(refused, true);
            }

            using (var app = new System.Net.WebSockets.ClientWebSocket())
            {
                app.Options.SetRequestHeader("Origin", "https://xpui.app.spotify.com");
                await app.ConnectAsync(new Uri("ws://127.0.0.1:43299"), CancellationToken.None);
                await app.SendAsync("""{"title":"Live","artist":"A","position":5000,"playing":false}"""u8.ToArray(), System.Net.WebSockets.WebSocketMessageType.Text, true, CancellationToken.None);
                for (var waited = 0; (await spicetify.ReadAsync(CancellationToken.None))?.Track.Title != "Live"; waited += 20)
                {
                    if (waited > 5000)
                    {
                        throw new InvalidOperationException("the Spicetify report did not arrive in 5 s");
                    }

                    await Task.Delay(20);
                }

                Eq(spicetify.Problem, null);
                await app.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
            }

            for (var waited = 0; await spicetify.ReadAsync(CancellationToken.None) is not null; waited += 20)
            {
                if (waited > 5000)
                {
                    throw new InvalidOperationException("the song stayed after Spotify left");
                }

                await Task.Delay(20);
            }

            static async Task<bool> Listening()
            {
                try
                {
                    using var probe = new System.Net.Sockets.TcpClient();
                    await probe.ConnectAsync(System.Net.IPAddress.Loopback, 43299);
                    return true;
                }
                catch (System.Net.Sockets.SocketException)
                {
                    return false;
                }
            }
        }

        static void Eq<TValue>(TValue actual, TValue expected)
        {
            if (!Equals(actual, expected))
            {
                throw new InvalidOperationException($"expected {expected}, got {actual}");
            }
        }

        static LyricText T(string text) => new(text, "");

        static (double, string, IEnumerable<(double, double, string)>?) Line(double seconds, string text) => (seconds, text, null);

        static LyricsUpload U(string title, string artist) => new(title, artist, 200, "[00:01]x");

        // Lines every 4 seconds, stretched by speed, so a sped up version has the same words at other times.
        static string Lrc(double speed, int count, string extra) => string.Join("\n", Enumerable.Range(1, count).Select(i =>
            FormattableString.Invariant($"[{(int)(i * 4 * speed) / 60:00}:{i * 4 * speed % 60:00.00}]w{i}{extra}")));
    }
}

// Macro Deck variables kept in memory: finds every name and records the values set.
public class FakeVariables : System.Reflection.DispatchProxy
{
    public List<object> Sent { get; } = [];

    protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
    {
        switch (method!.Name)
        {
            case "GetByNameAsync":
                return Task.FromResult<MacroDeck.Sdk.Variables.VariableHandle?>(
                    new(Guid.NewGuid(), (string)args![0]!, MacroDeck.Sdk.Variables.VariableType.Text, "", null));
            case "SetValueAsync":
                lock (Sent)
                {
                    Sent.Add(args![1]!);
                }

                return Task.CompletedTask;
            default:
                throw new NotSupportedException(method.Name);
        }
    }
}

// Answers HTTP requests in a service's place.
sealed class StandIn(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => answer(request, token);
}

// A song source that always plays the same song.
sealed class CountingPlayback(Playback playback) : IPlaybackSource
{
    public Playback Now { get; set; } = playback;

    public int Reads { get; private set; }

    public string? Problem => null;

    public Track? Next => null;

    public Task<Playback?> ReadAsync(CancellationToken token)
    {
        Reads++;
        return Task.FromResult<Playback?>(Now);
    }
}

sealed class FakePlayback(Playback playback) : IPlaybackSource
{
    public string? Problem => null;

    public Track? Next => null;

    public Task<Playback?> ReadAsync(CancellationToken token) => Task.FromResult<Playback?>(playback);
}

// Plugin storage kept in memory, for the saved-lyrics checks.
sealed class MemoryStorage : MacroDeck.Sdk.Storage.IIntegrationStorage
{
    private readonly Dictionary<string, string> _items = [];

    public int Count => _items.Count;

    // Reads wait for this while set, to stop an engine in the middle of a load.
    public Task? Hold { get; set; }

    public async Task<MacroDeck.Sdk.Storage.IntegrationStorageReadResult> ReadAsync(string key, Func<string, bool>? isValid, CancellationToken cancellationToken)
    {
        if (Hold is { } hold)
        {
            await hold.WaitAsync(cancellationToken);
        }

        return _items.TryGetValue(key, out var content)
            ? isValid?.Invoke(content) != false ? MacroDeck.Sdk.Storage.IntegrationStorageReadResult.Found(content) : MacroDeck.Sdk.Storage.IntegrationStorageReadResult.Unreadable
            : MacroDeck.Sdk.Storage.IntegrationStorageReadResult.Missing;
    }

    public Task WriteAsync(string key, string content, CancellationToken cancellationToken)
    {
        _items[key] = content;
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string key, CancellationToken cancellationToken)
    {
        _items.Remove(key);
        return Task.CompletedTask;
    }
}
