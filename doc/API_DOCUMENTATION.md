# Dokumentacja HTTP & REST API — SportRental (RentSpot)

Wszystkie endpointy REST API są hostowane wewnątrz zunifikowanego procesu **`SportRental.Admin`** (`.NET 11` Minimal APIs, podzielone domenowo w katalogu `SportRental.Admin/Api/`). Nie istnieje oddzielny serwer `SportRental.Api` ani `MediaStorage`.

---

## Informacje podstawowe

- **Adres bazowy (lokalnie):** `http://localhost:5001`
- **Adres bazowy (produkcja):** `https://<TWOJA_DOMENA_LUB_APP_SERVICE>`
- **Swagger / OpenAPI (tylko `Development`):** `http://localhost:5001/swagger`
- **Format danych:** `application/json; charset=utf-8` (`camelCase`), błędy walidacji i wyjątków zwracane zgodnie ze standardem RFC 9110 **`ProblemDetails`**.
- **Uwierzytelnianie:**
  - **Ciasteczka ASP.NET Core Identity** (dla zalogowanych użytkowników przeglądarkowych — dla ścieżek `/api/*` brak autoryzacji zwraca bezpośrednio `401 Unauthorized` / `403 Forbidden` zamiast przekierowania HTML do `/Account/Login`).
  - **Tokeny Bearer JWT** (`Authorization: Bearer <token>` z `/api/auth/login`, `/api/auth/refresh` lub `/api/auth/guest-session` dla sesji klienckich).
- **Kontekst wypożyczalni (`X-Tenant-Id`):** Endpointy operujące w kontekście pojedynczej wypożyczalni przyjmują nagłówek `X-Tenant-Id: <guid>` (lub wyprowadzają `tenant-id` z podpisanych oświadczeń JWT/Cookie). Endpointy przekrojowe marketplace'u (`/api/products`, `/api/products/facets`, `/api/tenants`, `/api/tenants/locations`, `/sitemap.xml`, `/robots.txt`, `/health`) działają międzytenantowo (z wykluczeniem wypożyczalni `IsDemo == true`).

---

## Limity zapytań (Rate Limiting)

Middleware `UseRateLimiter` partycjonuje ruch po docelowym adresie IP klienta (z uwzględnieniem zaufanego `X-Forwarded-For` za proxy Azure App Service):

| Polityka | Limit | Zastosowanie |
|---|---|---|
| `api` | `300` żądań / 1 min (kolejka: `0`, per IP) | Ogólne endpointy katalogowe i operacyjne `/api/*` |
| `auth` | `5` żądań / 1 min (kolejka: `0`, per IP) | Logowanie, rejestracja, sesja gościa i wrażliwe operacje uwierzytelniania (`429 Too Many Requests` przy przekroczeniu) |
| `session` | `60` żądań / 1 min (kolejka: `0`, per użytkownik lub IP) | Odczyt stanu sesji (`/status`, `/me`), odświeżanie JWT z sesji Identity, wylogowanie i hand-off Admin -> Client |
| `ai` | `20` żądań / 1 min (kolejka: `0`, per użytkownik lub IP) | Czat AI (`/api/chat/*`) oraz sesje głosowe Realtime (`/api/realtime/*`) |

---

## Moduły endpointów (`SportRental.Admin/Api/`)

### 1. Katalog, lokalizacje i wycena (`Endpoints.Catalog.cs`, `Endpoints.cs`)

| Metoda | Ścieżka | Uwierzytelnianie | Opis |
|---|---|---|---|
| `GET` | `/api/products` | Publiczny | Lista aktywnych produktów z wyliczoną dostępnością, stawkami dobowymi/godzinowymi, lokalizacją i wariantami zdjęć (z wyłączeniem tenantów `IsDemo`). |
| `GET` | `/api/products/locations` | Publiczny | Po jednym podsumowaniu wyniku wyszukiwania na wypożyczalnię, z ceną najtańszej dostępnej pozycji. |
| `GET` | `/api/products/lookup` | Publiczny | Do 50 identyfikatorów w parametrze `ids` rozdzielonych przecinkiem. Zwraca stan oferty i dane odbioru bez opisów oraz zdjęć. W tym odczycie `availableQuantity` oznacza pojemność magazynu przed odjęciem blokad, także własnych blokad klienta. |
| `GET` | `/api/products/facets` | Publiczny | Agregaty filtrów katalogowych (kategorie, miasta, województwa, zakresy cen). |
| `GET` | `/api/products/{id:guid}` | Publiczny | Szczegóły pojedynczego produktu wraz ze specyfikacją i stanem magazynowym. |
| `GET` | `/api/products/{id:guid}/first-period` | Publiczny | Najbliższy termin (`pickup`, `returnAt`, czas polski), w którym wypożyczalnia jest otwarta przy odbiorze i zwrocie. `204`, gdy takiego nie ma w ciągu 15 dni. |
| `GET` | `/api/tenants` | Publiczny | Lista aktywnych wypożyczalni w marketplace. |
| `GET` | `/api/tenants/locations` | Publiczny | Lista wypożyczalni z koordynatami GPS (`lat`, `lon`), miastem, województwem, godzinami otwarcia i logo do kontaktu i szczegółów produktu. |
| `GET/POST` | `/api/contact` | Publiczny | Dane kontaktowe wypożyczalni oraz formularz kontaktowy. |
| `POST` | `/api/payments/quote` | Publiczny | Kalkulacja kwoty najmu (z uwzględnieniem sezonowych reguł `PriceRule`, kodów rabatowych `DiscountCode` i kart podarunkowych `Voucher`) oraz zwrotnej kaucji. |
| `GET` | `/api/legal/info` | Publiczny | Metadane operatora platformy oraz aktualne wersje regulaminu i polityki prywatności. |

