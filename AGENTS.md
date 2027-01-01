# AGENTS.md — SportRental

Single source of truth for AI coding agents (Claude Code, Codex, Cursor, Copilot, Windsurf, …).
**Read this before making assumptions about the stack, architecture, or conventions** — docs elsewhere
in the repo have drifted in the past; this file is kept in sync with the code. The repo is **public**,
so this file contains no secrets or private infrastructure names.

## What this is
Multi-tenant SaaS for **sport-equipment rental businesses** (PL market). One deployment serves many
tenants (rental shops); each tenant is isolated via EF Core global query filters on `TenantId`.

## Tech stack (verified against `Directory.Build.props` & `Directory.Packages.props` — keep exact)
- **Runtime:** .NET 11 (`net11.0`), `LangVersion=latest` (`Directory.Build.props`), Central Package
  Management (`Directory.Packages.props`) with NuGet lock files (`RestorePackagesWithLockFile=true`).
- **Frontend:** Unified **Blazor Web App** hosted by `SportRental.Admin` (`AddRazorComponents` with
  `InteractiveServer` + `InteractiveWebAssembly`):
  - **Static SSR** for public informational and Identity pages (`/`, `/home`, `/terms`, `/privacy`,
    `/checkout/cancel`, `/not-found`, `/Error`, `/Account/*`).
  - **`InteractiveAuto`** for public marketplace pages and shell components (`SportRental.Client`:
    `/products`, `/products/{id}`, `/cart`, `/checkout`, `/checkout/success`, `/my-rentals`, `/profile`,
    `/reviews`, `/map`, `/contact`, `/select-tenant`, `/guest-access`, `/login`, `/register`).
  - **`InteractiveServer`** for the partner admin panel (`/dashboard`, `/admin/*`).
  - **MudBlazor `9.14.0`** (aligned across Admin, Client, and Shared) + **`CodeBeam.MudBlazor.Extensions` `9.14.0`**
    (`MudComboBox`, `MudLoadingButton`, `MudChipField`) + **`Heron.MudCalendar` `4.1.0`** + **`MudBlazor.Translations` `3.7.0`**
    + **`MudBlazor.FontIcons.MaterialSymbols` `1.5.0`** (all CSS/JS/fonts self-hosted, zero Google Fonts CDN) + TailwindCSS
    + RentSpot Design System v2 (Coral `#C83645` + Deep Navy `#1B2350`, WCAG 2.1 AA light & dark modes + `320px` reflow).
    SignalR with authenticated tenant verification.
- **Data:** **EF Core `10.0.16`** + **Npgsql `10.0.2`** / **`Npgsql.EntityFrameworkCore.PostgreSQL` `10.0.1`** →
  **PostgreSQL**. `ApplicationDbContext` enforces fail-closed multi-tenancy: querying tenant data before
  `RequireTenant` (or explicit `EnableSystemCrossTenantAccess` for system-wide operations) throws
  `MissingTenantScopeException`. Prefer `CreateTenantDbContextAsync` / `CreateSystemDbContextAsync`.
- **AI & Quality Gate:** **Ziarno `0.1.0-eduedu.55`** (pinned SHA-256 12-package closure in `nuget/pakiety.props` +
  `ziarno-packages/` supplied by the upstream Ziarno project; chat, typed `ExtractAsync<T>` product assistant and goods reader, `[ZiarnoTool]` / `Toolbox`
  with `UntrustedData`, `Ziarno.Blazor` `<ZiarnoPageContext>` across 100% of partner/admin views, `Ziarno.Polish`,
  `Ziarno.Usage.PostgreSql` multi-instance ledger & budgets in `Europe/Warsaw` with `ModelTransportAttempts`, and voice realtime
  on `gpt-6.1-sol-eu` / `gpt-6-luna-eu` without custom `temperature`; per-tenant `AiWriteMode.Suggest` vs `AutoExecute` with
  audit logging, a confirmation button in the chat and one-click undo from `AiChanges`) + **Kombajn `0.1.0-dev.560.gcefe707`** (`Kombajn.AspNetCore`, `Kombajn.EntityFrameworkCore`,
  `Kombajn.Blazor`, `Kombajn.Blazor.WebAssembly`, `Kombajn.AI` bridged via `KombajnAiUsageBridge`, `mail = "sink"`,
  `_ro` SQL oracle, `ReportRefusal`, and `[database.upgrade]`).
