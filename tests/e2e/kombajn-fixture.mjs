// Fixture Playwrighta kontraktu QA Kombajnu (P2.2c, protokół fixture'a 1). Źródło: repo Kombajnu
// `src/kombajn/qa/playwright/kombajn-fixture.mjs`; bramka podaje jego ścieżkę zestawowi w KOMBAJN_PLAYWRIGHT_FIXTURE.
//
// Użycie w testach apki (zamiast importu z '@playwright/test'):
//   import { test, expect, expectRefusal, act, interactive } from './kombajn-fixture.mjs';
//
// Na każdy test (fixture automatyczny):
// 1. identyfikator przypadku dla SDK: `pw-<testId>-<tytuł ASCII>` (drukowalne ASCII bez spacji, do 200 znaków — D31;
//    identyfikator werdyktu ma spacje i „›”, więc go nie używamy) i adnotacja `kombajn-case` z tą wartością — werdykt łączy
//    po niej wystąpienia z rejestru z przypadkiem;
// 2. nagłówek `X-Kombajn-Case` (extraHTTPHeaders: strony i `request`) **i** ciasteczko `kombajn-case` w kontekście
//    przeglądarki (D36: Chromium nie dodaje nagłówków do WebSocket obwodu Blazora);
// 3. przy tokenie (KOMBAJN_QA_TOKEN, tylko pod bramką): `POST /kombajn/qa/flush` przed testem i po nim (po zamknięciu
//    kontekstu przeglądarki), wynik w adnotacji `kombajn-flush` (JSON). Błąd bariery nie oblewa testu — to błąd wykonania,
//    który ocenia werdykt (rejestr niewiarygodny), a nie regresja apki.
//
// 4. (P1.2d) piaskownica Chromium z trybu bramki: `KOMBAJN_CHROMIUM_SANDBOX` = `on`/`off` (klucz `chromium_sandbox`
//    zestawu w kombajn.toml) → `launchOptions.chromiumSandbox` przeglądarki workera. Bez tej zmiennej (poza bramką)
//    `launchOptions` zostaje bez zmian. Nadpisanie jest opcją (`option: true`): bez tego konfiguracja z własnym
//    `use.launchOptions` kończy się błędem Playwrighta, a z nim wartość z konfiguracji wygrywa — taka apka przekazuje tryb
//    sama (docs/kombajn-toml.md), a bramka pokazuje niezgodność trybu zamówionego i zaobserwowanego.
//
// 5. (P5.6) bramka równoległa: przy `KOMBAJN_WORKERS` = N > 1 worker Playwrighta o `TEST_PARALLEL_INDEX` = i rozmawia
//    z instancją i: przy imporcie tego modułu w procesie workera wartości `<NAZWA>__<i>` (lista nazw
//    w `KOMBAJN_WORKER_VARS`: KOMBAJN_BASE_URL, KOMBAJN_MAIL_URL, KOMBAJN_ORACLE_*) zastępują `<NAZWA>` w `process.env`.
//    Kod testów (wyrocznia SQL, odczyt poczty) czyta więc te same zmienne co przy jednym workerze. `baseURL` z konfiguracji
//    liczy się przed importem testów — konfiguracja bierze go z `kombajnBaseUrl()` (albo importuje ten moduł przed
//    odczytem `process.env`). Adnotacja `kombajn-flush` niesie `w: { index, workers }`; brak zmiennych workera, numer
//    workera ≥ N albo `baseURL` innej instancji = test kończy się błędem fixture'a (adnotacja bez bariery; rejestr
//    niewiarygodny), a nie ciche testy na cudzej instancji. Proces główny (globalSetup) widzi instancję 0;
//    `kombajnInstances()` daje wszystkie.
//
// Bez tokenu (lokalnie, poza bramką) fixture tylko ustawia nagłówek i ciasteczko; SDK poza trybem QA je ignoruje.
// Bez zależności poza '@playwright/test' i modułami Node. '@playwright/test' przez `createRequire` od katalogu zestawu:
// rozwiązywanie CJS uwzględnia NODE_PATH (narzędzia bramki leżą poza drzewem repo, a import ESM NODE_PATH ignoruje), a to
// ta sama instancja modułu, której używa runner. Bez `import.meta`: testy TS Playwright transpiluje razem z importowanymi
// plikami do CJS, gdzie `import.meta` jest błędem składni (sprawdzone na 1.61.1); plik działa też z testów ESM.
import { createRequire } from 'node:module';
import http from 'node:http';

const requireFromSuite = createRequire(`${process.cwd()}/`);
const { test: base, expect } = requireFromSuite('@playwright/test');

export const FIXTURE_PROTOCOL = 2;
export const CASE_HEADER = 'X-Kombajn-Case';
export const CASE_COOKIE = 'kombajn-case';
export const ANNOTATION_CASE = 'kombajn-case';
export const ANNOTATION_FLUSH = 'kombajn-flush';
export const ANNOTATION_EXPECT_REFUSAL = 'kombajn-expect-refusal';
export const WORKERS_ENV = 'KOMBAJN_WORKERS';
export const WORKER_VARS_ENV = 'KOMBAJN_WORKER_VARS';

function workerCount(env = process.env) {
  const n = Number(env[WORKERS_ENV]);
  return Number.isInteger(n) && n > 1 ? n : 1;
}

function workerVarNames(env = process.env) {
  return String(env[WORKER_VARS_ENV] || '').split(',').map((s) => s.trim()).filter(Boolean);
}

