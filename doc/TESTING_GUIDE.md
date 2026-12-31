# Jak sprawdzić RentSpot

Kod aplikacji, testy i dane przykładowe są rozdzielone od usług zewnętrznych. Uruchomienie testów lokalnych nie wymaga działającego konta Stripe, KSeF ani dostawcy AI.

## Zestawy

| Zestaw | Wymagane przypadki | Co sprawdza |
| --- | ---: | --- |
| [Klient](../scripts/qa/client-required.txt) | 263 | bUnit, strony SSR i interaktywne, formularze, obsługa terminów oraz kontrakty HTTP. |
| [Serwer](../scripts/qa/admin-required.txt) | 1016 | Testy domenowe i HTTP, integracja z PostgreSQL, transakcje, rozliczenia, generowanie dokumentów i izolacja wypożyczalni. |
| [Przeglądarka](../scripts/qa/e2e-required.txt) | 138 | Playwright w Chromium, zakup, panel partnera, dane w bazie, testowy odbiornik poczty i dostępność z axe-core. |

Łącznie bramka obejmuje **1417 przypadków**. Źródłem list są pliki `scripts/qa/*-required.txt`. Po zmianie nazwy lub dodaniu testu zaktualizuj właściwy plik w tym samym commicie. [Test spójności przewodnika](../SportRental.Admin.Tests/GuideCatalogTests.cs) porównuje liczby w tabeli i w instrukcji dla autorów z katalogami.

## Szybki test z czystej kopii

W katalogu rozwiązania wykonaj [przygotowanie środowiska](../docs/QUICKSTART.md). Do testów komponentów klienta wystarczą SDK i przywrócone pakiety.

```bash
dotnet restore SportRentalHybrid.sln --locked-mode
dotnet build SportRentalHybrid.sln -c Release --no-restore -warnaserror
dotnet test SportRental.Client.Tests -c Release --no-build
dotnet test SportRental.Admin.Tests -c Release --no-build --filter "FullyQualifiedName~CartServiceTests|FullyQualifiedName~RentalGuardsAvailabilityTests"
```

Ten ostatni filtr sprawdza operacje koszyka i reguły dostępności bez tworzenia bazy. Pełne potwierdzenie współbieżności wymaga PostgreSQL.

## PostgreSQL

[PostgresFixture](../SportRental.Admin.Tests/Integration/Infrastructure/PostgresFixture.cs) wybiera bazę w następującej kolejności.

1. W bramce używa klonu udostępnionego przez Kombajn. Zmienna `KOMBAJN_DB_CONNECTION_STRING` należy do środowiska testowego. Nie ustawiaj jej na własną bazę.
2. Przy samodzielnym uruchomieniu ustaw `SR_TEST_DB` w środowisku testów. Użyj istniejącego klastra testowego i konta z prawem tworzenia baz. Zestaw utworzy i usunie własną bazę tymczasową.
3. Istniejący wariant Testcontainers działa wyłącznie po świadomym włączeniu `SR_TEST_USE_CONTAINERS=1` w środowisku z dozwolonymi kontenerami. Domyślna konfiguracja nie uruchamia Dockera.

Testy **czyszczą dane** w bazie roboczej. Wartość `SR_TEST_DB` zachowaj poza repozytorium i wyklucz poniższym filtrem testy wymagające wcześniej przygotowanej bazy lub zewnętrznych usług.

```bash
dotnet test SportRental.Admin.Tests -c Release --no-build --filter "Category!=RequiresLiveServices&Category!=RequiresLiveDb"
```

## Przykład z nartami