- **Integrations:** Stripe.net `49.0.0` (Checkout Sessions with `card` + `blik` + `p24` for `PLN`, optional Stripe Connect
  Express per-tenant `TransferData` + `ApplicationFeeAmount`, and PaymentIntents; external Stripe HTTP calls run
  outside `Serializable` DB transactions with `PostgresSerializationRetry` on `40001`/`40P01`), Druk
  `0.2.0-preview.4` (PDF/A-2b contracts, immutable seller+buyer B2B/B2C VAT invoices & label sheets with embedded `Outfit` fonts and
  Liberation Sans as fallback; `Druk.Images` draws the Code 128 barcodes) + full
  **KSeF 2.0 API (`v2.10.0`)** client/submission/polling/private UPO archive + KSeF FA(3) XML & UTF-8 BOM CSV export),
  signed revocable iCal `.ics` (RFC 5545) calendar feeds, SMSAPI.pl `2.2.1` (SMS), MailKit `4.16.0` (SMTP email), Azure.Identity
  `1.16.0` + Azure.Storage.Blobs `12.25.1` + Key Vault config provider `1.4.0`, Kadr
  `1.0.0` (product photos & logos: EXIF, sRGB, metadata removal, WebP), Takt `0.1.0-preview.7` (reads recordings) and Skan `1.0.0` (reads PDF, Office, CSV and XML files;
  built from its `v1.0.0` tag and pinned by SHA-256 in `own-packages/` until it is on nuget.org). SkiaSharp is a test dependency only. Native `.NET 11` **Zstandard (`zstd`)** response
  compression + request decompression + `System.Threading.Lock` enabled in host.
- **Tests:** xUnit `2.9.3` + bUnit `2.15.2` + AwesomeAssertions `9.6.0` + Testcontainers.PostgreSql `4.16.0` +
  Playwright E2E (`tests/e2e` TypeScript + axe-core WCAG AA, plus Kombajn gate `kombajn.toml`).

## Solution layout & architecture reality (this trips up agents)
`SportRentalHybrid.sln` contains **6 projects**: `SportRental.Admin`, `SportRental.Admin.Tests`,
`SportRental.Client`, `SportRental.Client.Tests`, `SportRental.Shared`, `SportRental.Infrastructure`.

- **`SportRental.Admin`** (Blazor Web App host, AssemblyName `SportRental`) is the whole web host: it renders
  Static SSR pages, InteractiveServer admin views, **hosts the REST API and SignalR hubs in-process**
  (`MapSportRentalApi` / `MapControllers` + JWT bearer alongside Identity cookies, returning `401`/`403` for
  `/api/*`), **and serves `SportRental.Client` via native Blazor Web App `InteractiveAuto`** (legacy `/_client/*`
  URLs redirect safely to root paths). There is **no separate API service running**.
- **`SportRental.Client`** = Razor components, pages, layouts, and client services rendered via `InteractiveAuto`
  (with full server/WASM DI parity via `ServerClientHttpHandler` + `window.srBrowserFetch`).
- **`SportRental.Infrastructure`** = EF Core `ApplicationDbContext`, domain entities, tenancy guards, migrations.
- **`SportRental.Shared`** = shared DTOs, contracts, legal metadata, and reusable Razor components.
- **`_DEPRECATED_SportRental.Api/`** is legacy/gitignored; retired `SportRental.Api`, `MediaStorage`, and `Backend`
  projects were removed from the solution and workspace (files go straight to Azure Blob or local storage).
- `SportRental.DbTool/` is a standalone CLI DB inspector outside the `.sln`; all E2E tests live in `tests/e2e` (TypeScript Playwright). Any local gitignored scratch folders (`DbQuery/`, `TempHasher/`, `Sport Rental old project/`) are not part of the solution.