/**
 * Przepisanie zmiennych workera (P5.6) w tym procesie. Zwraca `{ workers, index, error? }`; `index` = null w procesie
 * głównym Playwrighta (bez TEST_PARALLEL_INDEX) — tam zostają wartości instancji 0. Przy błędzie zmienne workera są
 * usuwane z `process.env`, żeby testy nie rozmawiały po cichu z instancją 0.
 */
export function applyKombajnWorker(env = process.env) {
  const workers = workerCount(env);
  if (workers <= 1) return { workers: 1, index: 0 };
  const raw = env.TEST_PARALLEL_INDEX;
  if (raw === undefined || raw === '') return { workers, index: null };
  const index = Number(raw);
  const names = workerVarNames(env);
  let error = null;
  if (!Number.isInteger(index) || index < 0 || index >= workers) {
    error = `worker ${raw} poza liczbą instancji bramki (${workers}) — workers w konfiguracji Playwrighta musi być ` +
      `równe ${WORKERS_ENV}`;
  } else {
    const missing = names.filter((name) => !env[`${name}__${index}`]);
    if (!names.includes('KOMBAJN_BASE_URL') || missing.length) {
      error = `brak zmiennych workera ${index}: ${missing.join(',') || `${WORKER_VARS_ENV} bez KOMBAJN_BASE_URL`}`;
    }
  }
  if (error) {
    // Bez swojej instancji worker nie może po cichu rozmawiać z instancją 0 (wartości bez sufiksu).
    for (const name of Object.keys(env)) {
      if (names.includes(name) || /^KOMBAJN_(BASE_URL|MAIL_URL|ORACLE_[A-Z_]+)$/.test(name)) delete env[name];
    }
    return { workers, index, error };
  }
  for (const name of names) env[name] = env[`${name}__${index}`];
  return { workers, index };
}

const WORKER = applyKombajnWorker();

/** Worker tego procesu: `{ workers, index, error? }` (P5.6). */
export function kombajnWorker() {
  return { ...WORKER };
}

/** Adres instancji tego workera (w procesie głównym — instancji 0); do `use.baseURL` w konfiguracji Playwrighta. */
export function kombajnBaseUrl(fallback) {
  if (WORKER.error) return undefined;
  return process.env.KOMBAJN_BASE_URL || fallback;
}

/** Wszystkie instancje przebiegu z wartościami zmiennych (np. dla globalSetup, który przygotowuje każdą instancję). */
export function kombajnInstances(env = process.env) {
  const workers = workerCount(env);
  if (workers <= 1) {
    const own = Object.entries(env).filter(([k]) => /^KOMBAJN_(BASE_URL|MAIL_URL|ORACLE_[A-Z_]+)$/.test(k) && !k.includes('__'));
    return [{ index: 0, env: Object.fromEntries(own) }];
  }
  const names = workerVarNames(env);
  const missing = names.length ? Array.from({ length: workers }, (_, i) => names.filter((n) => !env[`${n}__${i}`])
    .map((n) => `${n}__${i}`)).flat() : [WORKER_VARS_ENV];
  if (missing.length) {
    throw new Error(`kombajnInstances: brak zmiennych instancji bramki (${missing.slice(0, 3).join(', ')})`);
  }
  return Array.from({ length: workers }, (_, index) => ({
    index, env: Object.fromEntries(names.map((name) => [name, env[`${name}__${index}`]])),
  }));
}

function sameOrigin(a, b) {
  try {
    return new URL(a).origin === new URL(b).origin;
  } catch {
    return false;
  }
}

/** Identyfikator przypadku dla SDK: stabilny `testId` Playwrighta (projekt + plik + tytuły) i czytelny skrót tytułu. */
export function kombajnCaseId(testInfo) {
  const repeat = testInfo.repeatEachIndex ? `-x${testInfo.repeatEachIndex}` : '';
  const head = `pw-${testInfo.testId}${repeat}`;
  const room = Math.max(0, 199 - head.length);
  const slug = testInfo.title.normalize('NFKD').replace(/[^A-Za-z0-9]+/g, '-').replace(/^-+|-+$/g, '')
    .slice(0, Math.min(60, room));
  return slug ? `${head}-${slug}` : head.slice(0, 200);
}

/** Deklaracja oczekiwanej odmowy biznesowej (kod z `ReportRefusal`) w bieżącym teście. */
export function expectRefusal(code) {
  if (typeof code !== 'string' || !/^[\x21-\x7e]{1,200}$/.test(code)) {
    throw new Error(`expectRefusal: kod odmowy musi być drukowalnym ASCII bez spacji (dostałem ${JSON.stringify(code)})`);
  }
  base.info().annotations.push({ type: ANNOTATION_EXPECT_REFUSAL, description: code });
}

function baseUrl(testInfo) {
  return process.env.KOMBAJN_BASE_URL || testInfo.project.use?.baseURL || '';
}

