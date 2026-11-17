import type { Page } from '@playwright/test';
import { test, expect, act, settle } from '../kombajn-fixture.mjs';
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
  await page.screenshot({ path: e2eShotPath(`full-lifecycle/${name}.png`), fullPage: false }).catch(() => {});
}

async function pickFirstAutocompleteItem(
  page: Page,
  input: ReturnType<Page['locator']>,
  query: string,
): Promise<string> {
  await input.click();
  await input.fill('');
  await input.pressSequentially(query, { delay: 25 });

  const listItem = page
    .locator('.mud-popover-open .mud-list-item, [role="listbox"] [role="option"], .mud-autocomplete-popover .mud-list-item')
    .filter({ hasNotText: /Brak wyników|No results/i })
    .first();

  await expect(listItem, `Autocomplete nie pokazał żadnego itemu dla "${query}"`).toBeVisible({ timeout: 10_000 });
  const itemText = (await listItem.innerText()).trim();
  await listItem.click();
  await settle(page).catch(() => {});

  // W MudBlazor 8.x warstwa .mud-popover-provider .mud-overlay potrafi pozostać zamontowana przez ułamek sekundy
  // po kliknięciu opcji Autocomplete i przechwycić kolejne kliknięcie w sąsiednie pole formularza.
  const popoverOverlay = page.locator('.mud-popover-provider .mud-overlay').first();
  if (await popoverOverlay.isVisible().catch(() => false)) {
    await page.keyboard.press('Escape').catch(() => {});
    await expect(popoverOverlay).toBeHidden({ timeout: 5_000 }).catch(() => {});
  }

  return itemText;
}

