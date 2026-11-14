---
name: kombajn
description: Kombajn w repo apki sportrental — platforma jakości na R620 ze ścisłym werdyktem. Użyj przy pisaniu i naprawie testów E2E Playwright (import z kombajn-fixture.mjs, czekanie na koniec akcji act/interactive/settle, expectRefusal, workers), przy zmianach kombajn.toml i katalogu wymaganych przypadków, przy uruchamianiu bramki (kombajn gate, kombajn provenance record), przy czytaniu raportu bramki (report.html, verdict.json, gate.json) i znalezisk (app_error, skipped, retry, flaky, missing, egress_attempt, unverified) oraz przy kombajn sync.
---
<!-- Kombajn agent-docs 1, szablon 9ff9ee3eee48. Plik zarządzany w całości przez kombajn sync: zmiany ręczne nadpisze kolejny sync. -->
# Kombajn w repo sportrental

Kombajn uruchamia testy apki w bramce na R620: publikacja z pochodzeniem, baza z szablonu, instancja w izolacji, testy,
ścisły werdykt i raport. Przewodnik dla właściciela apki jest w repo Kombajnu: `docs/podlaczenie-apki.md` (na R620
`/home/hdtdtr/source/repos/kombajn/docs/`). Pola manifestu opisuje `docs/kombajn-toml.md`, a SDK — `sdk/README.md`.

## Ścisły werdykt

Porażką (`fail`) są:
- pominięcie w trakcie testu (`test.skip`);
- powtórka: `retry`, a także `flaky`, czyli zielony dopiero za którymś razem;
- `test.fail()`, nawet gdy test zawiódł zgodnie z oznaczeniem;
- zero testów, brak deklarowanego artefaktu, stary wynik;
- powtórzony identyfikator przypadku;
- przypadek spoza katalogu wymaganych przypadków albo brak wymaganego.

Co z tego wynika dla testów:
- W konfiguracji Playwrighta: `retries: 0`, reporter `json`, `metadata: { kombajnRunId: process.env.KOMBAJN_RUN_ID }`.
- Niestabilny test naprawiasz u przyczyny: czekanie przez `act`/`settle`, dane własne testu. Retry nie jest naprawą.
- Testu, którego przebieg nie ma uruchamiać, nie pomijasz w kodzie. Wykluczasz go przy wyborze testów (`testIgnore`, `grep`)
  i deklarujesz w `kombajn.toml` jako `[[suites.<n>.exclude]]` z `pattern` i obowiązkowym `reason`.
- Katalog wymaganych przypadków (`required_cases` w `kombajn.toml`) zmieniasz w tym samym commicie co testy. Przemianowany
  test bez zmiany katalogu daje naraz brak wymaganego przypadku i przypadek nieoczekiwany.

## Pisanie testów

- Importujesz z kopii fixture'a (sync jeszcze jej nie zakłada: `kombajn sync --app <repo apki> --fixture e2e/kombajn-fixture.mjs`) (ścieżką względną od pliku testu), nie z `@playwright/test`:
  `import { test, expect, expectRefusal, act, interactive, settle } from '<względna ścieżka>/kombajn-fixture.mjs';`.
  Fixture przypisuje test do przypadku w rejestrze błędów apki. Test bez niego w apce z SDK to `qa_case_unmapped`.
- Bez stałych czekań (`waitForTimeout`) i bez `networkidle`. W Blazor Server z `<KombajnReady />`:
  - `await interactive(page)` po `page.goto` i `page.reload`;
  - `await act(page, () => locator.click())` wokół akcji: czeka na ekran po akcji, także po nawigacji w obwodzie
    (`NavigateTo`, odnośnik). Akcję, która przeładowuje stronę (pełna nawigacja, `forceLoad`), wykonujesz poza `act`,
    a potem `await interactive(page)`;
  - `await settle(page)` przed sprawdzeniem, że czegoś nie ma (w bazie, w poczcie).

  Pracę, której Kombajn nie widzi (`OnAfterRenderAsync`, timer), apka zgłasza przez `KombajnBusy.Begin(...)`. Zakres
  otwierasz w procedurze zdarzenia albo w `OnInitialized`, zanim render uruchomi tę pracę. Zamykasz go (`Dispose`)
  po jej końcu i `StateHasChanged`, także przy błędzie (`finally`). Wzór: `sdk/README.md`, `KombajnBusy`.
  Błędy pomocników mają kod (`KombajnReadyError.code`):
  - `no-input` — akcja nie dotarła do obwodu (wyłączony przycisk, debounce);
  - `circuit-changed` — w `act` strona się przeładowała; akcję wykonaj poza `act`, potem `interactive`;
  - `timeout` — z opisem zajętości obwodu.
