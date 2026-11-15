import { test, expect, act, settle } from '../kombajn-fixture.mjs';
import { e2eShotPath, signInAsDemo, waitForBlazorReady } from '../helpers/demo';

/**
 * Testy E2E zunifikowanego Blazor Web App:
 * - strony Static SSR (/home, /terms, /privacy) + SEO (/robots.txt, /sitemap.xml, OpenGraph)
 * - publiczny marketplace klienta (/products, /reviews, /contact, /guest-access, /map z lokalnym Leaflet)
 * - granice bezpieczeństwa HTTP (izolacja /files/_private, podpisane linki /api/private-files, blokada /setup)
 */
test.describe('Public marketplace, SEO & security boundaries', () => {
  test.setTimeout(60_000);

  test('seo-endpoints: /robots.txt oraz /sitemap.xml zwracają poprawne metadane bez wycieku demo', async ({
    page,
  }) => {
    const robotsResp = await page.request.get('/robots.txt');
    expect(robotsResp.status()).toBe(200);
    const robotsBody = await robotsResp.text();
    expect(robotsBody).toContain('User-agent: *');
    expect(robotsBody).toContain('Disallow: /admin/');
    expect(robotsBody).toContain('Disallow: /files/_private/');

    const sitemapResp = await page.request.get('/sitemap.xml');
    expect(sitemapResp.status()).toBe(200);
    expect(sitemapResp.headers()['content-type'] ?? '').toContain('xml');
    const sitemapBody = await sitemapResp.text();
    expect(sitemapBody).toContain('<urlset');
    expect(sitemapBody).toContain('/products</loc>');
    expect(sitemapBody).toContain('/map</loc>');
  });

  test('static-ssr-pages: /home, /terms i /privacy renderują się z meta tagami OpenGraph', async ({
    page,
  }) => {
    const homeResp = await page.goto('/home', { waitUntil: 'domcontentloaded' });
    expect(homeResp?.status()).toBe(200);

    const ogTitle = await page.locator('meta[property="og:title"]').first().getAttribute('content');
    expect(ogTitle ?? '').toMatch(/RentSpot/i);
    await expect(page.locator('body')).toContainText(/RentSpot/i);

    await page.screenshot({ path: e2eShotPath('marketplace/home-ssr.png'), fullPage: false });

    for (const legalUrl of ['/terms', '/privacy']) {
      const resp = await page.goto(legalUrl, { waitUntil: 'domcontentloaded' });
      expect(resp?.status(), `Oczekiwano 200 dla ${legalUrl}`).toBe(200);
      const blazorErr = page.locator('#blazor-error-ui');
      if ((await blazorErr.count()) > 0) {
        await expect(blazorErr).toBeHidden();
      }
    }
  });

  test('client-marketplace-routes: /products, /reviews, /contact, /guest-access i /map działają bez zewnętrznych CDN', async ({
    page,
  }) => {
    const externalRequests: string[] = [];
    page.on('request', (req) => {
      try {
        const u = new URL(req.url());
        if ((u.protocol === 'http:' || u.protocol === 'https:') && u.hostname !== '127.0.0.1' && u.hostname !== 'localhost') {
          // Fonty Google mogą być zadeklarowane w CSS, ale w środowisku QA kafelki i skrypty JS nie mogą wychodzić na zewnątrz
          if (u.hostname.includes('unpkg.com') || u.hostname.includes('cloudflare.com') || u.hostname.includes('openstreetmap.org') || u.hostname.includes('unsplash.com')) {
            externalRequests.push(req.url());
          }
        }
      } catch {
        // data: / blob: URLs
      }
    });

    const routes = ['/products', '/reviews', '/contact', '/guest-access', '/map'];
    for (const route of routes) {
      const resp = await page.goto(route, { waitUntil: 'domcontentloaded' });
      expect(resp?.status(), `Oczekiwano 200 dla ${route}`).toBe(200);
      await expect(page.locator('main, body').first()).toBeVisible();

      const overflow = await page.evaluate(() => ({
        scrollW: document.documentElement.scrollWidth,
        clientW: document.documentElement.clientWidth,
      }));
      expect(
        overflow.scrollW,
        `Poziomy overflow na ${route}: scrollW=${overflow.scrollW} clientW=${overflow.clientW}`,
      ).toBeLessThanOrEqual(overflow.clientW + 2);
    }

    await page.screenshot({ path: e2eShotPath('marketplace/map-offline-tiles.png'), fullPage: false });
    expect(externalRequests, `Wykryto żądania do zewnętrznych CDN/kafelków: ${externalRequests.join(', ')}`).toEqual([]);
  });

  test('security-boundaries: blokada /files/_private, nieprawidłowego tokenu PDF oraz eskalacji /setup', async ({
    page,
  }) => {
    const privFile = await page.request.get('/files/_private/contracts/confidential.pdf');
    expect(privFile.status()).toBe(404);

    const legacyContract = await page.request.get('/files/contracts/confidential.pdf');
    expect(legacyContract.status()).toBe(404);

    const tamperedSignedUrl = await page.request.get('/api/private-files/not-a-valid-token');
    expect(tamperedSignedUrl.status()).toBe(403);

    // Zalogowany użytkownik Owner tenanta demo NIE jest SuperAdminem — /setup musi odmówić dostępu!
    await signInAsDemo(page);
    const setupResp = await page.goto('/setup', { waitUntil: 'domcontentloaded' });
    const currentUrl = page.url();
    const deniedInBody = await page
      .locator('body')
      .innerText()
      .then((t) => /Brak dostępu|Access denied|Nie masz uprawnień/i.test(t))
      .catch(() => false);
    const blocked =
      setupResp?.status() === 403 ||
      currentUrl.includes('/Account/AccessDenied') ||
      currentUrl.includes('/Account/Login') ||
      deniedInBody;
    expect(blocked, `Użytkownik bez roli SuperAdmin uzyskał dostęp do /setup (url=${currentUrl})`).toBeTruthy();
  });

  test('checkout-promo-and-demo-review-isolation: walidacja kodów i voucherów per-tenant oraz brak wycieku opinii demo', async ({
    page,
  }) => {
    // 1. Widoki /cart i /checkout bez pozycji renderują się czysto (brak overflow, brak #blazor-error-ui)
    for (const route of ['/cart', '/checkout']) {
      const resp = await page.goto(route, { waitUntil: 'domcontentloaded' });
      expect(resp?.status(), `Oczekiwano 200 dla ${route}`).toBe(200);
      await expect(page.locator('main, body').first()).toBeVisible();

      const overflow = await page.evaluate(() => ({
        scrollW: document.documentElement.scrollWidth,
        clientW: document.documentElement.clientWidth,
      }));
      expect(overflow.scrollW).toBeLessThanOrEqual(overflow.clientW + 2);
    }
    await expect(page.locator('body')).toContainText(/Koszyk jest pusty/i, { timeout: 10_000 });

    // 2. Utwórz świeży tenant w sesji Ownera, pobierz jego tenantId przez przeglądarkowy fetch (__Host-sr_access_token wymaga Secure context 127.0.0.1)
    await signInAsDemo(page);
    const meJson = await page.evaluate(async () => {
      const refreshResp = await fetch('/api/auth/refresh', { method: 'POST', credentials: 'include' });
      if (refreshResp.status !== 200) {
        throw new Error(`Expected /api/auth/refresh 200, got ${refreshResp.status}`);
      }
      const meResp = await fetch('/api/auth/me', { credentials: 'include' });
      if (meResp.status !== 200) {
        throw new Error(`Expected /api/auth/me 200, got ${meResp.status}`);
      }
      return (await meResp.json()) as { tenantId?: string };
    });
    const tenantId = meJson.tenantId ?? '';
    expect(tenantId).toMatch(/^[0-9a-f-]{36}$/i);

    // 3. Dodaj kod rabatowy (domyślnie 10%) i wygeneruj voucher (domyślnie 100 PLN) w panelu Blazor
    await page.goto('/admin/discount-codes', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);
    await act(page, () => page.getByTestId('discount-add-btn').click());
    const discDialog = page.locator('.mud-dialog').first();
    await expect(discDialog).toBeVisible({ timeout: 10_000 });
    await discDialog.getByLabel(/Kod \(UPPERCASE\)/i).fill('promo10e2e');
    await settle(page).catch(() => {});
    await act(page, () => discDialog.getByTestId('discount-dialog-save').click());
    await expect(discDialog).toBeHidden({ timeout: 10_000 });

    await page.goto('/admin/vouchers', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);
    await act(page, () => page.getByTestId('voucher-add-btn').click());
    const vchDialog = page.locator('.mud-dialog').first();
    await expect(vchDialog).toBeVisible({ timeout: 10_000 });
    await vchDialog.getByLabel(/Dla kogo/i).fill('Klient E2E');
    await settle(page).catch(() => {});
    await act(page, () => vchDialog.getByTestId('voucher-dialog-generate').click());
    const createdCodeLocator = vchDialog.getByTestId('voucher-created-code');
    await expect(createdCodeLocator).toBeVisible({ timeout: 10_000 });
    const voucherCode = (await createdCodeLocator.innerText()).trim();
    expect(voucherCode).toMatch(/^VCH-[A-Z0-9]{4}-[A-Z0-9]{4}-[A-Z0-9]{4}-[A-Z0-9]{4}$/);
    await act(page, () => vchDialog.getByTestId('voucher-dialog-ok').click());
    await expect(vchDialog).toBeHidden({ timeout: 10_000 });

    // 4. Walidacja kodu i vouchera dla własnego tenanta zwraca isValid=true, a dla obcego tenanta isValid=false
    const foreignTenantId = '00000000-0000-4000-8000-000000000099';

    const ownDiscResp = await page.request.post('/api/discount-codes/validate', {
      data: { tenantId, code: 'promo10e2e', orderAmount: 250 },
    });
    expect(ownDiscResp.status()).toBe(200);
    expect(await ownDiscResp.json()).toMatchObject({ isValid: true, discountAmount: 25 });

    const foreignDiscResp = await page.request.post('/api/discount-codes/validate', {
      data: { tenantId: foreignTenantId, code: 'promo10e2e', orderAmount: 250 },
    });
    expect(foreignDiscResp.status()).toBe(200);
    expect(await foreignDiscResp.json()).toMatchObject({ isValid: false });

    const ownVchResp = await page.request.post('/api/vouchers/validate', {
      data: { code: voucherCode, tenantId },
    });
    expect(ownVchResp.status()).toBe(200);
    expect(await ownVchResp.json()).toMatchObject({ isValid: true, remainingBalance: 100 });

    const foreignVchResp = await page.request.post('/api/vouchers/validate', {
      data: { code: voucherCode, tenantId: foreignTenantId },
    });
    expect(foreignVchResp.status()).toBe(200);
    expect(await foreignVchResp.json()).toMatchObject({ isValid: false });

    // 5. Publiczne endpointy opinii wykluczają tenanta demo
    const demoTenantReviews = await page.request.get(`/api/tenants/${tenantId}/reviews`);
    expect(demoTenantReviews.status()).toBe(200);
    expect(await demoTenantReviews.json()).toEqual([]);

    const demoSummary = await page.request.get(`/api/tenants/${tenantId}/reviews/summary`);
    expect(demoSummary.status()).toBe(200);
    expect(await demoSummary.json()).toMatchObject({ count: 0, averageOverall: 0 });
  });
});
