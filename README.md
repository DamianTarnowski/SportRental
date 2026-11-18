<div align="center">

# RentSpot (`SportRental`)

### Production Multi-Tenant SaaS & Nationwide Marketplace for Sport Equipment Rentals

**Engineered by [Damian Tarnowski](https://github.com/DamianTarnowski) with `.NET 11` • Unified Blazor Web App (`Static SSR` + `InteractiveAuto` + `InteractiveServer`) • PostgreSQL 17 • Stripe Connect / BLIK / Przelewy24 • KSeF FA(3) • Ziarno AI**

[![.NET 11](https://img.shields.io/badge/.NET-11.0-512BD4?style=for-the-badge&logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![Blazor Web App](https://img.shields.io/badge/Blazor-SSR%20%2B%20Auto%20%2B%20Server-512BD4?style=for-the-badge&logo=blazor&logoColor=white)](https://learn.microsoft.com/aspnet/core/blazor/)
[![PostgreSQL 17](https://img.shields.io/badge/PostgreSQL-17%20Serializable-316192?style=for-the-badge&logo=postgresql&logoColor=white)](https://www.postgresql.org/)
[![Stripe](https://img.shields.io/badge/Stripe-Card%20%7C%20BLIK%20%7C%20P24%20%7C%20Connect-635BFF?style=for-the-badge&logo=stripe&logoColor=white)](https://stripe.com/)
[![Security](https://img.shields.io/badge/Security-OWASP%20ASVS%20L2-0A7E3E?style=for-the-badge&logo=owasp&logoColor=white)](SECURITY.md)
[![Quality Gate](https://img.shields.io/badge/Kombajn%20Gate-1%2C022%20Tests-00C853?style=for-the-badge)](doc/TESTING_GUIDE.md)
[![WCAG 2.1 AA](https://img.shields.io/badge/Accessibility-WCAG%202.1%20AA-1B2350?style=for-the-badge)](doc/TESTING_GUIDE.md)

<br />

<img src="docs/screenshots/01-hero-marketplace-light.png" alt="RentSpot — Unified .NET 11 Sport Equipment Rental Marketplace" width="100%" />

<p>
  <a href="CASE_STUDY.md"><strong>Engineering Case Study</strong></a> ·
  <a href="docs/SHOWCASE.md"><strong>Visual & Feature Tour</strong></a> ·
  <a href="doc/ARCHITECTURE.md"><strong>System Architecture</strong></a> ·
  <a href="doc/API_DOCUMENTATION.md"><strong>REST API Reference</strong></a> ·
  <a href="SECURITY.md"><strong>Security & ASVS L2</strong></a>
</p>

</div>

---

## Executive Summary

**SportRental (RentSpot)** is a full-lifecycle, multi-tenant B2B2C SaaS platform built for ski, snowboard, cycling, and water-sports rental operators on the Polish market. A single Linux deployment serves dozens of independent rental shops (`Tenants`) behind fail-closed database isolation while aggregating their inventory into a nationwide public marketplace with interactive map search, multi-tenant cart holds, online deposits, digital contracts, Polish VAT / **KSeF FA(3)** invoicing, and an auditable AI operations copilot.

Rather than relying on toy templates or mocked happy paths, this repository demonstrates **end-to-end production systems engineering**:

- **Single-Process Unified Blazor Web App (`.NET 11`):** Static SSR for instant SEO/Identity pages, `InteractiveAuto` (Server -> WebAssembly handoff with zero-hop `ServerClientHttpHandler` DI parity) for the public storefront, `InteractiveServer` for the back-office partner suite, SignalR real-time hubs, and Minimal REST APIs — hosted in one deployable process with zero cross-origin drift.
- **Zero-Overbooking Database Concurrency:** Inventory holds (`ReservationHold`), walk-in rentals, vouchers, and invoice counters execute inside PostgreSQL `IsolationLevel.Serializable` transactions via `PostgresSerializationRetry` (automatic jittered retry on `40001` / `40P01`), while **all external Stripe HTTP I/O runs strictly outside database transactions and row locks**.
- **Polish FinTech & Tax Compliance:** Stripe Checkout in `PLN` (`card`, **BLIK**, **Przelewy24** with automatic `["card"]` fallback and async `checkout.session.async_payment_succeeded` settlement), optional per-tenant **Stripe Connect Express** split payouts (`TransferData` + `ApplicationFeeAmount` + `ReverseTransfer`), immutable Art. 106e VAT buyer snapshots, structured **KSeF FA(3) XML (`1-0E`)** export, and UTF-8 BOM CSV accounting registers.
- **Production AI with Financial & Security Guardrails (`Ziarno`):** Multi-model orchestration (`gpt-6.1-sol-eu` for tool-augmented chat & typed `ExtractAsync<T>` vision/text extraction, `gpt-6-luna-eu` for WebRTC Realtime voice), 21 tools with `UntrustedData` prompt-injection shielding, per-tenant `AiWriteMode.Suggest` (server-cached `SHA-256` proposal verification) vs `AutoExecute`, atomic PostgreSQL USD budgets in `Europe/Warsaw`, and GDPR user anonymization (`AnonymizeUserAsync`).
- **Deterministic Release Gate (`Kombajn`):** Verified by **1,022 required automated test cases** across real PostgreSQL 17 (`xUnit`), `bUnit 2.15.2`, and `Playwright` + `@axe-core/playwright` (`WCAG 2.1 AA` in Light & Dark modes + `320px` reflow), backed by a read-only SQL oracle (`_ro`), loopback SMTP sink, paired business refusals (`ReportRefusal`), and zero-drift migration upgrade checks.

---

## Visual Product Tour (RentSpot Design System v2)

All CSS, variable fonts (`Outfit`, `IBM Plex Mono`), icons (`MaterialSymbols`), map engines (`Leaflet 1.9.4`), and image croppers (`Croppie 2.6.5`) are **100% self-hosted** (zero external Google Fonts or third-party CDNs) and verified for **WCAG 2.1 AA** contrast in both Light and Dark themes.

### Public Marketplace — Desktop (`InteractiveAuto`), Geolocation Map & Mobile (`390×844`)

| Catalog Filtering & Availability (Light) | Catalog Filtering & Availability (Dark) |
| :---: | :---: |
| <img src="docs/screenshots/02-catalog-marketplace-light.png" alt="Marketplace Catalog Light Mode" width="100%" /> | <img src="docs/screenshots/03-catalog-marketplace-dark.png" alt="Marketplace Catalog Dark Mode" width="100%" /> |

| Nationwide Leaflet Rental Map (`/map`) | Mobile-First Responsive UI (`390×844` Dark) |
| :---: | :---: |
| <img src="docs/screenshots/04-map-locations-light.png" alt="Interactive Poland Rental Map" width="100%" /> | <img src="docs/screenshots/10-mobile-marketplace-dark.png" alt="Mobile Marketplace Dark Mode" width="52%" /> |

### Partner Operations Suite (`InteractiveServer`, `MudBlazor 9.14`, Real-Time KPIs)

| Partner Dashboard & Day Timeline (Light) | Partner Dashboard & Day Timeline (Dark) |
| :---: | :---: |
| <img src="docs/screenshots/05-partner-dashboard-light.png" alt="Partner Dashboard Light Mode" width="100%" /> | <img src="docs/screenshots/06-partner-dashboard-dark.png" alt="Partner Dashboard Dark Mode" width="100%" /> |

| `Heron.MudCalendar` & Signed Revocable iCal (`.ics`) | Payments, Deposits, VAT PDF & KSeF FA(3) XML |
| :---: | :---: |
| <img src="docs/screenshots/07-heron-calendar-ical-light.png" alt="Reservation Calendar and Signed iCal Feed" width="100%" /> | <img src="docs/screenshots/08-invoices-ksef-fa3-light.png" alt="Payments, Deposits, VAT Invoices and KSeF FA(3) XML" width="100%" /> |

<div align="center">
  <img src="docs/screenshots/09-ai-assistant-budgets-light.png" alt="Ziarno AI Governance, PostgreSQL USD Budgets and Live Copilot" width="92%" />
  <p><em>Per-tenant AI governance (<code>/admin/ai-settings</code>): atomic PostgreSQL USD budgets in <code>Europe/Warsaw</code>, <code>AiWriteMode.Suggest</code> confirmation policy, and context-aware floating copilot (<code>&lt;ZiarnoPageContext&gt;</code>).</em></p>
</div>

---

## Architectural Highlights & Engineering Decisions

### 1. Unified Single-Host Topology (`.NET 11` Blazor Web App)

Earlier iterations split the frontend, REST API, and media pipeline across multiple services, introducing CORS complexity, duplicated DTO auth wiring, and cold-start overhead. The current architecture consolidates the entire runtime into **`SportRental.Admin` (`SportRental.dll`)**:

```mermaid
flowchart LR
    subgraph Browser["Client Browser (Desktop & Mobile)"]
        SSR["Static SSR\n(/, /home, /terms, /privacy, /Account/*)"]
        Auto["InteractiveAuto\n(SportRental.Client — Marketplace & Checkout)"]
        AdminUI["InteractiveServer\n(/dashboard, /admin/* Partner Suite)"]
    end

    subgraph Host["SportRental.Admin — Unified .NET 11 Web Host"]
        API["Minimal API (/api/*)\nProblemDetails + RateLimiter"]
        Domain["RentalLifecycleService\nInvoiceService + KsefInvoiceExportService"]
        AI["Ziarno AI Pipeline\n21 Tools + UntrustedData + Budgets"]
        Hub["RentalNotificationHub\n(Tenant-Verified SignalR)"]
        Jobs["Background Hosted Services\n(Reminders, Holds, Demo TTL, Reviews)"]
    end

    subgraph Storage["Persistence & Secrets"]
        PG[("PostgreSQL 17\nEF Core 10.0.15 + ziarno_usage")]
        Blob["Azure Blob Storage /\nAppData (_private PDF isolation)"]
        KV["Azure Key Vault\n(Managed Identity RBAC)"]
    end

    subgraph External["External Gateways"]
        Stripe["Stripe Checkout & Connect\n(Card, BLIK, Przelewy24)"]
        Comms["MailKit SMTP + SMSAPI.pl\n(Demo-Safe Routers)"]
        GCal["Google Calendar OAuth2\n(DataProtection enc:v1)"]
    end

    SSR --> Host
    Auto -->|"ServerClientHttpHandler / HTTP + X-Tenant-Id"| API
    AdminUI <-->|"SignalR Circuit"| Host
    AdminUI <--> Hub
    API --> Domain
    Jobs --> Domain
    Host --> AI
    Host --> PG
    Host --> Blob
    Host --> KV
    Domain -->|"Outside DB Transactions"| Stripe
    Host --> Comms
    Host --> GCal
```

### 2. Fail-Closed Multi-Tenancy (`ApplicationDbContext.RequireTenant`)

Every tenant-owned entity (`28` domain tables — products, customers, rentals, holds, invoices, counters, seasonal price rules, discount codes, vouchers, business hours, OAuth configs, chat threads, and audit logs) carries an EF Core global query filter bound to `ApplicationDbContext.TenantId` (`0` EF Core `10622` navigation warnings):

- Scoped services call `db.RequireTenant(tenantId)`, which **throws `UnauthorizedAccessException` immediately** if `tenantId` is `null` or `Guid.Empty` — preventing silent cross-tenant leakage when a claim or header is missing.
- Cross-tenant operations (public marketplace search, `/sitemap.xml`, background workers) must opt in explicitly via `db.EnableSystemCrossTenantAccess()` while excluding `Tenant.IsDemo == true` sandboxes.
- SignalR connections (`/hubs/rentals`) verify the authenticated user's `tenant-id` claim server-side before joining any notification group.

### 3. Lock-Free External Payments + `Serializable` Inventory Safety

A classic SaaS failure mode is calling Stripe *inside* a database transaction, exhausting the Npgsql connection pool when an external webhook or network hop stalls. SportRental enforces a strict 3-phase boundary:

```mermaid
sequenceDiagram
    autonumber
    actor Customer
    participant API as SportRental API (/api/checkout)
    participant PG as PostgreSQL (Serializable + 40001 Retry)
    participant Stripe as Stripe API & Webhook (Clover HMAC)

    Customer->>API: POST /api/checkout/create-session (HoldIds, NIP, Discount/Voucher)
    API->>PG: Phase 1 (Serializable): ValidateReservationHolds + Reserve Order Draft + Commit
    API->>Stripe: Phase 2 (No DB Lock): SessionService.CreateAsync (card/blik/p24 + Connect TransferData)
    Stripe-->>API: SessionId + Hosted Checkout URL
    API->>PG: Persist StripeSessionId on CheckoutSession
    API-->>Customer: 200 OK (Redirect to Stripe Checkout)
    Stripe->>API: POST /api/payments/webhook (ValidateSignature HMAC + System.Text.Json)
    Note over Stripe,API: Supports sync Card/BLIK & async Przelewy24 (async_payment_succeeded)
    API->>PG: Phase 3 (Idempotent Serializable): Finalize Rentals, Deduct Vouchers, Issue Contracts
```

- **Forward-Compatible Webhook Parsing:** `POST /api/payments/webhook` validates `Stripe-Signature` cryptographically via `Stripe.EventUtility.ValidateSignature` and parses event envelopes with `System.Text.Json`, staying immune to SDK deserialization crashes when Stripe accounts upgrade API versions (e.g. `2025-09-30.clover`).
- **Async Polish Payment Methods:** Handles `checkout.session.completed` with `payment_status = "unpaid"` gracefully while awaiting bank confirmation via `checkout.session.async_payment_succeeded` (Przelewy24), and automatically falls back to `["card"]` if BLIK/P24 capability is inactive on a connected account.

### 4. Polish Accounting, KSeF FA(3) XML & Cryptographic Document Links

- **Atomic Gapless Invoice Numbering:** `InvoiceService` allocates `FV/{YYYY}/{NNNN}` numbers via atomic PostgreSQL `INSERT INTO "InvoiceCounters" ... ON CONFLICT ("TenantId", "Year") DO UPDATE ... RETURNING` with unique index `(TenantId, RentalId)` protection against concurrent double-clicks.
- **Frozen Art. 106e VAT Buyer Snapshots:** Issuing an invoice freezes `BuyerFullName`, `BuyerCompanyName`, `BuyerNip`, `BuyerAddress`, `BuyerEmail`, and `BuyerPhoneNumber` on the `Invoice` entity so subsequent CRM edits never mutate historical tax documents.
- **Structured KSeF FA(3) XML (`1-0E`):** `KsefInvoiceExportService` generates schema-compliant Polish e-Invoices (`http://crd.gov.pl/wzor/2025/06/25/13775/`, `<Podmiot2>` with `<NIP>` checksum validation `6-5-7-2-3-4-5-6-7 mod 11` for B2B or `<BrakID>1</BrakID>` for B2C) alongside UTF-8 BOM CSV sales registers hardened against spreadsheet formula injection.
- **Zero Public PDF Exposure:** Contracts and invoices are stored under isolated `_private` prefixes / private Blob containers and served exclusively through `ContractAccessLinkService` and `ITimeLimitedDataProtector` tokens (`/c/{token}`, `/api/private-files/{token}`, `Cache-Control: private, no-store`).

### 5. Production AI Guardrails (`Ziarno 0.1.0-eduedu.55`)

- **Supply-Chain Integrity:** All 12 `Ziarno` packages in `ziarno-packages/` are verified against pinned SHA-256 hashes in `nuget/pakiety.props` (`VerifyPinnedZiarnoPackages`) before every `dotnet restore` / `dotnet build`.
- **Prompt-Injection Defense:** User-supplied database fields (customer notes, product descriptions, URL context) are wrapped with `UntrustedData.Wrap(...)` and screened by `SportRentalHeuristicInjectionGuard` (`InjectionResponse.WarnAndHoldWrites`), logging any anomaly to `AuditLogs`.
- **Hash-Bound Human-in-the-Loop Writes (`WriteToolService`):** In `AiWriteMode.Suggest` (default), write tools store `PendingWriteProposal(RequestId, PayloadSha256)` in server memory — a second call with `confirm: true` executes **only** if the exact payload SHA-256 matches what the operator approved.
- **Multi-Instance Budgets & GDPR:** `PostgresLlmBudget` and `PostgresUsageSink` enforce daily and monthly USD limits per tenant and user in `Europe/Warsaw` (`HTTP 429` + `ReportRefusal("ai.budget.exceeded")`), while `AnonymizeUserAsync` scrubs personal `user_id` identifiers upon GDPR account deletion without corrupting tenant financial ledgers.

---

## Solution Structure (`SportRentalHybrid.sln`)

| Project / Directory | Responsibility | Key Technologies |
|---|---|---|
| **`SportRental.Admin`** | Unified `.NET 11` Blazor Web App host (`AssemblyName: SportRental`): Static SSR, `InteractiveServer` Partner Admin, `InteractiveAuto` Client host, Minimal APIs (`/api/*`), SignalR (`/hubs/rentals`), background workers | ASP.NET Core 11, MudBlazor `9.14.0`, Heron.MudCalendar `4.1.0`, Stripe.net `49.0.0`, QuestPDF `2025.7.2`, Ziarno `.55`, Kombajn `.560` |
| **`SportRental.Client`** | Public marketplace pages, multi-tenant cart, checkout, interactive Leaflet map, customer portal & shell layouts rendered via `InteractiveAuto` | Blazor WebAssembly + Server DI parity, MudBlazor `9.14.0`, TailwindCSS |
| **`SportRental.Infrastructure`** | `ApplicationDbContext` (fail-closed `RequireTenant` filters), 30+ domain entities, `PostgresSerializationRetry`, EF Core migrations | EF Core `10.0.15`, Npgsql `10.0.2` |
| **`SportRental.Shared`** | Shared DTO contracts, `PolishNipValidator`, `PolishTimeZone` (`Europe/Warsaw`), PLN formatters, legal metadata & reusable Razor components | `.NET 11` Razor Class Library |
| **`SportRental.Admin.Tests`** | Backend, API, real PostgreSQL 17 concurrency, Stripe Clover webhook, KSeF FA(3) XML, QuestPDF, Ziarno AI, GDPR & public-hygiene regression tests | xUnit `2.9.3`, Testcontainers.PostgreSql `4.16.0`, FluentAssertions `8.7.1` |
| **`SportRental.Client.Tests`** | `140` deterministic component & contract tests for marketplace, cart, checkout, auth & theme switching | bUnit `2.15.2`, xUnit `2.9.3`, MudBlazor `9.14.0` |
| **`tests/e2e`** | `100` browser E2E, mobile (`390×844`), `320px` reflow, read-only SQL oracle (`_ro`), SMTP sink & `@axe-core/playwright` WCAG 2.1 AA specs | Playwright TypeScript, Kombajn Fixture Protocol v2 |

---

## Quick Start (Local Development)

### Prerequisites
- [**.NET 11 SDK**](https://dotnet.microsoft.com/download) (`net11.0`)
- [**PostgreSQL 16 or 17**](https://www.postgresql.org/download/)
- *(Optional)* **Node.js 20+** — only when rebuilding TailwindCSS or running Playwright E2E locally

### Run in 4 Steps (Zero Cloud Credentials Required)

```bash
# 1. Clone the repository
git clone https://github.com/DamianTarnowski/SportRental.git
cd SportRental

# 2. Restore packages (verifies NuGet lockfiles & SHA-256 hashes of pinned Ziarno packages)
dotnet restore SportRentalHybrid.sln

# 3. Configure local secrets via user-secrets (never edit tracked appsettings.json)
dotnet user-secrets --project SportRental.Admin set "ConnectionStrings:DefaultConnection" "Host=localhost;Port=5432;Database=sportrental_dev;Username=postgres;Password=postgres"
dotnet user-secrets --project SportRental.Admin set "Jwt:SigningKey" "dev-only-local-jwt-signing-key-minimum-32-chars!"
dotnet user-secrets --project SportRental.Admin set "Admin:DevPassword" "DevPass2026!Strong"

# 4. Apply EF Core migrations & launch the unified web host
dotnet ef database update --project SportRental.Infrastructure --startup-project SportRental.Admin
dotnet run --project SportRental.Admin --urls "http://localhost:5001"
```

Open:
- `http://localhost:5001/home` — Public Marketplace (`Static SSR` + `InteractiveAuto`)
- `http://localhost:5001/products` & `http://localhost:5001/map` — Equipment Catalog & Poland Map
- `http://localhost:5001/Account/Demo` — **One-Click Ephemeral Demo Rental Shop** (pre-seeded inventory, calendar & dashboard; outbound SMS/email hard-suppressed)
- `http://localhost:5001/swagger` — OpenAPI Explorer (`Development` environment)
- `http://localhost:5001/health` — Database & Liveness Probe

---

## Testing & Deterministic Quality Gate

```bash
# Solution build (0 errors, 0 warnings enforced)
dotnet build SportRentalHybrid.sln -c Release

# Client bUnit & contract suite (140 tests)
dotnet test SportRental.Client.Tests -c Release

# Admin, API, PostgreSQL 17, Stripe, KSeF FA(3), Ziarno & security suite (782+ tests)
export SR_TEST_DB="Host=localhost;Port=5432;Database=sportrental_test;Username=postgres;Password=postgres"
dotnet test SportRental.Admin.Tests -c Release
```

Every production release must pass **`kombajn gate` (`exit code 0`)** defined in [`kombajn.toml`](kombajn.toml):
- **Zero flaky tolerance:** `retries = 0`; any runtime skip, `test.fail()`, console/page error, unhandled server `app_error`, or missing required test case fails the gate.
- **Independent Oracles:** E2E tests verify state directly via a read-only PostgreSQL role (`KOMBAJN_ORACLE_*`) across `public` and `ziarno_usage` schemas and inspect captured MIME emails via `KOMBAJN_MAIL_URL`.
- **Accessibility Enforcement:** `@axe-core/playwright` audits public and partner views in Light and Dark modes (`0` WCAG 2.1 AA violations) alongside `320px` narrow-viewport reflow checks.

---

## Documentation Map

| Core Engineering Docs | Operations, Security & Setup |
|---|---|
| [**Engineering Case Study (`CASE_STUDY.md`)**](CASE_STUDY.md) — Deep-dive into concurrency, security & architecture evolution | [**Security Policy & ASVS L2 (`SECURITY.md`)**](SECURITY.md) — Threat controls, Key Vault secrets & OWASP ASVS L2 audit reports |
| [**Visual & Feature Showcase (`docs/SHOWCASE.md`)**](docs/SHOWCASE.md) — Complete walkthrough of Marketplace & Partner capabilities | [**Azure Linux Deployment (`doc/AZURE_DEPLOYMENT.md`)**](doc/AZURE_DEPLOYMENT.md) — Single-host Linux App Service + Managed Identity rollout |
| [**System Architecture (`doc/ARCHITECTURE.md`)**](doc/ARCHITECTURE.md) — Component boundaries, tenancy, storage & security mechanisms | [**Custom Domain & TLS (`doc/setup/CUSTOM_DOMAIN_SETUP.md`)**](doc/setup/CUSTOM_DOMAIN_SETUP.md) — Canonical `301` host, Managed SSL, Stripe & OAuth callbacks |
| [**REST API Reference (`doc/API_DOCUMENTATION.md`)**](doc/API_DOCUMENTATION.md) — Endpoints, rate limits, webhooks & auth policies | [**Stripe Sandbox & Connect (`doc/setup/STRIPE_SANDBOX_GUIDE.md`)**](doc/setup/STRIPE_SANDBOX_GUIDE.md) — Card, BLIK, Przelewy24 & webhook setup |
| [**Developer Guide (`doc/DEVELOPER_GUIDE.md`)**](doc/DEVELOPER_GUIDE.md) — Local setup, EF migrations, Tailwind & coding conventions | [**Azure Key Vault (`doc/setup/AZURE_KEY_VAULT_SETUP.md`)**](doc/setup/AZURE_KEY_VAULT_SETUP.md) · [**Azure Blob (`doc/setup/AZURE_BLOB_STORAGE_SETUP.md`)**](doc/setup/AZURE_BLOB_STORAGE_SETUP.md) |
| [**Testing Guide (`doc/TESTING_GUIDE.md`)**](doc/TESTING_GUIDE.md) — xUnit, bUnit, Playwright E2E & Kombajn gate guide | [**SMTP Email (`doc/setup/ONET_EMAIL_SETUP.md`)**](doc/setup/ONET_EMAIL_SETUP.md) · [**SMSAPI (`doc/SMSAPI_INTEGRATION.md`)**](doc/SMSAPI_INTEGRATION.md) · [**Mikr.us VPS (`doc/setup/MIKRUS_DEPLOYMENT.md`)**](doc/setup/MIKRUS_DEPLOYMENT.md) |
| [**Ziarno & Kombajn Dogfooding Report**](doc/FEEDBACK_ZIARNO_KOMBAJN_2026-11-17.md) — Production AI & QA SDK integration lessons | [**Partner User Manual (PL)**](docs/sportrental-instrukcja-wypozyczalnia.md) · [**Quickstart**](docs/QUICKSTART.md) · [**Roadmap**](doc/ROADMAP.md) · [**Changelog**](CHANGELOG.md) |

---

## Security & Public Repository Hygiene

- **Zero Secrets in Git:** Tracked `appsettings*.json` files contain empty placeholders (`"KeyVault": { "Url": "" }`). Production secrets load exclusively from **Azure Key Vault** via `DefaultAzureCredential`; local development uses `dotnet user-secrets` or environment variables.
- **Automated Hygiene Regression Suite:** `SportRental.Admin.Tests` continuously verifies that tracked configuration files remain secret-free and that all documentation links and screenshots resolve cleanly.
- Please review [**SECURITY.md**](SECURITY.md) and the [**OWASP ASVS L2 Reports**](doc/security/ASVS_STATUS_UPDATE_2026-05.md) for full threat-model coverage.

---

## Author & Licensing

- **Author & Lead Architect:** [**Damian Tarnowski**](https://github.com/DamianTarnowski)
- **License:** Proprietary — All Rights Reserved ([`LICENSE`](LICENSE) · [`COMMERCIAL_LICENSE.md`](COMMERCIAL_LICENSE.md)). Source code is published publicly for **architectural review, portfolio evaluation, and security auditing**. Commercial deployment, redistribution, or derivative SaaS hosting requires a written commercial license via [GitHub (`@DamianTarnowski`)](https://github.com/DamianTarnowski).
