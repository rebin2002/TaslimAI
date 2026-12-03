import { randomUUID } from "node:crypto";
import type { Page, Route } from "@playwright/test";
import { apiJson, test, expect, registerInUi, E2E_PASSWORD } from "./fixtures";
import {
  legacySocialActiveJobStorageKey,
  legacySocialDraftStorageKey,
  socialActiveJobStorageKey,
  socialDraftStorageKey,
} from "../src/lib/socialStudioState";
import { installSocialIsolationRoutes, seedSocialResources, type AuthSnapshot } from "./social-isolation-fixtures";

test("the same-origin route asks an older Social client to reload before forwarding its draft", async ({ request }) => {
  const response = await request.post("/api/social-generation/jobs", { data: { prompt: "synthetic legacy draft" } });
  expect(response.status()).toBe(409);
  expect((await response.json()).error.code).toBe("SOCIAL_CLIENT_REFRESH_REQUIRED");
});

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

test("real Social tabs isolate seeded file, Asset, active-job, and legacy IDs across clone, failed revalidation, and reload", async ({ context, page }) => {
  test.setTimeout(150_000);
  const routes = await installSocialIsolationRoutes(context);
  const id = randomUUID();
  const userA = { displayName: "Social seeded owner A", email: `social-seed-a-${id}@example.test`, password: E2E_PASSWORD };
  const userB = { displayName: "Social seeded owner B", email: `social-seed-b-${id}@example.test`, password: E2E_PASSWORD };
  await registerInUi(page, userA);
  const authA = await apiJson<AuthSnapshot>(page.request, "GET", "/api/auth/me");
  const aResources = await seedSocialResources(page, authA.personalWorkspace.id, "A");
  routes.projectedAssetIds.add(aResources.asset.id);

  const legacyMarker = `UNOWNED_LEGACY_SOCIAL_${id}`;
  const legacyJobId = randomUUID();
  const legacyDraftKey = legacySocialDraftStorageKey(authA.personalWorkspace.id);
  const legacyJobKey = legacySocialActiveJobStorageKey(authA.personalWorkspace.id);
  const legacyDraftRaw = JSON.stringify({
    projectId: "",
    selectedFiles: [randomUUID()],
    selectedAssets: [randomUUID()],
    prompt: legacyMarker,
    socialType: "general",
    platform: "multi",
    tone: "professional",
    language: "auto",
    audience: "",
    brandVoice: "",
    callToAction: "",
    includeHashtags: true,
    includeEmojis: false,
    generateVariants: true,
  });
  await page.evaluate(({ draftKey, jobKey, draftRaw, jobId }) => {
    window.sessionStorage.setItem(draftKey, draftRaw);
    window.sessionStorage.setItem(jobKey, jobId);
  }, { draftKey: legacyDraftKey, jobKey: legacyJobKey, draftRaw: legacyDraftRaw, jobId: legacyJobId });

  const aDraftKey = socialDraftStorageKey({ userId: authA.user.id, workspaceId: authA.personalWorkspace.id });
  const aJobKey = socialActiveJobStorageKey({ userId: authA.user.id, workspaceId: authA.personalWorkspace.id });
  expect(aDraftKey).toBeTruthy();
  expect(aJobKey).toBeTruthy();
  await page.goto("/create/social");
  await expect(page.locator(".profile-name")).toHaveText(userA.displayName);
  const formA = page.locator(".social-studio-form-card");
  const aFileOption = formA.locator("label.social-selection-option").filter({ hasText: aResources.file.originalFileName });
  const aAssetOption = formA.locator("label.social-selection-option").filter({ hasText: aResources.asset.name });
  await expect(aFileOption).toBeVisible();
  await expect(aAssetOption).toBeVisible();
  await aFileOption.getByRole("checkbox").check();
  await aAssetOption.getByRole("checkbox").check();
  await page.locator("#social-prompt").fill(`Synthetic account A source review ${id}`);
  await expect(aFileOption.getByRole("checkbox")).toBeChecked();
  await expect(aAssetOption.getByRole("checkbox")).toBeChecked();

  const readDraftEnvelope = async (target: Page, key: string) => target.evaluate((storageKey) => {
    const raw = window.sessionStorage.getItem(storageKey);
    return raw ? JSON.parse(raw) as { u: string; w: string; d: { prompt: string; selectedFiles: string[]; selectedAssets: string[] } } : null;
  }, key);
  const readJobEnvelope = async (target: Page, key: string) => target.evaluate((storageKey) => {
    const raw = window.sessionStorage.getItem(storageKey);
    return raw ? JSON.parse(raw) as { v: number; u: string; w: string; savedAt: number; d: string } : null;
  }, key);
  const hasRetainedLegacyValue = async (target: Page, key: string, rawValue: string) => target.evaluate(({ sourceKey, expectedValue }) => {
    const original = window.sessionStorage.getItem(sourceKey);
    const quarantinePrefix = `taslim:legacy-quarantine:v1:${encodeURIComponent(sourceKey)}:`;
    const entries = Array.from({ length: window.sessionStorage.length }, (_, index) => {
      const entryKey = window.sessionStorage.key(index);
      return entryKey ? [entryKey, window.sessionStorage.getItem(entryKey)] as const : null;
    }).filter((entry): entry is readonly [string, string | null] => entry !== null);
    return original === expectedValue || entries.some(([entryKey, value]) => entryKey.startsWith(quarantinePrefix) && value === expectedValue);
  }, { sourceKey: key, expectedValue: rawValue });

  await expect.poll(async () => readDraftEnvelope(page, aDraftKey!)).toMatchObject({
    u: authA.user.id,
    w: authA.personalWorkspace.id,
    d: {
      prompt: `Synthetic account A source review ${id}`,
      selectedFiles: [aResources.file.id],
      selectedAssets: [aResources.asset.id],
    },
  });
  expect(await hasRetainedLegacyValue(page, legacyDraftKey, legacyDraftRaw)).toBe(true);
  expect(await hasRetainedLegacyValue(page, legacyJobKey, legacyJobId)).toBe(true);
  await expect(page.locator("body")).not.toContainText(legacyMarker);
  expect(routes.generationJobReads).not.toContain(legacyJobId);

  const aCreateResponsePromise = page.waitForResponse((response) => {
    const url = new URL(response.url());
    return response.request().method() === "POST" && url.pathname === "/api/social-generation/jobs";
  });
  await page.getByRole("button", { name: /create social content/i }).click();
  const aCreateResponse = await aCreateResponsePromise;
  expect(aCreateResponse.status()).toBe(202);
  const aCreated = await aCreateResponse.json() as { job: { id: string } };
  const aJobId = aCreated.job.id;
  expect(aJobId).toMatch(/^[0-9a-f-]{36}$/i);
  await expect(page.locator(".social-generation-state")).toBeVisible();
  await expect.poll(async () => readJobEnvelope(page, aJobKey!)).toMatchObject({
    v: 1,
    u: authA.user.id,
    w: authA.personalWorkspace.id,
    d: aJobId,
  });
  expect(routes.submissions).toHaveLength(1);
  expect(routes.submissions[0]).toMatchObject({
    expectedUserId: authA.user.id,
    payload: {
      workspaceId: authA.personalWorkspace.id,
      prompt: `Synthetic account A source review ${id}`,
      assetIds: [aResources.asset.id],
      attachmentIds: [aResources.file.id],
    },
  });

  // Opening a same-origin tab with an opener clones sessionStorage in Chromium. Both real tabs
  // now restore the same authenticated owner's selected IDs and active job pointer.
  await page.evaluate(() => {
    const link = document.createElement("a");
    link.id = "social-session-clone-link";
    link.href = "/create/social";
    link.target = "_blank";
    link.rel = "opener";
    link.textContent = "Open cloned Social tab";
    document.body.appendChild(link);
  });
  const popupPromise = page.waitForEvent("popup");
  await page.locator("#social-session-clone-link").click();
  const second = await popupPromise;
  await expect(second).toHaveURL(/\/create\/social/);
  await expect(second.locator(".profile-name")).toHaveText(userA.displayName);
  await expect(second.locator(".social-generation-state")).toBeVisible();
  await expect.poll(async () => readJobEnvelope(second, aJobKey!)).toMatchObject({
    v: 1,
    u: authA.user.id,
    w: authA.personalWorkspace.id,
    d: aJobId,
  });
  await expect.poll(async () => readDraftEnvelope(second, aDraftKey!)).toMatchObject({
    u: authA.user.id,
    w: authA.personalWorkspace.id,
    d: { selectedFiles: [aResources.file.id], selectedAssets: [aResources.asset.id] },
  });
  await expect.poll(() => routes.generationJobReads.includes(aJobId)).toBe(true);
  expect(await hasRetainedLegacyValue(second, legacyDraftKey, legacyDraftRaw)).toBe(true);
  expect(await hasRetainedLegacyValue(second, legacyJobKey, legacyJobId)).toBe(true);

  let failedSessionChecks = 0;
  const failOwnerRevalidation = async (route: Route) => {
    failedSessionChecks += 1;
    await route.fulfill({ status: 503, contentType: "application/json", body: "{}" });
  };
  await page.route("**/api/auth/me", failOwnerRevalidation);
  await registerInUi(second, userB);
  await expect(page.getByText("Unable to verify your session. Please try again.")).toBeVisible();
  await expect(page.locator(".social-generation-state")).toBeHidden();
  expect(failedSessionChecks).toBeGreaterThan(0);
  await expect.poll(async () => readJobEnvelope(page, aJobKey!)).toMatchObject({
    v: 1,
    u: authA.user.id,
    w: authA.personalWorkspace.id,
    d: aJobId,
  });
  await expect.poll(async () => readDraftEnvelope(page, aDraftKey!)).toMatchObject({
    u: authA.user.id,
    w: authA.personalWorkspace.id,
    d: { selectedFiles: [aResources.file.id], selectedAssets: [aResources.asset.id] },
  });
  expect(await hasRetainedLegacyValue(page, legacyDraftKey, legacyDraftRaw)).toBe(true);
  expect(await hasRetainedLegacyValue(second, legacyJobKey, legacyJobId)).toBe(true);

  await page.unroute("**/api/auth/me", failOwnerRevalidation);
  const readsBeforeRetry = routes.generationJobReads.length;
  await page.getByRole("button", { name: "Retry", exact: true }).click();
  await expect(page.locator(".profile-name")).toHaveText(userB.displayName);
  await expect(page.locator("#social-prompt")).toHaveValue("");
  await expect(second.locator(".profile-name")).toHaveText(userB.displayName);
  await expect.poll(async () => page.evaluate((key) => window.sessionStorage.getItem(key), aDraftKey!)).toBeNull();
  await expect.poll(async () => page.evaluate((key) => window.sessionStorage.getItem(key), aJobKey!)).toBeNull();
  await expect.poll(async () => second.evaluate((key) => window.sessionStorage.getItem(key), aDraftKey!)).toBeNull();
  await expect.poll(async () => second.evaluate((key) => window.sessionStorage.getItem(key), aJobKey!)).toBeNull();
  expect(await hasRetainedLegacyValue(page, legacyDraftKey, legacyDraftRaw)).toBe(true);
  expect(await hasRetainedLegacyValue(page, legacyJobKey, legacyJobId)).toBe(true);
  expect(await hasRetainedLegacyValue(second, legacyDraftKey, legacyDraftRaw)).toBe(true);
  expect(await hasRetainedLegacyValue(second, legacyJobKey, legacyJobId)).toBe(true);
  const readsAfterBIdentity = routes.generationJobReads.length;
  await page.waitForTimeout(1_500);
  expect(routes.generationJobReads.slice(readsAfterBIdentity)).not.toContain(aJobId);
  expect(routes.generationJobReads.slice(readsBeforeRetry)).not.toContain(legacyJobId);

  const authB = await apiJson<AuthSnapshot>(second.request, "GET", "/api/auth/me");
  expect(authB.user.id).not.toBe(authA.user.id);
  const bResources = await seedSocialResources(second, authB.personalWorkspace.id, "B");
  routes.projectedAssetIds.add(bResources.asset.id);
  await second.goto("/create/social");
  await expect(second.locator(".profile-name")).toHaveText(userB.displayName);
  const formB = second.locator(".social-studio-form-card");
  const bFileOption = formB.locator("label.social-selection-option").filter({ hasText: bResources.file.originalFileName });
  const bAssetOption = formB.locator("label.social-selection-option").filter({ hasText: bResources.asset.name });
  await expect(bFileOption).toBeVisible();
  await expect(bAssetOption).toBeVisible();
  await expect(formB.locator("label.social-selection-option").filter({ hasText: aResources.file.originalFileName })).toHaveCount(0);
  await expect(formB.locator("label.social-selection-option").filter({ hasText: aResources.asset.name })).toHaveCount(0);
  await bFileOption.getByRole("checkbox").check();
  await bAssetOption.getByRole("checkbox").check();
  await second.locator("#social-prompt").fill(`Synthetic account B source review ${id}`);
  const bDraftKey = socialDraftStorageKey({ userId: authB.user.id, workspaceId: authB.personalWorkspace.id });
  const bJobKey = socialActiveJobStorageKey({ userId: authB.user.id, workspaceId: authB.personalWorkspace.id });
  expect(bDraftKey).toBeTruthy();
  expect(bJobKey).toBeTruthy();
  await expect.poll(async () => readDraftEnvelope(second, bDraftKey!)).toMatchObject({
    u: authB.user.id,
    w: authB.personalWorkspace.id,
    d: {
      prompt: `Synthetic account B source review ${id}`,
      selectedFiles: [bResources.file.id],
      selectedAssets: [bResources.asset.id],
    },
  });
  const bCreateResponsePromise = second.waitForResponse((response) => {
    const url = new URL(response.url());
    return response.request().method() === "POST" && url.pathname === "/api/social-generation/jobs";
  });
  await second.getByRole("button", { name: /create social content/i }).click();
  const bCreateResponse = await bCreateResponsePromise;
  expect(bCreateResponse.status()).toBe(202);
  const bCreated = await bCreateResponse.json() as { job: { id: string } };
  const bJobId = bCreated.job.id;
  expect(bJobId).not.toBe(aJobId);
  await expect(second.locator(".social-generation-state")).toBeVisible();
  await expect.poll(async () => readJobEnvelope(second, bJobKey!)).toMatchObject({
    v: 1,
    u: authB.user.id,
    w: authB.personalWorkspace.id,
    d: bJobId,
  });
  expect(routes.submissions).toHaveLength(2);
  expect(routes.submissions[1]).toMatchObject({
    expectedUserId: authB.user.id,
    payload: {
      workspaceId: authB.personalWorkspace.id,
      prompt: `Synthetic account B source review ${id}`,
      assetIds: [bResources.asset.id],
      attachmentIds: [bResources.file.id],
    },
  });
  expect(routes.submissions[1].payload.assetIds).not.toContain(aResources.asset.id);
  expect(routes.submissions[1].payload.attachmentIds).not.toContain(aResources.file.id);

  await second.reload();
  await expect(second.locator(".profile-name")).toHaveText(userB.displayName);
  await expect(second.locator(".social-generation-state")).toBeVisible();
  await expect.poll(async () => readJobEnvelope(second, bJobKey!)).toMatchObject({
    v: 1,
    u: authB.user.id,
    w: authB.personalWorkspace.id,
    d: bJobId,
  });
  await expect.poll(async () => readDraftEnvelope(second, bDraftKey!)).toMatchObject({
    u: authB.user.id,
    w: authB.personalWorkspace.id,
    d: { selectedFiles: [bResources.file.id], selectedAssets: [bResources.asset.id] },
  });
  expect(routes.generationJobReads).toContain(bJobId);
  expect(routes.generationJobReads).not.toContain(legacyJobId);
  expect(routes.blockedExternalRequests).toEqual([]);
  await second.close();
});
