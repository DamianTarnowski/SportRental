# Commercial Licensing & Territorial Distribution Policy

**SportRental (RentSpot)** is a source-available, proprietary multi-tenant B2B2C SaaS platform authored by **Damian Tarnowski**. While the full source code is published publicly for architectural review, security inspection, and local non-commercial evaluation, **any production, hosted, or commercial use requires a separate written commercial license agreement**.

---

## Territorial Distribution Policy

Commercial rights are structured by geography so our team can operate the core European network directly while partnering with regional operators worldwide:

### 1. Europe — Direct Distribution & Operation
- **Scope:** European Union (EU), European Economic Area (EEA), United Kingdom, Switzerland, and other European markets.
- **Policy:** Direct commercial distribution, marketplace operation, and SaaS hosting in Europe are **exclusively handled by the RentSpot team**.
- We do **not** grant third-party commercial source or white-label licenses to operate competing rental platforms within Europe. Rental businesses in Europe join directly as tenants on our managed platform (selected enterprise integrations are evaluated strictly under direct partnership).

### 2. Outside Europe — Territorial Commercial & White-Label Licensing
- **Scope:** North America, South America, Australia & Oceania, Asia, Africa, and Middle East (MENA).
- **Policy:** For markets outside Europe, we offer **paid territorial commercial licenses** (country-, region-, or continent-scoped — non-exclusive or exclusive, defined in a written agreement).
- **Turnkey Delivery Available:** Beyond software rights, a territorial license can include full cloud deployment and configuration, market localization (UI language / i18n, local currency, time zones, payment gateways, and regional tax/invoicing rules), operator onboarding, version updates, and ongoing SLA engineering support.

> *Note: This document describes our commercial licensing policy and available engagement models; it is not a binding offer. Exact territory boundaries, exclusivity terms, non-compete / non-re-export clauses, fees, and SLA obligations are established exclusively in a signed written license agreement governed by applicable law.*

---

## What the Platform Delivers Out of the Box

- **Unified `.NET 11` Blazor Web App** — single-host `Static SSR` + `InteractiveAuto` marketplace + `InteractiveServer` partner operations panel + REST APIs + SignalR, with native Zstandard (`zstd`) compression (BREACH-protected) and declarative `[PersistentState]`.
- **True Date-Range Availability & Concurrency Engine** — PostgreSQL 17 `Serializable` interval-overlap checks (`InventoryAvailability`), per-shop opening hours & holiday calendars (`ShopCalendar`), next-available-window search (`NextRentalWindow`), atomic `ReservationHold` claims, and map + catalog date-range price comparisons.
- **Payments, Deposits, Refunds & Accounting** — Stripe Checkout (`card`, `BLIK`, `Przelewy24`), Stripe Connect Express marketplace split payouts, separate deposit/rental refund recovery (`ReserveRentalRefund`), post-return damage settlement ledgers, QuestPDF contracts & immutable seller/buyer VAT invoices, plus full **KSeF 2.0 API (`v2.10.0`)** integration (`FA(3)` XML + private UPO archive) ready to adapt or disable per jurisdiction.
- **Partner Operations & AI Governance** — Code 128 barcode counter workflows, `Heron.MudCalendar` + signed revocable iCal (`.ics`) feeds, GDPR-compliant cross-tenant customer trust scoring, and the `Ziarno` AI copilot with per-tenant PostgreSQL USD budgets and human-in-the-loop write confirmation (`Suggest` vs `AutoExecute`).
- **Deterministic Quality Gate (`Kombajn`)** — **1,324 required automated cases** (client bUnit, server/API/PostgreSQL 17 concurrency, Playwright E2E, mobile 320 px reflow, and WCAG 2.1 AA axe-core audits) with zero retries.

---

## Commercial Licensing Models (Outside Europe)

| Model | Target Buyer | Typical Scope |
|---|---|---|
| **Regional / Country White-Label License** | Operator launching a rental marketplace or SaaS in a non-European country or region | Commercial deployment rights for the defined territory, white-label branding, source access, non-exclusive or exclusive territorial terms |
| **Turnkey Launch & Localization Package** | Buyers wanting a production-ready launch without building a .NET/Azure team from scratch | Cloud infrastructure setup (Azure / PostgreSQL / Key Vault / Blob), localization (language, currency, time zones, local payments & invoicing), and initial go-live verification |
| **Annual Updates, Support & Custom Engineering (SLA)** | Licensed operators scaling regionally | Security & platform updates, architectural consulting, custom ERP/POS/IoT integrations, and dedicated engineering support |

*(For European rental operators, chains, or strategic investors interested in our managed European platform, please reach out directly via the channels below.)*

---

## Contact & Inquiries

For territorial licensing outside Europe, European partnership / investment inquiries, or technical due diligence:

- **GitHub Profile:** [github.com/DamianTarnowski](https://github.com/DamianTarnowski)
- **Repository Discussions / Inquiries:** [github.com/DamianTarnowski/SportRental/issues](https://github.com/DamianTarnowski/SportRental/issues)
