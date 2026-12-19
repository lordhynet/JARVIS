const { test, expect } = require('@playwright/test');

// ADR 0094 slice 1: the Gmail card in Connections and the static sign-in return page. Nothing here reaches Google: the configured flow
// replaces Core's mail routes, and "Google" redirects straight back to /mail-callback.html.
const STATE = 'A'.repeat(20) + '-_' + 'b'.repeat(21);

async function connect(page) {
  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill('browser-test-only-key');
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: 'Connections', exact: true }).click();
  return page.locator('#gmail');
}

test('without Google settings the card says Gmail is not set up', async ({ page }) => {
  const card = await connect(page);
  await expect(card).toContainText('Gmail isn\'t set up on this Core.');
  await expect(card.getByRole('button', { name: 'Connect Gmail', exact: true })).toHaveCount(0);
});

test('the owner connects an account through the return page, unlocking again when owner access expired', async ({ page, context }) => {
  page.on('dialog', dialog => dialog.accept());
  let accounts = []; const completions = [];
  const account = { id: '11111111-1111-1111-1111-111111111111', provider: 'google', label: '<b>Jobs</b>', address: 'jobs@example.com',
    scopes: ['https://www.googleapis.com/auth/gmail.readonly'], canSend: false, state: 'connected', connectedAt: new Date().toISOString(), updatedAt: new Date().toISOString(), revision: 1 };
  await page.route('**/api/mail/status', route => route.fulfill({ json: { configured: true, problem: null, maxAccounts: 3, accounts } }));
  await page.route('**/api/mail/google/sign-in', route => route.fulfill({ json: {
    authorizationUrl: new URL(`/mail-callback.html?code=fixture-code&state=${STATE}&scope=x`, page.url()).toString(), expiresAt: new Date(Date.now() + 600000).toISOString() } }));
  await page.route('**/api/mail/google/complete', route => {
    completions.push({ body: route.request().postDataJSON(), epoch: route.request().headers()['x-jarvis-data-epoch'] });
    if (completions.length === 1) return route.fulfill({ status: 403, json: { error: 'Owner access expired.' } });
    accounts = [account]; return route.fulfill({ json: account });
  });
  await page.route('**/api/mail/accounts/*/disconnect', route => {
    accounts = []; return route.fulfill({ json: { accountId: account.id, label: account.label, disconnectedAt: new Date().toISOString(), revocation: 'unconfirmed',
      advice: 'Google didn\'t confirm that JARVIS\'s access was removed. Check https://myaccount.google.com/permissions and remove JARVIS there.' } });
  });

  const card = await connect(page);
  await expect(card).toContainText('No Gmail accounts connected.');
  await card.getByLabel('Label for the account').fill('<b>Jobs</b>');
  await card.getByRole('button', { name: 'Connect Gmail', exact: true }).click();
  const link = card.getByRole('link', { name: 'Continue to Google' });
  await expect(link).toHaveAttribute('rel', 'noopener noreferrer'); await expect(link).toHaveAttribute('target', '_blank');

  // "Google" returns to the static page, which removes the code from its address and hands it to this tab.
  const [returned] = await Promise.all([context.waitForEvent('page'), link.click()]);
  await expect(returned.locator('#status')).toContainText('Handed back to JARVIS');
  expect(new URL(returned.url()).search).toBe('');
  await returned.close();

  // Owner access had expired: the code waits until the owner chooses to finish.
  await expect(card).toContainText('Owner access expired while you were at Google.');
  await card.getByRole('button', { name: 'Finish connecting', exact: true }).click();
  await expect(card).toContainText('Connected jobs@example.com read-only');
  expect(completions.map(c => c.body)).toEqual([{ code: 'fixture-code', state: STATE }, { code: 'fixture-code', state: STATE }]);
  expect(completions.every(c => /^\d+$/.test(c.epoch))).toBeTruthy();
  const item = card.locator('[data-mail-account]'); await expect(item).toContainText('<b>Jobs</b> · jobs@example.com'); await expect(item).toContainText('Connected read-only.');

  // Disconnecting when Google doesn't confirm says how to remove access by hand.
  await item.getByRole('button', { name: 'Disconnect', exact: true }).click();
  await expect(card).toContainText('myaccount.google.com/permissions'); await expect(card.locator('[data-mail-account]')).toHaveCount(0);
  await page.evaluate(() => document.getElementById('disconnect').click()); await expect(card).toHaveText('');
});

test('the return page ignores a visit that is not a sign-in and still clears its address', async ({ page }) => {
  await page.goto('/mail-callback.html?code=only-a-code');
  await expect(page.locator('#status')).toContainText('This page only finishes a Gmail sign-in started in JARVIS.');
  expect(new URL(page.url()).search).toBe('');
});

test('connecting while Connections is already open loads the Gmail card', async ({ page }) => {
  await page.route('**/api/mail/status', route => route.fulfill({ json: { configured: true, problem: null, maxAccounts: 3, accounts: [] } }));
  await page.goto('/');
  await page.getByRole('button', { name: 'Connections', exact: true }).click();
  await page.getByLabel('API key', { exact: true }).fill('browser-test-only-key');
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  const card = page.locator('#gmail');
  await expect(card).toContainText('No Gmail accounts connected.');
  await expect(card.getByRole('button', { name: 'Connect Gmail', exact: true })).toBeVisible();
});

test('a refused Connect Gmail explains why inside the Gmail card', async ({ page }) => {
  await page.route('**/api/mail/status', route => route.fulfill({ json: { configured: true, problem: null, maxAccounts: 3, accounts: [] } }));
  await page.route('**/api/mail/google/sign-in', route => route.fulfill({ status: 403,
    json: { error: 'Connect Gmail from an enrolled owner browser. Enroll this browser under Connections first.' } }));
  const card = await connect(page);
  await card.getByLabel('Label for the account').fill('personal');
  await card.getByRole('button', { name: 'Connect Gmail', exact: true }).click();
  await expect(card).toContainText('Connect Gmail from an enrolled owner browser.');
});
