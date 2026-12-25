import type { Locator, Page } from '@playwright/test';
import { test, expect, act } from '../kombajn-fixture.mjs';
import { queryOracleJson } from '../helpers/kombajn-oracle';
import { e2eShotPath, signInAsDemo, waitForBlazorReady } from '../helpers/demo';

/**
 * Pełny cykl życia wynajmu end-to-end na świeżym tenancie demo:
 *   01. signin-fresh-demo       — /Account/Demo tworzy nowy tenant
 *   02. open-new-rental-dialog  — /admin/rentals → "Nowy wynajem"
 *   03. fill-rental-form        — wybór klienta + dat + produktu + Dodaj
 *   04. save-rental             — "Utwórz wynajem" → wiersz w tabeli
 *   05. mark-paid               — "Oznacz jako opłacone" → Gotówka → Zatwierdź
 *   06. verify-status-paid      — status chip "opłacono"
 *   07. issue-equipment         — /admin/equipment-handling → Wydaj sprzęt
 *   08. verify-issued           — tab "Do zwrotu" zawiera wynajem
 *   09. return-equipment        — "Przyjmij zwrot" → chip "Dobry" → Potwierdź
 *   10. verify-completed        — tab "Historia" oraz /admin/rentals pokazują "Zakończony"
 *
 * Wszystkie kroki wykonują się w jednym śledzonym przypadku Kombajn QA ({ page } fixture),
 * dzięki czemu obwód Blazor Server zachowuje spójne ciasteczko kombajn-case i barierę flush na końcu.
 */

async function shot(page: Page, name: string): Promise<void> {
  await page.screenshot({ path: e2eShotPath(`full-lifecycle/${name}.png`), animations: 'disabled', fullPage: false });
}

async function pick(page: Page, input: Locator, query: string): Promise<string> {
  await input.fill(query);
  const item = page.locator('.mud-popover-open .mud-list-item').filter({ hasNotText: /Brak wyników/i });
  await expect(item).toHaveCount(1);
  const text = (await item.innerText()).trim();
  await act(page, () => item.click());
  await expect(page.locator('.mud-popover-provider .mud-overlay').first()).toBeHidden();
  return text;
}

async function readBooking(id: string) {
  expect(id).toMatch(/^[a-f0-9-]{36}$/);
  const result = await queryOracleJson<{
    Status: number; Issued: boolean; Returned: boolean; Paid: boolean; HasContract: boolean;
    Quantity: number; Rented: number; Sku: string;
  }>(`
    SELECT r."Status", r."IssuedAtUtc" IS NOT NULL AS "Issued", r."ReturnedAtUtc" IS NOT NULL AS "Returned",
           r."PaidAmount" = r."TotalAmount" AND r."TotalAmount" > 0 AS "Paid",
           COALESCE(r."ContractUrl", '') <> '' AS "HasContract", i."Quantity", p."HowManyRented" AS "Rented", p."Sku"
    FROM "Rentals" r JOIN "RentalItems" i ON i."RentalId" = r."Id"
    JOIN "Products" p ON p."Id" = i."ProductId" AND p."TenantId" = r."TenantId"
    WHERE r."Id" = '${id}'`);
  expect(result).toHaveLength(1);
  return result[0];
}