- Oczekiwana odmowa biznesowa (apka zgłasza ją przez `ReportRefusal(kod)`): `expectRefusal('<kod>')` na początku testu.
  Odmowa niezadeklarowana albo zadeklarowana i niewystąpiona = `refusal_mismatch`. Niezadeklarowana odmowa w teście
  ścieżki pozytywnej to błąd apki albo danych testu, a nie powód, żeby dopisać `expectRefusal`.
- Równolegle (`workers = N` w `[suites.<n>]` `kombajn.toml`): w konfiguracji `workers: Number(process.env.KOMBAJN_WORKERS ?? 1)`
  i `use: { baseURL: kombajnBaseUrl() }` z fixture'a. `globalSetup` przygotowuje każdą instancję
  (`kombajnInstances()`). Każdy worker ma własną instancję i bazę, więc testy nie liczą rekordów całej bazy.

## Dane, adresy, wyrocznia

- Dane tylko z deterministycznego, syntetycznego seeda (stałe identyfikatory, adresy `.test`). Nigdy kopia produkcji ani
  prawdziwe dane klientów.
- Adresy tylko od bramki: `KOMBAJN_BASE_URL` (w `kombajn.toml` `{instance_url}`). Żadnych stałych portów ani usług
  serwera. Połączenie poza przebieg to `egress_attempt`.
- Wynik biznesowy sprawdza niezależna wyrocznia:
  - SQL tylko rolą tylko do odczytu `<klon>_ro` ze zmiennych `KOMBAJN_ORACLE_*`, przy `database = "read"` w zestawie;
  - poczta przez odbiornik przebiegu `GET $KOMBAJN_MAIL_URL/messages`, przy `mail = "read"` i `[instance] mail = "sink"`.
- Sekretów nie wpisujesz do `kombajn.toml`, testów ani logów.

## Bramka

Na R620, w klonie apki. Publikacja idzie do nowego, pustego katalogu, własnego dla przebiegu. Build .NET idzie pod
wspólną blokadą buildów R620 (repo Kombajnu, `docs/farma.md`).

```bash
PUB=/mnt/nvme/kombajn/tmp/sportrental-pub-$(date -u +%Y%m%d%H%M%S)
MSBUILDDISABLENODEREUSE=1 flock -o /mnt/nvme/saldio/tmp/w4-tests.lock \
  kombajn provenance record --manifest kombajn.toml --publish "$PUB" -- \
  dotnet publish <Projekt>.csproj -c Release -o "$PUB" -m:4 -nodeReuse:false -p:UseSharedCompilation=false
kombajn gate --manifest kombajn.toml --publish "$PUB"
kombajn index runs --app sportrental            # historia przebiegów; szczegóły: kombajn index show --app sportrental <run_id>
```

- Przez zainstalowany `kombajn`, a nie z `PYTHONPATH` czyjegoś worktree Kombajnu.
- Kod wyjścia:
  - 0 — `pass`;
  - 1 — `fail`;
  - 3 — `unverified`: błąd platformy albo niewiarygodny rejestr; **to nie jest zielono**;
  - 2 — błąd konfiguracji.
- Strażnik dysków odmawia startu przy przegrzanym albo przepełnionym NVMe (kod 3). Czekasz, nie obchodzisz go.
- Długie przebiegi idą wyłącznie przez `kombajn gate` (jednostki `kombajn-*`, na których koniec czekają serwisowe timery
  R620), nigdy jako luźne procesy przez SSH. W oknie serwisowym ogłoszonym przez właściciela serwera bramek nie uruchamiasz.
- `kombajn agent run --manifest … --publish … --task <zadanie>.toml` to sesja agenta-testera na instancji (repo Kombajnu,
  `docs/agent-zadania.md`).

