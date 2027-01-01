import type { Locator } from '@playwright/test';
import { test, expect, act, expectRefusal, settle } from '../kombajn-fixture.mjs';
import { e2eShotPath, newTrackedContext, signInAsDemo, waitForBlazorReady, waitForCustomerPageReady } from '../helpers/demo';
import { queryOracleScalar } from '../helpers/kombajn-oracle';

/**
 * Testy E2E zunifikowanego Blazor Web App:
 * - strony Static SSR (/home, /terms, /privacy) + SEO (/robots.txt, /sitemap.xml, OpenGraph)
 * - publiczny marketplace klienta (/products, /reviews, /contact, /guest-access, /map z lokalnym Leaflet)
 * - granice bezpieczeństwa HTTP (izolacja /files/_private, podpisane linki /api/private-files, blokada /setup)
 */
// A field can pass an accessibility scan and still sit behind a sticky payment panel.
async function expectReachable(field: Locator) {
  await expect(field).toBeVisible();
  const receivesPointer = await field.evaluate(async element => {
    element.scrollIntoView({ block: 'center', behavior: 'instant' });
    await new Promise<void>(resolve => requestAnimationFrame(() => requestAnimationFrame(() => resolve())));
    const rect = element.getBoundingClientRect();
    const hit = document.elementFromPoint(rect.x + rect.width / 2, rect.y + rect.height / 2);
    return hit === element || element.contains(hit);
  });
  expect(receivesPointer, `Zasłonięte pole ${field}`).toBe(true);
  await field.click({ trial: true });
}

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

  test('real-tenant-customer-journey: pełny przepływ publikacji sprzętu, koszyka z rezerwacją, wyceny checkout i rejestracji klienta', async ({
    page,
    browser,
  }, testInfo) => {
    test.setTimeout(120_000);

    const suffix = Math.random().toString(36).slice(2, 8).toUpperCase();
    const tenantName = `Alpejski Sprzęt ${suffix}`;
    const ownerEmail = `owner.journey.${suffix.toLowerCase()}@example.test`;
    const productName = `Narty Salomona Race ${suffix}`;
    const productSku = `SAL-${suffix}`;

    // 1. Rejestracja prawdziwej (nie-demo) wypożyczalni przez /Account/RegisterOwner
    await page.goto('/Account/RegisterOwner', { waitUntil: 'domcontentloaded' });
    await page.locator('#tenant-name').fill(tenantName);
    await page.locator('#email').fill(ownerEmail);
    await page.locator('#password').fill('BezpieczneHasloOwnera19!');
    await page.locator('#confirm-password').fill('BezpieczneHasloOwnera19!');
    await page.locator('#phone').fill('+48 18 201 99 88');
    await page.locator('button.auth-submit').click();

    await page.waitForURL(/\/dashboard/, { timeout: 30_000 });
    await waitForBlazorReady(page);

    // 2. Publikacja produktu w panelu właściciela /admin/products
    await page.goto('/admin/products', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);

    const secondName = `Kask alpejski ${suffix}`;
    const secondSku = `HELM-${suffix}`;
    async function publish(productName: string, productSku: string, daily: string, hourly: string) {
      const newProductBtn = page.getByRole('button', { name: /Nowy produkt/i }).first();
      await expect(newProductBtn).toBeVisible({ timeout: 15_000 });
      await act(page, () => newProductBtn.click());

      const prodDialog = page.locator('.mud-dialog').filter({ hasText: /Nowy produkt/i }).first();
      await expect(prodDialog).toBeVisible({ timeout: 10_000 });
      await prodDialog.getByLabel(/Nazwa produktu/i).fill(productName);
      await prodDialog.getByLabel(/Kod SKU/i).fill(productSku);
      await prodDialog.getByLabel(/Cena za dzień/i).fill(daily);
      await prodDialog.getByLabel(/Cena za godzinę/i).fill(hourly);
      await prodDialog.getByLabel(/Dostępna ilość/i).fill('4');
      await prodDialog.getByLabel(/Adres zdjęcia w internecie/i).fill('/images/map-tile-offline.svg');
      await settle(page);

      const saveProductBtn = prodDialog.getByRole('button', { name: /Dodaj produkt/i }).first();
      await expect(saveProductBtn).toBeEnabled({ timeout: 5_000 });
      await act(page, () => saveProductBtn.click());
      await expect(prodDialog).toBeHidden({ timeout: 15_000 });
      await expect(page.locator('body')).toContainText(productName, { timeout: 10_000 });
    }

    await publish(productName, productSku, '150', '40');
    await publish(secondName, secondSku, '60', '9');

    // 3. Niezależna sesja klienta: /select-tenant → /products → /products/{id} → /cart (hold) → /checkout (wycena) → /register
    const customerCtx = await newTrackedContext(browser, testInfo, {
      viewport: { width: 1440, height: 900 },
    });
    try {
      const custPage = await customerCtx.newPage();

      await custPage.goto('/select-tenant', { waitUntil: 'domcontentloaded' });
      await custPage.locator('[data-sr-interactive="true"]').first().waitFor({ state: 'attached', timeout: 15_000 });
      const tenantCard = custPage.locator('.select-tenant-card').filter({ hasText: tenantName }).first();
      await expect(tenantCard).toBeVisible({ timeout: 15_000 });
      await tenantCard.click();

      await custPage.waitForURL(/\/products\?tenantId=/, { timeout: 15_000 });
      await custPage.locator('[data-sr-interactive="true"]').first().waitFor({ state: 'attached', timeout: 15_000 });
      await expect(custPage.locator('.products-active-filters')).toContainText(tenantName, { timeout: 10_000 });

      await custPage.getByRole('button', { name: 'Jutro', exact: true }).click();
      await expect(custPage.getByTestId('catalog-current-period')).toContainText('1 dzień');
      const currentResults = new URL(custPage.url());
      const pickup = currentResults.searchParams.get('pickup')!;
      const dropoff = currentResults.searchParams.get('returnAt')!;
      expect(pickup).toMatch(/T09:00$/);
      expect(dropoff).toMatch(/T17:00$/);
      const card = custPage.locator('.product-card').filter({ hasText: productName });
      await expect(card).toContainText('Wolne sztuki: 4');
      await expect(card).toContainText('150 zł');
      await expect(custPage.getByTestId('lowest-period')).toHaveText('od 60 zł za termin');
      await test.step('Mapa i katalog podają tę samą cenę, termin i punkt przed rezerwacją', async () => {
        const mapPath = await custPage.getByTestId('catalog-map').getAttribute('href');
        const mapUrl = new URL(mapPath!, currentResults.origin);
        expect(mapUrl.pathname).toBe('/map');
        expect(mapUrl.searchParams.get('tenantId')).toBe(currentResults.searchParams.get('tenantId'));
        expect(mapUrl.searchParams.get('pickup')).toBe(pickup);
        expect(mapUrl.searchParams.get('returnAt')).toBe(dropoff);
        const mapTab = await customerCtx.newPage();
        try {
          await mapTab.goto(mapUrl.href, { waitUntil: 'domcontentloaded' });
          await waitForCustomerPageReady(mapTab);
          const shop = mapTab.locator('.map-shop');
          await expect(shop).toHaveCount(1);
          await expect(shop).toContainText(tenantName);
          await expect(shop).toContainText('2 produkty w katalogu');
          await expect(shop.locator('.map-shop-offer strong')).toHaveText('od 60 zł za termin');
          const href = await shop.getByRole('link', { name: 'Zobacz ofertę' }).getAttribute('href');
          expect(new URL(href!, mapUrl.origin).href).toBe(currentResults.href);
        } finally {
          await mapTab.close();
        }
      });
      const holdsForThisProduct = () => queryOracleScalar(
        `SELECT count(*) FROM "ReservationHolds" h JOIN "Products" p ON p."Id" = h."ProductId" WHERE p."Sku" = '${productSku}'`,
      );
      expect(await holdsForThisProduct()).toBe('0');

      await test.step('Pierwszy widok telefonu pokazuje terminy, ceny i link do oferty przed uruchomieniem Blazora', async () => {
        const firstView = await newTrackedContext(browser, testInfo, {
          viewport: { width: 320, height: 568 }, javaScriptEnabled: false,
        });
        try {
          const preview = await firstView.newPage();
          const search = new URL(currentResults);
          search.searchParams.set('search', productName);
          const response = await preview.goto(search.href, { waitUntil: 'load' });
          expect(response?.status()).toBe(200);
          await expect(preview.locator('.products-filters')).toBeHidden();
          await expect(preview.locator('.catalog-first-view')).toContainText('09:00–17:00');
          const result = preview.locator('.product-card').filter({ hasText: productName });
          const link = result.getByRole('link', { name: productName });
          await expect(link).toBeInViewport({ ratio: 1 });
          await expect(result.locator('.product-card-price')).toContainText('150 zł');
          await expect(result.locator('.catalog-stock-note')).toHaveText('Wolne sztuki: 4');
          expect(await preview.evaluate(() => document.documentElement.scrollWidth <= document.documentElement.clientWidth)).toBe(true);
          await link.click();
          await expect(preview.locator('h1')).toContainText(productName);
          await expect(preview.locator('h1')).toBeInViewport({ ratio: 1 });
          await expect(preview.locator('.product-details-price')).toBeInViewport({ ratio: 1 });
          // A pre-rendered selection would be lost when Blazor attaches.
          await expect(preview.getByTestId('product-period-price')).toContainText('150,00 zł');
          await expect(preview.getByTestId('product-pickup')).toBeDisabled();
          await expect(preview.getByTestId('product-return')).toBeDisabled();
          await expect(preview.getByTestId('product-tariff')).toBeDisabled();
          await expect(preview.locator('.product-details-add-btn')).toBeDisabled();
          // Playwright's default text matcher omits noscript. Read what the browser renders.
          await expect(preview.locator('.booking-panel')).toContainText('Włącz JavaScript', { useInnerText: true });
          await expect(preview.locator('.booking-starting')).toBeHidden();
          await expect(preview.locator('.booking-panel')).not.toHaveAttribute('aria-busy', 'true');
          expect(await preview.evaluate(() => document.documentElement.scrollWidth <= document.documentElement.clientWidth)).toBe(true);
          expect(new URL(preview.url()).searchParams.get('pickup')).toBe(pickup);
          expect(new URL(preview.url()).searchParams.get('returnAt')).toBe(dropoff);
        } finally {
          await firstView.close();
        }
      });

      const productLink = custPage.locator('a.product-card-title-link').filter({ hasText: productName }).first();
      await expect(productLink).toBeVisible({ timeout: 15_000 });
      await productLink.click();

      await custPage.waitForURL(/\/products\/[0-9a-f-]{36}/i, { timeout: 15_000 });
      await custPage.locator('[data-sr-interactive="true"]').first().waitFor({ state: 'attached', timeout: 15_000 });
      await expect(custPage.locator('h1')).toContainText(productName, { timeout: 10_000 });
      await expect(custPage.getByTestId('product-pickup')).toHaveValue(pickup);
      await expect(custPage.getByTestId('product-return')).toHaveValue(dropoff);
      await expect(custPage.getByTestId('product-pickup')).toBeEnabled();
      await expect(custPage.getByTestId('product-return')).toBeEnabled();
      await expect(custPage.getByTestId('product-tariff')).toBeEnabled();
      await expect(custPage.locator('.booking-starting')).toHaveCount(0);
      await expect(custPage.locator('.product-details-add-btn')).toBeEnabled();
      await expect(custPage.getByTestId('product-period-price')).toContainText('150,00 zł');
      await custPage.getByTestId('catalog-back').click();
      await custPage.waitForURL(currentResults.href);
      await waitForCustomerPageReady(custPage);
      await expect(custPage.getByTestId('catalog-pickup')).toHaveValue(pickup);
      await expect(custPage.locator('.products-active-filters')).toContainText(tenantName);
      await productLink.click();
      await waitForCustomerPageReady(custPage);
      await expect(custPage.getByTestId('product-period-price')).toContainText('150,00 zł');

      // Both tabs are open with an empty cart before the first reservation is made.
      const offer = custPage.locator('a.related-product-card').filter({ hasText: secondName });
      await expect(offer).toContainText('60,00 zł');
      const peer = await customerCtx.newPage();
      await peer.goto(await offer.evaluate((link: HTMLAnchorElement) => link.href), { waitUntil: 'domcontentloaded' });
      await waitForCustomerPageReady(peer);
      await expect(peer.getByTestId('product-return')).toHaveValue(dropoff);
      await expect(peer.locator('.product-details-cart-link')).toHaveCount(0);

      const addToCartBtn = custPage.locator('button.product-details-add-btn').first();
      await expect(addToCartBtn).toBeEnabled({ timeout: 10_000 });
      await addToCartBtn.click();

      const quickCartLink = custPage.locator('a.product-details-cart-link').first();
      await expect(quickCartLink).toBeVisible({ timeout: 15_000 });
      await expect(quickCartLink).toContainText(/Koszyk \(1\)/);
      await quickCartLink.click();

      await custPage.waitForURL(/\/cart/, { timeout: 15_000 });
      await custPage.locator('[data-sr-interactive="true"]').first().waitFor({ state: 'attached', timeout: 15_000 });
      await expect(custPage.locator('.cart-item').filter({ hasText: productName }).first()).toBeVisible({
        timeout: 10_000,
      });
      await expect(custPage.locator('.cart-hold-missing')).toHaveCount(0);
      await expect(custPage.locator('.cart-item-price')).toHaveText('150,00 zł/dzień');
      await expect(custPage.locator('.cart-line-duration')).toHaveText('1 szt. · 1 dzień');
      await expect(custPage.locator('.cart-summary-total')).toContainText('Wartość wynajmu');
      for (const width of [1024, 1100, 1440]) {
        await custPage.setViewportSize({ width, height: 900 });
        const details = custPage.locator('.cart-item-details').first();
        await expect(details.locator('.cart-product-link')).toHaveText(productName);
        await expect.poll(() => details.evaluate(el => el.clientWidth)).toBeGreaterThanOrEqual(160);
        expect(await details.evaluate(el => el.scrollWidth <= el.clientWidth)).toBe(true);
        await expectReachable(custPage.locator('.cart-quantity button').first());
      }
      expect(await holdsForThisProduct()).toBe('1');
      const remaining = await custPage.request.get(`/api/products${currentResults.search}`);
      expect(remaining.ok()).toBeTruthy();
      const afterHold = await remaining.json();
      expect(Number.isFinite(Date.parse(afterHold.stockCheckedAtUtc))).toBe(true);
      expect(afterHold.items.find((p: { sku: string }) => p.sku === productSku)?.availableQuantity).toBe(3);

      await test.step('Dwie karty przeglądarki zachowują oba produkty i równoczesne zmiany liczby sztuk', async () => {
        await expect(peer.locator('.product-details-cart-link')).toContainText('Koszyk (1)');
        await expect(peer.getByTestId('booking-cart-terms')).toBeVisible();
        await peer.locator('.product-details-add-btn').click();
        await expect(peer.locator('.product-details-cart-link')).toContainText('Koszyk (2)');
        await expect(custPage.locator('.cart-item')).toHaveCount(2);
        await peer.locator('.product-details-cart-link').click();
        await peer.waitForURL(/\/cart$/);
        await waitForCustomerPageReady(peer);
        const tabs = [custPage, peer];
        for (const tab of tabs) {
          await expect(tab.locator('.cart-item')).toHaveCount(2);
          await expect(tab.locator('.cart-summary-total')).toContainText('210,00 zł');
        }

        for (const [command, quantity, total] of [['Zwiększ', 3, '510,00 zł'], ['Zmniejsz', 1, '210,00 zł']] as const) {
          await Promise.all(tabs.map(tab =>
            tab.getByRole('button', { name: `${command} liczbę: ${productName}`, exact: true }).click()));
          for (const tab of tabs) {
            await expect(tab.locator('.cart-summary-total')).toContainText(total);
            await expect(tab.locator('.cart-hold-missing')).toHaveCount(0);
          }
          expect(await holdsForThisProduct()).toBe('1');
          expect(await queryOracleScalar(
            `SELECT h."Quantity" FROM "ReservationHolds" h JOIN "Products" p ON p."Id" = h."ProductId"
             WHERE p."Sku" = '${productSku}'`)).toBe(String(quantity));
        }

        await peer.locator('.cart-item').filter({ hasText: secondName }).getByRole('button', { name: 'Usuń' }).click();
        await expect(custPage.locator('.cart-item')).toHaveCount(1);
        await peer.reload({ waitUntil: 'domcontentloaded' });
        await waitForCustomerPageReady(peer);
        for (const tab of tabs) {
          await expect(tab.locator('.cart-item h3')).toHaveText(productName);
          await expect(tab.locator('.cart-summary-total')).toContainText('150,00 zł');
          await expect(tab.locator('.cart-hold-missing')).toHaveCount(0);
        }
        expect(await queryOracleScalar(
          `SELECT count(*) FROM "ReservationHolds" h JOIN "Products" p ON p."Id" = h."ProductId"
           WHERE p."Sku" = '${secondSku}'`)).toBe('0');
        // The list should match the new stock without a navigation, then recover
        // when the second line is removed from the other tab.
        await peer.goto(currentResults.href, { waitUntil: 'domcontentloaded' });
        await waitForCustomerPageReady(peer);
        const helmet = peer.locator('.product-card').filter({ hasText: secondName });
        await expect(helmet).toContainText('Wolne sztuki: 4');
        await helmet.locator('.product-add-btn').click();
        await expect(helmet).toContainText('Wolne sztuki: 3');
        await expect(helmet.locator('.catalog-cart-link')).toContainText('W koszyku · 1 szt.');
        await custPage.locator('.cart-item').filter({ hasText: secondName }).getByRole('button', { name: 'Usuń' }).click();
        await expect(helmet).toContainText('Wolne sztuki: 4');
        await expect(helmet.locator('.catalog-cart-link')).toHaveCount(0);
        await expect(custPage.locator('.cart-item')).toHaveCount(1);
        await peer.close();
      });

      // Another buyer immediately opens the cart after selecting the hourly tariff.
      // The first saved state must already contain the rate, the return time and the hold.
      const mobile = await newTrackedContext(browser, testInfo, { viewport: { width: 390, height: 844 } });
      try {
        const phone = await mobile.newPage();
        await phone.goto(currentResults.href, { waitUntil: 'domcontentloaded' });
        await waitForCustomerPageReady(phone);
        const mobileCard = phone.locator('.product-mobile-card').filter({ hasText: productName });
        await expect(mobileCard).toContainText('Wolne sztuki: 3');
        await mobileCard.locator('.product-mobile-details-btn').click();
        await waitForCustomerPageReady(phone);
        // Compare both tariffs without shifting the pickup or return. Following
        // a price suggestion must not create another hold.
        const saving = phone.getByTestId('product-saving');
        await phone.getByTestId('product-tariff').selectOption('1');
        await expect(phone.getByTestId('product-hours')).toHaveValue('8');
        await expect(saving).toContainText('o 170,00 zł taniej');
        await saving.getByRole('button', { name: /taryfę dzienną za 150,00 zł/ }).click();
        await expect(phone.getByTestId('product-tariff')).toHaveValue('0');
        await expect(phone.getByTestId('product-return')).toHaveValue(dropoff);
        await phone.getByTestId('product-return').fill(pickup.replace('T09:00', 'T12:00'));
        await phone.getByTestId('product-return').press('Tab');
        await expect(saving).toContainText('o 30,00 zł taniej');
        await saving.getByRole('button', { name: /taryfę godzinową za 120,00 zł/ }).click();
        await expect(phone.getByTestId('product-hours')).toHaveValue('3');
        await expect(phone.getByTestId('product-pickup')).toHaveValue(pickup);
        await expect(saving).toHaveCount(0);
        expect(await holdsForThisProduct()).toBe('1');
        await phone.getByTestId('product-hours').fill('4');
        await phone.getByTestId('product-hours').press('Tab');
        await expect(phone.getByTestId('product-period-price')).toContainText('160,00 zł');
        await phone.getByTestId('product-hours').fill('3');
        await phone.getByTestId('product-hours').press('Tab');
        await expect(phone.getByTestId('product-period-price')).toContainText('120,00 zł');
        await expect(phone.getByTestId('product-return')).toHaveValue(pickup.replace('T09:00', 'T12:00'));
        await phone.locator('button.product-mobile-add').click();
        await expect(phone.getByTestId('product-reserved')).toContainText('W Twoim koszyku · 1 szt.');
        await phone.locator('a.product-mobile-cart-cta').click();
        await phone.waitForURL(/\/cart/);
        for (const reload of [false, true]) {
          if (reload) await phone.reload({ waitUntil: 'domcontentloaded' });
          await waitForCustomerPageReady(phone);
          await expect(phone.locator('.cart-mobile-hours')).toHaveValue('3');
          await expect(phone.locator('.cart-mobile-item-price')).toHaveText('40,00 zł/godz.');
          await expect(phone.locator('.cart-mobile-duration')).toHaveText('3 godz.');
          await expect(phone.locator('.cart-mobile-total')).toContainText('120,00 zł');
          await expect(phone.locator('.cart-hold-missing')).toHaveCount(0);
          await expect(phone.locator('.cart-mobile-deposit-row')).toContainText('36,00 zł');
          expect(await holdsForThisProduct()).toBe('2');
        }

        await test.step('Zmiana taryfy w koszyku nie skraca rezerwacji z trzech godzin do jednej', async () => {
          const tariff = phone.locator('.cart-mobile-select');
          const dates = phone.locator('.cart-mobile-date input');
          for (const [type, price] of [['0', '150,00 zł'], ['1', '120,00 zł']] as const) {
            await tariff.selectOption(type);
            await expect(phone.locator('.cart-mobile-total')).toContainText(price);
            await expect(dates.first()).toHaveValue(pickup);
            await expect(dates.last()).toHaveValue(pickup.replace('T09:00', 'T12:00'));
            await expect(phone.locator('.cart-hold-missing')).toHaveCount(0);
            expect(await holdsForThisProduct()).toBe('2');
          }
          await expect(phone.locator('.cart-mobile-hours')).toHaveValue('3');
        });

        const more = phone.getByRole('button', { name: `Zwiększ liczbę: ${productName}` });
        for (const amount of ['240,00 zł', '360,00 zł']) {
          await more.click();
          await expect(phone.locator('.cart-mobile-total')).toContainText(amount);
          await expect(phone.locator('.cart-hold-missing')).toHaveCount(0);
        }
        // The first browser still holds the fourth unit. A refusal must keep the
        // three confirmed units, their rate, and the original reservation IDs.
        const holdState = () => queryOracleScalar(
          `SELECT string_agg(h."Id"::text || ':' || h."Quantity"::text, ',' ORDER BY h."Id")
           FROM "ReservationHolds" h JOIN "Products" p ON p."Id" = h."ProductId" WHERE p."Sku" = '${productSku}'`,
        );
        const before = await holdState();
        await test.step('Powrót z koszyka do ostatnich trzech sztuk zachowuje godziny i rezerwację', async () => {
          await phone.locator('.cart-product-link').filter({ hasText: productName }).click();
          await phone.waitForURL(/\/products\/[0-9a-f-]{36}/i);
          await waitForCustomerPageReady(phone);
          expect(new URL(phone.url()).searchParams.get('tariff')).toBe('hourly');
          await expect(phone.getByTestId('product-hours')).toHaveValue('3');
          await expect(phone.getByTestId('product-reserved')).toContainText('W Twoim koszyku · 3 szt.');
          await expect(phone.locator('.booking-warning')).toHaveCount(0);
          await expect(phone.locator('.product-mobile-add')).toBeDisabled();
          await phone.locator('.product-mobile-cart-cta').click();
          await phone.waitForURL(/\/cart$/);
          await waitForCustomerPageReady(phone);
          await expect(phone.locator('.cart-mobile-total')).toContainText('360,00 zł');
          expect(await holdState()).toBe(before);
        });
        expect(before.split(',').map(s => s.split(':')[1]).sort()).toEqual(['1', '3']);
        await test.step('Kolejny klient sprawdza następny wolny dzień bez tworzenia blokady', async () => {
          const visitor = await newTrackedContext(browser, testInfo, { viewport: { width: 390, height: 844 } });
          try {
            const view = await visitor.newPage();
            await view.goto(await phone.locator('.cart-product-link').evaluate((link: HTMLAnchorElement) => link.href),
              { waitUntil: 'domcontentloaded' });
            await waitForCustomerPageReady(view);
            await expect(view.locator('.product-mobile-add')).toBeDisabled();
            const suggestion = view.getByTestId('product-next-window');
            await expect(suggestion).toContainText('120,00 zł za 1 szt.');
            await expect(suggestion).toContainText('Wolne sztuki: 4');
            const tomorrow = new Date(pickup.slice(0, 10) + 'T12:00:00Z');
            tomorrow.setUTCDate(tomorrow.getUTCDate() + 1);
            const date = tomorrow.toISOString().slice(0, 10);
            await suggestion.getByRole('link').click();
            await expect(view.getByTestId('product-pickup')).toHaveValue(date + 'T09:00');
            await expect(view.getByTestId('product-return')).toHaveValue(date + 'T12:00');
            await expect(view.getByTestId('product-hours')).toHaveValue('3');
            await expect(view.locator('.product-mobile-add')).toBeEnabled();
            await expect(view.getByTestId('product-period-price')).toContainText('120,00 zł');
            await expect(suggestion).toHaveCount(0);
            expect(await holdState()).toBe(before);
          } finally {
            await visitor.close();
          }
        });
        expectRefusal('hold.rebook.insufficient_stock');
        await more.click();
        await expect(phone.getByText(/Poprzednia rezerwacja pozostaje bez zmian/).first()).toBeVisible();
        await expect(phone.locator('.cart-mobile-total')).toContainText('360,00 zł');
        await expect(phone.locator('.cart-hold-missing')).toHaveCount(0);
        expect(await holdState()).toBe(before);
        await phone.reload({ waitUntil: 'domcontentloaded' });
        await waitForCustomerPageReady(phone);
        await expect(phone.locator('.cart-mobile-total')).toContainText('360,00 zł');
        await expect(phone.locator('.cart-mobile-hours')).toHaveValue('3');
        const phones = [{ width: 320, height: 568 }, { width: 667, height: 375 }];
        for (const viewport of phones) {
          await phone.setViewportSize(viewport);
          await expectReachable(phone.locator('.cart-mobile-date input').first());
          await expectReachable(phone.locator('.cart-mobile-hours'));
          await expectReachable(phone.locator('.cart-mobile-quantity button').first());
          await expectReachable(phone.locator('.cart-mobile-remove'));
        }
        await phone.locator('.cart-mobile-checkout').click();
        await phone.waitForURL(/\/checkout$/);
        await waitForCustomerPageReady(phone);
        await expect(phone.getByTestId('checkout-due')).toContainText('108,00 zł');
        await expect(phone.getByTestId('checkout-due')).toContainText('360,00 zł');
        for (const viewport of phones) {
          await phone.setViewportSize(viewport);
          for (const selector of [
            '#checkout-mobile-fullname', '#checkout-mobile-email', '#checkout-mobile-address',
            '#checkout-mobile-notes', '.checkout-tenant-legal-ack input', '.checkout-legal-ack input',
          ]) await expectReachable(phone.locator(selector));
          await expect(phone.locator('.checkout-mobile-submit')).toBeDisabled();
          expect(await phone.evaluate(() => document.documentElement.scrollWidth <= document.documentElement.clientWidth)).toBe(true);
        }
        // An invalid form must bring the next correction into view without creating a checkout.
        await phone.setViewportSize({ width: 390, height: 844 });
        await phone.locator('.checkout-tenant-legal-ack input').check();
        await phone.locator('.checkout-legal-ack input').check();
        const proceed = phone.locator('.checkout-mobile-submit');
        await expect(proceed).toBeEnabled();
        await proceed.click();
        const firstName = phone.locator('#checkout-mobile-fullname');
        await expect(firstName).toBeFocused();
        await expect(firstName).toBeInViewport({ ratio: 1 });
        await firstName.fill('Jan Testowy');
        await phone.locator('#checkout-mobile-email').fill('klient@example.test');
        const telephone = phone.locator('.phone-fields input[inputmode=tel]');
        await telephone.fill('12');
        await proceed.click();
        await expect(telephone).toBeFocused();
        await expect(telephone).toBeInViewport({ ratio: 1 });
        const error = phone.getByText('Sprawdź numer telefonu i kierunkowy kraju.', { exact: true });
        await expect(error).toBeVisible();
        await telephone.fill('600 700 800');
        await expect(error).toBeHidden();
        await expect(phone).toHaveURL(/\/checkout$/);
        expect(await holdState()).toBe(before);
      } finally {
        await mobile.close();
      }

      await custPage.goto('/checkout', { waitUntil: 'domcontentloaded' });
      await custPage.locator('[data-sr-interactive="true"]').first().waitFor({ state: 'attached', timeout: 15_000 });
      await expect(custPage.locator('.checkout-items-card')).toContainText(productName, { timeout: 15_000 });
      await expect(custPage.locator('.checkout-summary')).toContainText(/Depozyt/i, { timeout: 15_000 });

      // 4. Rejestracja konta klienta z przełącznikiem widoczności hasła i akceptacją regulaminu
      await custPage.goto('/register', { waitUntil: 'domcontentloaded' });
      await custPage.locator('[data-sr-interactive="true"]').first().waitFor({ state: 'attached', timeout: 15_000 });
      await custPage.locator('#register-full-name').fill('Marek Testowy');
      await custPage.locator('#register-email').fill(`klient.journey.${suffix.toLowerCase()}@example.test`);
      await custPage.locator('#register-password').fill('BezpieczneHasloKlienta19!');
      await custPage.locator('#register-password-confirmation').fill('BezpieczneHasloKlienta19!');

      const pwdToggle = custPage.locator('button.register-password-toggle').first();
      await pwdToggle.click();
      await expect(custPage.locator('#register-password')).toHaveAttribute('type', 'text');

      await custPage.locator('#register-accept-terms').check();
      await custPage.locator('button.register-button').click();
      await expect(custPage.locator('body')).toContainText(/Konto zostało utworzone/i, { timeout: 15_000 });
    } finally {
      await customerCtx.close();
    }
  });
});
