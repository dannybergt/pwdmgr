import { expect, request, test, type Page, type Request as PageRequest } from "@playwright/test";

/**
 * Sharing golden path against a running compose stack (E2E_BASE_URL, default https://localhost:8443):
 * an admin (the dev seed user, promoted to TenantAdmin by slice #11) creates a fresh colleague
 * "bob" and bob replaces the one-time password — both over the API (#11 request context; there
 * is no forced-change screen in the web client yet, that lands with slice #13). Then, in the
 * browser: alice creates a shared vault, looks bob up, compares fingerprints and shares the
 * vault with him as a Viewer, stores a marker secret; bob (a second, independent browser
 * context) signs in, enrols his own keyring, and — only after a fresh unlock that re-fetches the
 * vault list — sees the shared vault and reads the marker, but has no write controls; alice then
 * revokes his access and his next unlock no longer lists it. A route interceptor proves neither
 * the marker nor either passphrase ever left the browser.
 */
const baseUrl = process.env.E2E_BASE_URL ?? "https://localhost:8443";
const tenant = process.env.E2E_TENANT ?? "dev";
const aliceEmail = process.env.E2E_EMAIL ?? "admin@dev.local";
// Must equal SEED_ADMIN_PASSWORD from infra/compose/.env (CI passes it through).
const aliceLoginPassword = process.env.E2E_PASSWORD ?? "dev-only-admin-password";
// Deterministic so repeated runs against the same dev database can unlock alice's vault again.
const alicePassphrase = process.env.E2E_PASSPHRASE ?? "e2e dev-seed passphrase 2026";

const stamp = Date.now();
const bobEmail = `e2e.bob+${stamp}@example.test`;
const bobLoginPassword = `e2e bob login password ${stamp}`;
const bobPassphrase = `e2e bob vault passphrase ${stamp}`;
const sharedVaultName = `Team ${stamp}`;
const secretName = `e2e shared secret ${stamp}`;
const marker = `MARKER-${stamp}-shared-secret`;

test.use({ baseURL: baseUrl });

function watchRequests(page: Page): PageRequest[] {
  const requests: PageRequest[] = [];
  page.on("request", (req) => {
    if (req.url().includes("/api/")) {
      requests.push(req);
    }
  });
  return requests;
}

async function login(page: Page, email: string, password: string) {
  await page.goto("/login");
  await page.getByLabel("Tenant").fill(tenant);
  await page.getByLabel("E-mail").fill(email);
  await page.getByLabel("Password").fill(password);
  await page.getByRole("button", { name: "Sign in" }).click();
}

async function enrolVault(page: Page, passphrase: string) {
  await expect(page.getByRole("heading", { name: "Create your vault passphrase" })).toBeVisible({ timeout: 15_000 });
  await page.getByLabel("Passphrase", { exact: true }).fill(passphrase);
  await page.getByLabel("Repeat passphrase").fill(passphrase);
  await page.getByRole("button", { name: "Create vault" }).click();
  await expect(page.getByRole("heading", { name: "Secrets" })).toBeVisible({ timeout: 30_000 });
}

async function unlockVault(page: Page, passphrase: string) {
  await expect(page.getByRole("heading", { name: "Unlock your vault" })).toBeVisible({ timeout: 15_000 });
  await page.getByLabel("Passphrase", { exact: true }).fill(passphrase);
  await page.getByRole("button", { name: "Unlock" }).click();
  await expect(page.getByRole("heading", { name: "Secrets" })).toBeVisible({ timeout: 30_000 });
}

function fingerprintText(raw: string | null, prefix: string): string {
  return (raw ?? "").replace(prefix, "").trim();
}

