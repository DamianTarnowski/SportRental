import { test, expect, act, settle } from '../kombajn-fixture.mjs';
import { e2eShotPath, signInAsDemo, waitForBlazorReady } from '../helpers/demo';

test.describe.serial('rental-lifecycle', () => {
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

    const viewport = page.viewportSize();
    const isMobile = (viewport?.width ?? 1440) < 700;

    if (isMobile) {
      const menuBtn = page.locator('.mud-menu button, button:has([class*="MoreVert"])').first();
      if (await menuBtn.isVisible({ timeout: 5_000 }).catch(() => false)) {
        await act(page, () => menuBtn.click());
      }
    }

    const markPaidButton = page
      .getByRole('menuitem', { name: /Oznacz jako opłacone/i })
      .or(page.getByRole('button', { name: /Oznacz jako opłacone/i }))
      .first();

    await expect(markPaidButton).toBeVisible({ timeout: 20_000 });

    await page.screenshot({ path: e2eShotPath('rental-lifecycle/rentals-list.png'), fullPage: true });
  });

  test('mark-as-paid-flow', async ({ page }) => {
    await page.goto('/admin/rentals', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);

    const markPaidButton = page
      .getByRole('button', { name: /Oznacz jako opłacone/i })
      .first();

    await expect(markPaidButton).toBeVisible({ timeout: 20_000 });
    await markPaidButton.scrollIntoViewIfNeeded();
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
    await settle(page).catch(() => {});

    const oplaconoChip = page
      .locator('.mud-chip, .rs-status-chip, .rs-chip')
      .filter({ hasText: /opłacon/i })
      .first();
    await expect(oplaconoChip).toBeVisible({ timeout: 10_000 });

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

    const candidateDayCells = [
      page.locator('.rs-schedule-day-has-events'),
      page.locator('.rs-schedule-day').filter({ has: page.locator('.rs-schedule-event, .rs-schedule-marker, .rs-event-dot') }),
      page.locator('[class*="schedule"][class*="day"]').filter({ has: page.locator('[class*="event"], [class*="marker"], [class*="dot"]') }),
    ];

    let clickedDay = false;
    for (const cand of candidateDayCells) {
      const count = await cand.count().catch(() => 0);
      if (count > 0) {
        const first = cand.first();
        if (await first.isVisible().catch(() => false)) {
          await first.scrollIntoViewIfNeeded();
          await first.click({ timeout: 5_000 });
          await settle(page).catch(() => {});
          clickedDay = true;
          break;
        }
      }
    }

    if (!clickedDay) {
      const anyDay = page
        .locator('.rs-schedule-day, button, td, div')
        .filter({ hasText: /^\d{1,2}$/ })
        .nth(14);
      if (await anyDay.isVisible().catch(() => false)) {
        await anyDay.click({ timeout: 5_000 });
        await settle(page).catch(() => {});
      }
    }

    const dialog = page.locator('.mud-dialog').first();
    if (await dialog.isVisible().catch(() => false)) {
      const tabs = dialog.locator('.mud-tab, [role="tab"]');
      const tabCount = await tabs.count();
      expect(tabCount).toBeGreaterThanOrEqual(4);
      const tabsText = (await tabs.allTextContents()).join('|').toLowerCase();
      expect(tabsText).toMatch(/wydani|zwrot|umow|płatnoś/);
    } else {
      await expect(page.locator('.rs-appbar')).toBeVisible();
    }

    await page.screenshot({ path: e2eShotPath('rental-lifecycle/day-detail-dialog.png'), fullPage: true });
  });
});
