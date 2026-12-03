import { test, expect, E2E_API_URL, loginInUi, logoutInUi, registerInUi } from "./fixtures";
import type { Page, Request, Response } from "@playwright/test";
import { translate, type Locale } from "../src/lib/i18n";

async function mockRecoveryAvailability(page: Page, available: boolean) {
  await page.route("**/api/auth/password-recovery/availability", async (route) => {
    const appOrigin = new URL(page.url()).origin;
    const corsHeaders = {
      "access-control-allow-origin": appOrigin,
      "access-control-allow-credentials": "true",
      "access-control-allow-methods": "GET, OPTIONS",
      "access-control-allow-headers": "content-type",
    };
    if (route.request().method() === "OPTIONS") {
      await route.fulfill({ status: 204, headers: corsHeaders });
      return;
    }
    await route.fulfill({
      status: 200,
      headers: { ...corsHeaders, "content-type": "application/json", "cache-control": "no-store" },
      body: JSON.stringify({ available }),
    });
  });
}

type AuthMeResponse = {
  user?: { onboardingCompletedAt?: string | null; onboardingIntent?: string | null };
};

type OnboardingTraffic = {
  csrfRequests: Request[];
  csrfResponses: Response[];
  completionRequests: Request[];
  completionResponses: Response[];
  authMeResponses: Array<{ ok: boolean; body: AuthMeResponse | null }>;
};

async function captureOnboardingTraffic(page: Page) {
  const traffic: OnboardingTraffic = {
    csrfRequests: [],
    csrfResponses: [],
    completionRequests: [],
    completionResponses: [],
    authMeResponses: [],
  };
  const apiOrigin = new URL(E2E_API_URL).origin;
  const onRequest = (request: Request) => {
    const url = new URL(request.url());
    if (url.origin !== apiOrigin) return;
    if (url.pathname === "/api/auth/csrf" && request.method() === "GET") traffic.csrfRequests.push(request);
    if (url.pathname === "/api/auth/onboarding/complete" && request.method() === "POST") traffic.completionRequests.push(request);
  };
  await page.route(`${E2E_API_URL}/api/auth/me`, async (route) => {
    if (route.request().method() !== "GET") {
      await route.continue();
      return;
    }
    // Snapshot the live response before Chromium can navigate away from its Network.getResponseBody handle.
    const response = await route.fetch();
    const body = response.ok() ? await response.json() as AuthMeResponse : null;
    traffic.authMeResponses.push({ ok: response.ok(), body });
    await route.fulfill({ response });
  });
  const onResponse = (response: Response) => {
    const url = new URL(response.url());
    if (url.origin !== apiOrigin) return;
    const method = response.request().method();
    if (url.pathname === "/api/auth/csrf" && method === "GET") traffic.csrfResponses.push(response);
    if (url.pathname === "/api/auth/onboarding/complete" && method === "POST") traffic.completionResponses.push(response);
  };
  page.on("request", onRequest);
  page.on("response", onResponse);
  return {
    traffic,
    stop: () => {
      page.off("request", onRequest);
      page.off("response", onResponse);
    },
  };
}

