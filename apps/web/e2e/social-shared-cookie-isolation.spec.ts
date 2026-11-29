import { randomUUID } from "node:crypto";
import { test, expect, registerInUi, E2E_PASSWORD } from "./fixtures";

for (const transport of ["storage", "broadcast"] as const) {
  test(`a mounted Social tab hides its old draft when another tab changes the shared cookie (${transport})`, async ({ context, page }) => {
    test.setTimeout(90_000);
    const second = await context.newPage();
    const configure = (mode: typeof transport) => {
      if (mode === "storage") {
        Object.defineProperty(window, "BroadcastChannel", { configurable: true, value: undefined });
      } else {
        const original = Storage.prototype.setItem;
        Storage.prototype.setItem = function (key, value) {
          if (key === "taslim:auth-session-change") throw new DOMException("Storage denied", "SecurityError");
          return original.call(this, key, value);
        };
      }
    };
    await Promise.all([page.addInitScript(configure, transport), second.addInitScript(configure, transport)]);
    const id = randomUUID();
    const userA = { displayName: "Social owner A", email: `social-a-${id}@example.test`, password: E2E_PASSWORD };
    const userB = { displayName: "Social owner B", email: `social-b-${id}@example.test`, password: E2E_PASSWORD };
    await registerInUi(page, userA);
    await page.goto("/create/social");
    const prompt = page.locator("#social-prompt");
    await expect(prompt).toBeVisible();
    await expect(page.locator(".profile-name")).toHaveText(userA.displayName);
    await prompt.fill("Synthetic private draft belonging to account A");

    let release!: () => void;
    let signal!: () => void;
    const requested = new Promise<void>(resolve => { signal = resolve; });
    const paused = new Promise<void>(resolve => { release = resolve; });
    await page.route("**/api/auth/me", async (route) => {
      signal();
      await paused;
      await route.continue();
    });
    try {
      await registerInUi(second, userB);
      await Promise.race([
        requested,
        new Promise<never>((_, reject) => setTimeout(() => reject(new Error("Other tab did not revalidate its shared session")), 10_000)),
      ]);
      await expect(prompt).toBeHidden();
    } finally {
      release();
      await page.unrouteAll({ behavior: "wait" });
    }

    await expect(page.locator(".profile-name")).toHaveText(userB.displayName);
    await expect(prompt).toBeVisible();
    await expect(page.locator("body")).not.toContainText("Synthetic private draft belonging to account A");
    await expect(page.locator("#social-prompt")).not.toHaveValue("Synthetic private draft belonging to account A");
    await second.close();
  });
}

test("a focus recheck keeps an unfinished Social draft hidden through failure and restores it after retry", async ({ page }) => {
  test.setTimeout(90_000);
  const id = randomUUID();
  await registerInUi(page, {
    displayName: "Social draft owner",
    email: `social-return-${id}@example.test`,
    password: E2E_PASSWORD,
  });
  await page.goto("/create/social");
  const prompt = page.locator("#social-prompt");
  await expect(prompt).toBeVisible();
  await expect(page.locator(".profile-name")).toHaveText("Social draft owner");
  await prompt.fill("Unfinished synthetic draft");

  let release!: () => void;
  const paused = new Promise<void>(resolve => { release = resolve; });
  await page.route("**/api/auth/me", async (route) => {
    await paused;
    await route.fulfill({ status: 503, contentType: "application/json", body: "{}" });
  });
  try {
    const recheck = page.waitForRequest("**/api/auth/me", { timeout: 10_000 });
    // Headless Chromium can leave every target focused. Deliver the browser's
    // focus event directly; the real AuthProvider, HTTP request and mask run.
    await page.evaluate(() => window.dispatchEvent(new FocusEvent("focus")));
    await recheck;
    await expect(prompt).toBeHidden();
    release();
    await expect(page.getByText("Unable to verify your session. Please try again.")).toBeVisible();
    await expect(prompt).toBeHidden();
  } finally {
    release();
    await page.unrouteAll({ behavior: "wait" });
  }
  // Retry reads the real signed-in identity from the API.
  await page.getByRole("button", { name: "Retry", exact: true }).click();
  await expect(prompt).toBeVisible();
  await expect(prompt).toHaveValue("Unfinished synthetic draft");
});
