import { defineConfig, devices } from '@playwright/test';

// 683 (audit 2026-11-26, O01-18): the suite used to aim at production when IPRO_BASE_URL was not set.
// The host is now named every time: staging, a local run, or production on purpose.
const baseURL = (process.env.IPRO_BASE_URL || '').trim();
if (!baseURL) {
  throw new Error(
    'Set IPRO_BASE_URL to the site to test, for example http://localhost:5100 or the staging address. ' +
    'There is no default: nothing runs against production unless you name it.');
}

export default defineConfig({
  testDir: './tests',
  fullyParallel: true,
  retries: process.env.CI ? 1 : 0,
  reporter: [['html', { open: 'never' }]],
  use: {
    baseURL,
    trace: 'on-first-retry',
    screenshot: 'only-on-failure',
  },
  projects: [
    { name: 'chromium', use: { ...devices['Desktop Chrome'] } },
  ],
});