test.describe('full-lifecycle — full rental E2E od utworzenia do zwrotu', () => {
  test('full-rental-lifecycle-create-pay-issue-return-complete', async ({ page }) => {
    test.setTimeout(180_000);

    const cards = page.locator('[data-rental-id]');
    let initial: string[] = [];
    let rentalId = '';
    let rentedBefore = 0;
    let customerName = '';
    let productName = '';
    const booking = () => page.locator(`[data-rental-id="${rentalId}"]`);
    const queueItem = () => page.locator(`[data-handling-id="${rentalId}"]`);

    await test.step('01 signin-fresh-demo', async () => {
      await signInAsDemo(page);

      await expect(page).toHaveURL(/\/dashboard/);
      await expect(page.locator('.rs-appbar')).toBeVisible({ timeout: 15_000 });
      await expect(page.locator('.rs-demo-chip')).toBeVisible({ timeout: 10_000 });
      await shot(page, '01-signin-fresh');
    });

    await test.step('02 open-new-rental-dialog', async () => {
      await page.goto('/admin/rentals', { waitUntil: 'domcontentloaded' });
      await waitForBlazorReady(page);

      await expect(cards).toHaveCount(20);
      initial = await cards.evaluateAll(nodes => nodes.map(n => n.getAttribute('data-rental-id')!));
      const newBtn = page
        .getByRole('button', { name: /Nowy wynajem/i })
        .first()
        .or(page.locator('button:has-text("Nowy wynajem")').first());

      await expect(newBtn, 'Nie widzę CTA "Nowy wynajem" na /admin/rentals').toBeVisible({ timeout: 15_000 });
      await newBtn.scrollIntoViewIfNeeded();
      await act(page, () => newBtn.click());

      const dialog = page.locator('.mud-dialog').filter({ hasText: /Nowy wynajem/i }).first();
      await expect(dialog, 'Dialog "Nowy wynajem" nie otworzył się').toBeVisible({ timeout: 10_000 });
      await expect(dialog.getByLabel(/Wybierz klienta/i).first()).toBeVisible({ timeout: 10_000 });
      await shot(page, '02-dialog-open');
    });

    await test.step('03 fill-rental-form', async () => {
      const dialog = page.locator('.mud-dialog').filter({ hasText: /Nowy wynajem/i }).first();
      await expect(dialog).toBeVisible({ timeout: 10_000 });

      const customerInput = dialog.getByLabel(/Wybierz klienta/i).first();
      customerName = await pick(page, customerInput, 'Anna Nowak');
      expect(customerName, 'Klient nie został wybrany').toBeTruthy();

      await expect(dialog.getByLabel('Data rozpoczęcia')).toHaveValue(/^\d{2}\.\d{2}\.\d{4}$/);
      await expect(dialog.getByLabel('Data zakończenia')).toHaveValue(/^\d{2}\.\d{2}\.\d{4}$/);

      const productInput = dialog.getByLabel(/Wyszukaj produkt/i).first();
      productName = await pick(page, productInput, 'HELM-SKI-001');
      expect(productName, 'Produkt nie został wybrany').toBeTruthy();

      const addBtn = dialog.getByRole('button', { name: /^Dodaj$/i }).first();
      await expect(addBtn, 'Brak buttona "Dodaj" do dodania produktu').toBeVisible({ timeout: 5_000 });
      await expect(addBtn).toBeEnabled({ timeout: 5_000 });
      await act(page, () => addBtn.click());

      const itemsChip = dialog.locator('.mud-chip').filter({ hasText: /pozycji/i }).first();
      await expect(itemsChip, 'Dodanie produktu nie zaktualizowało licznika pozycji').toBeVisible({ timeout: 5_000 });
      await shot(page, '03-form-filled');
    });

    await test.step('04 save-rental', async () => {
      const dialog = page.locator('.mud-dialog').filter({ hasText: /Nowy wynajem/i }).first();
      await expect(dialog).toBeVisible();

      const submitBtn = dialog.getByRole('button', { name: /Utwórz wynajem/i }).first();
      await expect(submitBtn).toBeVisible({ timeout: 5_000 });
      await expect(submitBtn).toBeEnabled({ timeout: 5_000 });
      await act(page, () => submitBtn.click());

      await expect(dialog, 'Dialog "Nowy wynajem" nie zamknął się po Save').toBeHidden({ timeout: 15_000 });

      const tableRows = page.locator('table tbody tr, .mud-table-row, .rs-rental-card');
      await expect(tableRows.first()).toBeVisible({ timeout: 15_000 });
      await expect(cards).toHaveCount(initial.length + 1);
      const after = await cards.evaluateAll(nodes => nodes.map(n => n.getAttribute('data-rental-id')!));
      const created = after.filter(id => !initial.includes(id));
      expect(created).toHaveLength(1);
      rentalId = created[0];
      await expect(booking()).toContainText('Anna Nowak');
      await expect(booking()).toContainText('Kask narciarski Salomon Driver');
      const saved = await readBooking(rentalId);
      expect(saved).toMatchObject({
        Status: 1, Issued: false, Returned: false, Paid: false, HasContract: true, Quantity: 1, Sku: 'HELM-SKI-001',
      });
      rentedBefore = saved.Rented;
      await shot(page, '04-rental-created');
    });

    await test.step('05 mark-paid & 06 verify-status-paid', async () => {
      const markPaidBtn = booking().getByRole('button', { name: /Oznacz jako opłacone/i });
      await expect(markPaidBtn, 'Brak buttona "Oznacz jako opłacone" na liście wynajmów').toBeVisible({ timeout: 20_000 });
      await markPaidBtn.scrollIntoViewIfNeeded();
      await act(page, () => markPaidBtn.click());

      const dialog = page.locator('.mud-dialog').first();
      await expect(dialog, 'Dialog płatności nie otworzył się').toBeVisible({ timeout: 10_000 });
      await expect(dialog.getByText('Gotówka', { exact: false }).first()).toBeVisible({ timeout: 5_000 });

      const submitBtn = dialog.getByRole('button', { name: /Zatwierdź płatność/i }).first();
      await expect(submitBtn).toBeVisible({ timeout: 5_000 });
      await act(page, () => submitBtn.click());

      await expect(dialog).toBeHidden({ timeout: 15_000 });

      const oplaconoChip = booking()
        .locator('.mud-chip, .rs-status-chip, .rs-chip, .rs-payment-status')
        .filter({ hasText: /opłacon/i })
        .first();
      await expect(oplaconoChip, 'Status chip "opłacono" nie pojawił się po płatności').toBeVisible({ timeout: 15_000 });
      expect(await readBooking(rentalId)).toMatchObject({
        Status: 2, Paid: true, Issued: false, Returned: false, Rented: rentedBefore,
      });
      await shot(page, '06-paid-verified');
    });

    await test.step('07 issue-equipment & 08 verify-issued', async () => {
      await page.goto('/admin/equipment-handling', { waitUntil: 'domcontentloaded' });
      await waitForBlazorReady(page);

      const issueTab = page
        .getByRole('tab', { name: /Do wydania|Wydanie/i })
        .first()
        .or(page.locator('.mud-tab').filter({ hasText: /Do wydania|Wydanie/i }).first());

      await expect(issueTab).toBeVisible();
      await act(page, () => issueTab.click());

      const issueBtn = queueItem().getByRole('button', { name: /Wydaj sprzęt|^Wydaj$/i });
      await expect(issueBtn, 'Brak buttona "Wydaj sprzęt" w tabie Do wydania').toBeVisible({ timeout: 20_000 });
      await issueBtn.scrollIntoViewIfNeeded();
      await act(page, () => issueBtn.click());

      const dialog = page.locator('.mud-dialog').first();
      await expect(dialog, 'Dialog "Wydanie sprzętu" nie otworzył się').toBeVisible({ timeout: 10_000 });

      const checklist = dialog
        .locator('label, .mud-checkbox')
        .filter({ hasText: /Potwierdzam sprawdzenie stanu/i })
        .first();
      await expect(checklist).toBeVisible();
      await act(page, () => checklist.click());

      const submitBtn = dialog.getByRole('button', { name: /^Wydaj$/i }).first();
      await expect(submitBtn).toBeVisible({ timeout: 5_000 });
      await expect(submitBtn).toBeEnabled({ timeout: 5_000 });
      await act(page, () => submitBtn.click());

      await expect(dialog).toBeHidden({ timeout: 15_000 });
      expect(await readBooking(rentalId)).toMatchObject({
        Status: 3, Paid: true, Issued: true, Returned: false, Rented: rentedBefore + 1,
      });
      await shot(page, '07-issued');

      const returnTab = page
        .getByRole('tab', { name: /Do zwrotu|^Zwrot$/i })
        .first()
        .or(page.locator('.mud-tab').filter({ hasText: /Do zwrotu|^Zwrot$/i }).first());

      await expect(returnTab, 'Brak taba "Do zwrotu"').toBeVisible({ timeout: 10_000 });
      await act(page, () => returnTab.click());

      const returnBtn = queueItem().getByRole('button', { name: /Przyjmij zwrot|^Zwrot$/i });
      await expect(returnBtn, 'Wynajem nie trafił do tab "Do zwrotu" po wydaniu').toBeVisible({ timeout: 15_000 });
      await shot(page, '08-issued-verified');
    });

    await test.step('09 return-equipment & 10 verify-completed', async () => {
      const returnBtn = queueItem().getByRole('button', { name: /Przyjmij zwrot|^Zwrot$/i });
      await expect(returnBtn).toBeVisible({ timeout: 15_000 });
      await returnBtn.scrollIntoViewIfNeeded();
      await act(page, () => returnBtn.click());

      const dialog = page.locator('.mud-dialog').first();
      await expect(dialog, 'Dialog zwrotu nie otworzył się').toBeVisible({ timeout: 10_000 });

      const dobryChip = dialog.locator('.mud-chip').filter({ hasText: /^Dobry$/i }).first();
      await expect(dobryChip, 'Brak chipa "Dobry" w dialogu zwrotu').toBeVisible({ timeout: 5_000 });
      await act(page, () => dobryChip.click());

      const submitBtn = dialog.getByRole('button', { name: /Potwierdź|Zatwierdź/i }).first();
      await expect(submitBtn).toBeVisible({ timeout: 5_000 });
      await expect(submitBtn).toBeEnabled({ timeout: 5_000 });
      await act(page, () => submitBtn.click());

      await expect(dialog).toBeHidden({ timeout: 15_000 });
      expect(await readBooking(rentalId)).toMatchObject({
        Status: 4, Paid: true, Issued: true, Returned: true, Rented: rentedBefore,
      });
      await shot(page, '09-returned');

      const histTab = page
        .getByRole('tab', { name: /^Historia$/i })
        .first()
        .or(page.locator('.mud-tab').filter({ hasText: /^Historia$/i }).first());
      await expect(histTab, 'Brak taba "Historia"').toBeVisible({ timeout: 10_000 });
      await act(page, () => histTab.click());

      const completedHit = page.getByRole('row').filter({ has: page.locator(`[data-history-id="${rentalId}"]`) })
        .locator('.mud-chip, .rs-status-chip')
        .filter({ hasText: /Zakończon|Completed/i })
        .first();
      await expect(completedHit, 'W tabie Historia brak wpisu o statusie "Zakończony"').toBeVisible({ timeout: 15_000 });

      await page.goto('/admin/rentals', { waitUntil: 'domcontentloaded' });
      await waitForBlazorReady(page);

      const completedChipOnList = booking()
        .locator('.mud-chip, .rs-status-chip')
        .filter({ hasText: /Zakończon|Completed/i })
        .first();
      await expect(completedChipOnList, 'Status "Zakończony" niewidoczny na liście /admin/rentals').toBeVisible({ timeout: 15_000 });
      await shot(page, '10-completed');

      test.info().annotations.push({
        type: 'lifecycle-summary',
        description: JSON.stringify({ rentalId, customerName, productName }),
      });
    });
  });
});
