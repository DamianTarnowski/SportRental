import { randomUUID } from 'node:crypto';
import AxeBuilder from '@axe-core/playwright';
import { test, expect, expectRefusal } from '../kombajn-fixture.mjs';
import { waitForCustomerPageReady } from '../helpers/demo';
import { queryOracleJson } from '../helpers/kombajn-oracle';

test.describe('Dane klienta', () => {
  test('zmiana profilu w jednej karcie zachowuje poprawki w drugiej i wymaga odświeżenia starszych danych', async ({ page }) => {
    const email = `profile.${randomUUID()}@example.test`;
    const initial = await page.request.post('/api/auth/guest-session', {
      data: { fullName: 'Joanna Testowa', email, phoneNumber: '+48500600700', address: 'Leśna 3' },
    });
    expect(initial.status()).toBe(200);
    await page.goto('/profile', { waitUntil: 'domcontentloaded' });
    await waitForCustomerPageReady(page);
    await expect(page.locator('#fullName')).toHaveValue('Joanna Testowa');
    await expect(page.locator('#email')).toHaveValue(email);
    const peer = await page.context().newPage();
    try {
      await peer.setViewportSize({ width: 320, height: 710 });
      await peer.goto('/profile', { waitUntil: 'domcontentloaded' });
      await waitForCustomerPageReady(peer);
      await expect(peer.locator('#address')).toHaveValue('Leśna 3');
      await expect(peer.locator('#companyNip')).toHaveValue('');
      expect(await peer.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(321);
      const writes: number[] = [];
      page.on('response', r => {
        if (r.request().method() === 'PUT' && new URL(r.url()).pathname.startsWith('/api/customers/')) writes.push(r.status());
      });

      await page.locator('#phone').fill('123');
      await page.locator('#phone').press('Tab');
      await page.locator('button.profile-save-btn').click();
      await expect(page.locator('#phone-error')).toContainText('Sprawdź numer telefonu');
      await expect(page.locator('#phone')).toBeFocused();
      expect(writes).toEqual([]);

      await page.locator('#fullName').fill('Joanna Testowa-Zielińska');
      await page.locator('#phone').fill('501 202 303');
      await page.locator('#companyName').fill('Przystań Sp. z o.o.');
      await page.locator('#companyNip').fill('PL 526 104 08 28');
      await page.locator('#companyNip').press('Tab');
      const saved = page.waitForResponse(r =>
        r.request().method() === 'PUT' && new URL(r.url()).pathname.startsWith('/api/customers/'));
      await page.locator('button.profile-save-btn').click();
      expect((await saved).status()).toBe(200);
      await expect(page.locator('.profile-response.saved')).toBeVisible();
      await expect(page.locator('.sr-sidebar-user-name')).toHaveText('Joanna Testowa-Zielińska');
      expect(writes).toEqual([200]);

      await peer.locator('#address').fill('Słoneczna 9');
      await peer.locator('#address').press('Tab');
      expectRefusal('customer.profile_changed');
      const conflict = peer.waitForResponse(r =>
        r.request().method() === 'PUT' && new URL(r.url()).pathname.startsWith('/api/customers/'));
      await peer.locator('button.profile-save-btn').click();
      const declined = await conflict;
      expect(declined.status()).toBe(409);
      expect((await declined.json()).code).toBe('customer.profile_changed');
      await expect(peer.locator('.profile-response.problem')).toContainText('w innym oknie');
      await expect(peer.locator('#address')).toHaveValue('Słoneczna 9');
      await expect(peer.locator('button.profile-save-btn')).toBeDisabled();

      const records = await queryOracleJson<{ name: string; nip: string; address: string; phone: string }>(
        `SELECT "FullName" AS name, "Nip" AS nip, "Address" AS address, "PhoneNumber" AS phone
           FROM "Customers" WHERE "Email" = '${email}'`,
      );
      expect(records).toEqual([{ name: 'Joanna Testowa-Zielińska', nip: '5261040828', address: 'Leśna 3', phone: '+48501202303' }]);
      const reload = peer.waitForResponse(r =>
        r.request().method() === 'GET' && new URL(r.url()).pathname.startsWith('/api/customers/'));
      await peer.getByRole('button', { name: 'Wczytaj aktualny profil' }).click();
      expect((await reload).status()).toBe(200);
      await expect(peer.locator('#fullName')).toHaveValue('Joanna Testowa-Zielińska');
      await expect(peer.locator('#companyNip')).toHaveValue('5261040828');
      await expect(peer.locator('#address')).toHaveValue('Leśna 3');
      const scan = await new AxeBuilder({ page: peer }).withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa']).analyze();
      expect(scan.violations).toEqual([]);

      await peer.locator('.profile-heading a[href="my-rentals"]').click();
      await expect(peer.getByTestId('rental-history')).toContainText('Nie masz jeszcze żadnych wypożyczeń');
    } finally {
      await peer.close();
    }
  });
});
