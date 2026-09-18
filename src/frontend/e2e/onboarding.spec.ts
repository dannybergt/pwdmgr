import { expect, test, type BrowserContext, type Page, type Request, type Response } from "@playwright/test";

/**
 * Onboarding path 1 against a running compose stack (ADR-0010, post-MVP slice #13): the seeded
 * tenant admin creates a user through the Admin page → copies the one-time password → a second
 * browser context signs in as that user → one wrong current-password attempt (stays on the
 * page) → forced password change → unlock screen (enrolment, since the user has no keyring
 * yet). A route interceptor over both contexts proves the one-time password appears exactly
 * once in a response body and travels in no request except `/auth/login` (the user's very
 * first sign-in, where it *is* the login password) and `/auth/password` (the change itself,
 * where it *is* the correct current password) — see TESTING.md for the run recipe (unique
 * e-mail per run because the compose volume persists).
 */
const baseUrl = process.env.E2E_BASE_URL ?? "https://localhost:8443";
const tenant = process.env.E2E_TENANT ?? "dev";
const adminEmail = process.env.E2E_EMAIL ?? "admin@dev.local";
// Must equal SEED_ADMIN_PASSWORD from infra/compose/.env (CI passes it through).
const adminPassword = process.env.E2E_PASSWORD ?? "dev-only-admin-password";
const bobEmail = `bob+${Date.now()}@example.test`;
const bobNewPassword = `e2e forced change passphrase ${Date.now()}`;

test.use({ baseURL: baseUrl });

function watchRequests(page: Page, into: Request[]): void {
  page.on("request", (request) => {
    if (request.url().includes("/api/")) {
      into.push(request);
    }
  });
}

// Every body read is kept as a pending promise so the assertions below can await them all:
// a response that arrives late (the /auth/me re-read, the keyring load) must not be missed.
function watchResponseBodies(page: Page, into: string[], pending: Promise<void>[]): void {
  page.on("response", (response: Response) => {
    if (!response.url().includes("/api/")) {
      return;
    }
    pending.push(
      response.text().then(
        (body) => {
          into.push(body);
        },
        () => undefined
      )
    );
  });
}

async function login(page: Page, email: string, password: string) {
  await page.goto("/login");
  await page.getByLabel("Tenant").fill(tenant);
  await page.getByLabel("E-mail").fill(email);
  await page.getByLabel("Password").fill(password);
  await page.getByRole("button", { name: "Sign in" }).click();
}

test("admin creates a user; the user is forced to change their one-time password before anything else", async ({ browser }) => {
  const adminContext = await browser.newContext();
  const adminPage = await adminContext.newPage();
  const adminRequests: Request[] = [];
  const adminResponseBodies: string[] = [];
  watchRequests(adminPage, adminRequests);
  const adminPending: Promise<void>[] = [];
  watchResponseBodies(adminPage, adminResponseBodies, adminPending);

  await login(adminPage, adminEmail, adminPassword);
  // Either enrolment or unlock, depending on prior e2e runs against this volume — the Admin
  // link is present on both (UnlockPage nav link, slice #13).
  await expect(adminPage.getByRole("heading", { name: /Create your vault passphrase|Unlock your vault/ })).toBeVisible({ timeout: 15_000 });
  await adminPage.getByRole("button", { name: "Admin" }).click();
  await expect(adminPage.getByRole("heading", { name: "Users", exact: true })).toBeVisible({ timeout: 15_000 });

  await adminPage.getByLabel("E-mail").fill(bobEmail);
  await adminPage.getByLabel("Display name").fill("Bob E2E");
  await adminPage.getByRole("button", { name: "Create" }).click();

  const onceVisible = adminPage.getByTestId("one-time-password");
  await expect(onceVisible).toBeVisible({ timeout: 15_000 });
  const oneTimePassword = (await onceVisible.textContent())?.trim() ?? "";
  expect(oneTimePassword.length).toBeGreaterThanOrEqual(20);
  // The e-mail also appears in the "Shown once — …" hint next to the password; assert on the list row.
  await expect(adminPage.getByRole("list", { name: "Users" }).getByRole("listitem").filter({ hasText: bobEmail })).toBeVisible();

  await adminPage.getByRole("button", { name: "Done" }).click();
  await expect(adminPage.getByTestId("one-time-password")).toHaveCount(0);

  // --- second context: the newly created user signs in for the first time ---
  const bobContext: BrowserContext = await browser.newContext();
  const bobPage = await bobContext.newPage();
  const bobRequests: Request[] = [];
  const bobResponseBodies: string[] = [];
  watchRequests(bobPage, bobRequests);
  const bobPending: Promise<void>[] = [];
  watchResponseBodies(bobPage, bobResponseBodies, bobPending);
  const consoleErrors: string[] = [];
  bobPage.on("console", (message) => {
    if (message.type() === "error") {
      consoleErrors.push(message.text());
    }
  });

  await login(bobPage, bobEmail, oneTimePassword);
  await expect(bobPage.getByRole("heading", { name: "Set a new password" })).toBeVisible({ timeout: 15_000 });

  // One wrong attempt first: server 400, inline error, still on the same page.
  await bobPage.getByLabel("Current password").fill("definitely the wrong password");
  await bobPage.getByLabel("New password", { exact: true }).fill(bobNewPassword);
  await bobPage.getByLabel("Repeat new password").fill(bobNewPassword);
  await bobPage.getByRole("button", { name: "Change password" }).click();
  await expect(bobPage.getByRole("alert")).toHaveText("Current password is incorrect.", { timeout: 15_000 });
  await expect(bobPage.getByRole("heading", { name: "Set a new password" })).toBeVisible();

  await bobPage.getByLabel("Current password").fill(oneTimePassword);
  await bobPage.getByLabel("New password", { exact: true }).fill(bobNewPassword);
  await bobPage.getByLabel("Repeat new password").fill(bobNewPassword);
  await bobPage.getByRole("button", { name: "Change password" }).click();

  await expect(bobPage.getByRole("heading", { name: /Create your vault passphrase|Unlock your vault/ })).toBeVisible({ timeout: 20_000 });
  expect(consoleErrors.filter((line) => !/status of 40[014]/.test(line))).toEqual([]);

  // --- the one-time password: exactly one response body, and no request except the two where
  //     it legitimately plays the role of "the current login password" ---
  await Promise.allSettled([...adminPending, ...bobPending]);
  const allRequests = [...adminRequests, ...bobRequests];
  const allResponseBodies = [...adminResponseBodies, ...bobResponseBodies];
  const responsesWithPassword = allResponseBodies.filter((body) => body.includes(oneTimePassword));
  // Assert on the count, not the array: a failure must not print response bodies into the CI log.
  expect(responsesWithPassword.length).toBe(1);

  for (const request of allRequests) {
    const body = request.postData() ?? "";
    if (body.includes(oneTimePassword)) {
      expect([`${baseUrl}/api/v1/auth/login`, `${baseUrl}/api/v1/auth/password`]).toContain(request.url());
    }
    expect(request.url()).not.toContain(oneTimePassword);
    expect(Object.values(request.headers()).join("\n")).not.toContain(oneTimePassword);
  }

  await adminContext.close();
  await bobContext.close();
});