#### Wyszukiwanie na konkretny termin

Lista i szczegóły produktu przyjmują dwa opcjonalne parametry `pickup` i `returnAt`. Podaj je razem, w formacie `yyyy-MM-ddTHH:mm` według czasu w Polsce. Poniższe zapytanie wybiera wyłącznie dostępne narty, z odbiorem i zwrotem tego samego dnia. Przy próbie dobierz przyszłą datę.

```http
GET /api/products?category=Narty&pickup=2027-02-13T09%3A00&returnAt=2027-02-13T17%3A00&available=true&pageSize=12
```

| Pole | Bez terminu | Z terminem |
| --- | --- | --- |
| `quantity` | Stan magazynu | Stan magazynu |
| `availableQuantity` | Liczba sztuk w ofercie | Wolne sztuki przez cały okres. Zero także wtedy, gdy punkt nie obsługuje odbioru lub zwrotu w wybranej godzinie. |
| `isAvailable` | Aktywna oferta z dodatnim stanem | Oferta spełniająca również warunki terminowe |
| `availabilityMessage` | Puste | Przyczyna niedostępności po polsku, jeśli występuje |
| `periodPrice` | Puste | Kwota za jedną sztukę w taryfie dziennej, z regułami sezonowymi i przed rabatami, dla dostępnego sprzętu |

Pole `fullyBooked` ma wartość `true`, kiedy czynny punkt oferuje dany sprzęt i obsługuje wybraną taryfę, ale wszystkie sztuki są zajęte. Domyślne `false` może być pominięte. Aplikacja rozpoznaje własną blokadę po danych bieżącego koszyka. Zamknięcie punktu nadal zobaczysz w `availabilityMessage`.

`stockCheckedAtUtc` jest czasem odniesienia dla blokad. Znajdziesz go na poziomie odpowiedzi listy oraz w szczegółach produktu z terminem. Widok używa go do odświeżenia liczby wolnych sztuk po wygaśnięciu blokady. Samo odświeżenie oferty pozostawia termin ważności bez zmian.

W szczegółach produktu dodaj `alternatives=true` do zapytania z terminem. Pole `alternatives` zawiera najwyżej cztery wolne produkty z tego samego punktu lub tej samej kategorii. Jeśli znane jest miasto wyjściowej oferty, inne punkty muszą znajdować się w tym mieście. Serwer odrzuca niedostępne propozycje przed wyborem czterech wyników. Preferuje tę samą kategorię, wspólny punkt odbioru i zbliżoną stawkę bazową.

Gdy wybrana oferta jest zajęta albo punkt jest zamknięty w chwili odbioru lub zwrotu, `alternatives=true` włącza również wyszukiwanie następnego dnia z wolnym sprzętem. W ciągu kolejnych 14 dni serwer szuka tego samego modelu w tym samym punkcie, zachowując godziny według czasu w Polsce. Przy taryfie godzinowej warunkiem jest też taki sam czas trwania w UTC. Jeśli znajdzie termin, `nextAvailable` zawiera `startUtc`, `endUtc`, liczbę wolnych sztuk `availableQuantity` i cenę za jedną sztukę `amount`. W przeciwnym razie serwer pomija to pole. Przy otwarciu propozycji ponów zapytanie o szczegóły z nowym terminem.

Dla wynajmu na godziny dodaj w API `hourly=true` z terminem do 24 godzin. Pole `periodPrice` uwzględnia wtedy cenę za każdą rozpoczętą godzinę. Jeśli druga taryfa daje niższą cenę za identyczny termin, `cheaperRate` zawiera jej typ (`tariff`), kwotę za sztukę (`amount`) i oszczędność (`saving`). Porównanie dotyczy pełnych godzin od 1 do 24 i uwzględnia reguły sezonowe. Link do strony produktu używa `tariff=hourly` i zachowuje daty odbioru i zwrotu. Aby pobrać kontakt i godziny pracy jednego punktu, przekaż jego `tenantId` do `/api/tenants/locations`.

Odczyt nie rezerwuje sprzętu. `available=true` działa przed wyliczeniem statystyk i podziałem na strony. Filtry `minPrice` i `maxPrice` oraz statystyki `averagePrice` i `minimumPrice` odnoszą się do stawki bazowej za dzień.

| Wartość `sort` | Zasada porównania |
| --- | --- |
| `price-asc`, `price-desc` | Bazowa stawka dzienna, rosnąco lub malejąco. |
| `period-asc`, `period-desc` | Kwota za jedną sztukę na cały okres z regułami sezonowymi, przed rabatami. Sprzęt bez wyceny trafia na koniec w obu kierunkach. Bez terminu obowiązuje kolejność według stawki dziennej. |

