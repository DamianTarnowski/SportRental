import type { Browser, BrowserContext, BrowserContextOptions, Page, TestInfo } from '@playwright/test';
import {
  CASE_COOKIE,
  CASE_HEADER,
  KombajnReadyError,
  interactive,
  kombajnBaseUrl,
  kombajnCaseId,
} from '../kombajn-fixture.mjs';

/**
 * Katalog artefaktów pomocniczych zrzutów ekranu (zgodny z E2E_OUTPUT w bramce Kombajn).
 */
export function e2eShotPath(relativePath: string): string {
  const out = process.env.E2E_OUTPUT ?? 'test-results';
  return `${out}/${relativePath.replace(/^\/+/, '')}`;
}

/**
 * Tworzy dodatkowy BrowserContext z nagłówkiem X-Kombajn-Case oraz ciasteczkiem kombajn-case,
 * dzięki czemu testy wielosesyjne przypisują wszystkie żądania HTTP i obwody SignalR do bieżącego przypadku QA.
 */
export async function newTrackedContext(
  browser: Browser,
  testInfo: TestInfo,
  options: BrowserContextOptions = {},
): Promise<BrowserContext> {
  const caseId = kombajnCaseId(testInfo);
  const baseUrl = kombajnBaseUrl(testInfo.project.use?.baseURL ?? 'http://127.0.0.1:5001');
  const ctx = await browser.newContext({
    locale: 'pl-PL',
    timezoneId: 'Europe/Warsaw',
    ignoreHTTPSErrors: true,
    ...options,
    extraHTTPHeaders: {
      ...(options.extraHTTPHeaders ?? {}),
      [CASE_HEADER]: caseId,
    },
  });
  if (baseUrl) {
    await ctx.addCookies([{ name: CASE_COOKIE, value: caseId, url: baseUrl }]);
  }
  return ctx;
}

/**
 * Logowanie do izolowanego tenanta demo (/Account/Demo → /dashboard).
 * Używa waitUntil: 'domcontentloaded' (obwód SignalR trzyma stały WebSocket, więc unikamy 'networkidle')
 * oraz bariery gotowości Kombajn v2 (interactive).
 */
export async function signInAsDemo(page: Page): Promise<void> {
  const resp = await page.goto('/Account/Demo', { waitUntil: 'domcontentloaded', timeout: 30_000 });
  if (!resp || !resp.ok()) {
    throw new Error(`Demo signin failed: ${resp?.status()}`);
  }
  if (!/\/dashboard/.test(page.url())) {
    await page.waitForURL(/\/dashboard/, { timeout: 30_000 }).catch(async () => {
      await page.goto('/dashboard', { waitUntil: 'domcontentloaded', timeout: 30_000 });
    });
  }
  await waitForBlazorReady(page);
}

/**
 * Czeka aż obwód Blazor Server i ekran ustalą się przez barierę Kombajn v2 (interactive).
 * Na stronach bez znacznika [data-kombajn-ready] (np. statyczne SSR / widoki bez MainLayout Admina)
 * czeka deterministycznie na wyrenderowanie głównego paska lub treści strony — bez stałych waitForTimeout.
 */
export async function waitForBlazorReady(page: Page): Promise<void> {
  await page.locator('.rs-appbar, main, body').first().waitFor({ state: 'visible', timeout: 20_000 });
  try {
    await interactive(page, { timeout: 20_000 });
  } catch (err) {
    if (err instanceof KombajnReadyError && (err.code === 'no-marker' || err.code === 'disabled')) {
      await page.locator('.rs-appbar').waitFor({ state: 'visible', timeout: 15_000 });
      return;
    }
    throw err;
  }
}

/**
 * Czeka deterministycznie na wyrenderowanie i hydrację publicznego widoku klienta (Static SSR lub InteractiveAuto),
 * bez oczekiwania na pasek administracyjny `.rs-appbar`.
 */
export async function waitForCustomerPageReady(page: Page): Promise<void> {
  await page.locator('main, body').first().waitFor({ state: 'visible', timeout: 20_000 });
  const hasClientMarker =
    (await page.locator('[data-sr-interactive], [data-sr-nav-interactive]').count()) > 0;
  if (hasClientMarker) {
    await page
      .locator('[data-sr-interactive="true"], [data-sr-nav-interactive="true"]')
      .first()
      .waitFor({ state: 'attached', timeout: 15_000 });
  }
  if ((await page.locator('[data-kombajn-ready]').count()) > 0) {
    try {
      await interactive(page, { timeout: 15_000 });
    } catch (err) {
      if (!(err instanceof KombajnReadyError && (err.code === 'no-marker' || err.code === 'disabled'))) {
        throw err;
      }
    }
  }
}

/**
 * Przełącza motyw ciemny/jasny w localStorage i przeładowuje stronę z pełną barierą gotowości (bez networkidle).
 */
export async function setDarkMode(page: Page, dark: boolean): Promise<void> {
  await page.evaluate((v) => localStorage.setItem('rs-theme-dark', v ? '1' : '0'), dark);
  await page.reload({ waitUntil: 'domcontentloaded', timeout: 30_000 });
  await waitForBlazorReady(page);
  if (dark) {
    await page.waitForFunction(
      () =>
        document.documentElement.classList.contains('mud-theme-dark') ||
        document.documentElement.getAttribute('data-theme') === 'dark' ||
        document.body.classList.contains('mud-theme-dark'),
      undefined,
      { timeout: 10_000 },
    );
  }
}
