# Synced Lyrics for Spotify

<a href="https://macro-deck.app/store/com.justtorood.synced-lyrics">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="https://assets.macro-deck.app/branding/Open%20in%20the%20Macro%20Deck%20Store%20Badge%20Dark.png">
    <img alt="Open in the Macro Deck Store" src="https://assets.macro-deck.app/branding/Open%20in%20the%20Macro%20Deck%20Store%20Badge%20Light.png" height="56">
  </picture>
</a>

A [Macro Deck 3](https://macro-deck.app) widget that shows the synced lyrics of the song playing on Spotify:
the previous, current and next line, sliding up as the song goes on. **Lines shown** in the widget's settings shows
up to 9 lines on a taller widget, and **Line spacing** brings them closer or spreads them apart.

- **Word by word:** when the lyrics source times each word, the current line lights up and each word grows a
  little as it is sung, ad-libs included. Lines of up to 16 words, with up to 8 ad-lib words, are drawn this way;
  longer ones, and lines from sources without word timing, show whole. **Word by word** in the widget's settings
  turns it off.
- **Ad-libs** (words in parentheses) appear as a smaller subtitle under their line. A line that is only an ad-lib
  is shown as a line of its own. KuGou writes ad-libs as separate lines without parentheses; when another source
  marks them, they go back under their line.
- **Long lines** shrink to fit instead of being cut off.
- When nothing is playing, the lyrics **fade into the plugin's own mark** (three lyric lines), and back when music resumes.
- **Background colour, transparent background and border** are set in the widget's edit panel, like Macro Deck's own widgets.
  Text switches to white or black, whichever stays readable on the colour you pick, or uses the **text colour** you set.
- **Font, font size and text align** (left, centre or right) come from the same panel.
- **Lyrics delay** moves the lyrics up to 5 seconds later or earlier, for a player or speaker that lags.
- **Reduce motion** in the same panel turns off the sliding, zooming, turning and word growth.
- **Animation** in the same panel sets how much the widget moves. Smooth is the full animation; Balanced sends about half the updates; Light only changes the tile when a line changes or a word lights up, without sliding or growing, for when a game or another heavy app makes the lyrics lag.
- **Romanization** shows Japanese lines in romaji and Chinese in pinyin, in place of the original, and spells out Korean,
  Hindi, Punjabi and Cyrillic (Russian, Ukrainian, Belarusian, Bulgarian, Serbian, Macedonian, Kyrgyz, told apart by
  the letters only each uses) in Latin letters. Romaji a lyrics source gives (LRCLIB uploads with them in parentheses) is used as it is; otherwise
  the plugin's server reads the Japanese with a dictionary, which gives each word its usual reading, not always the one
  sung. Romaji and pinyin come from the server, so they are missing while it is down; a romanized Japanese or Chinese
  line shows whole, not word by word, and a Chinese character with two readings gets its more common one. Hindi and
  Punjabi words that people spell otherwise than the rules come from a word list on the server (from Google's
  [Dakshina](https://github.com/google-research-datasets/dakshina) dataset, CC BY-SA 4.0); while it is down the rules
  spell every word.
- **Report wrong lyrics:** a button action that tells the plugin's server the song playing now has wrong lyrics, so
  they can be fixed for everyone. Your saved copy of that song is forgotten, so the fix shows the next time it plays.
- **Press actions:** like a button, the lyrics tile runs your own actions on a short, long or double press, set in its
  edit panel: report wrong lyrics, skip the song, or anything else Macro Deck can do.
- **Saved lyrics:** each song's lyrics are kept for 30 days, so a song played before loads at once, even when the
  sources are down. **Forget saved lyrics** clears them when a song has the wrong ones.
- **Variables** for other buttons, scripts and overlays: `synced_lyrics_title`, `synced_lyrics_artist`,
  `synced_lyrics_line` and `synced_lyrics_next`. They update while a lyrics widget is shown.

Not affiliated with or endorsed by Spotify or Macro Deck.

## Where the lyrics come from

In **Automatic** mode (the default) the widget asks several sources for each song and shows the version most of
them agree with:

| Source | Notes |
|---|---|
| [lrcmux](https://lrcmux.dev): Deezer, KuGou, YouTube Music | Asked once per source, so each answer can be compared. |
| [LRCLIB](https://lrclib.net) | Community lyrics; copies of one upload count once. |
| [lrc.red](https://lrc.red) | Matched to the exact recording by its length. |
| [Unison](https://unison.boidu.dev) | Community lyrics in Apple-style TTML. |
| [NetEase Cloud Music](https://music.163.com) | Large Chinese, Japanese and Korean catalogue; word by word for some songs. |

Every answer must be the same song (title and artist), and except for Unison, which gives no length, the same
length to within a few seconds. When versions disagree, the one whose timing others share wins. If none share it,
the words decide: for a remix or edit, the original song's lyrics are loaded only to tell which version's words
belong to this song. Of versions that agree, one that times each word is preferred, so it can be drawn word by
word. You can also pick one source in the widget's **Lyrics source** setting, or **Priority order**: the first
source that has synced lyrics, in the order of the **Source order** list: LRCLIB, lrc.red, Deezer, YouTube Music,
Unison, NetEase, KuGou unless you drag them into another order. Untick a source to skip it. The server applies the
order too.

The comparison runs on the plugin's own server, [`LyricsServer`](LyricsServer), so a song is fetched once for every
user and a song with wrong lyrics can be fixed there for all; when the server does not answer, the plugin asks the
sources itself.

## Where the song comes from

Set in the widget's **Song source** setting:

- **Spotify app on this PC** (default): on Windows, read from the media controls Windows shows for Spotify. On
  Linux, read over MPRIS with `gdbus` (part of GLib, on nearly every desktop) once a second; Spotify's Linux app
  often reports no position, so the plugin counts from the song's start and misses seeks. Use Spicetify for exact
  timing there.
- **Spotify account, any device**: follows Spotify on your phone or a speaker too, through Spotify's Web API.
  Spotify is asked once a second. Half way through each song the plugin also reads your queue once and loads the next
  song's lyrics, so they show the moment it starts.
- **Spotify app with Spicetify**: the Spotify app on this PC reports the song itself through a small
  [Spicetify](https://spicetify.app) extension, to the millisecond, including seeks and the song queued next. Works on
  Windows and Linux.

### Setting up the Spicetify option

1. Install [Spicetify](https://spicetify.app/docs/getting-started).
2. In the widget's settings, set **Song source** to **Spotify app with Spicetify** and press **Install extension**.
   The plugin writes its extension into Spicetify's `Extensions` folder and runs `spicetify config extensions
   synced-lyrics.js` and `spicetify apply`, which restarts Spotify. **Remove extension** undoes it and keeps your
   other extensions.

To do it by hand instead, copy [`spicetify/synced-lyrics.js`](spicetify/synced-lyrics.js) to Spicetify's `Extensions`
folder (`%appdata%\spicetify\Extensions` on Windows, `~/.config/spicetify/Extensions` on Linux), then run the same two
commands. To remove it, run `spicetify config extensions synced-lyrics.js-` and `spicetify apply`.

The extension connects only to `ws://127.0.0.1:43220` on the same PC. The plugin accepts it only from the Spotify app
and from programs on the PC, never from a web page.

### Setting up the Spotify account option

1. At [developer.spotify.com/dashboard](https://developer.spotify.com/dashboard), create an app.
2. Add the Redirect URI `http://127.0.0.1:43219/callback` exactly, and tick **Web API**.
3. Paste the app's **Client ID** in the widget's settings.
4. With the settings panel open, press **Connect Spotify** and allow access in the browser. From another device,
   that browser then shows an error page, since `127.0.0.1` there is the device itself: copy the page's whole address
   into **Address from the browser** and press **Finish login**.

The login uses PKCE, so no client secret is needed. The plugin only asks to read what is playing and what is queued
next, and keeps a refresh token in its own Macro Deck storage. **Disconnect** deletes it.

## Install

From the [Macro Deck Store](https://macro-deck.app/store/com.justtorood.synced-lyrics), or by hand:

1. Download the `.macroDeckPlugin` file from [Releases](../../releases), or build it yourself (below).
2. Double-click it, or use **Integrations → Install from file** in Macro Deck. It is not signed, so Macro Deck asks
   you to confirm.

Then add the **Synced Lyrics for Spotify** widget and make it at least **2 columns wide**.

Requires Macro Deck 27.1.0 or later and the .NET 10 runtime, on Windows or Linux (x64).

## Privacy

For each song, its title, artist and length are sent to lyrics.solotoro.dev, the plugin's own server, which asks the
sources listed above and keeps the lyrics it picks for 30 days, for everyone who plays the song. When NetEase or
LRCLIB has nothing under those names, the server asks musicbrainz.org for the song's names in their original script
(米津玄師 for Kenshi Yonezu) and tries again. **Report wrong lyrics** sends the song's title, artist and length to the
same server, which keeps them until the song is fixed. When the server does not answer, the title, artist, album and
length are sent to lrcmux.dev, lrclib.net, lrc.red, unison.boidu.dev and music.163.com directly. Nothing about you or
your account is sent to any of them. With the Spotify account option, the plugin talks to Spotify with your login, only
to read what is playing and what is queued next. With the Spicetify option, the extension sends the song only to the
plugin on the same PC. Saved lyrics stay in the plugin's own Macro Deck storage on your PC.

## Lyrics server

[`LyricsServer`](LyricsServer) is a small ASP.NET Core app built from the plugin's own lyrics code, run with Docker:

```powershell
docker compose -f LyricsServer/compose.yaml up -d --build
```

It keeps its saved songs, fixes and reports in the folder mounted at `/data`. Each user may ask for 30 songs a minute
and send 10 reports an hour. When the environment sets `ADMIN_TOKEN` to a random value of at least 32 characters, the
owner's page at `/admin` lists reported songs and fixes a song for everyone with LRC or TTML lyrics, or with one
source's lyrics; it also shows what each source answers for any song, how the sources are doing, and daily counts.
Without it there is no admin page. With `DISCORD_BOT_TOKEN` and `DISCORD_OWNER_ID` set too, a Discord bot messages the
owner each new report, with buttons to dismiss it or forget the saved lyrics; the owner adds the bot to a Discord
server they are in, or it cannot message them.
With `DISCORD_CLIENT_ID` and `DISCORD_CLIENT_SECRET` from that Discord app, and `https://<host>/admin/discord`
added to its OAuth2 redirects, the owner can also sign in to `/admin` with Discord; only `DISCORD_OWNER_ID` gets in,
for 12 hours. Its data files keep their own licences, named at the top of each: `pinyin.txt` the Unicode License
v3, `indic.txt` CC BY-SA 4.0.

## Build

With the [.NET 10 SDK](https://dotnet.microsoft.com/download) and the Macro Deck plugin CLI
(`dotnet tool install --global MacroDeck.Plugin.Cli --version 27.1.0-beta.3`):

```powershell
dotnet test macrodeck-synced-lyrics.slnx
```

```powershell
cd SpotifyLyrics; macrodeck-plugin build --output dist
```

The package lands in `SpotifyLyrics/dist`. Design choices and their reasons are in [DESIGN.md](DESIGN.md).

After a dependency change, regenerate the NuGet part of [THIRD-PARTY-NOTICES](THIRD-PARTY-NOTICES) from the
publish output with the Macro Deck skill's `inventory-dependencies.py SpotifyLyrics/bin/publish/win-x64 --notices`,
and keep the Windows SDK projection section at its end.

## License

[MIT](LICENSE)
