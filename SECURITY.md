# Security Policy & Architecture

## Reporting a Vulnerability

If you discover a security issue in **SportRental (RentSpot)**, please report it privately via **GitHub Private Vulnerability Reporting** on [github.com/DamianTarnowski/SportRental/security/advisories](https://github.com/DamianTarnowski/SportRental/security/advisories) rather than opening a public issue.

---

## Defense-in-Depth Security Controls (OWASP ASVS 4.0 Level 2)

SportRental is engineered as a fail-closed, multi-tenant B2B2C platform. Key security controls enforced in runtime and verified by automated integration tests include:

### 1. Zero Secrets in Source Control
- **Azure Key Vault + Managed Identity (`DefaultAzureCredential`):** All production credentials (`ConnectionStrings--DefaultConnection`, `Jwt--SigningKey`, `Stripe--SecretKey`, `Stripe--WebhookSecret`, `Email--Smtp--Password`, `smsApi--authToken`, `Storage--AzureBlob--ConnectionString`, `OpenAI--ApiKey`) live exclusively in Azure Key Vault.
- Local development uses `dotnet user-secrets` or environment variables; `appsettings.Development.json` is git-ignored.

### 2. Fail-Closed Multi-Tenant Isolation
- **100% EF Core Global Query Filter Coverage:** Every one of the **28** tenant-owned and child entities in `ApplicationDbContext` enforces a tenant filter (`0` EF Core `10622` model warnings).
- **`RequireTenant` Guard:** Tenant-scoped services, controllers, and SignalR hubs (`RentalNotificationHub`) explicitly bind and verify `tenant-id` before executing queries; cross-tenant system jobs must opt in via `EnableSystemCrossTenantAccess()`.
- **Account-Takeover Prevention:** Staff invitation and owner registration flows reject cross-tenant identity binding or privilege escalation (`409 Conflict`).

### 3. Hardened Authentication, Cookies & Redirects
- **`__Host-sr_access_token` Cookie:** Customer API/WASM JWTs are stored exclusively in `HttpOnly`, `Secure`, `SameSite=Lax`, `Path=/` host-locked cookies — never in `localStorage`.
- **ASVS L2 Password & Lockout Policy:** Minimum 12 characters across upper/lower/digit classes with account lockout (`5` failed attempts → `15` min lockout) and enumeration-safe registration/recovery responses.
- **Host-Header Injection Protection:** `ClientAppUrlResolver` resolves security-sensitive URLs (Stripe redirects, `/confirm/{token}`, `/Account/ConfirmEmail`, `/guest-access`) strictly from configured trusted origins (`App:PublicBaseUrl` + `App:AllowedPublicHosts`), rejecting spoofed `Host` headers.

### 4. Payment, File, Upload & Webhook Integrity
- **Stripe HMAC-SHA256 Verification & Serializable Isolation:** `/api/payments/webhook` validates `Stripe-Signature` with a 300-second replay window before parsing JSON (`System.Text.Json`, forward-compatible with Stripe Clover API releases). External Stripe HTTP calls execute strictly outside PostgreSQL `Serializable` transactions (`PostgresSerializationRetry` on `40001`/`40P01`).
- **Private PDF Isolation:** Rental contracts containing customer data are stored outside public static roots and served only via short-lived `ITimeLimitedDataProtector` tokens or short-lived Azure Blob SAS URLs with `Cache-Control: private, no-store`.
- **Pixel Re-Encoding & Barcode Hardening:** Uploaded logos and product photos are decoded and re-encoded via `SkiaSharp` (`SKCodec` + EXIF orientation), rejecting SVG/HTML polyglots. QR codes are disabled in the UI and replaced by **Code 128** barcodes.
- **Encryption at Rest:** Third-party OAuth refresh tokens (`GoogleCalendarConfig.RefreshToken`) are encrypted at rest via ASP.NET Core DataProtection (`enc:v1:...`), and guest/SMS verification codes are stored as SHA-256 hashes compared with `CryptographicOperations.FixedTimeEquals`.

### 5. AI Tooling & Prompt-Injection Guardrails
- **Untrusted Data Fencing & Heuristic Guard:** Customer-supplied text passed to AI tools is wrapped in `UntrustedData.Wrap(...)` and screened by `SportRentalHeuristicInjectionGuard` (`WarnAndHoldWrites`).
- **Server-Verified Write Confirmation (`AiWriteMode.Suggest`):** Mutating AI actions require explicit user confirmation bound to a SHA-256 hash of the canonical payload, enforce per-tenant daily/monthly USD budgets in PostgreSQL (`ziarno_usage`), and write an immutable trail to `AuditLogs`.
- **AST Markdown Sanitization:** `ChatMarkdownRenderer` disables raw HTML in Markdig and whitelists safe URI schemes on the parsed AST to prevent stored/reflected XSS in assistant responses.

See [doc/security/ASVS_STATUS_UPDATE_2026-05.md](doc/security/ASVS_STATUS_UPDATE_2026-05.md) for the full OWASP ASVS L2 control matrix.