## Build · run · test
```bash
dotnet restore SportRentalHybrid.sln --locked-mode                    # use the SDK from global.json
dotnet build SportRentalHybrid.sln -c Release --no-restore -warnaserror
dotnet run --project SportRental.Admin --urls http://localhost:5001  # unified Blazor Web App + REST API (+ Swagger in Dev)
dotnet test SportRental.Client.Tests                                 # Client bUnit & contract tests
dotnet test SportRental.Admin.Tests --filter "Category!=RequiresLiveServices&Category!=RequiresLiveDb"  # Admin/API/Postgres
```
- The 2 in-sln xUnit projects total **1391 required tests** (`SportRental.Admin.Tests` + `SportRental.Client.Tests`),
  and the Kombajn quality gate enforces **1534 required cases** (`289` Client + `1102` Admin/Postgres + `143`
  Playwright E2E + `@axe-core/playwright` WCAG AA in `tests/e2e`, defined in `kombajn.toml`).
- **Environment for tests/dev (never hardcode these):**
  - `SR_TEST_DB` — test PostgreSQL cluster connection for a disposable database (requires CREATEDB).
  - Kombajn supplies its own isolated database. Without either database configuration, the legacy Testcontainers path is opt-in only (`SR_TEST_USE_CONTAINERS=1`).
  - `SR_TEST_GMAIL_APP_PASSWORD` — Gmail app-password for the live email E2E test (`Category=RequiresLiveServices`).
  - `Admin:DevPassword` (user-secrets/env) — dev superadmin seed password; without it the seed is skipped.

## Conventions & HARD RULES
- **Secrets:** the repo is **public**. **Never** put secrets, tokens, passwords, or connection strings in
  code, tests, `appsettings*.json`, or docs. All secrets come from **Azure Key Vault** via
  `DefaultAzureCredential` (the config provider maps `--` → `:`, e.g. `Email--Smtp--Password`). Locally
  use user-secrets / environment variables.
- **No CI / no GitHub Actions.** Build, test, and deploy are done outside GitHub Actions. Do not add
  `.github/workflows`, `act`, `husky`, or similar — this is a deliberate choice.
- **No Docker by default.** Use native service installs (or Azure managed services); do not add
  Dockerfiles / docker-compose without asking.
- **Search visibility** is the shop owner's decision (`Tenant.SearchVisible`: `null` = shop page reachable by link but `noindex`, its gear pages indexed as before, `true` = listed in
  `/sitemap.xml`, IndexNow and schema.org data, `false` = `noindex` everywhere). Never enable it for a shop, never invent data for structured
  markup, and keep demo tenants out. Every new public read on an SSR page must also be handled in `ServerClientHttpHandler`.
- **Public MCP server** (`/mcp`, `AssistantTools`) is anonymous and read-only, and sees only shops with `SearchVisible == true`. Never add a tool
  that writes, books, pays, or returns customer data.
- **Customers shared between shops:** decide access with `CustomerLinks` (`CustomersServedBy`, `IsSharedCustomerAsync`). Buying goods gives a shop only
  contact and invoice data. `IgnoreQueryFilters()` lifts the tenant filter from the *whole* query, so never embed such a query in a filtered one.
- **Number inputs** use `NumberField<T>` (`SportRental.Shared`), never `MudNumericField`, which silently turns an unreadable entry into `0`.
  Text search goes through `PolishSearch`, so it matches with and without Polish diacritics.
- **QR codes are disabled in the UI** (security, since 2026-04) and replaced by **Code 128 barcodes**
  (`BarcodeGenerator`). QR generators still exist in code for backward compatibility — don't reintroduce QR in the UI.
- **Demo tenants** (`Tenant.IsDemo`) must **never send real SMS/email**. `DemoAware{Sms,Email}Sender`
  suppress-and-log in request scope; the background `RentalReminderService` explicitly skips demo tenants.
- **AI write-actions** (`WriteToolService`) are **configurable per tenant** (`Tenant.AiWriteMode`: `Suggest`
  with server-verified confirmation vs `AutoExecute`) with an `IAuditLogger` trail, and default to latest
  `gpt-6.1-sol-eu` / `gpt-6-luna-eu` models without custom `temperature`.
- **Language:** the maintainer communicates in **Polish** — write commit messages and user-facing prose in
  Polish; keep code, identifiers, and this file in English.

