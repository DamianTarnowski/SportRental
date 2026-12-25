# ADR-0006. Dostępność sprzętu, zmiana rezerwacji i rozpoczęcie płatności

Decyzja przyjęta 25 grudnia 2026 r. Uzupełnia [ADR-0003](0003-serializable-inventory-and-lock-free-stripe-io.md).

## Problem

Punkt ma trzy jednakowe deski. Wypożycza dwie od 09:00 do 12:00 i dwie od 12:00 do 16:00. Przez cały dzień pozostaje wolna jedna deska. Zsumowanie wszystkich pozycji przecinających dzień dałoby cztery zajęte sztuki i fałszywą odmowę.

Drugi problem dotyczy zmiany koszyka. Jeśli aplikacja najpierw zwolni dotychczasową blokadę, ktoś inny może zarezerwować sprzęt przed zapisaniem nowego terminu. Szczególnej uwagi wymaga sytuacja, kiedy w drugim oknie użytkownik zaczyna płacić.

## Decyzja

### Jeden przedział na wypożyczalnię

Klient wybiera czas lokalny w Polsce. [RentalPeriod](../../SportRental.Shared/Time/RentalPeriod.cs) przelicza go na granice UTC. Przy stawce dziennej liczy się czas kalendarzowy w Polsce, przy godzinowej rzeczywisty czas trwania zaokrąglony w górę do pełnej godziny.

Termin obejmuje chwilę odbioru i kończy się tuż przed chwilą zwrotu. Dwa wynajmy mogą się zatem stykać. Wiosenna przerwa w zegarze powoduje odmowę. Jesienią dla powtarzającej się godziny aplikacja wybiera późniejsze wystąpienie. Gdy wyliczony zwrot godzinowy przypada na pierwsze wystąpienie i zapis lokalny zmieniłby długość najmu, użytkownik dostaje prośbę o wybór innej godziny.

### Jednocześnie zajęte sztuki

[InventoryAvailability](../../SportRental.Admin/Services/Guards/InventoryAvailability.cs) czyta blokujące wynajmy i aktywne blokady koszyka dla wybranego zbioru produktów. Obie części zapytania łączą produkty po identyfikatorach wypożyczalni i produktu. Zachowujemy identyczne pozycje, ponieważ mogą pochodzić od dwóch różnych klientów.

Dla każdego produktu przedziały są uporządkowane po chwili rozpoczęcia. Kolejka priorytetowa przechowuje aktywne sztuki według czasu zwrotu. Przed każdym wydaniem zdejmujemy z niej wszystkie zwroty przypadające do tej chwili włącznie. Od stanu odejmujemy największą zaobserwowaną liczbę zajętych sztuk. Po odczycie uporządkowanych wierszy koszt przetwarzania wynosi O(n log k), gdzie k to liczba jednocześnie aktywnych przedziałów dla jednego produktu.

[Katalog](../../SportRental.Admin/Services/CatalogAvailability.cs) uwzględnia godziny pracy, wyjątki kalendarzowe i zajętość przed sortowaniem i stronicowaniem. Reguły cenowe pobiera dla widocznej strony. Odczyt jest informacyjny. Zapis sprawdza stan ponownie w transakcji.

### Zmiana rezerwacji i płatność

```mermaid
sequenceDiagram
    actor K as Klient
    participant H as Host RentSpot
    participant D as PostgreSQL
    participant S as Stripe
    K->>H: Wybór terminu w katalogu
    H->>D: Odczyt grafiku, zajętości i cen
    K->>H: Dodanie sprzętu do koszyka
    H->>D: Kontrola stanu i zapis blokady
    K->>H: Zmiana liczby sztuk lub terminu
    H->>D: Sprawdzenie i zamiana całej grupy
    alt Wszystkie pozycje dostępne
        D-->>H: Nowe blokady
    else Brak sprzętu
        D-->>H: Odmowa i poprzednie blokady
    end
    K->>H: Przejście do płatności
    H->>D: Powiązanie zweryfikowanych blokad z sesją
    D-->>H: Zatwierdzenie transakcji
    H->>S: Utworzenie sesji płatności
    S-->>H: Adres strony płatności
    H-->>K: Przekierowanie
```

