import AxeBuilder from "@axe-core/playwright";
import type { Locator, Page } from "@playwright/test";
import { test, expect } from "./fixtures";
import { translate, type Locale } from "../src/lib/i18n";

const onboardingWorkspace = { id: "issue-109-workspace", name: "Accessibility Test Workspace", slug: "issue-109-accessibility", type: "Personal", role: "Owner" };

type OnboardingMockState = {
  displayName: string;
  preferredLanguage: Locale;
  defaultGenerationLanguage: Locale;
  completedAt: string | null;
  onboardingIntent: string | null;
};

function onboardingAuthResponse(state: OnboardingMockState) {
  return {
    user: {
      id: "issue-109-user",
      email: "onboarding-a11y@example.invalid",
      displayName: state.displayName,
      preferredLanguage: state.preferredLanguage,
      personalWorkspaceId: onboardingWorkspace.id,
      createdAt: "2026-10-01T00:00:00.000Z",
      defaultGenerationLanguage: state.defaultGenerationLanguage,
      timeZone: "UTC",
      outputPreference: "balanced" as const,
      includeSourceLinks: true,
      onboardingCompletedAt: state.completedAt,
      onboardingIntent: state.onboardingIntent,
      isAdmin: false,
    },
    personalWorkspace: onboardingWorkspace,
  };
}

function onboardingBillingResponse() {
  return {
    currentPlan: { code: "free", name: "Free", monthlyPriceUsd: 0, monthlyCreditAllowance: 1000, currency: "USD" },
    subscription: { status: "Current", currentPeriodStart: "2026-10-01T00:00:00.000Z", currentPeriodEnd: "2026-10-31T23:59:59.000Z", nextRenewalAt: "2026-10-31T23:59:59.000Z", cancelAtPeriodEnd: false },
    billingPeriod: { id: "issue-109-period", status: "Current", startsAt: "2026-10-01T00:00:00.000Z", endsAt: "2026-10-31T23:59:59.000Z", includedCredits: 1000 },
    credits: { includedGranted: 1000, includedRemaining: 1000, purchasedRemaining: 0, adjustmentBalance: 0, totalRemaining: 1000 },
    transactions: [],
    availablePlans: [{ code: "free", name: "Free", monthlyPriceUsd: 0, monthlyCreditAllowance: 1000, currency: "USD", isCurrent: true }],
    paymentStatus: { status: "disabled", provider: null, lastFailureReason: null, lastPaymentAt: null },
    actions: { checkoutAvailable: false, upgradeAvailable: false, downgradeAvailable: false, cancelAvailable: false, disabledReason: "Customer charging is disabled." },
  };
}

// Mirrors PasswordPolicyDto (apps/api/Controllers/AuthController.cs) using the values
// configured for ASP.NET Identity in apps/api/Program.cs. AuthForm reads it on the login
// page, which main #1247's server-side route gate now redirects this mock-only session to,
// so the double has to answer it.
function passwordPolicyResponse() {
  return {
    requiredLength: 10,
    requireDigit: true,
    requireLowercase: true,
    requireUppercase: true,
    requireNonAlphanumeric: true,
    requiredUniqueChars: 1,
  };
}

