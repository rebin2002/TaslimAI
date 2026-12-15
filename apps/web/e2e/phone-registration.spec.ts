import { expect, test } from "@playwright/test";
import { phoneRegistrationCopy } from "../src/components/phoneRegistrationCopy";

for (const locale of ["en", "ar", "ku", "zh-CN"]) {
  test(`registration uses a phone proof bound to the current address in ${locale}`, async ({ page }) => {
    const copy = phoneRegistrationCopy(locale);
    await page.setViewportSize({ width: 360, height: 820 });
    await page.addInitScript(id => localStorage.setItem("taslim-language-pack", id), locale);
    const submissions: Record<string, unknown>[] = [];
    const sends: Record<string, unknown>[] = [];
    await page.route("**/api/**", async route => {
      const req = route.request();
      const headers = { "access-control-allow-origin": new URL(page.url()).origin, "access-control-allow-credentials": "true",
        "access-control-allow-methods": "GET, POST, OPTIONS", "access-control-allow-headers": "content-type, x-csrf-token" };
      if (req.method() === "OPTIONS") return route.fulfill({ status: 204, headers });
      const reply = (json: unknown, status = 200) => route.fulfill({ status, headers, json });
      switch (new URL(req.url()).pathname) {
        case "/api/auth/me": return reply({}, 401);
        case "/api/auth/csrf": return reply({ token: "test-csrf" });
        case "/api/auth/password-policy": return reply({ phoneRequired: true, phoneAvailable: true, requiredLength: 10,
          requireLowercase: true, requireDigit: true, requireNonAlphanumeric: true, requireUppercase: true, requiredUniqueChars: 1 });
        case "/api/auth/register/code":
          sends.push(req.postDataJSON());
          return reply({ challengeId: "018ef280-09b9-4f42-bad9-74719b3198ed" });
        case "/api/auth/register":
          submissions.push(req.postDataJSON());
          return reply({ error: { code: "PHONE_CODE_INVALID", message: "Invalid" } }, 400);
        default: return reply({}, 404);
      }
    });
    await page.goto("/register");
    const form = page.locator(".auth-form");
    await expect(form.locator('input[type="tel"]')).toBeVisible();
    await form.locator('input[autocomplete="name"]').fill("Example Person");
    await form.locator('input[type="email"]').fill("person@example.test");
    await form.locator('input[type="tel"]').fill("+١٢٠٢٥٥٥٠١٤٢");
    for (const input of await form.locator('input[type="password"]').all()) await input.fill("A_Strong_Test!42");
    const submit = form.locator('button[type="submit"]');
    await expect(submit).toBeDisabled();
    await form.getByRole("button", { name: copy.send }).click();
    const code = form.locator('input[autocomplete="one-time-code"]');
    await expect(code).toBeVisible();
    expect(sends).toEqual([{ phone: "+12025550142", email: "person@example.test" }]);
    await code.fill("۰۱۲۳۴۵");
    await expect(submit).toBeEnabled();
    await submit.click();
    await expect(form.getByRole("alert")).toHaveText(copy.rejected);
    expect(submissions).toHaveLength(1);
    expect(submissions[0]).toMatchObject({ phone: "+12025550142", verificationCode: "012345", challengeId: "018ef280-09b9-4f42-bad9-74719b3198ed" });
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBeTruthy();
    await form.locator('input[type="email"]').fill("different@example.test");
    await expect(code).toHaveCount(0);
    await expect(submit).toBeDisabled();
  });
}
