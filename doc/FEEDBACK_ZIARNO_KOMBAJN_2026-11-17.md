# Raport inżynierski (Dogfooding): Integracja `Ziarno 0.1.0-eduedu.55`, `Kombajn 0.1.0-dev.560` oraz `MudBlazor 9.14` w SportRental (RentSpot)

**Data:** 2026-11-18  
**Aplikacja:** SportRental / RentSpot (wielotenantowy SaaS `.NET 11`, Blazor Web App `Static SSR` + `InteractiveServer` + `InteractiveAuto`, MudBlazor `9.14.0` + `CodeBeam 9.14.0` + `Heron 4.1.0`, EF Core `10.0.15`, PostgreSQL `17`)  
**Testowane wersje SDK:**
- **`Ziarno`:** `0.1.0-eduedu.50` → `0.1.0-eduedu.51` → `0.1.0-eduedu.53` → `0.1.0-eduedu.54` → **`0.1.0-eduedu.55`** (`D324` / `D327` / `D329` / `D337` / `D354` — domknięty zbiór 12 paczek `.nupkg` z commita `96049e8ea92f85e6901d98d1a4b5a79fee897f4d` dostarczony skryptem `tools/dostarcz-paczki.ps1` wraz z `AUDIT-0.1.0-eduedu.55.json` i `CONSUMER-SHA256SUMS-0.1.0-eduedu.55.txt`, przypięty SHA-256 w `nuget/pakiety.props`)
- **`Kombajn`:** `0.1.0-dev.557` → **`0.1.0-dev.560.gcefe707`** (`N17.9` — `Kombajn.AspNetCore`, `Kombajn.EntityFrameworkCore`, `Kombajn.Blazor`, `Kombajn.Blazor.WebAssembly`, `Kombajn.AI`, `fixture_protocol = 2`)

---

## 1. Zakres wdrożenia produkcyjnego (100% ścieżek runtime, zero martwego kodu)

### 1.1. `Ziarno 0.1.0-eduedu.55`
1. **Wieloinstancyjny ledger i budżety kosztów w PostgreSQL (`Ziarno.Usage.PostgreSql`):**
   - `PostgresUsageSink` + `PostgresLlmBudget` w strefie `Europe/Warsaw` (`SportRentalZiarnoBudgetAndUsage.cs`), schemat `ziarno_usage` zakładany idempotentnie w `--kombajn-migrate` oraz na starcie aplikacji.
   - Konfigurowalne limity dzienne i miesięczne per wypożyczalnia (`Tenant.AiDailyBudgetUsd`, `Tenant.AiMonthlyBudgetUsd`) ładowane przez `SubjectLimits` z natychmiastową inwalidacją `InvalidateLimits(new BudgetSubject(tenantId))` po zapisie w `/admin/ai-settings` (`PUT /api/chat/tenant-budget`).
   - Polskie komunikaty `BudgetExceededDetails` (`HTTP 429` bez wycieku wewnętrznych GUID-ów płatnika) powiązane ze zgłoszeniem odmowy biznesowej `ReportRefusal("ai.budget.exceeded")` w `ChatEndpoints.cs` i `RealtimeEndpoints.cs`.
   - Pełna anonimizacja RODO (`AnonymizeUserAsync` w `PostgresUsageSink` oraz `PostgresLlmBudget`) wpięta w `DeletePersonalData.razor`, `EmployeesController.DeleteEmployee` oraz `DemoTenantCleanupService` — zeruje `user_id` i usuwa osobiste liczniki/rezerwacje, zachowując nienaruszone rozliczenia finansowe firmy (tenanta).
   - Podgląd na żywo w `AiChatSettings.razor`: wydatki dzienne/miesięczne, rozbicie per model z `ziarno_usage.llm_usage`, liczniki in-memory z `AggregateUsageSink` oraz stan wyłączników modeli `IZiarno.ModelStatuses()`.
2. **Typowana ekstrakcja strukturalna (`IZiarno.ExtractAsync<T>`):**
   - Przepisanie `ProductAiAssistant.cs` z ręcznego parsowania bloków Markdown JSON na `_ziarno.ExtractAsync<ProductSuggestionPayload>` ze źródłowo generowanym kontekstem `ProductSuggestionJsonContext` (`[JsonSerializable]`), walidacją domenową `ExtractionChecks`, automatycznym ponowieniem przy `OutputTruncated` (`MaxOutputTokensAfterTruncation = 8192`) oraz zadaniem drugiej opinii `sportrental-product-vision-luna`.
