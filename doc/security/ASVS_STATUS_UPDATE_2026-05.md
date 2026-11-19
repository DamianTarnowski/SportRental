# OWASP ASVS 4.0 Level 2 — Security Hardening Status

> Zbiorcze zestawienie statusu wymagań z raportu `ASVS_L2_RAPORT.md` oraz dodatku `ASVS_L2_RAPORT_ADDENDUM.md` względem bieżącego kodu na gałęzi `main` (`.NET 11` Unified Blazor Web App, EF Core `10.0.15`, PostgreSQL `17`, `Ziarno 0.1.0-eduedu.55`, `Kombajn 0.1.0-dev.560`).
>
> **Stan zgodności (2026-11):** **21 / 22 zaadresowanych znalezisk (95%+)** — wszystkie pozycje `CRITICAL`, `HIGH` oraz `MEDIUM` zostały zamknięte i pokryte testami regresyjnymi na prawdziwym PostgreSQL 17 oraz Playwright E2E.

---

## Status szczegółowy wg priorytetu

### CRITICAL

| ID | Zagadnienie | Status | Wdrożone zabezpieczenie |
|---|---|---|---|
| **SEC-001** | Sekrety w repozytorium | **ZAMKNIĘTE** | `appsettings.json` zawiera wyłącznie niesekretne flagi; `KeyVault:Url` i wszystkie klucze (`Stripe`, `Jwt`, `Email`, `Sms`, `Storage`, `OpenAI`) ładowane z **Azure Key Vault** przez `DefaultAzureCredential` (Managed Identity RBAC). |
| **SEC-002** | Słaba polityka haseł | **ZAMKNIĘTE** | `Program.cs` wymusza min. `12` znaków, cyfrę, małą i wielką literę oraz `RequiredUniqueChars = 4` (ASVS L2 `2.1.1`) zarówno w Identity, jak i w `PublicAuthInputValidator`. |
| **SEC-A01** | Nadpisywanie hasła superadmina na starcie | **ZAMKNIĘTE** | Jednorazowy seed konta deweloperskiego wymaga jawnego `Admin:DevEmail` + `Admin:DevPassword` z `user-secrets`/env; brak zahardkodowanych kont i haseł. |

### HIGH

| ID | Zagadnienie | Status | Wdrożone zabezpieczenie |
|---|---|---|---|
| **SEC-003** | Nadmiernie otwarty CORS | **ZAMKNIĘTE** | Zunifikowany Blazor Web App działa same-origin; polityka CORS dopuszcza wyłącznie jawnie wymienione porty lokalnego środowiska deweloperskiego bez `AllowAnyOrigin()`. |
| **SEC-004** | Brak nagłówków bezpieczeństwa HTTP | **ZAMKNIĘTE** | HSTS, egzekwowany `Content-Security-Policy` (`default-src 'self'`, `object-src 'none'`, `frame-ancestors 'none'`, `base-uri 'self'`, biała lista `form-action` i `connect-src`, `upgrade-insecure-requests` w `Production`; z `'unsafe-inline'` i `'wasm-unsafe-eval'` dla Blazor `<ImportMap />`, WASM i stylów MudBlazor), `X-Content-Type-Options: nosniff`, `X-Frame-Options: DENY`, `Referrer-Policy: strict-origin-when-cross-origin`, `Permissions-Policy: camera=(self), microphone=(self), geolocation=()`. |
| **SEC-005** | Swagger UI w produkcji | **ZAMKNIĘTE** | `UseSwagger()` i `UseSwaggerUI()` ograniczone wyłącznie do `IsDevelopment()`. |
| **SEC-006** | Brak rate limitingu | **ZAMKNIĘTE** | Cztery niezależne polityki `FixedWindowLimiter` (`auth`: 5/min/IP, `session`: 60/min/user, `ai`: 20/min/user, `api`: 300/min/IP) za zweryfikowanym `ForwardedHeadersMiddleware` (`169.254.0.0/16`). |
| **SEC-007** | Uwierzytelnianie dwuskładnikowe (2FA/TOTP) | **ZAMKNIĘTE (opcjonalne per konto)** | Pełna obsługa TOTP Authenticator + kodów zapasowych w `/Account/Manage/TwoFactorAuthentication` (polska lokalizacja SSR, bezpieczny eksport RODO bez sekretu TOTP). |
| **SEC-008** | Anonimowy dostęp do umów PDF i zasobów prywatnych | **ZAMKNIĘTE** | Prywatne umowy PDF izolowane w `_private` (blokada statycznego `/files/_private` → `404`), wydawane wyłącznie przez kryptograficznie podpisane, krótkotrwałe tokeny `ITimeLimitedDataProtector` (`/c/{token}`, `/api/private-files/{token}`) lub krótkotrwałe linki Azure Blob SAS z `Cache-Control: private, no-store`. |
| **SEC-A02 / P0** | Izolacja multi-tenant i ochrona przed IDOR | **ZAMKNIĘTE** | `RequireTenant` (fail-closed) we wszystkich serwisach i kontrolerach, `100%` pokrycia `HasQueryFilter` na wszystkich `28` encjach zależnych (`0` ostrzeżeń EF Core `10622`), weryfikacja `tenant-id` na hubie SignalR oraz blokada przejęcia obcego konta w `EmployeesController` / `RegisterEmployee` / `RegisterOwner`. |