/** POST flush przez node:http — bez Origin i Sec-Fetch-*, które brama QA SDK odrzuca. Nie rzuca wyjątków. */
function flush(url, token, timeoutMs) {
  return new Promise((resolve) => {
    let target;
    try {
      target = new URL(`/kombajn/qa/flush?timeoutMs=${timeoutMs}`, url);
    } catch (error) {
      resolve({ ok: false, error: `zły adres instancji: ${error.message}` });
      return;
    }
    if (target.protocol !== 'http:') {
      resolve({ ok: false, error: `instancja QA tylko przez http na pętli zwrotnej (${target.protocol})` });
      return;
    }
    const started = Date.now();
    const req = http.request(target, {
      method: 'POST', headers: { 'X-Kombajn-Qa-Token': token, 'Content-Length': 0, Accept: 'application/json' },
      timeout: timeoutMs + 15000,
    }, (res) => {
      const chunks = [];
      res.on('data', (c) => chunks.push(c));
      res.on('end', () => {
        let body = null;
        try { body = JSON.parse(Buffer.concat(chunks).toString('utf8')); } catch { /* ciało bez JSON */ }
        const out = { http: res.statusCode, ms: Date.now() - started };
        if (body && typeof body === 'object') {
          for (const k of ['complete', 'clean', 'instanceId', 'store', 'dropped', 'failedWrites', 'pending', 'error', 'reason']) {
            if (k in body) out[k] = body[k];
          }
          if (Array.isArray(body.runningBackgroundWork) && body.runningBackgroundWork.length) {
            out.running = body.runningBackgroundWork.slice(0, 3);
          }
        }
        out.ok = res.statusCode === 200 && out.complete === true;
        resolve(out);
      });
    });
    req.on('timeout', () => req.destroy(new Error('przekroczony czas żądania')));
    req.on('error', (error) => resolve({ ok: false, error: String(error.message).slice(0, 120) }));
    req.end();
  });
}

export const CHROMIUM_SANDBOX_ENV = 'KOMBAJN_CHROMIUM_SANDBOX';

/** `launchOptions` workera z trybem piaskownicy bramki (tylko Chromium; inny tryb niż on/off = bez zmian). */
export function sandboxedLaunchOptions(launchOptions, browserName, mode = process.env[CHROMIUM_SANDBOX_ENV]) {
  if (browserName !== 'chromium' || (mode !== 'on' && mode !== 'off')) return launchOptions;
  return { ...(launchOptions || {}), chromiumSandbox: mode === 'on' };
}

export const test = base.extend({
  // P1.2d: zmierzone 4.11 na Playwright 1.61.1 — z `option: true` działa przy konfiguracji bez `use.launchOptions`
  // (renderery we własnej przestrzeni nazw użytkownika), a konfiguracja z własnym `launchOptions` nie kończy się błędem.
  launchOptions: [async ({ launchOptions, browserName }, use) => {
    await use(sandboxedLaunchOptions(launchOptions, browserName));
  }, { scope: 'worker', option: true }],

  kombajnCase: [async ({ baseURL }, use, testInfo) => {
    const caseId = kombajnCaseId(testInfo);
    testInfo.annotations.push({ type: ANNOTATION_CASE, description: caseId });
    const token = process.env.KOMBAJN_QA_TOKEN;
    const url = baseUrl(testInfo);
    const timeoutMs = Number(process.env.KOMBAJN_QA_FLUSH_TIMEOUT_MS) || 30000;
    const record = { v: FIXTURE_PROTOCOL };
    if (WORKER.workers > 1) {
      // P5.6: worker przebiegu równoległego — numer i (ewentualny) błąd przypisania do instancji.
      record.w = { index: WORKER.index, workers: WORKER.workers };
      if (WORKER.index !== testInfo.parallelIndex) {
        record.w.error = `TEST_PARALLEL_INDEX ${WORKER.index} ≠ parallelIndex ${testInfo.parallelIndex}`;
      } else if (WORKER.error) {
        record.w.error = WORKER.error;
      } else if (baseURL && url && !sameOrigin(baseURL, url)) {
        record.w.error = `baseURL ${baseURL} to nie instancja workera (${url}) — use.baseURL z kombajnBaseUrl()`;
      }
    }
    if (record.w?.error) {
      // Test bez swojej instancji nie biegnie (nigdy pass, także w apce bez kontraktu SDK); adnotacja zostaje dowodem.
      record.skipped = 'worker-instance';
      testInfo.annotations.push({ type: ANNOTATION_FLUSH, description: JSON.stringify(record) });
      throw new Error(`Kombajn: worker ${WORKER.index} bez swojej instancji bramki — ${record.w.error}`);
    } else if (!token || !url) {
      record.skipped = token ? 'no-base-url' : 'no-token';
    } else {
      record.start = await flush(url, token, timeoutMs);
    }
    await use(caseId);
    // Teardown: kontekst przeglądarki (zależny od tego fixture'a) jest już zamknięty — bariera obejmuje też obwód.
    if (!record.skipped) {
      record.end = await flush(url, token, timeoutMs);
    }
    testInfo.annotations.push({ type: ANNOTATION_FLUSH, description: JSON.stringify(record) });
  }, { auto: true, timeout: 120000 }],

  extraHTTPHeaders: async ({ extraHTTPHeaders, kombajnCase }, use) => {
    await use({ ...(extraHTTPHeaders || {}), [CASE_HEADER]: kombajnCase });
  },

  context: async ({ context, kombajnCase }, use, testInfo) => {
    const url = baseUrl(testInfo);
    if (url) {
      await context.addCookies([{ name: CASE_COOKIE, value: kombajnCase, url }]);
    }
    await use(context);
  },
});