3. **Narzędzia `[ZiarnoTool]` (`Ziarno.Generators`), `Toolbox` i ochrona przed prompt injection:**
   - Trzy narzędzia generowane źródłowo w `SportRentalGeneratedTools` (`validate_polish_identifiers`, `get_ai_budget_status`, `find_customer_by_polish_name`) połączone z 18 narzędziami domenowymi (`21` narzędzi łącznie) pod wspólnym `Toolbox` (`SportRentalZiarnoToolbox.cs`).
   - Znakowanie danych niezweryfikowanych `UntrustedData.Wrap(...)` + instrukcja systemowa `UntrustedData.Instructions`, deterministyczny bezsieciowy strażnik `SportRentalHeuristicInjectionGuard : IInjectionGuard` z polityką `InjectionResponse.WarnAndHoldWrites` (wpięty domyślnie w DI dla `ChatEndpoints`, `FloatingChat` oraz `RealtimeEndpoints`) oraz most audytowy `SportRentalToolAuditSink : IToolAuditSink` zapisujący wywołania narzędzi i ostrzeżenia strażnika (`AiTool.InjectionWarning`) do tabeli `AuditLogs`.
4. **Świadomość bieżącego ekranu (`Ziarno.Blazor`) oraz polska fleksja i identyfikatory (`Ziarno.Polish`):**
   - `AddZiarnoBlazor()` + deklaracje `<ZiarnoPageContext>` na **100% widoków panelu partnera** (`/dashboard` oraz wszystkie widoki `/admin/*` — egzekwowane testem regresyjnym `PartnerAdminRoutedPages_AllExposeZiarnoPageContext`), z automatyczną redakcją sekretów w URL i renderowaniem kontekstu przez `AssistantContextText.RenderAsync` (ze sprawdzeniem `IInjectionGuard`) w `FloatingChat.razor`, `ChatEndpoints.cs` i `RealtimeEndpoints.cs`.
   - `PolishNames.Terms`, `PolishNames.Prefilter`, `PolishNames.Matches` oraz `PolishNames.Find` (wyszukiwanie klientów i produktów po odmienionych formach, np. *„Marka Kaczmarka”* → *„Marek Kaczmarek”*, *„Oli Kowalskiej”* → *„Ola Kowalska”*, z eskejpowaniem znaków `%`, `_`, `\` w SQL `ILIKE`), `PolishNames.PhoneKey` (normalizacja numerów `+48 501-234-567` ↔ `501234567`), `PolishStyle.All` / `PolishStyle.GenderNeutral` w promptach systemowych oraz `PolishIds.IsValidNip`, `PolishIds.IsValidRegon` i `PolishIds.IsValidIban` w narzędziach AI.
5. **Nowości zweryfikowane przy przejściu na `.51`, `.53`, `.54` i `.55` (`D324`, `D327`, `D329`, `D337`, `D354`):**
   - **`LlmUsageRecord.ModelTransportAttempts` (`D324`):** natywne odróżnienie lokalnej odmowy przed lotem (`ModelTransportAttempts == 0` przy `BudgetExceeded`) od rzeczywistych prób połączenia z dostawcą LLM w `KombajnAiUsageBridge` (przekazywane bezpośrednio do `KombajnAiLedger.RecordExternalAsync(..., transportAttempts: record.ModelTransportAttempts)`).
   - **Oficjalna dostawa domknięcia paczek `tools/dostarcz-paczki.ps1` (`D329` / `D337` / `D354`):** zredukowanie lokalnego katalogu `ziarno-packages/` z 24 pełnych paczek SDK do dokładnie 12 paczek domknięcia referencji projektu wraz z plikiem dowodowym `AUDIT-0.1.0-eduedu.55.json` i `CONSUMER-SHA256SUMS-0.1.0-eduedu.55.txt` (`0` zmian niekompatybilnych API).

### 1.2. `Kombajn 0.1.0-dev.560`
1. **Odbiornik poczty przebiegu (`[instance] mail = "sink"` + `[suites.e2e] mail = "read"`):**
   - Przekierowanie `SmtpEmailSender` w instancji bramki na pętli zwrotnej `127.0.0.1:{mail_smtp_port}` i niezależna weryfikacja dostarczonych wiadomości przez `GET $KOMBAJN_MAIL_URL/messages` (potwierdzenie konta klienta trafia do odbiornika, a formularz kontaktowy tenanta `IsDemo = true` nie generuje żadnej wiadomości SMTP).
2. **Niezależna wyrocznia SQL tylko do odczytu (`[suites.e2e] database = "read"`, `KOMBAJN_ORACLE_*`):**
   - Bezpośrednia weryfikacja stanu tabel w schematach `public` oraz `ziarno_usage` rolą `<klon>_ro` z poziomu Playwrighta (`tests/e2e/helpers/kombajn-oracle.ts`) wraz z testem negatywnym potwierdzającym `transaction_read_only = on` i odrzucenie `DELETE`.
3. **Oczekiwane odmowy biznesowe (`ReportRefusal` + `expectRefusal`):**
   - Zgłoszenie odmowy `invoice.create.cancelled_rental` przy próbie wystawienia faktury VAT dla anulowanego wypożyczenia (`POST /api/rentals/{id}/invoice` → `409 Conflict`) sparowane 1:1 z `expectRefusal('invoice.create.cancelled_rental')` w E2E oraz `ai.budget.exceeded` (`429`) w czacie i sesjach głosowych AI.
4. **Tryb aktualizacji bazy danych (`[database.upgrade]` + `kombajn gate --upgrade-from`):**
   - Walidacja migracji ze starszej publikacji na klonie bazy bez utraty danych (`0` `upgrade_data_loss`) i przy zerowym dryfie schematu (`upgraded == reference`, `history_table = "public.__EFMigrationsHistory"`).
5. **Weryfikacja poprawki R15 w `KombajnWasmReady`:**
   - Potwierdzenie aktywacji znacznika `data-kombajn-ready="wasm"` na podstawie ciasteczka QA w rendererze `WebAssembly` na publicznych widokach `InteractiveAuto`.

---

## 2. Wnioski, krawędzie integracyjne i rekomendacje dla `Ziarno` (`Z-SR1 … Z-SR6`)

### `Z-SR1` — Gorliwa walidacja `PostgresUsageOptions` / `PostgresBudgetOptions` podczas rejestracji DI a `WebApplicationFactory<Program>`
- **Obserwacja:** `AddZiarnoUsagePostgreSql(Action<PostgresUsageOptions>)` oraz `AddZiarnoBudgetPostgreSql(Action<PostgresBudgetOptions>)` wywołują delegat `configure(options)` natychmiast podczas wykonywania `Program.cs` (przed `builder.Build()`), nie oferując przeciążenia z `IServiceProvider`. W testach integracyjnych opartych na `WebApplicationFactory<Program>` metoda `ConfigureAppConfiguration` podmienia `ConnectionStrings:DefaultConnection` dopiero *po* wykonaniu rejestracji w `Program.cs`, a delegat `SubjectLimits` potrzebuje dostępu do `IDbContextFactory<ApplicationDbContext>` z `IServiceProvider`. Ponadto w lekkich testach jednostkowych z placeholderem `__test_placeholder__` konstruktor nie powinien otwierać gniazda TCP.
- **Zastosowane obejście w SportRental:** Własny holder singletonowy `SportRentalZiarnoStoreHolder` z leniwym odczytem docelowego `IConfiguration` i `IServiceProvider` oraz automatycznym przełączeniem na `InMemoryLlmBudget`, gdy connection string jest placeholderem testowym.
- **Rekomendacja dla SDK `Ziarno`:** Dodać przeciążenia `AddZiarnoUsagePostgreSql(Action<IServiceProvider, PostgresUsageOptions>)` oraz `AddZiarnoBudgetPostgreSql(Action<IServiceProvider, PostgresBudgetOptions>)` (analogicznie do `AddDbContextFactory<T>((sp, opts) => ...)` w EF Core).

### `Z-SR2` — Pułapka `ServiceDescriptor.Singleton<ILlmUsageSink>(factory)` przy `TryAddEnumerable` i `AggregateUsageSink`
- **Obserwacja:** `AggregateUsageSink` nie posiada metody rozszerzającej na `ZiarnoBuilder`. Próba zarejestrowania przekierowania z fabryką `services.TryAddEnumerable(ServiceDescriptor.Singleton<ILlmUsageSink>(sp => sp.GetRequiredService<AggregateUsageSink>()))` rzuca w runtime `.NET 11` wyjątek `System.ArgumentException: Implementation type cannot be 'Ziarno.ILlmUsageSink' because it is indistinguishable from other services registered for 'Ziarno.ILlmUsageSink'`, ponieważ jednoparametrowe przeciążenie `ServiceDescriptor.Singleton<TService>(Func<IServiceProvider, TService>)` ustawia `ImplementationType = typeof(ILlmUsageSink)`.
- **Rozwiązanie:** Wymagane jest dwuparametrowe przeciążenie `ServiceDescriptor.Singleton<ILlmUsageSink, AggregateUsageSink>(static sp => sp.GetRequiredService<AggregateUsageSink>())`.
- **Rekomendacja dla SDK `Ziarno`:** Dodać metodę `ZiarnoBuilder.AddAggregateUsageSink()`, która rejestruje singleton `AggregateUsageSink` i bezpiecznie dopina go do `IEnumerable<ILlmUsageSink>`.

### `Z-SR3` — Brak synchronicznego `IDisposable` na `PostgresUsageSink` i `PostgresLlmBudget`
- **Obserwacja:** Klasy z `Ziarno.Usage.PostgreSql` implementują wyłącznie `IAsyncDisposable`. Gdy test jednostkowy walidujący konfigurację DI używa synchronicznego `using var sp = services.BuildServiceProvider();`, kontener `Microsoft.Extensions.DependencyInjection` przy zamykaniu rzuca `InvalidOperationException: '...' type only implements IAsyncDisposable. Use DisposeAsync to dispose the container.` nawet wtedy, gdy żaden timer ani połączenie Npgsql nie zostały użyte.
- **Rekomendacja dla SDK `Ziarno`:** Dodać implementację `IDisposable` obok `IAsyncDisposable` (z atomowym strażnikiem jednokrotnego zwolnienia `Interlocked.Exchange`).

### `Z-SR4` (ROZWIĄZANE w `.51`/`.53` przez `D324` + `N17.9`) — `LlmUsageRecord.ModelTransportAttempts` a strażnik `Kombajn.AI` (`ai_calls = "forbid"`)
- **Obserwacja pierwotna (w `.50`):** Gdy `ILlmBudget.ReserveAsync` odrzucał wywołanie przed wyjściem sieciowym (`LlmErrorKind.BudgetExceeded`), do dostawcy LLM nie wychodziło żadne połączenie HTTP, ale rekord porażki `LlmUsageRecord` trafiał do `ILlmUsageSink` bez jawnego licznika prób transportowych.
- **Potwierdzenie rozwiązania w `Ziarno 0.1.0-eduedu.53` + `Kombajn 0.1.0-dev.560`:** Wprowadzona właściwość `LlmUsageRecord.ModelTransportAttempts` (`0` przy odmowie lokalnej przed lotem, `>= 1` przy rzeczywistej próbie wywołania dostawcy) oraz parametr `transportAttempts` w `KombajnAiLedger.RecordExternalAsync` wyeliminowały potrzebę ręcznego dopasowywania `LlmErrorKind` w `KombajnAiUsageBridge`.

### `Z-SR5` — Diagnostyki `[Experimental]` (`ZIARNO012`, `ZIARNO014`, `ZIARNO016`)
- **Obserwacja:** Moduły `Ziarno.Polish` (`ZIARNO012`), `AiOperationScope` (`ZIARNO014`) oraz `Ziarno.Blazor` (`ZIARNO016`) działają stabilnie i przewidywalnie pod obciążeniem w `.NET 11` (`0` błędów w testach integracyjnych na PostgreSQL 17 i w E2E). Warto utrzymać w changelogu Ziarna krótką tabelę statusu stabilizacji poszczególnych kodów `ZIARNO0xx`, aby aplikacje konsumenckie wiedziały, kiedy mogą usunąć wpisy z `<NoWarn>`.

### `Z-SR6` — Największy zysk inżynierski z `Ziarno 0.1.0-eduedu.50`
- Zastąpienie ręcznego parsowania odpowiedzi wizyjnych i tekstowych przez `ExtractAsync<ProductSuggestionPayload>` z `ExtractionChecks` i zadaniem drugiej opinii wyeliminowało ~140 linii podatnego na błędy kodu sklejającego JSON i obsługującego ucięte odpowiedzi (`OutputTruncated`).
- Połączenie `[ZiarnoTool]` z ręcznymi `AIFunction` w jednym `Toolbox` z `UntrustedData` i `IToolAuditSink` zadziałało bez najmniejszego tarcia i pozwoliło ujednolicić audyt wszystkich 21 narzędzi czatu w tabeli `AuditLogs`.

---

## 3. Wnioski, krawędzie integracyjne i rekomendacje dla `Kombajn` (`K-SR1 … K-SR5`)

### `K-SR1` — `MailSink.messages()` (`GET $KOMBAJN_MAIL_URL/messages`) zwraca pusty `text: ""` dla wiadomości wyłącznie `text/html`
- **Obserwacja:** W `kombajn.farm.mailsink` endpoint `GET /messages` wypełnia pole `text` wyłącznie z części MIME o typie `text/plain`. Wiele aplikacji .NET korzystających z MailKit ustawia jedynie `BodyBuilder.HtmlBody` (wysyłając jednoczęściowe `text/html`), przez co w asercjach E2E `delivered.text` jest pustym stringiem `""` mimo poprawnego dostarczenia pliku `.eml`.
- **Rozwiązanie w SportRental:** Dodanie automatycznego generowania `TextBody` (`multipart/alternative` `text/plain` + `text/html`) w `SmtpEmailSender.cs`, co jednocześnie poprawia dostarczalność antyspamową w produkcji.
- **Rekomendacja dla `Kombajn`:** W `MailSink.messages()` dodać pole `html` (do `20 000` znaków analogicznie do `text`) albo fallback tekstowy z `text/html`, gdy w wiadomości brak części `text/plain`.

### `K-SR2` — Przejście `Server` → `WebAssembly` w Blazor `InteractiveAuto` a `KombajnWasmReady` (`R12` + `R15`)
- **Obserwacja:** Poprawka `R15` w `0.1.0-dev.557` (wykrywanie trybu QA w WASM na podstawie ciasteczka) działa bezbłędnie, gdy widok `InteractiveAuto` zostanie zamontowany w rendererze `WebAssembly` (`<div hidden data-kombajn-ready="wasm" data-kombajn-wasm="1" ...>`). W architekturze Blazor Web App `.NET 11` z `InteractiveAuto` występuje jednak ważny mechanizm w `blazor.web.js`:
  1. Projekt `.Client` (`Microsoft.NET.Sdk.BlazorWebAssembly`) nie może referencjonować serwerowego pakietu `Kombajn.Blazor`, więc w układzie klienta renderuje wyłącznie `<KombajnWasmReady />`.
  2. Podczas **pierwszej** wizyty w świeżym kontekście przeglądarki `blazor.web.js` sprawdza `window.localStorage.getItem("blazor-resource-hash")` — gdy klucza jeszcze nie ma, natychmiast wywołuje `onWebAssemblyFailedToLoadQuickly()`, uruchamiając komponent `InteractiveAuto` na obwodzie `Server` (`RendererInfo.Name == "Server"`), gdzie `KombajnWasmReady` zgodnie z `R12` celowo nic nie renderuje. Dopiero po pobraniu w tle **wszystkich** plików `.wasm` `blazor.web.js` zapisuje `blazor-resource-hash` oraz `blazor-resource-hash:<AssemblyName>` do `localStorage` (wcześniejsza nawigacja `page.goto` przerywa pobieranie i pozostawia kolejne widoki na `Server`!).
  3. Deterministyczny wzorzec w Playwright E2E dla testu przejścia na WASM to odczekanie na `window.localStorage.getItem('blazor-resource-hash')` przed kolejną nawigacją — wtedy kolejny widok startuje bezpośrednio w rendererze `WebAssembly` i aktywuje `KombajnWasmReady` (`R15`).
- **Rekomendacja dla `Kombajn`:** Opisać warunek `localStorage.getItem('blazor-resource-hash')` dla trybu `InteractiveAuto` w `docs/podlaczenie-apki.md` (lub udostępnić w `Kombajn.Blazor` lekki komponent hosta montowany w `App.razor`, który wystawia barierę obwodu `Server` dla stron `.Client` do momentu pojawienia się `[data-kombajn-wasm="1"]`).

### `K-SR3` — Tylko do odczytu katalog publikacji w `[database.upgrade]` a inicjalizacja ścieżek roboczych ASP.NET Core
- **Obserwacja:** Polecenia `[database.upgrade]` uruchamiane przez `kombajn gate --upgrade-from` działają w jednostce z zamontowaną tylko do odczytu kopią publikacji i prywatnym `/tmp` (`PrivateTmp=yes`). W aplikacjach ASP.NET Core, w których flaga `--kombajn-migrate` jest obsługiwana po `builder.Build()`, serwisy dotykające domyślnych podkatalogów względem `ContentRootPath` (np. `DataProtection` czy lokalny magazyn plików `./App_Data`) natrafią na `EROFS`, jeśli w `[database.upgrade.env]` nie zostaną jawnie skierowane do `/tmp/...` (identycznie jak w `[template.fill.env]`).
- **Rekomendacja dla `Kombajn`:** Dodać w `docs/kombajn-toml.md` przy opisie `[database.upgrade.env]` krótką wskazówkę przypominającą o przekierowaniu katalogów zapisu (`DataProtection`, `Storage`) do `/tmp`, tak jak w szablonie bazy.

### `K-SR4` — Automatyczna obsługa dodatkowych schematów PostgreSQL (`ziarno_usage`) przez wyrocznię `<klon>_ro`
- **Wynik pozytywny (zero tarcia):** Ponieważ `SportRentalZiarnoStoreHolder.EnsureCreatedAsync()` uruchamiany w `--kombajn-migrate` tworzy schemat `ziarno_usage` z uprawnieniami roli klonu, `TemplateStore.grant_oracle` w `Kombajn 0.1.0-dev.557` automatycznie nadał roli `<klon>_ro` uprawnienia `USAGE` oraz `SELECT` zarówno na `public`, jak i na `ziarno_usage`, przy zachowaniu pełnej blokady zapisu (`default_transaction_read_only = on`) i `0` naruszeń w `check_oracle`.

### `K-SR5` — Dyscyplina parowania `ReportRefusal` i `expectRefusal('<kod>')`
- **Obserwacja:** Ścisła weryfikacja `refusal_mismatch` w bramce Kombajnu świetnie wymusza jawność oczekiwanych odmów biznesowych, ale wymaga świadomego doboru miejsc wywołania `ReportRefusal`: dodanie `ReportRefusal` do niskopoziomowego endpointu walidacyjnego odpytywanego negatywnie w starszych testach dymnych powoduje natychmiastowe wykrycie niesparowanego zgłoszenia. Najlepiej sprawdzają się dedykowane kody odmów domenowych (`invoice.create.cancelled_rental`, `ai.budget.exceeded`) parowane 1:1 z `expectRefusal` w scenariuszach biznesowych.

---

## 4. Wnioski z aktualizacji ekosystemu `MudBlazor 9.14` w ścisłej bramce WCAG 2.1 AA (`M-SR1 … M-SR4`)

1. **`M-SR1` — Przekazywanie `Style="flex: ..."` na kontrolkach wejściowych MudBlazor 9 (`MudTextField`, `MudNumericField`, `MudAutocomplete`):**
   - W MudBlazor 9 parametr `Style` jest przekazywany do wewnętrznego kontenera umieszczonego w rodzicu `flex-direction: column`. Ustawienie `Style="flex: 1 1 240px;"` bezpośrednio na `<MudTextField>` interpretuje `flex-basis: 240px` w osi pionowej (rozciągając wysokość pola do `240px`). Kontrolki elastyczne w wierszu należy opakowywać w `<div style="flex: 1 1 240px; min-width: 0;">` z `FullWidth="true"` (zabezpieczone testem regresyjnym w `DesignSystemRegressionTests`).
2. **`M-SR2` — `data-testid` na komponentach `CodeBeam.MudBlazor.Extensions` (`MudComboBox`, `MudChipField`):**
   - `MudComboBox` przekazuje dodatkowe atrybuty `UserAttributes` do wewnętrznego `<input type="hidden">`, przez co `expect(page.getByTestId(...)).toBeVisible()` w Playwright widzi ukryty element. Atrybuty `data-testid` należy umieszczać na widocznym elemencie opakowującym `<div data-testid="...">`.
3. **`M-SR3` — Dostępność WAI-ARIA 1.2 w `MudProgressCircular`, `MudProgressLinear` i `MudColorPicker`:**
   - W MudBlazor 9 paski i kółka ładowania renderują `role="progressbar"` bez domyślnej etykiety dostępności (wymagany jawny `aria-label`), a próbki kolorów `.mud-picker-color-dot[aria-label]` w `MudColorPicker` nie posiadają domyślnie `role="button"` (uzupełnione globalnym `MutationObserver` w `App.razor` i widokiem `ColorPickerView.Palette`).
4. **`M-SR4` — Kontrast `Heron.MudCalendar 4.1.0`:**
   - Domyślny styl `.mud-cal-month-outside` (`#9f9f9f` na `#ffffff`, kontrast `2.64:1`) nie spełnia WCAG 2.1 AA — wymaga nadpisania w arkuszu motywu (`#526077` w trybie jasnym i `#A7B0CC` w ciemnym, kontrast `>= 6.0:1`).
