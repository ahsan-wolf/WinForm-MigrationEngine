import { expect, test } from '@playwright/test';

test('controlled textbox and button keep React state in sync', async ({ page }) => {
  await page.goto('/');

  await page.getByRole('textbox', { name: 'Customer name' }).fill('Ada');
  await page.getByRole('button', { name: 'Save' }).click();

  await expect(page.getByLabel('Save status')).toHaveText('Saved: Ada');
});
