import { test, expect, act } from '../kombajn-fixture.mjs';
import * as fs from 'fs';
import * as path from 'path';
import { newTrackedContext, signInAsDemo, waitForBlazorReady } from '../helpers/demo';

/**
 * Performance suite — Web Vitals (FCP/LCP), TTI, Blazor boot, bundle size, cache warm-up,
 * concurrent loads. Wszystkie asercje są SOFT (expect.soft) — testy są informacyjne i
 * faillują tylko gdy regression >2x baseline (czyli sztywne limity poniżej, np. FCP 3s
 * przy baseline ~1.5s).
 *
 * Wszystkie pomiary lecą do test-results/perf-metrics.json (append po każdym teście).
 */

const METRICS_FILE = path.join(process.env.E2E_OUTPUT ?? 'test-results', 'perf-metrics.json');

function recordMetric(name: string, data: Record<string, unknown>): void {
  try {
    const dir = path.dirname(METRICS_FILE);
    if (!fs.existsSync(dir)) fs.mkdirSync(dir, { recursive: true });
    let existing: Record<string, unknown>[] = [];
    if (fs.existsSync(METRICS_FILE)) {
      try {
        existing = JSON.parse(fs.readFileSync(METRICS_FILE, 'utf-8')) as Record<string, unknown>[];
        if (!Array.isArray(existing)) existing = [];
      } catch {
        existing = [];
      }
    }
    existing.push({ name, timestamp: new Date().toISOString(), ...data });
    fs.writeFileSync(METRICS_FILE, JSON.stringify(existing, null, 2));
  } catch (e) {
    console.warn('[perf] failed to record metric', e);
  }
}

type Page = import('@playwright/test').Page;

async function measureWebVital(page: Page, type: 'FCP' | 'LCP', timeoutMs = 10_000): Promise<number | null> {
  await page.waitForLoadState('load');
  await page.evaluate(async () => {
    await document.fonts.ready;
    await new Promise<void>(resolve => requestAnimationFrame(() => requestAnimationFrame(() => resolve())));
  });

  return page.evaluate(({ type, timeoutMs }) => new Promise<number | null>(resolve => {
    const category = type === 'FCP' ? 'paint' : 'largest-contentful-paint';
    if (!PerformanceObserver.supportedEntryTypes.includes(category)) {
      resolve(null);
      return;
    }
    const observer = new PerformanceObserver(list => {
      const entries = list.getEntries();
      const entry = type === 'FCP'
        ? entries.find(e => e.name === 'first-contentful-paint')
        : entries.at(-1);
      if (!entry) return;
      clearTimeout(deadline);
      observer.disconnect();
      resolve(entry.startTime);
    });
    const deadline = window.setTimeout(() => {
      observer.disconnect();
      resolve(null);
    }, timeoutMs);
    observer.observe({ type: category, buffered: true });
  }), { type, timeoutMs });
}

async function timedPaymentNavigation(page: Page) {
  const started = Date.now();
  await page.goto('/admin/payments', { waitUntil: 'domcontentloaded' });
  await waitForBlazorReady(page);
  await expect(page.locator('.rs-pay-kpi')).toHaveCount(4);
  await expect(page.locator('a.rs-pay-link').first()).toBeVisible();
  return Date.now() - started;
}

