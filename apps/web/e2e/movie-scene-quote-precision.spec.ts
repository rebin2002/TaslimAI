import { apiJson, expect, test } from "./fixtures";
import type { MovieProject } from "../src/lib/api";

test("shows the exact fractional USD maximum before confirming a scene clip", async ({ authenticatedPage: page }) => {
  const { personalWorkspace } = await apiJson<{ personalWorkspace: { id: string } }>(page.request, "GET", "/api/auth/me");
  const { project } = await apiJson<{ project: MovieProject }>(page.request, "POST", "/api/movie-studio/projects", {
    workspaceId: personalWorkspace.id, mode: "Full", durationSeconds: 5,
    title: "Fractional quote", description: "Show the exact clip price.",
  });
  const projectPath = `/api/movie-studio/projects/${project.id}`;
  const act = await apiJson<{ id: string }>(page.request, "POST", `${projectPath}/acts`, { title: "Arrival", summary: "A courier arrives." });
  const sequence = await apiJson<{ id: string }>(page.request, "POST", `/api/movie-studio/acts/${act.id}/sequences`, {
    title: "At the station", summary: "The courier waits on the platform.",
  });
  const scene = await apiJson<{ id: string }>(page.request, "POST", `/api/movie-studio/sequences/${sequence.id}/scenes`, {
    title: "First train", summary: "A train approaches.",
  });
  const projectWithScene = await apiJson<MovieProject>(page.request, "GET", projectPath);
  const scenePath = `${projectPath}/scenes/${scene.id}`;
  const maximumUsd = 0.00001234;
  const quoteFingerprint = "12".repeat(32);
  const priceIntent = {
    durationSeconds: 5, sourceResolution: "720p", targetResolution: "720p", qualityTier: "standard",
    processingPath: "native", retryAttempts: 0, upscalingRequested: false, upscalePasses: 0,
  };
  let previewCount = 0;
  const submissions: unknown[] = [];
  await page.route(`**${scenePath}/generation-preview`, async (route) => {
    previewCount++;
    await route.fulfill({ json: {
      ...priceIntent, executionProfileVerified: true, canConfirmCost: true,
      costGuardrails: { estimatedProviderCostKnown: true, estimatedProviderCostUsd: maximumUsd, currency: "USD" },
      providerKey: "test-video", providerModelKey: "test-model", priceIntent, quoteFingerprint,
    } });
  });
  await page.route(`**${scenePath}/generate`, async (route) => {
    submissions.push(route.request().postDataJSON());
    await route.fulfill({ status: 202, json: { project: projectWithScene, job: { id: "test-job" }, clipId: "test-clip" } });
  });

  await page.goto(`/create/movie/${project.id}/scenes`);
  await page.locator(".language-select select").first().selectOption("en");
  await expect(page.locator("html")).toHaveAttribute("lang", "en");
  await page.getByRole("button", { name: "Preview price & generate" }).click();
  const confirmation = page.getByRole("region", { name: "Review short-form profile and price" });
  await expect(confirmation.getByText("Estimated provider cost (maximum)", { exact: true })).toBeVisible();
  await expect(confirmation.locator(".movie-cost-readout strong")).toHaveText("$0.00001234");
  expect(submissions).toHaveLength(0);

  await confirmation.getByRole("button", { name: "Confirm estimate and queue" }).click();
  await expect(confirmation).toBeHidden();
  expect(previewCount).toBe(1);
  expect(submissions).toHaveLength(1);
  expect(submissions[0]).toMatchObject({
    confirmationAccepted: true, expectedProviderCostUsd: maximumUsd, expectedPriceIntent: priceIntent,
    expectedQuoteFingerprint: quoteFingerprint, expectedProviderKey: "test-video", expectedProviderModelKey: "test-model",
  });
});