// --- Ekran ustalony (P5.11): pomocniki dla testów Blazor Server z `Kombajn.Blazor` ---------------------------------------
//
//   import { test, expect, act, interactive } from './kombajn-fixture.mjs';
//   await page.goto('/faktury/nowa');
//   await interactive(page);                                   // obwód działa, ekran ustalony (także OnInitializedAsync)
//   await act(page, () => page.getByRole('button', { name: 'Zapisz' }).click());
//   await expect(page.getByText('Zapisano')).toBeVisible();    // treść po akcji jest już na ekranie
//
// `act` czeka na SWOJE wejście i na ekran po nim: procedurę zdarzenia, pracę cyklu życia komponentów uruchomioną renderem
// (OnInitializedAsync/OnParametersSetAsync), nawigację w obwodzie (NavigateTo, odnośnik) i zajętość zgłoszoną przez apkę
// (`KombajnBusy`). Jak: bariera (`DotNet.invokeMethodAsync('Kombajn.Blazor', 'KombajnBarrier')`) idzie do obwodu tym samym
// połączeniem co kliknięcia, więc obwód przetwarza ją po nich i zwraca liczbę swoich wejść; pomocnik czeka, aż znacznik
// `[data-kombajn-ready]` tego obwodu pokaże `data-kombajn-settled` co najmniej tyle (obwód był wolny po tych wejściach,
// a znacznik renderuje się po treści). Bariera, która trafi na zajęty obwód, sama liczy się jako wejście (czekamy na
// kolejną bezczynność). W apce z interaktywnymi wyspami (P5.11b) pomocnik czeka też na nawigację rozszerzoną
// (`enhancednavigationstart` → `enhancedload`) i dopiero potem stawia barierę, która obejmuje dołączenie nowych wysp.
// Przed akcją ta sama bariera: wcześniejsze wejścia testu (np. `fill` z `@bind`) muszą się skończyć, zanim zaczniemy liczyć. Błędy (`KombajnReadyError`, pole `code`): `no-marker` (brak znacznika:
// apka bez `<KombajnReady />`, znacznik wyłączony poza trybem QA albo ekran bez obwodu), `disabled`, `untracked` (SDK nie
// śledzi cyklu życia w tej wersji .NET — nie ogłaszamy gotowości bez tej części), `no-input` (akcja nie dotarła do obwodu:
// wyłączony przycisk, element bez procedury, debounce), `circuit-changed` (przeładowanie albo pełna nawigacja w akcji —
// potem `interactive(page)`), `timeout` (z opisem zajętości obwodu). Czego pomocnik nie widzi: praca uruchomiona
// w OnAfterRenderAsync, timerze albo zadaniu bez `await` bez `KombajnBusy`; wywołania .NET z JS; opóźnione zdarzenia
// (debounce) wysłane po barierze.
export const READINESS_TRANSPORT_VERSION = 2;
export const READY_MARKER = '[data-kombajn-ready]';
export const READY_TIMEOUT_MS = Number(process.env.KOMBAJN_READY_TIMEOUT_MS) || 30000;

/** Błąd pomocników gotowości: `code` = no-marker | disabled | untracked | no-input | circuit-changed | barrier | timeout. */
export class KombajnReadyError extends Error {
  constructor(code, message) {
    super(message);
    this.name = 'KombajnReadyError';
    this.code = code;
  }
}

function deadline(options) {
  const timeout = options?.timeout ?? READY_TIMEOUT_MS;
  const end = Date.now() + timeout;
  return { timeout, left: () => Math.max(1, end - Date.now()) };
}

// Jeden termin publicznego oczekiwania. Nie przerywa uruchomionego callbacka/RPC; po terminie nie zaczyna kolejnych kroków.
async function withReadinessDeadline(options, run, timeoutError) {
  const timeout = options?.timeout ?? READY_TIMEOUT_MS;
  if (!Number.isFinite(timeout) || timeout <= 0) {
    throw new TypeError('Pomocnik gotowości wymaga dodatniego, skończonego timeout.');
  }
  const end = performance.now() + timeout;
  let timer;
  const time = {
    timeout,
    selector: options?.marker ?? READY_MARKER,
    binding: null,
    timeoutError: timeoutError ?? (() => new KombajnReadyError('timeout',
      `Pomocnik gotowości przekroczył ${timeout} ms; rozpoczęty callback lub RPC nie został anulowany. ` +
      `Ostatni znacznik: ${describe(time.lastMarker)}; bariera zajęta: ${time.lastBarrier?.busy || '—'}.`)),
    check() { if (performance.now() >= end) throw time.timeoutError(); },
    left() { time.check(); return Math.max(1, Math.ceil(end - performance.now())); },
    async within(operation) {
      time.check();
      let result;
      try { result = await operation(); }
      catch (error) { time.check(); throw error; }
      time.check();
      return result;
    },
    lastMarker: null,
    lastBarrier: null,
  };
  const expired = new Promise((_, reject) => {
    const schedule = () => {
      const remaining = end - performance.now();
      if (remaining <= 0) reject(time.timeoutError());
      else timer = setTimeout(schedule, Math.min(Math.max(1, Math.ceil(remaining)), 2147483647));
    };
    schedule();
  });
  try {
    const verified = async () => {
      const result = await run(time);
      if (time.verify) await time.within(time.verify);
      return result;
    };
    const result = await Promise.race([verified(), expired]);
    time.check();
    return result;
  } finally {
    clearTimeout(timer);
  }
}

function missingMarkerError(page, time, blazor) {
  return new KombajnReadyError('no-marker', `Brak znacznika gotowości ${READY_MARKER} po ${time.timeout} ms na ${page.url()}` +
    (blazor === false ? ' (strona bez Blazora)' : '') + ': apka bez Kombajn.Blazor albo bez <KombajnReady /> w interaktywnym układzie ' +
    '(Blazor WebAssembly: bez <KombajnWasmReady /> w układzie, AddKombajnWasmTracking w kliencie HTTP albo bez żądania do serwera, ' +
    'które przyniesie sygnał trybu QA), ' +
    'znacznik wyłączony poza trybem QA (Kombajn:Blazor:ReadyMarker) albo ekran bez obwodu (prerender, SSR).');
}

