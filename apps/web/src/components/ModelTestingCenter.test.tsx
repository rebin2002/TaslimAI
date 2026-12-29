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
const setPrompt = async (value: string) => {
  const area = host.querySelector("textarea")!;
  await act(async () => {
    Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, "value")!.set!.call(area, value);
    area.dispatchEvent(new Event("input", { bubbles: true }));
  });
  return area;
};

it("keeps long multilingual drafts intact, blocks overflow and quotes the exact 5,000 characters", async () => {
  vi.spyOn(modelTests, "list").mockResolvedValue({ ...data, maxPromptCharacters: 5000 });
  const quote = vi.spyOn(modelTests, "quote").mockResolvedValue({
    id: "q", token: "free", expiresUtc: "2026-12-23T00:00:00Z", charges: [],
  });
  const send = vi.spyOn(modelTests, "confirm");
  await act(async () => root.render(<ModelTestingCenter />));
  await click("Select all");
  const full = "ب".repeat(4998) + "گ🎬";
  const area = await setPrompt(full + "!");
  expect(area.hasAttribute("maxlength")).toBe(false);
  expect(area.value).toBe(full + "!");
  expect(area.getAttribute("aria-invalid")).toBe("true");
  expect(host.textContent).toContain("Remove 1 character");
  expect(button("Review costs").disabled).toBe(true);
  await click("Review costs");
  expect(quote).not.toHaveBeenCalled();
  await click("Expand");
  expect(area.rows).toBe(24);
  await click("Collapse");
  expect(area.value).toBe(full + "!");
  await setPrompt(full);
  expect(host.textContent).toContain("5,000 / 5,000");
  expect(area.getAttribute("aria-invalid")).toBe("false");
  await click("Review costs");
  expect(quote).toHaveBeenCalledWith(expect.objectContaining({ prompt: full }));
  expect(send).not.toHaveBeenCalled();
});

it("blocks only incompatible selections and treats Seedance writing advice as optional", async () => {
  vi.spyOn(modelTests, "list").mockResolvedValue({ ...data, models: [data.models[0], { ...data.models[1], promptLimit: 1200 }] });
  await act(async () => root.render(<ModelTestingCenter />));
  await click("Select all");
  const area = await setPrompt("a ".repeat(1001));
  expect(host.textContent).toContain("Second · Limit of 1,200");
  expect(button("Review costs").disabled).toBe(true);
  await act(async () => host.querySelectorAll<HTMLInputElement>('input[type="checkbox"]')[1].click());
  expect(host.textContent).toContain("Seedance recommends");
  expect(button("Review costs").disabled).toBe(false);
  expect(area.value).toBe("a ".repeat(1001));
  await setPrompt("ب".repeat(1426));
  expect(host.textContent).not.toContain("Seedance recommends");
  expect(button("Review costs").disabled).toBe(false);
});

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

it("keeps Sorani references private, separate per voice, and behind explicit paid confirmation", async () => {
  vi.stubGlobal("URL", Object.assign(class extends URL {}, { createObjectURL: () => "blob:example", revokeObjectURL: () => {} }));
  vi.spyOn(HTMLMediaElement.prototype, "pause").mockImplementation(() => {});
  vi.spyOn(modelTests, "list").mockResolvedValue({ ...data, soraniReady: true, models: [{ ...data.models[1], id: "magi-2" }] });
  const prep = vi.spyOn(modelTests, "previewSorani").mockImplementation(async voice => ({
    track: { voice, proof: voice + "-proof", wav: "Yg==" }, duration: 3.2,
  }));
  const quote = vi.spyOn(modelTests, "quote").mockResolvedValue({
    id: "quote", token: "signed", expiresUtc: "2026-12-26T01:00:00Z", charges: [{ id: "magi-2", estimate: .4, reserve: .4 }],
  });
  const confirm = vi.spyOn(modelTests, "confirm").mockResolvedValue({ id: "result" });
  await act(async () => root.render(<ModelTestingCenter />));
  expect(button("Review Zana cost").disabled).toBe(true);
  await click("Preview Zana");
  await click("Bahar");
  expect(button("Review Bahar cost").disabled).toBe(true);
  await click("Preview Bahar");
  expect(prep).toHaveBeenCalledTimes(2);
  expect(quote).not.toHaveBeenCalled();
  await click("Zana");
  await click("Review Zana cost");
  const input = quote.mock.calls[0][0];
  expect(input.sorani?.voice).toBe("Zana");
  expect(input.models).toEqual(["magi-2"]);
  expect(input.prompt).not.toContain("ئەمڕۆ");
  expect(confirm).not.toHaveBeenCalled();
  await click("Confirm paid Zana test");
  expect(confirm).toHaveBeenCalledWith(input, "signed");
  expect(confirm).toHaveBeenCalledTimes(1);
  expect(button("Review Zana cost").disabled).toBe(true);
  await click("Bahar");
  expect(button("Review Bahar cost").disabled).toBe(false);
  await setPrompt("سڵاو");
  expect(button("Review Bahar cost").disabled).toBe(true);
});

