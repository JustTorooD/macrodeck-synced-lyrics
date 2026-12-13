# Agent guidance

Rules for changing this Macro Deck 3 plugin. Keep this file current: when a rule here stops matching the
code, fix it in the same change. [README.md](README.md) is for people; [DESIGN.md](DESIGN.md) holds the
reasons behind the design choices. Read both before changing behaviour.

## Orientation

```
SpotifyLyrics/
  Program.cs              builder chain, nothing else
  manifest.json           identity, version, entrypoint, compatibility
  macrodeck-build.json    the win-x64 and linux-x64 publish targets
  LyricsIntegration.cs    the widget: settings, layouts, updates sent to Macro Deck
  LyricsEngine.cs         one per widget: follows the song, fetches, retries
  LyricsSources.cs        the lyrics sources and how their answers are compared
  Lyrics.cs               parsing, word timing, ad-libs, the word-by-word limits
  Romanization.cs         the Romanization setting: readings, and Korean, Cyrillic, Hindi, Punjabi by rule
  LyricsCache.cs          saved lyrics in the plugin's data directory
  LyricsVariables.cs      the synced_lyrics_* variables
  Playback.cs, Spotify.cs the song sources: Windows media controls (Windows build only), Spotify Web API
  Mpris.cs                the "this PC" source on Linux: MPRIS through gdbus, no D-Bus package
  Spicetify.cs            the Spicetify source: a WebSocket on 127.0.0.1:43220 for spicetify/synced-lyrics.js;
                          SpicetifyExtension installs or removes it through the user's spicetify CLI
spicetify/synced-lyrics.js the Spicetify extension users install; it talks only to that port; the plugin embeds it;
                          synced-lyrics.test.js beside it runs it against a stand-in for Spotify
SpotifyLyrics.Tests/
  Checks.cs               one NUnit test that runs every check, including the update size limit; it also compiles
                          LyricsServer/LyricsStore.cs to check what the server saves
LyricsServer.Tests/       starts the real server on a free port and asks it over HTTP: the admin page's door, fixes,
                          history, forgetting, limits for one user and for all, the bot's messages; it never reaches a
                          lyrics source
LyricsServer/             lyrics.solotoro.dev: the same comparison for every user, built from the plugin's own
                          Lyrics.cs, LyricsSources.cs, LyricsCache.cs and Romanization.cs; overrides.json in its data folder fixes a song,
                          reports.jsonl there lists songs users reported as wrong; Pinyin.cs adds Chinese readings from
                          pinyin.txt (Unicode's Unihan data, its licence notice at the top) to every answer
                          Indic.cs adds Hindi and Punjabi readings from indic.txt (Google's Dakshina lexicons, CC BY-SA
                          4.0, its notice at the top; only the words no annotator spelled the way Romanization.cs does)
                          Romaji.cs adds Japanese readings from the romaji service in romaji/ (Python, cutlet with
                          UniDic, pinned in requirements.txt with their licences), a second compose service with no
                          port of its own; without it Japanese gets only the romaji its sources give
                          Admin.cs and admin.html: the owner's page at /admin for reports and fixes (LRC or TTML, or
                          a source to always use, for songs added by Spotify link, read from open.spotify.com's public
                          page), a look at any song's sources, health, and daily counts in stats.json; the fixes
                          before each of the last 30 changes are kept in history/ to go back to (overrides.json.bak
                          still undoes the last one); saved.jsonl names the song behind each hashed file in cache/
                          for the saved songs search; only when /opt/synced-lyrics/admin.env on the VPS sets
                          ADMIN_TOKEN; never commit or print that token; a sign-in, by token or Discord, sets a 30-day
                          HttpOnly cookie whose SHA-256 Sessions.cs keeps in sessions.json
                          With DISCORD_CLIENT_ID and DISCORD_CLIENT_SECRET there too, the owner can sign in with
                          Discord (OAuth2, the identify scope); never commit or print that secret
                          Discord.cs: a bot that messages the owner each new report with buttons, and when a source
                          fails 3 times in a row or answers again after that, only when admin.env
                          sets DISCORD_BOT_TOKEN and DISCORD_OWNER_ID; no Discord package, the REST API and gateway by
                          hand; never commit or print that token
```

