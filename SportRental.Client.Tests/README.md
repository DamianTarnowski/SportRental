# SportRental.Client.Tests — Testy komponentowe i kontraktowe (`bUnit 2.15.2`)

Zestaw **`243`** deterministycznych testów jednostkowych, komponentowych (`bUnit`) i kontraktowych dla warstwy `SportRental.Client` (`InteractiveAuto` w `.NET 11` Blazor Web App + `MudBlazor 9.14.0`).

---

[Wymagane przypadki](../scripts/qa/client-required.txt) obejmują też link do terminu, powrót z karty produktu, odpowiedzi HTTP w odwrotnej kolejności, zmianę czasu w Polsce oraz ponowienie operacji po utracie odpowiedzi.

## Zakres pokrycia (`243` wymaganych przypadków w bramce `kombajn.toml`)

- **Ścieżka koszyka i wyceny (`Cart` + `Checkout` + `CheckoutSuccess` + `CheckoutCancel`)** — wielotenantowy koszyk, wycena depozytów, kody rabatowe, karty podarunkowe (vouchery), przekierowanie do Stripe Checkout (`card`, `BLIK`, `Przelewy24`) oraz odzyskiwanie sesji gościa (`/guest-access`).
- **Katalog sprzętu i filtrowanie (`Products`, `ProductDetails`, `SelectTenant`, `Map`)** — fasetowe filtrowanie po województwie, mieście, kategorii i wypożyczalni, sortowanie wg odległości GPS, przełącznik motywu jasny/ciemny (`ClientThemeService` + `window.rsApplyTheme`) oraz bezpieczne stany ładowania i błędów API.
- **Autoryzacja i nawigacja powłoki (`ClientShellNavigation`, `BrowserCredentialsHandler`, `AuthService`)** — spójność sesji pomiędzy fazą Server i WebAssembly (`InteractiveAuto`), obsługa ciasteczek z `SameSite` / `credentials: include` oraz ochrona przed przekierowaniami na zewnętrzne domeny.
- **Kontrakty DTO i walidacja (`SportRental.Shared`)** — walidacja polskich numerów NIP (`PolishNipValidator`), formatowanie kwot PLN i strefy czasowej `Europe/Warsaw` (`PolishTimeZone`).

---

## Uruchamianie testów

```bash
# Pełny zestaw testów SportRental.Client.Tests
dotnet test SportRental.Client.Tests/SportRental.Client.Tests.csproj -c Release

# Filtrowanie wybranej klasy testowej
dotnet test SportRental.Client.Tests --filter "FullyQualifiedName~Checkout"
```

---

## Stos testowy (zgodny z `Directory.Packages.props`)

| Pakiet | Wersja | Zastosowanie |
|---|---|---|
| `xunit` | `2.9.3` | Runner testów jednostkowych i komponentowych |
| `bunit` | `2.15.2` | Renderowanie i interakcja z komponentami Razor (`InteractiveAuto`) |
| `AwesomeAssertions` | `9.6.0` | Czytelne asercje domenowe i DOM |
| `Moq` | `4.20.72` | Izolacja granic HTTP / JSInterop w testach komponentowych |
| `MudBlazor` | `9.14.0` | Komponenty UI testowane w drzewie renderowania `bUnit` |
| `Kombajn.Testing` | `0.1.0-dev.560.gcefe707` | Integracja z katalogiem wymaganych przypadków `scripts/qa/client-required.txt` |
