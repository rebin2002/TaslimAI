// @vitest-environment jsdom
import { act } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { ApiError } from "@/lib/api";
import { economics, modelTests, type ModelOverview } from "@/lib/modelTests";
import { ModelTestingCenter } from "./ModelTestingCenter";

let root: Root;
let host: HTMLDivElement;
const data: ModelOverview = {
  paused: false, budget: 30, reserved: 0, runs: [], models: [
    { id: "a", name: "First", provider: "BytePlus", resolution: "720p", configured: true, perSecond: .0756 },
    { id: "b", name: "Second", provider: "Sand AI", resolution: "1080p", configured: true, perSecond: .08 },
  ],
};
beforeEach(() => {
  vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
  host = document.createElement("div");
  document.body.appendChild(host);
  root = createRoot(host);
});
afterEach(() => {
  act(() => root.unmount());
  host.remove();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
});
const button = (name: string) => [...host.querySelectorAll("button")].find(b => b.textContent === name)!;
const click = async (name: string) => { await act(async () => button(name).click()); };
it("looks up a stopped receipt without quoting, and isolates a paid retry to one model", async () => {
  vi.spyOn(modelTests, "list").mockResolvedValue({ ...data, runs: [{
    id: "past", startedAt: "2026-12-21T20:00:00Z", seconds: 8, ratio: "9:16", audio: false, promptId: "fingerprint",
    clips: [{ id: "stopped", modelKey: "a", phase: "failed", rating: null, tokens: null, error: "generation",
      canCheck: true, canRetry: true, elapsedMs: 10000, seconds: null, usageUsd: null,
      charge: { id: "a", estimate: .6048, reserve: .67 } }],
  }] });
  const check = vi.spyOn(modelTests, "checkStatus").mockResolvedValue({
    status: "failed", category: "Time limit", code: "generation_timeout", explanation: "Time elapsed.",
    advice: "Check the queue.", billedUsd: 0, checkedAt: "2026-12-22T18:00:00Z", canRetry: true,
  });
  const quote = vi.spyOn(modelTests, "retryQuote").mockResolvedValue({
    id: "next", token: "single", expiresUtc: "2026-12-22T18:05:00Z",
    charges: [{ id: "a", estimate: .6048, reserve: .67 }],
  });
  const send = vi.spyOn(modelTests, "confirm").mockResolvedValue({ id: "next" });
  await act(async () => root.render(<ModelTestingCenter />));
  expect(host.querySelector("article")?.textContent).toContain("Unconfirmed");
  expect(host.querySelector("article")?.textContent).not.toContain("Gross profit");
  await click("Check original status");
  expect(check).toHaveBeenCalledWith("stopped");
  expect(host.querySelector("article")?.textContent).toContain("generation_timeout");
  expect(host.querySelector("article")?.textContent).toContain("$0.00");
  expect(quote).not.toHaveBeenCalled();
  expect(send).not.toHaveBeenCalled();
  await click("Blind review");
  expect(host.textContent).not.toContain("generation_timeout");
  await click("Reveal models");
  await click("Use action example");
  await click("Select all");
  await click("Prepare paid retry");
  expect(host.textContent).toContain("First only");
  await click("Review retry cost");
  expect(quote).toHaveBeenCalledWith("stopped", expect.objectContaining({ models: ["a"], seconds: 8, ratio: "9:16", audio: false }));
  expect(send).not.toHaveBeenCalled();
  await click("Confirm paid retry");
  expect(send).toHaveBeenCalledTimes(1);
  expect(send).toHaveBeenCalledWith(quote.mock.calls[0][1], "single");
});