test.describe('full-lifecycle — full rental E2E od utworzenia do zwrotu', () => {
  test('full-rental-lifecycle-create-pay-issue-return-complete', async ({ page }) => {
    test.setTimeout(180_000);

    let demoEmail: string | null = null;
    let customerName: string | null = null;
    let productName: string | null = null;

    await test.step('01 signin-fresh-demo', async () => {
      await signInAsDemo(page);

      const html = await page.content().catch(() => '');
      const m = html.match(/demo\+[0-9a-fA-F]+@rentspot\.eu/);
      demoEmail = m ? m[0] : null;

      await expect(page).toHaveURL(/\/dashboard/);
      await expect(page.locator('.rs-appbar')).toBeVisible({ timeout: 15_000 });
      await expect(page.locator('.rs-demo-chip')).toBeVisible({ timeout: 10_000 });
      await shot(page, '01-signin-fresh');
    });

    await test.step('02 open-new-rental-dialog', async () => {
      await page.goto('/admin/rentals', { waitUntil: 'domcontentloaded' });
      await waitForBlazorReady(page);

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
      customerName = await pickFirstAutocompleteItem(page, customerInput, 'a');
      expect(customerName, 'Klient nie został wybrany').toBeTruthy();

      const today = new Date();
      const plus3 = new Date(today.getTime() + 3 * 24 * 60 * 60 * 1000);
      const fmt = (d: Date) =>
        `${String(d.getDate()).padStart(2, '0')}.${String(d.getMonth() + 1).padStart(2, '0')}.${d.getFullYear()}`;

      const startDateInput = dialog.getByLabel(/Data rozpoczęcia/i).first();
      const endDateInput = dialog.getByLabel(/Data zakończenia/i).first();
      const startVal = (await startDateInput.inputValue().catch(() => '')) ?? '';
      if (!startVal.trim()) {
        await startDateInput.fill(fmt(today)).catch(() => {});
        await page.keyboard.press('Escape').catch(() => {});
      }
      const endVal = (await endDateInput.inputValue().catch(() => '')) ?? '';
      if (!endVal.trim()) {
        await endDateInput.fill(fmt(plus3)).catch(() => {});
        await page.keyboard.press('Escape').catch(() => {});
      }

      const productInput = dialog.getByLabel(/Wyszukaj produkt/i).first();
      productName = await pickFirstAutocompleteItem(page, productInput, 'a');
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
      await shot(page, '04-rental-created');
    });

    await test.step('05 mark-paid & 06 verify-status-paid', async () => {
      const markPaidBtn = page.getByRole('button', { name: /Oznacz jako opłacone/i }).first();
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

      const oplaconoChip = page
        .locator('.mud-chip, .rs-status-chip, .rs-chip, .rs-payment-status')
        .filter({ hasText: /opłacon/i })
        .first();
      await expect(oplaconoChip, 'Status chip "opłacono" nie pojawił się po płatności').toBeVisible({ timeout: 15_000 });
      await shot(page, '06-paid-verified');
    });

    await test.step('07 issue-equipment & 08 verify-issued', async () => {
      await page.goto('/admin/equipment-handling', { waitUntil: 'domcontentloaded' });
      await waitForBlazorReady(page);

      const issueTab = page
        .getByRole('tab', { name: /Do wydania|Wydanie/i })
        .first()
        .or(page.locator('.mud-tab').filter({ hasText: /Do wydania|Wydanie/i }).first());

      if (await issueTab.isVisible({ timeout: 5_000 }).catch(() => false)) {
        await issueTab.click().catch(() => {});
        await settle(page).catch(() => {});
      }

      const issueBtn = page.getByRole('button', { name: /Wydaj sprzęt|^Wydaj$/i }).first();
      await expect(issueBtn, 'Brak buttona "Wydaj sprzęt" w tabie Do wydania').toBeVisible({ timeout: 20_000 });
      await issueBtn.scrollIntoViewIfNeeded();
      await act(page, () => issueBtn.click());

      const dialog = page.locator('.mud-dialog').first();
      await expect(dialog, 'Dialog "Wydanie sprzętu" nie otworzył się').toBeVisible({ timeout: 10_000 });

      const checklist = dialog
        .locator('label, .mud-checkbox')
        .filter({ hasText: /Potwierdzam sprawdzenie stanu/i })
        .first();
      await checklist.click().catch(async () => {
        await dialog.locator('input[type="checkbox"]').first().check({ force: true }).catch(() => {});
      });
      await settle(page).catch(() => {});

      const submitBtn = dialog.getByRole('button', { name: /^Wydaj$/i }).first();
      await expect(submitBtn).toBeVisible({ timeout: 5_000 });
      await expect(submitBtn).toBeEnabled({ timeout: 5_000 });
      await act(page, () => submitBtn.click());

      await expect(dialog).toBeHidden({ timeout: 15_000 });
      await shot(page, '07-issued');

      const returnTab = page
        .getByRole('tab', { name: /Do zwrotu|^Zwrot$/i })
        .first()
        .or(page.locator('.mud-tab').filter({ hasText: /Do zwrotu|^Zwrot$/i }).first());

      await expect(returnTab, 'Brak taba "Do zwrotu"').toBeVisible({ timeout: 10_000 });
      await act(page, () => returnTab.click());

      const returnBtn = page.getByRole('button', { name: /Przyjmij zwrot|^Zwrot$/i }).first();
      await expect(returnBtn, 'Wynajem nie trafił do tab "Do zwrotu" po wydaniu').toBeVisible({ timeout: 15_000 });
      await shot(page, '08-issued-verified');
    });

    await test.step('09 return-equipment & 10 verify-completed', async () => {
      const returnBtn = page.getByRole('button', { name: /Przyjmij zwrot|^Zwrot$/i }).first();
      await expect(returnBtn).toBeVisible({ timeout: 15_000 });
      await returnBtn.scrollIntoViewIfNeeded();
      await act(page, () => returnBtn.click());

      const dialog = page.locator('.mud-dialog').first();
      await expect(dialog, 'Dialog zwrotu nie otworzył się').toBeVisible({ timeout: 10_000 });

      const dobryChip = dialog.locator('.mud-chip').filter({ hasText: /^Dobry$/i }).first();
      await expect(dobryChip, 'Brak chipa "Dobry" w dialogu zwrotu').toBeVisible({ timeout: 5_000 });
      await dobryChip.click();
      await settle(page).catch(() => {});

      const submitBtn = dialog.getByRole('button', { name: /Potwierdź|Zatwierdź/i }).first();
      await expect(submitBtn).toBeVisible({ timeout: 5_000 });
      await expect(submitBtn).toBeEnabled({ timeout: 5_000 });
      await act(page, () => submitBtn.click());

      await expect(dialog).toBeHidden({ timeout: 15_000 });
      await shot(page, '09-returned');

      const histTab = page
        .getByRole('tab', { name: /^Historia$/i })
        .first()
        .or(page.locator('.mud-tab').filter({ hasText: /^Historia$/i }).first());
      await expect(histTab, 'Brak taba "Historia"').toBeVisible({ timeout: 10_000 });
      await act(page, () => histTab.click());

      const completedHit = page
        .locator('.mud-chip, .rs-status-chip, body')
        .filter({ hasText: /Zakończon|Completed/i })
        .first();
      await expect(completedHit, 'W tabie Historia brak wpisu o statusie "Zakończony"').toBeVisible({ timeout: 15_000 });

      await page.goto('/admin/rentals', { waitUntil: 'domcontentloaded' });
      await waitForBlazorReady(page);

      const completedChipOnList = page
        .locator('.mud-chip, .rs-status-chip')
        .filter({ hasText: /Zakończon|Completed/i })
        .first();
      await expect(completedChipOnList, 'Status "Zakończony" niewidoczny na liście /admin/rentals').toBeVisible({ timeout: 15_000 });
      await shot(page, '10-completed');

      test.info().annotations.push({
        type: 'lifecycle-summary',
        description: JSON.stringify({ demoEmail, customerName, productName }),
      });
    });
  });
});