async function readMarker(page, time) {
  try {
    const marker = await page.evaluate((selector) => {
      const found = document.querySelectorAll(selector);
      if (found.length > 1) return { transportError: 'multiple-markers' };
      const m = found[0];
      let entry;
      try { entry = m && globalThis[Symbol.for('kombajn.readiness.transport.v2')]?.inspect(m); }
      catch (error) {
        return { transportError: String(error?.message || error).match(/KOMBAJN_TRANSPORT:([a-z-]+)/)?.[1] ?? 'barrier' };
      }
      return m ? { ...m.dataset, kombajnRegistration: entry?.registration } : null;
    }, time.selector);
    if (marker?.transportError) throw new KombajnReadyError(marker.transportError, 'Odmowa tożsamości znacznika.');
    if (time.binding && (!marker || marker.kombajnGeneration !== time.binding.generation || marker.kombajnRegistration !== time.binding.registration))
      throw new KombajnReadyError('generation-changed', 'Znacznik zmienił generację w trakcie operacji.');
    return marker;
  } catch (error) {
    if (error instanceof KombajnReadyError) throw error;
    const code = String(error?.message || error).match(/KOMBAJN_TRANSPORT:([a-z-]+)/)?.[1];
    if (code) throw new KombajnReadyError(code, 'Odmowa tożsamości znacznika podczas odczytu.');
    return null;
  }
}

function describe(marker) {
  if (!marker) return 'brak znacznika';
  return `obwód ${marker.kombajnCircuit}, wejścia ${marker.kombajnInputs}, ustalone ${marker.kombajnSettled}, ` +
    `akcja ${marker.kombajnSeq}, zajęte: ${marker.kombajnBusy || '—'}, cykl życia: ${marker.kombajnLifecycle}`;
}

async function waitMarker(page, time) {
  try {
    await page.locator(time.selector).first().waitFor({ state: 'attached', timeout: time.left() });
  } catch {
    time.check();
    const blazor = await time.within(() => page.evaluate(() => typeof window.Blazor !== 'undefined')).catch(() => false);
    throw missingMarkerError(page, time, blazor);
  }
}

// Błędy wywołania bariery, po których warto spróbować ponownie (obwód jeszcze nie podłączył dyspozytora .NET).
const BARRIER_NOT_READY = /brak window\.DotNet|No call dispatcher|dispatcher has been set|not been initialized/i;
// Błędy znaczące, że strona albo obwód zniknęły w trakcie (pełna nawigacja, forceLoad, przeładowanie, rozłączenie).
const BARRIER_GONE = /context was destroyed|navigat|Target (page|closed)|disconnect|'Connected' State|connection.*(closed|stopped)/i;

async function callBarrier(page, ms, selector, binding) {
  try {
    return await page.evaluate(async ({ limit, selector, binding }) => {
      const markers = document.querySelectorAll(selector);
      if (markers.length !== 1) return { error: 'KOMBAJN_TRANSPORT:multiple-markers' };
      const marker = markers[0];
      const transport = globalThis[Symbol.for('kombajn.readiness.transport.v2')];
      const entry = transport?.inspect(marker);
      if (!entry) return { error: 'KOMBAJN_TRANSPORT:transport-unavailable' };
      if (binding && (binding.generation !== entry.generation || binding.circuit !== entry.circuit || binding.registration !== entry.registration))
        return { error: 'KOMBAJN_TRANSPORT:generation-changed' };
      let timer;
      const late = new Promise(resolve => { timer = setTimeout(() => resolve({ late: true }), limit); });
      try { return await Promise.race([transport.barrier(marker, entry.generation).then(r => ({ r })), late]); }
      catch (e) { return { error: String(e?.message || e).slice(0, 300) }; }
      finally { clearTimeout(timer); }
    }, { limit: ms, selector, binding });
  } catch (e) { return { error: String(e?.message || e).slice(0, 300) }; }
}

async function barrier(page, time) {
  // Oczekujemy pasywnie na rejestrację, bez próbnego wywołania .NET.
  const registered = await page.waitForFunction(({ selector, binding }) => {
    const markers = document.querySelectorAll(selector);
    if (markers.length > 1) return { error: 'multiple-markers' };
    const marker = markers[0];
    if (!marker) return binding ? { error: 'generation-changed' } : false;
    if (marker.dataset.kombajnTransport !== '2') return { error: 'protocol-mismatch' };
    let entry;
    try { entry = globalThis[Symbol.for('kombajn.readiness.transport.v2')]?.inspect(marker); }
    catch (error) { return { error: String(error.message).split(':').pop() }; }
    if (binding && (!entry || entry.registration !== binding.registration)) return { error: 'generation-changed' };
    return entry ? { ready: true } : false;
  }, { selector: time.selector, binding: time.binding }, { timeout: time.left() }).catch(error => {
    time.check();
    throw new KombajnReadyError('transport-unavailable', `Transport v2 nie został zarejestrowany: ${error.message}`);
  });
  try {
    const status = await registered.jsonValue();
    if (status.error) throw new KombajnReadyError(status.error, 'Odmowa rejestracji lub tożsamości transportu.');
  } finally { await registered.dispose(); }
  const out = await callBarrier(page, time.left(), time.selector, time.binding);
  if (out.late) throw new KombajnReadyError('timeout', 'Przekroczono termin odpowiedzi bariery v2.');
  if (out.error) {
    const code = out.error.match(/KOMBAJN_TRANSPORT:([a-z-]+)/)?.[1] ?? (BARRIER_GONE.test(out.error) ? 'circuit-changed' : 'barrier');
    throw new KombajnReadyError(code, `Bariera v2: ${out.error}`);
  }
  const r = out.r;
  if (!r || !r.enabled) {
    throw new KombajnReadyError('disabled', 'Obwód bez aktywnego znacznika gotowości (KombajnBarrier: enabled = false) — tryb QA ' +
      'albo Kombajn:Blazor:ReadyMarker = true i <KombajnReady /> w interaktywnym układzie.');
  }
  if (r.lifecycle !== 'tracked') {
    throw new KombajnReadyError('untracked', `SDK nie śledzi pracy cyklu życia komponentów (${r.lifecycle}) — pomocnik nie ogłosi ` +
      'gotowości bez tej części kontraktu; zaktualizuj Kombajn.Blazor do tej wersji .NET.');
  }
  time.binding ??= { generation: r.generation, circuit: r.circuit, registration: r.registration };
  time.verify = async () => {
    if (!await readMarker(page, time)) throw new KombajnReadyError('generation-changed', 'Znacznik zniknął przed zwrotem.');
  };
  time.lastBarrier = r;
  return r;
}

