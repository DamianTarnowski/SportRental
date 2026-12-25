# SportRental (`RentSpot`) — Inżynieryjne Studium Przypadku (`.NET 11` Multi-Tenant SaaS)

> **Autor i główny architekt:** [**Damian Tarnowski**](https://github.com/DamianTarnowski)  
> **Kategoria:** Wielotenantowa platforma SaaS B2B2C + ogólnopolski marketplace wypożyczalni sprzętu sportowego  
> **Stos produkcyjny:** `.NET 11` · Zunifikowany Blazor Web App (`Static SSR` + `InteractiveAuto` + `InteractiveServer`) · EF Core `10.0.16` · PostgreSQL `17` (`Serializable`) · `MudBlazor 9.14` · Stripe Connect / BLIK / Przelewy24 · QuestPDF + **KSeF FA(3)** · **Ziarno AI** · Bramka jakości **Kombajn**

<div align="center">
  <img src="docs/screenshots/01-hero-marketplace-light.png" alt="RentSpot — Marketplace i platforma SaaS dla wypożyczalni" width="100%" />
</div>

---

## 1. Podsumowanie wykonawcze i zweryfikowane metryki projektu

**SportRental (`RentSpot`)** rozwiązuje realny problem operacyjny polskich wypożyczalni sprzętu zimowego, wodnego i rowerowego: rozproszenie pomiędzy papierowymi zeszytami, arkuszami kalkulacyjnymi, ręcznym rozliczaniem kaucji i brakiem wspólnego kanału rezerwacji online z natychmiastową kontrolą stanów magazynowych.

Platforma łączy w **jednym procesie wdrożeniowym Linux (`SportRental.dll`)** dwa światy:
1. **Ogólnopolski marketplace konsumencki (`Static SSR` + `InteractiveAuto`)** z mapą geolokalizacyjną Polski, wielotenantowym koszykiem, blokadami dostępności i płatnościami online w `PLN` (`karta`, **BLIK**, **Przelewy24**).
2. **System operacyjny wypożyczalni (`InteractiveServer`)** obsługujący wydania i zwroty kodami kreskowymi **Code 128**, rozliczenia kaucji i uszkodzeń, umowy najmu PDF, faktury VAT B2B/B2C z eksportem **KSeF FA(3) XML**, podpisane kanały kalendarza **iCal (`.ics`)** oraz audytowalnego asystenta AI.

| Metryka inżynierska | Wartość zweryfikowana w repozytorium |
|---|---|
| **Struktura rozwiązania (`SportRentalHybrid.sln`)** | **6 projektów** (`Admin`, `Client`, `Infrastructure`, `Shared`, `Admin.Tests`, `Client.Tests`) |
| **Model danych PostgreSQL 17** | **30+ encji domenowych**, **51 migracji EF Core**, **38 globalnych filtrów** `HasQueryFilter` (`0` ostrzeżeń `EF10622`) |
| **Deterministyczna bramka jakości (`kombajn.toml`)** | **1 221 wymaganych przypadków** (`900` Admin/API/PostgreSQL 17 + `201` Client `bUnit 2.15.2` + `120` Playwright E2E / WCAG 2.1 AA) |
| **Standard bezpieczeństwa i dostępności** | **OWASP ASVS L2** (audyt + testy regresyjne) · **WCAG 2.1 AA** (Light & Dark, `@axe-core/playwright`, reflow `320px`) · **Lokalny hosting CSS/JS/fontów** |

---

## 2. Ewolucja architektury: od rozproszonych serwisów do zunifikowanego hosta `.NET 11`

### Dlaczego zrezygnowano z osobnych procesów API i MediaStorage?

Wczesna wersja projektu dzieliła system na osobny panel Blazor Server, osobne Web API, oddzielny frontend statyczny WebAssembly oraz mikroserwis plików z własną bazą metadanych. W praktyce produkcyjnej generowało to:
- narzut zapytań preflight `CORS` oraz złożoną synchronizację ciasteczek uwierzytelniających i tokenów JWT pomiędzy domenami,
- podwójny zimny start instancji chmurowych oraz ryzyko rozjazdu wersji kontraktów podczas wdrożeń,
- zbędną serializację sieciową podczas renderowania po stronie serwera.

W docelowej architekturze **`.NET 11`** całość została skonsolidowana w natywny **Blazor Web App (`SportRental.Admin`)**:

```mermaid
flowchart TB
    subgraph Client["Przeglądarka (Desktop 1440px / Mobile 390px / Reflow 320px)"]
        SSR["Static SSR<br/>(/, /home, /terms, /privacy, /Account/*)"]
        Auto["InteractiveAuto<br/>(SportRental.Client — Katalog, Mapa, Koszyk, Checkout)"]
        Admin["InteractiveServer<br/>(/dashboard, /admin/* — Panel Wypożyczalni)"]
    end

    subgraph Host["Pojedynczy proces Linux: SportRental.Admin (.NET 11)"]
        ServerHandler["ServerClientHttpHandler<br/>(Zero-hop DI parity w fazie SSR/Server)"]
        API["Minimal APIs (/api/*)<br/>ProblemDetails + RateLimiter (api/auth/session/ai)"]
        Core["RentalLifecycleService + InvoiceService<br/>KsefInvoiceExportService + IcalCalendarFeedService"]
        Ziarno["Ziarno AI 0.1.0-eduedu.55<br/>21 narzędzi + tool_data Fencing + PostgresLlmBudget"]
        SignalR["RentalNotificationHub (/hubs/rentals)<br/>Weryfikacja tenant-id na połączeniu"]
    end

    subgraph Infra["Warstwa danych i usług zaufanych"]
        PG[("PostgreSQL 17<br/>public + ziarno_usage")]
        Storage["Azure Blob Storage / AppData<br/>SkiaSharp w400/w800/w1280 + _private PDF"]
        KV["Azure Key Vault<br/>DefaultAzureCredential (Managed Identity)"]
        Stripe["Stripe Checkout & Connect<br/>(Card, BLIK, Przelewy24)"]
    end

    SSR --> Host
    Auto -->|"SSR/Server in-memory, WASM /api/*"| ServerHandler
    ServerHandler --> API
    Admin <--> SignalR
    API --> Core
    Host --> Ziarno
    Core --> PG
    Core --> Storage
    Host --> KV
    Core -->|"Wyłącznie poza transakcją DB"| Stripe
```

**Kluczowy zysk inżynierski:** komponenty `SportRental.Client` deklarują `@rendermode InteractiveAuto`. Podczas pierwszej wizyty użytkownik otrzymuje natychmiastowy HTML z serwera (`ServerClientHttpHandler` obsługuje żądania w pamięci procesu z pełnym kontekstem autoryzacji), a po pobraniu pakietu `.wasm` w tle kolejne nawigacje przechodzą płynnie na WebAssembly w przeglądarce (`BrowserCredentialsHandler` z `credentials: include`).

---

## 3. Sześć głębokich problemów inżynierskich i ich rozwiązania w kodzie

### 3.1. Wielodostępność *Fail-Closed* (`ApplicationDbContext.RequireTenant`)

W systemach SaaS ze współdzieloną bazą danych najgroźniejszym błędem jest pominięcie filtra `WHERE TenantId = ...` w nowym zapytaniu raportowym lub tle. Zamiast polegać na dyscyplinie programisty przy każdym `Where(...)`, kontekst `ApplicationDbContext` wymusza tryb **fail-closed**:

```csharp
// SportRental.Infrastructure/ApplicationDbContext.cs
public ApplicationDbContext RequireTenant(Guid? tenantId)
{
    if (!tenantId.HasValue || tenantId.Value == Guid.Empty)
    {
        throw new UnauthorizedAccessException(
            "Wymagany aktywny kontekst wypożyczalni (TenantId).");
    }

    _tenantId = tenantId.Value;
    return this;
}
```

- `ApplicationDbContext` definiuje **`38` globalnych filtrów `HasQueryFilter`** (`TenantId == null || x.TenantId == TenantId`) obejmujących encje wypożyczalni oraz encje podrzędne (`RentalItem`, `BusinessHoursDay`, `RentalItemReview`, `MarketplaceOrder` itd. — `0` ostrzeżeń `EF10622`).
- Wszystkie serwisy i widoki panelu partnera wywołują `db.RequireTenant(tenantId)`, co przy pustym identyfikatorze kończy się natychmiastowym wyjątkiem `UnauthorizedAccessException`, zanim jakiekolwiek zapytanie SQL dotrze do PostgreSQL.
- Konteksty nieprzypisane do konkretnego najemcy (`TenantId == null` / `EnableSystemCrossTenantAccess()`) obsługują przekrojowe zapytania publicznego marketplace'u (`/api/products`, `/api/tenants/locations`, `/sitemap.xml`), odfiltrowując wypożyczalnie demonstracyjne (`!t.IsDemo`).

---

### 3.2. Eliminacja overbookingu bez blokowania puli połączeń na wywołaniach Stripe

W szczycie sezonu letniego (np. słoneczny długi weekend na Półwyspie Helskim) kilkudziesięciu klientów może równocześnie próbować zarezerwować ostatnie 2 deski SUP lub zestaw kitesurfingowy. Poziom izolacji `Read Committed` dopuszcza w takim scenariuszu anomalię *write skew* (podwójną rezerwację), natomiast trzymanie transakcji `Serializable` otwartej podczas wywołania HTTP do API Stripe zablokowałoby pulę połączeń Npgsql przy każdym spowolnieniu sieci.

Rozwiązaniem jest dwuwarstwowy wzorzec **`PostgresSerializationRetry` + separacja I/O zewnętrznego**:

```csharp
// SportRental.Infrastructure/Data/PostgresSerializationRetry.cs
tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
var (result, shouldCommit) = await operation(db, isPostgres, cancellationToken);
if (shouldCommit)
    await tx.CommitAsync(cancellationToken);
// ...
catch (Exception ex) when (attempt < maxAttempts && IsTransientSerializationConflict(ex))
{
    // Automatyczne ponowienie na świeżym DbContext dla SQLSTATE 40001 (serialization_failure)
    // oraz 40P01 (deadlock_detected) z wykładniczym backoffem i losowym jitterem 5–25 ms.
}
```

1. Katalog sprawdza godziny pracy i największą liczbę sztuk zajętych jednocześnie. Rezerwacje stykające się końcem i początkiem dzielą tę samą pulę sprzętu. Cena dzienna uwzględnia sezon.
2. `POST /api/holds` zakłada blokadę. `POST /api/holds/rebook` zamienia blokady danego punktu w jednej transakcji. Odmowa pozostawia wcześniejszy termin i ilości. Po utracie odpowiedzi klient ponawia zmianę z tym samym identyfikatorem operacji.
3. `POST /api/checkout/create-session` sprawdza warunki, wycenę i właściciela blokad. [CheckoutReservations](SportRental.Admin/Payments/CheckoutReservations.cs) przypisuje te blokady do sesji w transakcji `Serializable`. Dopiero po zatwierdzeniu zapisu następuje wywołanie Stripe.
4. [CheckoutFinalizationService](SportRental.Admin/Payments/CheckoutFinalizationService.cs) sprawdza stan przy rozliczeniu zamówienia, również gdy potwierdzenie płatności przychodzi później. [ADR-0006](doc/adr/0006-availability-and-checkout.md) opisuje rozstrzygnięcie wyścigu z edycją koszyka.

| Katalog Marketplace (Tryb Jasny) | Katalog Marketplace (Tryb Ciemny) |
| :---: | :---: |
| <img src="docs/screenshots/02-catalog-marketplace-light.png" alt="Katalog sprzętu w trybie jasnym" width="100%" /> | <img src="docs/screenshots/03-catalog-marketplace-dark.png" alt="Katalog sprzętu w trybie ciemnym" width="100%" /> |

---

#### Ile kosztuje wycena sezonowa

[PriceCalculator.QuoteDaily](SportRental.Admin/Services/PriceCalculator.cs) wyznacza granice obowiązywania stawek. Gdy w środku tygodnia stawka się nie zmienia, kalkulator mnoży ją przez długość odcinka. [Test porównawczy](SportRental.Admin.Tests/Services/SeasonalQuoteTests.cs) sprawdza wyniki względem sumy wyliczonej dzień po dniu.

| Dni | Reguły | Czas dzień po dniu | Czas odcinkami | Pamięć dzień po dniu | Pamięć odcinkami |
| ---: | ---: | ---: | ---: | ---: | ---: |
| 7 | 3 | 3,37 µs | 1,25 µs | 3 864 B | 704 B |
| 30 | 8 | 14,59 µs | 2,18 µs | 16 560 B | 1 016 B |
| 365 | 24 | 224,16 µs | 6,59 µs | 201 480 B | 2 040 B |

W przykładzie miesięcznym obliczenie trwało **6,7 razy krócej** i wymagało o **94% mniej pamięci**. W tabeli podano mediany z siedmiu serii na tej samej maszynie w .NET 11, w konfiguracji Release. Porównanie dotyczy jednej pozycji i niezależnej implementacji referencyjnej. Czasy zapytań do bazy, sieci i renderowania są poza zakresem pomiaru.

[Jak powtórzyć pomiar](doc/TESTING_GUIDE.md#pomiar-kosztu-wyceny-sezonowej)

---

### 3.3. Polskie finanse, niezmienny snapshot VAT i eksport KSeF FA(3) XML (`1-0E`)

System księgowy dla polskiego rynku musi spełniać wymogi art. 106e ustawy o podatku od towarów i usług oraz schemy Ministerstwa Finansów **KSeF FA(3)** (`http://crd.gov.pl/wzor/2025/06/25/13775/`, `wersjaSchemy="1-0E"`):

- **Atomowa numeracja bez luk i duplikatów:** `InvoiceService` nadaje numery `FV/{RRRR}/{NNNN}` wewnątrz transakcji chronionej blokadą `pg_advisory_xact_lock` oraz instrukcją `INSERT INTO "InvoiceCounters" ... ON CONFLICT ("TenantId", "Year") DO UPDATE SET "LastNumber" = ... RETURNING "LastNumber"`, wspieraną unikalnym indeksem `(TenantId, RentalId)` i odmową biznesową `invoice.create.cancelled_rental` (`409 Conflict`).
- **Zamrożenie danych nabywcy (Immutable Buyer Snapshot):** w momencie wystawienia faktury pola `BuyerFullName`, `BuyerCompanyName`, `BuyerNip`, `BuyerAddress`, `BuyerEmail` i `BuyerPhoneNumber` są kopiowane bezpośrednio do rekordu `Invoice`. Późniejsza zmiana adresu lub firmy klienta w kartotece CRM nie zmienia historycznie wystawionych faktur PDF ani plików XML.
- **Walidacja sumy kontrolnej NIP i oficjalna walidacja XSD FA(3):** `KsefInvoiceExportService` weryfikuje 10-cyfrowy NIP sprzedawcy i nabywcy wagami `6-5-7-2-3-4-5-6-7 mod 11` (`PolishNipValidator`), generując sekcję `<Podmiot2>` z `<NIP>` dla transakcji B2B lub `<BrakID>1</BrakID>` dla konsumentów B2C. Wygenerowany XML jest **automatycznie walidowany w testach xUnit (`XmlSchemaSet`) względem oficjalnych plików `.xsd` Ministerstwa Finansów (`FA(3) 1-0E`)**, a rejestr sprzedaży CSV (UTF-8 z BOM) jest zabezpieczony przed *CSV Formula Injection* (`=`, `+`, `-`, `@`).

<div align="center">
  <img src="docs/screenshots/08-invoices-ksef-fa3-light.png" alt="Rozliczenia płatności, kaucji, faktur VAT PDF i KSeF FA(3) XML" width="100%" />
</div>

---

### 3.4. Hardening bezpieczeństwa OWASP ASVS L2: eliminacja antywzorców IDOR i quishingu

Podczas audytu bezpieczeństwa zgodnie z **OWASP ASVS 4.0.3 Level 2** wyeliminowano klasyczne skróty spotykane w projektach MVP:

| Obszar zagrożenia | Niebezpieczny antywzorzec z wczesnego prototypu | Rozwiązanie produkcyjne w SportRental (`.NET 11`) |
|---|---|---|
| **Linki do umów PDF klienta** | Skrócone prefiksy GUID (`StartsWith(shortId)`) podatne na enumerację IDOR i pełny skan tabeli | **`ContractAccessLinkService`** (`IDataProtectionProvider`, cel `"RentSpot.ContractAccess.v1"`) oraz krótkotrwałe tokeny `ITimeLimitedDataProtector` (`/api/private-files/{token}`, `Cache-Control: private, no-store`) |
| **Przechowywanie plików PDF** | Wspólny katalog statyczny z obrazkami produktów | Fizyczna izolacja podkatalogu `_private` / prywatnego kontenera Blob (`GET /files/_private/*` -> `404`) oraz ścisła kanonikalizacja `Path.GetFullPath` |
| **Oznaczanie sprzętu w terenie** | Kody QR osadzające zewnętrzne adresy URL (wektor *quishingu* na naklejkach) | Całkowite wyłączenie kodów QR w UI na rzecz jednowymiarowych kodów kreskowych **Code 128** (`BarcodeGenerator` + arkusze PDF z osadzonym fontem `Outfit`) |
| **Subskrypcje kalendarza iCal** | Statyczny link z `TenantId` w query stringu bez możliwości unieważnienia | **`IcalCalendarFeedService`** wiążący kryptograficznie `(TenantId, IcalFeedVersion)` — jedno kliknięcie „Odwołaj klucz” inkrementuje wersję w DB i natychmiast unieważnia wszystkie stare URL-e `.ics` (`404`) |
| **Tokeny OAuth Google Calendar** | Jawny `RefreshToken` w kolumnie tekstowej bazy danych | Szyfrowanie at-rest przez key-ring `DataProtection` (`enc:v1:...`) oraz podpisany kryptograficznie parametr `state` powiązany z użytkownikiem i tenantem |
| **Piaskownica demonstracyjna** | Ryzyko wykorzystania `/Account/Demo` jako otwartego przekaźnika spamu SMS/e-mail | Dekoratory `DemoAwareEmailSender` i `DemoAwareSmsSender` oraz strażniki w `RentalReminderService` twardo blokujące ruch wychodzący dla `Tenant.IsDemo == true` |

| Panel Partnera (Tryb Jasny) | Panel Partnera (Tryb Ciemny) |
| :---: | :---: |
| <img src="docs/screenshots/05-partner-dashboard-light.png" alt="Dashboard właściciela wypożyczalni — tryb jasny" width="100%" /> | <img src="docs/screenshots/06-partner-dashboard-dark.png" alt="Dashboard właściciela wypożyczalni — tryb ciemny" width="100%" /> |

---

### 3.5. Produkcyjne wdrożenie AI (`Ziarno`): ochrona przed Prompt Injection, budżety USD i RODO

Integracja modeli językowych (`gpt-6.1-sol-eu` dla czatu narzędziowego i ekstrakcji wizyjnej `ExtractAsync<ProductSuggestionPayload>` oraz `gpt-6-luna-eu` dla głosu WebRTC Realtime) została zaprojektowana jak pełnoprawny podsystem finansowo-operacyjny, a nie luźny wrapper na API:

1. **Integralność łańcucha dostaw:** 12 paczek SDK `Ziarno 0.1.0-eduedu.55` w katalogu `ziarno-packages/` jest weryfikowanych kryptograficznie skrótami **SHA-256** w `nuget/pakiety.props` przed każdym uruchomieniem `restore`/`build`.
2. **Świadomość ekranu i polska fleksja:** 100% widoków panelu partnera deklaruje `<ZiarnoPageContext>` (egzekwowane testem automatycznym `PartnerAdminRoutedPages_AllExposeZiarnoPageContext`), a `Ziarno.Polish` pozwala wyszukiwać klientów po odmienionych formach nazwisk (*„rezerwacja Marka Zielińskiego”* -> *„Marek Zieliński”*).
3. **Obrona przed pośrednim Prompt Injection:** wszystkie 21 narzędzi w `Toolbox` (`3` generowane źródłowo `[ZiarnoTool]` + `18` narzędzi domenowych) izoluje zwracane dane z bazy w blokach `<tool_data>` (`UntrustedData.Instructions`), a wejścia i kontekst strony są filtrowane przez `SportRentalHeuristicInjectionGuard` z polityką `WarnAndHoldWrites` oraz logowaniem ostrzeżeń do `AuditLogs`.
4. **Potwierdzenie zapisu powiązane skrótem SHA-256 (`WriteToolService`):** w domyślnym trybie `AiWriteMode.Suggest` wywołanie narzędzia modyfikującego stan nie wykonuje zapisu — rejestruje w pamięci serwera rekord `PendingWriteProposal(RequestId, PayloadSha256)`. Dopiero drugie wywołanie po zatwierdzeniu przez operatora z identycznym skrótem parametrów wykonuje operację przez `IRentalLifecycleService`.
5. **Wieloinstancyjne budżety kosztów w PostgreSQL i RODO:** `PostgresLlmBudget` egzekwuje dzienne i miesięczne limity USD w strefie `Europe/Warsaw` (`HTTP 429` + odmowa `ai.budget.exceeded`), a usunięcie konta użytkownika lub pracownika wywołuje `AnonymizeUserAsync`, zerując dane osobowe `user_id` w `ziarno_usage` przy zachowaniu spójności księgi kosztów wypożyczalni.

<div align="center">
  <img src="docs/screenshots/09-ai-assistant-budgets-light.png" alt="Zarządzanie budżetami AI Ziarno i asystent RentSpot" width="100%" />
</div>

---

### 3.6. Deterministyczna weryfikacja (`Kombajn Gate`) i wielowarstwowa piramida testów

Projekt podlega rygorystycznej bramce jakości **`kombajn gate`** (`kombajn.toml`):

- **`1 221` wymaganych przypadków testowych:** `900` testów w `SportRental.Admin.Tests` (łączące szybkie testy jednostkowe/komponentowe oraz głębokie testy integracyjne i współbieżnościowe `40001` na prawdziwym **PostgreSQL 17** dla blokad koszyka, voucherów, kodów rabatowych, numeracji faktur, pełnego protokołu KSeF 2.0 z odzyskiem `440`, kompresji `.NET 11` Zstandard, skonsolidowanej osi dnia i spójności KPI), `201` testów komponentów `bUnit 2.15.2` oraz `120` scenariusze przeglądarkowe Playwright E2E.
- **Zero tolerancji na niestabilność:** `retries = 0`. Jakiekolwiek pominięcie testu w locie, retry, błąd w konsoli przeglądarki, nieobsłużony wyjątek serwerowy (`app_error`) lub niesparowana odmowa biznesowa kończy przebieg czerwonym werdyktem.
- **Niezależne wyrocznie weryfikacyjne:** testy E2E sprawdzają stan tabel bezpośrednio rolą PostgreSQL tylko do odczytu (`<klon>_ro`), weryfikują dostarczone wiadomości MIME (`multipart/alternative`) w lokalnym odbiorniku SMTP oraz wykonują audyty kontrastu i semantyki ARIA (`@axe-core/playwright` WCAG 2.1 AA) w trybie jasnym, ciemnym i na wąskim ekranie `320px`.

| Kalendarz `Heron.MudCalendar` + Kanał iCal (`.ics`) | Mapa Wypożyczalni i Widok Mobilny Dark (`390×844`) |
| :---: | :---: |
| <img src="docs/screenshots/07-heron-calendar-ical-light.png" alt="Kalendarz rezerwacji i kanał iCal" width="100%" /> | <img src="docs/screenshots/04-map-locations-light.png" alt="Mapa wypożyczalni w Polsce" width="100%" /> |

---

## 4. Świadome kompromisy architektoniczne (Engineering Trade-Offs)

1. **Zunifikowany monolit modularny zamiast mikroserwisów:** rezygnacja z osobnych wdrożeń API i MediaStorage eliminuje opóźnienia sieciowe na ścieżce SSR, problemy z transakcjami rozproszonymi i duplikację autoryzacji kosztem wspólnego skalowania pionowego/poziomego całego hosta Linux App Service.
2. **Współdzielony `ApplicationDbContext` dla Marketplace i Panelu Partnera:** ponieważ zapytania katalogowe (`/api/products`, `/map`) oraz tabele ASP.NET Core Identity działają przekrojowo, nowo utworzony kontekst ma domyślnie `TenantId == null`, natomiast każdy przepływ partnerski jawnie wywołuje `RequireTenant(tenantId)` (weryfikowane testami izolacji międzytenantowej).
3. **Lokalne zasoby UI vs. zewnętrzne kafelki mapy:** wszystkie arkusze CSS, skrypty JS, fonty (`Outfit`, `IBM Plex Mono`) i ikony są wbudowane w paczkę aplikacji; jedynie widok `/map` w produkcji pobiera rastrowe kafelki z OpenStreetMap (z automatycznym przełączeniem na lokalny `/images/map-tile-offline.svg` w izolowanej bramce QA).
4. **Sesje interaktywne KSeF 2.0 zamiast wsadowych:** bezpośrednia integracja API KSeF 2.0 (`v2.10.0`, RSA-OAEP-SHA256 + AES-256-CBC, atomowy claim `Submitting`, obsługa duplikatów `440`, prywatne archiwum UPO XML i polling w tle — zweryfikowana na żywo na piaskownicy MF `api-test.ksef.mf.gov.pl/v2`) obsługuje sesje interaktywne online dla faktur FA(3); ewentualne paczki wsadowe (`/sessions/batch`) pozostają prostym rozszerzeniem przy dużej skali wolumenu.

---

## 5. Podsumowanie kompetencji zademonstrowanych w projekcie

Projekt **SportRental (`RentSpot`)** dokumentuje praktyczne doświadczenie na poziomie **Staff / Principal .NET & Cloud Architect**:

- **Architektura nowoczesnego `.NET 11` i Blazor Web App:** świadoma konsolidacja `Static SSR`, `InteractiveAuto` i `InteractiveServer` z pełną parzystością DI, lokalnym hostingiem wszystkich zasobów i brakiem długu mikroserwisowego.
- **Inżynieria współbieżności i baz danych:** transakcje `Serializable` z retry `40001`/`40P01`, atomowe liczniki SQL `ON CONFLICT DO UPDATE`, izolacja wywołań sieciowych od blokad wierszy oraz wielodostępność *fail-closed*.
- **Polski FinTech i zgodność regulacyjna:** Stripe Checkout (`card`, `BLIK`, `Przelewy24`), Stripe Connect Express, niezmienne snapshoty podatkowe VAT, ustrukturyzowany eksport **KSeF FA(3) XML** oraz pełna obsługa RODO.
- **Bezpieczeństwo aplikacyjne w praktyce (OWASP ASVS L2):** zarządzanie sekretami w Azure Key Vault (`Managed Identity`), kryptograficzne tokeny `DataProtection`, nagłówki proxy `ForwardedHeaders`, warstwowe limity zapytań i automatyczne testy higieny publicznego repozytorium.
- **Produkcyjna inżynieria AI:** deterministyczne bariery bezpieczeństwa dla narzędzi LLM, ochrona `UntrustedData`, budżety kosztów w PostgreSQL i pełna obserwowalność.

---

## Kontakt i licencja

- **Autor:** [**Damian Tarnowski (`@DamianTarnowski`)**](https://github.com/DamianTarnowski)
- **Dokumentacja szczegółowa:** [`README.md`](README.md) · [`doc/adr/README.md`](doc/adr/README.md) · [`docs/SHOWCASE.md`](docs/SHOWCASE.md) · [`doc/ARCHITECTURE.md`](doc/ARCHITECTURE.md) · [`doc/API_DOCUMENTATION.md`](doc/API_DOCUMENTATION.md) · [`SECURITY.md`](SECURITY.md)
- **Licencja:** Oprogramowanie własnościowe (*Proprietary* — [`LICENSE`](LICENSE) / [`COMMERCIAL_LICENSE.md`](COMMERCIAL_LICENSE.md)), udostępnione publicznie do przeglądu architektonicznego i oceny inżynierskiej. W sprawie licencji wdrożeniowych lub współpracy zapraszam do kontaktu przez profil GitHub: [**github.com/DamianTarnowski**](https://github.com/DamianTarnowski).