async function verifyKeyboardOnboarding(page: Page, traffic: OnboardingTraffic) {
  const onboarding = page.getByRole("dialog");
  await expect(onboarding).toBeVisible();
  const heading = onboarding.locator("#onboarding-title");
  const progress = onboarding.getByRole("progressbar");
  await expect(heading).toBeVisible();
  await expect(onboarding.locator("[data-dialog-autofocus]")).toBeFocused();
  const assertStep = async (step: number) => {
    await expect(progress).toHaveAttribute("aria-valuemin", "1");
    await expect(progress).toHaveAttribute("aria-valuemax", "3");
    await expect(progress).toHaveAttribute("aria-valuenow", String(step));
    await expect(heading).toBeFocused();
  };
  await onboarding.getByRole("button", { name: /continue/i }).click();
  await assertStep(2);
  await onboarding.getByRole("button", { name: /choose .*action/i }).click();
  await assertStep(3);

  const lang = await page.locator("html").getAttribute("lang");
  const locale: Locale = lang === "ar" ? "ar" : lang === "ckb" || lang === "ku" ? "ku" : "en";
  const choices = onboarding.locator(".onboarding-workflow");
  await expect(choices).toHaveCount(6);
  const expectedChoiceNames = [
    translate(locale, "onboarding.workflow.chat.title"),
    translate(locale, "onboarding.workflow.image.title"),
    translate(locale, "onboarding.workflow.document.title"),
    translate(locale, "onboarding.workflow.presentation.title"),
    translate(locale, "onboarding.workflow.project.title"),
    translate(locale, "onboarding.workflow.research.title"),
  ].sort();
  const visibleChoiceNames = (await choices.locator("strong").allTextContents()).map((name) => name.trim()).sort();
  expect(visibleChoiceNames).toEqual(expectedChoiceNames);

  const chatChoice = choices.filter({ hasText: translate(locale, "onboarding.workflow.chat.title") });
  await expect(chatChoice).toHaveCount(1);
  await expect(chatChoice).toBeVisible();
  await chatChoice.focus();
  await expect(chatChoice).toBeFocused();
  expect(await onboarding.evaluate((dialog) => dialog.contains(document.activeElement))).toBe(true);
  await page.keyboard.press("Enter");
  await expect(onboarding).toBeHidden();
  await expect(page).toHaveURL((url) => url.pathname === "/chat");

  expect(traffic.csrfRequests.length).toBeGreaterThan(0);
  const csrfResponse = traffic.csrfResponses.at(-1);
  expect(csrfResponse?.ok()).toBe(true);
  const csrfBody = await csrfResponse!.json() as { token?: unknown };
  expect(typeof csrfBody.token).toBe("string");
  expect(traffic.completionRequests).toHaveLength(1);
  const completionRequest = traffic.completionRequests[0];
  expect(completionRequest.method()).toBe("POST");
  expect(new URL(completionRequest.url()).pathname).toBe("/api/auth/onboarding/complete");
  expect(await completionRequest.headerValue("x-csrf-token")).toBe(csrfBody.token);
  expect(completionRequest.postDataJSON()).toMatchObject({ intent: "chat" });
  expect(traffic.completionResponses).toHaveLength(1);
  expect(traffic.completionResponses[0].ok()).toBe(true);

  const authMeResponsesBeforeReload = traffic.authMeResponses.length;
  await page.reload();
  await expect(page).toHaveURL((url) => url.pathname === "/chat");
  await expect.poll(() => traffic.authMeResponses.length).toBeGreaterThan(authMeResponsesBeforeReload);
  await expect(page.getByRole("dialog")).toHaveCount(0);
  const persistedResponse = traffic.authMeResponses.at(-1)!;
  expect(persistedResponse.ok).toBe(true);
  const persistedAuth = persistedResponse.body;
  expect(persistedAuth?.user?.onboardingCompletedAt).toBeTruthy();
  expect(persistedAuth?.user?.onboardingIntent).toBe("chat");
}

