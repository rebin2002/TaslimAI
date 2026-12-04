import { test, expect, registerInUi } from "./fixtures";

const workspaceA = "11111111-1111-4111-8111-111111111111";
const workspaceB = "22222222-2222-4222-8222-222222222222";

function syntheticSession(userId: string, workspaceId: string, email: string) {
  return {
    user: {
      id: userId,
      email,
      displayName: email,
      preferredLanguage: "en",
      personalWorkspaceId: workspaceId,
      createdAt: "2026-01-01T00:00:00Z",
      defaultGenerationLanguage: "en",
      timeZone: "UTC",
      outputPreference: "balanced",
      includeSourceLinks: true,
      onboardingCompletedAt: "2026-01-01T00:00:00Z",
      onboardingIntent: "project",
      isAdmin: false,
    },
    personalWorkspace: {
      id: workspaceId,
      name: "Synthetic personal workspace",
      slug: `synthetic-${userId}`,
      type: "Personal",
      role: "Owner",
    },
  };
}

const sessionA = syntheticSession("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa", workspaceA, "memory-a@example.test");
const sessionB = syntheticSession("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb", workspaceB, "memory-b@example.test");

function syntheticMemory(workspaceId: string, id: string, content: string) {
  return [{
    id,
    workspaceId,
    category: "Personal",
    title: "Synthetic private note",
    content,
    source: "Manual",
    isActive: true,
    createdAt: "2026-01-01T00:00:00Z",
    updatedAt: "2026-01-01T00:00:00Z",
  }];
}

test("preserves an unsaved memory on tab return and clears it when the account changes", async ({ browser, testUser }) => {
  const context = await browser.newContext();
  let currentSession = sessionA;

  // /account/memory now carries a server-side session gate, which validates the
  // auth cookie against the real API before any markup is rendered. A
  // browser-level route handler cannot satisfy that hop, so seed a genuine
  // session into this context first and close the seeding tab; the stubs below
  // keep owning the client-side identity and the memory rows exactly as before,
  // and every assertion in this test is unchanged. Same idiom as
  // presentation-revoked-session.spec.ts: real session, synthetic payloads.
  const seeder = await context.newPage();
  await registerInUi(seeder, testUser);
  await seeder.close();

  await context.route("**/api/**", async (route) => {
    const url = new URL(route.request().url());
    if (url.pathname === "/api/auth/me") {
      await route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify(currentSession) });
      return;
    }
    if (url.pathname === "/api/notifications/unread-count") {
      await route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify({ unreadCount: 0 }) });
      return;
    }
    const memoryMatch = url.pathname.match(/^\/api\/workspaces\/([^/]+)\/memories$/);
    if (memoryMatch) {
      const session = currentSession;
      const rows = session.user.id === sessionA.user.id
        ? syntheticMemory(workspaceA, "memory-a", "SYNTHETIC_USER_A_PRIVATE_MEMORY")
        : syntheticMemory(workspaceB, "memory-b", "SYNTHETIC_USER_B_PRIVATE_MEMORY");
      await route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify(rows) });
      return;
    }
    await route.fulfill({ status: 404, contentType: "application/json", body: JSON.stringify({ error: "Synthetic E2E route not configured" }) });
  });

  try {
    const page = await context.newPage();
    await page.goto("/account/memory");
    await expect(page.getByText("SYNTHETIC_USER_A_PRIVATE_MEMORY", { exact: true })).toBeVisible();
    await page.getByRole("button", { name: "Edit memory" }).click();
    const content = page.getByRole("textbox", { name: "What should Taslim remember?" });
    await content.fill("Unsaved note for account A");
    let finishCheck!: () => void;
    const checkGate = new Promise<void>((resolve) => { finishCheck = resolve; });
    await page.route("**/api/auth/me", async (route) => {
      await checkGate;
      await route.fulfill({ json: sessionA });
    }, { times: 1 });
    try {
      const checking = page.waitForRequest("**/api/auth/me");
      await page.evaluate(() => window.dispatchEvent(new Event("focus")));
      await checking;
      await expect(content).toBeHidden();
      await page.keyboard.press("Escape");
    } finally {
      finishCheck();
    }
    await expect(content).toBeVisible();
    await expect(content).toHaveValue("Unsaved note for account A");

    // A second same-origin tab can replace the shared cookie-backed session
    // without changing this tab's in-memory AuthProvider state. Model that
    // server-side identity change, then return this tab to the foreground.
    currentSession = sessionB;
    await page.evaluate(() => document.dispatchEvent(new Event("visibilitychange")));

    await expect(page.getByText("SYNTHETIC_USER_A_PRIVATE_MEMORY", { exact: true })).toHaveCount(0);
    await expect(page.getByText("SYNTHETIC_USER_B_PRIVATE_MEMORY", { exact: true })).toBeVisible();
    await expect(page.getByRole("dialog")).toHaveCount(0);
  } finally {
    await context.close();
  }
});