[Sortowanie kosztu całego okresu](../SportRental.Admin/Api/Endpoints.PriceOrder.cs) uwzględnia wszystkie pasujące oferty przed podziałem na strony. Przy tej samej kwocie kolejność stabilizuje identyfikator produktu. Filtr `tenant` uwzględnia nazwę publiczną oraz nazwę zarejestrowanego punktu. Gdy produkt ma puste pola miasta lub województwa, korzysta z danych punktu. Numer strony trafia do zakresu aktualnych wyników.

Niepełny zakres, nieistniejąca godzina wiosennej zmiany czasu, odbiór za mniej niż dwie minuty i okres dłuższy niż 365 dób powodują HTTP 400. Jesienią obowiązuje późniejsze wystąpienie powtarzającej się godziny. Przy zapisie blokady i zamówienia pola `startDateUtc` i `endDateUtc` zawierają już czas UTC.

#### Jak porównać mapę z katalogiem

[`GET /api/products/locations`](../SportRental.Admin/Api/Endpoints.CatalogMap.cs) przyjmuje te same filtry wyszukiwania co lista. Parametry `page`, `pageSize` i `sort` nie wpływają na grupowanie. Do poniższego przykładu wstaw przyszły termin. Skopiuj zapytanie do `/api/products`, dodaj `tenantId` wybranego punktu i `sort=period-asc`. Przy tym samym stanie bazy najtańsza dostępna pozycja powinna mieć tę samą cenę w obu widokach.

```http
GET /api/products/locations?category=Narty&pickup=2027-02-13T09%3A00&returnAt=2027-02-14T17%3A00&available=true
```

Odpowiedź zawiera `stockCheckedAtUtc` i listę `shops`. W każdym punkcie znajdziesz poniższe pola.

- `productCount` podaje liczbę pasujących pozycji katalogu. `availableCount` mówi, ile z nich można wypożyczyć. Każdy model liczy się raz, nawet jeśli ma dziesięć wolnych sztuk.
- `minimumPrice` na mapie to najniższa kwota za jedną sztukę dostępnego sprzętu. Bez dat jest to stawka dzienna, z datami koszt za **cały termin** w taryfie dziennej, przed rabatami i kaucją. Gdy nic nie jest dostępne, pole ma wartość `null`.
- `tenantId` pozwala otworzyć wybrany sklep z tymi samymi filtrami. Punkty bez współrzędnych pozostają na liście. Mapa oblicza odległości i stosuje wybrany promień w przeglądarce. Nie umieszcza położenia urządzenia w udostępnianym adresie.

Dla terminu serwer odczytuje wyniki, blokady, godziny pracy i ceny w jednej transakcji `RepeatableRead`. Otwarcie oferty wykonuje nowy odczyt. W międzyczasie inny klient mógł zarezerwować ostatnią sztukę.

### 2. Uwierzytelnianie klienta, sesje gościa i profil (`Endpoints.Auth.cs`, `Endpoints.CustomersAndReviews.cs`)

| Metoda | Ścieżka | Polityka / Auth | Opis |
|---|---|---|---|
| `GET` | `/api/auth/providers` | `api` (Publiczny) | Lista aktywnych zewnętrznych dostawców logowania OAuth. |
| `POST` | `/api/auth/register` | `auth` (Publiczny) | Rejestracja konta klienta bez ujawniania istnienia adresu e-mail (ochrona przed enumeracją kont). |
| `POST` | `/api/auth/resend-confirmation` | `auth` (Publiczny) | Ponowna wysyłka linku potwierdzającego adres e-mail. |
| `POST` | `/api/auth/login` | `auth` (Publiczny) | Logowanie klienta i wystawienie pary tokenów JWT + `RefreshToken`. |
| `POST` | `/api/auth/refresh` | `session` (Cookie Identity) | Wystawienie świeżego krótkotrwałego cookie JWT na podstawie aktywnej, niezablokowanej sesji Identity. |
| `POST` | `/api/auth/logout` | `session` (Publiczny) | Usunięcie ciasteczka JWT i wylogowanie sesji Identity. |
| `GET` | `/api/auth/me` | `session` (Bearer JWT) | Odczyt tożsamości zalogowanego klienta (`401` przy braku tokenu). |
| `GET` | `/api/auth/status` | `session` (Publiczny) | Bezszumowy odczyt stanu sesji klienta (`200 OK` `{ authenticated: false, user: null }` dla gości lub `{ authenticated: true, user }` z automatycznym odświeżeniem cookie JWT przy aktywnej i niezablokowanej sesji Identity). |
| `POST` | `/api/auth/guest-session` | `auth` (Publiczny) | Utworzenie krótkotrwałej sesji zakupowej gościa na czas finalizacji koszyka (z walidacją opcjonalnego 10-cyfrowego numeru NIP firmy `PolishNipValidator`). |
| `POST` | `/api/auth/guest-order-access/request` | `auth` (Publiczny) | Wysłanie jednorazowego tokenu dostępu do zamówienia gościa na zweryfikowany adres e-mail. |
| `POST` | `/api/auth/guest-order-access/redeem` | `auth` (Publiczny) | Wymiana jednorazowego tokenu na sesję wglądu w zamówienie gościa (`/guest-access`). |
| `GET` | `/api/auth/client-preview` | `session` (`Owner` / `SuperAdmin`) | Wystawienie klientowego cookie JWT do podglądu sklepu z perspektywy klienta. |
| `GET` | `/api/customers/{id:guid}` | JWT / Cookie | Pobranie profilu klienta (weryfikacja własności `customer-id` lub roli administracyjnej tenanta; notatki wewnętrzne CRM `Notes` są zwracane wyłącznie personelowi). |
| `GET` | `/api/customers/by-email` | JWT / Cookie | Pobranie profilu po własnym `customer-id` i adresie e-mail (lub przez personel tenanta; identyczna autoryzacja obowiązuje w `ServerClientHttpHandler`). |
| `POST/PUT` | `/api/customers`, `/api/customers/{id:guid}` | JWT / Cookie | Utworzenie lub aktualizacja danych kontaktowych, dokumentowych oraz danych faktury B2B (`companyName`, `nip` z walidacją sumy kontrolnej wag `6-5-7-2-3-4-5-6-7 mod 11`). |
| `GET` | `/api/customers/me/trust` | JWT / Cookie | Poziom zaufania (`TrustLevel`) zalogowanego klienta. |
| `GET/POST` | `/api/reviews`, `/api/reviews/summary`, `/api/tenants/{tenantId:guid}/reviews` | Publiczny / JWT | Publiczne opinie klientów (wraz z `tenantName`, ocenami poszczególnych pozycji `itemReviews` oraz publiczną odpowiedzią wypożyczalni `ownerReply` / `ownerReplyAtUtc`), podsumowania ocen oraz dodawanie opinii po zakończonym wypożyczeniu (`POST /api/reviews` wymaga autoryzacji; wypis z próśb: `POST /api/reviews/opt-out`). |
| `GET/PUT/DELETE/POST` | `/api/admin/reviews*`, `/api/admin/customer-reviews`, `/api/admin/customers/{id:guid}/trust-summary` | Personel tenanta | Moderacja opinii, wystawianie ocen klientom po zwrocie oraz podsumowanie zaufania w panelu partnera. |