[Zmiana blokad](../../SportRental.Admin/Api/Endpoints.Rebooking.cs) obejmuje jeden punkt odbioru. Serwer sprawdza właściciela, zasoby i godziny pracy, pomijając wyłącznie zastępowane blokady. Po sukcesie nowe identyfikatory zastępują stare w jednej transakcji. Powtórzenie tej samej operacji w okresie ważności nowych blokad pozwala odzyskać odpowiedź po zerwaniu połączenia. [Koszyk](../../SportRental.Shared/Services/CartService.cs) publikuje zmianę dopiero po otrzymaniu kompletnej odpowiedzi. Nowy produkt może pozostać bez blokady, o czym informuje widok koszyka.

[Przygotowanie płatności](../../SportRental.Admin/Payments/CheckoutReservations.cs) ponownie odczytuje dokładnie te blokady, które przeszły walidację, i wiąże je z sesją. Jeśli wcześniej zatwierdzono zmianę koszyka, zestaw identyfikatorów jest już inny. Jeśli pierwsza była płatność, zmiana zajętych przez nią pozycji zostaje odrzucona. Wywołanie operatora odbywa się po zakończeniu transakcji. [Finalizacja](../../SportRental.Admin/Payments/CheckoutFinalizationService.cs) ponownie weryfikuje dostępność, co ma znaczenie przy opóźnionym potwierdzeniu.

### Spójność podczas przeglądania

Widoki katalogu z terminem wykonują powiązane odczyty w krótkiej transakcji `RepeatableRead`. Gdy punkt zwiększy stan po pobraniu produktu, licznik, cena i dostępność pozostaną zgodne do końca tego odczytu. Kolejne żądanie zobaczy nowy stan. [Test na PostgreSQL](../../SportRental.Admin.Tests/Integration/CatalogSnapshotPostgresTests.cs) wykonuje zapis z drugiego połączenia pomiędzy zapytaniami.

[Propozycje na karcie produktu](../../SportRental.Admin/Api/Endpoints.ProductListing.cs) zachowują godziny i taryfę. Sprawdzamy pierwszą partię kandydatów i pobieramy następną, gdy brakuje wolnego sprzętu. Odpowiedź zawiera do czterech propozycji. Koszyk pobiera aktualny stan oferty jednym wywołaniem `/api/products/lookup` dla maksymalnie 50 pozycji. Blokady i końcową wycenę potwierdzamy osobno.

### Kilka kart tego samego klienta

Przed zmianą [CartService](../../SportRental.Shared/Services/CartService.Storage.cs) odczytuje ostatni zapis. [Kod w przeglądarce](../../SportRental.Admin/wwwroot/js/cart-sync.js) korzysta z Web Locks, gdy są dostępne. Blokada obejmuje odczyt, żądanie do serwera i publikację wyniku. Dlatego dwa kliknięcia plusa w różnych kartach dodają dwie sztuki. Zdarzenie `storage` uaktualnia pozostałe karty, a lokalne powiadomienie odświeża pozostałe komponenty w tym samym oknie.

W środowisku bez Web Locks aplikacja porównuje zawartość przed zapisem. To pozwala wykryć zmianę podczas oczekiwania na odpowiedź, ale nie gwarantuje wyłączności. Po potwierdzonej kolizji aplikacja ponownie odczytuje koszyk, próbuje zwolnić nowo założone blokady pominięte w zapisie i usuwa nieaktualne identyfikatory. Po utracie odpowiedzi o zapisie nie zwalnia blokad w ciemno. Przy wyłączonym zapisie klient dostaje informację o ograniczeniu trwałości zmian.

Identyfikator `cartReference` przypisujemy tylko pozycjom z blokadami przekazanymi do tej płatności. Zastąpienie lub zwolnienie blokady kasuje przypisanie. [Potwierdzenie](../../SportRental.Client/Pages/CheckoutSuccess.razor.cs) usuwa pozycje z tą samą referencją dopiero po potwierdzonej finalizacji. Starsze potwierdzenie bez referencji pozostawia koszyk bez zmian. Kwoty łączne pojawiają się po odczytaniu całego zamówienia.

## Zmiana kwoty po wyświetleniu wyceny

[Podsumowanie](../../SportRental.Client/Pages/Checkout.Quote.cs) przechowuje kody rabatowe i vouchery osobno dla każdego punktu. Błąd połączenia wstrzymuje płatność. Ponowna próba zachowuje wybór klienta, a usunięcie kodu dotyczy tylko wskazanej wypożyczalni.

Po kliknięciu przycisku klient ponownie pobiera ceny przed zapisem danych zamawiającego. Serwer wycenia zamówienie jeszcze raz przed przypisaniem blokad. Obie strony porównują [pełne kwoty](../../SportRental.Shared/Models/CheckoutPrice.cs) za zamówienie, dla każdej wypożyczalni i za każdą pozycję. Wzrost ceny nart o 10 zł i spadek ceny kasku o 10 zł wymagają pokazania zmienionego podsumowania mimo tej samej sumy. Kwota wysyłana do operatora zawsze pochodzi z obliczeń serwera.

