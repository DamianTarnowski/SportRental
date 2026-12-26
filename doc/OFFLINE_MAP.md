# Jak działa mapa bez kafelków ulic

[Próba z dwoma punktami](../docs/QUICKSTART.md) · [Widok aplikacji](../docs/SHOWCASE.md#telefon-i-mapa) · [Zapytanie o oferty](API_DOCUMENTATION.md#jak-porównać-mapę-z-katalogiem)

Mapa ma dwa niezależne źródła danych. Aplikacja pobiera z własnego API pasujące punkty odbioru, dostępność i ceny. Osobno Leaflet rysuje tło. Jeśli przeglądarka nie może pobrać mapy ulic, użytkownik nadal ma do dyspozycji listę adresów, ceny i odnośniki do ofert.

## Kiedy pojawia się schemat

- W profilu `katalog` i w testach z włączonym `Kombajn:OfflineMapTiles` aplikacja używa lokalnego schematu. Nie potrzebuje zewnętrznych usług mapowych.
- W zwykłym widoku aplikacja pobiera kafelki ulic z OpenStreetMap. Gdy cała pierwsza seria pobrań zakończy się błędami, aplikacja przełącza widok na lokalny schemat. Wskaźnik na mapie informuje o braku ulic.
- Gdy nie uda się uruchomić Leaflet, lista ofert pozostaje dostępna. Można ponowić próbę otwarcia mapy. Błąd pobierania ofert ma własny komunikat i osobny przycisk ponowienia.

Schemat ma pomóc porównać położenie miejscowości. Nie wyznacza tras dojazdu. Uruchomienie samej aplikacji wymaga połączenia z jej serwerem.

## Lokalizacja i filtr odległości

Lokalizację możesz wskazać na mapie albo udostępnić z przeglądarki. Położenie można zmienić, przeciągając niebieski znacznik. Aplikacja pamięta punkt w tej przeglądarce do siedmiu dni od ostatniej zmiany. Odświeżenie mapy nie wydłuża tego okresu. Przycisk **Wyczyść** usuwa punkt i limit odległości.

Promień ogranicza wyniki na mapie. Odległość w linii prostej obliczamy na podstawie współrzędnych punktów odbioru, niezależnie od kształtu granic na schemacie. Bez limitu punkty bez współrzędnych widać na końcu listy. Link do katalogu zachowuje filtry i daty. Nie zawiera współrzędnych użytkownika. Sam katalog może korzystać z zapisanej lokalizacji przy sortowaniu według odległości.

## Pochodzenie geometrii

[Plik z geometrią](../SportRental.Admin/wwwroot/maps/poland-reference.json) powstał z danych [Natural Earth 5.1.2](https://github.com/nvkelso/natural-earth-vector/releases/tag/v5.1.2) w skali 1 do 10 mln. [Autorzy udostępniają dane w domenie publicznej](https://www.naturalearthdata.com/about/terms-of-use/). Wersja źródłowa odpowiada rewizji `f1890d9f152c896d250a77557a5751a93d494776`.

[Generator](../scripts/maps/build-reference.mjs) przycina i upraszcza obrysy, wybiera polskie granice administracyjne i 24 miejscowości, a następnie zapisuje współrzędne w kolejności stosowanej przez Leaflet. Etykiety pojawiają się tylko tam, gdzie jest na nie miejsce. Źródłem nazw wypożyczalni, ich współrzędnych i kwot jest katalog RentSpot.

## Jak odtworzyć podkład

Gotowy plik jest częścią repozytorium. Do uruchomienia aplikacji nie trzeba pobierać danych ani uruchamiać generatora. Do odtworzenia wyniku użyj Node.js 22 lub nowszego i pięciu plików z [katalogu geojson wydania 5.1.2](https://github.com/nvkelso/natural-earth-vector/tree/f1890d9f152c896d250a77557a5751a93d494776/geojson). Zachowaj ich oryginalną zawartość.

```text
ne_10m_admin_0_countries.geojson
ne_10m_admin_1_states_provinces_lines.geojson
ne_10m_lakes.geojson
ne_10m_populated_places_simple.geojson
ne_10m_rivers_lake_centerlines.geojson
```

Z katalogu głównego projektu wykonaj poniższe polecenie, podając ścieżkę do pobranych plików i nazwę nowego pliku wyjściowego.

```sh
node scripts/maps/build-reference.mjs /path/to/geojson poland-check.json
git diff --no-index --ignore-cr-at-eol SportRental.Admin/wwwroot/maps/poland-reference.json poland-check.json
```

Generator sprawdza sumy SHA-256 źródeł. Dla tej wersji danych porównanie kończy się kodem 0 bez wydruku różnic.