#### Dwie karty z otwartym profilem

Przy `PUT /api/customers/{id}` dodaj do żądania pole `expectedProfile` z wartościami z ostatniego odczytu. [CustomerProfileSnapshot.From](../SportRental.Shared/Models/CustomerDto.cs) kopiuje `fullName`, `email`, `phoneNumber`, `address`, `documentNumber`, `companyName` i `nip`. Nowe wartości prześlij obok tego obiektu. Gdy stan w bazie różni się od pokazanego, serwer zwraca HTTP 409 z kodem `customer.profile_changed`. Zachowaj poprawki, zaproponuj wczytanie bieżących danych i pozwól klientowi zdecydować o kolejnym zapisie.

Przy zapisie kontaktu z poziomu koszyka ustaw `keepInvoiceDetails` na `true`. Wtedy porównanie i zapis pomijają nazwę firmy oraz NIP. Bez `expectedProfile` zachowana jest wcześniejsza obsługa zapisu bez sprawdzania równoczesnej edycji. Pole e-mail w widoku klienta służy wyłącznie do odczytu.

### 3. Blokady koszyka (Holds), wypożyczenia, faktury i media (`Endpoints.RentalsAndHolds.cs`, `Endpoints.cs`)

| Metoda | Ścieżka | Uwierzytelnianie | Opis |
|---|---|---|---|
| `POST` | `/api/holds` | Publiczny | Utworzenie tymczasowej blokady rezerwacyjnej (`ReservationHold` z TTL) chroniącej dostępność sprzętu w koszyku; odporne na konflikty serializacji PostgreSQL (`40001`). |
| `POST` | `/api/holds/rebook` | Właściciel blokad | Zmiana liczby sztuk lub wspólnego terminu produktów z jednej wypożyczalni w jednej transakcji. |
| `POST` | `/api/holds/{id:guid}/refresh` | Publiczny | Przedłużenie ważności aktywnej blokady koszyka (z weryfikacją tokenu właściciela blokady i indeksem po `TenantId`). |
| `DELETE` | `/api/holds/{id:guid}` | Publiczny | Zwolnienie blokady koszyka. |
| `POST` | `/api/discount-codes/validate` | Publiczny | Walidacja kodu rabatowego (`DiscountCode`) dla podanego tenanta i kwoty koszyka. |
| `POST` | `/api/vouchers/validate` | Publiczny | Walidacja salda i ważności karty podarunkowej (`Voucher`). |
| `GET` | `/api/my-rentals` | JWT / Cookie | Historia i aktywne wypożyczenia zalogowanego klienta lub sesji gościa (z informacją o płatnościach, zastosowanych kodach rabatowych `discountAmount`/`appliedDiscountCode`, kartach podarunkowych `voucherAmount`/`appliedVoucherCode`, kaucji, umowach PDF i możliwości anulowania). |
| `POST` | `/api/rentals` | `Owner` / `Employee` / `SuperAdmin` | Utworzenie wypożyczenia stacjonarnego/operatorskiego w transakcji `Serializable` z wyceną zgodną z regułami sezonowymi `PriceRule`, walidacją najmu godzinowego (`RentalTypeDto.Hourly` + `HoursRented`), obsługą klucza idempotentności, rabatów i voucherów. |
| `DELETE` | `/api/rentals/{id:guid}` | JWT / Cookie | Anulowanie wypożyczenia zgodnie z regułami `RentalGuards` i `RentalLifecycleService` (ze zwrotem sald voucherów i kodów rabatowych). |
| `POST` | `/api/rentals/{id:guid}/invoice` | `Owner` / `Employee` / `SuperAdmin` | Atomowe wystawienie faktury VAT (`FV/{RRRR}/{NNNN}`) z zamrożeniem niezmiennego snapshotu danych sprzedawcy (`Seller*`) i nabywcy (`Buyer*`; dla anulowanego wypożyczenia zwraca `409 Conflict` z odmową `invoice.create.cancelled_rental`). Gdy wypożyczalnia ma włączone `AutoSendOnIssue` w KSeF 2.0, automatycznie wysyła fakturę i zwraca `ksefStatus` / `ksefNumber`. |
| `GET` | `/api/invoices/{id:guid}/pdf` | JWT / Cookie | Pobranie wygenerowanego dokumentu PDF faktury VAT (weryfikacja przynależności do tenanta, osadzone fonty `Outfit`, zamrożone dane sprzedawcy/nabywcy, `Numer KSeF` po akceptacji). |
| `GET` | `/api/invoices/{id:guid}/ksef-xml` | `Owner` / `Employee` / `SuperAdmin` | Eksport faktury VAT do ustrukturyzowanego formatu **KSeF FA(3) XML** (`kodSystemowy="FA (3)"`, `<Podmiot2>` z `<NIP>` dla B2B lub `<BrakID>1</BrakID>` dla B2C z zamrożonego snapshotu faktury; walidacja sumy kontrolnej NIP sprzedawcy i nabywcy — `422` przy błędnym NIP). |
| `GET/PUT` | `/api/ksef/config` | `Owner` / `SuperAdmin` | Odczyt podsumowania i zapis konfiguracji **KSeF 2.0** per-tenant (`Disabled`/`Test`/`Demo`/`Production`, `AutoSendOnIssue`, szyfrowanie tokenu `enc:v1:...` w DataProtection, nigdy nie zwraca surowego tokenu; w `Tenant.IsDemo` zwraca `403 ksef.demo.forbidden`). |
| `POST` | `/api/ksef/test-connection` | `Owner` / `SuperAdmin` | Test łączności z bramką MF KSeF 2.0 (pobranie certyfikatów klucza publicznego MF, `/auth/challenge` oraz — gdy ustawiono token i NIP — pełne uwierzytelnienie RSA-OAEP-SHA256). |
| `POST` | `/api/invoices/{id:guid}/ksef-send` | `Owner` / `Employee` / `SuperAdmin` | Idempotentna wysyłka faktury FA(3) w sesji interaktywnej KSeF 2.0 (AES-256-CBC + RSA-OAEP), natychmiastowe sprawdzenie statusu oraz archiwizacja UPO XML w magazynie prywatnym (`403 ksef.demo.forbidden`, `409 ksef.not_configured`, `409 ksef.cancelled_invoice`). |
| `POST` | `/api/invoices/{id:guid}/ksef-refresh` | `Owner` / `Employee` / `SuperAdmin` | Ręczne odświeżenie statusu faktury w KSeF 2.0 (`Pending` → `Accepted` / `Rejected`) i pobranie brakującego UPO XML. |
| `GET` | `/api/invoices/{id:guid}/ksef-upo` | `Owner` / `Employee` / `SuperAdmin` | Pobranie zarchiwizowanego urzędowego poświadczenia odbioru **UPO XML** (`application/xml`) z prywatnego magazynu z wpisem w `IAuditLogger`. |
| `GET` | `/api/invoices/export-csv` | `Owner` / `Employee` / `SuperAdmin` | Pobranie okresowego rejestru sprzedaży faktur VAT (`?from=RRRR-MM-DD&to=RRRR-MM-DD`, UTF-8 z BOM, kolumny `NipNabywcy` i `NazwaFirmyNabywcy`, ochrona przed CSV formula injection). |
| `GET` | `/api/calendar/ical/{token}.ics` | Podpisany token | Podpisany, odwoływalny kanał kalendarza iCalendar (RFC 5545, strefa `Europe/Warsaw`, minimalizacja PII klienta; po rotacji klucza poprzedni token zwraca `404`). |
| `GET` | `/api/contracts/{id:guid}` i `/c/{token}` | Auth / Podpisany token | Pobranie umowy najmu PDF przez personel lub z krótkotrwałego linku klienta. |
| `GET` | `/api/private-files/{token}` | Podpisany token | Pobranie prywatnego dokumentu PDF na podstawie tokenu `ITimeLimitedDataProtector` (`200 application/pdf`, `Cache-Control: private, no-store` lub `403 Forbidden`). |
| `POST` | `/api/products/{id:guid}/image` | `Owner` / `SuperAdmin` | Przesłanie zdjęcia produktu (`JPEG`/`PNG`/`WebP`) i wygenerowanie responsywnych wariantów `w400`, `w800`, `w1280` przez `Kadr` do Azure Blob Storage lub `AppDataFileStorage`. |
| `POST` | `/api/tenants/{id:guid}/logo` | `Owner` / `SuperAdmin` | Przesłanie logotypu wypożyczalni z inwalidacją pamięci podręcznej tenanta. |