async function waitSettled(page, circuit, inputs, time) {
  try {
    const settledHandle = await page.waitForFunction(([selector, c, n, generation, registration]) => {
      const found = document.querySelectorAll(selector);
      if (found.length > 1) return { error: 'multiple-markers' };
      const m = found[0];
      if (!m || m.dataset.kombajnGeneration !== generation) return { error: 'generation-changed' };
      let entry;
      try { entry = globalThis[Symbol.for('kombajn.readiness.transport.v2')]?.inspect(m); }
      catch (error) {
        return { error: String(error?.message || error).match(/KOMBAJN_TRANSPORT:([a-z-]+)/)?.[1] ?? 'barrier' };
      }
      if (!entry || entry.registration !== registration) return { error: 'generation-changed' };
      // Mismatch jest sygnałem kończącym oczekiwanie, nie warunkiem false aż do deadline.
      // Tagged wynik wraca do Node bez rzucania w predykacie i bez dodatkowego RPC diagnostycznego.
      if (m && m.dataset.kombajnCircuit !== c) return { error: 'circuit-changed' };
      if (!m || Number(m.dataset.kombajnSettled) < n) return false;
      // W2 faza B (WASM): skończone animacje wejścia elementów z data-kombajn-animate (np. .rise) muszą dobiec końca;
      // nieskończone (wskaźniki ładowania) się nie liczą.
      const animate = m.dataset.kombajnAnimate;
      return !animate || !document.getAnimations().some((a) => {
        const target = a.effect && a.effect.target;
        const end = a.effect && a.effect.getComputedTiming ? a.effect.getComputedTiming().endTime : Infinity;
        return a.playState === 'running' && !!target && !!target.closest && !!target.closest(animate) && Number.isFinite(end);
      });
    }, [time.selector, circuit, inputs, time.binding?.generation, time.binding?.registration], { timeout: time.left(), polling: 10 });
    try {
      const value = await settledHandle.jsonValue();
      if (value?.error) throw new KombajnReadyError(value.error, 'Znacznik zmienił tożsamość podczas oczekiwania.');
    } finally { await settledHandle.dispose(); }
  } catch (error) {
    time.check();
    if (error instanceof KombajnReadyError) throw error;
    const transportCode = String(error?.message || error).match(/KOMBAJN_TRANSPORT:([a-z-]+)/)?.[1];
    if (transportCode) throw new KombajnReadyError(transportCode, 'Odmowa tożsamości podczas oczekiwania na ustalenie.');
    if (String(error).includes('KOMBAJN_TRANSPORT:generation-changed')) throw new KombajnReadyError('generation-changed', 'Zmieniła się generacja znacznika.');
    if (String(error?.message || error).includes('KOMBAJN_READINESS_CIRCUIT_CHANGED')) {
      throw new KombajnReadyError('circuit-changed', `Obwód zmienił się podczas oczekiwania na ustalenie (${circuit}). ` +
        'Po przeładowaniu albo pełnej nawigacji użyj interactive(page).');
    }
    const marker = await time.within(() => readMarker(page, time));
    if (marker && marker.kombajnCircuit !== circuit) {
      throw new KombajnReadyError('circuit-changed', `Obwód zmienił się w trakcie czekania (${circuit} → ${marker.kombajnCircuit}) ` +
        '— przeładowanie albo pełna nawigacja; po page.goto/reload użyj interactive(page).');
    }
    const now = time.lastBarrier;
    const live = now ? ` Ostatnia bariera: wejścia ${now.inputs}, ustalone ${now.settled}, zajęte: ${now.busy || '—'}.` : '';
    throw new KombajnReadyError('timeout', `Ekran nie ustalił się w ${time.timeout} ms po ${inputs} wejściach obwodu ${circuit}. ` +
      `Znacznik: ${describe(marker)}.${live} (${String(error && error.message || error).split('\n')[0]})`);
  }
}

