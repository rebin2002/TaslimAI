// @vitest-environment jsdom
import { act } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { MovieWorldWorkspace } from "./MovieWorldWorkspace";

const requests = vi.hoisted(() => ({
  getMovieWorld: vi.fn(), listAssets: vi.fn(), updateMovieLocation: vi.fn(), upsertMovieLocationGeographySheet: vi.fn(),
}));
vi.mock("@/lib/api", () => ({ api: requests }));
vi.mock("./LocaleProvider", () => ({ useLocale: () => ({ locale: "en", t: (key: string) => key }) }));

const location = { id: "place", name: "Station", description: "An empty station", visualContinuityNotes: "Night" };
const photo = { id: "platform", workspaceId: "space", projectId: null, assetType: "image", status: "Active", name: "Platform", hasFile: true, canPreview: true };
const wide = { ...photo, id: "wide", name: "Wide", projectId: "linked" };
const world = {
  workspaceId: "space", movieProjectId: "film", projectId: "linked", assets: [], usageDetails: [],
  world: { locations: [location], props: [], sets: [], references: [], locks: [], facts: [] },
};
const sheet = {
  status: "Draft", updatedAt: "1", variants: [], entrancesExits: [], windows: [], paths: [], majorObjects: [{ label: "Gate", description: "Blue", orientation: "East", referenceAssetId: "gate" }],
  lightSources: [], orientationAnchors: [], establishingReferenceNotes: "From the stairs",
};
let root: Root;
let host: HTMLDivElement;
beforeEach(() => {
  vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
  vi.useFakeTimers();
  Object.assign(HTMLDialogElement.prototype, { showModal(this: HTMLDialogElement) { this.open = true; }, close(this: HTMLDialogElement) { this.open = false; } });
  host = document.body.appendChild(document.createElement("div"));
  root = createRoot(host);
  requests.getMovieWorld.mockResolvedValue(world);
  requests.listAssets.mockResolvedValue({ items: [photo, wide], totalPages: 1 });
});
afterEach(async () => {
  await act(async () => root.unmount());
  host.remove();
  vi.useRealTimers();
  vi.resetAllMocks();
  vi.unstubAllGlobals();
});
async function click(selector: string, index = 0) {
  await act(async () => document.querySelectorAll<HTMLButtonElement>(selector)[index].click());
  await act(async () => { await vi.advanceTimersByTimeAsync(1); });
}
const browse = 'button[aria-haspopup="dialog"]';
const choice = 'dialog button[aria-pressed]';

it("picks a workspace photo from an empty location, skips ineligible pages and saves only on confirmation", async () => {
  requests.getMovieWorld.mockResolvedValue({ ...world, projectId: null });
  requests.listAssets.mockResolvedValueOnce({ items: [
    wide, { ...photo, id: "foreign", workspaceId: "elsewhere" }, { ...photo, id: "pruned", hasFile: false },
    { ...photo, id: "hidden", canPreview: false }, { ...photo, id: "old", status: "Archived" },
  ], totalPages: 2 });
  requests.updateMovieLocation.mockResolvedValue({ ...location, referenceAssetId: photo.id });
  await act(async () => root.render(<MovieWorldWorkspace projectId="film" />));
  expect(host.querySelector('a[href="/assets"]')).toBeTruthy();
  await click(".movie-world-edit");
  expect(requests.listAssets).not.toHaveBeenCalled();
  await click(".movie-world-editor " + browse);
  expect(requests.listAssets).toHaveBeenLastCalledWith("space", expect.objectContaining({ page: 2, assetType: "image", status: "Active" }));
  expect(requests.listAssets.mock.calls[0][1]).not.toHaveProperty("projectId");
  expect(document.querySelectorAll(choice)).toHaveLength(1);
  expect(document.querySelector("dialog img")?.getAttribute("src")).toContain("/api/assets/platform/download?inline=true");
  await click(choice);
  expect(requests.updateMovieLocation).not.toHaveBeenCalled();
  expect(host.querySelector(".movie-world-editor img")?.getAttribute("alt")).toBe("Platform");
  await click(".movie-world-editor .movie-world-save");
  expect(requests.updateMovieLocation).toHaveBeenCalledWith("place", {
    name: "Station", description: "An empty station", visualContinuityNotes: "Night", referenceAssetId: "platform",
  });
  expect(host.querySelector(".movie-world-asset-chip img")?.getAttribute("alt")).toBe("Platform");
});

it("keeps the two geography photos separate, preserves notes and respects an approved sheet", async () => {
  requests.getMovieWorld.mockResolvedValue({ ...world, world: { ...world.world, locations: [{ ...location, geographySheet: sheet }] } });
  requests.upsertMovieLocationGeographySheet.mockImplementation((_id, input) => Promise.resolve({ ...sheet, ...input, updatedAt: "2", status: "Approved" }));
  await act(async () => root.render(<MovieWorldWorkspace projectId="film" />));
  await click(browse);
  await click(choice);
  await click(browse, 1);
  await click(choice, 1);
  await click(".movie-world-geography-actions .movie-world-save");
  expect(requests.upsertMovieLocationGeographySheet).toHaveBeenCalledWith("place", expect.objectContaining({
    establishingReferenceAssetId: "platform", wideThreeQuarterReferenceAssetId: "wide", majorObjects: sheet.majorObjects, establishingReferenceNotes: "From the stairs",
  }));
  expect(host.querySelectorAll(".movie-world-geography img")).toHaveLength(2);
  expect(host.querySelector(".movie-world-geography " + browse)).toBeNull();
  expect(host.querySelectorAll(".movie-world-geography select:disabled")).toHaveLength(2);
});

it("retries library failures, ignores late search results and cancels without changing the draft", async () => {
  let finish!: (result: unknown) => void;
  requests.listAssets.mockRejectedValueOnce(new Error()).mockReturnValueOnce(new Promise(resolve => { finish = resolve; }))
    .mockResolvedValueOnce({ items: [wide], totalPages: 1 });
  await act(async () => root.render(<MovieWorldWorkspace projectId="film" />));
  await click(browse);
  expect(document.querySelector("dialog")?.textContent).toContain("assets.loadError");
  await click("dialog button", 1);
  const input = document.querySelector("dialog input")!;
  await act(async () => {
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value")!.set!.call(input, "wide");
    input.dispatchEvent(new Event("input", { bubbles: true }));
  });
  await act(async () => { await vi.advanceTimersByTimeAsync(260); });
  expect(requests.listAssets).toHaveBeenLastCalledWith("space", expect.objectContaining({ search: "wide" }));
  await act(async () => finish({ items: [photo], totalPages: 1 }));
  expect(document.querySelector(choice)?.textContent).toBe("Wide");
  await click("dialog button");
  expect(document.querySelector("dialog")).toBeNull();
  expect(host.querySelector(".movie-world-geography img")).toBeNull();
  expect(requests.upsertMovieLocationGeographySheet).not.toHaveBeenCalled();
});
