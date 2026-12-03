import { afterEach, expect, it, vi } from "vitest";
import { api } from "./api";

afterEach(() => vi.unstubAllGlobals());

it("reads the owner margin without caching the previous owner's value", async () => {
  const fetch = vi.fn().mockResolvedValue(Response.json({ minimumMarginPercent: 30 }));
  vi.stubGlobal("fetch", fetch);
  expect(await api.musicMargin()).toEqual({ minimumMarginPercent: 30 });
  expect(fetch.mock.calls[0][0]).toMatch(/\/api\/admin\/owner\/music-margin$/);
  expect(fetch.mock.calls[0][1]).toMatchObject({ credentials: "include", cache: "no-store" });
});

it("reads the paged owner accounting audit without caching financial visibility data", async () => {
  const report = { summary: { merchantNetRevenueAfterFeesUsd: null }, attempts: { items: [] }, unresolvedReservations: { items: [] }, usageLedger: { items: [] } };
  const fetch = vi.fn().mockResolvedValue(Response.json(report));
  vi.stubGlobal("fetch", fetch);
  expect(await api.musicOwnerAccountingAudit(2, 25)).toEqual(report);
  expect(fetch.mock.calls[0][0]).toMatch(/\/api\/admin\/owner\/music-margin\/audit\?page=2&pageSize=25$/);
  expect(fetch.mock.calls[0][1]).toMatchObject({ credentials: "include", cache: "no-store" });
});

it("sends the prior value and CSRF token when changing the minimum margin", async () => {
  const fetch = vi.fn()
    .mockResolvedValueOnce(Response.json({ token: "test-token" }))
    .mockResolvedValueOnce(Response.json({ minimumMarginPercent: 42 }));
  vi.stubGlobal("fetch", fetch);
  expect(await api.updateMusicMargin(42, 30)).toEqual({ minimumMarginPercent: 42 });
  const [url, init] = fetch.mock.calls[1];
  expect(url).toMatch(/\/api\/admin\/owner\/music-margin$/);
  expect(init.method).toBe("PUT");
  expect(init.headers.get("X-CSRF-TOKEN")).toBe("test-token");
  expect(JSON.parse(init.body)).toEqual({ minimumMarginPercent: 42, expectedMarginPercent: 30 });
});
