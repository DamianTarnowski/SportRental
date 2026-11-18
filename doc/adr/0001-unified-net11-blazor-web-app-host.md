# ADR-0001: Consolidate Frontend, Partner Suite, SignalR & REST API into a Single `.NET 11` Blazor Web App Host

- **Status:** Accepted (2026)
- **Context:** Earlier iterations split the platform across four separate deployables: a Blazor Server admin app, a standalone REST API (`SportRental.Api`), a standalone Blazor WebAssembly storefront hosted on Static Web Apps, and a `MediaStorage` file microservice backed by SQLite.

## Problem

Running four separate services for a cohesive B2B2C SaaS introduced disproportionate operational and security friction:
1. Cross-origin (`CORS`) preflight latency and fragile synchronization between ASP.NET Core Identity cookies and customer JWTs across separate domains.
2. Contract skew during rollouts when API and WASM deployments completed at slightly different times.
3. Unnecessary HTTP serialization hops when rendering public catalog pages on the server.

## Decision

Consolidate the entire runtime into a **single `.NET 11` Blazor Web App process (`SportRental.Admin`, `AssemblyName: SportRental`)** deployed to Azure App Service (Linux):
- **`Static SSR`** for fast first-paint public landing, legal, and ASP.NET Core Identity pages (`/`, `/home`, `/terms`, `/privacy`, `/Account/*`).
- **`InteractiveAuto`** (`SportRental.Client`) for the customer marketplace (`/products`, `/map`, `/cart`, `/checkout`, `/my-rentals`), backed by `ServerClientHttpHandler` during SSR/Server rendering (zero-hop DI parity) and `BrowserCredentialsHandler` (`__Host-sr_access_token` `HttpOnly` cookie) once WebAssembly hydrates.
- **`InteractiveServer`** for the partner back-office suite (`/dashboard`, `/admin/*`).
- **In-process Minimal APIs (`/api/*`) and SignalR (`/hubs/rentals`)**, plus direct `AzureBlobStorage` / `AppDataFileStorage` image variant generation via MIT-licensed `SkiaSharp`.

## Consequences & Trade-Offs

- **Positive:** Zero CORS configuration in production, single atomic deployment artifact, shared `IDataProtectionProvider` key ring (`/home/data/dpkeys`), and instant SSR catalog rendering.
- **Trade-Off:** Compute scales horizontally/vertically at the whole-host level rather than scaling media or public catalog endpoints independently; mitigated by `SkiaSharp` responsive variants (`w400`/`w800`/`w1280`) with `Cache-Control: public, max-age=604800` and consolidated 2-roundtrip SQL queries.
- **Verification:** `BlazorWebAppUnifiedHostingTests.cs` and `100` Playwright E2E specs (`tests/e2e`, including `KombajnWasmReady` `Server -> WebAssembly` transition checks).
