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
- **Data:** **EF Core `10.0.15`** + **Npgsql `10.0.2`** / **`Npgsql.EntityFrameworkCore.PostgreSQL` `10.0.1`** →
  **PostgreSQL**. `ApplicationDbContext` enforces fail-closed multi-tenancy (`RequireTenant`, or explicit
  `EnableSystemCrossTenantAccess` for system-wide operations).
- **AI & Quality Gate:** **Ziarno `0.1.0-eduedu.55`** (pinned SHA-256 12-package closure in `nuget/pakiety.props` +
  `ziarno-packages/` via `tools/dostarcz-paczki.ps1`; chat, typed `ExtractAsync<T>` product assistant, `[ZiarnoTool]` / `Toolbox`
  with `UntrustedData`, `Ziarno.Blazor` `<ZiarnoPageContext>` across 100% of partner/admin views, `Ziarno.Polish`,
  `Ziarno.Usage.PostgreSql` multi-instance ledger & budgets in `Europe/Warsaw` with `ModelTransportAttempts`, and voice realtime
  on `gpt-6.1-sol-eu` / `gpt-6-luna-eu` without custom `temperature`; per-tenant `AiWriteMode.Suggest` vs `AutoExecute` with
  audit logging) + **Kombajn `0.1.0-dev.560.gcefe707`** (`Kombajn.AspNetCore`, `Kombajn.EntityFrameworkCore`,
  `Kombajn.Blazor`, `Kombajn.Blazor.WebAssembly`, `Kombajn.AI` bridged via `KombajnAiUsageBridge`, `mail = "sink"`,
  `_ro` SQL oracle, `ReportRefusal`, and `[database.upgrade]`).
- **Integrations:** Stripe.net `49.0.0` (Checkout Sessions with `card` + `blik` + `p24` for `PLN`, optional Stripe Connect
  Express per-tenant `TransferData` + `ApplicationFeeAmount`, and PaymentIntents; external Stripe HTTP calls run
  outside `Serializable` DB transactions with `PostgresSerializationRetry` on `40001`/`40P01`), QuestPDF
  `2025.7.2` (contracts & immutable-buyer B2B/B2C VAT invoices with embedded `Outfit` fonts + KSeF FA(3) XML & UTF-8 BOM CSV export),
  signed revocable iCal `.ics` (RFC 5545) calendar feeds, SMSAPI.pl `2.2.1` (SMS), MailKit `4.16.0` (SMTP email), Azure.Identity
  `1.16.0` + Azure.Storage.Blobs `12.25.1` + Key Vault config provider `1.4.0`, BarcodeLib `3.0.2` +
  SkiaSharp `2.88.9` (MIT — image variants & Code 128 barcodes).
- **Tests:** xUnit `2.9.3` + bUnit `2.15.2` + FluentAssertions `8.7.1` + Testcontainers.PostgreSql `4.16.0` +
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
dotnet build SportRentalHybrid.sln -c Release                        # solution build (0 errors, 0 warnings expected)
dotnet run --project SportRental.Admin --urls http://localhost:5001  # unified Blazor Web App + REST API (+ Swagger in Dev)
dotnet test SportRental.Client.Tests                                 # Client bUnit & contract tests
dotnet test SportRental.Admin.Tests                                  # Admin/API/Postgres/Ziarno/Kombajn xUnit tests
```
- The 2 in-sln xUnit projects total **922+ tests** (`SportRental.Admin.Tests` + `SportRental.Client.Tests`),
  and the Kombajn quality gate enforces **1022 required cases** (`140` Client + `782` Admin/Postgres + `100`
  Playwright E2E + `@axe-core/playwright` WCAG AA in `tests/e2e`, defined in `kombajn.toml`).
- **Environment for tests/dev (never hardcode these):**
  - `SR_TEST_DB` — connection string for live-DB integration tests (PostgreSQL).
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
`README.md` (overview) · `doc/ARCHITECTURE.md` · `doc/DEVELOPER_GUIDE.md` · `doc/API_DOCUMENTATION.md` ·
`doc/TESTING_GUIDE.md` · `doc/FEEDBACK_ZIARNO_KOMBAJN_2026-11-17.md` · `CASE_STUDY.md` · `doc/setup/*` (Key Vault, Blob, SMTP, Stripe, Custom Domain).

<!-- kombajn:begin agent-docs Kombajn agent-docs 1, szablon 9ff9ee3eee48 (zarządza kombajn sync; zmiany ręczne zostaną nadpisane) -->
## Kombajn: testy E2E i bramka

Apkę sportrental testuje Kombajn: bramka na R620 ze ścisłym werdyktem. Ta sekcja i skill `.claude/skills/kombajn/SKILL.md`
pochodzą z `kombajn sync --agent-docs`; pełny przewodnik: repo Kombajnu, `docs/podlaczenie-apki.md`.

- Testy importują `test`, `expect`, `expectRefusal`, `act`, `interactive`, `settle` z kopii fixture'a `tests/e2e/kombajn-fixture.mjs`,
  nie z `@playwright/test`. Zamiast `waitForTimeout`: `interactive`, `act` albo `settle`; pracę apki po renderze zgłasza
  `KombajnBusy`.
- Porażką bramki są: skip w trakcie testu, retry, `flaky`, `test.fail()`, zero testów, brak artefaktu.
  - W konfiguracji Playwrighta `retries: 0`.
  - Katalog wymaganych przypadków zmieniasz w tym samym commicie co testy.
  - Testu, którego przebieg nie ma uruchamiać, nie pomijasz w kodzie: wykluczasz go przy wyborze (`testIgnore`, `grep`)
    i deklarujesz z powodem w `kombajn.toml` (`[[suites.<n>.exclude]]`).
- Oczekiwaną odmowę biznesową deklarujesz przez `expectRefusal('<kod>')`. `app_error` w raporcie to błąd apki: naprawiasz
  apkę, nie wyciszasz błędu w teście.
- Dane:
  - tylko syntetyczny seed, nigdy produkcja;
  - adresy tylko od bramki (`KOMBAJN_BASE_URL`);
  - baza tylko rolą `_ro` (`KOMBAJN_ORACLE_*`), poczta przez `KOMBAJN_MAIL_URL`.
- Bramkę uruchamiasz na R620: `kombajn provenance record`, potem `kombajn gate`.
  - Kody wyjścia: 0 pass, 1 fail, 3 `unverified` (to nie jest zielono), 2 błąd konfiguracji.
  - Strażnika dysków nie obchodzisz.
- Wyroczni (asercji, katalogu, wykluczeń) nie osłabiasz bez zgody właściciela apki. Kopii fixture'a, tej sekcji i skilla
  nie edytujesz ręcznie: zmienia je tylko `kombajn sync`.
<!-- kombajn:end agent-docs -->
