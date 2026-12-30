# RentSpot

[Polski](README.md) · **English**

**Sports equipment booking for customers and a back office for rental shops.** A customer checks dates, compares pickup points and pays a deposit. In the same system, an employee sees the booking, hands out the equipment and settles the return.

**[Move the ski return](https://app.aidamian.uk/portfolio/#pl/skis)** · [Compare weekend prices](https://app.aidamian.uk/portfolio/#pl/bikes) · [Run it locally](docs/QUICKSTART.md) · [Booking on a phone in 23 s](docs/screenshots/32-rezerwacja.webp) · [Gallery](docs/SHOWCASE.md) · [Architecture](doc/ARCHITECTURE.md) · [Tests](doc/TESTING_GUIDE.md)

[![RentSpot. Equipment search for summer and winter](docs/screenshots/01-hero-marketplace-light.png)](docs/SHOWCASE.md)

The product serves the Polish market, so its interface and most of the linked guides are in Polish. Code, identifiers, [SECURITY.md](SECURITY.md) and several [architecture decision records](doc/adr/README.md) are in English.

## What it does

| Where to start | What you can do |
| --- | --- |
| **Customer** · `/home` | Search for equipment, compare offers in a chosen city and check pickup hours. |
| **Catalogue** · `/products` | Pick dates, see how many items are free and sort offers by the price of the whole rental. The link keeps the filters, dates and page. |
| **Map** · [Two bikes, one weekend](docs/QUICKSTART.md#dwa-rowery-jeden-weekend) | Compare the cost at different pickup points. The catalogue and the map share dates and filters. |
| **Offer** · [Ski example](docs/SHOWCASE.md#szczegóły-oferty) | Compare rates for the same hours. When a model is taken, check the [next free slot](docs/SHOWCASE.md#następny-wolny-termin). |
| **Cart** · `/cart` | Set separate dates for each shop and see changes made in other browser tabs. |
| **Checkout** · `/checkout` | Review the deposit, discount and amount due at pickup. A price change stops the payment and shows the new quote. |
| **Partner panel** · `/Account/Demo` | Open a sample shop, create a rental and go through handover, return and settlement. |
| **My rentals** · [Pickup card](docs/SHOWCASE.md#karta-odbioru) | Find the booking code, check the settlement and download the dates to a calendar. |

![Results for Saturday, 9 am to 5 pm. Four products with prices and free items](docs/screenshots/02-catalog-marketplace-light.png)

## When is an item really free?

A shop has three identical pairs of skis. Two are taken from 9:00 to 12:00 and two from 12:00 to 16:00. A customer can book **one pair for the full seven hours**. A return at 12:00 frees the skis for a pickup at the same time.

[The availability calculation](SportRental.Admin/Services/Guards/InventoryAvailability.cs) uses the largest number of items taken at the same moment by rentals and active holds. [The shop calendar](SportRental.Admin/Services/ShopCalendar.cs) checks pickup and return separately, including exceptions to regular opening hours.

- Browsing leaves the stock unchanged. Adding an item to the cart creates a temporary hold.
- When dates or quantities change, the server checks the whole group. If a single item is missing, the previous holds stay valid.
- Before payment, the application assigns the holds to the order in a short PostgreSQL transaction. It contacts Stripe only after that transaction ends.

[Design decision and edge cases](doc/adr/0006-availability-and-checkout.md) · [Two-customer scenario](tests/e2e/specs/public-marketplace.spec.ts) · [Concurrency test on PostgreSQL](SportRental.Admin.Tests/Integration/BlazorWebAppUnifiedHostingTests.cs) · [850 variants compared with PostgreSQL](SportRental.Admin.Tests/Integration/SkiAvailabilityExampleTests.cs)

## Shop panel

[![Operator dashboard with pickups, returns, alerts and income](docs/screenshots/05-partner-dashboard-light.png)](docs/SHOWCASE.md#plan-dnia)

An employee can scan a Code 128 barcode, check the payment, prepare a PDF contract and record a return. The panel covers seasonal prices, discount codes, vouchers, VAT invoices, CSV export and KSeF FA(3), the Polish national e-invoicing system. The owner decides whether the AI assistant only suggests changes or carries them out, and sets its spending limits.

[Stock and settlement rules](doc/adr/0007-panel-wypozyczalni.md) · [Refunds and recovery after a lost connection](doc/adr/0008-zwroty.md) · [Full rental lifecycle test](tests/e2e/specs/full-lifecycle.spec.ts)

## Getting started

You need the [SDK from global.json](global.json) and an empty, separate PostgreSQL 16 or 17 database. The host runs migrations on that database when it starts.

```bash
git clone https://github.com/DamianTarnowski/SportRental.git
cd SportRental
dotnet restore SportRentalHybrid.sln --locked-mode
dotnet build SportRentalHybrid.sln -c Release --no-restore -warnaserror
```

Set the `ConnectionStrings__DefaultConnection` environment variable, for example as shown in the [quick start](docs/QUICKSTART.md). The `katalog` profile starts with eight products in two fictional shops.

```bash
dotnet run --project SportRental.Admin -c Release --no-build --launch-profile katalog
```

Open the [search page](http://localhost:5001/home) or the [demo panel](http://localhost:5001/Account/Demo).

## How it is built

One **.NET 11** host serves the Blazor pages, the API and SignalR. All shops share one PostgreSQL database. A database context has to choose a shop, or explicitly ask for all of them, before it can query shop data. [Skipping that step throws an exception](doc/adr/0002-multi-tenancy-query-filters-and-require-tenant.md).

| Project | Responsibility |
| --- | --- |
| [SportRental.Admin](SportRental.Admin/Program.cs) | Host, Identity, partner panel, API, background jobs and integrations. |
| [SportRental.Client](SportRental.Client/Pages) | Public pages, catalogue, map, cart and orders. Interactive views use Blazor InteractiveAuto. |
| [SportRental.Shared](SportRental.Shared/Time/RentalPeriod.cs) | Contracts, cart and date rules in the Europe/Warsaw time zone. |
| [SportRental.Infrastructure](SportRental.Infrastructure/ApplicationDbContext.cs) | EF Core, data model, migrations and PostgreSQL transactions. |
| [SportRental.Admin.Tests](SportRental.Admin.Tests) and [SportRental.Client.Tests](SportRental.Client.Tests) | Domain, integration, HTTP and component tests. |

[Case study](CASE_STUDY.md) · [Architecture decisions](doc/adr/README.md) · [API contracts](doc/API_DOCUMENTATION.md) · [Developer guide](doc/DEVELOPER_GUIDE.md)

## Verification

```bash
dotnet test SportRental.Client.Tests -c Release --no-build
```

The full [quality gate](kombajn.toml) covers client, server, PostgreSQL and browser tests. Each of the four Playwright processes gets its own database clone and application instance. The tests also check a 320 px wide screen and accessibility with axe-core. Required cases are listed for the [client](scripts/qa/client-required.txt), [server](scripts/qa/admin-required.txt) and [browser](scripts/qa/e2e-required.txt), so a missing test fails the gate.

## Author and licence

Created by [Damian Tarnowski](https://github.com/DamianTarnowski). This is a **source-available** project, not open source. You may read the code and run it locally for non-commercial evaluation under the [licence](LICENSE). Production or commercial use needs a [commercial licence](COMMERCIAL_LICENSE.md).

[Feedback](CONTRIBUTING.md) · [Report a security issue privately](SECURITY.md) · [Changelog](CHANGELOG.md)
