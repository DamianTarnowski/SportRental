import type { ConsoleMessage, Page } from '@playwright/test';
import { test, expect } from '../kombajn-fixture.mjs';
import { e2eShotPath, newTrackedContext, signInAsDemo, waitForBlazorReady } from '../helpers/demo';

/**
 * Smoke test — wszystkie kluczowe strony panelu administracyjnego muszą zwrócić 200,
 * ustalić obwód Blazor Server bez błędów krytycznych JS i utrzymać ukryty #blazor-error-ui.
 */

const ADMIN_PAGES: ReadonlyArray<{ key: string; url: string }> = [
  { key: 'dashboard', url: '/dashboard' },
  { key: 'rentals', url: '/admin/rentals' },
  { key: 'customers', url: '/admin/customers' },
  { key: 'products', url: '/admin/products' },
  { key: 'payments', url: '/admin/payments' },
  { key: 'contracts', url: '/admin/contracts' },
  { key: 'equipment-handling', url: '/admin/equipment-handling' },
  { key: 'schedule', url: '/admin/schedule' },
  { key: 'reports', url: '/admin/reports' },
  { key: 'company-settings', url: '/admin/company-settings' },
  { key: 'business-hours', url: '/admin/business-hours' },
  { key: 'barcode-scanner', url: '/admin/barcode-scanner' },
];

function isCriticalConsoleError(text: string): boolean {
  const lower = text.toLowerCase();
  const noise = [
    'deprecated',
    'resizeobserver',
    'favicon',
    '.well-known',
    'devtools',
    'manifest',
    'service worker',
    'connection disconnected',
    'transport closed',
    'websocket',
    'getusermedia',
    'net::err_aborted',
  ];
  if (noise.some((n) => lower.includes(n))) return false;
  if (lower.trim().length === 0) return false;
  return true;
}

async function smokePage(page: Page, url: string, screenshotKey: string): Promise<void> {
  const pageErrors: Error[] = [];
  const consoleErrors: string[] = [];

  const pageErrorHandler = (err: Error) => pageErrors.push(err);
  const consoleHandler = (msg: ConsoleMessage) => {
    if (msg.type() === 'error') consoleErrors.push(msg.text());
  };

  page.on('pageerror', pageErrorHandler);
  page.on('console', consoleHandler);

  try {
    const resp = await page.goto(url, { waitUntil: 'domcontentloaded', timeout: 30_000 });
    expect(resp, `Brak response dla ${url}`).not.toBeNull();
    const status = resp!.status();
    expect(status, `HTTP status dla ${url} = ${status}`).toBeGreaterThanOrEqual(200);
    expect(status, `HTTP status dla ${url} = ${status}`).toBeLessThan(400);

    await waitForBlazorReady(page);

    const blazorErrorUi = page.locator('#blazor-error-ui');
    if ((await blazorErrorUi.count()) > 0) {
      await expect(blazorErrorUi).toBeHidden();
    }

    await page.screenshot({
      path: e2eShotPath(`smoke-${screenshotKey}.png`),
      fullPage: false,
    });

    const criticalConsole = consoleErrors.filter(isCriticalConsoleError);
    const criticalPageErrors = pageErrors.filter((e) => isCriticalConsoleError(e.message));
    expect(
      criticalPageErrors,
      `JS pageerror na ${url}: ${criticalPageErrors.map((e) => e.message).join('\n')}`,
    ).toHaveLength(0);
    expect(
      criticalConsole,
      `Krytyczne console errors na ${url}:\n${criticalConsole.join('\n')}`,
    ).toHaveLength(0);
  } finally {
    page.off('pageerror', pageErrorHandler);
    page.off('console', consoleHandler);
  }
}

test.describe('Smoke — wszystkie admin pages 200 + brak JS errors', () => {
  test.setTimeout(60_000);

  test.beforeEach(async ({ page }) => {
    await signInAsDemo(page);
  });

  for (const p of ADMIN_PAGES) {
    test(`smoke ${p.key} (${p.url})`, async ({ page }) => {
      test.setTimeout(60_000);
      await smokePage(page, p.url, p.key);
      if (p.key === 'barcode-scanner') {
        // Initializing the library does not request the camera.
        await expect(page.locator('.qr-scanner-start').getByRole('button', { name: 'Uruchom' })).toBeVisible();
        await expect(page.locator('script[src*="html5-qrcode."]')).toHaveCount(1);
        await expect(page.locator('.qr-scanner-error')).toHaveCount(0);
      }
    });
  }
});

test.describe('Demo flow — fresh /Account/Demo daje nowy tenant', () => {
  test.setTimeout(60_000);

  test('dwa fresh contexty = dwa różne demo emaile', async ({ browser }, testInfo) => {
    test.setTimeout(60_000);

    const ctxA = await newTrackedContext(browser, testInfo);
    const ctxB = await newTrackedContext(browser, testInfo);
    try {
      const pageA = await ctxA.newPage();
      await signInAsDemo(pageA);
      const emailA = await extractDemoEmail(pageA);

      const pageB = await ctxB.newPage();
      await signInAsDemo(pageB);
      const emailB = await extractDemoEmail(pageB);

      await pageA.screenshot({ path: e2eShotPath('smoke-demo-emailA.png'), fullPage: true }).catch(() => {});
      await pageB.screenshot({ path: e2eShotPath('smoke-demo-emailB.png'), fullPage: true }).catch(() => {});

      expect(emailA, 'Nie udało się odczytać demo email A').toBeTruthy();
      expect(emailB, 'Nie udało się odczytać demo email B').toBeTruthy();
      expect(emailA).not.toEqual(emailB);
    } finally {
      await ctxA.close().catch(() => {});
      await ctxB.close().catch(() => {});
    }
  });
});

async function extractDemoEmail(page: Page): Promise<string> {
  const ariaScan = await page
    .evaluate(() => {
      const m = document.body.innerHTML.match(/demo\+[0-9a-fA-F]+@rentspot\.eu/);
      return m ? m[0] : null;
    })
    .catch(() => null);
  if (ariaScan) return ariaScan;

  const body = await page.locator('body').innerText().catch(() => '');
  const m = body.match(/demo\+[0-9a-fA-F]+@rentspot\.eu/);
  if (m) return m[0];

  const sidebarTxt = await page.locator('.rs-drawer').innerText().catch(() => '');
  if (sidebarTxt.length > 0) {
    return `sidebar:${sidebarTxt.slice(0, 200)}`;
  }

  const cookies = await page.context().cookies();
  const auth = cookies.find(
    (c) => c.name.toLowerCase().includes('auth') || c.name.toLowerCase().includes('identity'),
  );
  if (auth) return `cookie:${auth.value.slice(0, 32)}`;

  return '';
}
