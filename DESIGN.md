# Design direction: Synced Lyrics widget

Written down from the owner's own requests while the widget was built. Change it here first, then in the code.

Dial: ENERGY 2 / RHYTHM 1 / MOTION 2

Design Read: a now-playing lyrics tile on a Macro Deck, read at a glance from arm's length while music plays,
in the style of Spotify's own lyrics view: centred lines that move up as the song goes.

## Identity

- **Like Spotify's lyrics view, not a copy of it:** the current line in the middle, one line above and one
  below, the text moving up as the song moves on. Requested in those words.
- **Centred:** every line and subtitle is centred. Requested ("animated centrally").
- **The words are the design:** no frames, cards, icons or decoration around the lyrics. The tile's own face,
  or the background the user picks, is the only surface.

## Type

- Macro Deck's own interface font, so the tile looks at home among the other widgets on the deck.
- Bold for every lyric line: the tile is read at a glance from a distance, where regular weight thins out.
- Sizes are fractions of the tile's height so a taller tile gets bigger text; long lines step down from 0.11 to
  0.085 to 0.065 before anything is cut. Requested ("puntini": no ellipsis).
- Ad-libs (words in parentheses) sit under their line at 65% of its size, in the secondary colour.
  Requested ("sottotitolo sotto il testo").

## Colour

- Text uses Macro Deck's theme roles: primary for the current line, secondary for the lines around it, so both
  themes stay readable (WCAG AA) with no colours of our own.
- When the user picks a background, the text switches to whichever of white or black reads better on it, with
  the softest grey that still passes 4.5:1 for the other lines. A transparent background gets a text shadow,
  because the colour behind it is unknown. Requested (background colour, then "trasparente").
- One accent: the mint green of the plugin's own mark (the middle lyric line), in the nothing-playing logo only. Our own mark, not Spotify's: Spotify's brand rules do not allow redrawing, zooming or turning their logo.

## Motion (dial 2: transitions, no choreography)

- A new line slides up one slot in 0.6 s with an ease-out curve; neighbours shrink to 75%. This is the requested
  Spotify-like movement, and it shows which line is new.
- When nothing plays, the lyrics fade and lift away while the logo fades in, zooms from 55% and turns upright
  from 25 degrees. Requested ("transition animated to the spotify logo", later changed to our own mark for the brand reason under Colour); the turn makes the change of state
  read as an event rather than a cut.
- Frames are sent about every 36 ms, under Macro Deck's 30 updates per second. Requested ("smoother").
- **Reduce motion** in the widget's settings turns off every slide, zoom and turn; only fades remain.

## Layout (rhythm 1: one fixed composition)

- At least 2 columns wide; a narrower tile says so instead of squeezing the lyrics. Requested ("2 spaces").
- Lines sit 0.32 of the tile's height apart: three lines with room for a two-line wrap each.