#### Historia i szczegóły klienta

`GET /api/my-rentals/history?q=Gdynia&status=active&page=2` zwraca stronę [historii](../SportRental.Shared/Models/RentalHistory.cs) bieżącego klienta. Parametr `q` wyszukuje m.in. kod odbioru, numer zamówienia, nazwę punktu, sprzęt i miasto. Do wyboru są statusy `all`, `active`, `completed` i `cancelled`. Licznik `counts` obejmuje rezerwacje pasujące do wyszukiwania we wszystkich statusach. Pole `orders` podaje liczbę zamówień po zastosowaniu wybranego statusu.

Strona obejmuje do dziesięciu zamówień. Pasujące rezerwacje z jednego zamówienia zawsze znajdują się na tej samej stronie. Jeżeli wyszukiwanie albo status ukrywa część rezerwacji, `orderRentalCount` zachowuje liczebność całego zamówienia. Sumy obliczaj wyłącznie na podstawie kompletnej grupy.

Dotychczasowe `GET /api/my-rentals` nadal zwraca listę. Parametr `ids` pozwala ograniczyć wynik do maksymalnie dziesięciu identyfikatorów wypożyczeń oddzielonych przecinkiem. Zamiast `ids` możesz podać `orderId`, aby uzyskać wszystkie rezerwacje z danego zamówienia. Pola `creditedAmount`, `amountDue` i `canCancel` pochodzą z reguł rozliczeń i anulowania. Wartość `canBookAgain` przy sprzęcie pozwala otworzyć opublikowaną ofertę i wybrać nowy termin. Sam odczyt niczego nie rezerwuje.

