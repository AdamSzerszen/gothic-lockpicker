# Test data / Dane testowe

## EN

### `screenshots/`
Real game screenshots used by `tests/GothicLockpicker.Vision.Tests/ScreenshotRegressionTests.cs`.

* `*.png` / `*.jpg` — a captured game frame. White padding at the bottom/right (added by some screenshot tools,
  e.g. a 1917x4000 PNG holding a 1917x1078 frame) is stripped automatically.
  `vid1_tNNN.N.jpg` / `vid2_tNNN.N.jpg` are frames extracted from the two recordings in `videos/` at time NNN.N s
  (JPEG q95 to keep the repo small; `GothicLockpicker.Lab convert --image x.png --out x.jpg`).
* `*.json` — optional sidecar label with the same base name. Every field is optional; missing fields are not checked:

```json
{
  "visible": true,            // lockpicking screen shown? (checked with the cheap IsPanelVisible)
  "plates": [0, 5, 3, 6, 1],  // pin position per plate, index 0 = front plate (lower-left), 0..6, 3 = center;
                              // position = holes between the pin and the bar's upper-left end
  "plateCount": 5,            // alternative to "plates" when positions are not labelled
  "selected": 2,              // selected plate index (same indexing), -1 = none
  "solved": false,
  "lockpicks": 99,            // number on the lockpick badge
  "profile": "custom.json"    // optional vision profile, relative to the screenshot
}
```

Labelled screenshots are tested at their native size and rescaled to 720p, 1440p and 2160p.
With no labels the regression test passes trivially. Screenshots labelled `"visible": true` (and unlabelled files
whose name contains `lock`) are also checked for the fixed-UI anchors, the key hints (OCR) and fade rejection.

### Video timeline (ground truth from recordings)
`GothicLockpicker.Lab timeline --video videos/x.mp4 --fps 10 --out timeline.csv --debug-dir dbg [--raw]` prints every
sampled reading and a debounced event list (selection changes, moves with per-plate deltas, lockpick count changes).
Use it to find frames worth labelling; `--raw` saves frames without the overlay.

### How to capture screenshots
1. Start the game (or GeForce NOW) in **borderless/windowed** mode and open a lock.
2. `GothicLockpicker.Lab capture --process "GeForceNOW*|Gothic*" --out testdata/screenshots/my-shot.png`
   (or any screenshot tool; PNG, no JPEG). From a recording: `GothicLockpicker.Lab frames --video rec.mp4 --every 0.5 --out dir`.
3. Write the `.json` label next to it.
4. Check: `GothicLockpicker.Lab detect --image testdata/screenshots --out debug/` (writes overlay images; `--dump masks/`
   writes intermediate masks), `GothicLockpicker.Lab ocr --image my-shot.png`.

### `videos/`
Raw recordings (not used by tests). Do not commit large files.

### Synthetic data
Synthetic frames are generated on the fly by `SyntheticLockRenderer` (`GothicLockpicker.Lab synth ...`,
detect them with `--profile synthetic`); nothing is stored here.

---

## PL

### `screenshots/`
Prawdziwe zrzuty ekranu gry używane przez `ScreenshotRegressionTests`.

* `*.png` — klatka gry. Białe pole na dole/z prawej (dodawane przez niektóre narzędzia do zrzutów) jest obcinane automatycznie.
* `*.json` — opcjonalna etykieta o tej samej nazwie (format jak wyżej; wszystkie pola opcjonalne):
  `visible` (czy widać minigrę), `plates` (pozycja bolca dla każdej płytki, indeks 0 = przednia płytka (lewa dolna), 0..6,
  3 = środek; pozycja = liczba otworów między bolcem a lewym górnym końcem listwy), `plateCount`, `selected`
  (zaznaczona płytka, -1 = brak), `solved`, `lockpicks` (liczba wytrychów), `profile`.
* `vid1_t*.jpg`, `vid2_t*.jpg` — klatki wycięte z nagrań w `videos/` (JPEG, żeby repozytorium było małe).

Oznaczone zrzuty są testowane w oryginalnym rozmiarze oraz przeskalowane do 720p, 1440p i 2160p. Bez etykiet test przechodzi
bez sprawdzania. Pliki bez etykiety z `lock` w nazwie są traktowane jako ekran otwierania zamka (sprawdzane: kotwice UI i OCR podpowiedzi klawiszy).

### Jak zrobić zrzuty
1. Uruchom grę (lub GeForce NOW) w trybie **okno bez ramki / okno** i otwórz zamek.
2. `GothicLockpicker.Lab capture --process "GeForceNOW*|Gothic*" --out testdata/screenshots/moj-zrzut.png`
   (albo dowolne narzędzie; PNG, nie JPEG). Z nagrania: `GothicLockpicker.Lab frames --video nagranie.mp4 --every 0.5 --out katalog`.
3. Obok zapisz etykietę `.json`.
4. Sprawdź: `GothicLockpicker.Lab detect --image testdata/screenshots --out debug/` oraz `GothicLockpicker.Lab ocr --image moj-zrzut.png`.