### MEDIUM & AI / Web Security

| ID | Zagadnienie | Status | Wdrożone zabezpieczenie |
|---|---|---|---|
| **SEC-009 / SEC-020** | Tokeny dostępu w `localStorage` i prefiks ciasteczka | **ZAMKNIĘTE** | Tokeny dostępu przechowywane wyłącznie w ciasteczku **`__Host-sr_access_token`** (`HttpOnly`, `Secure`, `SameSite=Lax`, `Path=/`, bez atrybutu `Domain`). |
| **SEC-010** | Odświeżanie sesji | **ZAMKNIĘTE** | Odnawianie krótkotrwałego JWT odbywa się z podpisanej sesji `Identity.Application` z kontrolą `IsEmailConfirmedAsync` i `IsLockedOutAsync`; nieużywana encja `RefreshToken` oznaczona pod hashowanie i czyszczona przy RODO. |
| **SEC-011 / SEC-012** | Losowość i przechowywanie tokenów potwierdzeń / gościa | **ZAMKNIĘTE** | Kryptograficzny CSPRNG (`RandomNumberGenerator`), porównania stałoczasowe (`CryptographicOperations.FixedTimeEquals`), hashowanie SHA-256 kodów SMS i jednorazowych tokenów `/guest-access`. |
| **SEC-014** | Enumeracja kont i kontrola endpointów publicznych | **ZAMKNIĘTE** | Jednolite odpowiedzi czasowe i strukturalne w `/api/auth/register`, `/api/auth/resend-confirmation` i `/api/auth/guest-order-access/request`; `401`/`403` JSON zamiast przekierowań HTML na `/api/*`. |
| **SEC-OAuth** | Szyfrowanie tokenów OAuth w spoczynku i CSRF `state` | **ZAMKNIĘTE** | `GoogleCalendarConfig.RefreshToken` szyfrowany w bazie przez `IDataProtectionProvider` (`enc:v1:...`), parametr OAuth `state` chroniony kryptograficznie. |
| **SEC-XSS / Upload** | XSS w czacie AI i wgrywanie złośliwych plików | **ZAMKNIĘTE** | `ChatMarkdownRenderer` z `DisableHtml()` i białą listą schematów URI na drzewie AST Markdig; `ImageVariantService` dekoduje i re-enkoduje każdą bitmapę przez `SkiaSharp` (odrzucając poligloty SVG/HTML); kody QR zastąpione w UI przez **Code 128**. |
| **SEC-AI** | Prompt Injection i nieautoryzowane operacje zapisu AI | **ZAMKNIĘTE** | Znakowanie `UntrustedData.Wrap(...)`, `SportRentalHeuristicInjectionGuard` (`WarnAndHoldWrites`), tryb `AiWriteMode.Suggest` z serwerową weryfikacją skrótu SHA-256 zatwierdzonego payloadu, limity budżetowe USD w PostgreSQL oraz pełny ślad w `AuditLogs`. |
| **SEC-Host** | Host-Header Injection i webhooki płatności | **ZAMKNIĘTE** | Biała lista zaufanych domen w `ClientAppUrlResolver` (`App:PublicBaseUrl` + `App:AllowedPublicHosts`), weryfikacja podpisu HMAC-SHA256 `Stripe.EventUtility.ValidateSignature` z oknem replay `300 s` oraz ochrona przed CRLF w nagłówkach SMTP (`Reply-To`, `Subject`). |

### LOW

| ID | Zagadnienie | Status | Komentarz |
|---|---|---|---|
| **SEC-017 / SEC-018** | Audyt podatności zależności i deterministyczny łańcuch dostaw | **ZAMKNIĘTE** | `NuGetAudit=true` (`AuditLevel=low`, `AuditMode=all`) w `Directory.Build.props`, pliki `packages.lock.json` (`RestorePackagesWithLockFile=true`), weryfikacja SHA-256 w `nuget/pakiety.props` (`0` znanych podatności CVE). |
| **SEC-016** | Zewnętrzny skaner antywirusowy Blob Storage | **OPCJONALNE (infra)** | Obrazy są re-enkodowane pikselowo przez `SkiaSharp` (eliminacja wykonywalnych ładunków w uploadzie zdjęć); opcjonalnie w chmurze można włączyć Microsoft Defender for Storage. |
