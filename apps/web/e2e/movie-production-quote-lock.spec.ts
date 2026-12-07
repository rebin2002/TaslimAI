import { test, expect } from "./fixtures";
import { apiJson } from "./fixtures";
import { seedMovieOperationalRecords } from "./movie-v2-operational-fixtures";
import type { MovieProductionVersion, MovieProject } from "../src/lib/api";
import { languagePackIds, legacyLocaleForLanguagePack, translateLanguagePack } from "../src/lib/languagePackRegistry";
import type { LanguagePackId } from "../src/lib/languagePackTypes";

const quoteLocales: LanguagePackId[] = ["ar", "ku", "zh-CN", "en"];
const localeTags: Record<LanguagePackId, string> = { en: "en", ar: "ar", ku: "ckb", "zh-CN": "zh-CN" };

function deferred() {
  let resolve: (() => void) | undefined;
  const promise = new Promise<void>((complete) => { resolve = complete; });
  return { promise, resolve: () => resolve?.() };
}

test("keeps the quoted production profile fixed while confirmation is pending", async ({ authenticatedPage: page }) => {
  await page.goto("/create/movie");
  await page.getByRole("tab", { name: /full movie/i }).first().click();
  await page.getByLabel("Movie title").fill("E2E Quote Lock Movie");
  await page.getByLabel("Describe your movie").fill("Provider-free profile confirmation test.");
  await page.getByRole("button", { name: /create full project/i }).click();
  await expect(page).toHaveURL(/\/create\/movie\/[0-9a-f-]+\/overview$/i);

  const projectId = page.url().match(/\/create\/movie\/([0-9a-f-]+)\/overview$/i)?.[1];
  expect(projectId).toBeTruthy();
  const fixture = await seedMovieOperationalRecords(page, projectId!);
  const project = await apiJson<MovieProject>(page.request, "GET", `/api/movie-studio/projects/${projectId}`);
  const shot = project.scenes.flatMap((scene) => scene.shots).find((candidate) => candidate.id === fixture.shotId);
  expect(shot).toBeDefined();
  const keyframe = shot?.productionVersions.find((version) => version.id === fixture.keyframeId);
  expect(keyframe).toBeDefined();
  const now = new Date().toISOString();
  const motion: MovieProductionVersion = {
    ...keyframe!,
    id: "a0000000-0000-0000-0000-000000000001",
    versionNumber: Math.max(...(shot?.productionVersions.map((version) => version.versionNumber) ?? [0])) + 1,
    stage: "MotionPreview",
    status: "Approved",
    label: "Provider-free approved motion fixture",
    sourceVersionId: keyframe!.id,
    generationJobId: null,
    assetId: null,
    createdAt: now,
    updatedAt: now,
    execution: null,
  };
  shot!.productionVersions.push(motion);

  await page.route(`**/api/movie-studio/projects/${projectId}`, async (route) => {
    if (route.request().method() !== "GET") return route.continue();
    await route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify(project) });
  });
  let preflightStarted = deferred();
  let allowPreflightResponse = deferred();
  let preflightCallCount = 0;
  await page.route(`**/api/movie-studio/shots/${fixture.shotId}/production/preflight**`, async (route) => {
    const started = preflightStarted;
    const allowResponse = allowPreflightResponse;
    preflightCallCount += 1;
    started.resolve();
    await allowResponse.promise;
    await route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({
        schemaVersion: 2,
        canProceed: true,
        decision: "ready",
        summary: "Provider-free test quote",
        priceIntent: { currency: "USD", expectedMaximumAmountUsd: 0.26, quoteFingerprint: "provider-free-e2e-quote" },
      }),
    });
  });

  let queuedInput: Record<string, unknown> | null = null;
  await page.route(`**/api/movie-studio/shots/${fixture.shotId}/production/render`, async (route) => {
    queuedInput = route.request().postDataJSON() as Record<string, unknown>;
    await route.fulfill({ status: 202, contentType: "application/json", body: JSON.stringify({ accepted: true }) });
  });

  await page.goto(`/create/movie/${projectId}/production`);
  const tierGroup = page.getByRole("group", { name: "Choose finish level" });
  const upgradeTier = tierGroup.getByRole("button", { name: /Upgrade/ });
  await upgradeTier.click();
  await expect(upgradeTier).toHaveAttribute("aria-pressed", "true");
  expect(languagePackIds).toEqual(["en", "ar", "ku", "zh-CN"]);
  for (const packId of quoteLocales) {
    preflightStarted = deferred();
    allowPreflightResponse = deferred();
    const previousPreflightCalls = preflightCallCount;
    await page.locator(".language-select select").first().selectOption(packId);
    await expect(page.locator("html")).toHaveAttribute("lang", localeTags[packId]);
    const createButton = page.getByRole("button", { name: "Create master pass" });
    await createButton.click();
    await preflightStarted.promise;
    const checkingQuote = translateLanguagePack(packId, "movieBody.production.checkingQuote");
    const pendingButton = page.getByRole("button", { name: checkingQuote });
    await expect(pendingButton).toBeVisible();
    await expect(pendingButton).toBeDisabled();
    await expect(upgradeTier).toBeDisabled();
    await expect(tierGroup.getByRole("button", { name: /Master/ })).toBeDisabled();
    await pendingButton.evaluate((button: HTMLButtonElement) => button.click());
    expect(preflightCallCount).toBe(previousPreflightCalls + 1);
    expect(queuedInput).toBeNull();

    allowPreflightResponse.resolve();
    const confirmationTitle = translateLanguagePack(packId, "movieBody.production.confirmPass");
    const confirmation = page.getByRole("dialog", { name: confirmationTitle });
    await expect(confirmation).toBeVisible();
    await expect(confirmation).toContainText(translateLanguagePack(packId, "movieBody.production.renderQuoteDetail", { resolution: "1080p", quality: "Cinematic" }));
    await expect(confirmation.getByText(translateLanguagePack(packId, "movieBody.production.maximumEstimatedPrice"), { exact: true })).toBeVisible();
    const browserFormattedAmount = await page.evaluate(({ locale, amount, currency }) => new Intl.NumberFormat(locale, { style: "currency", currency, maximumFractionDigits: 8 }).format(amount), { locale: legacyLocaleForLanguagePack(packId), amount: 0.26, currency: "USD" });
    await expect(confirmation.locator(".movie-production-confirmation-preview strong").first()).toHaveText(browserFormattedAmount);
    await expect(page.getByRole("button", { name: "Create master pass" })).toBeDisabled();

    const confirmLabel = translateLanguagePack(packId, "movieBody.production.confirmAndQueue");
    await expect(confirmation.getByRole("button", { name: confirmLabel })).toBeEnabled();
    if (packId === "en") {
      await confirmation.getByRole("button", { name: confirmLabel }).click();
    } else {
      await confirmation.getByRole("button", { name: translateLanguagePack(packId, "movieBody.production.notNow") }).click();
      expect(queuedInput).toBeNull();
    }
  }

  await expect.poll(() => queuedInput).not.toBeNull();
  expect(queuedInput).toMatchObject({
    targetResolution: "1080p",
    qualityTier: "Cinematic",
    confirmationAccepted: true,
    expectedMaximumAmountUsd: 0.26,
    expectedQuoteFingerprint: "provider-free-e2e-quote",
  });
});
