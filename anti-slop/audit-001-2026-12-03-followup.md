# antislop audit 001: follow-up (2026-12-03)

Approved: 1 to 7. Not touched: 8, 9, 10.

| # | Rule | Status | What changed | Evidence |
|---|---|---|---|---|
| 1 | R-25 | Fixed | Neighbour lines no longer fade to 40%; they use the theme's secondary text colour at full strength (#a0a0a0 dark, #666666 light: about 6.6:1 and 5.7:1 on the default tiles). Only a line leaving or arriving beyond one slot fades. | Theme values from Macro Deck's theming docs; contrast computed, not measured on a device. |
| 2 | R-25, R-34 | Fixed | A picked background now sets the text: pure white or pure black, whichever reads better, and the softest grey that still passes 4.5:1 for the other lines and ad-libs. Transparent or mostly see-through backgrounds turn on the text shadow. | Unit test: all 256 greys plus 9 colours give pairs of at least 4.5:1 (a mid grey caught a first version using near-black). Tree check: cream background gives black text; transparent gives a shadow. |
| 3 | R-39 | Fixed, with a limit | New **Reduce motion** switch in the widget's settings: lines change in place, the lyrics no longer lift, and the logo only fades (no zoom or turn). A plugin cannot read the device's own reduced-motion setting (the SDK only applies it to animated images), so it is a per-widget switch, off by default. | Tree check: the switch is in the settings panel. |
| 4 | R-39 | Fixed | The logo carries the accessible name "Nothing is playing on Spotify" while it is shown. | Tree check: the label is present when nothing plays. |
| 5 | R-27 | Fixed | Loading now shows "Loading lyrics" instead of "♪", which stays for instrumental breaks only. | Code: `LyricsEngine.cs`, song change. |
| 6 | R-35 | Partly done | Checked by tests, the package checks (0 errors, 0 warnings; 31 passed, 0 failed, 19 skipped) and the widget and settings trees. Screenshots in light and dark theme at 1x1, 2x1, 4x1 and 2x2 were prepared but the preview renderer could not start a browser on this PC, even outside the sandbox. A click-through in a real Macro Deck, including the phone or web client, still has to be done by the owner. | Not visually verified. |
| 7 | R-37 | Fixed | `DESIGN.md` records the direction from the owner's own requests, with the dials ENERGY 2 / RHYTHM 1 / MOTION 2 and a reason for every main choice. Linked from the README. | `DESIGN.md` |

## Second round: 8 to 10 (approved after the owner tested the package)

| # | Rule | Status | What changed | Evidence |
|---|---|---|---|---|
| 6 | R-35 | Owner-tested | The owner installed `com.justtorood.synced-lyrics` 1.0.0 with fixes 1 to 7 and reported that it works. Screenshots were still not possible on this PC. | Owner's report. |
| 8 | R-19 | Fixed | The logo's turn has a written purpose: it makes "nothing is playing" read as a change of state, not a cut. Written in DESIGN.md (Motion) and next to the value in code. | `LyricsIntegration.cs`, `Logo` |
| 9 | R-06 | Fixed | Reasons written for the font (Macro Deck's own, so the tile matches the deck) and for bold (read at a glance from arm's length). In DESIGN.md (Type) and next to `Weight` in code. | `LyricsIntegration.cs`, `Run` |
| 10 | R-31 | Fixed | One-line reasons next to every main value: line spacing 0.32, sizes 0.11 / 0.085 / 0.065, ad-lib 65%, neighbours at 75% size. The old 40% opacity no longer exists (fix 1). | `LyricsIntegration.cs` |

These were documentation-only changes; the widget behaves exactly as in the package the owner tested.

Outside this audit, later: the hand-drawn Spotify logo was replaced by the plugin's own mark (three lyric lines, same as its icon), and the plugin was renamed "Synced Lyrics for Spotify", both for Spotify's brand rules.