async function interceptOnboardingApi(page: Page, options: { initialLocale?: Locale; allowCompletion?: boolean } = {}) {
  const apiCalls: string[] = [];
  const unexpectedApiCalls: string[] = [];
  const externalRequests: string[] = [];
  const csrfToken = "issue-109-synthetic-csrf";
  // This in-memory API double checks the browser contract, not backend/database persistence.
  const state: OnboardingMockState = {
    displayName: "Accessibility Test",
    preferredLanguage: options.initialLocale ?? "en",
    defaultGenerationLanguage: options.initialLocale ?? "en",
    completedAt: null,
    onboardingIntent: null,
  };
  const csrfRequests: string[] = [];
  const completionRequests: Array<{
    path: string;
    csrfToken: string | undefined;
    body: { displayName?: string; preferredLanguage?: Locale; defaultGenerationLanguage?: Locale; intent?: string };
  }> = [];
  const authMeResponses: OnboardingMockState[] = [];
  // Onboarding is app-wide. Exercise it on the Projects route: Billing became
  // server-auth-gated under #652 and Projects itself under main #1247, neither of
  // which can be passed by mocking /api/auth/me in page.route. The server gate
  // therefore bounces this synthetic session to the login page, where the app-wide
  // onboarding dialog still renders, so the dialog assertions below are unchanged
  // and only the login-page read plus the destination assertions model the redirect.
  const appOrigin = new URL(process.env.E2E_WEB_URL ?? "http://localhost:3000").origin;
  const apiOrigin = new URL(process.env.NEXT_PUBLIC_API_URL ?? "http://localhost:5000").origin;
  const mockOrigins = new Set([appOrigin, apiOrigin]);

  await page.route("**/*", async (route) => {
    const url = new URL(route.request().url());
    const method = route.request().method();
    if (url.pathname.startsWith("/api/") && mockOrigins.has(url.origin)) {
      apiCalls.push(`${method} ${url.pathname}`);
      if (method === "GET" && url.pathname === "/api/auth/csrf") {
        csrfRequests.push(`${method} ${url.pathname}`);
        await route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify({ token: csrfToken }) });
        return;
      }
      if (method === "POST" && url.pathname === "/api/auth/onboarding/complete" && options.allowCompletion) {
        const body = route.request().postDataJSON() as { displayName?: string; preferredLanguage?: Locale; defaultGenerationLanguage?: Locale; intent?: string };
        const submittedToken = route.request().headers()["x-csrf-token"];
        completionRequests.push({ path: url.pathname, csrfToken: submittedToken, body });
        if (submittedToken !== csrfToken) {
          unexpectedApiCalls.push(`${method} ${url.pathname} missing_or_invalid_csrf`);
          await route.fulfill({ status: 403, contentType: "application/json", body: JSON.stringify({ error: "invalid_test_csrf" }) });
          return;
        }
        state.completedAt = "2026-11-02T00:00:00.000Z";
        state.onboardingIntent = body.intent ?? null;
        state.displayName = body.displayName ?? state.displayName;
        state.preferredLanguage = body.preferredLanguage ?? state.preferredLanguage;
        state.defaultGenerationLanguage = body.defaultGenerationLanguage ?? state.defaultGenerationLanguage;
        await route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify(onboardingAuthResponse(state)) });
        return;
      }
      if (method !== "GET") {
        unexpectedApiCalls.push(`${method} ${url.pathname}`);
        await route.fulfill({ status: 405, contentType: "application/json", body: JSON.stringify({ error: "mock_only_read_test" }) });
        return;
      }
      let body: unknown;
      if (url.pathname === "/api/auth/me") {
        authMeResponses.push({ ...state });
        body = onboardingAuthResponse(state);
      }
      else if (url.pathname === "/api/notifications/unread-count") body = { unreadCount: 0 };
      else if (url.pathname === `/api/workspaces/${onboardingWorkspace.id}/billing`) body = onboardingBillingResponse();
      else if (url.pathname === `/api/workspaces/${onboardingWorkspace.id}/projects`) body = [];
      // Legitimate login-page read behind the #1247 redirect; anything still
      // unmodelled keeps landing in `unexpectedApiCalls` as a strict signal.
      else if (url.pathname === "/api/auth/password-recovery/availability") body = { available: false };
      else if (url.pathname === "/api/auth/password-policy") body = passwordPolicyResponse();
      else {
        unexpectedApiCalls.push(`${method} ${url.pathname}`);
        await route.fulfill({ status: 404, contentType: "application/json", body: JSON.stringify({ error: "unmocked_test_endpoint" }) });
        return;
      }
      await route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify(body) });
      return;
    }
    if (url.origin !== appOrigin) {
      externalRequests.push(url.href);
      await route.abort();
      return;
    }
    await route.continue();
  });

  return { apiCalls, unexpectedApiCalls, externalRequests, csrfRequests, completionRequests, authMeResponses, state };
}

