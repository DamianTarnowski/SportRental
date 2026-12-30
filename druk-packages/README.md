# Paczki Druku

Biblioteka PDF, którą składane są umowy, faktury i arkusze etykiet: [Druk](https://github.com/DamianTarnowski/druk) (Apache-2.0), wersja
`0.1.0-dev.3`, commit `ec27054`. Druk nie ma jeszcze wydania na nuget.org, dlatego paczki leżą tutaj, a `nuget.config` bierze `Druk` i `Druk.*`
wyłącznie z tego katalogu.

| Paczka | Po co |
|---|---|
| `Druk` | układ i zapis PDF (`SportRental.Admin/Services/Documents`) |
| `Druk.Fonts.Liberation` | krój zapasowy dla znaków, których nie ma w Outfit, np. cyrylicy i greki w nazwisku klienta |

Sumy sprawdza każdy build (`nuget/pakiety.props`), a ręcznie `sha256sum -c SHA256SUMS-0.1.0-dev.3.txt` w tym katalogu.

Podbicie wersji: wymień pliki `.nupkg` i plik sum, zmień wersję w `Directory.Packages.props` i sumy w `nuget/pakiety.props`, odśwież
`packages.lock.json` i obejrzyj wydruki. Nowa treść paczki to zawsze nowy numer, bo przy tym samym NuGet weźmie starą z pamięci podręcznej.
