# Changelog

All notable architectural, functional, and security changes to **SportRental (RentSpot)** are documented in this file.

The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).

---

## Zmiany oczekujące na wydanie

### Przed aktualizacją

Klienci API muszą wysyłać [`expectedPrice`](doc/API_DOCUMENTATION.md#zmiana-koszyka-i-rozpoczęcie-płatności) podczas tworzenia sesji. Starszą kartę aplikacji należy odświeżyć. Przed aktualizacją bazy wykonaj kopię zapasową i sprawdź migrację na osobnej kopii zgodnie z [przewodnikiem testowania](doc/TESTING_GUIDE.md#pełna-bramka).

### Sprzedaż towarów

- Wypożyczalnia może sprzedawać rzeczy, których się nie zwraca, np. woski i smary. Na stronie „Towary” ustawia cenę, stan, widoczność i cenę wysyłki.
- Klient kupuje towar razem ze sprzętem albo osobno, z odbiorem na miejscu lub wysyłką. Płaci raz: za towary, wysyłkę i kaucję. Kaucja, rabaty i vouchery liczą się tylko od wynajmu.
- Sztuki schodzą ze stanu po zapłacie. Gdy towar skończy się w trakcie płatności, klient dostaje zwrot za towary, a rezerwacja sprzętu zostaje.
- Strona „Zamówienia” prowadzi przez przygotowanie, nadanie paczki, wydanie, fakturę i zwrot pieniędzy. Klient dostaje mail o każdym etapie. Sprzedaż przy ladzie działa w panelu i w szczegółach wynajmu.
- Towary są na umowie i w raportach, a faktura za nie jest osobnym dokumentem, także w KSeF. Regulamin ma nową część o zakupach i 14 dniach na zwrot.

### Rezerwacje i początek pracy

- Wypożyczalnia dostaje mail o nowej rezerwacji z internetu i o tym, że klient ją anulował. Odpowiedź na mail trafia prosto do klienta. Sklep demonstracyjny nadal niczego nie wysyła.
- Obsługa może anulować rezerwację w szczegółach wynajmu i podać powód. Klient dostaje o tym mail, a depozyt wpłacony przez internet wraca automatycznie.
- Mail z potwierdzeniem wynajmu mówi, co jest już zapłacone i ile zostało do zapłaty. Ma numer zamówienia, godzinę odbioru i pełny adres, a odpowiedź trafia do wypożyczalni.
- Przypomnienie o zwrocie mówi, która wypożyczalnia pisze, co trzeba oddać, do kiedy i gdzie. Odpowiedź trafia do wypożyczalni. Maile o potwierdzeniu adresu, nowym haśle i prośba o opinię mają ten sam wygląd i nazwę RentSpot.
- Po kliknięciu linku potwierdzającego strona logowania mówi, że adres jest już potwierdzony.
- Asystent zna wszystkie strony z menu i wie, jak odwołać rezerwację. Przyciski „Zapisz” i „Odrzuć” są od razu widoczne pod odpowiedzią.
- Dodając sprzęt, nie trzeba wymyślać kodu SKU. Puste pole dostaje kolejny kod z nazwy, np. `NAR-001`. Pusta lista sprzętu i klientów podpowiada pierwszy krok.
- Gdy klient wpłacił online tylko kaucję, strona wydań pokazuje, ile dopłaca, i pozwala od razu przyjąć zapłatę. Wcześniej był tam nieaktywny przycisk z technicznym opisem.
- Ankieta po zwrocie startuje bez zaznaczonych ocen. Wcześniej samo kliknięcie „Wystaw opinię” zapisywało 8/10.
- Okno opinii w „Moich wypożyczeniach” mieści się na telefonie i ma jeden tytuł.
- Okno „Dodaj produkt” mieści się na wąskim telefonie.
- Kwoty w polach panelu mają wszędzie przecinek. Okno zwrotu zamyka się od razu i nie czeka na wysłanie maila.
- SMS z podziękowaniem po zwrocie, który można było włączyć w ustawieniach, jest teraz naprawdę wysyłany.
- Gdy serwer zatrzyma się tuż po zapłacie albo poczta chwilowo nie działa, umowa i maile o rezerwacji wychodzą same przy następnym sprawdzeniu.
- Rezerwacji z wpłaconym depozytem nie da się usunąć bez oddania pieniędzy. Panel prosi, żeby najpierw ją anulować.
- Karta „Przygotuj wypożyczalnię” na pulpicie pokazuje właścicielowi, czego brakuje, żeby zacząć przyjmować rezerwacje. Można ją ukryć.

### Widoczność w Google i asystentach AI

- Każda wypożyczalnia ma swoją stronę z cennikiem, towarami, godzinami, opiniami i dojazdem, np. `/wypozyczalnie/nazwa-miasto-klucz`. Lista jest pod `/wypozyczalnie`, a każdy towar ma własny adres. Strony działają też bez JavaScriptu, więc czytają je wyszukiwarki i asystenci AI.
- O pokazywaniu sklepu w wyszukiwarkach decyduje właściciel na nowej stronie „Widoczność”. Widzi tam, czego brakuje w ofercie, jak może wyglądać wynik w Google i skąd przychodzą klienci, także z ChatGPT, Perplexity i Gemini.
- ChatGPT, Claude i inni asystenci mogą szukać w ofercie przez publiczny serwer MCP pod [`/mcp`](doc/API_DOCUMENTATION.md#6-serwer-mcp-dla-asystentów-ai-endpointsassistantscs-assistanttoolscs): sprzęt wolny w podanym terminie, towary, wypożyczalnie i ceny. Serwer tylko czyta i zna wyłącznie sklepy z włączoną widocznością. Rezerwuje i płaci człowiek na stronie.
- „Napisz teksty reklam” przygotowuje z oferty gotowe reklamy do ChatGPT i Google Ads, w dozwolonej długości i bez zmyślonych cen. Wejścia z reklam są policzone osobno.
- „Napisz z AI” przygotowuje brakujące opisy sprzętu z nazwy, kategorii i producenta. Opis z liczbą, której nie ma w danych sklepu, jest odrzucany. Zapis czeka na zgodę albo dzieje się od razu, zależnie od ustawień asystenta, i można go cofnąć.
- Strony mają opis, obrazek do podglądu linku i dane schema.org, a zmiany oferty trafiają do Binga przez IndexNow (po ustawieniu `Search:IndexNowKey`).

### Prywatność

- Sklep, który sprzedał komuś tylko towar, widzi jego kontakt i dane do faktury. Numeru dokumentu, notatek i etykiet z innych sklepów już nie.
- Notatki klienta, z którego korzysta kilka wypożyczalni, nie zmieni ani nie pokaże asystent AI.
- Adres dostawy znika z przeglądarki po zapłacie i po wylogowaniu.

### Poprawki

- Opłacony sprzęt znika z koszyka także wtedy, gdy klient zamknie stronę tuż po zapłacie.
- Strony wczytują się szybciej, bo czcionki i zdjęcie na stronie głównej są lżejsze.
- Karta sprzętu i „Do koszyka” zaczynają od najbliższego terminu, w którym sklep naprawdę wyda i przyjmie sprzęt. Wcześniej przy zamkniętej niedzieli klient od razu widział „Niedostępny”.
- Kasa i „Moje wynajmy” pokazują tę samą nazwę wypożyczalni co katalog.
- Da się zapisać godziny otwarcia. Wcześniej zapis kończył się błędem. Godziny 8–20, których nikt nie ustawił, nie są już podawane klientom jako prawdziwe.
- Okna z cenami i ilościami nie zapisują, dopóki któraś liczba jest nieczytelna. `1.200` wymaga doprecyzowania, czy chodzi o 1200, czy o 1,20.
- Gdy KSeF odrzuci fakturę, widać powód.
- Kilka rezerwacji tego samego sprzętu w jednej chwili rzadziej kończy się błędem.
- Faktura za sam towar ma PDF, plik dla KSeF i miejsce w rejestrze, także gdy klient niczego nie wypożyczał. Bez NIP-u i adresu firmy faktura nie powstaje, a aplikacja mówi, co uzupełnić.
- Cena wpisana z kropką, np. `15.50`, to 15,50 zł. Nieczytelna liczba zostaje w polu z komunikatem i nie zmienia się już w zero.
- Dwie otwarte karty tego samego towaru lub sprzętu nie cofają sobie nawzajem zmian.
- Wyszukiwarki w panelu i w katalogu znajdują „rękawice” także po wpisaniu „rekawice”. Wyszukiwarka w nagłówku zna towary i zamówienia.
- Zły adres pokazuje stronę z drogą powrotną zamiast pustego ekranu.
- Przy zakupie towaru adres dostawy przetrwa odświeżenie strony, a po błędzie kursor trafia do pierwszego pola do poprawy. Koszyk z brakującym towarem nie prowadzi do płatności.
- Na telefonie liczby w raportach nie nachodzą na nagłówki.

### Asystent

- Zapis proponowany w czacie zatwierdza się przyciskiem. Wcześniej asystent potrafił w kółko prosić o potwierdzenie i niczego nie zapisać.
- Zmianę notatki klienta lub towaru można cofnąć jednym kliknięciem przez 30 dni. Cofnięcie nie nadpisuje późniejszych ręcznych poprawek ani sprzedaży.
- „Dodaj z pliku” czyta zdjęcie, fakturę z hurtowni albo cennik (PDF, Excel, Word, CSV) i dyktowaną listę. Cena zakupu nigdy nie staje się ceną sprzedaży.
- „Dodaj z pliku” przyjmuje też fakturę w XML z KSeF. Zeskanowaną fakturę z dopisaną stopką, np. z portalu hurtowni, asystent czyta jak zdjęcie. Wcześniej widział tylko stopkę.
- Po odczytaniu faktury z hurtowni właściciel wpisuje jeden narzut, a okno wylicza ceny dla klienta wszystkich nowych towarów.
- Pomyłki obcych programów w publicznym serwerze MCP i znak NUL w adresie dostają czytelną odmowę. Nie trafiają już do dziennika awarii.
- Strona główna mówi wyszukiwarkom, że RentSpot to program dla wypożyczalni. Wcześniej tytuł opisywał tylko wynajem.
- Telefon dostaje swój układ od pierwszego obrazu. Wcześniej katalog, karta sprzętu, koszyk i zamówienie pokazywały najpierw wersję na komputer i przeskakiwały po uruchomieniu strony. Na wolnym łączu główne zdjęcie w katalogu pojawia się po ok. 3 s zamiast 10 s.
- Czat zna stan towarów i zamówienia, a także najczęściej wypożyczany sprzęt. Kilka zmian z jednej prośby zapisuje się jednym przyciskiem, a otwarta strona „Towary” od razu je pokazuje.
- Koszt rozmowy głosowej wlicza się do limitu wypożyczalni. Po jego wyczerpaniu rozmowa się kończy, a asystent podaje powód. Wcześniej limit jej nie obejmował.
- Na pytanie „czy jutro od 9 do 13 mam wolne narty?” asystent podaje sztuki wolne przez cały ten czas i cenę. Wcześniej znał tylko stan z tej chwili.
- Zapytany o Google, ChatGPT lub reklamę asystent sprawdza stronę tego sklepu: mówi, czy jest widoczna, czego brakuje, skąd przychodzą klienci i gdzie to zmienić.
- Zalogowany właściciel, który sam nic nie wypożyczył, widzi na stronach „Moje dane” i „Moje wynajmy” pustą historię zamiast prośby o ponowne logowanie.
- Szybkie wyjście ze strony z towarami nie zrywa już połączenia.
- Pasek „Przeglądasz aplikację klienta jako właściciel” jest czytelny w ciemnym motywie.
- Strona z opiniami nie pokazuje oceny „0,0”, dopóki nikt nie wystawił opinii.
- Gdy konfiguracja KSeF się nie zapisze, właściciel widzi zrozumiały komunikat zamiast technicznego błędu.
- Okno asystenta mieści się pod górnym paskiem także na telefonie i niskim ekranie.
- W „Ustawieniach asystenta” właściciel widzi, na co poszły środki (np. „Rozmowa na czacie”), zamiast technicznych nazw modeli.
- W rozmowie głosowej widać, co powiedziały obie strony, i można zatwierdzić zmianę słowami. Wcześniej w oknie czatu nie pojawiał się żaden tekst.

### Wygląd

- Strony „Towary” i „Zamówienia” mają karty ze zdjęciem, stanem i następnym krokiem. „Moje zakupy” pokazują status kolorem, a starsze zakupy są zwinięte.
- Panel używa jednej czcionki. Wcześniej część napisów była w Arialu albo Segoe UI.
- Przycisk asystenta nie zasłania już działań w ostatnim wierszu listy, np. na stronach „Wynajmy” i „Klienci”.
- „Do kupienia” pojawia się w menu klienta dopiero wtedy, gdy któraś wypożyczalnia coś sprzedaje.
- Pola z treścią przypomnień w „Ustawieniach firmy” mają jasne nazwy. Gdy ktoś wpisze tam sam adres e-mail, klient dostaje gotowy tekst, a nie ten adres.
- W tekstowej wersji maili kwoty są oddzielone od nazw. Wcześniej „× 1” i „19,90 zł” zlewały się w „119,90 zł”.

### Dokumenty PDF i zdjęcia

- Umowy, faktury i arkusze etykiet składa biblioteka [Druk](https://github.com/DamianTarnowski/druk) zamiast QuestPDF. Treść się nie zmieniła. Pliki są w formacie archiwalnym PDF/A-2b i zajmują kilka razy mniej miejsca.
- Umowa pokazuje także logo wgrane jako WebP, a nazwiska zapisane cyrylicą lub greką drukują się w całości.
- Kod kreskowy zajmuje całą szerokość etykiety, więc ma grubsze kreski i łatwiej go odczytać skanerem. Podgląd na ekranie też rysuje Druk, więc aplikacja nie potrzebuje już BarcodeLib ani SkiaSharp.
- Zdjęcia produktów i loga przetwarza biblioteka Kadr zamiast SkiaSharp. Zdjęcie z telefonu trafia do katalogu obrócone we właściwą stronę i bez metadanych, a małego zdjęcia aplikacja nie powiększa.
- Gdy pionowe zdjęcie z telefonu jest za duże, komunikat podaje wymiary tak, jak je widać. Wcześniej zamieniał szerokość z wysokością.
- Zdjęcie z iPhone’a w formacie HEIC z nazwą zmienioną na .jpg dostaje radę, jakie formaty działają. Wcześniej aplikacja pisała, że plik jest uszkodzony.

### Katalog i konto klienta

- Wyszukiwarka na stronie głównej i nowe ilustracje prowadzą do ofert sprzętu. [Galeria](docs/SHOWCASE.md) zawiera aktualne widoki na telefonie i komputerze.
- Katalog pokazuje wolne sztuki i cenę sezonową dla wybranego terminu. Można uporządkować oferty według kwoty za cały wynajem lub stawki dziennej. Link zachowuje filtry, sortowanie, termin i numer strony.
- Gdy zabraknie sprzętu, klient może [sprawdzić najbliższy termin](docs/SHOWCASE.md#następny-wolny-termin) w tych samych godzinach w ciągu kolejnych 14 dni. Wycena uwzględnia kalendarz i stawki na nowy dzień.
- Karta produktu pokazuje do czterech dostępnych ofert na ten sam termin. Koszyk pobiera dane o stanie i punkcie odbioru jednym wywołaniem dla maksymalnie 50 produktów.
- Karta sprzętu porównuje dostępne taryfy na te same godziny i podaje kwotę oszczędności. Zmiana taryfy zależy od klienta.
- Katalog odświeża stan po szybkim dodaniu sprzętu, zmianie w drugiej karcie i wygaśnięciu blokady. Na telefonie widać oferty i ceny już w pierwszym widoku HTML.
- Zmiana taryfy w koszyku zachowuje godziny odbioru i zwrotu. Przy niepełnej godzinie klient widzi czas wynajmu oraz liczbę godzin do zapłaty. Gdy termin jest dłuższy niż 24 godziny, dotychczasowa rezerwacja pozostaje bez zmian.
- Koszyk synchronizuje zmiany między kartami. Otwarcie wcześniejszego potwierdzenia nie usuwa nowszych rezerwacji. Odświeżenie szczegółów opłaconego zamówienia nie ponawia płatności.
- Historia grupuje rezerwacje z różnych punktów, zachowuje stronę i filtry oraz pokazuje najbliższe terminy. Karta odbioru zawiera kod, adres, godziny i [plik kalendarza](docs/SHOWCASE.md#karta-odbioru).
- W profilu można zapisać domyślną firmę i zamówić sprzęt prywatnie. [Dane nabywcy dla zamówienia](doc/API_DOCUMENTATION.md#dane-do-faktury-dla-jednego-zamówienia) pozostają niezależne od późniejszych poprawek. Przy równoczesnej edycji profilu aplikacja chroni nowsze dane przed nadpisaniem.
- Menu klienta współdzieli dane profilu między wersją mobilną i komputerową. Zamknięcie strony podczas ładowania koszyka kończy obsługę zdarzeń.

### Praca przy ladzie

- Pulpit pokazuje dzisiejsze wydania i zwroty, stan dostępny teraz i rozliczenia. Linki prowadzą do odpowiednich rezerwacji oraz kwot składających się na wpływy.
- Szczegóły dnia pokazują również sprzęt wypożyczony wcześniej. W szczegółach widać wydania, zwroty, umowy i należności. Link do płatności prowadzi do rozliczenia konkretnego wynajmu.
- Lista wynajmów pobiera kontakty i nazwy sprzętu dla widocznej strony. W formularzu można wyszukać klienta po telefonie, a produkty po nazwie, kategorii i kodzie magazynowym.
- Formularz obsługuje ceny godzinowe, zachowuje uzgodnioną kwotę i rozpoznaje równoczesną edycję wynajmu. Wydanie sprzętu uwzględnia spóźnione zwroty i wcześniejsze odbiory.
- Wydania, zwroty i historia mają wspólną wyszukiwarkę. Historia uwzględnia ostatnią czynność, także dla umów zawartych wcześniej. W szczegółach wynajmu widać kolejne etapy, dokumenty i saldo po rozliczeniu szkody.
- Pracownik może przeszukiwać pełną historię klientów, sprzętu, wynajmów, umów i płatności. Eksport CSV obejmuje wszystkie wyniki wybranego filtra.
- Kalendarz pokazuje siedem dni w tygodniu i otwiera szczegóły wskazanej daty. Na małym ekranie można odczytać pełne daty, kody voucherów i kwotę wynajmu.
- Właściciel widzi aktywny tryb zapisu asystenta i limity z dokładnością do czterech miejsc po przecinku. [Ekran ustawień](docs/sportrental-instrukcja-wypozyczalnia.md#asystent) pozwala cofnąć ostatni zapis i rozpoznaje zmiany w innym oknie.

### Płatności, kaucje i faktury

- Panel, koszyk i finalizacja płatności korzystają ze wspólnej reguły jednoczesnego zajęcia sprzętu. Zmiana liczby sztuk lub terminu nie zwalnia poprzedniej rezerwacji przed jej potwierdzeniem.
- Przerwa w połączeniu zachowuje kody rabatowe i vouchery. Klient widzi ponownie wycenę po zmianie ceny.
- [Migracja blokad](doc/adr/0006-availability-and-checkout.md) wiąże aktywne rezerwacje z rozpoczętymi płatnościami. Zmianę koszyka można ponowić po utracie odpowiedzi.
- [Zwrot kaucji i zwrot opłaty](doc/adr/0008-zwroty.md) mają osobne przyciski. Wpłata do zwrotu pomija część pokrytą voucherem. Migracja `ReserveRentalRefund` pozwala wznowić rozpoczęte rozliczenie po utracie odpowiedzi operatora.
- Po przyjęciu sprzętu pracownik może zapisać [dopłatę za szkodę](docs/sportrental-instrukcja-wypozyczalnia.md#szkoda-większa-niż-kaucja) i cofnąć pomyłkę. Migracja `RecordDamageSettlements` zachowuje rozliczenie niezależnie od ceny wynajmu.
- [Nowa faktura zachowuje nazwy sprzętu i okres wynajmu](doc/adr/0004-immutable-vat-snapshots-and-ksef-fa3-xsd.md) po późniejszej edycji. Migracja `FreezeInvoiceRental` pozostawia starsze dokumenty bez zmian. Wiersze FA(3) uwzględniają zaokrąglenia przy wysokich rabatach.

### Uruchamianie i wydajność

- [Profil `katalog`](docs/QUICKSTART.md#pierwsza-wycena) pozwala po sklonowaniu repozytorium porównać oferty, zablokować ostatnią sztukę i sprawdzić koszyk bez konta właściciela ani konfiguracji płatności.
- Biblioteki mapy, kadrowania zdjęć i skanowania są ładowane na żądanie. Skaner zatrzymuje poprzedni strumień przed otwarciem kolejnego widoku.
- [Kontekst bazy bez wybranej wypożyczalni](doc/adr/0002-multi-tenancy-query-filters-and-require-tenant.md) odrzuca odczyt oraz masową zmianę danych. Wcześniej zwracał dane wszystkich punktów. Kod obejmujący całą platformę musi to jawnie zadeklarować.
- Testy korzystają z AwesomeAssertions na licencji Apache-2.0 zamiast FluentAssertions.
- Odświeżono pliki blokady NuGet, ustalono wersję SDK i włączono równoległe zestawy Kombajnu na osobnych bazach. Testcontainers wymaga jawnego wyboru.

## [2.0.0] - 2026-11 — Unified .NET 11 Architecture, KSeF 2.0 Live Integration, Ziarno AI & 1,040-Test Gate

### Highlights
- **Unified `.NET 11` Blazor Web App & Hydration Optimization** — replaced the multi-service setup with a single, cohesive `SportRental.Admin` host serving **Static SSR** (`/`, `/home`, `/terms`, `/privacy`, `/Account/*`), **`InteractiveAuto`** customer marketplace (`SportRental.Client` with declarative `.NET 11` `[PersistentState(AllowUpdates = false)]`, `PersistentComponentState` & `ServerClientHttpHandler`), **`InteractiveServer`** partner operations (`/dashboard`, `/admin/*` with declarative `[PersistentState]` on Dashboard/Products/Payments and parallel `Task.WhenAll` DB queries), SignalR hubs, REST APIs, native **`.NET 11` Zstandard (`zstd`)** response compression (with BREACH exclusion) + request decompression, `System.Threading.Lock`, Azure-hardened Npgsql TCP `KeepAlive=30` / `ConnectionIdleLifetime=180`, consolidated `DashboardMetricsService.GetTodayTimelineAsync` (3 → 1 SQL), `0` EF Core `Query[10103]` runtime warnings, and `-26.8%` SQL commands across the full 102-test E2E suite.
- **MudBlazor `9.14.0` + RentSpot Design System v2** — upgraded across Admin, Client, and Shared with `CodeBeam.MudBlazor.Extensions 9.14.0`, `Heron.MudCalendar 4.1.0`, `MudBlazor.Translations 3.7.0`, and self-hosted `MaterialSymbols` / `Outfit` / `IBM Plex Mono` fonts (zero external CDN requests, WCAG 2.1 AA Light & Dark modes, `320px` mobile reflow).
- **Fail-Closed Multi-Tenancy & PostgreSQL 17 Concurrency** — `100%` `HasQueryFilter` coverage across all `29` tenant-scoped and child entities (`0` EF Core `10622` warnings), `RequireTenant` guard, fail-closed `KeyVault` & `DataProtection` startup in `Production`/`Staging`, dedicated non-pooled PostgreSQL advisory locks (`PostgresAdvisoryJobLock`), `Serializable` isolation with `SELECT ... FOR UPDATE` and `PostgresSerializationRetry` (`40001`/`40P01`), and external HTTP calls strictly outside DB locks.
- **Polish Payments, Stripe Connect Express & Full KSeF 2.0 (`v2.10.0`)** — Stripe Checkout Sessions supporting **`card`, `BLIK`, and `Przelewy24`** in `PLN`, forward-compatible `2025-09-30.clover` HMAC webhook verification + async Przelewy24 settlement, optional per-tenant **Stripe Connect Express** destination charges (`TransferData` + `ApplicationFeeAmount` + `ReverseTransfer` on refunds), atomic `INSERT ... ON CONFLICT DO UPDATE RETURNING` VAT invoice numbering, immutable **seller and buyer snapshots** (`Seller*` + `Buyer*`), direct **KSeF 2.0 API (`v2.10.0`)** integration (RSA-OAEP-SHA256 + AES-256-CBC, per-tenant encrypted token `enc:v1:...`, interactive online sessions, background polling + UPO self-healing, private UPO XML archive, live-verified on MF sandbox `api-test.ksef.mf.gov.pl/v2`), **KSeF FA(3)** XML + UTF-8 BOM CSV accounting export, and unified `DashboardMetricsService` / `Payments.razor` accounting KPIs.
- **Production AI (`Ziarno 0.1.0-eduedu.55`)** — contextual copilot (`GPT-6.1 Sol`) + WebRTC Realtime Voice (`GPT-6 Luna`), `ExtractAsync<T>` structured catalog extraction, 21 tools under `Toolbox` (`[ZiarnoTool]`, `UntrustedData`, `IInjectionGuard`), `<ZiarnoPageContext>` across all 22 partner views, configurable `AiWriteMode.Suggest` vs `AutoExecute` with SHA-256 payload confirmation, and multi-instance PostgreSQL USD cost ledger & daily/monthly budgets (`Europe/Warsaw`).
- **Signed iCal (`.ics`), Custom-Domain Readiness & OWASP ASVS L2 Hardening** — revocable RFC 5545 iCal feeds, unified `ClientAppUrlResolver` (`App:PublicBaseUrl`, `App:AllowedPublicHosts`, `App:CanonicalHost` `301`), authoritative single `Content-Security-Policy` header, `__Host-sr_access_token` cookies, Markdig AST XSS sanitizer, SkiaSharp bitmap re-encoding, Code 128 barcode label sheets, transactional GDPR export/anonymization, official Ministry of Finance KSeF FA(3) XSD validation, `ProductionReadinessAudit` + `/health/ready`, and **`1,040` automated gate tests** (`798` Admin/PostgreSQL 17 + `140` Client bUnit + `102` Playwright E2E + `@axe-core/playwright` WCAG 2.1 AA).

---

## [1.2.0] - 2025-12 — Mobile-First Marketplace, Hourly Rentals & Interactive Leaflet Map
- Added hourly rental pricing (`RentalType.Hourly`, `HourlyPrice`, `HoursRented`) alongside daily and seasonal pricing rules (`PriceRules`).
- Added interactive self-hosted Leaflet rental map (`/map`) with city and voivodeship filtering.
- Introduced responsive mobile-first layouts across public storefront and partner dialogs.

---

## [1.0.0] - 2025-06 — Initial Multi-Tenant SaaS Release
- Multi-tenant catalog, customer CRM, reservation holds, QuestPDF rental contracts, MailKit SMTP & SMSAPI.pl notifications, and Azure Key Vault + Azure Blob Storage integration.
