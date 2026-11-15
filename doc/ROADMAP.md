# SportRental — Roadmapa produktu i architektury

## Aktualny stan platformy (2026 — Production Ready)

- **Zunifikowany host (`.NET 11` Blazor Web App — `SportRental.Admin`):** pojedynczy proces obsługuje strony `Static SSR`, publiczny marketplace w trybie `InteractiveAuto` (`SportRental.Client`), panel partnera w trybie `InteractiveServer` (`/dashboard`, `/admin/*`), huby SignalR (`/hubs/rentals`) oraz wbudowane REST API (`/api/*`).
- **System projektowy RentSpot DS v2:** Coral `#C83645` + Deep Navy `#1B2350`, pełny tryb jasny i ciemny, responsywne widoki mobilne (`0` poziomego przepełnienia na `390×844`) oraz zweryfikowana dostępność **WCAG 2.1 AA** (`@axe-core/playwright`).
- **Wielodostępność i bezpieczeństwo:** fail-closed `ApplicationDbContext` (`RequireTenant`), sekrety w **Azure Key Vault** (`DefaultAzureCredential`), ochrona anty-CSRF i nagłówki `ForwardedHeaders`, limity zapytań (`api`, `auth`, `session`, `ai`), odizolowane prywatne dokumenty PDF (`/api/private-files/{token}`), szyfrowane tokeny OAuth (`enc:v1:...`) oraz kody kreskowe **Code 128** (kody QR wyłączone w UI).
- **Finanse, promocje i integracje:** **Stripe** Checkout Sessions + PaymentIntents + zwroty poza blokadami DB (z ponawianiem `40001`), atomowa i idempotentna numeracja faktur VAT (`FV/{RRRR}/{NNNN}`, indeks unikalny `(TenantId, RentalId)`), sezonowe reguły cenowe (`PriceRule`), kody rabatowe (`DiscountCode`), karty podarunkowe (`Voucher`) z ochroną przed double-spend i księgą sald, powiadomienia SMTP (`MailKit`) i SMS (`SMSAPI.pl` / `SerwerSMS`) z twardą blokadą wyjścia w piaskownicy `Tenant.IsDemo`, synchronizacja **Google Calendar OAuth2**.
- **AI i jakość (`Ziarno` + `Kombajn`):** asystent czatu i głosu (`gpt-6.1-sol-eu` / `gpt-6-luna-eu`) z per-tenant polityką zapisu (`AiWriteMode.Suggest` vs `AutoExecute`) i pełnym śladem w `AuditLogs`, oraz deterministyczna bramka jakości **Kombajn** (**`912` wymaganych przypadków**: `120` Client + `730` Admin/PostgreSQL 17 + `62` Playwright E2E/WCAG AA).

> [!NOTE]
> CI/CD w GitHub Actions oraz konteneryzacja produkcyjna są świadomie poza zakresem — weryfikacja wykonywana jest przez bramkę `kombajn gate`, a wdrożenie na **Azure App Service (Linux)** odbywa się z czystego lokalnego `main` (`az webapp deploy` / Visual Studio Publish).

---

## Zrealizowane kamienie milowe (2025–2026)

### ✅ Architektura, dane i bezpieczeństwo
1. Migracja całego rozwiązania (`6` projektów w `SportRentalHybrid.sln`) na **`.NET 11` (`net11.0`)**, EF Core `10.0.15` i PostgreSQL `17+`.
2. Konsolidacja frontendu i backendu w natywny **Blazor Web App** (`Static SSR` + `InteractiveAuto` + `InteractiveServer`) z usunięciem wycofanych projektów `MediaStorage` i `Backend`.
3. Wdrożenie `RentalLifecycleService` centralizującego wydania, zwroty, rozliczenia kaucji/uszkodzeń, anulowania i twarde usuwanie wynajmów ze zwrotem sald promocyjnych.
4. Pełny dziennik audytowy (`IAuditLogger` → `AuditLogs`), limity zapytań `UseRateLimiter` za reverse proxy oraz twarda izolacja piaskownicy demonstracyjnej (`/Account/Demo`).

### ✅ Sprzedaż, dokumenty i operacje wypożyczalni
1. Wielotenantowy koszyk, tymczasowe blokady `ReservationHold`, sesje gościa (`/guest-access`) oraz płatności **Stripe Checkout**.
2. Reguły cen sezonowych (`/admin/pricing`), kody rabatowe (`/admin/discount-codes`) oraz karty podarunkowe (`/admin/vouchers`) spięte end-to-end z wyceną i finalizacją zamówień.
3. Generowanie umów najmu PDF i faktur VAT (`QuestPDF`), warianty obrazów `w400`/`w800`/`w1280` (`SkiaSharp` MIT) w Azure Blob Storage / `AppDataFileStorage` oraz etykiety **Code 128**.
4. Integracja `Ziarno` (czat tekstowy, narzędzia domenowe i głos WebRTC Realtime) oraz telemetrii i bramki `Kombajn`.

---

## Plan rozwoju (kolejne etapy)

### Etap A — Skalowanie operacyjne i obserwowalność chmurowa
- [ ] Pulpity i alerty operacyjne w Azure Monitor / Application Insights.
- [ ] Integracja CloudFlare CDN przed kontenerem publicznych wariantów zdjęć w Azure Blob Storage.
- [ ] Wdrożenie produkcyjnych kluczy Stripe Live (w tym rozliczeń Stripe Connect dla wielu partnerów).

### Etap B — Rozszerzenia biznesowe i wielojęzyczność
- [ ] Wielojęzyczność interfejsu sklepu (PL / EN / DE / CS dla regionów przygranicznych i kurortów).
- [ ] Eksport zestawień księgowych i rejestrów VAT (JPK / CSV dla biur rachunkowych).
- [ ] Aplikacja mobilna dla wydawki terenowej (skaner kodów kreskowych Code 128 i tryb szybkiego wydania/zwrotu).