## Deployment (model only — specific resource names are in the maintainer's private notes)
- Hosted on **Azure App Service (Linux)**. Deploy is **manual** (Visual Studio Publish / `az webapp deploy`)
  from local `main` — local `main` is the source of truth. Publish uses `--runtime linux-x64` (`--self-contained true`
  when the target App Service host runtime lags behind `.NET 11`, or `--self-contained false` when `.NET 11` is preinstalled).
- Secrets via **Azure Key Vault** + `DefaultAzureCredential`; **PostgreSQL** (Azure Database for PostgreSQL,
  a shared server); EF migrations run at startup. DataProtection keys persist under `/home/data`.
- **Legacy (do not target):** the older Windows App Service and the Azure Static Web Apps client hosting are deprecated.
  Current prod is the unified Linux App Service above.

## Notifications
- **Email:** MailKit SMTP, active only when `Email:Smtp:Enabled=true` (otherwise a silent `NoOpEmailSender`).
- **SMS:** routed by `SmsSenderRouter` on `Sms:Provider` → SMSAPI.pl / SerwerSMS / Console. Disabled sends
  log `[SMS-DISABLED]`.
- **Reminders:** `RentalReminderService` (5-min timer) — daily rentals get a 24h-before reminder, hourly a
  30-min-before; a **final 30-min-before-return reminder** goes out by **email + SMS**. Demo tenants skipped.

## Common gotchas
- PostgreSQL: `sr_user` may not own tables; `ALTER TABLE` migrations can fail — fix once with
  `REASSIGN OWNED BY pgadmin TO sr_user`.
- Time zones: always use `PolishTimeZone` / `PolishRentalTime` (`Europe/Warsaw`) for rental boundary logic —
  never call `.ToLocalTime()` on server timestamps.
- Pinned Ziarno feed: `nuget/pakiety.props` verifies SHA-256 hashes of every `.nupkg` in `ziarno-packages/`
  before restore/build (`VerifyPinnedZiarnoPackages`).

## Where to look next
`README.md` (overview) · `CASE_STUDY.md` · `doc/adr/README.md` · `docs/SHOWCASE.md` · `doc/ARCHITECTURE.md` ·
`doc/DEVELOPER_GUIDE.md` · `doc/API_DOCUMENTATION.md` · `doc/TESTING_GUIDE.md` · `doc/PRODUCTION_GO_LIVE_CHECKLIST.md` ·
`doc/FEEDBACK_ZIARNO_KOMBAJN_2026-11-17.md` · `SECURITY.md` · `doc/setup/*` (Key Vault, Blob, SMTP, Stripe, Custom Domain).

## Kombajn: E2E tests & release gate

`SportRental` is verified by **Kombajn** (`kombajn.toml`): a strict, zero-retry release gate.

- E2E specs import `test`, `expect`, `expectRefusal`, `act`, `interactive`, `settle` from `tests/e2e/kombajn-fixture.mjs` (managed by `kombajn sync`), never directly from `@playwright/test`. Use `interactive`, `act`, or `settle` instead of `waitForTimeout`; post-render async work is signaled via `KombajnBusy`.
- Any runtime skip, retry (`retries: 0`), `flaky`, `test.fail()`, zero-test suite, or missing artifact fails the gate.
  - Update the required-cases catalog (`scripts/qa/*-required.txt`) in the same commit as test additions/renames.
  - Exclude live-service tests via selection (`testIgnore`, `grep`, `--filter`) and declare them with a reason in `kombajn.toml` (`[[suites.<n>.exclude]]`).
- Declare expected business refusals via `expectRefusal('<code_id>')`. Any unhandled `app_error` in the report is an application bug to fix, never suppress.
- Test isolation: synthetic seed data only; URLs from `KOMBAJN_BASE_URL`; database assertions via the read-only `_ro` role (`KOMBAJN_ORACLE_*`); email assertions via `KOMBAJN_MAIL_URL`.
- Gate execution: `kombajn provenance record` followed by `kombajn gate` (`0` = pass, `1` = fail, `3` = `unverified`, `2` = config error). Do not weaken assertions, required-case catalogs, or exclusions without maintainer approval, and do not hand-edit `tests/e2e/kombajn-fixture.mjs`.