// Nawigacja rozszerzona (P5.11b): w apce z interaktywnymi wyspami (interaktywność per strona/komponent, bez routera
// w obwodzie) nawigacja pobiera nową stronę i synchronizuje DOM, a nowe wyspy dołączają do obwodu dopiero potem
// (UpdateRootComponents). Tej części serwer nie widzi — śledzimy ją publicznymi zdarzeniami JS Blazora
// (`enhancednavigationstart`, `enhancedload`). Aktualizacja wysp idzie do obwodu mikrozadaniem zaraz po `enhancedload`,
// więc bariera wysłana po nim przychodzi już po niej (jedno połączenie, kolejność zachowana).
async function enhancedState(page) {
  try {
    return await page.evaluate(() => {
      const blazor = window.Blazor;
      if (!window.__kombajnEnhanced && blazor && typeof blazor.addEventListener === 'function') {
        const state = { started: 0, loaded: 0, pending: false };
        window.__kombajnEnhanced = state;
        blazor.addEventListener('enhancednavigationstart', () => { state.started++; state.pending = true; });
        blazor.addEventListener('enhancedload', () => { state.loaded++; state.pending = false; });
      }
      const s = window.__kombajnEnhanced;
      return s ? { started: s.started, loaded: s.loaded, pending: s.pending } : null;
    });
  } catch {
    return null; // kontekst strony zniszczony pełną nawigacją — ocenia to sprawdzenie obwodu
  }
}

async function waitEnhancedIdle(page, time) {
  try {
    await page.waitForFunction(() => !window.__kombajnEnhanced || !window.__kombajnEnhanced.pending, undefined,
      { timeout: time.left(), polling: 10 });
  } catch (error) {
    time.check();
    if (/context was destroyed|navigat/i.test(String(error && error.message))) return;
    throw new KombajnReadyError('timeout', `Nawigacja rozszerzona nie skończyła się w ${time.timeout} ms na ${page.url()} ` +
      `(brak zdarzenia enhancedload po enhancednavigationstart). Znacznik: ${describe(time.lastMarker)}.`);
  }
}

function sameEnhanced(a, b) {
  return !!a && !!b && a.started === b.started && a.loaded === b.loaded && !b.pending;
}

/**
 * Bariera i czekanie na ustalenie, powtarzane, dopóki w trakcie czekania zaczęła się albo skończyła nawigacja
 * rozszerzona (wtedy po jej `enhancedload` kolejna bariera obejmuje dołączenie nowych wysp). `first` dostaje wynik
 * pierwszej bariery (sprawdzenie, czy akcja dotarła do obwodu).
 */
async function settleLoop(page, time, circuit, first) {
  let result = null;
  await time.within(() => enhancedState(page)); // nasłuch zdarzeń nawigacji rozszerzonej przed pierwszym czekaniem na nią
  for (;;) {
    await time.within(() => waitEnhancedIdle(page, time));
    const marker = await time.within(() => readMarker(page, time));
    time.lastMarker = marker;
    if (circuit && (!marker || marker.kombajnCircuit !== circuit)) {
      throw new KombajnReadyError('circuit-changed', `Obwód zmienił się w trakcie akcji (${circuit} → ${marker ? marker.kombajnCircuit : 'brak znacznika'}) ` +
        '— przeładowanie albo pełna nawigacja; po page.goto/reload użyj interactive(page) zamiast act.');
    }
    const enhancedBefore = await time.within(() => enhancedState(page));
    const b = await time.within(() => barrier(page, time));
    if (circuit && b.circuit !== circuit) {
      throw new KombajnReadyError('circuit-changed', `Obwód zmienił się w trakcie akcji (${circuit} → ${b.circuit}).`);
    }
    if (!result) {
      first?.(b, marker);
    }
    result = b;
    await time.within(() => waitSettled(page, b.circuit, b.inputs, time));
    const enhancedAfter = await time.within(() => enhancedState(page));
    if (!enhancedBefore || sameEnhanced(enhancedBefore, enhancedAfter)) {
      return result;
    }
  }
}

/**
 * Czeka, aż strona ma obwód Blazora ze znacznikiem Kombajna, a ekran jest ustalony po wszystkich wejściach wysłanych
 * dotąd przez test (także po wejściu na stronę: OnInitializedAsync ekranu; w apce z wyspami — po dołączeniu wysp
 * z nawigacji rozszerzonej). Zwraca `{ circuit, inputs }`.
 */
export async function settle(page, options = {}) {
  return withReadinessDeadline(options, (time) => settleWithin(page, time));
}

async function settleWithin(page, time) {
  const previousError = time.timeoutError;
  // Legacy settle/act zachowują no-marker bez rozpoczynania diagnostycznego RPC po wygaśnięciu.
  time.timeoutError = () => missingMarkerError(page, time);
  try { await time.within(() => waitMarker(page, time)); }
  finally { time.timeoutError = previousError; }
  const b = await time.within(() => settleLoop(page, time, null, null));
  return { circuit: b.circuit, inputs: b.inputs };
}

/** Po `page.goto`/`page.reload`: obwód nowej strony działa, a ekran jest ustalony (to samo co `settle`). */
export const interactive = settle;

/**
 * Wykonuje akcję testu (`action`, np. `() => locator.click()`) i czeka na ekran po niej: obwód policzył co najmniej
 * `options.inputs` (domyślnie 1) nowych wejść, a potem był wolny — także po nawigacji rozszerzonej, którą akcja
 * uruchomiła (nowe wyspy dołączone do obwodu). Zwraca wynik akcji.
 */
export async function act(page, action, options = {}) {
  return withReadinessDeadline(options, async (time) => {
    const before = await settleWithin(page, time);
    const result = await time.within(action);
    const expected = options.inputs ?? 1;
    await settleLoop(page, time, before.circuit, (after, marker) => {
      // Bariera, która trafiła na zajęty obwód, sama jest wejściem — nie liczy się jako wejście akcji.
      const fromAction = after.inputs - before.inputs - (after.self ? 1 : 0);
      if (fromAction < expected) {
        throw new KombajnReadyError('no-input', `Akcja nie dotarła do obwodu: wejścia ${before.inputs} → ${after.inputs}` +
          `${after.self ? ' (w tym bariera na zajętym obwodzie)' : ''}, oczekiwane co najmniej +${expected} (wyłączony przycisk, ` +
          `element bez procedury zdarzenia, debounce albo zmiana bez zdarzenia). Znacznik: ${describe(marker)}.`);
      }
    });
    return result;
  });
}