Wartość `refundPending: true` oznacza oczekiwanie na wynik zwrotu u operatora. Zachowaj bieżący status rezerwacji do czasu rozliczenia. [Przebieg zwrotu i wznowienie](adr/0008-zwroty.md) opisują też zachowanie po przerwaniu połączenia.

W rozliczeniu szkody `damageCharge` oznacza pełny koszt, `depositAppliedToDamage` część pokrytą z kaucji, a `damagePaidAmount` i `damagePaidAtUtc` wpłatę w punkcie oraz czas jej zapisu. Saldo `amountDue` uwzględnia już niepokrytą część szkody. Nie dodawaj jej drugi raz. Wartość `creditedAmount` dotyczy wyłącznie usługi wynajmu.

### 4. Stripe Checkout, płatności i potwierdzenia SMS (`Endpoints.CheckoutAndSms.cs`, `SmsApiCallbackEndpoints.cs`, `ConfirmationEndpoints.cs`)

| Metoda | Ścieżka | Opis |
|---|---|---|
| `POST` | `/api/checkout/create-session` | Utworzenie wielotenantowej sesji **Stripe Checkout** (`MarketplaceOrder` + `CheckoutSession`); zewnętrzne wywołanie Stripe odbywa się poza transakcją `Serializable` DB. |
| `POST` | `/api/checkout/finalize-session/{sessionId}` | Idempotentna weryfikacja i finalizacja opłaconej sesji po powrocie klienta na `/checkout/success` (równoległa i spójna z webhookiem). |
| `GET` | `/api/checkout/paid/{reference}` | Zwraca `true`, gdy płatność o tym numerze jest rozliczona i niezwrócona. Koszyk sprawdza w ten sposób płatność, której strony potwierdzenia klient nie doczekał. Nie wymaga logowania. |
| `POST` | `/api/payments/webhook` | Odbiór podpisanych zdarzeń Stripe (`Stripe.EventUtility.ValidateSignature` HMAC-SHA256 + `System.Text.Json`, kompatybilne z nowymi wersjami API konta Stripe np. `2025-09-30.clover`), obsługa `checkout.session.completed` oraz `checkout.session.async_payment_succeeded` (np. Przelewy24), finalizacja `MarketplaceOrder`, generowanie umów PDF i wysyłka powiadomień. |
| `GET/POST` | `/api/sms/incoming`, `/api/sms/callback` | Webhooki przychodzących odpowiedzi i raportów doręczeń SMS (SMSAPI.pl / SerwerSMS). |
| `POST` | `/api/sms/send-confirmation/{rentalId:guid}` | Wysłanie linku potwierdzenia warunków najmu SMS-em przez personel wypożyczalni. |
| `GET/POST` | `/confirm/{token}` | Strona potwierdzenia warunków najmu (dobowego `zł/dzień` i godzinowego `zł/godz.`) oraz regulaminu przez klienta z linku SMS/e-mail (w stylistyce RentSpot DS v2, z czystymi ikonami SVG i znacznikami czasu w `Europe/Warsaw`). |

#### Dane do faktury dla jednego zamówienia

W `POST /api/checkout/create-session` za wybór nabywcy odpowiada opcjonalne pole [billing](../SportRental.Shared/Models/CheckoutModels.cs). Wybór dotyczy całego zamówienia i pozostawia domyślne dane firmy w profilu klienta.

| Fragment żądania | Dane na zamówieniu |
| --- | --- |
| `"billing": { "company": null }` | Wynajem prywatny, również gdy w profilu zapisano firmę. |
| `"billing": { "company": { "name": "Firma Testowa", "nip": "5261040828" } }` | Wynajem firmowy z podanymi danymi. |
| Pominięte `billing` lub `"billing": null` | Domyślne dane z profilu, dla zgodności z wcześniejszymi integracjami. |

