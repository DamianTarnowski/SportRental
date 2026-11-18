# Changelog

All notable architectural, functional, and security changes to **SportRental (RentSpot)** are documented in this file.

The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).

---

## [2.0.0] - 2026-11 — Unified .NET 11 Architecture, Polish FinTech/KSeF, Ziarno AI & 1,024-Test Gate

### Highlights
- **Unified `.NET 11` Blazor Web App** — replaced the multi-service setup with a single, cohesive `SportRental.Admin` host serving **Static SSR** (`/`, `/home`, `/terms`, `/privacy`, `/Account/*`), **`InteractiveAuto`** customer marketplace (`SportRental.Client` with `PersistentComponentState` & `ServerClientHttpHandler`), **`InteractiveServer`** partner operations (`/dashboard`, `/admin/*`), SignalR hubs, and REST APIs.
- **MudBlazor `9.14.0` + RentSpot Design System v2** — upgraded across Admin, Client, and Shared with `CodeBeam.MudBlazor.Extensions 9.14.0`, `Heron.MudCalendar 4.1.0`, `MudBlazor.Translations 3.7.0`, and self-hosted `MaterialSymbols` / `Outfit` / `IBM Plex Mono` fonts (zero external CDN requests, WCAG 2.1 AA Light & Dark modes, `320px` mobile reflow).
- **Fail-Closed Multi-Tenancy & PostgreSQL 17 Concurrency** — `100%` `HasQueryFilter` coverage across all `28` tenant-scoped and child entities (`0` EF Core `10622` warnings), `RequireTenant` guard, `Serializable` isolation with `SELECT ... FOR UPDATE` and `PostgresSerializationRetry` (`40001`/`40P01`), and external Stripe HTTP calls strictly outside DB locks.
- **Polish Payments, Stripe Connect Express & KSeF FA(3)** — Stripe Checkout Sessions supporting **`card`, `BLIK`, and `Przelewy24`** in `PLN`, forward-compatible `2025-09-30.clover` HMAC webhook verification + async Przelewy24 settlement, optional per-tenant **Stripe Connect Express** destination charges (`TransferData` + `ApplicationFeeAmount` + `ReverseTransfer` on refunds), atomic `INSERT ... ON CONFLICT DO UPDATE RETURNING` VAT invoice numbering, immutable buyer snapshots (`Buyer*`), and **KSeF FA(3)** XML + UTF-8 BOM CSV accounting export.
- **Production AI (`Ziarno 0.1.0-eduedu.55`)** — contextual copilot (`GPT-6.1 Sol`) + WebRTC Realtime Voice (`GPT-6 Luna`), `ExtractAsync<T>` structured catalog extraction, 21 tools under `Toolbox` (`[ZiarnoTool]`, `UntrustedData`, `IInjectionGuard`), `<ZiarnoPageContext>` across all 22 partner views, configurable `AiWriteMode.Suggest` vs `AutoExecute` with SHA-256 payload confirmation, and multi-instance PostgreSQL USD cost ledger & daily/monthly budgets (`Europe/Warsaw`).
- **Signed iCal (`.ics`), Custom-Domain Readiness & OWASP ASVS L2 Hardening** — revocable RFC 5545 iCal feeds, unified `ClientAppUrlResolver` (`App:PublicBaseUrl`, `App:AllowedPublicHosts`, `App:CanonicalHost` `301`), `__Host-sr_access_token` cookies, Markdig AST XSS sanitizer, SkiaSharp bitmap re-encoding, Code 128 barcode label sheets, transactional GDPR export/anonymization, official Ministry of Finance KSeF FA(3) XSD validation, and **`1,024` automated tests** (`784` Admin/PostgreSQL 17 + `140` Client bUnit + `100` Playwright E2E + `@axe-core/playwright` WCAG 2.1 AA).

---

## [1.2.0] - 2025-12 — Mobile-First Marketplace, Hourly Rentals & Interactive Leaflet Map
- Added hourly rental pricing (`RentalType.Hourly`, `HourlyPrice`, `HoursRented`) alongside daily and seasonal pricing rules (`PriceRules`).
- Added interactive self-hosted Leaflet rental map (`/map`) with city and voivodeship filtering.
- Introduced responsive mobile-first layouts across public storefront and partner dialogs.

---

## [1.0.0] - 2025-06 — Initial Multi-Tenant SaaS Release
- Multi-tenant catalog, customer CRM, reservation holds, QuestPDF rental contracts, MailKit SMTP & SMSAPI.pl notifications, and Azure Key Vault + Azure Blob Storage integration.
