<div align="center">

# 🏂 SportRental

### *Enterprise-Grade Multi-Tenant Sport Equipment Rental Platform*

**Engineered with .NET 11 • Blazor Web App (InteractiveAuto + SSR) • Azure • Stripe**

---

[![.NET 11](https://img.shields.io/badge/.NET-11.0-512BD4?style=for-the-badge&logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![Blazor](https://img.shields.io/badge/Blazor-Web%20App%20(Auto%20%2B%20SSR)-512BD4?style=for-the-badge&logo=blazor&logoColor=white)](https://learn.microsoft.com/aspnet/core/blazor/)
[![Azure](https://img.shields.io/badge/Azure-Key%20Vault%20%2B%20Blob-0078D4?style=for-the-badge&logo=microsoft-azure&logoColor=white)](https://azure.microsoft.com/)
[![PostgreSQL](https://img.shields.io/badge/PostgreSQL-17%2B-316192?style=for-the-badge&logo=postgresql&logoColor=white)](https://www.postgresql.org/)

[![Tests](https://img.shields.io/badge/tests-1017%20automated-00C853?style=for-the-badge&logo=checkmarx&logoColor=white)](#-testing--quality)
[![License](https://img.shields.io/badge/license-Proprietary-red?style=for-the-badge&logo=bookstack&logoColor=white)](#-license)
[![Status](https://img.shields.io/badge/status-production%20ready-00C853?style=for-the-badge&logo=statuspage&logoColor=white)](#-project-status)

</div>

---

## 🚀 **Quick Overview**

> **SportRental** is a **production-ready, enterprise-grade** multi-tenant platform for sport equipment rental businesses. Built on **.NET 11** and a unified **Blazor Web App** (`InteractiveAuto` + Static SSR + `InteractiveServer`), it features complete **Stripe payment integration**, **Azure cloud services**, **automated PDF contracts**, **Ziarno AI assistant**, and WCAG AA accessible **RentSpot UI**.

### **🎯 Perfect For:**
- 🏂 Ski & Snowboard Rental Shops
- 🚴 Bike Rental Companies
- 🏄 Water Sports Equipment Rentals
- ⛷️ Multi-Location Rental Chains
- 🏢 SaaS Rental Platforms

---

## ✨ **Key Features**

<table>
<tr>
<td width="50%">

### 🏢 **Multi-Tenant Architecture**
- ✅ Complete fail-closed tenant isolation (`ApplicationDbContext`)
- ✅ Per-tenant branding, settings & AI write modes
- ✅ Isolated ephemeral Demo sandboxes (`/Account/Demo`)
- ✅ Scalable to 1000+ tenants

### 💳 **Payment Integration**
- ✅ **Stripe** Checkout Sessions (`card`, **BLIK**, **Przelewy24** in `PLN`) & PaymentIntents
- ✅ Optional **Stripe Connect Express** per-tenant payout routing (`TransferData` + `ApplicationFeeAmount`)
- ✅ Deposits, damage settlement & automatic refunds
- ✅ External Stripe calls strictly outside DB locks (`40001` retry)
- ✅ Signed webhook verification

### 📄 **Document Generation & Calendars**
- ✅ Professional PDF contracts & B2B/B2C VAT invoices with frozen buyer snapshots (QuestPDF + `Outfit`)
- ✅ **KSeF FA(3) XML** (`kodSystemowy="FA (3)"`, `<NIP>` / `<BrakID>1</BrakID>`) & UTF-8 BOM accounting CSV export
- ✅ Signed, revocable **iCal (`.ics`, RFC 5545)** calendar feed per rental shop (`Europe/Warsaw`)
- ✅ Barcode (Code 128) integration (QR disabled in UI)
- ✅ Company branding & custom contract templates
- ✅ Secure time-limited contract download links

</td>
<td width="50%">

### 🎨 **Modern UI/UX (RentSpot Design System v2)**
- ✅ Unified **Blazor Web App** (`InteractiveServer` Admin + `InteractiveAuto` Marketplace + Static SSR)
- ✅ **MudBlazor `9.14.0`** + `CodeBeam.MudBlazor.Extensions 9.14.0` + `Heron.MudCalendar 4.1.0` + `MudBlazor.Translations 3.7.0` + `MaterialSymbols 1.5.0` & TailwindCSS (Coral `#C83645` + Deep Navy `#1B2350`, WCAG 2.1 AA + `320px` Reflow)
- ✅ **📱 Mobile-First Dual UI** - dedykowane widoki mobile/desktop bez przepełnienia poziomego
- ✅ **🌙 Dark Mode** - pełna spójność Light & Dark w panelu partnera i marketplace
- ✅ **🗺️ Mapa Leaflet** - interaktywna mapa wypożyczalni
- ✅ Real-time updates with SignalR (tenant-isolated groups)
- ✅ **🤖 Ziarno AI Assistant** - czat tekstowy, asystent katalogu i głos realtime (`Suggest` / `AutoExecute`)

### 🔒 **Enterprise Security**
- ✅ **Azure Key Vault** integration (`DefaultAzureCredential`)
- ✅ Cookie + JWT authentication & role-based authorization
- ✅ Rate limiting (`api`, `auth`, `session`, `ai` policies)
- ✅ **ZERO secrets in code**

### 📧 **Communication**
- ✅ Email notifications (MailKit SMTP) & SMS (SMSAPI.pl / SerwerSMS)
- ✅ Automated return & pickup reminders (`RentalReminderService`)
- ✅ Strict Demo sandbox suppression (never sends real SMS/email in Demo)

</td>
</tr>
</table>

---

## 🏗️ **Architecture**

<div align="center">

```mermaid
flowchart TB
    subgraph Host["🌐 Unified Blazor Web App Host (SportRental.Admin)"]
        SSR["📄 Static SSR<br/>Landing, Legal & Identity"]
        Auto["🎨 InteractiveAuto<br/>SportRental.Client Marketplace"]
        Admin["⚙️ InteractiveServer<br/>Partner Admin Panel + REST API + SignalR"]
    end
    
    subgraph Data["💾 Data Layer"]
        PostgreSQL[("🐘 PostgreSQL 17+<br/>Fail-Closed Multi-Tenant DB")]
        Blob["☁️ Azure Blob / AppData<br/>File Storage + SkiaSharp"]
    end
    
    subgraph External["🌍 External & AI Services"]
        Ziarno["🤖 Ziarno AI + Kombajn<br/>Chat, Voice & Quality Gate"]
        Stripe["💳 Stripe<br/>Checkout & Deposits"]
        KeyVault["🔑 Azure Key Vault<br/>Secrets"]
        SMTP["📧 MailKit SMTP + SMSAPI<br/>Notifications"]
    end
    
    SSR --> Admin
    Auto -->|In-process / REST + X-Tenant-Id| Admin
    Admin --> PostgreSQL
    Admin --> Blob
    Admin --> Ziarno
    Admin --> Stripe
    Admin --> KeyVault
    Admin --> SMTP
    
    style Auto fill:#C83645,stroke:#fff,stroke-width:2px,color:#fff
    style Admin fill:#1B2350,stroke:#fff,stroke-width:2px,color:#fff
    style SSR fill:#2F3C7E,stroke:#fff,stroke-width:2px,color:#fff
    style PostgreSQL fill:#316192,stroke:#fff,stroke-width:2px,color:#fff
    style Stripe fill:#635BFF,stroke:#fff,stroke-width:2px,color:#fff
    style KeyVault fill:#FF6F00,stroke:#fff,stroke-width:2px,color:#fff
```

> **📝 Uwaga architektoniczna:** Cała platforma działa jako zunifikowany host **Blazor Web App** w projekcie **SportRental.Admin** (Static SSR + `InteractiveServer` dla panelu partnera + `InteractiveAuto` dla marketplace **SportRental.Client** + wbudowane REST API i SignalR). Wycofane mikroserwisy (`MediaStorage`, `Backend`) zostały usunięte z rozwiązania — pliki trafiają bezpośrednio do Azure Blob Storage (lub lokalnego magazynu `App_Data` w trybie dev/test) z generowaniem wariantów obrazów w SkiaSharp.

</div>

---

## 📦 **Module Breakdown**

| Module | Description | Tech Stack | Status |
|--------|-------------|------------|--------|
| **🎨 SportRental.Admin** | Unified Blazor Web App host (Static SSR + InteractiveServer Admin + InteractiveAuto Client + REST API) | .NET 11, Blazor Web App, MudBlazor 9.14, Ziarno .55, Kombajn .560 | ✅ Production |
| **📡 SportRental.Api** | Empty placeholder folder (no code); former standalone API preserved in `_DEPRECATED_SportRental.Api`, excluded from build | — | ⏸️ Disabled |
| **💻 SportRental.Client** | Public marketplace pages & components (`InteractiveAuto`) | Blazor Auto (Server + WASM), MudBlazor 9.14, TailwindCSS | ✅ Production |
| **📸 Media Storage** | Bezpośredni zapis do Azure Blob Storage / lokalnego magazynu `App_Data` + warianty SkiaSharp | Azure.Storage.Blobs 12.25, SkiaSharp 2.88.9 | ✅ Production |
| **🔧 SportRental.Infrastructure** | EF Core `ApplicationDbContext` (fail-closed tenancy), domain models, migrations | EF Core 10.0.15 + Npgsql 10.0.2 | ✅ Production |
| **📦 SportRental.Shared** | Shared DTOs, contracts, legal metadata, reusable Razor components | Razor Class Library | ✅ Production |
| **🧪 *.Tests + tests/e2e** | Automated tests & strict Kombajn quality gate | xUnit, bUnit, Testcontainers.PostgreSql, Playwright + axe-core | ✅ Passing |

---

## 🎯 **Tech Stack**

<div align="center">

### **Backend**
![.NET](https://img.shields.io/badge/.NET%2011-512BD4?style=flat-square&logo=dotnet&logoColor=white)
![C#](https://img.shields.io/badge/C%23-239120?style=flat-square&logo=c-sharp&logoColor=white)
![Entity Framework](https://img.shields.io/badge/EF%20Core%2010.0.15-512BD4?style=flat-square&logo=.net&logoColor=white)
![PostgreSQL](https://img.shields.io/badge/PostgreSQL-316192?style=flat-square&logo=postgresql&logoColor=white)

### **Frontend**
![Blazor](https://img.shields.io/badge/Blazor%20Web%20App-512BD4?style=flat-square&logo=blazor&logoColor=white)
![MudBlazor](https://img.shields.io/badge/MudBlazor%209.14-594AE2?style=flat-square&logo=blazor&logoColor=white)
![TailwindCSS](https://img.shields.io/badge/Tailwind-38B2AC?style=flat-square&logo=tailwind-css&logoColor=white)
![SignalR](https://img.shields.io/badge/SignalR-512BD4?style=flat-square&logo=.net&logoColor=white)

### **Cloud & DevOps**
![Azure](https://img.shields.io/badge/Azure-0078D4?style=flat-square&logo=microsoft-azure&logoColor=white)

> 📝 **Uwagi dev:** budowanie, weryfikacja bramką Kombajn oraz publikacja wykonywane są poza GitHub Actions (`az webapp deploy` / Visual Studio Publish na Linux App Service `linux-x64`).

### **Integrations**
![Stripe](https://img.shields.io/badge/Stripe-635BFF?style=flat-square&logo=stripe&logoColor=white)
![QuestPDF](https://img.shields.io/badge/QuestPDF-FF6B6B?style=flat-square&logo=adobe-acrobat-reader&logoColor=white)
![SMTP](https://img.shields.io/badge/SMTP-EA4335?style=flat-square&logo=gmail&logoColor=white)

</div>

---

## 🚀 **Quick Start**

### **Prerequisites**

- ✅ [.NET 11 SDK](https://dotnet.microsoft.com/download)
- ✅ [PostgreSQL 17+](https://www.postgresql.org/download/)
- ✅ [Azure CLI](https://learn.microsoft.com/cli/azure/install-azure-cli) (for Key Vault in cloud environments)
- ✅ [Node.js 18+](https://nodejs.org/) (for TailwindCSS / Playwright E2E)

### **⚡ 5-Minute Setup**

```bash
# 1️⃣ Clone the repository
git clone https://github.com/DamianTarnowski/SportRental.git
cd SportRental

# 2️⃣ Restore dependencies (verifies pinned Ziarno SHA-256 packages & NuGet lockfiles)
dotnet restore SportRentalHybrid.sln

# 3️⃣ Setup database (or configure user-secrets ConnectionStrings:DefaultConnection)
dotnet ef database update --project SportRental.Infrastructure --startup-project SportRental.Admin

# 4️⃣ Configure Azure Key Vault (recommended for cloud environments)
az login
# Add your secrets to Key Vault (see SECURITY.md)

# 5️⃣ Run the unified Blazor Web App host (serves Marketplace + Partner Admin + REST API)
dotnet run --project SportRental.Admin --urls "http://localhost:5001"
```

**🎉 Done!** Open `http://localhost:5001` for the public marketplace and `http://localhost:5001/dashboard` (or `/Account/Demo`) for the partner admin panel.

📖 **Detailed setup guide:** [doc/DEVELOPER_GUIDE.md](doc/DEVELOPER_GUIDE.md)

---

## 🧪 **Testing & Quality**

### **1017 Required Cases in Kombajn Gate (`SportRental.Admin.Tests` + `SportRental.Client.Tests` + Playwright E2E)**

```bash
# Run all .NET tests
dotnet test SportRentalHybrid.sln

# Results:
# ✅ SportRental.Admin.Tests:        777 required cases (unit, bUnit, real PostgreSQL 17, Ziarno .55, Kombajn .560)
# ✅ SportRental.Client.Tests:        140 required cases (bUnit & UI contract tests)
# ✅ tests/e2e (Playwright + axe-core): 100 Desktop + Mobile + 320px Reflow E2E & WCAG 2.1 AA specs
```

### **Test Coverage**

- ✅ **Unit & Domain Guard Tests** - Rental lifecycle, payment calculations, tenant isolation, timezones
- ✅ **Integration Tests** - Real PostgreSQL 17 (`Testcontainers` / `SR_TEST_DB`), API endpoints, `40001` concurrency retries
- ✅ **Component Tests** - Blazor components & dialogs (bUnit)
- ✅ **E2E & Accessibility Tests** - Full user flows, Dark Mode, Mobile (`iPhone 14`), `axe-core` WCAG AA (`0` violations)

### **Code Quality**

- ✅ `.editorconfig` with consistent formatting
- ✅ Roslyn & Blazor analyzers enabled (`0 Warning(s), 0 Error(s)` in Release builds)
- ✅ NuGet lockfiles (`packages.lock.json`) & SHA-256 verification for local feed packages
- ✅ Nullable reference types enforced

---

## 📚 **Documentation**

<table>
<tr>
<td width="50%">

### 📖 **Core Documentation**
- 🏗️ [**Architecture**](doc/ARCHITECTURE.md) - System design & patterns
- 👨‍💻 [**Developer Guide**](doc/DEVELOPER_GUIDE.md) - Setup & workflow
- 📡 [**API Reference**](doc/API_DOCUMENTATION.md) - Endpoint documentation
- 🗺️ [**Roadmap**](doc/ROADMAP.md) - Future plans & milestones

### 🎨 **Feature Guides**
- 📸 [**Media Features**](doc/MEDIA_FEATURES.md) - Image processing
- 🏢 [**Company Info**](doc/guides/ADMIN_PANEL_COMPANY_INFO.md) - Tenant config
- 💰 [**Valuation**](doc/VALUATION.md) - Project analysis

</td>
<td width="50%">

### ⚙️ **Setup Guides**
- 🔑 [**Azure Key Vault**](doc/setup/AZURE_KEY_VAULT_SETUP.md) - Secrets management
- ☁️ [**Azure Blob Storage**](doc/setup/AZURE_BLOB_STORAGE_SETUP.md) - Cloud storage
- 📧 [**Email Setup**](doc/setup/ONET_EMAIL_SETUP.md) - SMTP configuration
- 💳 [**Stripe Sandbox**](doc/setup/STRIPE_SANDBOX_GUIDE.md) - Payment testing
- 🌐 [**Custom Domain & TLS**](doc/setup/CUSTOM_DOMAIN_SETUP.md) - DNS, Managed SSL, canonical host & webhooks
- ⚖️ [**Legal Documents**](doc/setup/LEGAL_DOCUMENTS.md) - Operator data and document versioning

### 🧪 **Testing**
- 🧪 [**Testing Guide**](doc/TESTING_GUIDE.md) - Complete testing docs
- 🤖 [**Agent Reference**](AGENTS.md) - Single source of truth for stack & conventions

</td>
</tr>
</table>

---

## 🗺️ **Roadmap**

### **✅ Completed (2025–2026)**
- ✅ Multi-tenant architecture with fail-closed `ApplicationDbContext` guards
- ✅ Migration to **.NET 11** + unified **Blazor Web App** (`InteractiveAuto` + Static SSR + `InteractiveServer`)
- ✅ **Ziarno AI** assistant (chat, product copilot, realtime voice, `Suggest`/`AutoExecute` modes + audit trail)
- ✅ **Kombajn** observability, error store & strict quality gate (`kombajn.toml`)
- ✅ **RentSpot Design System v2** (Coral `#C83645` + Deep Navy `#1B2350`, WCAG AA Light & Dark modes)
- ✅ Stripe payment integration (Checkout Sessions + PaymentIntents outside Serializable DB locks + `40001` retry)
- ✅ Rate limiting (`api`, `auth`, `session`, `ai` policies) & authenticated SignalR tenant verification
- ✅ Azure Key Vault + Azure Blob Storage + SkiaSharp image variants + Code 128 barcodes
- ✅ PDF contract & VAT invoice generation (QuestPDF)
- ✅ Email (MailKit SMTP) & SMS (SMSAPI.pl / SerwerSMS) notifications with Demo sandbox protection
- ✅ Hourly & daily rentals, reservation holds, customer session management, Leaflet map

### **🚧 In Progress / Planned**
- ℹ️ CI/CD and containerization are intentionally out of scope — build and deploy are done outside GitHub Actions (`az webapp deploy` / Visual Studio Publish)
- 🚧 Application Insights dashboards & alerting
- 🚧 CloudFlare CDN integration
- 🚧 Production Stripe live-keys rollout per partner tenant
- 📅 Multi-language storefront support (PL / EN / DE)

---

## 🔒 **Security**

> **🔐 ZERO secrets in code!**

This project uses **Azure Key Vault** for all sensitive data:
- 🔑 Database connection strings
- 🔑 API keys (Stripe, SMTP, SMS, AI)
- 🔑 JWT signing keys
- 🔑 Azure storage credentials

**📖 Read [SECURITY.md](SECURITY.md) for complete security guidelines.**

---

## 📊 **Project Status**

| Component | Status | Details |
|-----------|--------|---------|
| 🎨 **Admin Panel** | ✅ **Production Ready** | Unified Blazor Web App (`InteractiveServer`), WCAG AA Light & Dark |
| 📡 **REST API & SignalR** | ✅ **Production Ready** | Hosted in-process by `SportRental.Admin` (`MapSportRentalApi` / `MapControllers` + JWT/Cookie auth) |
| 💻 **Client Marketplace** | ✅ **Production Ready** | `SportRental.Client` rendered via `InteractiveAuto` + Static SSR |
| 📸 **File Storage** | ✅ **Production Ready** | Direct Azure Blob Storage (`App_Data` fallback in dev/test) + SkiaSharp image variants |
| 🤖 **AI & Observability** | ✅ **Production Ready** | Ziarno AI (`gpt-6.1-sol-eu` / `gpt-6-luna-eu`) + Kombajn telemetry & quality gate |
| 💳 **Payments** | ✅ **Sandbox Ready** | Stripe Checkout & PaymentIntents integrated |
| 🧪 **Tests** | ✅ **1017 Automated** | Admin 777 · Client 140 · Playwright E2E + axe-core WCAG AA 100 (Kombajn Gate) |
| 📚 **Documentation** | ✅ **Complete** | Comprehensive guides & API docs |

---

## 💼 **License**

### **📜 Proprietary License - Commercial Use Only**

> **⚠️ This software is proprietary and protected by copyright law.**

#### **🚫 You MAY NOT:**
- ❌ Use this software for commercial purposes without a license
- ❌ Copy, modify, or distribute this software
- ❌ Create derivative works based on this software
- ❌ Use this software in production environments
- ❌ Remove or modify copyright notices

#### **✅ You MAY:**
- ✅ View the source code for educational purposes
- ✅ Report bugs and security vulnerabilities
- ✅ Discuss the architecture and implementation

#### **💰 Commercial Licensing**

**Interested in using SportRental for your business?**

For commercial licensing, custom development, or technical support:

📧 **Contact:** hdtdtr@gmail.com

**We offer:**
- 💼 **Commercial Licenses** - Full rights to use in your business
- 🛠️ **Custom Development** - Tailored features for your needs
- 🤝 **Technical Support** - Priority support & maintenance
- 🎓 **Training & Consulting** - Get up to speed quickly

**Pricing:** Contact for a quote based on your requirements.

---

**Copyright © 2025–2026 Damian Tarnowski. All Rights Reserved.**

---

## 🤝 **Contributing**

While this is **proprietary software**, we welcome:
- 🐛 **Bug Reports** - Help us improve quality
- 💡 **Feature Suggestions** - Share your ideas
- 🔒 **Security Reports** - Responsible disclosure

Please see [SECURITY.md](SECURITY.md) for security vulnerability reporting.

---

## 📞 **Contact & Support**

**For licensing inquiries:**
- 📧 Email: hdtdtr@gmail.com
- 💼 GitHub: [DamianTarnowski](https://github.com/DamianTarnowski)

---

<div align="center">

**🏂 Built with ❤️ using .NET 11 & Blazor Web App**

[![.NET](https://img.shields.io/badge/.NET-512BD4?style=for-the-badge&logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![Blazor](https://img.shields.io/badge/Blazor-512BD4?style=for-the-badge&logo=blazor&logoColor=white)](https://blazor.net/)
[![Azure](https://img.shields.io/badge/Azure-0078D4?style=for-the-badge&logo=microsoft-azure&logoColor=white)](https://azure.microsoft.com/)

---

**⭐ If you're interested in licensing SportRental, please get in touch!**

</div>
