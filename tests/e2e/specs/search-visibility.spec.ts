import AxeBuilder from '@axe-core/playwright';
import { test, expect, act, settle } from '../kombajn-fixture.mjs';
import { e2eShotPath, newTrackedContext, waitForBlazorReady, waitForCustomerPageReady } from '../helpers/demo';
import { queryOracleScalar } from '../helpers/kombajn-oracle';

test.describe('Widoczność wypożyczalni', () => {
  test('właściciel ustawia godziny i widoczność, a klient trafia z linku na stronę sklepu', async ({ page, browser }, testInfo) => {
    test.setTimeout(120_000);
    const suffix = Math.random().toString(36).slice(2, 8).toUpperCase();
    const shop = `Fala ${suffix}`;
    const wax = `Wosk letni ${suffix}`;

    await page.goto('/Account/RegisterOwner', { waitUntil: 'domcontentloaded' });
    await page.locator('#tenant-name').fill(shop);
    await page.locator('#email').fill(`owner.seo.${suffix.toLowerCase()}@example.test`);
    await page.locator('#password').fill('BezpieczneHasloOwnera19!');
    await page.locator('#confirm-password').fill('BezpieczneHasloOwnera19!');
    await page.locator('#phone').fill('+48 18 201 99 77');
    await page.locator('button.auth-submit').click();
    await page.waitForURL(/\/dashboard/, { timeout: 30_000 });

    // Godziny zapisane drugi raz zastępują pierwsze.
    await page.goto('/admin/business-hours', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);
    for (const preset of ['Lato (8-20)', 'Zima (9-17)']) {
      await act(page, () => page.getByRole('button', { name: preset }).click());
      await act(page, () => page.getByRole('button', { name: 'Zapisz harmonogram' }).click());
    }
    const hours =
      `SELECT count(*) || '/' || count(*) FILTER (WHERE d."OpenFrom" = '09:00' AND d."OpenTo" = '17:00') FROM "BusinessHoursDays" d ` +
      `JOIN "BusinessHoursSchedules" s ON s."Id" = d."ScheduleId" JOIN "Tenants" t ON t."Id" = s."TenantId" WHERE t."Name" = '${shop}'`;
    await expect.poll(() => queryOracleScalar(hours), { timeout: 10_000 }).toMatch(/^7\/[67]$/);

    await page.goto('/admin/goods', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);
    await act(page, () => page.getByTestId('goods-add').click());
    const dialog = page.locator('.mud-dialog');
    await dialog.getByLabel('Nazwa').fill(wax);
    await dialog.getByLabel('Cena brutto').fill('15.50');
    await dialog.getByLabel('Sztuk na stanie').fill('2');
    await dialog.getByLabel('Sztuk na stanie').press('Tab');
    await settle(page);
    await act(page, () => dialog.getByTestId('goods-save').click());
    await expect(dialog).toBeHidden({ timeout: 10_000 });
    await expect(page.getByTestId('goods-card')).toContainText('15,50');

    await page.goto('/admin/visibility', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);
    await expect(page.getByTestId('visibility-score')).toBeVisible({ timeout: 15_000 });
    await expect(page.getByTestId('visibility-preview')).toContainText(shop);
    await act(page, () => page.getByTestId('visibility-switch').click());
    await expect
      .poll(() => queryOracleScalar(`SELECT "SearchVisible" FROM "Tenants" WHERE "Name" = '${shop}'`), { timeout: 10_000 })
      .toMatch(/^t/);
    const address = new URL((await page.getByTestId('visibility-url').innerText()).trim()).pathname;
    await page.screenshot({ path: e2eShotPath('visibility/panel.png'), fullPage: true });

    // Od tej chwili ofertę zna też asystent AI podłączony do publicznego serwera MCP.
    const answer = await page.request.post('/mcp', {
      headers: { Accept: 'application/json, text/event-stream' },
      data: { jsonrpc: '2.0', id: 1, method: 'tools/call', params: { name: 'find_goods', arguments: { query: `wosk ${suffix}` } } },
    });
    expect(answer.status()).toBe(200);
    expect(await answer.text()).toContain(wax);

    const customer = await newTrackedContext(browser, testInfo, { viewport: { width: 390, height: 844 } });
    try {
      const visitor = await customer.newPage();
      const opened = await visitor.goto(address, { waitUntil: 'domcontentloaded' });
      expect(opened!.status()).toBe(200);
      await expect(visitor.getByRole('heading', { level: 1 })).toContainText(shop);
      await expect(visitor.locator('main')).toContainText('09:00–17:00');
      await expect(visitor.locator('meta[name="description"]')).toHaveCount(1);
      await expect(visitor.locator('meta[name="robots"]')).not.toHaveAttribute('content', /noindex/);
      const facts = JSON.parse((await visitor.locator('script[type="application/ld+json"]').first().textContent())!);
      expect(JSON.stringify(facts)).toContain(shop);
      expect(await visitor.evaluate(() => document.documentElement.scrollWidth - innerWidth)).toBeLessThanOrEqual(0);
      const scan = await new AxeBuilder({ page: visitor }).withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa']).analyze();
      expect(scan.violations.filter((v) => v.impact === 'critical' || v.impact === 'serious')).toEqual([]);
      await visitor.screenshot({ path: e2eShotPath('visibility/shop-phone.png'), fullPage: true });

      await visitor.getByRole('link', { name: wax }).click();
      await visitor.waitForURL(/\/goods\/[0-9a-f-]{36}/, { timeout: 15_000 });
      await waitForCustomerPageReady(visitor);
      await expect(visitor.getByRole('heading', { level: 1 })).toHaveText(wax);
      await expect(visitor.getByTestId('goods-details')).toContainText('15,50');
      await visitor.getByTestId('goods-details-add').click();
      await visitor.getByRole('link', { name: 'Przejdź do koszyka' }).click();
      await visitor.waitForURL(/\/cart/, { timeout: 15_000 });
      await expect(visitor.getByTestId('cart-goods-pay')).toBeVisible({ timeout: 15_000 });
    } finally {
      await customer.close();
    }
  });

  test('zły adres pokazuje stronę z drogą powrotną', async ({ page }) => {
    const missing = await page.goto('/nie-ma-takiej-strony', { waitUntil: 'domcontentloaded' });
    expect(missing!.status()).toBe(404);
    await expect(page.getByText('Strona nie znaleziona')).toBeVisible();
    await expect(page.getByRole('main').getByRole('link', { name: 'Do kupienia' })).toBeVisible();
    await page.screenshot({ path: e2eShotPath('visibility/not-found.png'), fullPage: true });
  });
});
