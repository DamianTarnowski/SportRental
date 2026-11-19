# SportRental (`RentSpot`) — Visual & Engineering Showcase

## Elevator Pitch

**SportRental (`RentSpot`)** is a production-grade, multi-tenant B2B2C SaaS platform built on **`.NET 11`** for sport-equipment rental businesses (ski, snowboard, bikes, SUP, kitesurfing, kayaks). A single unified **Blazor Web App** process (`Static SSR` + `InteractiveAuto` + `InteractiveServer` + Minimal APIs + SignalR) powers both a nationwide consumer marketplace and a full back-office operations suite — featuring fail-closed PostgreSQL 17 multi-tenancy, lock-free **Stripe Checkout & Connect** (`card`, **BLIK**, **Przelewy24**), live-verified **KSeF 2.0 (`v2.10.0`)** & FA(3) VAT invoicing with UPO archiving, native `.NET 11` **Zstandard (`zstd`)** compression, signed revocable **iCal (`.ics`)** feeds, and an auditable **Ziarno AI** operations copilot, all guarded by **1,039 deterministic tests** in the **Kombajn** release gate.

---

## 1. Consumer Marketplace (`Static SSR` + `InteractiveAuto`)

### Landing & Instant Discovery (`Static SSR`)
Fast first-paint server rendering with semantic OpenGraph/canonical metadata, zero external font/icon CDNs, and direct category deep-links into the catalog.

<img src="screenshots/01-hero-marketplace-light.png" alt="RentSpot Public Landing Page" width="100%" />

### Faceted Catalog in Light & Dark Themes (`InteractiveAuto`)
Real-time filtering across voivodeship, city, rental partner, category chips, price range, and live stock availability — rendered seamlessly across Server and WebAssembly via `ServerClientHttpHandler` and `BrowserCredentialsHandler`.

| Light Theme (RentSpot DS v2) | Dark Theme (WCAG 2.1 AA Verified) |
| :---: | :---: |
| <img src="screenshots/02-catalog-marketplace-light.png" alt="Marketplace Catalog Light" width="100%" /> | <img src="screenshots/03-catalog-marketplace-dark.png" alt="Marketplace Catalog Dark" width="100%" /> |

### Interactive Poland Rental Map & Mobile-First Experience (`390×844` & `320px` Reflow)
Self-hosted `Leaflet 1.9.4` geolocation search alongside a dedicated mobile-first card layout with zero horizontal overflow down to `320px` viewport width.

| Nationwide Rental Map (`/map`) | Mobile Dark Mode (`390×844` @2x) |
| :---: | :---: |
| <img src="screenshots/04-map-locations-light.png" alt="Poland Rental Map" width="100%" /> | <img src="screenshots/10-mobile-marketplace-dark.png" alt="Mobile Marketplace Dark Mode" width="50%" /> |

---

## 2. Partner Operations Suite (`InteractiveServer` + `MudBlazor 9.14`)

### Real-Time Operational Dashboard (Light & Dark)
Live KPIs in `Europe/Warsaw` (`PolishTimeZone`), pending pickups/returns, unpaid reservation alerts, unsigned contract counters, and an interactive intraday timeline (`Oś dnia`) updated via tenant-verified SignalR groups.

| Partner Dashboard (Light) | Partner Dashboard (Dark) |
| :---: | :---: |
| <img src="screenshots/05-partner-dashboard-light.png" alt="Partner Dashboard Light" width="100%" /> | <img src="screenshots/06-partner-dashboard-dark.png" alt="Partner Dashboard Dark" width="100%" /> |

### Reservation Schedule (`Heron.MudCalendar`) & Signed Revocable iCal (`.ics`)
Day/Week/Month/Planner views paired with a cryptographically signed (`IDataProtector` + `Tenant.IcalFeedVersion`), one-click revocable **RFC 5545 `.ics`** calendar feed for Google Calendar, Apple Calendar, and Outlook — with strict customer PII minimization.

<img src="screenshots/07-heron-calendar-ical-light.png" alt="Heron Calendar and Signed iCal Subscription" width="100%" />

### Settlements, Deposits, Immutable-Buyer VAT PDF & KSeF FA(3) XML
Unified ledger for cash, card, **BLIK**, **Przelewy24**, and Stripe deposits, one-click QuestPDF VAT invoice generation (`FV/{YYYY}/{NNNN}` with frozen Art. 106e buyer snapshots), structured **KSeF FA(3) XML (`1-0E`)** export, and formula-injection-safe UTF-8 BOM CSV sales registers.

<img src="screenshots/08-invoices-ksef-fa3-light.png" alt="Payments, Deposits, VAT PDF and KSeF FA(3) XML" width="100%" />

### Auditable AI Copilot & Multi-Instance Cost Governance (`Ziarno`)
Per-tenant write-action policy (`AiWriteMode.Suggest` with server-side SHA-256 proposal verification vs `AutoExecute`), atomic daily/monthly USD budgets in PostgreSQL (`ziarno_usage` in `Europe/Warsaw`), `<ZiarnoPageContext>` awareness across 100% of partner screens, and WebRTC Realtime voice (`gpt-6-luna-eu`).

<img src="screenshots/09-ai-assistant-budgets-light.png" alt="Ziarno AI Governance, Budgets and Copilot" width="100%" />

---

## 3. Capability Matrix

