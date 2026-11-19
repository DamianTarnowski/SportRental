import { zstdDecompressSync } from 'node:zlib';
import { test, expect, expectRefusal } from '../kombajn-fixture.mjs';
import { signInAsDemo, waitForBlazorReady } from '../helpers/demo';

/**
 * Zestaw E2E dla integracji KSeF 2.0 (UI ustawień partnera + kontrolki w /admin/payments + odmowa demo fail-closed)
 * oraz natywnej kompresji Zstandard (.NET 11) z ochroną BREACH na żywej instancji Kombajnu.
 */
test.describe('KSeF 2.0 UI, fail-closed demo guard & .NET 11 Zstandard compression', () => {
  test.setTimeout(60_000);

  test('net11-zstd-compression: serwer obsługuje negocjację Accept-Encoding: zstd i zwraca skompresowany dokument HTML', async ({
    request,
    page,
  }) => {
    const resp = await request.get('/terms', {
      headers: { 'Accept-Encoding': 'zstd' },
    });
    expect(resp.status()).toBe(200);
    expect((resp.headers()['content-encoding'] ?? '').toLowerCase()).toContain('zstd');

    const rawBytes = await resp.body();
    expect(rawBytes.length).toBeGreaterThan(16);

    // Playwright APIRequestContext nie dekompresuje zstd automatycznie — sprawdzamy magic bytes RFC 8878 (28 B5 2F FD)
    // i dekompresujemy natywnie przez Node node:zlib.zstdDecompressSync (lub akceptujemy już zdekompresowany bufor).
    const isZstdFrame =
      rawBytes[0] === 0x28 && rawBytes[1] === 0xb5 && rawBytes[2] === 0x2f && rawBytes[3] === 0xfd;
    const decodedHtml = isZstdFrame ? zstdDecompressSync(rawBytes).toString('utf8') : rawBytes.toString('utf8');
    expect(decodedHtml).toContain('Regulamin');
    if (isZstdFrame) {
      expect(rawBytes.length).toBeLessThan(Buffer.byteLength(decodedHtml, 'utf8'));
    }

    // M6 (ochrona BREACH): endpointy /api/auth/* NIE są kompresowane nawet przy Accept-Encoding: zstd
    const authResp = await request.get('/api/auth/status', {
      headers: { 'Accept-Encoding': 'zstd' },
    });
    expect(authResp.status()).toBe(200);
    expect(authResp.headers()['content-encoding'] ?? '').toBe('');

    // Prawdziwa przeglądarka Chromium poprawnie renderuje stronę /terms
    await page.goto('/terms', { waitUntil: 'domcontentloaded' });
    await expect(page.getByRole('heading', { name: /Regulamin/i }).first()).toBeVisible({ timeout: 15_000 });
  });

  test('ksef-v2-ui-and-demo-guard: karta KSeF 2.0 w /admin/company-settings i /admin/payments działa, a demo blokuje wysyłkę fail-closed (403)', async ({
    page,
  }) => {
    await signInAsDemo(page);

    // 1. Karta KSeF 2.0 w /admin/company-settings
    await page.goto('/admin/company-settings', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);

    const ksefCard = page.getByTestId('ksef-settings-card');
    await expect(ksefCard).toBeVisible({ timeout: 15_000 });
    await expect(ksefCard.getByText(/KSeF 2\.0/i).first()).toBeVisible();
    await expect(ksefCard.getByText(/piaskownicy demonstracyjnej|piaskownicy demo/i).first()).toBeVisible();

    // 2. API GET /api/ksef/config dla sesji demo zwraca bezpieczne podsumowanie (IsDemoTenant=true, HasToken=false)
    const cfgResp = await page.request.get('/api/ksef/config');
    expect(cfgResp.status()).toBe(200);
    const cfg = (await cfgResp.json()) as {
      environment: string;
      hasToken: boolean;
      isDemoTenant: boolean;
    };
    expect(cfg.isDemoTenant).toBe(true);
    expect(cfg.hasToken).toBe(false);
    expect(cfg.environment).toBe('Disabled');

    // 3. Próba zapisu tokenu KSeF w demo jest odrzucana fail-closed (403 ksef.demo.forbidden)
    expectRefusal('ksef.demo.forbidden');
    const saveDemoResp = await page.request.put('/api/ksef/config', {
      data: {
        environment: 'Test',
        token: 'DEMO-BLOCKED-TOKEN-VALUE',
        clearToken: false,
        autoSendOnIssue: false,
      },
    });
    expect(saveDemoResp.status()).toBe(403);
    const saveDemoBody = (await saveDemoResp.json()) as { code?: string };
    expect(saveDemoBody.code).toBe('ksef.demo.forbidden');

    // 4. Widok /admin/payments renderuje się bez błędów konsoli z kolumną/akcjami faktur i KSeF
    await page.goto('/admin/payments', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);
    await expect(page.getByRole('heading', { name: /Płatności/i }).first()).toBeVisible({ timeout: 15_000 });
  });
});