[Wersja offline](../docs/SHOWCASE.md#trzy-pary-nart) zawiera zapisy zajętości jednego dnia od 09:00 do 16:00. Każda z 28 cyfr oznacza liczbę zajętych par w kolejnym kwadransie. Pole `returnSlot` jest liczbą kwadransów od 09:00. Wartość 12 oznacza zwrot o 12:00, a 13 zwrot o 12:15.

[Test z PostgreSQL](../SportRental.Admin.Tests/Integration/SkiAvailabilityExampleTests.cs) ustawia 17 możliwych godzin zwrotu drugiej pary. Dla każdej zakłada jeden zestaw wynajmów z aktywnym koszykiem i drugi z blokadą wygasającą dokładnie w chwili sprawdzenia. Porównuje zapisane kwadranse z `PeaksAsync`. Następnie dla każdej z 25 godzin odbioru od 09:00 do 15:00 sprawdza wynik `ForTenantAsync` dla całego okresu do 16:00. Daje to **850 wariantów** w jednym teście.

Po przygotowaniu izolowanej bazy według instrukcji powyżej wykonaj polecenie z katalogu rozwiązania.

```bash
dotnet test SportRental.Admin.Tests -c Release --no-build --filter "FullyQualifiedName~SkiAvailabilityExampleTests|FullyQualifiedName~GuideCatalogTests"
```

[Drugi test dostępności](../SportRental.Admin.Tests/Integration/InventoryAvailabilityPostgresTests.cs) porównuje obliczenia serwera z liczeniem minuta po minucie dla wielu produktów.

## Pomiar wyszukiwania w katalogu

[Test katalogu](../SportRental.Admin.Tests/Integration/CatalogSearchProfileTests.cs) sprawdza listę i mapę względem niezależnie obliczonej liczby wyników, liczby dostępnych produktów i najniższej kwoty za termin. W zwykłym przebiegu korzysta z 300 produktów. Zmienna `SR_PROFILE_CATALOG=1` rozszerza próbę do 24 punktów po 500 produktów i uruchamia pomiar. Sam czas nie wpływa na wynik testu.

Po kompilacji Release użyj ustawień PostgreSQL z poprzedniej sekcji. Test czyści bazę testową przed dodaniem fikcyjnego katalogu. Nigdy nie wskazuj bazy z rzeczywistymi danymi.

```bash
SR_PROFILE_CATALOG=1 dotnet test SportRental.Admin.Tests -c Release --no-build \
  --filter FullyQualifiedName~CatalogSearchProfileTests \
  --logger "console;verbosity=detailed"
```

Dla każdego zapytania wiersz `CATALOG` zawiera nazwę widoku, frazę, spodziewane wyniki, liczbę poleceń SQL zawierających porównanie tekstu oraz czasy z dziewięciu serii po dwóch rozgrzewkach. Pomiar zaczyna się przed wywołaniem metody API, kończy po zwróceniu `IResult`. Lista zwraca pierwsze 12 pozycji posortowanych według kosztu terminu. Mapa zwraca po jednym podsumowaniu na wypożyczalnię.

W [zapisanym pomiarze](measurements/catalog-search.json) z 26 grudnia 2026 r. użyto .NET 11.0.1, konfiguracji Release i lokalnego PostgreSQL 17.12. Wersja odniesienia to `229ea8b` z dołączonym wyłącznie powyższym plikiem testu. Aby powtórzyć porównanie, zbuduj ją w osobnym katalogu z tym samym testem. Następnie wykonaj pomiar kolejno na wersji wcześniejszej, dwa razy na zmienionej i ponownie na wcześniejszej. Dla każdej frazy i widoku połącz obie serie z tej samej wersji i wyznacz medianę z 18 czasów. [Omówienie wyników](../CASE_STUDY.md#ile-razy-trzeba-przeczytać-opisy-produktów) obejmuje również wariant bez frazy.

## Pomiar kosztu wyceny sezonowej

[Test wyceny](../SportRental.Admin.Tests/Services/SeasonalQuoteTests.cs) porównuje wynik za trzy sztuki przy stawce bazowej 80 zł. Prosty wariant wybiera regułę dzień po dniu. [Kod używany przez serwer](../SportRental.Admin/Services/PriceCalculator.cs) przelicza stawkę przy zmianie reguły. Oba warianty wyznaczają cenę średnią i sumę pozycji. Test w każdym przebiegu sprawdza poprawność tych liczb, a na życzenie wypisuje również koszty obliczeń.

Po kompilacji Release uruchom w Bash tylko ten przypadek.

```bash
SR_PROFILE_PRICING=1 DOTNET_TieredCompilation=0 DOTNET_PROCESSOR_COUNT=1 \
  dotnet test SportRental.Admin.Tests -c Release --no-build \
  --filter FullyQualifiedName~Quote_MatchesCalendarPricingFromOneDayThroughAnEntireSeason \
  --logger "console;verbosity=detailed"
```

Wiersze `PRICING` podają mediany z siedmiu serii po rozgrzaniu kodu. Każda seria obejmuje oba warianty w naprzemiennej kolejności. Pola `calendarUs` i `quotedUs` pokazują mikrosekundy na jedną pozycję. `calendarBytes` i `quotedBytes` mierzą bajty przydzielone na tym samym wątku. Pomiar obejmuje samą arytmetykę i wybór stawek, z pominięciem sieci, bazy i renderowania strony. Powtórz go w zbliżonych warunkach obciążenia.

## Pełna bramka

Na hoście z zainstalowanym Kombajnem ustaw `PUB` na bezwzględną ścieżkę nowego, pustego katalogu publikacji poza repozytorium. Pracuj na czystym commicie. [Manifest](../kombajn.toml) zawiera polecenia publikacji, kompilacji testów, migracji i uruchamiania zestawów.

```bash
kombajn provenance record --manifest kombajn.toml --publish "$PUB"
kombajn gate --manifest kombajn.toml --publish "$PUB"
```

Aby przetestować przejście z wcześniejszej wersji, ustaw `PREVIOUS_PUB` na jej zweryfikowaną publikację i uruchom dodatkowy przebieg.

```bash
kombajn gate --manifest kombajn.toml --publish "$PUB" --upgrade-from "$PREVIOUS_PUB"
```

Zestawy działają równocześnie. Testy serwera mają własny klon do zapisu. Każdy z czterech procesów Playwright dostaje osobną instancję, bazę i odbiornik SMTP. Dodatkowe kontrole stanu bazy w przeglądarce używają tylko roli odczytowej. Raport obejmuje również zakończenie procesów i usunięcie klonów.

| Kod | Znaczenie |
| ---: | --- |
| 0 | Bramka zaliczona. |
| 1 | Niespełnione wymagania, błąd testu lub regresja aplikacji. |
| 2 | Błąd konfiguracji lub użycia polecenia. |
| 3 | Wynik niezweryfikowany z powodu błędu platformy. |

Pominięcie przypadku w czasie testu, ponowienie, wynik niestabilny, pusty zestaw lub brak wymaganego artefaktu blokują pozytywny wynik. Oczekiwane odmowy biznesowe deklarujemy przez `expectRefusal`. Błąd aplikacji wymaga naprawy. Zestawy odwołujące się do usług zewnętrznych wykluczamy przez wybór przypadków i jawny opis w manifeście.

## Przeglądarka i scenariusze

Testy importują `test`, `expect`, `act`, `interactive` i `settle` z [pliku integracji Kombajnu](../tests/e2e/kombajn-fixture.mjs). Plik aktualizuje `kombajn sync`. W interakcjach czekamy na stan komponentu lub konkretny efekt w DOM. Nie stosujemy sztywnych przerw.

- [Katalog i terminy](../tests/e2e/specs/catalog-dates.spec.ts) sprawdza polskie litery, odświeżenie linku, zmianę szerokości ekranu i poprawę daty na 320 px. Mierzy [kontrast podpowiedzi](https://www.w3.org/WAI/WCAG22/Understanding/contrast-minimum.html) w obu motywach, uwzględniając przezroczystość tekstu i tła. Weryfikuje też zachowanie frazy i terminu po przejściu na mapę, znaczniki z cenami, wybór wypożyczalni pod wspólnym adresem za pomocą klawiatury oraz zapamiętywanie i usuwanie pozycji.
- [Zakup z dwóch urządzeń](../tests/e2e/specs/public-marketplace.spec.ts) sprawdza w bazie, że wycena nie rezerwuje sprzętu. Po odmowie zwiększenia liczby sztuk weryfikuje zachowanie poprzednich blokad.
- [Pełny cykl wynajmu](../tests/e2e/specs/full-lifecycle.spec.ts) obejmuje pracę w panelu partnera.
- [Kontrole dostępności](../tests/e2e/specs/a11y.spec.ts) obejmują reguły WCAG 2.1 A i AA. Wynik automatycznego skanu nie zastępuje testu klawiaturą i czytnikiem ekranu.

Do pojedynczej próby bez wyroczni SQL i SMTP możesz użyć Node.js 24 oraz osobnej, syntetycznej instancji aplikacji. W poniższym poleceniu dla Bash zmienna `KOMBAJN_BASE_URL` powinna wskazywać tę instancję.

```bash
cd tests/e2e
npm ci
npx playwright install chromium
npx playwright test specs/catalog-dates.spec.ts --project chromium
```

### Koszt skryptów i stylów na wejściu

W świeżym profilu Chromium otwórz stronę `/home` lub `/products`, poczekaj na gotowość nagłówka i załadowanie fontów. W konsoli przeglądarki można zmierzyć rozmiar przesłanych zasobów poniższym poleceniem. Dla każdej strony i wersji użyj nowego kontekstu, by pominąć lokalny cache.

```js
await document.fonts.ready
const assets = performance.getEntriesByType('resource').filter(entry => {
  const url = new URL(entry.name)
  return url.origin === location.origin && !url.pathname.startsWith('/_framework/') &&
    /\.(css|js)$/.test(url.pathname)
})
console.table({
  files: assets.length,
  encodedBytes: assets.reduce((n, file) => n + file.encodedBodySize, 0),
  decodedBytes: assets.reduce((n, file) => n + file.decodedBodySize, 0)
})
```

W pomiarze porównawczym z 25 grudnia 2026 r. obie strony ładowały po 302 352 B w wersji `a13e574` i po 171 146 B w wersji `abb14ae`. To spadek o 43,4% dla zawartości JS i CSS po kompresji. Dwie próby dla każdej strony zwróciły te same rozmiary. Pomiar pomija HTML, nagłówki, obrazy, fonty i `/_framework/`. Zmiany czasu wyświetlania wymagają osobnego pomiaru.

[Test katalogu i mapy](../tests/e2e/specs/catalog-dates.spec.ts) sprawdza, kiedy przeglądarka pobiera poszczególne biblioteki. [Test skanera](../tests/e2e/specs/barcode-camera.spec.ts) używa wyłącznie wirtualnej kamery w Chromium. Sprawdza zatrzymanie strumienia, ponowny start i zmianę widoku podczas demontażu poprzedniego skanera.

### Dodatkowe testy w trzech silnikach

Na osobnej instancji testowej projekty `desktop-*` sprawdzają po dziesięć scenariuszy katalogu i pięć operacji panelu partnera w Chromium, Firefoksie i WebKit. Pełny przebieg daje 45 wyników poza bramką podstawową. Sprawdza też, czy przyciski koszyka i logowania pozostają widoczne od 320 do 1440 px, oraz czy biblioteki mapy są pobierane dopiero po jej otwarciu.

```bash
npx playwright install chromium firefox webkit
npm run test:browsers
```

Dwa uzupełniające zestawy korzystają z tych samych przeglądarek i osobnej instancji z danymi demo. `npm run test:usability` sprawdza widoki mobilne i dostępność. `npm run test:resilience` obejmuje m.in. utratę połączenia, wielokrotne otwieranie okien dialogowych i czas wczytywania. Pomiar wydajności zależy od obciążenia maszyny.

### Porównanie dziesięciu widoków z wzorcami

Terminy demonstracyjnych wynajmów, pulpit i kalendarz korzystają z jednego zegara biznesowego. [Test wizualny](../tests/e2e/specs/visual-regression.spec.ts) oczekuje 15 stycznia 2027 r. w strefie Europe/Warsaw. Na Linuksie uruchom osobną instancję z katalogu repozytorium. Użyj zweryfikowanej publikacji i osobnego identyfikatora przebiegu.

```bash
kombajn up --manifest kombajn.toml --publish "$PUB" --zegar 2027-01-15T08:30:00Z --ttl 30m
```

W drugiej powłoce ustaw `KOMBAJN_BASE_URL` na adres instancji podany przez Kombajn. W katalogu `tests/e2e` po instalacji przeglądarek uruchom `npm run test:visual`. Polecenie porównuje zrzuty bez aktualizacji wzorców. Osiem przypadków obejmuje komputer, dwa telefon. Test kalendarza sprawdza obecność pola iCal i zasłania adres subskrypcji na obrazie. Po pomiarze zatrzymaj instancję przez `kombajn down` z jej identyfikatorem.

Weryfikacja rzeczywistej płatności wymaga oddzielnej, skonfigurowanej [piaskownicy Stripe](setup/STRIPE_SANDBOX_GUIDE.md). Testy fakturowania, wysyłki i dostawców AI z aktywnymi kontami także są oddzielnymi próbami. Sam wynik bramki nie potwierdza działania usług na produkcji.
