import { test, expect, act, settle } from '../kombajn-fixture.mjs';
import { queryOracleJson } from '../helpers/kombajn-oracle';
import { e2eShotPath, signInAsDemo, waitForBlazorReady } from '../helpers/demo';

test.describe('rental-lifecycle', () => {
  test.setTimeout(60_000);

  test.beforeEach(async ({ page }) => {
    await signInAsDemo(page);
  });

  test('payments-page-loads', async ({ page }) => {
    await page.goto('/admin/payments', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);

    const kpiCards = page.locator('.rs-pay-kpi');
    await expect(kpiCards.first()).toBeVisible({ timeout: 15_000 });
    const kpiCount = await kpiCards.count();
    expect(kpiCount).toBeGreaterThanOrEqual(4);

    const paymentKpis = page.locator(
      '.rs-pay-kpi-pending, .rs-pay-kpi-overdue, .rs-pay-kpi-paid, .rs-pay-kpi-month',
    );
    await expect(paymentKpis.first()).toBeVisible({ timeout: 10_000 });

    const tableRows = page.locator('table tbody tr');
    await expect(tableRows.first()).toBeVisible({ timeout: 15_000 });
    const rowCount = await tableRows.count();
    expect(rowCount).toBeGreaterThan(0);

    await page.screenshot({ path: e2eShotPath('rental-lifecycle/payments-page.png'), fullPage: true });
  });

  test('rentals-page-shows-mark-paid', async ({ page }) => {
    await page.goto('/admin/rentals', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);

    const markPaidButton = page.getByRole('button', { name: 'Oznacz jako opłacone' });
    await expect(markPaidButton).toHaveCount(3);
    await expect(markPaidButton.first()).toBeVisible();
    await page.setViewportSize({ width: 320, height: 800 });
    await settle(page);
    await expect(markPaidButton).toHaveCount(3);
    await expect(markPaidButton.first()).toBeVisible();
    await markPaidButton.first().scrollIntoViewIfNeeded();
    await expect(markPaidButton.first()).toBeInViewport({ ratio: 1 });

    await page.screenshot({ path: e2eShotPath('rental-lifecycle/rentals-list.png'), fullPage: true });
  });

  test('mark-as-paid-flow', async ({ page }) => {
    await page.goto('/admin/rentals', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);

    const card = page.locator('[data-rental-id]').filter({
      has: page.getByRole('button', { name: 'Oznacz jako opłacone' }),
    }).first();
    const id = await card.getAttribute('data-rental-id');
    expect(id).toMatch(/^[a-f0-9-]{36}$/);
    const original = page.locator(`[data-rental-id="${id}"]`);
    const markPaidButton = original.getByRole('button', { name: 'Oznacz jako opłacone' });
    await expect(markPaidButton).toBeVisible();
    await act(page, () => markPaidButton.click());

    const dialog = page.locator('.mud-dialog').first();
    await expect(dialog).toBeVisible({ timeout: 10_000 });

    await expect(dialog.getByText('Gotówka', { exact: false }).first()).toBeVisible();
    await expect(dialog.getByText('Karta', { exact: false }).first()).toBeVisible();
    await expect(dialog.getByText(/Przelew/i).first()).toBeVisible();
    await expect(dialog.getByText('BLIK', { exact: false }).first()).toBeVisible();
    await expect(dialog.getByText(/Inna/i).first()).toBeVisible();

    await page.screenshot({ path: e2eShotPath('rental-lifecycle/mark-paid-dialog.png'), fullPage: true });

    const submitBtn = dialog.getByRole('button', { name: /Zatwierdź płatność/i });
    await expect(submitBtn).toBeVisible();
    await act(page, () => submitBtn.click());

    await expect(dialog).toBeHidden({ timeout: 15_000 });
    await settle(page);
    await expect(original.locator('.rs-status-chip.settled')).toHaveText('Opłacono');
    await expect(markPaidButton).toHaveCount(0);
    await expect(original.getByRole('link', { name: 'Wydaj sprzęt' })).toBeVisible();
    expect(await queryOracleJson(`
      SELECT "Status", "PaymentMethod", "PaidAmount" = "TotalAmount" AND "TotalAmount" > 0 AS "Paid",
             "PaidAtUtc" IS NOT NULL AS "HasPaymentTime" FROM "Rentals" WHERE "Id" = '${id}'`))
      .toEqual([{ Status: 2, PaymentMethod: 'Cash', Paid: true, HasPaymentTime: true }]);

    await page.screenshot({ path: e2eShotPath('rental-lifecycle/after-payment.png'), fullPage: true });
  });

  test('contract-section', async ({ page }) => {
    await page.goto('/admin/contracts', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);

    const header = page
      .getByRole('heading', { name: /Umowy/i })
      .or(page.getByText(/^Umowy$/))
      .first();
    await expect(header).toBeVisible({ timeout: 10_000 });

    await page.screenshot({ path: e2eShotPath('rental-lifecycle/contracts-page.png'), fullPage: true });
  });

  test('schedule-day-click', async ({ page }) => {
    await page.goto('/admin/schedule', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);

    await act(page, () => page.getByRole('button', { name: 'Miesiąc', exact: true }).click());
    const today = page.locator('button.rs-month-cell-today');
    const date = await today.getAttribute('data-day');
    expect(date).toMatch(/^\d{4}-\d{2}-\d{2}$/);
    const count = Number((await today.locator('.rs-month-cell-count').innerText()).split(' ')[0]);
    expect(count).toBeGreaterThan(0);
    const dateLabel = (await today.getAttribute('aria-label'))!.split(',')[0];
    await act(page, () => today.click());

    const dialog = page.locator('.mud-dialog').filter({ hasText: 'Zdarzenia i statusy dla wybranego dnia' });
    await expect(dialog).toBeVisible();
    await expect(dialog).toContainText(dateLabel);
    const tabs = dialog.getByRole('tab');
    await expect(tabs).toHaveCount(5);
    for (const label of ['Wynajmy', 'Wydania', 'Zwroty', 'Umowy', 'Płatności'])
      await expect(tabs.filter({ hasText: label })).toHaveCount(1);

    const entries = dialog.getByTestId('schedule-day-rows').locator('[data-booking]');
    await expect(entries).toHaveCount(count);
    await expect(dialog.getByRole('tabpanel')).toHaveCount(1);
    await expect(dialog.getByRole('tabpanel').getByTestId('schedule-day-rows')).toBeVisible();
    const ids = await entries.evaluateAll(nodes => nodes.map(n => n.getAttribute('data-booking')!));
    for (const id of ids) expect(id).toMatch(/^[a-f0-9-]{36}$/);

    const rows = await queryOracleJson<{ Id: string; Returns: boolean }>(`
      SELECT "Id", ("EndDateUtc" AT TIME ZONE 'Europe/Warsaw')::date = DATE '${date}' AS "Returns"
      FROM "Rentals"
      WHERE "TenantId" = (SELECT "TenantId" FROM "Rentals" WHERE "Id" = '${ids[0]}')
        AND "Status" <> 5 AND ("StartDateUtc" AT TIME ZONE 'Europe/Warsaw')::date <= DATE '${date}'
        AND ("EndDateUtc" AT TIME ZONE 'Europe/Warsaw')::date >= DATE '${date}'
      ORDER BY "StartDateUtc", "Id"`);
    expect(ids).toEqual(rows.map(row => row.Id));
    const dropoffs = rows.filter(row => row.Returns).map(row => row.Id).sort();
    expect(dropoffs.length).toBeGreaterThan(0);
    for (const label of ['Wydania', 'Umowy', 'Płatności', 'Wynajmy', 'Zwroty']) {
      const tab = tabs.filter({ hasText: label });
      await act(page, () => tab.click());
      await expect(tab).toHaveAttribute('aria-selected', 'true');
      const panelId = await tab.getAttribute('aria-controls');
      expect(panelId).toBeTruthy();
      const panel = dialog.getByRole('tabpanel');
      await expect(panel).toHaveAttribute('id', panelId!);
      await expect(panel.locator('.day-section')).toBeVisible();
    }
    await expect(entries).toHaveCount(dropoffs.length);
    expect(await entries.evaluateAll(nodes => nodes.map(n => n.getAttribute('data-booking')).sort())).toEqual(dropoffs);
    await page.screenshot({
      path: e2eShotPath('rental-lifecycle/day-detail-dialog.png'), fullPage: true,
      mask: [page.getByLabel('Adres kanału iCal (.ics)')],
    });
    const first = entries.first();
    const id = await first.getAttribute('data-booking');
    await first.getByRole('link').click();
    await waitForBlazorReady(page);
    await expect(page.locator('[data-rental-id]')).toHaveAttribute('data-rental-id', id!);
  });
});
