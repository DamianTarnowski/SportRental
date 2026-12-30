# ADR-0002: Shared-Schema Multi-Tenancy with `38` EF Core Global Query Filters & `RequireTenant` Guards

- **Status:** Accepted (2026)
- **Context:** Hundreds of seasonal rental shops share one PostgreSQL 17 database (`public` + `ziarno_usage` schemas), while consumers browse an aggregated nationwide marketplace across all non-demo shops.

## Problem

Database-per-tenant or schema-per-tenant models multiply connection pools and migration latency across hundreds of seasonal shops, whereas naive shared-table `WHERE TenantId = ...` filtering risks catastrophic cross-tenant data disclosure if a developer forgets a predicate on a child table (`RentalItem`, `BusinessHoursDay`, `RentalItemReview`) or SignalR hub.

## Decision

1. **Shared PostgreSQL schema with `38` global `HasQueryFilter` expressions** in `ApplicationDbContext`, covering both root tenant entities and dependent child tables (`0` EF Core `10622` shadow-navigation warnings).
2. **Explicit `RequireTenant(Guid? tenantId)` guard** on all partner services, Blazor views, and tenant-scoped endpoints: throws `UnauthorizedAccessException` immediately when `tenantId` is `null` or `Guid.Empty`.
3. **Intentional Cross-Tenant Mode for Marketplace & Identity:** Because ASP.NET Core Identity tables and public marketplace queries (`/api/products`, `/api/tenants/locations`, `/sitemap.xml`) read across tenants on the same `ApplicationDbContext` type, code can open all tenants, but only by saying so: `EnableSystemCrossTenantAccess()` on the context or `IgnoreQueryFilters()` on a single query. Public queries explicitly exclude `Tenant.IsDemo == true` sandboxes.
4. **Closed by default (December 2026):** `ApplicationDbContext.TenantId`, the value read by every filter, throws `MissingTenantScopeException` until a scope is chosen. The filters and generated SQL did not change. Before this change a context without a scope returned the rows of all tenants.
5. **Authenticated SignalR Group Binding:** `RentalNotificationHub` verifies the caller's signed `tenant-id` claim (or `SuperAdmin` role) before permitting subscription to a tenant notification channel.

## Consequences & Trade-Offs

- **Positive:** Single 15-second EF Core migration step, pooled Npgsql connections, zero cross-tenant leakage across parent and child tables, and effortless cross-shop marketplace search.
- **Trade-Off:** Developers authoring new partner-facing endpoints must call `CreateTenantDbContextAsync` / `RequireTenant`. Forgetting it now fails on the first query. The remaining risk is an unjustified `IgnoreQueryFilters()` or `EnableSystemCrossTenantAccess()`, which code review and the cross-tenant isolation tests cover. Inserts of tracked entities are not checked against the scope.
- **Verification:** `MultiTenancyTests.cs` (`NoTenantSet_BlocksTenantData_UntilScopeIsChosen`), `Etap1HardeningPostgresTests.cs`, `Etap15ConcurrencyAndTenancyPostgresTests.cs`, and `Etap36OvernightHardeningPostgresTests.cs` (`ChildTablesAndModelValidation_EnforceStrictTenantIsolationAcrossAllFiveChildEntities_WithZeroEf10622Warnings`).