## Konsekwencje

- Dostępność dotyczy sztuk zamiennych jednego produktu. Katalog nie wybiera konkretnego egzemplarza o danym numerze seryjnym.
- Godziny otwarcia dotyczą odbioru i zwrotu. Zamknięcie punktu w środku wielodniowego najmu nie blokuje rezerwacji.
- Przed aktualizacją produkcji należy wykonać kopię bazy. [Migracja](../../SportRental.Infrastructure/Migrations/20261224231032_BindCheckoutAndHoldRebooking.cs) wiąże aktywne blokady z oczekującymi płatnościami zapisanymi w poprzednim formacie. Historyczne wynajmy pozostają bez zmian.
- Przebieg testowy rozdziela sprawdzenie logiki bazy od transakcji u zewnętrznego operatora.

## Gdy wybrany model jest zajęty

[Wyszukiwanie kolejnego terminu](../../SportRental.Admin/Services/NextRentalWindow.cs) działa w tej samej transakcji odczytu co wycena. Bierzemy pod uwagę do 14 kolejnych dni. Dla każdej propozycji zachowujemy godziny lokalne i liczbę dni. W taryfie godzinowej pomijamy terminy, w których zmiana czasu skraca lub wydłuża wynajem. Odbiór i zwrot muszą mieścić się w grafiku z uwzględnieniem wyjątków.

Serwer odczytuje [przedziały zajętości](../../SportRental.Admin/Services/Guards/InventoryAvailability.cs) dla wszystkich propozycji jednym zapytaniem. Na początku każdego przedziału wlicza sprzęt wydany wcześniej. Następnie aktualizuje maksimum przy każdym kolejnym wydaniu lub początku blokady. Zwrot w chwili odbioru zwalnia sztukę przed policzeniem nowego wydania. Dopiero dla pierwszego wolnego terminu liczymy cenę.

Kiedy klient ma już w koszyku sprzęt z tego punktu, edytuje czas całego zestawu w koszyku. W pozostałych przypadkach przejście do [proponowanego terminu](../../docs/SHOWCASE.md#następny-wolny-termin) ponawia wycenę bez zapisu. Widoki katalogu i produktu korzystają z [zegara opartego na czasie serwera](../../SportRental.Client/Services/StockClock.cs). Odświeżają stan przy wygaśnięciu blokady i po zmianach koszyka w innej karcie.

## Zerwanie połączenia i powtórzenie płatności

Zapis chwili rozpoczęcia próby w bazie powstrzymuje równoległe tworzenie sesji. Po uzyskaniu odpowiedzi host ma osobny, ograniczony czas na [utrwalenie stanu operatora](../../SportRental.Admin/Payments/CheckoutProviderState.cs), także gdy klient zamknął kartę. Adres płatności jest zwracany tylko dla otwartej sesji z aktualnym terminem ważności.

W razie braku odpowiedzi zachowujemy blokady. Kolejna próba korzysta z tego samego klucza i czasu ważności. Po upływie okna ponowienia host prosi o sprawdzenie stanu. [Zasady idempotencji Stripe](https://docs.stripe.com/api/idempotent_requests) i [minimalny czas ważności oferty płatności](https://docs.stripe.com/api/checkout/sessions/create) wyjaśniają te ograniczenia.

Potwierdzone odrzucenie pierwszej próby, wygaśnięcie nieopłaconej sesji lub końcowa odmowa płatności asynchronicznej zwalniają powiązanie z zamówieniem. Klient może ponownie zmienić koszyk. Samo otwarcie strony anulowania nie potwierdza stanu środków. Obsługiwane zdarzenia opisuje [katalog zdarzeń Stripe](https://docs.stripe.com/api/events/types).

## Weryfikacja

[Porównanie z symulacją minuta po minucie](../../SportRental.Admin.Tests/Integration/InventoryAvailabilityPostgresTests.cs) · [Konkurencyjny zapis i płatność](../../SportRental.Admin.Tests/Integration/BlazorWebAppUnifiedHostingTests.cs) · [Zachowanie koszyka po odmowie](../../SportRental.Admin.Tests/Shared/CartServiceTests.cs) · [Dwie przeglądarki i odczyt bazy](../../tests/e2e/specs/public-marketplace.spec.ts)
