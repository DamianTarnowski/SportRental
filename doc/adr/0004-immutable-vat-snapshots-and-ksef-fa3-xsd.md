# ADR-0004: Gapless VAT Numbering, Frozen Art. 106e Buyer Snapshots & Official MF KSeF FA(3) 1-0E XSD Validation

- **Status:** Accepted (2026)
- **Context:** Polish rental businesses issue B2B and B2C VAT invoices subject to Art. 106e of the Polish VAT Act and the mandatory National e-Invoice System (**KSeF FA(3)**, `kodSystemowy="FA (3)"`, `wersjaSchemy="1-0E"`, namespace `http://crd.gov.pl/wzor/2025/06/25/13775/`).

## Problem

1. Naive `MAX(Number) + 1` invoice numbering fails with `23505 unique_violation` or creates gaps under concurrent requests.
2. Reading buyer company/NIP/address dynamically from the mutable `Customer` CRM row when rendering PDF/XML retroactively alters historical tax invoices whenever a customer updates their profile.
3. Hand-crafted XML exports without XSD verification frequently fail ingestion in KSeF or external accounting software due to strict element ordering (`JST`, `GV`, `Adnotacje`, `FaWiersz`, `Platnosc`) or invalid 10-digit NIP checksums.

## Decision

1. **Advisory-Locked Atomic Counter (`InvoiceService`):** Allocate `FV/{YYYY}/{NNNN}` inside a transaction guarded by `pg_advisory_xact_lock` plus atomic `INSERT INTO "InvoiceCounters" ... ON CONFLICT ("TenantId", "Year") DO UPDATE ... RETURNING`, paired with unique index `IX_Invoices_TenantId_RentalId` and refusal code `invoice.create.cancelled_rental` (`409 Conflict`).
2. **Immutable Seller & Buyer Snapshots (`FreezeInvoiceBuyerSnapshot` + `AddKsefV2IntegrationAndSellerSnapshot`):** Persist both buyer fields (`BuyerFullName`, `BuyerCompanyName`, `BuyerNip`, `BuyerAddress`, `BuyerEmail`, `BuyerPhoneNumber`) and seller fields (`SellerName`, `SellerNip`, `SellerAddress`, `SellerPostalCode`, `SellerCity`, `SellerEmail`, `SellerPhoneNumber`) directly on `Invoice` at issuance time so later `CompanyInfo` or `Customer` edits never retroactively alter historical VAT invoices.
3. **XSD-Verified KSeF FA(3) 1-0E Export (`KsefInvoiceExportService`):** Validate seller and buyer NIP checksums (`6-5-7-2-3-4-5-6-7 mod 11`), emit `<Podmiot2>` with `<NIP>` (B2B) or `<BrakID>1</BrakID>` (B2C) plus mandatory `FA(3)` `<JST>2</JST>` and `<GV>2</GV>` flags, reconcile line-item rounding to header totals, and validate generated XML against the 4 official Ministry of Finance `.xsd` schemas (`SportRental.Admin.Tests/Schemas/KSeF/`).
4. **Direct KSeF 2.0 Transport & Private UPO Archive (`KsefV2ApiClient`, `KsefSubmissionService`, `KsefStatusPollingService`):** Support per-tenant `KsefConfig` (`Disabled` / `Test` / `Demo` / `Production`) with per-tenant DataProtection token encryption (`enc:v1:...`), RSA-OAEP-SHA256 token & AES-256-CBC key encryption, interactive online sessions (`FA (3)` `1-0E`), `GET /auth/rev2/{ref}` polling, background status polling + UPO self-healing under `IPostgresJobLock`, fail-closed `Tenant.IsDemo` guard (`403 ksef.demo.forbidden`), and private UPO XML archiving (`IFileStorage.SavePrivateAsync` / `ReadPrivateAsync`) served only via authenticated `GET /api/invoices/{id}/ksef-upo` while rendering `Numer KSeF:` directly on the invoice PDF.

## Consequences & Trade-Offs

- **Positive:** Zero duplicate invoice numbers under 10-way concurrency, immutable historical tax records (both seller and buyer), XSD-verified `FA(3) 1-0E` XML, and live-verified end-to-end KSeF 2.0 API submission with real MF `ksefNumber` and `UPO XML` retrieval.
- **Trade-Off:** Initial KSeF 2.0 rollout covers interactive online sessions (`POST /sessions/online`) and KSeF token authentication; batch sessions (`POST /sessions/batch`) and offline-mode QR verification codes remain optional future extensions when transaction volume warrants them.
- **Verification:** `Etap8ProductionReadinessPostgresTests.cs`, `Etap31DeepQaAndB2bInvoicesPostgresTests.cs`, `KsefV2Tests.cs`, `Etap37KsefV2Net11AndAccountingPostgresTests.cs`, `KsefLiveSandboxTests.cs` (verified live against `https://api-test.ksef.mf.gov.pl/v2`), and `PublicRepositoryHygieneAndDocsIntegrityTests.cs` (`KsefInvoiceExportService_GeneratesXmlValidAgainstOfficialMinistryOfFinanceFa3Xsd_AcrossB2bB2cAndExemptRates`).
