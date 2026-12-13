# Design direction: Synced Lyrics widget

Written down from the owner's own requests while the widget was built. Change it here first, then in the code.

Dial: ENERGY 2 / RHYTHM 1 / MOTION 2

Design Read: a now-playing lyrics tile on a Macro Deck, read at a glance from arm's length while music plays,
in the style of Spotify's own lyrics view: centred lines that move up as the song goes.

## Song sources

- Spicetify gets its own extension rather than the WebNowPlaying one Spicetify ships: WebNowPlaying reports the
  position in whole seconds, too coarse for word timing, and uses port 8974, which Rainmeter's WebNowPlaying holds.
- The Spicetify listener is a WebSocket, not HTTP: Spicetify extensions already reach localhost that way, and a socket
  that closes tells the plugin Spotify has gone.
- Linux reads MPRIS by running `gdbus` rather than adding a D-Bus package: one process a second is cheap, and the
  plugin keeps no third-party dependency.

## Identity

- **Like Spotify's lyrics view, not a copy of it:** the current line in the middle, one line above and one
  below, the text moving up as the song moves on. Requested in those words.
- **Centred by default:** every line and subtitle is centred, the current line in the middle. Requested ("animated
  centrally"). The text align field lines the lyrics up on the left or right instead. Requested ("align doesnt do
  anything"). The current line always sits in the middle: a position field moved it to the top or bottom, which left
  half the tile empty, so it was taken out. Requested ("the position should be disabled").
- **The words are the design:** no frames, cards, icons or decoration around the lyrics. The tile's own face,
  or the background the user picks, is the only surface.

## Type

- Macro Deck's own interface font, so the tile looks at home among the other widgets on the deck.
- Bold for every lyric line: the tile is read at a glance from a distance, where regular weight thins out.
- Sizes are fractions of the tile's height so a taller tile gets bigger text; long lines step down from 0.11 to
  0.085 to 0.065 before anything is cut. Requested ("puntini": no ellipsis). A line drawn word by word is split
  into rows of even length, so 0.085 tries two rows before three: three rows of a line that fits in two left one
  word alone in the middle and pushed the line into its neighbours.
- The font size field (7 to 21, 14 by default) scales every size by its ratio to 14, a button label's default, so
  the lines never run into each other.
- Ad-libs (words in parentheses) sit under their line at 65% of its size, in the secondary colour.
  Requested ("sottotitolo sotto il testo").
- A line that is only an ad-lib, as "(Von, Von)" between verses, is drawn as a line of its own, at full size:
  as a subtitle under nothing it read as a gap. Requested ("some ad-libs are not under lines").
- KuGou, sometimes the only source timing each word, writes ad-libs as lines of their own without parentheses. A
  line another source has in parentheses at that time goes back under its line as an ad-lib, keeping its word
  timing, as Spotify shows it. Requested ("on spotify they are under ad-libs").
- When sources disagree on timing, each separate lrclib upload keeping a timing counts as one vote, not lrclib as a
  whole: KuGou and YouTube Music had a longer edit's timing (first line at 0:18) under the 1:54 "soak city (do it)",
  while four lrclib uploads had its real 0:08. Requested ("the lyrics of this song is completely late").

## Colour

- Text uses Macro Deck's theme roles: primary for the current line, secondary for the lines around it, so both
  themes stay readable (WCAG AA) with no colours of our own.
- When the user picks a background, the text switches to whichever of white or black reads better on it, with
  the softest grey that still passes 4.5:1 for the other lines. A transparent background gets a text shadow,
  because the colour behind it is unknown. Requested (background colour, then "trasparente").
- One accent: the mint green of the plugin's own mark (the middle lyric line), in the nothing-playing logo only. Our own mark, not Spotify's: Spotify's brand rules do not allow redrawing, zooming or turning their logo.

## Motion (dial 2: transitions, no choreography)

- The client draws the slides and the logo change, at its own frame rate (`UiTransition`, Macro Deck 27.1). A new line takes
  two updates: one puts it a slot low without a transition, and 70 ms later one gives it its place with a transition. Sent at
  once they would be drawn together, and the line would appear in place. Before 27.1 every step of a slide was an update
  of its own, which looked stepped.
- A new line slides up one slot in 0.6 s with an ease-out curve, starting 0.25 s before its time so it has
  mostly settled when it is sung, as in Spotify's own lyrics; neighbours shrink to 75%, and past three lines the current line
  grows from half its size, so it never reaches into them on its way. This is the requested
  Spotify-like movement, and it shows which line is new.
- When nothing plays, the lyrics fade and lift away while the logo fades in, zooms from 55% and turns upright
  from 25 degrees. Requested ("transition animated to the spotify logo", later changed to our own mark for the brand reason under Colour); the turn makes the change of state
  read as an event rather than a cut.
- When the lyrics source times each word (lrc.red, Unison, KuGou, NetEase), the current line is drawn word by word: a word
  turns from the secondary to the main colour when it is sung, grows 15% over 0.15 s and settles back over 0.3 s
  after its end. Requested ("make it bigger for each word, like Spicy Lyrics"). It grows by text size from the
  row's bottom line, so a growing word rises. Rows sit as close as wrapped lines (a growing word reaches over the row above for a moment), and an invisible spare on the side away from the alignment
  shrinks as the words grow, so the row keeps its size and the line never jumps. Word widths are guessed from each
  letter's width in Arial, and words that overlap grow less once the spare is used up: a row that widened or narrowed
  for one frame made the line flicker between layouts. An earlier guess by letter count, with a quarter's margin,
  shrank the spare too much for words like "attention", and the whole line grew into a bigger layout. Plain text, because a zoom transform
  around each word laid out differently on the PC and iPad clients. Ad-libs the source times too are drawn the same way, in their subtitle row at 65%. Lines without
  word timing look as before.
- A word-timed line whose last word ends 6 s or more before the next line steps back for a ♪ break once that word has
  settled, as if the lyrics marked the break. Requested ("when it goes to instrumental you should unzoom the current
  verse"). Lines timed by their start only have no known end, so they stay current until the next line; the owner chose
  that over guessing an end. 6 s, so the short pauses between sung lines do not flicker.
- Only words being sung still send a frame about every 36 ms, under Macro Deck's 30 updates per second, because a
  transition does not cover text size. Requested ("smoother").
- **Reduce motion** in the widget's settings turns off every slide, zoom, turn and word growth; only fades and word colours remain. The client leaves out its own
  transitions when the device asks for reduced motion, but it cannot tell the plugin, so word growth needs this setting.
- **Animation** sets how many updates the widget sends while words are sung: Smooth ticks every 36 ms, just under the 30 a second Macro Deck accepts, Balanced every 67 ms, and Light keeps each frame the same until a word lights up or the line changes, so equal frames send nothing. Light also turns the motion off, as Reduce motion does, and swaps the logo without fading.

## Layout (rhythm 1: one fixed composition)

- At least 2 columns wide; a narrower tile says so instead of squeezing the lyrics. Requested ("2 spaces").
- Lines sit 0.32 of the tile's height apart: three lines with room for a two-line wrap each.
- Past three lines the current line gets twice the height of each other line, and together they fill 0.96 of the tile.
  Giving every line the same height made seven lines at font size 21 draw the same small text as 14 ("smaller than they
  should be at 21 font size"), and room for a two-row wrap on every line made them too small to read ("the fonts seem
  really small"). A short line keeps the three-line size with any count.
- Each layout's size is capped so its rows fit in the line's height. Line spacing moves the lines and leaves one-row text
  alone: closer lines first use up the fifth of a row around the letters. Rows inside a wrapped line keep theirs, so a
  wrapped line shrinks by a ninth at most. Below 85% the lines would touch, so the field stops there, and a widget saved
  with less is shown at 85%.
- Where the cap makes both two-row sizes the same, the current line tries one row at a size between the one-row and
  two-row ones instead: a line too wide for one row once dropped to half the size of the line before it, which read as
  the zoom failing. A line with an ad-lib is zoomed down only as much as the ad-lib's row needs.
- The lines around the current one try one row first, at most 1.35 times larger than their two rows so they look alike.
  Past five lines they get only those two layouts, cut after two rows: more would take a slide past Macro Deck's 64 KB
  update limit. An even count shows the extra line above.
- Sizes and positions are sent with four decimals, far below a pixel: full fractions took a slide past the same limit.