test.describe("authentication and onboarding", () => {
  test("login exposes a working forgot-password route", async ({ page }) => {
    await mockRecoveryAvailability(page, true);
    await page.goto("/login");
    const forgotPassword = page.getByRole("link", { name: /forgot password/i });
    await expect(forgotPassword).toBeVisible();
    await expect(forgotPassword).toHaveAttribute("href", "/forgot-password");
    await forgotPassword.click();
    await expect(page).toHaveURL(/\/forgot-password$/);
    await expect(page.getByRole("heading", { name: /reset your password/i })).toBeVisible();
    await expect(page.getByLabel(/email/i)).toBeVisible();
  });

  test("recovery request shows the same accepted-state copy without revealing account existence", async ({ page }) => {
    await mockRecoveryAvailability(page, true);
    await page.goto("/login");
    const appOrigin = new URL(page.url()).origin;
    const corsHeaders = {
      "access-control-allow-origin": appOrigin,
      "access-control-allow-credentials": "true",
      "access-control-allow-methods": "GET, POST, OPTIONS",
      "access-control-allow-headers": "content-type, x-csrf-token",
    };
    await page.route("**/api/auth/csrf", (route) => route.fulfill({
      status: 200,
      headers: { ...corsHeaders, "content-type": "application/json" },
      body: JSON.stringify({ token: "e2e-csrf-token" }),
    }));
    let submittedEmail = "";
    await page.route("**/api/auth/password/forgot", async (route) => {
      if (route.request().method() === "OPTIONS") {
        await route.fulfill({ status: 204, headers: corsHeaders });
        return;
      }
      submittedEmail = (route.request().postDataJSON() as { email: string }).email;
      await route.fulfill({
        status: 202,
        headers: { ...corsHeaders, "content-type": "application/json" },
        body: JSON.stringify({ message: "If an account matches that email, password reset instructions will be sent." }),
      });
    });

    await page.getByRole("link", { name: /forgot password/i }).click();
    await expect(page).toHaveURL(/\/forgot-password$/);
    await expect(page.getByRole("heading", { name: /reset your password/i })).toBeVisible();
    const emailInput = page.getByLabel(/^email$/i);
    await emailInput.fill("recovery@example.test");
    await expect(emailInput).toHaveValue("recovery@example.test");
    await page.getByRole("button", { name: /send reset link/i }).click();
    await expect(page.getByRole("status")).toContainText(/if an account matches that email/i);
    expect(submittedEmail).toBe("recovery@example.test");
  });

  test("disabled or unavailable recovery stays unadvertised and hides request/reset forms", async ({ page }) => {
    await mockRecoveryAvailability(page, false);
    await page.goto("/login");
    await expect(page.getByRole("link", { name: /forgot password/i })).toHaveCount(0);

    await page.goto("/forgot-password");
    await expect(page.getByRole("status")).toContainText(/temporarily unavailable/i);
    await expect(page.getByLabel(/^email$/i)).toHaveCount(0);
    await expect(page.getByRole("button", { name: /send reset link/i })).toHaveCount(0);

    await page.goto("/reset-password#email=reset%40example.test&token=private-disabled-token&lang=en");
    await expect(page).toHaveURL(/\/reset-password$/);
    await expect(page.getByRole("status")).toContainText(/temporarily unavailable/i);
    await expect(page.locator('input[autocomplete="new-password"]')).toHaveCount(0);
    await expect(page.getByRole("button", { name: /reset password/i })).toBeHidden();
    await expect(page.locator("body")).not.toContainText("private-disabled-token");
  });

  test("reset page removes fragment credentials before showing its form", async ({ page }) => {
    await mockRecoveryAvailability(page, true);
    const email = encodeURIComponent("reset-link@example.test");
    const token = encodeURIComponent("private-reset-token-that-must-not-render");
    const response = await page.goto(`/reset-password#email=${email}&token=${token}&lang=en`);
    expect(response).not.toBeNull();
    expect(response?.headers()["cache-control"]).toContain("no-store");
    expect(response?.headers()["referrer-policy"]).toBe("no-referrer");
    await expect(page).toHaveURL(/\/reset-password$/);
    await expect(page.locator('input[autocomplete="new-password"]').first()).toBeVisible();
    await expect(page.locator("body")).not.toContainText("private-reset-token-that-must-not-render");
  });

  test("registers a user and completes the guided onboarding flow", async ({ page, testUser }) => {
    const observer = await captureOnboardingTraffic(page);
    try {
      await registerInUi(page, testUser, false);
      await verifyKeyboardOnboarding(page, observer.traffic);
    } finally {
      observer.stop();
    }
  });

  test("logs in, bypasses completed onboarding, and logs out", async ({ page, testUser }) => {
    await registerInUi(page, testUser);
    await logoutInUi(page);

    await loginInUi(page, testUser);
    await expect(page.getByRole("dialog")).toHaveCount(0);
    await page.goto("/");
    await expect(page).toHaveURL(/\/$/);
    await expect(page.getByText(new RegExp(`good evening,?\\s*${testUser.displayName}`, "i"))).toBeVisible();

    await logoutInUi(page);
    await page.goto("/projects");
    await expect(page).toHaveURL(/\/login\?next=%2Fprojects/);
  });

  test("protects password changes and requires the replacement credential on reauthentication", async ({ authenticatedPage: page, testUser }) => {
    const replacementPassword = "E2eChangedPassword!123";
    await page.goto("/account");
    await expect(page.getByRole("heading", { name: /^account$/i })).toBeVisible();

    const currentPassword = page.getByLabel(/current password/i);
    const newPassword = page.getByLabel(/new password/i);
    const confirmPassword = page.getByLabel(/confirm password/i);
    const updatePassword = page.getByRole("button", { name: /update password/i });

    await currentPassword.fill("WrongCurrentPassword!123");
    await newPassword.fill(replacementPassword);
    await confirmPassword.fill(replacementPassword);
    await updatePassword.click();
    await expect(page.getByRole("alert").filter({ hasText: /current password is not correct/i })).toBeVisible();
    await expect(page.getByText(/your password was updated/i)).toHaveCount(0);

    await currentPassword.fill(testUser.password);
    await newPassword.fill("too-weak");
    await confirmPassword.fill("too-weak");
    await updatePassword.click();
    await expect(page.getByRole("alert").filter({ hasText: /password that meets the requirements/i })).toBeVisible();
    await expect(page.getByText(/your password was updated/i)).toHaveCount(0);

    await newPassword.fill(replacementPassword);
    await confirmPassword.fill(replacementPassword);
    await updatePassword.click();
    await expect(page.getByText(/your password was updated/i)).toBeVisible();
    await expect(currentPassword).toHaveValue("");
    await expect(newPassword).toHaveValue("");
    await expect(confirmPassword).toHaveValue("");
    await page.reload();
    await expect(page.getByRole("heading", { name: /^account$/i })).toBeVisible();

    await logoutInUi(page);
    await loginInUi(page, { ...testUser, password: replacementPassword });
    await logoutInUi(page);

    await page.goto("/login");
    await page.getByLabel(/email/i).fill(testUser.email);
    await page.getByRole("textbox", { name: /^password/i }).fill(testUser.password);
    await page.getByRole("button", { name: /sign in/i }).click();
    await expect(page.getByRole("alert").filter({ hasText: /invalid email or password/i })).toBeVisible();
    await expect(page).toHaveURL(/\/login$/);
  });

  test("authenticated home exposes the primary workspace entry points", async ({ authenticatedPage: page }) => {
    await page.goto("/");
    await expect(page.getByRole("heading", { name: /what would you like to make today/i })).toBeVisible();
    await expect(page.getByRole("link", { name: /projects/i }).first()).toBeVisible();
    await expect(page.getByRole("link", { name: /assets/i }).first()).toBeVisible();
    await expect(page.getByRole("link", { name: /chat/i }).first()).toBeVisible();
  });

  test("applies a saved account interface language immediately and after reload", async ({ authenticatedPage: page }) => {
    await page.goto("/account");
    const interfaceLanguage = page.locator(".account-profile-card select").first();
    await expect(interfaceLanguage).toHaveValue("en");

    await interfaceLanguage.selectOption("ar");
    await page.getByRole("button", { name: /save changes/i }).click();

    await expect(page.locator("html")).toHaveAttribute("lang", "ar");
    await expect(page.locator("html")).toHaveAttribute("dir", "rtl");
    await page.reload();
    await expect(page.locator(".account-profile-card select").first()).toHaveValue("ar");
    await expect(page.locator("html")).toHaveAttribute("lang", "ar");
    await expect(page.locator("html")).toHaveAttribute("dir", "rtl");
  });
  for (const { locale, documentLang } of [
    { locale: "ar", documentLang: "ar" },
    { locale: "ku", documentLang: "ckb" },
  ]) {
    test(`persists a real new account's ${documentLang} onboarding choice across reload and reauthentication`, async ({ page, testUser }) => {
      // This uses the real registration, CSRF and onboarding API, unlike the
      // provider-free page.route doubles in accessibility.spec.ts.
      await registerInUi(page, testUser, false);
      const onboarding = page.getByRole("dialog");
      await expect(onboarding).toBeVisible();
      await onboarding.locator(".onboarding-fields select").first().selectOption(locale);
      await expect(page.locator("html")).toHaveAttribute("lang", documentLang);
      await expect(page.locator("html")).toHaveAttribute("dir", "rtl");

      await onboarding.locator(".onboarding-skip").click();
      await expect(onboarding).toBeHidden();
      await expect(page).toHaveURL(/\/projects/);
      await page.reload();
      await expect(page.getByRole("dialog")).toHaveCount(0);
      await expect(page.locator("html")).toHaveAttribute("lang", documentLang);
      await expect(page.locator("html")).toHaveAttribute("dir", "rtl");

      // Use stable form boundaries: translated button/label names legitimately
      // change after a Sorani/Arabic selection, unlike the English-only helpers.
      await page.goto("/account");
      await page.locator(".security-logout").click();
      await expect(page).toHaveURL((url) => url.pathname === "/" || url.pathname === "/login");
      await page.goto("/login");
      await page.locator('input[type="email"]').fill(testUser.email);
      await page.locator('input[type="password"]').fill(testUser.password);
      await page.locator(".auth-submit").click();
      await expect(page).toHaveURL((url) => url.pathname === "/projects");
      await expect(page.getByRole("dialog")).toHaveCount(0);
      await expect(page.locator("html")).toHaveAttribute("lang", documentLang);
      await expect(page.locator("html")).toHaveAttribute("dir", "rtl");
    });
  }

});
