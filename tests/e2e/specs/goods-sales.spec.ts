import { test, expect, act, settle } from '../kombajn-fixture.mjs';
import { e2eShotPath, newTrackedContext, signInAsDemo, waitForBlazorReady, waitForCustomerPageReady } from '../helpers/demo';
import { queryOracleScalar } from '../helpers/kombajn-oracle';

test.describe('Sprzedaż towarów', () => {
  test('sprzedaż przy ladzie zdejmuje sztuki, a zamówienie trafia na listę', async ({ page }) => {
    test.setTimeout(60_000);
    await signInAsDemo(page);

    await page.goto('/admin/goods', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);
    const wax = page.getByTestId('goods-card').filter({ hasText: 'Wosk uniwersalny 180 g' });
    await expect(wax).toContainText('Na stanie: 14 szt.', { timeout: 15_000 });
    await expect(page.getByTestId('goods-card').filter({ hasText: 'Rękawice narciarskie' })).toContainText('Ukryty');

    await page.goto('/admin/sales', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);
    await expect(page.getByTestId('sales-empty')).toBeVisible({ timeout: 15_000 });
    await act(page, () => page.getByTestId('sales-counter').click());
    const dialog = page.locator('.mud-dialog');
    await dialog.getByLabel('Dodaj towar').fill('uniwersalny');
    await page.locator('.mud-popover-open .mud-list-item').filter({ hasText: 'Wosk uniwersalny' }).click();
    await expect(dialog.getByTestId('counter-line')).toHaveCount(1);
    const quantity = dialog.getByTestId('counter-line').getByLabel('Sztuk');
    await quantity.fill('2');
    await quantity.press('Tab');
    await expect(dialog.getByTestId('counter-total')).toContainText('118,00');
    await act(page, () => dialog.getByTestId('counter-sell').click());
    await expect(dialog).toBeHidden({ timeout: 10_000 });

    const row = page.getByTestId('sales-row').first();
    await expect(row).toContainText('Wosk uniwersalny 180 g × 2', { timeout: 10_000 });
    const number = (await row.innerText()).match(/TW-\d{8}-[0-9A-F]{8}/)![0];
    expect(
      await queryOracleScalar(
        `SELECT p."StockQuantity" || '/' || o."TotalAmount" FROM "SaleOrders" o JOIN "SaleOrderLines" l ON l."SaleOrderId" = o."Id" ` +
          `JOIN "SaleProducts" p ON p."Id" = l."SaleProductId" WHERE o."Number" = '${number}'`,
      ),
    ).toBe('12/118.00');
    await page.screenshot({ path: e2eShotPath('goods/counter-sale.png'), fullPage: true });
  });

  test('wypożyczalnia wystawia wosk, a klient zamawia go z wysyłką bez wynajmu', async ({ page, browser }, testInfo) => {
    test.setTimeout(120_000);
    const suffix = Math.random().toString(36).slice(2, 8).toUpperCase();
    const shop = `Woskownia ${suffix}`;
    const wax = `Wosk zimowy ${suffix}`;

    await page.goto('/Account/RegisterOwner', { waitUntil: 'domcontentloaded' });
    await page.locator('#tenant-name').fill(shop);
    await page.locator('#email').fill(`owner.goods.${suffix.toLowerCase()}@example.test`);
    await page.locator('#password').fill('BezpieczneHasloOwnera19!');
    await page.locator('#confirm-password').fill('BezpieczneHasloOwnera19!');
    await page.locator('#phone').fill('+48 18 201 99 77');
    await page.locator('button.auth-submit').click();
    await page.waitForURL(/\/dashboard/, { timeout: 30_000 });

    await page.goto('/admin/goods', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);
    await expect(page.getByTestId('goods-empty')).toBeVisible({ timeout: 15_000 });
    await act(page, () => page.getByTestId('goods-shipping-switch').click());
    await page.getByLabel('Cena wysyłki zamówienia').fill('15,00');
    await page.getByLabel('Cena wysyłki zamówienia').press('Tab');
    await act(page, () => page.getByTestId('goods-shipping-save').click());
    await expect(page.getByText('Klient może wybrać wysyłkę za 15,00')).toBeVisible();

    await act(page, () => page.getByTestId('goods-add').click());
    const dialog = page.locator('.mud-dialog');
    await dialog.getByLabel('Nazwa').fill(wax);
    await dialog.getByLabel('Cena brutto').fill('45,00');
    await dialog.getByLabel('Sztuk na stanie').fill('3');
    await dialog.getByLabel('Sztuk na stanie').press('Tab');
    await settle(page);
    await act(page, () => dialog.getByTestId('goods-save').click());
    await expect(dialog).toBeHidden({ timeout: 10_000 });
    await expect(page.getByTestId('goods-card')).toContainText(wax);

    const customer = await newTrackedContext(browser, testInfo, { viewport: { width: 390, height: 844 } });
    try {
      const shopPage = await customer.newPage();
      await shopPage.goto('/goods', { waitUntil: 'domcontentloaded' });
      await waitForCustomerPageReady(shopPage);
      const card = shopPage.getByTestId('goods-card').filter({ hasText: wax });
      await expect(card).toContainText('zostało 3 szt.', { timeout: 30_000 });
      await card.getByTestId('goods-add-to-cart').click();
      await expect(card.getByTestId('goods-in-cart')).toHaveText('W koszyku: 1 szt.');

      await card.getByTestId('goods-in-cart').click();
      await shopPage.waitForURL(/\/cart/, { timeout: 15_000 });
      await shopPage.getByTestId('cart-goods-pay').click();
      await shopPage.waitForURL(/\/checkout\/goods/, { timeout: 15_000 });
      await expect(shopPage.getByTestId('goods-total')).toContainText('45,00', { timeout: 30_000 });
      await shopPage.getByTestId('goods-shipping').click();
      await expect(shopPage.getByTestId('goods-total')).toContainText('60,00');

      // Bez adresu i danych kupującego płatność się nie zacznie.
      await shopPage.getByTestId('goods-pay').click();
      await expect(shopPage.getByTestId('goods-problem')).toBeVisible();
      expect(await shopPage.evaluate(() => document.documentElement.scrollWidth - innerWidth)).toBeLessThanOrEqual(0);
      await shopPage.screenshot({ path: e2eShotPath('goods/customer-checkout.png'), fullPage: true });
    } finally {
      await customer.close();
    }
  });
});
