# MTG-Draft-Overlay

A Windows overlay for Magic: The Gathering drafts. It watches your screen and puts each card's **17Lands letter
grade** and **GIH WR** (games-in-hand win rate) on the card, colour coded. It works for one card or a full 15-card
pack, at any card size. Clicks and scrolling go straight through to the game or website underneath.

```
┌──────────────┐
│ Card Name    │   outline in the grade's colour: green = A, yellow = C, red = F
│ ┌──────────┐ │
│ │   art    │ │
│ └──────────┘ │
│ rules text   │
│(B+│ 58.3%)   │   ← pill at the bottom-left: grade + GIH win rate
└──────────────┘
  ⌜        ⌝      orange corner marks + "?" = a Magic card the overlay cannot name
  ⌞        ⌟      grey "n/a" = named, but 17Lands has too few games (or it is a basic land)
```

## Use it

Requirements: Windows 10 version 2004 or newer, and the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

```bash
dotnet run --project src/DraftOverlay.App -c Release
```

1. **Set**: the list comes from Scryfall, newest first, and includes bonus sheets such as Special Guests. By default
   it picks the newest set that is old enough for 17Lands to have published its data.
2. **Format**: only formats that 17Lands has published data for are shown (Premier Draft, Traditional Draft, Quick
   Draft, Sealed, ...).
3. Press **Start overlay**. The first time you use a set, the app downloads 17Lands' game file (Premier Draft
   files are about 30 to 120 MB) and the card pictures from Scryfall. This takes about half a minute and shows a
   progress bar. After that, the set starts from the local cache in about a second.
4. Optional: click your **deck colours** (W U B R G) at any time during the draft. The numbers switch to decks of
   those colours.

| Action | How |
|---|---|
| Show or hide the overlay | `Ctrl+Alt+O`, or the Start / Stop button |
| Quit completely | `Ctrl+Alt+Q`, or close the window |

Closing the window ends the process: the capture thread is stopped and joined, and the overlay window is closed.
Only one copy can run at a time; starting a second one brings the first window forward.

## Where the numbers come from

