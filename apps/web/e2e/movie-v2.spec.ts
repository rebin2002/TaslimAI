import type { Page } from "@playwright/test";
import { test, expect } from "./fixtures";

async function holdNextSessionCheck(page: Page) {
  let resume!: () => void;
  const gate = new Promise<void>((resolve) => { resume = resolve; });
  await page.route("**/api/auth/me", async (route) => {
    await gate;
    await route.continue();
  }, { times: 1 });
  return resume;
}

test.describe("Movie Studio V2 browser smoke", () => {
  test("keeps the editing position in a Full Movie brief when returning to the browser tab", async ({ authenticatedPage: page }) => {
    await page.goto("/create/movie");
    await page.getByRole("tab", { name: /full movie/i }).first().click();
    await page.getByLabel("Movie title").fill("Editing a movie guide");
    await page.getByRole("button", { name: /create full project/i }).click();
    await page.getByRole("button", { name: "Project settings", exact: true }).click();
    await page.getByText("Movie Guide / Continuity Guide", { exact: true }).click();
    const field = page.getByRole("textbox", { name: "Visual language" });
    const draft = "Soft light through the windows";
    await field.fill(draft);
    await page.mouse.move(10, 240);
    // Deliver the foreground events used by real tabs and hold the session
    // response long enough to check the concealed page's actual layout.
    const resume = await holdNextSessionCheck(page);
    let scrollBefore: number;
    try {
      const check = page.waitForRequest("**/api/auth/me");
      scrollBefore = await field.evaluate(async (input: HTMLInputElement) => {
        await document.fonts.ready;
        input.setSelectionRange(5, 10, "backward");
        input.scrollIntoView({ block: "center", behavior: "instant" });
        // Let focus/selection scrolling settle. Read the position and signal
        // the tab return in the same task so setup movement isn't attributed to it.
        let position = window.scrollY;
        for (let stableFrames = 0; stableFrames < 2;) {
          await new Promise<number>((resolve) => requestAnimationFrame(resolve));
          stableFrames = window.scrollY === position ? stableFrames + 1 : 0;
          position = window.scrollY;
        }
        document.dispatchEvent(new Event("visibilitychange"));
        window.dispatchEvent(new FocusEvent("focus"));
        return position;
      });
      expect(scrollBefore).toBeGreaterThan(100);
      await check;
      await expect(field).toBeHidden();
      const scrollWhileHidden = await page.evaluate(() => window.scrollY);
      expect(Math.abs(scrollWhileHidden - scrollBefore), `Before tab return: ${scrollBefore}, during check: ${scrollWhileHidden}`).toBeLessThanOrEqual(1);
    } finally {
      resume();
    }

    await expect(field).toBeFocused();
    await expect(field).toHaveValue(draft);
    expect(await field.evaluate((input: HTMLInputElement) => [input.selectionStart, input.selectionEnd, input.selectionDirection])).toEqual([5, 10, "backward"]);
    expect(Math.abs(await page.evaluate(() => window.scrollY) - scrollBefore)).toBeLessThanOrEqual(1);
    await page.mouse.wheel(0, -160);
    await expect.poll(() => page.evaluate(() => window.scrollY)).toBeLessThan(scrollBefore - 100);
    await page.keyboard.type("sun");
    await expect(field).toHaveValue("Soft sun through the windows");
  });

  test("accepts the first wheel gesture on tab return and keeps scrolling without a click", async ({ authenticatedPage: page }) => {
    await page.goto("/create/movie");
    await page.getByRole("tab", { name: /full movie/i }).first().click();
    await page.getByLabel("Movie title").fill("Editing a movie guide");
    await page.getByRole("button", { name: /create full project/i }).click();
    await page.getByRole("button", { name: "Project settings", exact: true }).click();
    await page.getByText("Movie Guide / Continuity Guide", { exact: true }).click();
    const field = page.getByRole("textbox", { name: "Visual language" });
    await field.fill("Keep the evening light");
    await field.evaluate((input) => input.scrollIntoView({ block: "center", behavior: "instant" }));
    // Leave the pointer over the page gutter to isolate document scrolling
    // from textarea scrolling. No pointer movement or click follows.
    await page.mouse.move(10, 240);
    const readScroll = () => page.evaluate(() => window.scrollY);
    const resume = await holdNextSessionCheck(page);
    let initialScroll: number;
    try {
      const check = page.waitForRequest("**/api/auth/me");
      await page.evaluate(() => window.dispatchEvent(new FocusEvent("focus")));
      await check;
      await expect(field).toBeHidden();
      initialScroll = await readScroll();
      expect(initialScroll).toBeGreaterThan(320);
      await page.mouse.wheel(0, -160);
      await expect.poll(readScroll).toBeLessThan(initialScroll - 100);
    } finally {
      resume();
    }

    await expect(field).toBeVisible();
    await expect(field).toBeFocused();
    const restoredScroll = await readScroll();
    expect(restoredScroll).toBeLessThan(initialScroll - 100);
    await page.mouse.wheel(0, -160);
    await expect.poll(readScroll).toBeLessThan(restoredScroll - 100);
    await expect(field).toHaveValue("Keep the evening light");
  });

  test("creates a Full Movie project and navigates every production room without fake output", async ({ authenticatedPage: page }) => {
    test.setTimeout(120_000);
    await page.goto("/create/movie");
    await expect(page.getByRole("heading", { name: /movie studio/i })).toBeVisible();

    await page.getByRole("tab", { name: /full movie/i }).first().click();
    await page.getByLabel("Movie title").fill("E2E Movie V2 Workspace");
    await expect(page.locator(".movie-brief-card input, .movie-brief-card select, .movie-brief-card textarea")).toHaveCount(1);
    await expect(page.getByText("AI Director Check", {exact: true})).toHaveCount(0);
    const submitted = page.waitForRequest("**/api/movie-studio/projects/full-draft");
    await page.getByRole("button", { name: /create full project/i }).click();

    await expect(page).toHaveURL(/\/create\/movie\/[0-9a-f-]+\/overview$/i);
    expect((await submitted).postDataJSON()).toEqual({ title: "E2E Movie V2 Workspace", workspaceId: expect.any(String) });
    const projectUrl = page.url();
    const projectId = projectUrl.match(/\/create\/movie\/([0-9a-f-]+)\/overview$/i)?.[1];
    expect(projectId).toBeTruthy();
    await expect(page.getByRole("heading", { name: "E2E Movie V2 Workspace", level: 1 })).toBeVisible({ timeout: 20_000 });
    await expect(page.getByText("No output yet")).toBeVisible();
    await expect(page.getByText("No generated footage yet")).toBeVisible();

    await page.getByRole("link", { name: "Scenes", exact: true }).click();
    await page.getByPlaceholder("Scene title").fill("Morning street");
    await page.getByPlaceholder("One-line scene intent").fill("Establish the street before Mara arrives.");
    await page.getByRole("button", { name: "Add scene", exact: true }).click();
    await page.getByRole("button", { name: "Add shot", exact: true }).click();
    const editor = page.locator(".movie-shot-editor");
    await expect(editor.getByRole("textbox", { name: "Short shot title", exact: true })).toBeFocused();
    await editor.getByLabel("Short shot title").fill("Morning crossing");
    await editor.getByText("Story and setting", { exact: true }).click();
    await editor.getByLabel("Shot purpose").fill("Establish the quiet morning mood.");
    await editor.getByLabel("Shot description").fill("Mara crosses into the morning light.");
    await editor.getByLabel("Subjects / characters").fill("Mara");
    await editor.getByLabel("Location / set").fill("Old city street set");
    await editor.getByLabel("Expected duration").fill("6");
    await editor.locator("summary").filter({ hasText: "Quality & production" }).click();
    await editor.getByLabel("Production requirements").fill("Canvas bag and restrained crossing performance.");
    await editor.locator("summary").filter({ hasText: "Cinematography" }).click();
    await editor.getByLabel("Camera / framing").fill("Medium-wide, eye level");
    await editor.getByRole("button", { name: /Camera movement/i }).click();
    const camera = page.getByRole("dialog", { name: "Camera movement" });
    await camera.getByRole("button", { name: "Pan left" }).click();
    await camera.getByRole("button", { name: "Apply" }).click();
    await expect(editor.getByRole("textbox", { name: "Camera movement" })).toHaveValue(/Pan the camera left/);
    await editor.locator("summary").filter({ hasText: /^Continuity$/ }).click();
    await editor.getByLabel("Continuity references").fill("Cool dawn palette; follows the empty street.");
    await editor.getByRole("button", { name: "Add planned shot", exact: true }).click();
    await expect(page.locator(".movie-shot-plan-card").getByText("Morning crossing")).toBeVisible();
    await expect(page.getByText("1/1 ready for Storyboard")).toBeVisible();
    await expect(page.getByText("creating a shot never starts generation")).toBeVisible();

    await page.getByRole("button", { name: "Create manually" }).click();
    await page.getByPlaceholder("Scene title").fill("Second scene");
    await page.getByPlaceholder("One-line scene intent").fill("A quieter closing beat.");
    await page.getByRole("button", { name: "Add scene", exact: true }).click();
    const inspector = page.locator(".movie-scene-inspector");
    await expect(inspector.getByRole("heading", { name: "Second scene", exact: true })).toBeVisible();
    await page.locator(".movie-scene-list-main").filter({ hasText: "Morning street" }).click();
    await expect(inspector.getByRole("heading", { name: "Morning street", exact: true })).toBeVisible();
    await expect(inspector.locator(".movie-inspector-content")).toHaveCount(1);
    await expect(inspector.locator(".movie-shot-plan")).toHaveCount(1);

    for (const room of ["Story", "Cast", "World", "Scenes", "Storyboard", "Production", "Team"]) {
      await page.getByRole("link", { name: room, exact: true }).click();
      await expect(page).toHaveURL(new RegExp(`/create/movie/${projectId}/${room.toLowerCase()}$`));
      if (room === "World") {
        await expect(page.getByRole("heading", { name: "World room", level: 2 })).toBeVisible({ timeout: 20_000 });
      } else {
        await expect(page.getByRole("heading", { name: "E2E Movie V2 Workspace", level: 1 })).toBeVisible({ timeout: 20_000 });
      }
      await expect(page.locator(".movie-workspace-main")).toBeVisible();
    }

    await page.getByRole("link", { name: "Overview", exact: true }).click();
    await expect(page).toHaveURL(new RegExp(`/create/movie/${projectId}/overview$`));
    await expect(page.getByText("No output yet")).toBeVisible();
    await expect(page.getByText("No generated footage yet")).toBeVisible();

    await page.goto("/create/movie");
    await expect(page.getByRole("tab", { name: /quick movie/i }).first()).toBeVisible();
    await expect(page.getByText("One brief, one output")).toBeVisible();
    // Saving a Quick brief does not create a provider job, even if the
    // adapter cannot perform quick_movie generation.
    await expect(page.getByText(/Quick Movie stays intentionally small/i)).toBeVisible();
    await page.getByLabel("Describe your movie").fill("A brief-only provider-free smoke test.");
    await expect(page.locator(".movie-submit-row button[type=submit]")).toBeEnabled();
    await expect(page).not.toHaveURL(/\/create\/movie\/[0-9a-f-]+\/overview$/i);
  });

  test("saves a Quick Movie brief without queueing a provider generation job", async ({ authenticatedPage: page }) => {
    await page.goto("/create/movie");
    await page.getByLabel("Movie title").fill("Provider-free Quick Movie brief");
    await page.getByLabel("Describe your movie").fill("A safe metadata-only movie project with no generated footage.");

    await page.getByRole("button", { name: /Camera movement/i }).click();
    const gallery = page.getByRole("dialog", { name: "Camera movement" });
    await gallery.getByRole("button", { name: "Dolly in" }).click();
    await gallery.getByLabel("Camera speed").selectOption("slow");
    await gallery.getByRole("button", { name: "Apply" }).click();
    const createResponse = page.waitForResponse(
      (response) => response.url().endsWith("/api/movie-studio/projects") &&
        response.request().method() === "POST",
    );
    await page.getByRole("button", { name: /save quick movie brief/i }).click();
    const response = await createResponse;
    expect(response.status()).toBe(202);
    const payload = await response.json();
    expect(payload.project.mode).toBe("Quick");
    expect(payload.project.guide.cameraLanguage).toMatch(/Dolly in.*slowly and smoothly/);
    expect(payload.job).toBeNull();
    await expect(page.getByText("Brief saved", { exact: true })).toBeVisible();
    await expect(page.locator("video")).toHaveCount(0);

    await page.goto("/create/movie");
    const saved = page.getByRole("link", { name: /Provider-free Quick Movie brief.*Continue/ });
    await expect(saved).toHaveAttribute("href", `/create/movie?quickMovieId=${payload.project.id}`);
    await saved.click();
    await expect(page.getByRole("heading", { name: "Provider-free Quick Movie brief" })).toBeVisible();
    await expect(page).not.toHaveURL(/\/create\/movie\/[0-9a-f-]+\/overview$/i);
  });

  test("preserves Quick settings and a separate Full Movie title when switching tabs", async ({ authenticatedPage: page }) => {
    await page.goto("/create/movie");
    const quickTab = page.getByRole("tab", { name: /quick movie/i }).first();
    const fullTab = page.getByRole("tab", { name: /full movie/i }).first();
    const durationField = page.locator(".movie-brief-card input[type=number]").first();

    await expect(durationField).toHaveAttribute("max", "3600");
    await durationField.fill("90");
    const cameraPicker = page.getByRole("button", { name: /Camera movement/i });
    await cameraPicker.click();
    const cameraDialog = page.getByRole("dialog", { name: "Camera movement" });
    await cameraDialog.getByRole("button", { name: "Static" }).click();
    await cameraDialog.getByRole("button", { name: "Apply" }).click();
    const title = page.getByLabel("Movie title");
    await title.fill("My Quick Movie");
    await fullTab.click();
    await expect(durationField).toHaveCount(0);
    await expect(cameraPicker).toHaveCount(0);
    await expect(title).toHaveValue("");
    const create = page.getByRole("button", { name: /create full project/i });
    await title.fill("    ");
    await expect(create).toBeDisabled();
    await title.fill("My Full Movie");
    await expect(create).toBeEnabled();
    await quickTab.click();
    await expect(durationField).toHaveAttribute("max", "3600");
    await expect(durationField).toHaveValue("90");
    await expect(title).toHaveValue("My Quick Movie");
    await expect(cameraPicker).toContainText("Static");
    await fullTab.click();
    await expect(title).toHaveValue("My Full Movie");
    await fullTab.press("ArrowLeft");
    await expect(durationField).toHaveValue("90");
    await quickTab.press("ArrowRight");
    await expect(durationField).toHaveCount(0);
    await expect(title).toHaveValue("My Full Movie");
    // No generation or project creation is invoked by this regression.
  });

  test("persists a two-hour full movie timeline without queueing paid work", async ({ authenticatedPage: page }) => {
    test.setTimeout(120_000);
    await page.goto("/create/movie");
    const quickDurationField = page.locator(".movie-brief-card input[type=number]").first();
    await expect(quickDurationField).toHaveAttribute("max", "3600");
    await page.getByRole("tab", { name: /full movie/i }).first().click();

    await page.getByLabel("Movie title").fill("E2E Two Hour Movie Timeline");
    await page.getByRole("button", { name: /create full project/i }).click();
    await expect(page).toHaveURL(/\/create\/movie\/[0-9a-f-]+\/overview$/i);
    await page.getByRole("button", { name: "Project settings", exact: true }).click();
    const settings = page.getByRole("form", { name: "Project settings" });
    const durationField = settings.locator("input[type=number]");
    await expect(durationField).toHaveAttribute("max", "7200");
    await durationField.fill("7200");
    await settings.getByLabel("Describe your movie").fill("A two-hour production plan that will be assembled from separately admitted shots.");
    await settings.getByLabel("Aspect ratio").selectOption("9:16");
    await settings.getByRole("button", {name:"Save project settings"}).click();
    await expect(settings.getByText("Project settings saved.")).toBeVisible();
    const projectId = page.url().match(/\/create\/movie\/([0-9a-f-]+)\/overview$/i)?.[1];
    expect(projectId).toBeTruthy();

    const response = await page.request.get(`/api/movie-studio/projects/${projectId}`);
    expect(response.ok()).toBe(true);
    const project = (await response.json()) as {
      id: string;
      mode: string;
      durationSeconds: number;
      clips: unknown[];
    };
    expect(project.id).toBe(projectId);
    expect(project.mode).toBe("Full");
    expect(project.durationSeconds).toBe(7200);
    expect(project.clips).toEqual([]);

    await page.reload();
    await expect(page.getByRole("heading", { name: "E2E Two Hour Movie Timeline", level: 1 })).toBeVisible();
    await expect(page.getByText("No generated footage yet")).toBeVisible();

    await page.goto("/assets");
    await page.goto("/create/movie");
    const resume = page.getByRole("link", { name: /E2E Two Hour Movie Timeline.*Continue/ });
    await expect(resume).toHaveAttribute("href", `/create/movie/${projectId}/overview`);
    await resume.click();
    await expect(page.getByRole("heading", { name: "E2E Two Hour Movie Timeline", level: 1 })).toBeVisible();
    await page.goto("/create/movie");
    await page.getByRole("link", { name: "Start a new movie" }).click();
    await expect(page.getByLabel("Movie title")).toBeFocused();
    await expect(page.getByLabel("Movie title")).toHaveValue("");
  });

  test("creates an empty Story Director proposal for the same MovieProject after the guide is locked", async ({ authenticatedPage: page }) => {
    test.setTimeout(120_000);
    await page.goto("/create/movie");
    await page.getByRole("tab", { name: /full movie/i }).first().click();
    await page.getByLabel("Movie title").fill("E2E Empty Story Director");
    await page.getByRole("button", { name: /create full project/i }).click();
    await expect(page).toHaveURL(/\/create\/movie\/([0-9a-f-]+)\/overview$/i);
    await page.getByRole("button", { name: "Project settings", exact: true }).click();
    await page.getByLabel("Describe your movie").fill("A deterministic premise about a choice and its consequence.");
    await page.getByRole("button", {name:"Save project settings"}).click();
    await expect(page.getByText("Project settings saved.")).toBeVisible();
    const projectId = page.url().match(/\/create\/movie\/([0-9a-f-]+)\/overview$/i)?.[1];
    expect(projectId).toBeTruthy();

    await page.getByRole("link", { name: "Story", exact: true }).click();
    await expect(page.getByText("Lock the Movie Guide before creating a Story Director proposal.")).toBeVisible({ timeout: 20_000 });
    await expect(page.getByRole("button", { name: "Create proposal", exact: true })).toBeDisabled();

    await page.getByRole("link", { name: "Cast", exact: true }).click();
    await expect(page.getByRole("button", { name: /lock current guide/i })).toBeVisible({ timeout: 20_000 });
    await page.getByRole("button", { name: /lock current guide/i }).click();
    await expect(page.getByRole("button", { name: /lock current guide/i })).toHaveCount(0, { timeout: 20_000 });

    await page.getByRole("link", { name: "Story", exact: true }).click();
    await expect(page).toHaveURL(new RegExp(`/create/movie/${projectId}/story$`));
    await expect(page.getByRole("button", { name: "Create proposal", exact: true })).toBeEnabled();
    const create = page.getByRole("button", { name: "Create proposal", exact: true });
    const failed = page.waitForRequest(request => request.method() === "POST" && request.url().endsWith(`/movie-director/projects/${projectId}/proposals`));
    let release!: () => void;
    const pending = new Promise<void>(resolve => { release = resolve; });
    await page.route(`**/movie-director/projects/${projectId}/proposals`, async route => {
      await pending;
      await route.fulfill({ status: 504, json: { error: { code: "API_TIMEOUT", message: "The Director took too long to respond." } } });
    }, { times: 1 });
    await create.click();
    await failed;
    const progress = page.locator(".movie-story-assist-controls");
    try {
      await expect(progress.getByRole("timer")).toHaveText(/0:0[1-9]/);
      await expect(progress.getByRole("button")).toBeDisabled();
    } finally {
      release();
    }
    await expect(page.getByRole("button", { name: "Retry proposal" })).toBeEnabled();
    await expect(progress.getByLabel("Action")).toHaveValue("develop_premise");
    await page.getByRole("button", { name: "Retry proposal" }).click();
    const reviewRows = page.locator(".movie-story-proposal-review .movie-story-diff");
    await expect(reviewRows).toHaveCount(4, { timeout: 20_000 });
    await expect(reviewRows.locator(".movie-inspector-label")).toHaveText(["premise", "logline", "synopsis", "treatment"]);
    for (const row of await reviewRows.all()) {
      await expect(row.getByText("Existing content", { exact: true })).toBeVisible();
      await expect(row.locator(".is-proposed p")).toHaveText(/\S/);
    }
    await expect(page.getByText(/movie project not found/i)).toHaveCount(0);
    await expect(page).toHaveURL(new RegExp(`/create/movie/${projectId}/story$`));
  });
});
