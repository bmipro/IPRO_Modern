import { test, expect } from '@playwright/test';

// Read-only checks against the public/unauthenticated surface.
// They need no credentials and change nothing on the site named in IPRO_BASE_URL.

// 683 (audit 2026-11-26, O01-18): this test opened "/" and expected the sign-in page. "/" serves the
// marketing home page now, so the test failed after every release for a reason that was not the release.
test('agent login page loads', async ({ page }) => {
  await page.goto('/Account/Login');
  await expect(page).toHaveTitle(/IPRO - Agent Login/);
  await expect(page.locator('input[name="username"]')).toBeVisible();
  await expect(page.locator('input[name="password"]')).toBeVisible();
});

test('registration page loads', async ({ page }) => {
  await page.goto('/Account/Register');
  await expect(page.locator('form')).toBeVisible();
});

test('unsubscribe page handles an invalid token gracefully', async ({ page }) => {
  await page.goto('/Newsletter/Unsubscribe?token=not-a-real-token');
  await expect(page.getByText(/not valid/i)).toBeVisible();
});
