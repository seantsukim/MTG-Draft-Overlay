# MTG-Draft-Overlay

A Windows overlay for Magic: The Gathering drafts. It watches your screen and puts each card's **17Lands letter
grade** and **GIH WR** (Games-in-Hand win rate) on top of the card, colour coded. It works for one card or a whole
15-card pack, at any card size. Clicks and scrolling pass straight through to the game or website underneath.

```
┌──────────────┐
│ Card Name    │   green outline = A grades, yellow = C, red = F
│ ┌──────────┐ │
│ │   art    │ │
│ │┌────────┐│ │   ← badge: "B+ 58.3%"
│ └┤B+ 58.3%├┘ │
│  └────────┘  │   dashed orange outline + "?" = looks like an MTG card but could not be identified
│ rules text   │   grey "--" = identified, but 17Lands has too few games to grade it
└──────────────┘
```

## Use it

Requirements: Windows 10 2004 or newer, and the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

```bash
dotnet run --project src/DraftOverlay.App -c Release
```

1. Pick a **set code** (the list comes from 17Lands; you can also type one, e.g. `FDN`) and a **format**
   (PremierDraft, QuickDraft, ...), then press **Load set**. The first load of a set downloads its card images from
   Scryfall (about 30 to 60 s). After that the set loads from the local cache in about a second.
2. Choose the **monitor** the game is on. The overlay turns on automatically.
3. Draft. Badges appear on every Magic card on screen and follow cards as they move or are replaced.

| Action | How |
|---|---|
| Show or hide the overlay | `Ctrl+Alt+O`, the checkbox, or the tray icon menu |
| Quit completely | `Ctrl+Alt+Q`, the **Exit** button, closing the window, or tray icon → Exit |

Closing the window ends the process: the capture thread is stopped and joined, and the tray icon is removed.
Only one copy can run at a time.

## How it works

```
GDI screen capture (4 fps, ~1080p or less)
  → skip if the screen did not change (64x36 thumbnail diff)
  → CardDetector: Sobel edges → connected components → boxes with the 63:88 card aspect ratio
     whose outline really is an edge
  → CardFingerprint: resample each box to a fixed size (so size on screen does not matter):
     DCT perceptual hash of the whole card + of the art box, frame-layout thumbnail, border brightness
  → CardTracker: match boxes to last frame's cards, so moving cards keep their identification
  → CardIdentifier:
       nearest reference card (BK-tree over Hamming distance) within the threshold  → grade + GIH WR
       no match, but frame layout + black border look like Magic                    → "?" warning outline
       anything else (other card games, playing cards, windows, photos)             → nothing drawn
  → OverlayForm: click-through, top-most, never focused, excluded from screen capture
```

**Data.** `SetLoader` pulls ratings from 17Lands (`/card_ratings/data`; `ever_drawn_win_rate` is GIH WR) and card
images from Scryfall (`/cards/search`, following its rate-limit and User-Agent rules). It stores ratings and image
fingerprints in a local **SQLite** database (`%LOCALAPPDATA%\MtgDraftOverlay\cards.db`). Ratings are refreshed
when they are more than 6 hours old. If a site is down, cached data is used.

**Retries.** Every request uses `RetryPolicy`: exponential backoff with jitter, honouring `Retry-After`, for network
errors, timeouts, 408, 429 and 5xx responses. Permanent errors such as 404 are not retried. If a single card
image still fails, that card is skipped and listed in the log; the rest of the set still loads.

**Letter grades.** 17Lands does not publish how it calculates grades. This tool uses the common community method:
the z-score of a card's GIH WR against the set mean, in bands of one third of a standard deviation (A+ ≥ +2.0σ …
D- ≥ −1.67σ, otherwise F). Only cards with at least 200 GIH games are graded. Change the bands and minimum in
`GradeCalculator`.

### Complexity and resource use

With P = pixels analysed, N = card-shaped boxes on screen, and M = cards in the set:

| Step | Time | Memory |
|---|---|---|
| Capture, grayscale, edges, components | O(P) | O(P), buffers reused across frames |
| Box filtering + nested-box suppression (sort + spatial grid) | O(N log N) | O(N) |
| Tracking (grid candidates, IoU sort, greedy match) | O(N log N) | O(N) |
| Identification (BK-tree) | O(log M) per card on average, only for new or changed cards | O(M) |
| Reference data (SQLite + in-memory index) | built once per set in O(M log M) | O(M) |