async function expectTabOrder(page: Page, dialog: Locator, stops: Locator[]) {
  expect(stops.length, "the tab cycle needs at least one stop").toBeGreaterThan(0);
  await stops[0].focus();
  await expect(stops[0]).toBeFocused();
  for (const stop of stops.slice(1)) {
    await page.keyboard.press("Tab");
    await expect(stop).toBeFocused();
    expect(await dialog.evaluate((element) => element.contains(document.activeElement))).toBe(true);
  }
  await page.keyboard.press("Tab");
  await expect(stops[0]).toBeFocused();
  expect(await dialog.evaluate((element) => element.contains(document.activeElement))).toBe(true);
  await page.keyboard.press("Shift+Tab");
  await expect(stops[stops.length - 1]).toBeFocused();
  expect(await dialog.evaluate((element) => element.contains(document.activeElement))).toBe(true);
}

test.describe("basic accessibility smoke", () => {
  test("project dialogs trap focus, dismiss with Escape, and restore the opener", async ({ authenticatedPage: page }) => {
    await page.goto("/projects");
    const opener = page.getByRole("button", { name: /new project/i }).first();
    await opener.click();

    const dialog = page.getByRole("dialog", { name: /create.*project/i });
    await expect(dialog).toBeVisible();
    await expect(dialog.getByRole("textbox", { name: /name/i })).toBeFocused();

    const submit = dialog.getByRole("button", { name: /create/i });
    const close = dialog.getByRole("button", { name: /close/i });
    await submit.focus();
    await page.keyboard.press("Tab");
    await expect(close).toBeFocused();

    await page.keyboard.press("Escape");
    await expect(dialog).toBeHidden();
    await expect(opener).toBeFocused();
  });

  test("home and projects have no serious or critical axe violations", async ({ authenticatedPage: page }) => {
    for (const path of ["/", "/projects"]) {
      await page.goto(path);
      const results = await new AxeBuilder({ page }).analyze();
      const seriousOrCritical = results.violations.filter((violation) => ["serious", "critical"].includes(violation.impact ?? ""));
      expect(seriousOrCritical, `${path} accessibility violations`).toEqual([]);
    }
  });

  test("server-authenticated Document route persists across reload", async ({ authenticatedPage: page }) => {
    // The real login fixture supplies an actual server cookie: unlike the
    // synthetic /api/auth/me mock, this exercises the SSR authorization gate.
    await page.goto("/create/document");
    await expect(page).toHaveURL((url) => url.pathname === "/create/document");
    await page.reload();
    await expect(page).toHaveURL((url) => url.pathname === "/create/document");
    await expect(page.getByRole("dialog")).toHaveCount(0);
  });

  test("authentication forms expose labels and keyboard focus", async ({ page }) => {
    await page.goto("/login");
    await expect(page.getByLabel(/email/i)).toBeVisible();
    await expect(page.getByRole("textbox", { name: /^password/i })).toBeVisible();
    await page.keyboard.press("Tab");
    await expect(page.locator(":focus")).toBeVisible();
    await page.keyboard.press("Tab");
    await expect(page.locator(":focus")).toBeVisible();
  });


  test("onboarding retains focus across every step, announces progress, and preserves all six first-login choices", async ({ page }) => {
    test.setTimeout(120_000);
    const traffic = await interceptOnboardingApi(page);
    const profiles: Array<{ locale: Locale; lang: string; dir: string; width: number; height: number }> = [
      { locale: "en", lang: "en", dir: "ltr", width: 1440, height: 900 },
      { locale: "ar", lang: "ar", dir: "rtl", width: 1440, height: 900 },
      { locale: "ku", lang: "ckb", dir: "rtl", width: 1440, height: 900 },
      { locale: "en", lang: "en", dir: "ltr", width: 375, height: 812 },
      { locale: "ar", lang: "ar", dir: "rtl", width: 375, height: 812 },
      { locale: "ku", lang: "ckb", dir: "rtl", width: 375, height: 812 },
    ];

    for (const profile of profiles) {
      await page.setViewportSize({ width: profile.width, height: profile.height });
      await page.goto("/projects");
      const dialog = page.getByRole("dialog");
      await expect(dialog).toBeVisible();
      await expect(dialog.locator("[data-dialog-autofocus]")).toBeFocused();
      await page.evaluate(() => {
        const outside = document.createElement("button");
        outside.type = "button";
        outside.dataset.onboardingFocusProbe = "true";
        outside.textContent = "Outside focus probe";
        document.body.appendChild(outside);
        outside.focus();
      });
      expect(await dialog.evaluate((element) => element.contains(document.activeElement))).toBe(true);
      await page.locator("[data-onboarding-focus-probe]").evaluate((element) => element.remove());
      const progress = dialog.getByRole("progressbar");
      const heading = dialog.locator("#onboarding-title");
      const assertProgressAndFocus = async (step: number) => {
        await expect(progress).toHaveAttribute("aria-valuemin", "1");
        await expect(progress).toHaveAttribute("aria-valuemax", "3");
        await expect(progress).toHaveAttribute("aria-valuenow", String(step));
        await expect(progress).toHaveAttribute("aria-label", translate(profile.locale, "onboarding.progress", { current: String(step), total: "3" }));
        await expect(heading).toBeFocused();
        expect(await dialog.evaluate((element) => element.contains(document.activeElement))).toBe(true);
      };

      const skip = dialog.locator(".onboarding-skip");
      const next = dialog.locator(".onboarding-actions .primary-button");
      const back = dialog.locator(".onboarding-actions .onboarding-back");
      const nameInput = dialog.locator("input[data-dialog-autofocus]");
      const languageSelects = dialog.locator(".onboarding-fields select");
      await skip.focus();
      await page.keyboard.press("Shift+Tab");
      await expect(next).toBeFocused();
      await page.keyboard.press("Tab");
      await expect(skip).toBeFocused();
      await page.keyboard.press("Escape");
      await expect(dialog).toBeVisible();
      expect(await dialog.evaluate((element) => element.contains(document.activeElement))).toBe(true);

      await dialog.locator(".onboarding-fields select").first().selectOption(profile.locale);
      await expect(page.locator("html")).toHaveAttribute("lang", profile.lang);
      await expect(page.locator("html")).toHaveAttribute("dir", profile.dir);
      await expectTabOrder(page, dialog, [skip, nameInput, languageSelects.nth(0), languageSelects.nth(1), next]);
      await next.click();
      await assertProgressAndFocus(2);
      await expectTabOrder(page, dialog, [skip, back, next]);
      await next.click();
      await assertProgressAndFocus(3);
      const workflowButtons = dialog.locator(".onboarding-workflow");
      const workflowStops = [skip, ...(await workflowButtons.all()), back];
      await expectTabOrder(page, dialog, workflowStops);

      const workflowNames = await dialog.locator(".onboarding-workflow strong").allTextContents();
      expect(workflowNames.map((name) => name.trim()).sort()).toEqual([
        translate(profile.locale, "onboarding.workflow.chat.title"),
        translate(profile.locale, "onboarding.workflow.image.title"),
        translate(profile.locale, "onboarding.workflow.document.title"),
        translate(profile.locale, "onboarding.workflow.presentation.title"),
        translate(profile.locale, "onboarding.workflow.project.title"),
        translate(profile.locale, "onboarding.workflow.research.title"),
      ].sort());
      await expect(dialog.locator(".onboarding-workflow")).toHaveCount(6);
      await expect(dialog.locator(".onboarding-workflow").filter({ hasText: translate(profile.locale, "onboarding.workflow.research.title") }))
        .toContainText(translate(profile.locale, "onboarding.workflow.research.description"));
      await expect(dialog.locator("a[href^='/create/']")).toHaveCount(0);

      await dialog.locator(".onboarding-actions .onboarding-back").click();
      await assertProgressAndFocus(2);
      await dialog.locator(".onboarding-actions .onboarding-back").click();
      await assertProgressAndFocus(1);
    }

    expect(traffic.unexpectedApiCalls).toEqual([]);
    expect(traffic.externalRequests).toEqual([]);
    expect(traffic.apiCalls.every((call) => call.startsWith("GET "))).toBe(true);
  });

  test("locks preference edits and step navigation while completion is in flight", async ({ page }) => {
    const traffic = await interceptOnboardingApi(page, { allowCompletion: true });
    let resumeCompletion!: () => void;
    const heldCompletion = new Promise<void>((resolve) => { resumeCompletion = resolve; });
    let markCompletionArrived!: () => void;
    const completionArrived = new Promise<void>((resolve) => { markCompletionArrived = resolve; });

    // Run this route before the shared synthetic API handler. The request is
    // deliberately held to verify the real pending-save UI, then handed off.
    await page.route("**/api/auth/onboarding/complete", async (route) => {
      markCompletionArrived();
      await heldCompletion;
      await route.fallback();
    });
    await page.goto("/projects");
    const dialog = page.getByRole("dialog");
    await expect(dialog).toBeVisible();
    await dialog.locator(".onboarding-skip").click();
    await completionArrived;

    await expect(dialog.locator("input[data-dialog-autofocus]")).toBeDisabled();
    await expect(dialog.locator(".onboarding-fields select").first()).toBeDisabled();
    await expect(dialog.locator(".onboarding-fields select").nth(1)).toBeDisabled();
    await expect(dialog.locator(".onboarding-actions .primary-button")).toBeDisabled();

    resumeCompletion();
    await expect(dialog).toBeHidden();
    expect(traffic.completionRequests).toHaveLength(1);
    expect(traffic.unexpectedApiCalls).toEqual([]);
    expect(traffic.externalRequests).toEqual([]);
  });

  test("rapid onboarding completion is single-flight and sends no duplicate writes", async ({ page }) => {
    const traffic = await interceptOnboardingApi(page, { allowCompletion: true });
    await page.goto("/projects");
    const dialog = page.getByRole("dialog");
    await expect(dialog).toBeVisible();
    await dialog.locator(".onboarding-skip").evaluate((element) => {
      const button = element as HTMLButtonElement;
      // Consecutive DOM events in one synchronous task represent rapid clicks
      // before the save operation has returned.
      button.click();
      button.click();
    });
    await expect(dialog).toBeHidden();
    expect(traffic.completionRequests).toHaveLength(1);
    expect(traffic.completionRequests[0].csrfToken).toBe("issue-109-synthetic-csrf");
    expect(traffic.unexpectedApiCalls).toEqual([]);
    expect(traffic.externalRequests).toEqual([]);
  });

  const completionProfiles: Array<{ locale: Locale; lang: string; dir: string }> = [
    { locale: "en", lang: "en", dir: "ltr" },
    { locale: "ar", lang: "ar", dir: "rtl" },
    { locale: "ku", lang: "ckb", dir: "rtl" },
  ];
  const completionTargets: Array<{
    name: string;
    title: ((locale: Locale) => string) | null;
    destination: string;
    intent: string | undefined;
  }> = [
    { name: "Chat", title: (locale) => translate(locale, "onboarding.workflow.chat.title"), destination: "/chat", intent: "chat" },
    { name: "Image", title: (locale) => translate(locale, "onboarding.workflow.image.title"), destination: "/create/image", intent: "image" },
    { name: "Document", title: (locale) => translate(locale, "onboarding.workflow.document.title"), destination: "/create/document", intent: "document" },
    { name: "Presentation", title: (locale) => translate(locale, "onboarding.workflow.presentation.title"), destination: "/create/presentation", intent: "presentation" },
    { name: "Project", title: (locale) => translate(locale, "onboarding.workflow.project.title"), destination: "/projects?create=1", intent: "project" },
    { name: "Research", title: (locale) => translate(locale, "onboarding.workflow.research.title"), destination: "/create/research", intent: "research" },
    { name: "Skip", title: null, destination: "/projects", intent: undefined },
  ];

  // A browser-side API double cannot supply the session required by these server-rendered pages.
  const serverAuthenticatedDestinations = new Set([
    "/create/document",
    "/create/image",
    "/create/research",
    "/create/presentation",
    "/projects",
  ]);

  for (const profile of completionProfiles) {
    for (const target of completionTargets) {
      test(`mocked ${target.name} completion persists and routes correctly (${profile.locale})`, async ({ page }) => {
        test.setTimeout(90_000);
        const traffic = await interceptOnboardingApi(page, { initialLocale: profile.locale, allowCompletion: true });
        await page.setViewportSize({ width: 375, height: 812 });
        await page.goto("/projects");
        const dialog = page.locator('.onboarding-card[role="dialog"]');
        await expect(dialog).toBeVisible();
        await expect(page.locator("html")).toHaveAttribute("lang", profile.lang);
        await expect(page.locator("html")).toHaveAttribute("dir", profile.dir);
        await expect(dialog.locator("[data-dialog-autofocus]")).toBeFocused();

        const skip = dialog.locator(".onboarding-skip");
        await skip.focus();
        await page.keyboard.press("Shift+Tab");
        expect(await dialog.evaluate((element) => element.contains(document.activeElement))).toBe(true);
        await page.keyboard.press("Tab");
        await expect(skip).toBeFocused();
        await page.keyboard.press("Escape");
        await expect(dialog).toBeVisible();
        expect(traffic.completionRequests).toHaveLength(0);

        const next = dialog.locator(".onboarding-actions .primary-button");
        await next.click();
        await next.click();
        await expect(dialog.locator(".onboarding-workflow")).toHaveCount(6);
        const actualChoices = (await dialog.locator(".onboarding-workflow strong").allTextContents()).map((value) => value.trim()).sort();
        const expectedChoices = completionTargets.flatMap((choice) => choice.title ? [choice.title(profile.locale)] : []).sort();
        expect(actualChoices).toEqual(expectedChoices);

        if (target.title) {
          const choice = dialog.locator(".onboarding-workflow").filter({ hasText: target.title(profile.locale) });
          await expect(choice).toHaveCount(1);
          await choice.focus();
          await page.keyboard.press("Enter");
        } else {
          await dialog.locator(".onboarding-actions .onboarding-back").click();
          await dialog.locator(".onboarding-actions .onboarding-back").click();
          await skip.focus();
          await page.keyboard.press("Enter");
        }

        await expect(dialog).toBeHidden();
        const destinationPath = target.destination.split("?")[0];
        await expect(page).toHaveURL((url) => url.pathname + url.search === target.destination);
        expect(traffic.csrfRequests).toEqual(["GET /api/auth/csrf"]);
        expect(traffic.completionRequests).toHaveLength(1);
        const completion = traffic.completionRequests[0];
        expect(completion.path).toBe("/api/auth/onboarding/complete");
        expect(completion.csrfToken).toBe("issue-109-synthetic-csrf");
        expect(completion.body).toMatchObject({
          displayName: "Accessibility Test",
          preferredLanguage: profile.locale,
          defaultGenerationLanguage: profile.locale,
        });
        expect(completion.body.intent).toBe(target.intent);
        if (target.intent === undefined) expect(completion.body).not.toHaveProperty("intent");
        expect(traffic.apiCalls.filter((call) => !call.startsWith("GET "))).toEqual(["POST /api/auth/onboarding/complete"]);
        expect(traffic.unexpectedApiCalls.filter((call) => !call.startsWith("GET "))).toEqual([]);
        expect(traffic.externalRequests).toEqual([]);

        const completedAt = "2026-11-02T00:00:00.000Z";
        expect(traffic.state).toMatchObject({ completedAt, onboardingIntent: target.intent ?? null });
        const authMeResponseCountBeforeReload = traffic.authMeResponses.length;
        await page.reload();
        await expect.poll(() => traffic.authMeResponses.length).toBeGreaterThan(authMeResponseCountBeforeReload);
        // The mock intercepts only browser API requests, so a server-authenticated
        // reload must reject this synthetic session; other routes stay client-gated.
        if (serverAuthenticatedDestinations.has(destinationPath)) {
          await expect(page).toHaveURL(
            (url) => url.pathname === "/login" && url.searchParams.get("next") === destinationPath,
          );
        } else {
          await expect(page).toHaveURL((url) => url.pathname + url.search === target.destination);
        }
        await expect(page.getByRole("dialog")).toHaveCount(0);
        expect(traffic.authMeResponses.length).toBeGreaterThanOrEqual(2);
        const persistedResponse = traffic.authMeResponses[traffic.authMeResponses.length - 1];
        expect(persistedResponse).toMatchObject({
          completedAt,
          onboardingIntent: target.intent ?? null,
          preferredLanguage: profile.locale,
          defaultGenerationLanguage: profile.locale,
        });
      });
    }
  }
});