The plugin asks the server first and falls back to the sources. After a change to those four files, redeploy the
server too (on the VPS, in `/opt/synced-lyrics/src`: `docker compose -f LyricsServer/compose.yaml up -d --build`), or
the server and the plugin pick differently. A change to `LyricsCache.Format` also starts the server's saved songs over.
Only the server sets `LookUpOriginalNames`: MusicBrainz allows one request a second per address, which every plugin
asking on its own would break.

Upstream SDK docs:
[Macro Deck 3 plugin development](https://github.com/Macro-Deck-App/Macro-Deck-3/tree/main/docs/plugin-development).
Look there for SDK behaviour rather than guessing.

## Store gate

Fetch these again before calling a change done; the policy changes over time:

- Creator Guidelines: <https://api.macro-deck.app/api/v1/public/creator-guidelines>
- Blocked packages: <https://api.macro-deck.app/api/v1/public/dependency-policy/blocked-packages>
- Minimum SDK and allowed Macro Deck packages: <https://api.macro-deck.app/api/v1/public/dependency-policy/sdk>

The Macro Deck packages, `compatibility.macroDeck` in the manifest, and `cli-version` in
`.github/workflows/release.yml` stay on the same SDK version. Never add a third-party package without the
owner's approval; after any dependency change, regenerate [THIRD-PARTY-NOTICES](THIRD-PARTY-NOTICES) as the
README says.

## Rules for this plugin

- One target framework per build: `net10.0-windows10.0.19041.0`, or `net10.0` when built with `-r linux-x64`.
  Windows-only code stays behind `#if WINDOWS`. `entrypoints`, `macrodeck-build.json` and the CI matrix list the same
  platforms (win-x64, linux-x64).
- The Spicetify listener binds 127.0.0.1 only and turns away any browser origin but the Spotify app's. The
  extension's message fields (title, artist, album, duration, position, playing, next) are its contract with the
  plugin: change both together.

- A widget update must stay under Macro Deck's 64 KB limit, and all five layouts travel in each update.
  Raising `Lyrics.MaxWordsByWord` or `Lyrics.MaxAdLibWordsByWord`, the most lines shown, or the layouts of the lines
  around the current one means rerunning the size check in `Checks.cs` with the new worst case.
- A change to the lines' sizes or layouts is looked at before a release: a short, a medium and a long line, at the
  default settings and at 9 lines, 85% spacing and font size 21. `Checks.cs` checks how far the size drops between
  layouts at every setting, not whether it looks right. Offer a test build to the user who asked for it.
- A bug fix comes with a test that fails without it: put the bug back once to see it fail.
- A custom priority order travels inside the lyrics choice (`priority:` and its sources), so the saved lyrics, the
  server's answer and a report all follow it. It is saved as the `providerOrder` list; until that is saved,
  `providerPriority1` to `7` from the contributor's build are read, so their users keep their order.
- The sources are third-party services. Every fetch forwards the cancellation token and fails soft; a
  failure shows "Lyrics unavailable" and retries later rather than looping.
- Saved lyrics and the Spotify refresh token live only in the plugin's data directory. Never log a token.
- Variable ids (`synced_lyrics_*`) and setting keys are persisted in user data: never rename them.
- Log through Serilog. Log and exception messages stay English.
- Comments in English, only for constraints the code cannot show. No emoji, banners or em dashes.

## Verifying a change

```powershell
dotnet build macrodeck-synced-lyrics.slnx -c Release -warnaserror
dotnet test macrodeck-synced-lyrics.slnx
node --test spicetify/synced-lyrics.test.js
macrodeck-plugin test --project SpotifyLyrics --required-only
cd SpotifyLyrics; macrodeck-plugin build --output dist
macrodeck-plugin validate --level publication --artifact dist/<id>-<version>.macroDeckPlugin
```

If conformance fails with a missing `MacroDeck.*` assembly after an SDK change, delete
`SpotifyLyrics/bin/publish` and rebuild: it holds the old SDK's DLLs.

## Workflow

- Work on a branch (`fix/`, `feature/`, `chore/`, `docs/`, `ci/`), never on `main`.
- One-line commit messages of at most 50 characters, no body, no AI attribution or co-author trailers.
- Do not push, tag, release or open a pull request unless the owner asks.
- Publishing a GitHub release whose tag matches `manifest.json`'s version runs the release workflow, which
  builds and submits the Store package.