test("sharing: create → share after comparing fingerprints → recipient reads as Viewer → owner revokes", async ({ browser }) => {
  // --- setup over the API: admin creates bob, bob replaces the one-time password (slice #11) ---
  const adminApi = await request.newContext({ baseURL: baseUrl, ignoreHTTPSErrors: true });
  const aliceLogin = await adminApi.post("/api/v1/auth/login", { data: { tenantSlug: tenant, email: aliceEmail, password: aliceLoginPassword } });
  expect(aliceLogin.ok(), await aliceLogin.text()).toBeTruthy();
  const createBob = await adminApi.post("/api/v1/admin/users", { data: { email: bobEmail, displayName: "Bob", role: "user" } });
  expect(createBob.ok(), await createBob.text()).toBeTruthy();
  const created = (await createBob.json()) as { id: string; initialPassword: string };
  await adminApi.dispose();

  const bobApi = await request.newContext({ baseURL: baseUrl, ignoreHTTPSErrors: true });
  const bobLogin = await bobApi.post("/api/v1/auth/login", { data: { tenantSlug: tenant, email: bobEmail, password: created.initialPassword } });
  expect(bobLogin.ok(), await bobLogin.text()).toBeTruthy();
  const bobChange = await bobApi.post("/api/v1/auth/password", { data: { currentPassword: created.initialPassword, newPassword: bobLoginPassword } });
  expect(bobChange.ok(), await bobChange.text()).toBeTruthy();
  await bobApi.dispose();

  // --- bob, browser context 1: sign in → enrol (his own keyring must exist before alice can look him up, ADR-0011) ---
  const bobContext = await browser.newContext({ ignoreHTTPSErrors: true });
  const bobPage = await bobContext.newPage();
  const bobRequests = watchRequests(bobPage);
  await login(bobPage, bobEmail, bobLoginPassword);
  await enrolVault(bobPage, bobPassphrase);
  const bobFingerprint = fingerprintText(await bobPage.getByTestId("own-fingerprint").textContent(), "Your fingerprint:");
  expect(bobFingerprint).toMatch(/^[0-9a-f]{4}( [0-9a-f]{4}){7}$/);

  // --- alice, browser context 2: sign in → enrol or unlock → new shared vault → share with bob ---
  const aliceContext = await browser.newContext({ ignoreHTTPSErrors: true });
  const alicePage = await aliceContext.newPage();
  const aliceRequests = watchRequests(alicePage);
  await login(alicePage, aliceEmail, aliceLoginPassword);
  const aliceHeading = alicePage.getByRole("heading", { name: /Create your vault passphrase|Unlock your vault/ });
  await expect(aliceHeading).toBeVisible({ timeout: 15_000 });
  if ((await aliceHeading.textContent())?.startsWith("Create")) {
    await enrolVault(alicePage, alicePassphrase);
  } else {
    await unlockVault(alicePage, alicePassphrase);
  }

  await alicePage.getByRole("button", { name: "New shared vault" }).click();
  await alicePage.getByLabel("Vault name").fill(sharedVaultName);
  await alicePage.getByRole("button", { name: "Create" }).click();
  // The new vault becomes active automatically (session.addVault); the Owner-only sharing form
  // for it only renders once that switch has happened.
  await expect(alicePage.getByLabel("E-mail")).toBeVisible({ timeout: 15_000 });

  await alicePage.getByLabel("E-mail").fill(bobEmail);
  await alicePage.getByRole("button", { name: "Look up" }).click();
  await expect(alicePage.getByText("Bob (")).toBeVisible({ timeout: 15_000 });
  const aliceSeenFingerprint = fingerprintText(await alicePage.getByTestId("candidate-fingerprint").textContent(), "Fingerprint:");
  expect(aliceSeenFingerprint).toBe(bobFingerprint);

  await alicePage.getByLabel("Role", { exact: true }).selectOption("viewer");
  await alicePage.getByRole("button", { name: "Share", exact: true }).click();
  // One list item per member; the e-mail also appears in the row's role-select label.
  await expect(alicePage.getByRole("list", { name: "Members" }).getByRole("listitem").filter({ hasText: bobEmail })).toBeVisible({ timeout: 15_000 });

  await alicePage.getByLabel("Name", { exact: true }).fill(secretName);
  await alicePage.getByLabel("Username").fill("shared-owner");
  await alicePage.getByLabel("Password", { exact: true }).fill(marker);
  await alicePage.getByRole("button", { name: "Save" }).click();
  await expect(alicePage.getByRole("list", { name: "Secrets" }).getByText(secretName)).toBeVisible({ timeout: 15_000 });

  // --- bob: only a fresh unlock re-fetches /vaults, so the newly shared vault was invisible until now ---
  await bobPage.reload();
  await unlockVault(bobPage, bobPassphrase);
  await bobPage.getByLabel("Vault").selectOption({ label: sharedVaultName });
  await expect(bobPage.getByRole("list", { name: "Secrets" }).getByText(secretName)).toBeVisible({ timeout: 15_000 });
  // Viewer: no create-secret form.
  await expect(bobPage.getByRole("button", { name: "Save" })).toHaveCount(0);
  await bobPage.getByRole("list", { name: "Secrets" }).getByRole("button", { name: secretName }).click();
  await bobPage.getByRole("button", { name: "Reveal" }).click();
  await expect(bobPage.getByTestId("password-value")).toHaveText(marker);

  // Nothing sensitive on the wire on either side: no request body or URL carries the marker or
  // either vault passphrase.
  for (const req of [...aliceRequests, ...bobRequests]) {
    const body = req.postData() ?? "";
    expect(body, req.url()).not.toContain(marker);
    expect(body, req.url()).not.toContain(alicePassphrase);
    expect(body, req.url()).not.toContain(bobPassphrase);
    expect(req.url()).not.toContain(marker);
  }

  // --- alice revokes bob's access; his next unlock no longer lists the vault ---
  await alicePage.getByRole("button", { name: "Remove" }).click();
  await expect(alicePage.getByText(bobEmail)).toHaveCount(0, { timeout: 15_000 });

  await bobPage.reload();
  await unlockVault(bobPage, bobPassphrase);
  await expect(bobPage.getByLabel("Vault")).toHaveCount(0, { timeout: 15_000 });
  await expect(bobPage.getByText(sharedVaultName)).toHaveCount(0);

  await aliceContext.close();
  await bobContext.close();
});
