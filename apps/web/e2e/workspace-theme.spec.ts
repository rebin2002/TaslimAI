import { expect, test } from "./fixtures";

test("workspace navigation keeps the navy canvas and header across sections", async ({ authenticatedPage: page }) => {
  test.setTimeout(90_000);
  const routes = ["/", "/chat", "/projects", "/assets", "/create", "/notifications", "/account"];
  for (const path of routes) {
    await test.step(path, async () => {
      await page.goto(path);
      await expect(page).toHaveURL(url => url.pathname === path);
      await expect(page.getByRole("main").getByRole("heading", { level: 1 }).first()).toBeVisible();
      for (const colorScheme of ["light", "dark"] as const) {
        await page.emulateMedia({ colorScheme });
        await expect(page.locator(".app-shell")).toHaveCSS("background-color", "rgb(17, 30, 44)");
        await expect(page.locator(".app-header")).toHaveCSS("background-color", "rgb(25, 43, 59)");
      }
    });
  }
});
