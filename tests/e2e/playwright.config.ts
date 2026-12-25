import { defineConfig, devices } from '@playwright/test';
import { kombajnBaseUrl } from './kombajn-fixture.mjs';

/**
 * Konfiguracja Playwright dla SportRentalHybrid (Kombajn QA gate + uruchomienia lokalne na syntetycznych danych).
 * Nigdy nie łączymy się z produkcją — adres pochodzi z KOMBAJN_BASE_URL (bramka) lub E2E_BASE_URL (lokalna instancja testowa).
 */
const out = process.env.E2E_OUTPUT ?? './test-results';
const baseURL = kombajnBaseUrl(process.env.E2E_BASE_URL ?? 'http://127.0.0.1:5001');

export default defineConfig({
  testDir: './specs',
  outputDir: `${out}/artifacts`,
  fullyParallel: false,
  retries: 0,
  workers: Number(process.env.KOMBAJN_WORKERS ?? 1),
  timeout: 60_000,

  metadata: {
    kombajnRunId: process.env.KOMBAJN_RUN_ID,
  },

  reporter: [
    ['html', { outputFolder: `${out}/html`, open: 'never' }],
    ['line'],
    ['json', { outputFile: `${out}/results.json` }],
  ],

  use: {
    baseURL,
    headless: true,
    ignoreHTTPSErrors: true,
    screenshot: 'only-on-failure',
    video: 'off',
    trace: 'off',
    actionTimeout: 15_000,
    navigationTimeout: 30_000,
    locale: 'pl-PL',
    timezoneId: 'Europe/Warsaw',
  },

  projects: [
    {
      name: 'chromium',
      use: { ...devices['Desktop Chrome'], viewport: { width: 1440, height: 900 } },
      testIgnore: [
        /visual-regression\.spec\.ts/,
        /cross-browser\.spec\.ts/,
        /mobile-audit-adhoc\.spec\.ts/,
        /stress-resilience\.spec\.ts/,
        /performance\.spec\.ts/,
        /a11y-deep\.spec\.ts/,
      ],
    },
    {
      name: 'desktop',
      use: { ...devices['Desktop Chrome'], viewport: { width: 1440, height: 900 } },
      testIgnore: [/cross-browser\.spec\.ts/, /mobile-audit-adhoc\.spec\.ts/],
      grepInvert: /Visual regression — mobile baselines/,
    },
    {
      name: 'mobile',
      use: { ...devices['iPhone 14'] },
      testMatch: /(?:mobile-(?:viewport|audit-adhoc)|visual-regression)\.spec\.ts/,
      grepInvert: /Visual regression — desktop baselines/,
    },
    {
      name: 'desktop-chromium',
      use: { ...devices['Desktop Chrome'], viewport: { width: 1440, height: 900 } },
      testMatch: /(?:cross-browser|catalog-dates)\.spec\.ts/,
    },
    {
      name: 'desktop-firefox',
      use: { ...devices['Desktop Firefox'], viewport: { width: 1440, height: 900 } },
      testMatch: /(?:cross-browser|catalog-dates)\.spec\.ts/,
    },
    {
      name: 'desktop-webkit',
      use: { ...devices['Desktop Safari'], viewport: { width: 1440, height: 900 } },
      testMatch: /(?:cross-browser|catalog-dates)\.spec\.ts/,
    },
  ],

  expect: {
    timeout: 15_000,
  },
});
