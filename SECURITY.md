# Security Policy & Architecture

## Reporting a Vulnerability

If you discover a security issue in **SportRental (RentSpot)**, please report it privately via **GitHub Private Vulnerability Reporting** on [github.com/DamianTarnowski/SportRental/security/advisories](https://github.com/DamianTarnowski/SportRental/security/advisories) rather than opening a public issue.

---

## Defense-in-Depth Security Controls (OWASP ASVS 4.0 Level 2)

SportRental is engineered as a multi-tenant B2B2C platform with layered defense-in-depth controls enforced in runtime and verified by automated integration and security tests:

### 1. Secret-Free Tracked Configuration (`HEAD`)
- **Azure Key Vault + Managed Identity (`DefaultAzureCredential`):** Production credentials (`ConnectionStrings--DefaultConnection`, `Jwt--SigningKey`, `Stripe--SecretKey`, `Stripe--WebhookSecret`, `Email--Smtp--Password`, `smsApi--authToken`, `Storage--AzureBlob--ConnectionString`, `OpenAI--ApiKey`) live exclusively in Azure Key Vault.
- Tracked `appsettings*.json` files ship with empty placeholders (`"KeyVault": { "Url": "" }`), continuously enforced by `PublicRepositoryHygieneAndDocsIntegrityTests`. Local development uses `dotnet user-secrets` or environment variables; `appsettings.Development.json` is gitignored.

### 2. Multi-Tenant Data Isolation (`RequireTenant` + `38` Global Query Filters)
- **EF Core Global Query Filters (`38` filter expressions):** All tenant-owned and child entities in `ApplicationDbContext` configure `HasQueryFilter` predicates (`0` EF Core `10622` navigation warnings).
- **Fail-Closed `RequireTenant` Guard:** Tenant-scoped services, partner views, controllers, and SignalR hubs (`RentalNotificationHub`) bind the tenant via `db.RequireTenant(tenantId)` (or `CreateTenantDbContextAsync`), which throws `UnauthorizedAccessException` immediately on `null` or `Guid.Empty`. A context whose scope was never chosen throws `MissingTenantScopeException` on the first tenant query, bulk update or bulk delete, so a forgotten call fails instead of returning rows of every shop. `EnableSystemCrossTenantAccess()` (or a visible `IgnoreQueryFilters()`) is reserved for identity, cross-tenant marketplace reads (`/api/products`, `/api/tenants/locations`, `/sitemap.xml`) and background system workers, with `Tenant.IsDemo` sandboxes excluded from public feeds.
- **Account-Takeover & Offboarding Prevention:** Staff invitation, employee creation, and owner registration flows reject cross-tenant identity binding or privilege escalation (`409 Conflict`). Offboarding an employee (via `/admin/employees` or `DELETE /api/employees/{id}`) invokes a unified `IEmployeeOffboardingService` (using a fresh DI scope for `UserManager` with strict `IdentityResult` verification) that revokes the `Employee` role, clears `TenantId` and `"tenant-id"` claims, deletes `TenantUsers`, `RefreshTokens`, and pending invitations for that email, rotates ASP.NET Core Identity `SecurityStamp`, and anonymizes AI chat history for non-owner accounts.

### 3. Hardened Authentication, Cookies & Redirects
- **`__Host-sr_access_token` Cookie & SecurityStamp Revocation:** Customer and partner API/WASM JWTs are stored in `HttpOnly`, `Secure`, `SameSite=Lax`, `Path=/` host-locked cookies — never in `localStorage`. Issued user JWTs embed the Identity `SecurityStamp` (`sstamp`), verified in constant time on every API request (`JwtBearerEvents.OnTokenValidated`), so employee offboarding, password resets, or account deletion reject active JWTs immediately; Identity cookie sessions (`SecurityStampValidatorOptions.ValidationInterval`) and Blazor `InteractiveServer` circuits (`IdentityRevalidatingAuthenticationStateProvider.RevalidationInterval`) revalidate the `SecurityStamp` every 1 minute.
- **ASVS L2 Password, Lockout & Account Rate-Limiting Policy:** Minimum 12 characters across upper/lower/digit classes with explicit ASP.NET Core Identity lockout (`5` failed attempts → `15`-minute lockout in `Program.cs`), dedicated POST rate-limiting policies on account login and recovery endpoints (`429` JSON + `Retry-After`), and enumeration-safe registration/recovery responses.
- **Host-Header Injection Protection:** `ClientAppUrlResolver` resolves security-sensitive URLs (Stripe redirects, `/confirm/{token}`, `/Account/ConfirmEmail`, `/Account/ResetPassword`, `/guest-access`) strictly from configured trusted origins (`App:PublicBaseUrl` + `App:AllowedPublicHosts`), rejecting spoofed `Host` headers.

### 4. Payment, File, Upload & Webhook Integrity
- **Stripe HMAC-SHA256 Verification & Lock-Free External I/O:** `/api/payments/webhook` validates `Stripe-Signature` (`Stripe.EventUtility.ValidateSignature`, 300-second replay window) before parsing JSON via `System.Text.Json` (immune to SDK version mismatches on newer Stripe API versions). External Stripe HTTP calls execute outside PostgreSQL `Serializable` transactions (`PostgresSerializationRetry` on `40001`/`40P01`).
- **Private PDF Isolation:** Rental contracts and VAT invoices containing personal data are stored outside public static roots (`_private` / private Blob container — protected against double-slash/backslash static-file bypass) and served only via `ContractAccessLinkService` (`ITimeLimitedDataProtector`, 30-day TTL for newly issued links, with backward-compatible verification of legacy pre-upgrade links) or short-lived SAS tokens with `Cache-Control: private, no-store`.
- **Pixel Re-Encoding & Barcode Hardening:** Uploaded logos and product photos are decoded and re-encoded via `Kadr` (fully managed; EXIF orientation applied, metadata removed, size limits checked before decoding), rejecting SVG/HTML polyglots. QR codes are disabled in the UI and replaced by **Code 128** barcodes.
- **Encryption at Rest:** Third-party credentials (`GoogleCalendarConfig.RefreshToken`, `KsefConfig.EncryptedToken`) are encrypted at rest via ASP.NET Core DataProtection (`enc:v1:...`), and guest/SMS verification codes are stored as SHA-256 hashes compared with `CryptographicOperations.FixedTimeEquals`.

### 5. AI Tooling & Prompt-Injection Guardrails
- **Untrusted Tool Output Fencing & Heuristic Guard:** Tool outputs in `Ziarno` `Toolbox` (`SportRentalZiarnoToolbox` / `ChatToolHandler`) are isolated inside `<tool_data>` untrusted-data boundaries (`UntrustedData.Instructions`) and user inputs/context are screened by `SportRentalHeuristicInjectionGuard` (`WarnAndHoldWrites`).
- **Server-Verified Write Confirmation (`AiWriteMode.Suggest`):** Mutating AI actions require explicit user confirmation bound to a server-cached SHA-256 hash of the canonical payload (`PendingWriteProposal`), enforce per-tenant daily/monthly USD budgets in PostgreSQL (`ziarno_usage` in `Europe/Warsaw`), and write an immutable trail to `AuditLogs`.
- **AST Markdown Sanitization:** `ChatMarkdownRenderer` disables raw HTML in Markdig and whitelists safe URI schemes on the parsed AST to prevent stored/reflected XSS in assistant responses.

See [doc/security/ASVS_STATUS_UPDATE_2026-05.md](doc/security/ASVS_STATUS_UPDATE_2026-05.md) for the full OWASP ASVS L2 control matrix.
