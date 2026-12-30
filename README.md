# RentSpot

**Polski** · [English](README.en.md)

**Rezerwacje sprzętu sportowego dla klientów i panel pracy wypożyczalni.** Klient sprawdza termin, porównuje punkty odbioru i płaci depozyt. Pracownik w tym samym systemie widzi rezerwację, wydaje sprzęt i rozlicza zwrot.

**[Przesuń zwrot nart](https://app.aidamian.uk/portfolio/#pl/skis)** · [Porównaj ceny na weekend](https://app.aidamian.uk/portfolio/#pl/bikes) · [Uruchom lokalnie](docs/QUICKSTART.md) · [Rezerwacja na telefonie w 23 s](docs/screenshots/32-rezerwacja.webp) · [Galeria](docs/SHOWCASE.md) · [Poznaj architekturę](doc/ARCHITECTURE.md) · [Przejrzyj testy](doc/TESTING_GUIDE.md)

[![RentSpot. Wyszukiwarka i wybór sprzętu na lato i zimę](docs/screenshots/01-hero-marketplace-light.png)](docs/SHOWCASE.md)

## Co zobaczysz w aplikacji

| Gdzie zacząć | Co można zrobić |
| --- | --- |
| **Klient** · `/home` | Wyszukać sprzęt, porównać oferty w wybranym mieście i sprawdzić godziny odbioru. |
| **Katalog** · `/products` | Wybrać daty, zobaczyć liczbę wolnych sztuk i posortować oferty według ceny za cały termin. Link zachowuje filtry, termin i stronę wyników. |
| **Mapa** · [Dwa rowery, jeden weekend](docs/QUICKSTART.md#dwa-rowery-jeden-weekend) | Porównać koszt wypożyczenia w różnych punktach. Katalog i mapa zachowują daty i filtry przy zmianie widoku. |
| **Oferta** · [Przykład z nartami](docs/SHOWCASE.md#szczegóły-oferty) | Porównać taryfy i wolny sprzęt na te same godziny. Gdy zabraknie wybranego modelu, sprawdzić [kolejny termin](docs/SHOWCASE.md#następny-wolny-termin). |
| **Koszyk** · `/cart` | Ustawić osobny termin dla każdej wypożyczalni i widzieć zmiany w innych kartach przeglądarki. |
| **Zamówienie** · `/checkout` | Sprawdzić depozyt, rabat i kwotę przy odbiorze. Zmiana ceny zatrzymuje przejście do płatności i pokazuje aktualne wyliczenie. |
| **Panel partnera** · `/Account/Demo` | Otworzyć przykładową wypożyczalnię, utworzyć wynajem i przejść przez wydanie, zwrot oraz rozliczenie. |
| **Moje wynajmy** · [Karta odbioru](docs/SHOWCASE.md#karta-odbioru) | Znaleźć kod rezerwacji, sprawdzić rozliczenie i pobrać termin do kalendarza. |
| **Moje dane** · [Profil klienta](docs/SHOWCASE.md#profil-klienta) | Zapisać dane firmy i nadal móc wynająć sprzęt prywatnie. |
| **Powrót do zamówienia** · `/guest-access` | Odszukać rezerwację złożoną bez konta. |

![Wyniki dla soboty od 9 do 17. Cztery produkty z cenami i liczbą dostępnych sztuk](docs/screenshots/02-catalog-marketplace-light.png)

[Zobacz, jak klient wybiera taryfę, przechodzi do koszyka i sprawdza depozyt na telefonie](docs/SHOWCASE.md#od-produktu-do-płatności)

### Kiedy sprzęt jest naprawdę wolny

Wypożyczalnia ma trzy pary takich samych nart. Dwie są zajęte od 9:00 do 12:00, a dwie od 12:00 do 16:00. Klient może zarezerwować **jedną parę na całe siedem godzin**. Zwrot o 12:00 zwalnia sprzęt na wydanie o tej samej godzinie.

**Co zmieni kwadrans?** [Otwórz plan ze zwrotem o 12:15](https://app.aidamian.uk/portfolio/#pl/skis?drop=13). Przesuń odbiór Joanny i sprawdź, kiedy znika konflikt. [Wersja offline z tabelą zajętości](docs/SHOWCASE.md#trzy-pary-nart) działa też po pobraniu na komputer.

[Podgląd i instrukcja](docs/SHOWCASE.md#trzy-pary-nart) · [Porównanie 850 wariantów z PostgreSQL](SportRental.Admin.Tests/Integration/SkiAvailabilityExampleTests.cs)

[Obliczanie dostępności](SportRental.Admin/Services/Guards/InventoryAvailability.cs) uwzględnia największą liczbę sztuk zajętych jednocześnie przez wynajmy i aktywne blokady. [Kalendarz punktu](SportRental.Admin/Services/ShopCalendar.cs) osobno sprawdza odbiór i zwrot, w tym wyjątki od zwykłych godzin pracy.

- Przeglądanie oferty pozostawia stan magazynu bez zmian. Dopiero dodanie sprzętu do koszyka zakłada czasową blokadę. Gdy klient zarezerwuje ostatnią sztukę, widzi ją w koszyku, a pozostali mogą sprawdzić [te same godziny w ciągu kolejnych 14 dni](SportRental.Admin/Services/NextRentalWindow.cs).
- Przy zmianie terminu lub liczby sztuk serwer sprawdza całą zmienianą grupę. Gdy zabraknie choć jednej pozycji, poprzednie blokady pozostają ważne.
- Przed rozpoczęciem płatności aplikacja przypisuje blokady do zamówienia w krótkiej transakcji PostgreSQL. Po jej zakończeniu kontaktuje się ze Stripe.

[Decyzja projektowa i przypadki brzegowe](doc/adr/0006-availability-and-checkout.md) · [Scenariusz z dwoma klientami](tests/e2e/specs/public-marketplace.spec.ts) · [Test współbieżności w PostgreSQL](SportRental.Admin.Tests/Integration/BlazorWebAppUnifiedHostingTests.cs)

## Panel wypożyczalni

[![Pulpit operatora z planem wydań i zwrotów, alertami i wpływami](docs/screenshots/05-partner-dashboard-light.png)](docs/SHOWCASE.md#plan-dnia)

W [wersji demonstracyjnej](docs/QUICKSTART.md) wybierz **Nowy wynajem**, znajdź rower po kodzie `BIKE-MTB-001` i zmień taryfę na godzinową. Następnie otwórz **Brak płatności** na pulpicie. Lista pokaże wynajmy oczekujące na wpłatę. Numery w rejestrach umów i płatności prowadzą do konkretnego wynajmu.

Pracownik może zeskanować kod kreskowy Code 128, sprawdzić płatność, przygotować umowę PDF i odnotować zwrot. Panel obsługuje ceny sezonowe, kody rabatowe, vouchery, faktury VAT, eksport CSV i obsługę KSeF FA(3). Właściciel ustala tryb działania asystenta AI oraz limity kosztów.

Przy rozliczeniu pracownik wybiera, czy zwraca kaucję, czy opłatę za wynajem. Gdy ze 100 zł za wynajem klient pokrył 35 zł voucherem, do zwrotu w pieniądzu pozostaje **65 zł**. Po utracie połączenia można [sprawdzić i dokończyć wcześniejsze zlecenie](doc/adr/0008-zwroty.md#co-zrobić-po-przerwie).

[Instrukcja dla pracownika](docs/sportrental-instrukcja-wypozyczalnia.md) · [Lista wynajmów](docs/SHOWCASE.md#lista-wynajmów) · [Stan magazynu i zasady rozliczeń](doc/adr/0007-panel-wypozyczalni.md) · [Test całego cyklu wynajmu](tests/e2e/specs/full-lifecycle.spec.ts) · [Panel na telefonie](docs/SHOWCASE.md#obsługa-przy-ladzie)

## Pierwsze uruchomienie

Przygotuj [SDK wskazane w global.json](global.json) oraz pustą, osobną bazę PostgreSQL 16 lub 17. Do kompilacji wystarczą pliki z repozytorium i dostęp do NuGet. Host podczas uruchomienia wykona migracje na wskazanej bazie.

```bash
git clone https://github.com/DamianTarnowski/SportRental.git
cd SportRental
dotnet restore SportRentalHybrid.sln --locked-mode
dotnet build SportRentalHybrid.sln -c Release --no-restore -warnaserror
```

Ustaw `ConnectionStrings__DefaultConnection` zgodnie z [instrukcją dla PowerShell i Bash](docs/QUICKSTART.md). Aby wystartować z ośmioma produktami w dwóch fikcyjnych wypożyczalniach, wybierz profil `katalog`.

```bash
dotnet run --project SportRental.Admin -c Release --no-build --launch-profile katalog
```

Otwórz [wyszukiwarkę](http://localhost:5001/home). Wybierz narty na trzy godziny, porównaj taryfy i przejdź do [podsumowania bez płatności](docs/QUICKSTART.md#pierwsza-wycena). [Panel demonstracyjny](http://localhost:5001/Account/Demo) zakłada osobną wypożyczalnię z gotowymi wynajmami. Jej sprzęt pozostaje prywatny. Aby samodzielnie dodać ofertę, wybierz profil `http` i skorzystaj z [instrukcji dla właściciela](docs/QUICKSTART.md#pierwsza-oferta).

## Jak działa RentSpot

Aplikacja ma jeden host **.NET 11**, który udostępnia strony Blazor, API i SignalR. Każda wypożyczalnia pracuje w kontekście własnego `TenantId`. Publiczny katalog łączy oferty widocznych punktów.

| Projekt | Odpowiedzialność |
| --- | --- |
| [SportRental.Admin](SportRental.Admin/Program.cs) | Host, Identity, panel partnera, API, zadania w tle i integracje. |
| [SportRental.Client](SportRental.Client/Pages) | Publiczne strony, katalog, mapa, koszyk i zamówienia. Interaktywne widoki korzystają z Blazor InteractiveAuto. |
| [SportRental.Shared](SportRental.Shared/Time/RentalPeriod.cs) | Kontrakty, koszyk i reguły terminów w strefie Europe/Warsaw. |
| [SportRental.Infrastructure](SportRental.Infrastructure/ApplicationDbContext.cs) | EF Core, model danych, migracje i transakcje PostgreSQL. |
| [SportRental.Admin.Tests](SportRental.Admin.Tests) i [SportRental.Client.Tests](SportRental.Client.Tests) | Testy domenowe, integracyjne, HTTP i komponentowe. |

[Studium przypadku](CASE_STUDY.md) · [Decyzje architektoniczne](doc/adr/README.md) · [Kontrakty API](doc/API_DOCUMENTATION.md) · [Poradnik programisty](doc/DEVELOPER_GUIDE.md)

## Weryfikacja

```bash
dotnet test SportRental.Client.Tests -c Release --no-build
```

Pełna bramka [Kombajn](kombajn.toml) obejmuje testy klienta, serwera, PostgreSQL oraz przeglądarki. Każdy z czterech procesów Playwright dostaje własny klon bazy i instancję aplikacji. Testy sprawdzają też działanie na ekranie o szerokości 320 px i dostępność z axe-core.

Wymagane przypadki są zapisane w katalogach [klienta](scripts/qa/client-required.txt), [serwera](scripts/qa/admin-required.txt) i [przeglądarki](scripts/qa/e2e-required.txt). [Przewodnik testowania](doc/TESTING_GUIDE.md) opisuje odtworzenie przebiegu, testy aktualizacji bazy i zakres wyłączonych usług zewnętrznych.

## Autor i licencja

Autorem projektu jest [Damian Tarnowski](https://github.com/DamianTarnowski). Repozytorium udostępnia kod do przeglądu i lokalnej oceny niekomercyjnej na warunkach [licencji](LICENSE).

**Dystrybucja i licencje komercyjne:** dystrybucję oraz prowadzenie platformy na terenie **Europy** realizujemy bezpośrednio. Na **pozostałych kontynentach** oferujemy płatne licencje terytorialne (w tym wariant white-label wraz z konfiguracją chmurową, lokalizacją pod dany rynek i wsparciem technicznym) — szczegóły opisuje [licencja komercyjna](COMMERCIAL_LICENSE.md).

[Zgłaszanie uwag](CONTRIBUTING.md) · [Prywatne zgłoszenia dotyczące bezpieczeństwa](SECURITY.md) · [Historia zmian](CHANGELOG.md)