it("hides the form for nonowners", async () => {
  vi.spyOn(modelTests, "list").mockRejectedValue(new ApiError(403, "Denied"));
  await act(async () => root.render(<ModelTestingCenter />));
  expect(host.querySelector("textarea")).toBeNull();
  expect(host.textContent).toContain("Only the configured platform owner");
});
it("selects all eight configured models including 2.6 Flash for a free cost review", async () => {
  const flash = { ...data.models[0], id: "dreamina-seedance-2-6-flash-261215", name: "Seedance 2.6 Flash", perSecond: .10152 };
  const models = [...data.models, ...Array.from({length: 5}, (_, i) => ({
    ...data.models[0], id: "fixture-" + i, name: "Model " + i,
  })), flash];
  vi.spyOn(modelTests, "list").mockResolvedValue({ ...data, models });
  const quote = vi.spyOn(modelTests, "quote").mockResolvedValue({
    id: "all", token: "preview", expiresUtc: "2026-12-22T20:00:00Z",
    charges: models.map(m => ({ id: m.id, estimate: m.perSecond * 5, reserve: m.perSecond * 5 })),
  });
  const send = vi.spyOn(modelTests, "confirm");
  await act(async () => root.render(<ModelTestingCenter />));
  await click("Use action example");
  await click("Select all");
  expect(host.textContent).toContain("Models · 8 selected");
  expect(host.textContent).toContain("Seedance 2.6 Flash");
  expect(host.textContent).toContain("$0.5076");
  await click("Review costs");
  expect(quote).toHaveBeenCalledWith(expect.objectContaining({ models: models.map(m => m.id) }));
  expect(send).not.toHaveBeenCalled();
});
it("keeps review free and makes a single explicit, quoted confirmation", async () => {
  vi.spyOn(modelTests, "list").mockResolvedValue(data);
  const quote = vi.spyOn(modelTests,"quote").mockResolvedValue({
    id: "r", token: "offer", expiresUtc: "2026-12-21T20:00:00Z",
    charges: [{ id: "a", estimate: .378, reserve: .42 },{ id: "b", estimate: .4, reserve: .4 }],
  });
  const send = vi.spyOn(modelTests,"confirm").mockResolvedValue({ id: "r" });
  await act(async () => root.render(<ModelTestingCenter />));
  expect(button("Review costs").disabled).toBe(true);
  await click("Use action example");
  await click("Select all");
  await click("Review costs");
  expect(quote).toHaveBeenCalledWith(expect.objectContaining({ models: ["a","b"], audio: true, seconds: 5 }));
  expect(host.textContent).toContain("$0.778");
  expect(host.textContent).toContain("billed separately");
  expect(send).not.toHaveBeenCalled();
  await click("Back to editing");
  expect(button("Confirm paid test")).toBeUndefined();
  await click("Review costs");
  await act(async () => {
    const confirm = button("Confirm paid test");
    confirm.click();
    confirm.click();
  });
  expect(send).toHaveBeenCalledTimes(1);
  expect(send).toHaveBeenCalledWith(quote.mock.calls[1][0], "offer");
});
it("resumes saved results without a new submission and hides prices during blind review", async () => {
  vi.spyOn(modelTests,"list").mockResolvedValue({ ...data, runs: [{
    id: "r", startedAt: "2026-12-21T20:00:00Z", seconds: 5, ratio: "16:9", audio: true, promptId: "abc",
    clips: [{ id: "saved", modelKey: "b", phase: "ready", rating: null, tokens: null, error: null,
      elapsedMs: 19000, seconds: 5, usageUsd: .4, charge: { id: "b", estimate: .4, reserve: .4 } }],
  }] });
  const send = vi.spyOn(modelTests,"confirm");
  await act(async () => root.render(<ModelTestingCenter />));
  expect(host.querySelector("video")?.src).toContain("/saved/video");
  expect(host.querySelector("article")?.textContent).toContain("$0.52");
  await click("Blind review");
  expect(host.querySelector("article")?.textContent).toContain("Clip A");
  expect(host.querySelector("article")?.textContent).not.toContain("Second");
  expect(host.querySelector("article")?.textContent).not.toContain("$");
  expect(send).not.toHaveBeenCalled();
  expect(economics(.40,30).margin).toBeCloseTo(23.08);
});