| Domain Area | Production Implementation | Engineering Highlights |
|---|---|---|
| **Multi-Tenancy** | `ApplicationDbContext.RequireTenant` + `37` global query filters | `RequireTenant` fails closed (`UnauthorizedAccessException` on empty tenant), `0` EF Core `10622` warnings, isolated `/Account/Demo` sandboxes |
| **Inventory & Concurrency** | `ReservationHold` TTL + `RentalLifecycleService` + `PriceRule` | PostgreSQL `IsolationLevel.Serializable` with jittered `40001`/`40P01` retries (`PostgresSerializationRetry`) |
| **Payments & Connect** | `Stripe.net 49.0.0` (`card`, `blik`, `p24` in `PLN`) + Connect Express | External HTTP calls execute outside DB transactions; `Stripe-Signature` HMAC + `System.Text.Json` webhook; async P24 handling |
| **Tax, Legal & KSeF 2.0** | QuestPDF contracts & B2B/B2C VAT invoices + `KsefV2ApiClient` + `KsefSubmissionService` | `pg_advisory_xact_lock` + atomic `ON CONFLICT DO UPDATE` invoice counters, frozen seller & buyer snapshots, MF **KSeF 2.0 (`v2.10.0`)** live-verified API + FA(3) XSD + private UPO XML |
| **Media & Barcodes** | `SkiaSharp 2.88.9` (MIT) + `BarcodeLib 3.0.2` + `Croppie 2.6.5` | Responsive `w400`/`w800`/`w1280` variants, `_private` PDF/UPO storage behind `ITimeLimitedDataProtector`, Code 128 labels (QR disabled) |
| **AI & Voice (`Ziarno`)** | `gpt-6.1-sol-eu` + `gpt-6-luna-eu` + 21 tools (`3` `[ZiarnoTool]` + `18` domain) | Pinned SHA-256 local feed, `<tool_data>` fencing + `IInjectionGuard`, PostgreSQL USD budgets, GDPR `AnonymizeUserAsync` |
| **Quality Gate (`Kombajn`)** | `1,039` required cases (`xUnit` + `bUnit 2.15.2` + `Playwright`) | `retries = 0`, `--upgrade-from` migration verification, read-only SQL oracle (`_ro`), loopback SMTP sink, paired `ReportRefusal`, `@axe-core/playwright` WCAG 2.1 AA |

---

## 4. 10-Minute Live Technical Walkthrough

1. **Zero-Config Ephemeral Sandbox (1 min):** Navigate to `/Account/Demo` — provisions an isolated demo rental shop with realistic inventory, calendar bookings, and KPIs while hard-blocking real SMS/email egress via `DemoAware{Email,Sms}Sender`.
2. **Consumer Marketplace & Holds (3 min):** Open `/products` and `/map`, toggle Light/Dark mode, add items from multiple rental locations to the cart, apply a seasonal `PriceRule` / `DiscountCode` / `Voucher`, and inspect the `Serializable` `ReservationHold` lock + Stripe Checkout session (`card` / `BLIK` / `Przelewy24`).
3. **Counter Operations & Code 128 Barcodes (2 min):** Switch to `/dashboard` and `/admin/equipment-handling`, scan or enter a **Code 128** equipment barcode to issue gear, and observe instant SignalR updates on the partner dashboard.
4. **VAT Invoicing, KSeF FA(3) & iCal (2 min):** Open `/admin/payments` to download a B2B VAT PDF (`Outfit` embedded typography) and export XSD-validated **KSeF FA(3) XML**, then rotate the signed **`.ics`** subscription token on `/admin/schedule`.
5. **AI Governance & Security Controls (2 min):** Open `/admin/ai-settings` to inspect atomic `Europe/Warsaw` USD spend counters, test `AiWriteMode.Suggest` human-in-the-loop confirmation in the floating copilot, and review the audit trail.

---

## 5. Architecture & Portfolio Talking Points

- **Why consolidate into a single `.NET 11` Blazor Web App?** Eliminates cross-service deployment skew, CORS preflight latency, and duplicate auth middleware while letting public SEO pages render via `Static SSR`, interactive shopping run in `InteractiveAuto`, and complex back-office grids run over `InteractiveServer`.
- **How is double-booking prevented under flash-sale load without stalling PostgreSQL?** Short, pure-SQL `Serializable` transactions (`PostgresSerializationRetry`) claim holds and finalize orders, while slow network calls to Stripe Checkout/Refunds happen *between* transactions using deterministic idempotency keys.
- **How do you put LLMs into a multi-tenant B2B app safely?** Treat every DB text column as `UntrustedData`, gate write tools behind server-verified SHA-256 confirmation tokens (`AiWriteMode.Suggest`), enforce hard PostgreSQL USD caps per tenant/day, and wire GDPR erasure (`AnonymizeUserAsync`) into user deletion flows.

---

## References

- [**Main Repository Overview (`README.md`)**](../README.md)
- [**Engineering Case Study (`CASE_STUDY.md`)**](../CASE_STUDY.md)
- [**System Architecture (`doc/ARCHITECTURE.md`)**](../doc/ARCHITECTURE.md)
- [**Developer Guide (`doc/DEVELOPER_GUIDE.md`)**](../doc/DEVELOPER_GUIDE.md)
- [**Testing & Kombajn Gate (`doc/TESTING_GUIDE.md`)**](../doc/TESTING_GUIDE.md)
- [**Security Policy & OWASP ASVS L2 (`SECURITY.md`)**](../SECURITY.md)
