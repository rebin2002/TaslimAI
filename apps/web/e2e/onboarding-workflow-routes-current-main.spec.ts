import type { Page } from "@playwright/test";
import { expect, test } from "./fixtures";
import { translate, type Locale } from "../src/lib/i18n";

const workspace = {
  id: "onboarding-route-workspace",
  name: "Onboarding Route Test Workspace",
  slug: "onboarding-route-test",
  type: "Personal",
  role: "Owner",
};

type MockState = {
  displayName: string;
  preferredLanguage: Locale;
  defaultGenerationLanguage: Locale;
  completedAt: string | null;
  onboardingIntent: string | null;
};

function authResponse(state: MockState) {
  return {
    user: {
      id: "onboarding-route-user",
      email: "onboarding-route@example.invalid",
      displayName: state.displayName,
      preferredLanguage: state.preferredLanguage,
      personalWorkspaceId: workspace.id,
      createdAt: "2026-11-01T00:00:00.000Z",
      defaultGenerationLanguage: state.defaultGenerationLanguage,
      timeZone: "UTC",
      outputPreference: "balanced" as const,
      includeSourceLinks: true,
      onboardingCompletedAt: state.completedAt,
      onboardingIntent: state.onboardingIntent,
      isAdmin: false,
    },
    personalWorkspace: workspace,
  };
}

function billingResponse() {
  return {
    currentPlan: { code: "free", name: "Free", monthlyPriceUsd: 0, monthlyCreditAllowance: 1000, currency: "USD" },
    subscription: { status: "Current", currentPeriodStart: "2026-11-01T00:00:00.000Z", currentPeriodEnd: "2026-11-30T23:59:59.000Z", nextRenewalAt: "2026-11-30T23:59:59.000Z", cancelAtPeriodEnd: false },
    billingPeriod: { id: "onboarding-route-period", status: "Current", startsAt: "2026-11-01T00:00:00.000Z", endsAt: "2026-11-30T23:59:59.000Z", includedCredits: 1000 },
    credits: { includedGranted: 1000, includedRemaining: 1000, purchasedRemaining: 0, adjustmentBalance: 0, totalRemaining: 1000 },
    transactions: [],
    availablePlans: [{ code: "free", name: "Free", monthlyPriceUsd: 0, monthlyCreditAllowance: 1000, currency: "USD", isCurrent: true }],
    paymentStatus: { status: "disabled", provider: null, lastFailureReason: null, lastPaymentAt: null },
    actions: { checkoutAvailable: false, upgradeAvailable: false, downgradeAvailable: false, cancelAvailable: false, disabledReason: "Customer charging is disabled." },
  };
}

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

async function installProviderFreeApiDouble(page: Page, locale: Locale) {
  const apiCalls: string[] = [];
  const unexpectedApiCalls: string[] = [];
  const externalRequests: string[] = [];
  const csrfToken = "onboarding-route-synthetic-csrf";
  const state: MockState = {
    displayName: "Route Test User",
    preferredLanguage: locale,
    defaultGenerationLanguage: locale,
    completedAt: null,
    onboardingIntent: null,
  };
  const csrfRequests: string[] = [];
  const completionRequests: Array<{
    path: string;
    csrfToken: string | undefined;
    body: { displayName?: string; preferredLanguage?: Locale; defaultGenerationLanguage?: Locale; intent?: string };
  }> = [];
  const authMeResponses: MockState[] = [];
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
      if (method === "POST" && url.pathname === "/api/auth/onboarding/complete") {
        const body = route.request().postDataJSON() as {
          displayName?: string;
          preferredLanguage?: Locale;
          defaultGenerationLanguage?: Locale;
          intent?: string;
        };
        const submittedToken = route.request().headers()["x-csrf-token"];
        completionRequests.push({ path: url.pathname, csrfToken: submittedToken, body });
        if (submittedToken !== csrfToken) {
          unexpectedApiCalls.push(`${method} ${url.pathname} missing_or_invalid_csrf`);
          await route.fulfill({ status: 403, contentType: "application/json", body: JSON.stringify({ error: "invalid_test_csrf" }) });
          return;
        }
        state.completedAt = "2026-11-30T00:00:00.000Z";
        state.onboardingIntent = body.intent ?? null;
        state.displayName = body.displayName ?? state.displayName;
        state.preferredLanguage = body.preferredLanguage ?? state.preferredLanguage;
        state.defaultGenerationLanguage = body.defaultGenerationLanguage ?? state.defaultGenerationLanguage;
        await route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify(authResponse(state)) });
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
        body = authResponse(state);
      } else if (url.pathname === "/api/notifications/unread-count") {
        body = { unreadCount: 0 };
      } else if (url.pathname === `/api/workspaces/${workspace.id}/billing`) {
        body = billingResponse();
      } else if (url.pathname === `/api/workspaces/${workspace.id}/projects`) {
        body = [];
      } else if (url.pathname === `/api/workspaces/${workspace.id}/conversations`) {
        body = [];
      } else if (url.pathname === "/api/auth/password-recovery/availability") {
        body = { available: false };
      } else if (url.pathname === "/api/auth/password-policy") {
        body = passwordPolicyResponse();
      } else {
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

  return { apiCalls, unexpectedApiCalls, externalRequests, csrfRequests, completionRequests, authMeResponses, state, csrfToken };
}

