# Feedback, Bug Reports & Local Evaluation Guide

Thank you for exploring **SportRental (RentSpot)**!

> **Note on Licensing:** SportRental is a source-available proprietary platform (see [LICENSE](LICENSE) and [COMMERCIAL_LICENSE.md](COMMERCIAL_LICENSE.md)). External pull requests are not merged directly in order to keep copyright provenance unambiguous, but **bug reports, architectural discussions, and security disclosures are very welcome**.

---

## Reporting Issues or Suggesting Improvements

1. Check [existing GitHub Issues](https://github.com/DamianTarnowski/SportRental/issues) to avoid duplicates.
2. Open a new issue including:
   - Steps to reproduce (or architectural context for a feature suggestion),
   - Expected vs. actual behavior,
   - Runtime details (`.NET 11` SDK version, OS, PostgreSQL version).
3. For security vulnerabilities, **do not open a public issue** — use **GitHub Private Vulnerability Reporting** as described in [SECURITY.md](SECURITY.md).

---

## Running Locally for Technical Evaluation

### Prerequisites
- **.NET 11 SDK** (`11.0.100+`, configured via Central Package Management in `Directory.Packages.props`)
- **PostgreSQL 16 / 17**
- **Node.js 22+** (optional — only needed to run the Playwright E2E & WCAG 2.1 AA suite in `tests/e2e`)

### Local Configuration (`dotnet user-secrets` — zero secrets in files)

```bash
git clone https://github.com/DamianTarnowski/SportRental.git
cd SportRental

dotnet user-secrets set "ConnectionStrings:DefaultConnection" "Host=localhost;Port=5432;Database=sportrental_dev;Username=postgres;Password=<YOUR_LOCAL_PG_PASSWORD>" --project SportRental.Admin
dotnet user-secrets set "Jwt:SigningKey" "local-eval-signing-key-at-least-32-bytes-long-change-me" --project SportRental.Admin
dotnet user-secrets set "Storage:Provider" "AppData" --project SportRental.Admin
dotnet user-secrets set "Email:Smtp:Enabled" "false" --project SportRental.Admin
dotnet user-secrets set "Sms:Provider" "Console" --project SportRental.Admin
```

### Build, Seed Synthetic Demo Data & Run

```bash
# Build entire 6-project solution (0 warnings, 0 errors)
dotnet build SportRentalHybrid.sln -c Release -warnaserror

# Optional: seed synthetic showcase rental shops, equipment, and sample rentals
dotnet run --project SportRental.Admin -- --seed-demo --seed-email=owner@example.test

# Start unified Blazor Web App (Static SSR + InteractiveAuto + InteractiveServer + REST API)
dotnet run --project SportRental.Admin --urls http://localhost:5001
```

Open `http://localhost:5001` (or click **Demo Sandbox** at `/Account/Demo` to spin up an isolated temporary rental shop with one click).

### Running the Automated Test Suites

```bash
# 1) Client bUnit, UI contract & design-system tests (140 cases)
dotnet test SportRental.Client.Tests -c Release

# 2) Admin / API / Real PostgreSQL / AI / PDF / KSeF tests (784+ cases)
SR_TEST_DB="Host=localhost;Port=5432;Database=postgres;Username=postgres;Password=<YOUR_LOCAL_PG_PASSWORD>" \
  dotnet test SportRental.Admin.Tests -c Release --filter "Category!=RequiresLiveServices&Category!=RequiresLiveDb"
```

See [doc/DEVELOPER_GUIDE.md](doc/DEVELOPER_GUIDE.md) and [doc/TESTING_GUIDE.md](doc/TESTING_GUIDE.md) for full details.