it("defaults to Method 2, keeps the two downloads distinct and can switch back without paying", async () => {
  const send = vi.spyOn(modelTests, "confirm");
  const preview = vi.spyOn(modelTests, "previewSorani");
  const timing = vi.spyOn(modelTests, "prepareTiming").mockResolvedValue({ timing: "ready" });
  const saved: ModelOverview = { ...data, runs: [{
    id: "sorani", startedAt: "2026-12-25T10:00:00Z", seconds: 10, ratio: "16:9", audio: true, promptId: "sample",
    clips: [{ id: "saved", voice: "Bahar", modelKey: "magi-2", phase: "ready", timing: "ready",
      charge: { id: "magi-2", estimate: .8, reserve: .8 }, rating: null, tokens: null, error: null,
      elapsedMs: 12000, seconds: 10, usageUsd: null }],
  }] };
  vi.spyOn(modelTests, "list").mockResolvedValue(saved);
  await act(async () => root.render(<ModelTestingCenter />));
  const playback = () => host.querySelector("video")?.getAttribute("src");
  expect(playback()).toBe(modelTests.timed("saved"));
  expect([...host.querySelectorAll("a[download]")].map(a => a.getAttribute("href"))).toEqual(expect.arrayContaining([
    modelTests.timed("saved", true), modelTests.video("saved", true), modelTests.reference("saved", true),
  ]));
  await click("MAGI-2 original");
  expect(playback()).toBe(modelTests.video("saved"));
  await click("Method 2");
  expect(playback()).toBe(modelTests.timed("saved"));
  expect(timing).not.toHaveBeenCalled();

  // Reopen an older saved test, then exercise a local failure and recovery.
  const old = { ...saved.runs[0].clips[0], id: "previous", voice: "Zana" as const, timing: null };
  vi.mocked(modelTests.list).mockResolvedValue({ ...saved, runs: [{ ...saved.runs[0], id: "old", clips: [old] }] });
  await act(async () => [...host.querySelectorAll("button")].find(b => b.textContent?.trim() === "Refresh")!.click());
  expect(playback()).toBe(modelTests.video("previous"));
  timing.mockResolvedValueOnce({ timing: "review" });
  await click("Apply Method 2");
  expect(host.textContent).toContain("No reliable match");
  expect(playback()).toBe(modelTests.video("previous"));
  timing.mockResolvedValueOnce({ timing: "partial" });
  await click("Retry timing only");
  expect(timing).toHaveBeenCalledWith("previous");
  expect(playback()).toBe(modelTests.timed("previous"));
  expect(host.textContent).toContain("Method 2 · Partial match");
  expect(host.textContent).toContain("Only the ending matched reliably");
  expect(host.textContent).toContain("Method 2 preview MP4");
  await click("MAGI-2 original");
  expect(playback()).toBe(modelTests.video("previous"));
  await click("Method 2");
  expect(playback()).toBe(modelTests.timed("previous"));
  expect(timing).toHaveBeenCalledTimes(2);
  expect(send).not.toHaveBeenCalled();
  expect(preview).not.toHaveBeenCalled();
});

it("binds an approved script to a 10-second action comparison before paid confirmation", async () => {
  vi.spyOn(modelTests, "list").mockResolvedValue({ ...data, models: data.models.map(m=>({...m,actionPerSecond:.20})) });
  const revision = "A".repeat(64);
  vi.spyOn(modelTests, "tracks").mockResolvedValue([{id:"movie", revision, title:"Gate", direction:"Dilan · خێرا"}]);
  const quote=vi.spyOn(modelTests, "quote").mockResolvedValue({id:"q",token:"offer",expiresUtc:"2027-01-01",charges:[]});
  const confirm=vi.spyOn(modelTests,"confirm");
  await act(async()=>root.render(<ModelTestingCenter/>));
  await click("Load approved recordings");
  const select=host.querySelector<HTMLSelectElement>("details select")!;
  await act(async()=>{select.value="movie";select.dispatchEvent(new Event("change",{bubbles:true}));});
  expect(host.textContent).toContain("Dilan · خێرا");
  expect(host.textContent).toContain("$4.00");
  await click("Review costs");
  expect(quote).toHaveBeenCalledWith(expect.objectContaining({
    action:{movieId:"movie",revision}, seconds:10, audio:false, models:["a","b"],
  }));
  expect(confirm).not.toHaveBeenCalled();
  expect(select.disabled).toBe(true);
});