const profiles: Array<{ locale: Locale; lang: string; dir: "ltr" | "rtl" }> = [
  { locale: "en", lang: "en", dir: "ltr" },
  { locale: "ar", lang: "ar", dir: "rtl" },
  { locale: "ku", lang: "ckb", dir: "rtl" },
];

const workflowTargets = [
  { intent: "chat", titleKey: "onboarding.workflow.chat.title", destination: "/chat" },
  { intent: "image", titleKey: "onboarding.workflow.image.title", destination: "/create/image" },
  { intent: "document", titleKey: "onboarding.workflow.document.title", destination: "/create/document" },
  { intent: "presentation", titleKey: "onboarding.workflow.presentation.title", destination: "/create/presentation" },
  { intent: "project", titleKey: "onboarding.workflow.project.title", destination: "/projects?create=1" },
  { intent: "research", titleKey: "onboarding.workflow.research.title", destination: "/create/research" },
] as const;

const serverAuthenticatedDestinations = new Set([
  "/create/document",
  "/create/image",
  "/create/research",
  "/create/presentation",
  "/projects",
]);

for (const profile of profiles) {
  for (const target of workflowTargets) {
    test(`localized ${target.intent} choice routes and persists (${profile.locale})`, async ({ page }) => {
      test.setTimeout(90_000);
      const traffic = await installProviderFreeApiDouble(page, profile.locale);
      await page.setViewportSize({ width: 375, height: 812 });
      await page.goto("/projects");

      const dialog = page.getByRole("dialog");
      await expect(dialog).toBeVisible();
      await expect(page.locator("html")).toHaveAttribute("lang", profile.lang);
      await expect(page.locator("html")).toHaveAttribute("dir", profile.dir);
      await dialog.getByRole("button", { name: translate(profile.locale, "onboarding.continue") }).click();
      await dialog.getByRole("button", { name: translate(profile.locale, "onboarding.chooseAction") }).click();

      const expectedChoices = workflowTargets.map((choice) => translate(profile.locale, choice.titleKey)).sort();
      const choiceTiles = dialog.locator(".onboarding-workflow");
      await expect(choiceTiles).toHaveCount(6);
      const actualChoices = (await choiceTiles.locator("strong").allTextContents()).map((name) => name.trim()).sort();
      expect(actualChoices).toEqual(expectedChoices);

      const choiceTitle = translate(profile.locale, target.titleKey);
      const choice = choiceTiles.filter({ hasText: choiceTitle });
      await expect(choice).toHaveCount(1);
      await choice.focus();
      await expect(choice).toBeFocused();
      await page.keyboard.press("Enter");
      await expect(dialog).toBeHidden();
      await expect(page).toHaveURL((url) => url.pathname + url.search === target.destination);

      expect(traffic.csrfRequests).toEqual(["GET /api/auth/csrf"]);
      expect(traffic.completionRequests).toHaveLength(1);
      expect(traffic.completionRequests[0]).toMatchObject({
        path: "/api/auth/onboarding/complete",
        csrfToken: traffic.csrfToken,
        body: {
          displayName: "Route Test User",
          preferredLanguage: profile.locale,
          defaultGenerationLanguage: profile.locale,
          intent: target.intent,
        },
      });
      expect(traffic.apiCalls.filter((call) => !call.startsWith("GET "))).toEqual(["POST /api/auth/onboarding/complete"]);
      expect(traffic.unexpectedApiCalls).toEqual([]);
      expect(traffic.externalRequests).toEqual([]);

      const priorAuthReads = traffic.authMeResponses.length;
      await page.reload();
      const destinationPath = target.destination.split("?")[0];
      if (serverAuthenticatedDestinations.has(destinationPath)) {
        // The selected destination (including `/projects?create=1`) was checked above.
        // On a later unauthenticated reload, current main's server gate carries only
        // the protected pathname in `next`, so assert that exact gate contract here.
        await expect(page).toHaveURL((url) => url.pathname === "/login" && url.searchParams.get("next") === destinationPath);
      } else {
        await expect(page).toHaveURL((url) => url.pathname + url.search === target.destination);
      }
      await expect.poll(() => traffic.authMeResponses.length).toBeGreaterThan(priorAuthReads);
      await expect(page.getByRole("dialog")).toHaveCount(0);
      expect(traffic.state).toMatchObject({ completedAt: "2026-11-30T00:00:00.000Z", onboardingIntent: target.intent });
      expect(traffic.unexpectedApiCalls).toEqual([]);
      expect(traffic.externalRequests).toEqual([]);
    });
  }
}