/**
 * Jawna granica UI podczas trwającej procedury (np. otwarcie dialogu oczekującego na wynik).
 * Nie czeka na globalną bezczynność, także przed akcją. Potwierdza zmianę stanu wskazanego Locator
 * i nowe wejście obwodu; suma wejść nie koreluje konkretnego callbacka przy współbieżności.
 * Receipt nie oznacza Ready. Po zamknięciu oczekującego dialogu wywołaj zwykłe settle(page).
 * Timeout kończy oczekiwanie pomocnika, ale nie anuluje rozpoczętego callbacka. Późne zakończenie nie daje receipt.
 */
export async function actUntil(page, action, { target, state, timeout = READY_TIMEOUT_MS, inputs = 1, marker } = {}) {
  if (typeof action !== 'function' || !target || typeof target.waitFor !== 'function' ||
      typeof target.page !== 'function' || target.page() !== page) {
    throw new TypeError('actUntil wymaga akcji i Locator należącego do wskazanej Page.');
  }
  if (state !== 'visible' && state !== 'hidden') {
    throw new TypeError('actUntil obsługuje tylko state visible albo hidden.');
  }
  if (inputs !== 1 || !Number.isFinite(timeout) || timeout <= 0) {
    throw new TypeError('actUntil wymaga inputs=1 i dodatniego, skończonego timeout.');
  }
  const timeoutError = () => new KombajnReadyError('timeout',
    `Granica UI actUntil przekroczyła ${timeout} ms; rozpoczęty callback nie został anulowany.`);
  return withReadinessDeadline({ timeout, marker }, async (time) => {
    const within = time.within;
    await within(() => waitMarker(page, time));
    const before = await within(() => barrier(page, time)); // enabled i lifecycle=tracked, bez settled
    const markerBefore = await within(() => readMarker(page, time));
    if (!markerBefore || markerBefore.kombajnCircuit !== before.circuit) {
      throw new KombajnReadyError('circuit-changed', 'Obwód zmienił się przed granicą UI actUntil.');
    }
    await within(() => target.waitFor({ state: state === 'visible' ? 'hidden' : 'visible', timeout: time.left() }));
    await within(action);
    await within(() => target.waitFor({ state, timeout: time.left() }));
    const after = await within(() => barrier(page, time));
    const markerAfter = await within(() => readMarker(page, time));
    if (after.circuit !== before.circuit || !markerAfter || markerAfter.kombajnCircuit !== before.circuit) {
      throw new KombajnReadyError('circuit-changed', 'Obwód zmienił się podczas granicy UI actUntil.');
    }
    if (!Number.isSafeInteger(before.inputs) || !Number.isSafeInteger(after.inputs) || typeof after.self !== 'boolean') {
      throw new KombajnReadyError('barrier', 'Bariera actUntil nie podała wiarygodnego licznika wejść/self.');
    }
    const inputCount = after.inputs - before.inputs - (after.self ? 1 : 0);
    if (inputCount < inputs) {
      throw new KombajnReadyError('no-input', `Granica UI zmieniła się bez potwierdzonego nowego wejścia: ` +
        `${before.inputs} → ${after.inputs}${after.self ? ' (w tym bariera)' : ''}.`);
    }
    return { boundaryReached: true, inputObserved: true, state, circuit: after.circuit, inputCount,
      inputEvidence: 'circuit-counter-only', strictCallbackCorrelation: false, globalIdleConfirmed: false,
      busy: after.busy, settled: after.settled };
  }, timeoutError);
}

/**
 * Escape w dialogu Blazor: zdarzenie dotarło i skończyło się, wskazany dialog zniknął,
 * opcjonalny rodzic pozostał otwarty, a fokus wrócił do podanego elementu.
 * Model/wartości formularza sprawdza aplikacja osobnym oraklem przed i po tej operacji.
 */
export async function dismissDialog(page, { dialog, from, parent, returnFocus, marker, timeout = READY_TIMEOUT_MS }) {
  return test.step('Escape zamyka właściwy dialog i przywraca fokus', async () => {
    const time = deadline({ timeout });
    const remaining = () => ({ timeout: time.left() });
    await expect(dialog).toBeVisible(remaining());
    await expect(from).toBeVisible(remaining());
    await expect(returnFocus).toBeAttached(remaining());
    if (parent) await expect(parent).toBeAttached(remaining());
    const target = await from.elementHandle({ timeout: time.left() });
    try {
      if (!target || !await dialog.evaluate((node, element) => node.contains(element), target)) {
        throw new Error('Kombajn: źródło Escape musi należeć do zamykanego dialogu');
      }
    } finally {
      await target?.dispose();
    }
    await act(page, () => from.press('Escape', remaining()), { timeout: time.left(), marker });
    await expect(dialog).toBeHidden(remaining());
    if (parent) await expect(parent, 'UI_ESCAPE_PARENT_CLOSED: Escape zamknął również dialog rodzica').toBeVisible(remaining());
    await expect(returnFocus).toBeFocused(remaining());
  });
}

export { expect };

/** Pojedyncza bariera dla crawla; ten sam deadline i tożsamość co fixture. */
export async function readinessBarrier(page, options = {}) {
  return withReadinessDeadline(options, async time => {
    await time.within(() => waitMarker(page, time));
    return time.within(() => barrier(page, time));
  });
}