## Instancja dla człowieka (`kombajn up`)

Gdy właściciel apki chce zobaczyć ekran, znalezisko albo przepływ we własnej przeglądarce, uruchamia (albo prosi
o uruchomienie) `kombajn up`: instancja jak w bramce, z syntetycznym seedem, bez testów i werdyktu, z limitem czasu
i sprzątaniem. Z laptopa: `kombajn up --remote --manifest kombajn.toml --publish <publikacja na R620> --ttl 45m`
(tunel `ssh -L` tylko na pętli zwrotnej; Ctrl+C kończy i sprząta), na R620 to samo bez `--remote`, koniec przez
`kombajn down <id>`, stan w `kombajn farm status`. Logowanie: konta syntetycznego seeda z jego hasłem (repo Kombajnu,
`docs/up.md`). Agent nie otwiera przeglądarki na laptopie i nie wystawia instancji poza tunel.

## Raport i znaleziska

Ostatnia linia wyjścia bramki to ścieżka raportu: `/mnt/nvme/kombajn/runs/<run_id>/report.html`. W tym samym katalogu są
`verdict.json` (przypadki i znaleziska), `gate.json` (kroki, instancja, piaskownica, poczta), `qa-errors.json` (rejestr
błędów apki), `instance.log` i wyniki zestawu.

| Znalezisko | Znaczy | Co zrobić |
|---|---|---|
| `skipped`, `retry`, `flaky` | pominięty w trakcie albo zielony za drugim razem | napraw przyczynę niestabilności; wykluczenie z powodem tylko dla testu, którego ten przebieg nie ma uruchamiać, i za zgodą właściciela apki |
| `missing`, `unexpected` (pokrycie w `verdict.json`) | katalog wymaganych przypadków nie zgadza się z testami | nowy albo przemianowany test: katalog w tym samym commicie; wymagany test, który przestał się wykonywać, naprawiasz, a nie usuwasz z katalogu |
| `missing_artifact`, `no_tests`, `stale_result` | brak deklarowanego artefaktu, zero testów, stary wynik | popraw konfigurację zestawu (reporter, `kombajnRunId`, ścieżki) |
| `app_error`, `app_error_unassigned` | apka rzuciła wyjątek, także bez asercji w teście | napraw apkę; nie wyciszaj błędu w teście |
| `refusal_mismatch` | odmowa niezadeklarowana albo niewystąpiona | `expectRefusal` tylko dla odmowy, której test oczekuje |
| `qa_case_unmapped` | test nie używa fixture'a Kombajnu | import z kopii fixture'a |
| `egress_attempt` | apka albo test łączy się poza przebiegiem | adresy tylko z bramki, wywołania zewnętrzne wyłączone w trybie testowym; `[[instance.egress]]` z powodem tylko za zgodą właściciela apki |
| `provenance_mismatch`, `provenance_unproven` | publikacja nie pochodzi z tych źródeł | zbuduj przez `kombajn provenance record` |
| `unverified` | błąd platformy albo niewiarygodny rejestr | sprawdź `gate.json` i logi przebiegu; zgłoś właścicielowi Kombajnu |

Pełna tabela: `docs/podlaczenie-apki.md`, „Najczęstsze powody czerwonej bramki”.

## Czego nie robić

- Nie osłabiasz wyroczni bez zgody właściciela apki: mniej asercji, nowy skip, retry, wykluczenie, usunięty przypadek
  z katalogu, zmieniony baseline.
- Nie wyciszasz błędów apki ani odmów w teście, żeby bramka była zielona.
- Nie edytujesz ręcznie kopii fixture'a (sync jeszcze jej nie zakłada: `kombajn sync --app <repo apki> --fixture e2e/kombajn-fixture.mjs`), plików w `nuget/`, fragmentów `kombajn:begin`/`kombajn:end`, sekcji
  Kombajnu w `AGENTS.md` ani tego skilla. Odświeża je `kombajn sync --app <repo apki>`, a zgodność sprawdza
  `kombajn sync --app <repo apki> --check`.
- Nie łączysz się z produkcją (bazy, usługi, porty serwera) i nie używasz jej danych.
