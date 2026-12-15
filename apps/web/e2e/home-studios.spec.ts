import { expect, test } from "@playwright/test";
import { studioRoutes } from "../src/lib/navigation";

test("Home Studios fills the workspace and keeps every launcher readable", async ({ page }) => {
  const workspace = { id: "home-test", name: "Home", slug: "home", type: "Personal", role: "Owner" };
  const user = {
    id: "home-user", displayName: "Preview", email: "preview@example.invalid",
    personalWorkspaceId: workspace.id, preferredLanguage: "en",
    onboardingCompletedAt: "2026-01-01T00:00:00.000Z",
  };
  await page.route("**/api/**", async (route) => {
    const { pathname } = new URL(route.request().url());
    if (route.request().method() !== "GET") return route.abort();
    if (pathname === "/api/auth/me") return route.fulfill({ json: { user, personalWorkspace: workspace } });
    if (pathname === "/api/notifications/unread-count") return route.fulfill({ json: { unreadCount: 0 } });
    if (pathname === "/api/activity" || pathname === "/api/assets") return route.fulfill({ json: { items: [] } });
    if (pathname.endsWith("/projects") || pathname.endsWith("/conversations")) return route.fulfill({ json: [] });
    return route.abort();
  });

  await page.goto("/");
  const cards = page.locator(".home-studios .studio-card");
  const routes = [...studioRoutes, "/create/product-ad", "/create/health"];
  await expect(cards).toHaveCount(routes.length);
  expect(await cards.evaluateAll((links) => links.map((link) => link.getAttribute("href")))).toEqual(routes);

  for (const width of [1440, 1024, 768, 390, 320]) {
    await page.setViewportSize({ width, height: 900 });
    const geometry = await page.locator(".home-dashboard").evaluate((home) => {
      const rect = (selector: string) => home.querySelector(selector)!.getBoundingClientRect();
      const composer = rect(".home-composer");
      const aligned = [".studio-chooser-heading", ".studio-launcher-grid", ".home-continue"].every((selector) => {
        const box = rect(selector);
        return Math.abs(box.left - composer.left) < 1 && Math.abs(box.right - composer.right) < 1;
      });
      const boxes = [...home.querySelectorAll(".studio-card")].map((card) => card.getBoundingClientRect());
      const labels = home.querySelectorAll(".studio-card-copy strong, .studio-card-copy small");
      return {
        aligned,
        columns: new Set(boxes.map((box) => box.left)).size,
        heights: new Set(boxes.map((box) => box.height)).size,
        minIconSize: Math.min(...[...home.querySelectorAll(".studio-card-icon svg")].map((icon) => icon.getBoundingClientRect().width)),
        clipped: [...labels].filter((label) => label.scrollWidth > label.clientWidth + 1).map((label) => label.textContent),
      };
    });
    expect(geometry, `Home at ${width}px`).toMatchObject({ aligned: true, columns: width >= 1024 ? 5 : 2, heights: 1, clipped: [] });
    expect(geometry.minIconSize).toBeGreaterThanOrEqual(24);
  }
});
