// @vitest-environment jsdom
import { act } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { ApiError, type MovieProject } from "@/lib/api";
import { MovieSelectsWorkspace } from "./MovieSelectsWorkspace";

const api = vi.hoisted(() => ({
  getMovieTimeline: vi.fn(), getMovieTakeSelects: vi.fn(), getMovieMissingInsertPlan: vi.fn(),
  getMovieMissingInsertDecisions: vi.fn(), materializeMovieMissingInsertDecisions: vi.fn(),
  reviewMovieMissingInsertDecision: vi.fn(), applyMovieMissingInsertDecision: vi.fn(),
}));
vi.mock("@/lib/api", async (importOriginal) => ({ ...await importOriginal<typeof import("@/lib/api")>(), api }));
vi.mock("@/components/LocaleProvider", () => ({ useLocale: () => ({ t: (key: string) => key }) }));

const project = { id: "movie", scenes: [{ id: "scene", sequence: 1, title: "Scene", shots: [{
  id: "shot", sequence: 1, description: "Shot", durationSeconds: 1, clips: [],
  takes: [{ id: "take", assetId: "asset", status: "Approved", selectedAt: "2026-01-01", label: "Take" }],
}] }] } as unknown as MovieProject;
const select = { id: "range", movieTakeId: "take", status: "Approved", startMilliseconds: 0, endMilliseconds: 1000, durationMilliseconds: 1000 };
const decision = { id: "decision", status: "Approved", anchorTakeId: "take", selectedTakeId: "take", selectedSelectId: "range", durationMilliseconds: 1000, timelineRevisionId: "revision-1", timelineRevisionNumber: 1 };
let revision: number;
let container: HTMLDivElement;
let root: Root;

beforeEach(async () => {
  vi.resetAllMocks();
  vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
  revision = 1;
  api.getMovieTimeline.mockImplementation(async () => ({ currentRevision: { id: `revision-${revision}`, revisionNumber: revision, durationMilliseconds: 1000, tracks: [] } }));
  api.getMovieMissingInsertPlan.mockImplementation(async () => ({ timelineRevisionId: `revision-${revision}`, timelineRevisionNumber: revision, proposals: [] }));
  api.getMovieTakeSelects.mockResolvedValue([select]);
  api.getMovieMissingInsertDecisions.mockResolvedValue([decision]);
  api.materializeMovieMissingInsertDecisions.mockResolvedValue([decision]);
  container = document.createElement("div");
  document.body.append(container);
  root = createRoot(container);
  await act(async () => root.render(<MovieSelectsWorkspace project={project} />));
  await click("Accept and persist range");
});

afterEach(async () => {
  await act(async () => root.unmount());
  container.remove();
  vi.unstubAllGlobals();
});

function button(label: string) {
  return Array.from(container.querySelectorAll("button")).find((item) => item.textContent?.trim() === label);
}

async function click(label: string) {
  const item = button(label);
  expect(item, label).toBeDefined();
  expect(item!.disabled).toBe(false);
  await act(async () => item!.click());
}

it.each([
  ["MOVIE_TIMELINE_STALE", 2],
  ["MOVIE_INSERT_TIMELINE_STALE", 2],
  ["MOVIE_INSERT_STORY_STALE", 1],
] as const)("refreshes after %s and requires the new decision to be selected explicitly", async (code, currentRevision) => {
  api.applyMovieMissingInsertDecision.mockImplementationOnce(async () => {
    revision = currentRevision;
    throw new ApiError(409, "Timeline changed", undefined, code);
  });
  await click("movieBody.selects.applyInsert");
  expect(api.applyMovieMissingInsertDecision).toHaveBeenCalledExactlyOnceWith("decision");
  expect(container.querySelector('[role="alert"]')?.textContent).toContain("Review the current revision");
  if (code === "MOVIE_INSERT_STORY_STALE") expect(container.querySelector('[role="alert"]')?.textContent).toContain("approved Story revision changed");
  expect(api.getMovieMissingInsertPlan).toHaveBeenLastCalledWith("movie", `revision-${currentRevision}`);
  expect(button("movieBody.selects.applyInsert")).toBeUndefined();

  api.materializeMovieMissingInsertDecisions.mockResolvedValue([{ ...decision, id: "new", timelineRevisionId: `revision-${currentRevision}`, timelineRevisionNumber: currentRevision }]);
  await click("Propose minimal insert");
  expect(button("movieBody.selects.applyInsert")?.disabled).toBe(false);
  expect(api.applyMovieMissingInsertDecision).toHaveBeenCalledTimes(1);
});

it("rejects materialized decisions for a different revision number even if the ID matches", async () => {
  api.materializeMovieMissingInsertDecisions.mockResolvedValue([{ ...decision, timelineRevisionNumber: 2 }]);
  await click("Review server proposal below");
  expect(container.querySelector('[role="alert"]')?.textContent).toContain("Review the current revision");
  expect(api.getMovieTimeline).toHaveBeenCalledTimes(2);
  expect(button("movieBody.selects.applyInsert")).toBeUndefined();
  expect(api.applyMovieMissingInsertDecision).not.toHaveBeenCalled();
});

it.each([
  { timelineRevisionId: "another-revision", timelineRevisionNumber: 1 },
  { timelineRevisionId: "revision-1", timelineRevisionNumber: 2 },
])("refreshes a mismatched plan before creating any decisions ($timelineRevisionId, $timelineRevisionNumber)", async (stale) => {
  api.getMovieMissingInsertPlan.mockResolvedValueOnce({ ...stale, proposals: [] });
  await click("Review server proposal below");
  expect(api.materializeMovieMissingInsertDecisions).not.toHaveBeenCalled();
  expect(container.querySelector('[role="alert"]')?.textContent).toContain("Review the current revision");
  expect(api.getMovieTimeline).toHaveBeenCalledTimes(2);
  expect(button("movieBody.selects.applyInsert")).toBeUndefined();
});