Per frame this is O(P + N log N), and stored data is O(M). The BK-tree is logarithmic in practice. Its theoretical
worst case is O(M) per lookup, but M is at most a few hundred cards.

To keep CPU and GPU use low:
- Capture runs on one below-normal-priority background thread at 4 fps.
- Unchanged frames are skipped.
- Screens larger than 1080p are analysed at reduced resolution.
- Already identified cards are not re-identified.
- Only the changed parts of the overlay are repainted.
- Nothing runs on the GPU apart from normal window composition.

A 1080p frame with 15 cards and a 250-card set takes about 10 to 30 ms on one core. That is checked by
`PerformanceTests`.

## Tests

```bash
dotnet test tests/DraftOverlay.Core.Tests     # cross-platform, runs anywhere (51 tests)
dotnet test tests/DraftOverlay.App.Tests      # Windows only, needs an interactive desktop (sends real mouse input)
```

Core tests run on procedurally drawn screens (synthetic MTG cards, another game's yellow-bordered cards, and
playing cards) with faked HTTP. They cover:
- 1, 8 and 15 cards on screen
- card heights from 40 to 520 px
- no overlay on an empty screen
- no overlay on non-MTG cards
- the "?" warning for unrecognised MTG cards
- overlays following moving cards
- cards refreshing in place (a new pack)
- retries for 17Lands, Scryfall and image downloads
- cache fallback when the sites are down
- capture loop start, stop and restart with no leftover thread
- skipping unchanged frames
- frame time, and roughly linear scaling with card count

App tests (Windows) cover:
- real mouse clicks and wheel scrolls passing through a drawn badge to the window underneath
- the overlay never taking focus
- the window's click-through styles
- the process starting and exiting cleanly when its window is closed
- single-instance behaviour

### Checked against real card images

During development the pipeline was run on 96 real TRK card images from Scryfall. Each card was pasted onto
dark-gradient screens at 100, 160, 260 and 420 px tall, 4 to 16 cards per screen, and re-compressed as JPEG at
quality 75. Those images are not included in the repo.

| Card height | Correct | Wrong card | "?" shown | Missed |
|---|---|---|---|---|
| 100 px | 96 | 0 | 0 | 0 |
| 160 px | 96 | 0 | 0 | 0 |
| 260 px | 94 | 0 | 2 | 0 |
| 420 px | 96 | 0 | 0 | 0 |

- The same card matched at hash distance 0 to 8; two different cards were never closer than 30. The match
  threshold is 28.
- With only half the cards loaded as the "set", the other 96 cards × 4 sizes were shown as "?" 188 times and not
  shown 4 times. None was given a wrong name.

## Tuning and known limits

- **17Lands data availability.** At the time of writing (Dec 2026), the public `card_ratings/data` endpoint returns
  meaningful game counts only for the current set. It ignores date parameters, and older sets come back with
  almost no games. For those sets, cards are still recognised but shown with a grey "--" badge, and the app logs a
  warning.
- Thresholds were tuned on synthetic screens and on Scryfall images composited onto screens, not on live MTG Arena
  captures. Arena renders cards slightly differently, so you may need to adjust `DetectorOptions` (edge threshold, minimum card height) and `IdentifierOptions` (match distance, frame
  score, border tolerance).
- Cards that touch each other or other UI elements with no gap can merge into one box and be missed. Draft screens
  normally leave gaps between cards.
- Borderless, showcase and other special frames are recognised when they match their own Scryfall image. If such a
  card cannot be matched, it gets no "?" warning, because the warning relies on the standard black-bordered frame.
- The overlay must be excluded from screen capture (Windows 10 2004+). On older Windows the badges can interfere
  with detection; the app logs a warning in that case.
- Please be gentle with 17Lands and Scryfall. Data is cached, and requests are spaced and retried with backoff.

## Project layout

```
src/DraftOverlay.Core     net8.0, cross-platform: detection, hashing, tracking, 17Lands/Scryfall clients, SQLite cache
src/DraftOverlay.App      net8.0-windows WinForms: control window, overlay window, GDI capture, tray icon, hotkeys
tests/...                 xUnit tests for both
```

Card data courtesy of [17Lands](https://www.17lands.com/card_data); card images from [Scryfall](https://scryfall.com).
This is an unofficial fan tool, not affiliated with Wizards of the Coast, 17Lands or Scryfall.
