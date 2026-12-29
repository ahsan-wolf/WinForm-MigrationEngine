import { expect, test } from '@playwright/test';

test('sorts rows by clicking a generic grid column header', async ({ page }) => {
  await page.goto('/');

  await page.getByRole('columnheader', { name: 'Name' }).click();
  await page.getByRole('columnheader', { name: 'Name' }).click();

  await expect(page.getByRole('row').nth(1)).toContainText('Gamma');
});

test('selection and cell-click events reach the React page model', async ({ page }) => {
  await page.goto('/');

  await page.getByRole('gridcell', { name: 'Beta', exact: true }).click();

  await expect(page.getByLabel('Selection status')).toHaveText('Selected: Beta');
  await expect(page.getByLabel('Cell status')).toHaveText('Cell: Beta / name');
});

test('keyboard navigation selects rows in the generic grid', async ({ page }) => {
  await page.goto('/');

  const grid = page.locator('#orders-grid');
  await grid.focus();
  await grid.press('ArrowDown');
  await grid.press('ArrowDown');

  await expect(page.getByLabel('Selection status')).toHaveText('Selected: Beta');
});

test('editable cells commit their value back to the page model', async ({ page }) => {
  await page.goto('/');

  await page.getByRole('gridcell', { name: 'Alpha', exact: true }).dblclick();
  const editor = page.locator('.wf-grid-edit');
  await editor.fill('Revised');
  await editor.press('Enter');

  await expect(page.getByRole('gridcell', { name: 'Revised', exact: true })).toBeVisible();
});

test('paging shows the next set of rows', async ({ page }) => {
  await page.goto('/');

  await page.getByRole('navigation', { name: 'Pages' }).getByRole('button', { name: 'Next page' }).click();

  await expect(page.getByRole('gridcell', { name: 'Gamma', exact: true })).toBeVisible();
  await expect(page.getByRole('gridcell', { name: 'Alpha', exact: true })).toHaveCount(0);
});
