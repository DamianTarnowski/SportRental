# RentSpot od rezerwacji ostatniej pary nart do zwrotu kaucji

[Damian Tarnowski](https://github.com/DamianTarnowski) · [Galeria aplikacji](docs/SHOWCASE.md) · [Uruchomienie lokalne](docs/QUICKSTART.md) · [Kod i testy](README.md)

Wypożyczalnia ma trzy pary nart. Dwie wracają o 12:00 i od razu trafiają do kolejnych klientów. Joanna chce zarezerwować jedną parę od 9:00 do 16:00. System powinien przyjąć tę rezerwację. Jeśli ktoś poprosi o kolejną parę na ten sam termin, powinien dostać odmowę. A co zrobić, gdy ktoś spóźnia się ze zwrotem i następny klient stoi już przy ladzie?

![Wybór taryfy godzinowej i dziennej w ofercie nart, z alternatywami na ten sam termin](docs/screenshots/11-product-availability.png)

## Jedna rezerwacja, trzy różne pytania

| Pytanie | Dane do decyzji | Implementacja |
| --- | --- | --- |
| Co można zarezerwować na wybrany termin? | Godziny pracy punktu, maksymalna liczba sztuk zajętych jednocześnie i ważne blokady koszyków. | [Kalendarz punktu](SportRental.Admin/Services/ShopCalendar.cs) i [dostępność w przedziale](SportRental.Admin/Services/Guards/InventoryAvailability.cs) |
| Co jest teraz w magazynie? | Otwarte wydania, licznik magazynowy, bieżące rezerwacje i blokady. Sprzęt pozostaje u klienta do zarejestrowania zwrotu. | [Bieżący stan](SportRental.Admin/Services/Guards/CurrentInventory.cs) |
| Czy można wydać tę sztukę? | Umowa, wpłata, stan rezerwacji i ponowne sprawdzenie magazynu w chwili wydania. Wcześniejszy odbiór wydłuża czas zajęcia. | [Warunki wydania](SportRental.Admin/Services/Guards/RentalGuards.cs) i [przekazanie sprzętu](SportRental.Admin/Services/Guards/StockCustody.cs) |

Rezerwacja zajmuje przedział `[odbiór, zwrot)`. W przykładzie z nartami maksymalne zajęcie przed dodaniem zamówienia Joanny wynosi dwie pary. Zsumowanie wszystkich przecinających się rezerwacji dałoby cztery i błędną odmowę. Algorytm przechodzi przez początki przedziałów w kolejności czasu. Kolejka priorytetowa pozwala zdjąć kończące się blokady przed doliczeniem kolejnych. [Testy z PostgreSQL](SportRental.Admin.Tests/Integration/InventoryAvailabilityPostgresTests.cs) porównują wynik z niezależnym liczeniem zajętości minuta po minucie.

Terminy w interfejsie dotyczą czasu w Polsce. [RentalPeriod](SportRental.Shared/Time/RentalPeriod.cs) sprawdza poprawność godzin, także przy zmianie czasu. [Plan dnia](SportRental.Admin/Services/Rentals/ScheduleDay.cs) uwzględnia zwrot o północy w nowym dniu, mimo że od tej chwili można już rezerwować sprzęt na następną zmianę.

### Co zmieni przesunięcie zwrotu o kwadrans

Jeżeli druga para ma wrócić dopiero o 12:15, od 12:00 do 12:15 wszystkie trzy pary są zajęte. Joanna może rozpocząć wynajem o 12:15. Jeżeli dodatkowo ktoś trzyma jedną parę w koszyku na godziny 10:30–11:30, odbiór o 11:30 wciąż nie wystarczy. Liczy się cały okres aż do 16:00.

[Samodzielny przykład w przeglądarce](docs/SHOWCASE.md#trzy-pary-nart) pozwala zmieniać oba terminy i stan koszyka. Dla każdej godziny zwrotu plik zawiera dwa zapisy zajętości co 15 minut. [Test integracyjny](SportRental.Admin.Tests/Integration/SkiAvailabilityExampleTests.cs) porównuje je z bazą oraz sprawdza dostępność na cały pozostały okres. Dotyczy to jednego zimowego dnia, trzech wymiennych par i ustalonych godzin. Rzeczywista rezerwacja dodatkowo wymaga weryfikacji grafiku punktu i stanu w transakcji.

## Która oferta rzeczywiście kosztuje mniej

Dwa produkty kosztują zwykle 20 i 60 zł za dzień. Drugi ma na wybraną datę cenę sezonową 10 zł. Klient wybiera **Najtaniej za termin**. Nawet przy jednej ofercie na stronie powinien najpierw zobaczyć drugi produkt.

[Serwer](SportRental.Admin/Api/Endpoints.PriceOrder.cs) oblicza ceny produktów z regułami sezonowymi w kolejności identyfikatorów. W pamięci przechowuje tylko reguły aktualnie wycenianego produktu oraz identyfikatory i sumy do porównania. Pozostałe oferty mają wspólny mnożnik, czyli liczbę dni. Wystarczy odczytać z bazy fragment uporządkowanej listy, który po wstawieniu cen sezonowych może trafić na daną stronę.

Przykładowo, przy 10 ofertach sezonowych i 50 wcześniejszych wynikach można pominąć pierwszych 40 ofert ze stałą ceną. Nawet jeśli cała dziesiątka sezonowa będzie tańsza, te 40 pozycji zmieści się na poprzednich stronach. [Testy z PostgreSQL](SportRental.Admin.Tests/Integration/CatalogSnapshotPostgresTests.cs) obejmują zmianę kolejności, remis na granicy stron i osobną stronę z samymi niedostępnymi produktami.

## Kto ma pierwszeństwo przy równoczesnej zmianie koszyka i płatności

Klient wybrał narty i kask z tego samego punktu. W pierwszej karcie zmienia termin, w drugiej przechodzi do płatności. Warunki dla obu pozycji muszą być spójne.

```mermaid
sequenceDiagram
    participant A as Karta z koszykiem
    participant B as Karta z płatnością
    participant H as RentSpot
    participant D as PostgreSQL
    participant S as Stripe
    B->>H: Rozpocznij płatność za pokazane pozycje i kwoty
    H->>D: Sprawdź blokady i przypisz je do sesji
    D-->>H: Zatwierdzono transakcję
    H->>S: Utwórz sesję płatności
    A->>H: Zmień termin całego zestawu
    H->>D: Sprawdź właściciela i stan blokad
    D-->>H: Blokady należą do rozpoczętej sesji
    H-->>A: Zachowaj termin i sprawdź stan płatności
    S-->>H: Sesja otwarta
    H->>D: Zapisz identyfikator i termin ważności
    H-->>B: Otwórz płatność
```

W odwrotnej kolejności [zmiana terminu](SportRental.Admin/Api/Endpoints.Rebooking.cs) zastępuje cały zestaw blokad. Poprzednia karta nie może wtedy rozpocząć płatności na podstawie starych identyfikatorów. Samo odświeżenie wyceny nie wyraża zgody na nową cenę. [Porównanie kwot](SportRental.Shared/Models/CheckoutPrice.cs) obejmuje pozycje, wypożyczalnie i sumę zamówienia.

- [Filtry i lista wypożyczalni](SportRental.Admin.Tests/Integration/CatalogSnapshotPostgresTests.cs) agregują wyniki w PostgreSQL. W scenariuszu z 402 publicznymi ofertami odczyt filtrów zwraca cztery wiersze grup, a lista punktów dwa wiersze. Średnia uwzględnia liczbę produktów w każdej grupie. To konkretne dane testowe. Liczba grup zależy od kombinacji punktu, kategorii i lokalizacji.
- [Synchronizacja kart](SportRental.Shared/Services/CartService.Storage.cs) korzysta z Web Locks, gdy są dostępne. W pozostałych przeglądarkach aplikacja porównuje kopię koszyka przed zapisem. Rozstrzygnięcie o dostępności pozostaje po stronie serwera.
- [Przypisanie blokad](SportRental.Admin/Payments/CheckoutReservations.cs) kończy transakcję przed wywołaniem Stripe. [PostgresSerializationRetry](SportRental.Infrastructure/Data/PostgresSerializationRetry.cs) ponawia transakcję po konflikcie serializacji lub zakleszczeniu na świeżym kontekście EF Core.
- [Stan operatora](SportRental.Admin/Payments/CheckoutProviderState.cs) pozwala odróżnić gotowy link od próby, której wyniku jeszcze nie znamy. [Finalizacja](SportRental.Admin/Payments/CheckoutFinalizationService.cs) obsługuje również późniejsze potwierdzenia. Otwarcie wcześniejszego potwierdzenia pozostawia nowsze pozycje w koszyku.

[Decyzja o granicach transakcji](doc/adr/0006-availability-and-checkout.md) · [Testy koszyka w kilku kartach](tests/e2e/specs/public-marketplace.spec.ts) · [Kontrakt API](doc/API_DOCUMENTATION.md#zmiana-koszyka-i-rozpoczęcie-płatności)

## Jaką kwotę rozlicza pracownik

Wartość umowy, otrzymana wpłata i zwrotna kaucja mogą mieć różne kwoty i daty. Na pulpicie kliknięcie kwoty otwiera listę wynajmów z wyróżnionym wkładem każdego z nich.

![Pulpit wypożyczalni z dzisiejszym planem i kwotami wpływów](docs/screenshots/05-partner-dashboard-light.png)

| Przypadek | Wynik |
| --- | --- |
| Za wynajem za 100 zł wpłacono wczoraj 30 zł zaliczki, a dziś pozostałe 70 zł. | Dzisiejszy wpływ wynosi 70 zł. |
| Z ceny 100 zł voucher pokrył 35 zł. Pozostałe 65 zł klient zapłacił kartą. | Do zwrotu w pieniądzu jest 65 zł. Wykorzystany voucher zostaje przypisany do wynajmu. |
| Naprawa kosztuje 95 zł, a na naprawę przeznaczono 60 zł kaucji. | Pozostaje dopłata 35 zł. Zapis albo cofnięcie tej wpłaty pozostawia cenę wynajmu bez zmian. |
| Operator przyjął zlecenie zwrotu kaucji, ale aplikacja nie odebrała odpowiedzi. | Pracownik wznawia wcześniejszą sprawę. Po upływie okna ponowienia aplikacja może już tylko odczytać wynik. |

[Przepływy pieniężne](SportRental.Admin/Services/Reports/RentalCashFlow.cs) · [Rozliczenie szkody](SportRental.Admin/Services/Rentals/DamageSettlement.cs) · [Uzgodnienie zwrotu](doc/adr/0008-zwroty.md) · [Testy przerwanego zapisu](SportRental.Admin.Tests/Integration/PaymentRegisterPostgresTests.Refunds.cs)

### Dokumenty po zmianie profilu

Klient może wybrać firmę do pojedynczego zamówienia albo zrobić rezerwację prywatnie, zachowując domyślne dane firmy na później. [CheckoutBuyer](SportRental.Admin/Payments/CheckoutBuyer.cs) utrwala wybór dla danego zamówienia. [InvoiceService](SportRental.Admin/Services/InvoiceService.cs) zapisuje dane stron na fakturze i nadaje numer w obrębie wypożyczalni i roku. Późniejsze zmiany profilu nie zmieniają danych zapisanych na wystawionym dokumencie.

[ADR o danych faktury i eksporcie KSeF FA(3)](doc/adr/0004-immutable-vat-snapshots-and-ksef-fa3-xsd.md) · [Testy dokumentów i rozliczeń](SportRental.Admin.Tests/Integration/Etap37KsefV2Net11AndAccountingPostgresTests.cs)

## Pomiary wydajności

### Ile razy trzeba przeczytać opisy produktów

Gdy klient wpisywał „Jezioro” i wybierał termin, zapytanie o mapę przeszukiwało te same opisy w pięciu poleceniach SQL. Każde dotyczyło innej części wyniku, między innymi zajętych sztuk, liczników i cen sezonowych.

[Wspólne wyszukiwanie katalogu i mapy](SportRental.Admin/Api/Endpoints.ProductSelection.cs) odczytuje identyfikatory dopasowanych produktów raz w tej samej transakcji co wycena. Na PostgreSQL przechowuje maksymalnie 16 384 dopasowania. Jeżeli znajdzie choć jedno więcej, nadal liczy **cały wynik** za pomocą pełnego warunku wyszukiwania. [Test graniczny](SportRental.Admin.Tests/Integration/CatalogSnapshotPostgresTests.cs) umieszcza najtańszą ofertę dopiero na pozycji 16 385.

Test porównuje czas wywołania dwóch metod API dla 24 wypożyczalni, 12 000 produktów i 480 reguł sezonowych. Wybrany termin obejmował dwa dni. Ceny i liczby dostępnych pozycji w obu wersjach zgodziły się z niezależnym wyliczeniem.

| Fraza | Pasuje | Dostępne | Mapa wcześniej | Mapa po zmianie | Lista wcześniej | Lista po zmianie |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Jezioro | 480 | 312 | 309,2 ms | 103,4 ms | 245,5 ms | 93,1 ms |
| Stok | 2 880 | 2 880 | 238,6 ms | 111,7 ms | 318,1 ms | 130,3 ms |
| rodzinne | 12 000 | 11 832 | 581,4 ms | 225,4 ms | 585,0 ms | 218,1 ms |
| Nieistniejący | 0 | 0 | 239,0 ms | 131,0 ms | 246,6 ms | 127,6 ms |
| Bez frazy | 12 000 | 11 832 | 95,1 ms | 98,8 ms | 73,3 ms | 83,6 ms |

Dla frazy „Jezioro” mediana czasu odczytu mapy spadła o **66,6%**. Przypadek bez frazy, który omija optymalizację, w tych seriach był wolniejszy w obu widokach. Test działał na współdzielonej maszynie. Wynik obejmuje zapytania do lokalnego PostgreSQL i kalkulacje w .NET, z pominięciem sieci między klientem a serwerem, serializacji odpowiedzi i renderowania.

[Wszystkie czasy i liczba zapytań tekstowych](doc/measurements/catalog-search.json) · [Procedura pomiaru](doc/TESTING_GUIDE.md#pomiar-wyszukiwania-w-katalogu) · [Kod testu](SportRental.Admin.Tests/Integration/CatalogSearchProfileTests.cs)

### Ile kosztuje wycena sezonowa

[PriceCalculator.QuoteDaily](SportRental.Admin/Services/PriceCalculator.cs) wyznacza granice obowiązywania stawek. Gdy w środku tygodnia stawka się nie zmienia, kalkulator mnoży ją przez długość odcinka. [Test porównawczy](SportRental.Admin.Tests/Services/SeasonalQuoteTests.cs) sprawdza wyniki względem sumy wyliczonej dzień po dniu.

| Dni | Reguły | Czas dzień po dniu | Czas odcinkami | Pamięć dzień po dniu | Pamięć odcinkami |
| ---: | ---: | ---: | ---: | ---: | ---: |
| 7 | 3 | 3,37 µs | 1,25 µs | 3 864 B | 704 B |
| 30 | 8 | 14,59 µs | 2,18 µs | 16 560 B | 1 016 B |
| 365 | 24 | 224,16 µs | 6,59 µs | 201 480 B | 2 040 B |

W przykładzie miesięcznym obliczenie trwało **6,7 razy krócej** i wymagało o **94% mniej pamięci**. W tabeli podano mediany z siedmiu serii na tej samej maszynie w .NET 11, w konfiguracji Release. Porównanie dotyczy jednej pozycji i niezależnej implementacji referencyjnej. Czasy zapytań do bazy, sieci i renderowania są poza zakresem pomiaru.

[Jak powtórzyć pomiar](doc/TESTING_GUIDE.md#pomiar-kosztu-wyceny-sezonowej)

### Ile kodu pobiera przeglądarka na wejściu

Mapa, kadrowanie zdjęć i skaner mają [wspólny mechanizm ładowania na żądanie](SportRental.Admin/wwwroot/js/feature-assets.js). W świeżym profilu Chromium na `/home` i `/products` rozmiar przesłanego JS i CSS spadł z **302 352 B do 171 146 B** na każdej stronie. Różnica wyniosła **43,4%**. Porównanie wersji `f670a7e` i `a3d0c32` pomija środowisko Blazor, HTML, obrazy i fonty. [Metoda i ograniczenia pomiaru](doc/TESTING_GUIDE.md#koszt-skryptów-i-stylów-na-wejściu) pozwalają odtworzyć wynik.

## Gdzie przebiegają granice systemu

Jeden host .NET 11 udostępnia publiczne strony, panel dla wielu wypożyczalni, API i SignalR. W [rozwiązaniu](SportRentalHybrid.sln) jest sześć projektów, w tym dwa testowe. Podział na projekty opisuje [architektura](doc/ARCHITECTURE.md).

| Decyzja | Konsekwencja |
| --- | --- |
| [Wspólny host Blazor](doc/adr/0001-unified-net11-blazor-web-app-host.md) | Strony informacyjne używają statycznego SSR, katalog korzysta z InteractiveAuto, a panel z InteractiveServer. Komponenty klienta muszą mieć zgodne usługi podczas pracy na serwerze i w przeglądarce. |
| [Jedna baza i odrębne wypożyczalnie](doc/adr/0002-multi-tenancy-query-filters-and-require-tenant.md) | [ApplicationDbContext](SportRental.Infrastructure/ApplicationDbContext.cs) określa zakres przez `RequireTenant` i 38 filtrów EF Core. Katalog łączy oferty widocznych punktów, a panel operuje na danych wybranej wypożyczalni. [Historia klienta](SportRental.Admin/Services/Rentals/CustomerRentalHistory.cs) grupuje jego zamówienia z różnych punktów. |
| [Dokumenty i identyfikacja](doc/API_DOCUMENTATION.md) | Pracownik używa etykiet Code 128. Klient otrzymuje dostęp do umowy i pojedynczy wpis kalendarza. Wypożyczalnia może odwołać adres swojego [kanału iCal](SportRental.Admin/Services/Calendar/IcalCalendarFeedService.cs). |
| [Asystent Ziarno](doc/adr/0005-production-ai-guardrails-and-postgres-budgets.md) | Właściciel ustala limity kosztów i wybiera tryb `Suggest` albo `AutoExecute`. [Obsługa zapisu](SportRental.Admin/Services/Chat/WriteToolService.cs) korzysta z reguł biznesowych aplikacji. Koszty są rejestrowane w PostgreSQL. |

## Jak zweryfikować wynik

[Bramka Kombajnu](kombajn.toml) sprawdza katalogi [serwera i PostgreSQL](scripts/qa/admin-required.txt), [klienta](scripts/qa/client-required.txt) oraz [scenariuszy Playwright](scripts/qa/e2e-required.txt). [Tabela zestawów](doc/TESTING_GUIDE.md#zestawy) podaje aktualną liczbę przypadków. Próba kończy się niepowodzeniem między innymi po pominięciu wymaganego testu, ponowieniu przypadku lub nieobsłużonym błędzie aplikacji.

1. [Pełny cykl wynajmu](tests/e2e/specs/full-lifecycle.spec.ts) śledzi tę samą rezerwację od utworzenia przez płatność i wydanie do zwrotu. Odczyty PostgreSQL potwierdzają zmianę liczby wydanych sztuk.
2. [Próby pracy przy ladzie](tests/e2e/specs/partner-booking.spec.ts) sprawdzają cenę uzgodnioną z klientem, rozliczenie szkody i cofnięcie dopłaty. [Test profilu](tests/e2e/specs/customer-profile.spec.ts) odtwarza edycję z dwóch kart.
3. [Widoki na szerokości 320 px](tests/e2e/specs/partner-navigation.spec.ts) oraz [scenariusze wysokiego kontrastu](tests/e2e/specs/enhanced-contrast.spec.ts) łączą kontrolę rozmieszczenia elementów z wybranymi regułami axe-core. Pełna ocena dostępności wymaga też prób z użytkownikami i technologiami asystującymi.

[Przewodnik testowania](doc/TESTING_GUIDE.md) rozróżnia testy lokalne, dodatkowe silniki przeglądarek i próby usług zewnętrznych. Przy aktualizacji bazy sprawdzamy ścieżkę od poprzedniego schematu oraz utworzenie bazy od początku. Zestaw [54 migracji EF Core](SportRental.Infrastructure/Migrations) obejmuje powiązanie blokad z płatnościami, wznowienie zwrotu, dopłatę za uszkodzenia oraz utrwalenie pozycji na fakturze.

[Przejdź do galerii](docs/SHOWCASE.md) · [Uruchom aplikację](docs/QUICKSTART.md) · [Warunki licencji](LICENSE) · [Zastosowania komercyjne](COMMERCIAL_LICENSE.md)
