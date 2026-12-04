import { test, expect, type Page } from "@playwright/test";
import type { AuthResponse } from "../src/lib/api";

const path = "/account/confirm-admin-email";
const token = "example_confirmation-token";

const session: AuthResponse = {
  user: {
    id: "example-user", email: "admin@example.test", displayName: "Test Admin",
    personalWorkspaceId: "workspace", createdAt: "2026-01-01T00:00:00Z",
    preferredLanguage: "en", defaultGenerationLanguage: "en", timeZone: "UTC",
    outputPreference: "balanced", includeSourceLinks: false,
    onboardingCompletedAt: null, onboardingIntent: null, isAdmin: false,
  },
  personalWorkspace: { id: "workspace", name: "Personal", slug: "personal", type: "Personal", role: "Owner" },
};

async function mockSession(page: Page, signedIn: boolean, valid: boolean = true) {
  const submissions: { body: unknown; csrf?: string }[] = [];
  let confirmed = false;
  await page.route("**/api/**", async (route) => {
    const request = route.request();
    const endpoint = new URL(request.url()).pathname;
    const headers = {
      "access-control-allow-origin": new URL(page.url()).origin,
      "access-control-allow-credentials": "true",
      "access-control-allow-headers": "content-type, x-csrf-token",
      "access-control-allow-methods": "GET, POST, OPTIONS",
    };
    if (request.method() === "OPTIONS") return route.fulfill({ status: 204, headers });
    if (endpoint === "/api/auth/me") return route.fulfill(signedIn
      ? { headers, json: { ...session, user: { ...session.user, isAdmin: confirmed } } }
      : { status: 401, headers, json: {} });
    if (endpoint === "/api/auth/csrf") return route.fulfill({ headers, json: { token: "test-csrf" } });
    if (endpoint === "/api/auth/admin-email/confirm") {
      submissions.push({ body: request.postDataJSON(), csrf: request.headers()["x-csrf-token"] });
      confirmed = valid;
      return route.fulfill(valid ? { headers, json: { success: true } } : {
        status: 400, headers, json: { error: { code: "ADMIN_EMAIL_CONFIRMATION_INVALID" } },
      });
    }
    return route.fulfill({ headers, status: 404, json: {} });
  });
  return submissions;
}

test("confirms only after an explicit click, refreshes the session and opens Admin Center", async ({ page }) => {
  const requests = await mockSession(page, true);
  const response = await page.goto(path + "#token=" + token);
  const confirm = page.getByRole("button", { name: "Confirm email address", exact: true });
  await expect(confirm).toBeVisible();
  expect(response?.headers()["referrer-policy"]).toBe("no-referrer");
  expect(new URL(page.url()).hash).toBe("");
  await expect(page.getByRole("dialog")).toHaveCount(0);
  expect(requests).toHaveLength(0);
  await confirm.focus();
  await page.keyboard.press("Enter");
  await expect(page.getByRole("status").filter({ hasText: "Email confirmed" })).toBeVisible();
  expect(requests).toEqual([{ body: { token }, csrf: "test-csrf" }]);
  await page.getByRole("link", { name: "Open Admin Center" }).click();
  await expect(page).toHaveURL(/\/account\/admin$/);
  await expect(page.getByRole("heading", { name: "Admin Center" })).toBeVisible();
});

test("asks a signed-out recipient to sign in and reopen the original email link", async ({ page }) => {
  const requests = await mockSession(page, false);
  await page.goto(path + "#token=" + token);
  const panel = page.getByRole("region", { name: "Confirm your administrator email" });
  await expect(panel.getByText(/open the original email link again/)).toBeVisible();
  await expect(panel.getByRole("link", { name: "Sign in" })).toHaveAttribute("href", "/login");
  expect(new URL(page.url()).hash).toBe("");
  expect(requests).toHaveLength(0);
});

test("an expired link displays the next step without offering to submit it again", async ({ page }) => {
  const requests = await mockSession(page, true, false);
  await page.goto(path + "#token=" + token);
  await page.getByRole("button", { name: "Confirm email address" }).click();
  const panel = page.getByRole("region", { name: "Confirm your administrator email" });
  await expect(panel.getByRole("alert")).toContainText("ask your Taslim operator for a new link");
  await expect(page.getByRole("button", { name: "Confirm email address" })).toHaveCount(0);
  expect(requests).toHaveLength(1);
});