[Walidacja](../SportRental.Admin/Payments/CheckoutBuyer.cs) wymaga niepustej nazwy firmy do 200 znaków oraz poprawnego NIP. Błędne dane firmy zwracają HTTP 400 z kodem `checkout.billing_invalid`. Serwer pobiera dane kontaktowe z profilu i utrwala dane nabywcy na potrzeby dokumentów.

#### Zmiana koszyka i rozpoczęcie płatności

[Kontrakt zmiany](../SportRental.Shared/Models/ReservationChanges.cs) zawiera `operationId`, termin w UTC, taryfę, kontekst sesji i pozycje z identyfikatorem produktu, ilością oraz identyfikatorem poprzedniej blokady. Co najmniej jedna pozycja musi wskazywać aktywną blokadę. Serwer wyznacza wypożyczalnię z tej blokady i weryfikuje powiązanie wszystkich produktów.

- Zapis udany. HTTP 200 zwraca `expiresAtUtc` i tablicę `items` z parami `productId` / `holdId`. Do aktualizacji koszyka użyj całej odpowiedzi, dopasowując pozycje po `productId`.
- Brak sprzętu lub rozpoczęta płatność. HTTP 409 pozostawia wcześniejsze blokady bez zmian. Popraw termin lub sprawdź status płatności.
- Brak odpowiedzi po wysłaniu żądania. Powtórz tę samą operację z tym samym `operationId`. Dopóki nowe blokady pozostają aktywne, serwer może zwrócić istniejący wynik bez wydłużenia ich ważności.

`POST /api/payments/quote` zwraca przy każdej pozycji `unitPrice` (stawka godzinowa lub średnia dzienna) i `subtotal` przed rabatem. Do zapłaty przyjmij wyliczoną kwotę pozycji. Średnia dzienna jest zaokrąglana do groszy, więc jej mnożenie przez liczbę dni może wprowadzić różnicę.