test.describe('Performance — Web Vitals + bundle + boot', () => {
  test.setTimeout(60_000);

  test('dashboard-fcp-under-3s', async ({ page }) => {
    await signInAsDemo(page);
    // Cold-ish — drugi goto z czystym page contextem
    const t0 = Date.now();
    await page.goto('/dashboard', { waitUntil: 'domcontentloaded' });
    const navMs = Date.now() - t0;
    await waitForBlazorReady(page);

    const fcp = await measureWebVital(page, 'FCP', 8000);
    console.log(`[perf] dashboard FCP=${fcp?.toFixed(0)}ms navTime=${navMs}ms`);
    recordMetric('dashboard-fcp', { fcpMs: fcp, navMs });

    expect.soft(fcp, 'FCP should be measured').not.toBeNull();
    if (fcp !== null) {
      expect.soft(fcp, `FCP should be <= 3000ms (got ${fcp.toFixed(0)})`).toBeLessThanOrEqual(3000);
    }
  });

  test('dashboard-lcp-under-5s', async ({ page }) => {
    await signInAsDemo(page);
    await page.goto('/dashboard', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);
    await expect(page.locator('.rs-kpi-card').first()).toBeVisible();

    const lcp = await measureWebVital(page, 'LCP', 8000);
    console.log(`[perf] dashboard LCP=${lcp?.toFixed(0)}ms`);
    recordMetric('dashboard-lcp', { lcpMs: lcp });

    expect.soft(lcp, 'LCP should be measured').not.toBeNull();
    if (lcp !== null) {
      expect.soft(lcp, `LCP should be <= 5000ms (got ${lcp.toFixed(0)})`).toBeLessThanOrEqual(5000);
    }
  });

  test('rentals-page-tti-under-7s', async ({ page }) => {
    await signInAsDemo(page);

    const tStart = Date.now();
    await page.goto('/admin/rentals', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);
    // Measure a real first interaction with the server-rendered form.
    await act(page, () => page.getByRole('button', { name: 'Nowy wynajem' }).click());
    await expect(page.locator('.mud-dialog').getByLabel('Wybierz klienta')).toBeVisible();
    const ttiMs = Date.now() - tStart;

    console.log(`[perf] rentals TTI≈${ttiMs}ms`);
    recordMetric('rentals-tti', { ttiMs });

    expect.soft(ttiMs, `Rentals TTI should be <= 7000ms (got ${ttiMs})`).toBeLessThanOrEqual(7000);
  });

  test('signalr-boot-under-4s', async ({ page }) => {
    await signInAsDemo(page);
    // Świeży nawigacyjny goto żeby zmierzyć boot circuit od początku
    const tStart = Date.now();
    await page.goto('/dashboard', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);
    await expect(page.locator('.rs-appbar')).toBeVisible();
    await expect(page.locator('.rs-drawer')).toBeInViewport();
    const bootMs = Date.now() - tStart;

    console.log(`[perf] Blazor circuit boot≈${bootMs}ms`);
    recordMetric('signalr-boot', { bootMs });

    expect.soft(bootMs, `Blazor boot should be <= 4000ms (got ${bootMs})`).toBeLessThanOrEqual(4000);
  });

  test('bundle-size-check', async ({ page, baseURL }) => {
    // Trzeba mieć auth context dla statyki? Nie, /_framework/blazor.web.js jest publiczne.
    // Ale wygodniej przez page.request — używa konfiguracji projektu (baseURL).
    const resp = await page.request.get('/_framework/blazor.web.js');
    expect.soft(resp.ok(), 'blazor.web.js should be 200').toBeTruthy();
    const body = await resp.body();
    const sizeBytes = body.length;
    const sizeKb = sizeBytes / 1024;
    const contentEncoding = resp.headers()['content-encoding'] ?? 'identity';

    console.log(`[perf] blazor.web.js size=${sizeKb.toFixed(1)}KB encoding=${contentEncoding} baseURL=${baseURL}`);
    recordMetric('bundle-size', { sizeBytes, sizeKb, contentEncoding });

    // The limit applies to the decoded framework script, independently of transport compression.
    expect.soft(sizeKb, `blazor.web.js should be < 300KB (got ${sizeKb.toFixed(1)})`).toBeLessThan(300);
  });

  test('cold-vs-warm-comparison', async ({ page }) => {
    await signInAsDemo(page);

    const coldMs = await timedPaymentNavigation(page);
    await page.goto('/dashboard', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);
    const warmMs = await timedPaymentNavigation(page);

    const ratio = warmMs > 0 ? coldMs / warmMs : 1;
    console.log(`[perf] cold=${coldMs}ms warm=${warmMs}ms ratio=${ratio.toFixed(2)}x`);
    recordMetric('cold-vs-warm', { coldMs, warmMs, ratio });

    expect.soft(warmMs, `Warm goto should not be >2x slower than cold (cold=${coldMs}, warm=${warmMs})`)
      .toBeLessThanOrEqual(coldMs * 2);
  });

  test('concurrent-pages-load', async ({ browser }, testInfo) => {
    test.setTimeout(120_000);
    const context = await newTrackedContext(browser, testInfo);
    const pages: import('@playwright/test').Page[] = [];
    try {
      // 5 stron w jednym kontekście (dzielą session/cookie po signinie)
      const signinPage = await context.newPage();
      await signInAsDemo(signinPage);
      await signinPage.close();

      const urls = [
        '/dashboard',
        '/admin/rentals',
        '/admin/customers',
        '/admin/products',
        '/admin/payments',
      ];

      const t0 = Date.now();
      const results = await Promise.all(urls.map(async (url) => {
        const p = await context.newPage();
        pages.push(p);
        const tp = Date.now();
        try {
          const response = await p.goto(url, { waitUntil: 'domcontentloaded', timeout: 45_000 });
          expect(response?.ok(), url).toBe(true);
          await waitForBlazorReady(p);
          await expect(p.locator('.rs-appbar')).toBeVisible();
        } catch (e) {
          return { url, ms: Date.now() - tp, ok: false, err: String(e) };
        }
        return { url, ms: Date.now() - tp, ok: true };
      }));
      const wallclockMs = Date.now() - t0;

      console.log(`[perf] concurrent 5 pages wallclock=${wallclockMs}ms`);
      results.forEach((r) => console.log(`[perf]   ${r.url} → ${r.ms}ms ${r.ok ? 'OK' : 'FAIL'}`));
      recordMetric('concurrent-pages', { wallclockMs, results });

      const allOk = results.every((r) => r.ok);
      expect.soft(allOk, 'All 5 concurrent pages should load OK').toBeTruthy();
      // Wallclock < 30s (5 stron równolegle, każda ma circuit boot ~2-4s)
      expect.soft(wallclockMs, `Concurrent wallclock should be <= 30000ms (got ${wallclockMs})`)
        .toBeLessThanOrEqual(30_000);
    } finally {
      for (const p of pages) {
        try { await p.close(); } catch { /* ignore */ }
      }
      await context.close();
    }
  });
});
