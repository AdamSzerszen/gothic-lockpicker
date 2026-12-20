# Gothic Lockpicker

[![CI](https://github.com/AdamSzerszen/gothic-lockpicker/actions/workflows/ci.yml/badge.svg)](https://github.com/AdamSzerszen/gothic-lockpicker/actions/workflows/ci.yml)

Automatyczne otwieranie zamków w **Gothic 1 Remake**: aplikacja rozpoznaje minigrę na ekranie, wykrywa ukryte powiązania między płytkami, liczy optymalne rozwiązanie i sama wciska klawisze.
*Automatic lock opener for **Gothic 1 Remake**: reads the lockpicking minigame from the screen, discovers the hidden plate links, computes an optimal solution and presses the keys for you.*

> ⚠️ **Zapisz grę przed otwieraniem zamka albo miej zapas wytrychów.** Wykrywanie powiązań wymaga ruchów próbnych, które w rzadkich przypadkach mogą nadwyrężyć wytrych.
> *Save the game before picking or carry spare lockpicks — discovering links needs probe moves that may occasionally strain a pick.*

Aplikacja nie modyfikuje plików ani pamięci gry — działa wyłącznie przez obraz ekranu i symulację klawiatury.
*The app does not modify game files or memory — it only uses screen capture and simulated key presses.*

## Pobieranie / Download
Pobierz plik zip z **[najnowszego wydania](https://github.com/AdamSzerszen/gothic-lockpicker/releases/latest)**, rozpakuj go i uruchom `GothicLockpicker.exe`. Nie trzeba instalować .NET. Plik nie jest podpisany cyfrowo, więc Windows SmartScreen może pokazać ostrzeżenie.
*Download the zip from the **[latest release](https://github.com/AdamSzerszen/gothic-lockpicker/releases/latest)**, unpack it and run `GothicLockpicker.exe`. No .NET installation needed. The exe is not code-signed, so Windows SmartScreen may show a warning.*

## Tryby / Modes

| Tryb | Działanie |
|---|---|
| **Manualny / Manual** | Otwórz minigrę i wciśnij **F8**. Klawisze minigry ustawiasz w zakładce *Konfiguracja*. / Open the minigame and press **F8**; keys are configured in *Settings*. |
| **Auto** | Aplikacja obserwuje ekran; gdy pojawi się minigra, odczytuje z niej klawisze (OCR) i sama otwiera zamek. / The app watches the screen; when the minigame appears it reads the key hints (OCR) and opens the lock. |

**F9** przerywa w każdej chwili. / **F9** aborts at any time.

### Pamięć zamków / Lock memory
Aplikacja pamięta pięć ostatnio otwieranych zamków (skrzyń i drzwi). Jeśli coś przerwie otwieranie, wczytaj zapis gry albo otwórz zamek jeszcze raz: aplikacja wykorzysta to, czego już się dowiedziała.
*The app remembers the last five locks it worked on (chests and doors). If an attempt is interrupted, load your save or open the lock again: the app uses what it has already learned.*

## Wymagania / Requirements
- Windows 10 2004+ / Windows 11, x64
- Gra w trybie okna bez ramki lub pełnoekranowym / game in borderless or fullscreen mode
- Jeśli gra działa jako administrator, uruchom aplikację jako administrator / if the game runs elevated, run the app elevated too

## Budowanie / Building
```
dotnet build GothicLockpicker.slnx
dotnet test GothicLockpicker.slnx
dotnet publish src/GothicLockpicker.App -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o publish
```

## Wydawanie wersji / Releasing
Wypchnij tag albo użyj *Actions → Release → Run workflow*. GitHub Actions zbuduje, przetestuje i opublikuje paczkę.
*Push a tag or use Actions → Release → Run workflow. GitHub Actions builds, tests and publishes the package.*
```
git tag v0.2.0
git push origin v0.2.0
```

## Struktura / Layout
- `src/GothicLockpicker.Core` – model zamka, solver, sesja, tryb Auto, symulator
- `src/GothicLockpicker.Vision` – przechwytywanie ekranu, rozpoznawanie minigry, OCR podpowiedzi klawiszy
- `src/GothicLockpicker.Input` – SendInput (scan code'y), globalne skróty, okno gry
- `src/GothicLockpicker.App` – aplikacja WPF (PL/EN)
- `tools/GothicLockpicker.Lab` – narzędzie konsolowe do strojenia rozpoznawania
- `testdata/` – zrzuty ekranu z etykietami do testów regresyjnych

## Licencja / License
Kod projektu: [MIT](LICENSE). Biblioteki w paczce: [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
*Project code: [MIT](LICENSE). Libraries in the package: [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).*

To nieoficjalne narzędzie fanowskie, niepowiązane z twórcami ani wydawcą gry Gothic 1 Remake. Nazwa gry oraz fragmenty jej interfejsu w `templates/` i `testdata/` należą do ich właścicieli i nie są objęte licencją MIT.
*This is an unofficial fan-made tool, not affiliated with the developers or the publisher of Gothic 1 Remake. The game's name and the parts of its interface in `templates/` and `testdata/` belong to their owners and are not covered by the MIT license.*
