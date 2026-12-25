# Architecture Decision Records (ADRs) — SportRental (`RentSpot`)

Concise records of the key architectural, database, security, financial, and AI governance decisions behind **SportRental (`RentSpot`)**, including rejected alternatives and automated verification tests.

| ADR | Decision | Status | Primary Code References |
|---|---|---|---|
| [**ADR-0001**](0001-unified-net11-blazor-web-app-host.md) | Consolidate Frontend, Partner Suite, SignalR & REST API into a Single `.NET 11` Blazor Web App Host | Accepted | `SportRental.Admin/Program.cs`, `ServerClientHttpHandler.cs`, `BrowserCredentialsHandler.cs` |
| [**ADR-0002**](0002-multi-tenancy-query-filters-and-require-tenant.md) | Shared-Schema Multi-Tenancy with EF Core Global Query Filters & `RequireTenant` Guards | Accepted | `SportRental.Infrastructure/ApplicationDbContext.cs`, `RentalNotificationHub.cs` |
| [**ADR-0003**](0003-serializable-inventory-and-lock-free-stripe-io.md) | PostgreSQL `Serializable` Inventory Locking (`40001` Retry) Decoupled from External Stripe HTTP I/O | Accepted | `PostgresSerializationRetry.cs`, `Endpoints.CheckoutAndSms.cs`, `CheckoutFinalizationService.cs` |
| [**ADR-0004**](0004-immutable-vat-snapshots-and-ksef-fa3-xsd.md) | Gapless VAT Numbering, Frozen Art. 106e Buyer Snapshots & Official MF **KSeF FA(3) 1-0E** XSD Validation | Accepted | `InvoiceService.cs`, `KsefInvoiceExportService.cs`, `Schemas/KSeF/fa3-schemat.xsd` |
| [**ADR-0005**](0005-production-ai-guardrails-and-postgres-budgets.md) | Production AI Governance: `<tool_data>` Fencing, SHA-256 Write Confirmation & Multi-Instance PostgreSQL USD Budgets | Accepted | `SportRentalZiarnoToolbox.cs`, `WriteToolService.cs`, `SportRentalZiarnoBudgetAndUsage.cs` |
| [**ADR-0006**](0006-availability-and-checkout.md) | Dostępność w przedziale czasu, atomowa zmiana koszyka i rozpoczęcie płatności | Accepted | `InventoryAvailability.cs`, `Endpoints.Rebooking.cs`, `CheckoutReservations.cs` |
| [**ADR-0007**](0007-panel-wypozyczalni.md) | Stan magazynu, wydanie sprzętu i rozliczenia w panelu | Accepted | `CurrentInventory.cs`, `CounterRentalWriter.cs`, `StockCustody.cs`, `RentalCashFlow.cs` |
| [**ADR-0008**](0008-zwroty.md) | Zwroty pieniędzy, równoczesne zlecenia i wznowienie po przerwie | Accepted | `RefundQuote.cs`, `RentalRefunds.cs`, `StripePaymentGateway.Refunds.cs` |

---

## Related Documentation

- [**Main Overview (`README.md`)**](../../README.md)
- [**Engineering Case Study (`CASE_STUDY.md`)**](../../CASE_STUDY.md)
- [**System Architecture (`doc/ARCHITECTURE.md`)**](../ARCHITECTURE.md)
- [**Security Policy (`SECURITY.md`)**](../../SECURITY.md)
