import type { BrowserContext, Page } from '@playwright/test';
import { test, expect, act, settle } from '../kombajn-fixture.mjs';
import { newTrackedContext, signInAsDemo, waitForBlazorReady } from '../helpers/demo';

async function readDemoIdentity(page: Page): Promise<string> {
  const title = page.locator('.rs-dash-hero h1');
  await expect(title).toHaveText(/^Demo Wypożyczalnia \[[A-F0-9]{8}\]$/);
  return (await title.innerText()).trim();
}

async function heapSize(page: Page) {
  return page.evaluate(() => (performance as Performance & {
    memory?: { usedJSHeapSize: number };
  }).memory?.usedJSHeapSize ?? null);
}

test.describe('stress-resilience', () => {
  test.setTimeout(120_000);

  test('concurrent-demo-signins: 5 równoległych contextów dostaje 5 różnych tenantów', async ({ browser }, testInfo) => {
    const contexts: BrowserContext[] = [];
    try {
      for (let i = 0; i < 5; i++)
        contexts.push(await newTrackedContext(browser, testInfo));

      const identities = await Promise.all(contexts.map(async context => {
        const page = await context.newPage();
        await signInAsDemo(page);
        return readDemoIdentity(page);
      }));
      expect(new Set(identities).size).toBe(5);
    } finally {
      await Promise.all(contexts.map(c => c.close()));
    }
  });

  test('rapid-navigation: 8 szybkich nawigacji bez crashów', async ({ page }) => {
    test.setTimeout(90_000);
    const pageErrors: Error[] = [];
    const critical: string[] = [];
    page.on('pageerror', e => pageErrors.push(e));
    page.on('console', message => {
      if (message.type() !== 'error') return;
      const text = message.text();
      // A deliberately interrupted request can be cancelled by the browser.
      if (text.trim() && !/net::ERR_ABORTED|WebSocket is closed before the connection is established/i.test(text))
        critical.push(text);
    });

    await signInAsDemo(page);
    const urls = [
      '/dashboard', '/admin/rentals', '/admin/customers', '/admin/products',
      '/admin/payments', '/admin/contracts', '/admin/equipment-handling', '/admin/schedule',
    ];
    for (const url of urls) {
      const response = await page.goto(url, { waitUntil: 'domcontentloaded', timeout: 15_000 });
      expect(response?.ok(), url).toBe(true);
    }
    await waitForBlazorReady(page);
    await expect(page).toHaveURL(/\/admin\/schedule$/);
    await expect(page.locator('.rs-appbar')).toBeVisible();
    expect(pageErrors).toHaveLength(0);
    expect(critical).toHaveLength(0);
  });

  test('dialog-open-close-20x: brak memory leak', async ({ page }, testInfo) => {
    await signInAsDemo(page);
    await page.goto('/admin/rentals', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);
    const before = await heapSize(page);
    const btn = page.getByRole('button', { name: /Oznacz jako opłacone/i }).first();
    const dialog = page.locator('.mud-dialog').first();
    for (let i = 0; i < 20; i++) {
      await act(page, () => btn.click());
      await expect(dialog).toBeVisible();
      await act(page, () => dialog.getByRole('button', { name: 'Anuluj' }).click());
      await expect(dialog).toBeHidden();
      await expect(page.locator('.mud-dialog:visible')).toHaveCount(0);
    }

    const after = await heapSize(page);
    expect(before).not.toBeNull();
    expect(after).not.toBeNull();
    const growthMB = (after! - before!) / (1024 * 1024);
    testInfo.annotations.push({ type: 'heap', description: growthMB.toFixed(2) + ' MiB' });
    expect(growthMB).toBeLessThan(100);
  });

  test('long-text-input: 5000 znaków w Notatki klienta', async ({ page }) => {
    test.setTimeout(90_000);
    await signInAsDemo(page);
    await page.goto('/admin/customers', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);
    const addBtn = page.getByRole('button', { name: /Dodaj klienta|Nowy klient/i }).first();
    await act(page, () => addBtn.click());
    const dialog = page.locator('.mud-dialog').first();
    const notes = dialog.getByLabel('Notatki');
    const customer = 'Test długiej notatki';
    await dialog.getByLabel(/Imię i nazwisko/).fill(customer);
    const longText = 'X'.repeat(5000);
    await act(page, () => notes.fill(longText));
    await expect(notes).toHaveValue(longText);
    const add = dialog.getByRole('button', { name: 'Dodaj', exact: true });
    await act(page, () => add.click());
    await expect(dialog).toBeVisible();
    await expect(dialog).toContainText('Notatki mogą mieć maksymalnie 1024 znaki.');
    await expect(notes).toHaveValue(longText);
    await act(page, () => notes.fill('Sprzęt oddany w terminie.'));
    await act(page, () => add.click());
    await expect(dialog).toBeHidden();
    await expect(page.locator('.customer-card').filter({ hasText: customer })).toHaveCount(1);
    await expect(page.locator('.rs-appbar')).toBeVisible();
  });

  test('browser-back-forward: state OK po back/forward', async ({ page }) => {
    test.setTimeout(60_000);
    const errors: Error[] = [];
    page.on('pageerror', e => errors.push(e));
    await signInAsDemo(page);
    const shop = await readDemoIdentity(page);
    await page.goto('/admin/rentals', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);
    await expect(page).toHaveURL(/\/admin\/rentals$/);
    await page.goBack({ waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);
    await expect(page).toHaveURL(/\/dashboard$/);
    expect(await readDemoIdentity(page)).toBe(shop);
    await expect(page.locator('.rs-appbar')).toBeVisible();
    await page.goForward({ waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);
    await expect(page).toHaveURL(/\/admin\/rentals$/);
    await expect(page.locator('.rs-appbar')).toBeVisible();
    await expect(page.locator('[data-rental-id]')).toHaveCount(20);
    expect(errors).toHaveLength(0);
  });

  test('signalr-disconnect-reconnect: offline 5s → online, circuit przepina się', async ({ page, context }) => {
    await signInAsDemo(page);
    const before = await readDemoIdentity(page);
    await expect(page.locator('.rs-appbar')).toBeVisible();

    // Five seconds is the outage under test. Measure it while offline, then
    // verify a server event on the original page before navigating.
    await page.evaluate(() => {
      window.addEventListener('offline', () => performance.mark('lost-connection'), { once: true });
    });
    try {
      await context.setOffline(true);
      await page.waitForFunction(() => {
        const mark = performance.getEntriesByName('lost-connection')[0];
        return !navigator.onLine && !!mark && performance.now() - mark.startTime >= 5000;
      }, undefined, { timeout: 15_000 });
    } finally {
      await context.setOffline(false);
    }
    await page.waitForFunction(() => navigator.onLine);
    await expect(page.locator('#components-reconnect-modal')).toBeHidden({ timeout: 30_000 });
    await settle(page);
    await act(page, () => page.getByRole('button', { name: 'Odśwież pulpit' }).click());
    expect(await readDemoIdentity(page)).toBe(before);
    await page.getByRole('link', { name: 'Nowy wynajem' }).click();
    await expect(page.locator('.mud-dialog').filter({ hasText: 'Nowy wynajem' })).toBeVisible();
    await expect(page.locator('.rs-appbar')).toBeVisible();
  });

  test('tab-switch-persistence: dwie zakładki w tym samym contextcie widzą ten sam tenant', async ({ browser }, testInfo) => {
    test.setTimeout(90_000);
    const ctx = await newTrackedContext(browser, testInfo);
    try {
      const pageA = await ctx.newPage();
      await signInAsDemo(pageA);
      const identA = await readDemoIdentity(pageA);
      const pageB = await ctx.newPage();
      await pageB.goto('/dashboard', { waitUntil: 'domcontentloaded' });
      await waitForBlazorReady(pageB);
      await expect(pageB).toHaveURL(/\/dashboard$/);
      expect(await readDemoIdentity(pageB)).toEqual(identA);
      await expect(pageA.locator('.rs-demo-chip').first()).toBeVisible();
      await expect(pageB.locator('.rs-demo-chip').first()).toBeVisible();
    } finally {
      await ctx.close();
    }
  });
});
