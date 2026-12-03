import { afterEach, beforeEach, expect, it, vi } from "vitest";

beforeEach(() => vi.resetModules());
afterEach(() => vi.unstubAllGlobals());

it("keeps the issuing identity bound when an antiforgery retry follows an account switch", async () => {
  const calls: string[] = [];
  const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = String(input);
    if (url.endsWith("/api/auth/csrf")) return Response.json({ token: calls.length ? "csrf-b" : "csrf-a" });
    const headers = new Headers(init?.headers);
    calls.push(headers.get("X-Taslim-Expected-User") ?? "");
    if (calls.length === 1) return Response.json({ error: { code: "CSRF_VALIDATION_FAILED" } }, { status: 400 });
    return Response.json({ error: { code: "AUTHENTICATED_USER_CHANGED" } }, { status: 409 });
  });
  vi.stubGlobal("fetch", fetchMock);
  const { api } = await import("./api");

  await expect(api.createSocialGenerationJob(
    { workspaceId: "shared-workspace", prompt: "Account A private draft", assetIds: [], attachmentIds: [] },
    "stable-key", "account-a",
  )).rejects.toMatchObject({ status: 409, code: "AUTHENTICATED_USER_CHANGED" });

  expect(calls).toEqual(["account-a", "account-a"]);
});