Przy `isPreview: true` wyświetl podsumowanie bez formularza płatności. Poszczególne punkty przykładowe rozpoznasz po `tenants[].isPreview`. Dopóki w koszyku jest taki punkt, rozpoczęcie płatności zwraca HTTP 409 z kodem `checkout.preview_only`. [Profil katalog](../docs/QUICKSTART.md#pierwsza-wycena) pozwala odtworzyć ten scenariusz.

Przy `POST /api/checkout/create-session` prześlij w `expectedPrice` [kwoty z ostatnio pokazanej wyceny](../SportRental.Shared/Models/CheckoutPrice.cs). Pole `summary` obejmuje sumy zamówienia, `tenants` przypisuje te same pola do identyfikatorów wypożyczalni, a `items` przypisuje kwoty `subtotal` do identyfikatorów produktów. W kliencie .NET użyj `CheckoutPrice.From(quote)`. Brak tych danych lub rozbieżność zwraca HTTP 409 z kodem `checkout.quote_changed`. Pobierz i wyświetl nową wycenę, zachowaj wybrane kody i poczekaj na ponowne rozpoczęcie płatności przez klienta. Klienci we wcześniejszej wersji muszą odświeżyć aplikację.

Przed kontaktem z operatorem [obsługa płatności](../SportRental.Admin/Payments/CheckoutReservations.cs) ponownie sprawdza blokady i atomowo przypisuje je do sesji. Zwykłe odświeżanie koszyka nie zmienia terminu ważności przejętego przez płatność. Szczegóły opisuje [ADR-0006](adr/0006-availability-and-checkout.md).

#### Powrót z płatności

Odpowiedź na utworzenie sesji zawiera `cartReference` oraz czas ważności blokad `holdExpiresAtUtc`. Zachowaj referencję przy każdej pozycji objętej tą płatnością do chwili zmiany jej `holdId`. Po udanej finalizacji serwer zwraca tę samą referencję, identyfikatory wypożyczeń `rentalIds` oraz dane zamówienia. Usuń z koszyka tylko pozycje nadal oznaczone zwróconą referencją. W razie braku referencji pozostaw zawartość bez zmian.

- `refunded: true` oznacza zwrot pobranej kwoty. Zakończ próby finalizacji.
- Przy `retryable: true` i braku rozstrzygnięcia można ponowić weryfikację tej samej sesji. [Klient](../SportRental.Client/Services/CheckoutFinalizationRetrier.cs) wykonuje maksymalnie pięć prób.
- Po potwierdzeniu płatności ponowny odczyt historii służy wyłącznie do odświeżenia szczegółów. Jeżeli lista jest niekompletna, wstrzymaj prezentację sumy do czasu odczytania wszystkich wypożyczeń.

### 5. Google Calendar OAuth2, asystent AI (`Ziarno`) i SEO (`Endpoints.RentalsAndHolds.cs`, `ChatEndpoints.cs`, `RealtimeEndpoints.cs`, `Program.cs`)

| Metoda | Ścieżka | Uwierzytelnianie | Opis |
|---|---|---|---|
| `GET` | `/api/google-calendar/connect` | `Owner` / `SuperAdmin` | Rozpoczęcie przepływu OAuth2 Google Calendar z podpisanym kryptograficznie parametrem `state` (dla `Tenant.IsDemo` zwraca `403 Forbidden` bez wyjścia do sieci). |
| `GET` | `/api/google-calendar/callback` | `Owner` / `SuperAdmin` | Obsługa powrotu OAuth2, sanityzacja kodów błędów i zapis zaszyfrowanego `RefreshToken` (`enc:v1:...`). |
| `POST` | `/api/chat/send` | Personel (`ai` limit) | Konwersacyjny asystent `Ziarno` (`gpt-6.1-sol-eu` / `gpt-6-luna-eu`) z narzędziami odczytu i per-tenant trybem zapisu (`AiWriteMode.Suggest` / `AutoExecute`); zablokowany w piaskownicy `IsDemo`. |
| `POST` | `/api/chat/clear` | Personel (`ai` limit) | Wyczyszczenie historii rozmowy w bieżącej sesji. |
| `GET/PUT` | `/api/chat/settings` | Personel / `SuperAdmin` | Odczyt i aktualizacja globalnej konfiguracji modeli asystenta AI. |
| `GET/PUT` | `/api/chat/tenant-mode` | Personel (`GET`) / `Owner`, `SuperAdmin` (`PUT`) | Zmiana trybu zapisu (`Suggest` lub `AutoExecute`) zachowuje limity. Zapis i wpis w historii operacji korzystają z jednej transakcji. |
| `GET/PUT` | `/api/chat/tenant-budget` | `Owner` / `SuperAdmin` | Dzienny i miesięczny limit w USD, do czterech miejsc po przecinku. `null` w ustawieniu firmy dziedziczy limit platformy. Wartość `null` w polu `effectiveDailyBudgetUsd` lub `effectiveMonthlyBudgetUsd` oznacza brak limitu w tym okresie. `0` oznacza budżet zerowy. Pominięcie trybu przy zmianie kwot zachowuje bieżący tryb. |
| `POST` | `/api/chat/feedback` | Personel (`ai` limit) | Bezpośrednie zapisanie zgłoszenia błędu lub sugestii (`UserFeedback`) z walidacją rozmiaru i składni `ContextJson`. |
| `POST` | `/api/realtime/session` | Personel (`ai` limit) | Wystawienie krótkotrwałego sekretu WebRTC przez `IZiarno.RealtimeBrowser` (dla `IsDemo` zwraca `403 Forbidden`). |
| `POST` | `/api/realtime/function/{name}` | Personel (`ai` limit) | Wykonanie narzędzia wywołanego przez kanał danych WebRTC z limitem rozmiaru ładunku i blokadą `IsDemo`. |
| `GET` | `/robots.txt` | Publiczny | Dynamiczne reguły indeksacji dla robotów wyszukiwarek (blokujące `/admin/`, `/Account/`, `/api/`, `/files/_private/`) z bezwzględnym adresem `Sitemap: https://<kanoniczna-domena>/sitemap.xml`. |
| `GET` | `/sitemap.xml` | Publiczny | Dynamiczna mapa XML publicznych stron i aktywnych produktów (z automatycznym wykluczeniem wypożyczalni demonstracyjnych `IsDemo == true`). |
| `GET` | `/health` | Publiczny | Sprawdzenie stanu aplikacji i połączenia z bazą PostgreSQL. |

---

### 6. Serwer MCP dla asystentów AI (`Endpoints.Assistants.cs`, `AssistantTools.cs`)

`/mcp` to publiczny serwer [Model Context Protocol](https://modelcontextprotocol.io/) (Streamable HTTP, bez sesji i logowania). ChatGPT, Claude albo inny asystent znajduje w nim ofertę i podaje link, a rezerwację i płatność robi człowiek na stronie.

| Narzędzie | Co zwraca |
|---|---|
| `find_gear` | Sprzęt według nazwy, miasta i ceny. Z terminem (`pickup`, `returnAt`, czas polski) także wolne sztuki i cenę za cały okres. |
| `find_goods` | Towary na sprzedaż: cenę, stan i koszt wysyłki. |
| `find_shops` | Wypożyczalnie w mieście lub województwie, z liczbą sprzętu i najniższą ceną za dzień. |
| `get_shop` | Adres, telefon, godziny, opinie i cennik jednej wypożyczalni. |

Zasady:

- Serwer tylko czyta. Każde narzędzie ma `readOnlyHint: true`.
- Zna wyłącznie sklepy, których właściciel włączył „Widoczność”. Pozostałe nie istnieją także wtedy, gdy ktoś poda ich adres.
- Obowiązuje ogólny limit zapytań API i treść żądania do 64 KB. Jedna odpowiedź ma najwyżej 20 pozycji, a cennik sklepu 60.
- Zły termin albo za długie pytanie wraca jako błąd narzędzia z podpowiedzią, co poprawić.

Podłączenie w Claude Code: `claude mcp add --transport http rentspot https://<domena>/mcp`.

## Format błędów (`ProblemDetails`)

Wszystkie nieobsłużone wyjątki oraz błędy walidacji dla ścieżek `/api/*` zwracają ustrukturyzowany obiekt JSON (nigdy stronę HTML `/Error` ani ślad stosu w środowisku produkcyjnym):

```json
{
  "type": "https://tools.ietf.org/html/rfc9110#section-15.5.1",
  "title": "One or more validation errors occurred.",
  "status": 400,
  "errors": {
    "items": ["Koszyk musi zawierać co najmniej jedną pozycję."]
  },
  "traceId": "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"
}
```
