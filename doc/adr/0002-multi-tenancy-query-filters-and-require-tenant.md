# ADR-0002: Shared-Schema Multi-Tenancy with `37` EF Core Global Query Filters & `RequireTenant` Guards

- **Status:** Accepted (2026)
- **Context:** Hundreds of seasonal rental shops share one PostgreSQL 17 database (`public` + `ziarno_usage` schemas), while consumers browse an aggregated nationwide marketplace across all non-demo shops.

## Problem

Database-per-tenant or schema-per-tenant models multiply connection pools and migration latency across hundreds of seasonal shops, whereas naive shared-table `WHERE TenantId = ...` filtering risks catastrophic cross-tenant data disclosure if a developer forgets a predicate on a child table (`RentalItem`, `BusinessHoursDay`, `RentalItemReview`) or SignalR hub.

## Decision

1. **Shared PostgreSQL schema with `37` global `HasQueryFilter` expressions** in `ApplicationDbContext`, covering both root tenant entities and dependent child tables (`0` EF Core `10622` shadow-navigation warnings).
2. **Explicit `RequireTenant(Guid? tenantId)` guard** on all partner services, Blazor views, and tenant-scoped endpoints: throws `UnauthorizedAccessException` immediately when `tenantId` is `null` or `Guid.Empty`.
3. **Intentional Cross-Tenant Mode for Marketplace & Identity:** Because ASP.NET Core Identity tables and public marketplace queries (`/api/products`, `/api/tenants/locations`, `/sitemap.xml`) read across tenants on the same `ApplicationDbContext` type, uninitialized `TenantId` (`null` / `EnableSystemCrossTenantAccess()`) permits cross-tenant reads while explicitly excluding `Tenant.IsDemo == true` sandboxes.
4. **Authenticated SignalR Group Binding:** `RentalNotificationHub` verifies the caller's signed `tenant-id` claim (or `SuperAdmin` role) before permitting subscription to a tenant notification channel.

## Consequences & Trade-Offs

- **Positive:** Single 15-second EF Core migration step, pooled Npgsql connections, zero cross-tenant leakage across parent and child tables, and effortless cross-shop marketplace search.
- **Trade-Off:** Developers authoring new partner-facing endpoints must call `CreateTenantDbContextAsync` / `RequireTenant` rather than using an unscoped `ApplicationDbContext`; mitigated by dedicated cross-tenant isolation tests.
- **Verification:** `Etap1HardeningPostgresTests.cs`, `Etap15ConcurrencyAndTenancyPostgresTests.cs`, and `Etap36OvernightHardeningPostgresTests.cs` (`ChildTablesAndModelValidation_EnforceStrictTenantIsolationAcrossAllFiveChildEntities_WithZeroEf10622Warnings`).