The app uses the **[17Lands public datasets](https://www.17lands.com/public_datasets)** (CC BY 4.0): one gzip CSV
per set and format, holding **every game 17Lands has recorded for that set**. So grades and win rates cover the
whole history of the format, not just recent days.

- **GIH WR** = games won ÷ games played, counting each game where the card was in the opening hand or drawn.
  This is the same definition 17Lands uses.
- **Letter grade**: the card's GIH WR compared with the average of all graded cards in the set. The average is the
  middle of C, and each step (C → C+ → B- …) is 0.33 standard deviations. Cards need at least **500 GIH games** to
  be graded. Basic lands are never graded.
- **Deck colours**:
  - Nothing chosen: all decks.
  - One colour: every deck that includes it.
  - Two or more: decks of exactly those colours.

  If a card has too few games in the chosen decks, it shows its all-decks number instead, drawn lighter and marked
  "all". If fewer than 10 cards can be graded for the chosen colours, every card uses all decks.

For example, FDN Premier Draft (checked Dec 2026) has 791,159 games. Liliana, Dreadhorde General comes out A+
at 64.1%, and the average deck win rate is 54.6%.

The whole file is downloaded once (resuming if the connection drops), added up in a single streaming pass, and
reduced to a few counts per card and per deck-colour combination. Only those counts are stored, in a local
**SQLite** database (`%LOCALAPPDATA%\MtgDraftOverlay\cards.db`), so memory use stays low. Once a day the app checks
whether 17Lands has updated the file (a HEAD request comparing ETag / Last-Modified). It downloads again only if the
file changed. If 17Lands or Scryfall is down, the cached data is used.

**Retries.** Every request uses `RetryPolicy`: exponential backoff with jitter, honouring `Retry-After`, for network
errors, timeouts, 408, 429 and 5xx responses. Permanent errors such as 404 are not retried. If one card picture
still fails, that card shows "?" and the rest of the set still loads. Retries are shown in the window.

## How it works

```
GDI screen capture of the chosen monitor (4 fps, full size up to 1440p, averaged down above that)
  → skip if the screen did not change (64x36 thumbnail diff)
  → CardDetector: Sobel edges → connected components → boxes with the 63:88 card aspect ratio
     whose outline really is an edge
  → CardFingerprint: resample each box to a fixed size (so its size on screen does not matter):
     perceptual hash of the whole card and of the art, a 16x12 colour grid of the art,
     a frame-layout thumbnail, and the border brightness
  → CardTracker: match boxes to last frame's cards (overlap and similar size), so moving cards keep their
     identification and labels hold still: a box that wobbles by a few pixels does not move the outline,
     a frame where a card's edge is missed keeps the label as long as the card's picture is still there,
     a name is not dropped on one bad frame, and a card that leaves clears its label at once
  → CardIdentifier:
       art hash close to a set card (BK-tree shortlist), confirmed by its colours → grade + GIH WR
       no match, but frame layout + black border look like Magic                 → "?" corner marks
       anything else (other card games, playing cards, windows, photos)          → nothing drawn
  → OverlayWindow (WPF): click-through, top-most, never focused, excluded from screen capture
```

To decide which cards to recognise, the app takes every printing (regular, borderless, showcase...) of every card
in the set and its bonus sheets that appears in 17Lands' games. It also takes the newest printings of any other card
17Lands saw in them, such as Special Guests. It then downloads each picture once.

Cards are found two ways:
- Their closed outline.
- Where an outline touches something else (MTG Arena's flip-arrow badge on double-faced cards reaches across the
  gap to the next card), by cutting the merged shape at the gap between cards, or by pairing the card's two long
  vertical sides.

### Complexity and resource use

With P = pixels analysed, N = card-shaped boxes on screen, and M = cards in the set:

| Step | Time | Memory |
|---|---|---|
| Capture, luma/chroma, edges, components | O(P) | O(P), buffers reused across frames |
| Box filtering + nested-box suppression (sort + spatial grid) | O(N log N) | O(N) |
| Tracking (grid candidates, IoU sort, greedy match) | O(N log N) | O(N) |
| Identification (BK-tree) | O(log M) per card on average, only for new or changed cards | O(M) |
| Ratings for a deck-colour choice | O(M × 32) when the choice changes | O(M × 32) |
| 17Lands game file | one streaming pass when downloaded | O(M × 32) counts, file deleted afterwards |

Per frame this is O(P + N log N), and stored data is O(M).

To keep CPU and GPU use low:
- Capture runs on one below-normal-priority background thread at 4 fps.
- Unchanged frames are skipped.
- Already identified cards are not re-identified.
- The overlay window is hidden while no cards are on screen.
- The overlay is drawn in software, so the GPU is left to the game.

A 1080p frame with 14 cards takes about 40 to 60 ms on one core; an unchanged frame costs about 1 ms.

## Tests

```bash
dotnet test tests/DraftOverlay.Core.Tests     # cross-platform, runs anywhere (67 tests)
dotnet test tests/DraftOverlay.App.Tests      # Windows only, needs an interactive desktop (sends real mouse input)
```

Core tests run on procedurally drawn screens (synthetic MTG cards, another game's yellow-bordered cards, and
playing cards), with faked HTTP and generated 17Lands files. They cover:
- 1, 8 and 15 cards on screen
- card heights from 40 to 520 px
- no overlay on an empty screen, and none on non-MTG cards
- the "?" marks for unrecognised MTG cards
- overlays following moving cards
- steady labels: no flicker when a frame misses a card, no outline wobble, retries for boxes that failed once
- cards refreshing in place (a new pack)
- the 17Lands file parser, GIH counting, grade bands and the 500-game minimum
- deck-colour filtering and the all-decks fallback
- download resume after a dropped connection, and re-downloading only when 17Lands updates a file
- retries for 17Lands, Scryfall and pictures, and cache fallback when the sites are down
- capture loop start, stop and restart with no leftover thread
- frame time, and roughly linear scaling with card count

App tests (Windows) cover:
- real mouse clicks and wheel scrolls passing through a drawn badge to the window underneath
- the overlay never taking focus
- the click-through, no-activate and capture-exclusion window styles
- the overlay hiding when there are no cards
- the process starting, and exiting cleanly when its window is closed
- single-instance behaviour

### Checked against real data and pictures

- **Real screenshots (FRA)**, run through the pipeline with live 17Lands and Scryfall data:
  - Draftmancer pack (14 cards at 182×257 px): all 14 named and labelled. That includes a borderless land and a
    Special Guests card.
  - MTG Arena deck builder (27 cards at about 118×160 px, dark background): 23 named from a single frame, 0 wrong,
    and no label on desktop icons. Over a few frames of live capture 25 of the 27 are named (the tracker keeps what
    it has and retries the rest). Lyra, Archangel of Dawn's box is not found, and Gideon's Memorial's art doesn't
    closely match any Scryfall picture.
  - Label stability, replayed as 24 frames with jitter and missed detections: 0 on/off toggles for Draftmancer
    (26 before this change) and 15 for Arena (35 before), mostly cards appearing a few frames late rather than
    blinking.

- **End to end with live data**:
  - Set list from Scryfall, the FDN Premier Draft file from 17Lands (791,159 games), and the set's pictures.
  - First run took 37 s; later runs use the cache.
  - 14 real card pictures were laid out like a pick screen at 1920×1080, with 4 different random draws.
  - Result: all 56 cards were named correctly and labelled with their grade and win rate.
- **Recognition stress test**:
  - 96 real TRK cards at 100, 160, 260 and 420 px tall.
  - Pasted onto plain screens, and onto "Arena-like" screens with noise, blur, colour, brightness and contrast
    shifts, and a hover glow. JPEG quality 75.
  - Result: 762 of 768 placements were named correctly, 0 wrong. The 6 misses were on the distorted screens, and
    those cards were simply not labelled.
  - With only half the cards loaded as the "set", the other half were shown as "?" 376 times and not shown 8
    times. None was given a wrong name.

## Known limits

- **New sets.** 17Lands publishes a set's public file a few weeks after release. Until then the app says so.
- Thresholds were tuned on Scryfall pictures composited onto screens, not on live MTG Arena captures. If a card is
  missed or shows "?", you can adjust `DetectorOptions` and `IdentifierOptions`. An Arena screenshot helps.
- Cards that overlap, or touch other UI with no gap at all, can still be missed. Cards side by side with a small gap,
  even when joined by a badge, are handled.
- Card styles: every Scryfall printing of a set's cards is loaded (borderless, showcase, extended art, variations).
  An Arena-only cosmetic style that Scryfall has no picture for can show "?" until it matches another printing.
- A screenshot does not show the overlay: the overlay is hidden from screen capture on purpose, so it can't confuse
  its own card detection (or appear in your stream or recordings).
- The "?" marks rely on the standard black-bordered frame. A borderless or showcase card that cannot be matched gets
  no marks.
- The overlay must be excluded from screen capture (Windows 10 2004+). On older Windows the app logs a warning.
- Please be gentle with 17Lands and Scryfall. Data is cached, and requests are spaced and retried with backoff.

## Project layout

```
src/DraftOverlay.Core     net8.0, cross-platform: 17Lands/Scryfall clients, game-file aggregation, grades,
                          SQLite cache, detection, hashing, tracking, identification, capture loop
src/DraftOverlay.App      net8.0-windows WPF: control window, overlay window, GDI capture, hotkeys
tests/...                 xUnit tests for both
```

Win rates from the [17Lands public datasets](https://www.17lands.com/public_datasets) (CC BY 4.0); card list and
pictures from [Scryfall](https://scryfall.com). This is an unofficial fan tool, not affiliated with or endorsed by
Wizards of the Coast, 17Lands or Scryfall.
