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
const proposal = { id: "proposal", gapId: "gap", anchorTakeId: "take", durationMilliseconds: 1000, description: "Bridge the uncovered beat" };
const gap = { id: "gap", trackId: "track-1", timelineInMilliseconds: 0, timelineOutMilliseconds: 1000 };
const decision = { id: "decision", proposalId: "proposal", gapId: "gap", status: "Approved", anchorTakeId: "take", selectedTakeId: "take", selectedSelectId: "range", durationMilliseconds: 1000, timelineRevisionId: "revision-1", timelineRevisionNumber: 1, trackId: "track-1", timelineInMilliseconds: 0, timelineOutMilliseconds: 1000 };
let revision: number;
let container: HTMLDivElement;
let root: Root;

beforeEach(async () => {
  vi.resetAllMocks();
  vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
  revision = 1;
  api.getMovieTimeline.mockImplementation(async () => ({ currentRevision: { id: `revision-${revision}`, revisionNumber: revision, durationMilliseconds: 10000, tracks: [
    { id: "track-1", trackNumber: 1, kind: "Video", name: "Main", items: [] },
    { id: "track-2", trackNumber: 2, kind: "Video", name: "Secondary", items: [] },
  ] } }));
  api.getMovieMissingInsertPlan.mockImplementation(async () => ({ timelineRevisionId: `revision-${revision}`, timelineRevisionNumber: revision, proposals: [proposal], gaps: [gap] }));
  api.getMovieTakeSelects.mockResolvedValue([select]);
  api.getMovieMissingInsertDecisions.mockResolvedValue([decision]);
  api.materializeMovieMissingInsertDecisions.mockResolvedValue([decision]);
  container = document.createElement("div");
  document.body.append(container);
  root = createRoot(container);
  await act(async () => root.render(<MovieSelectsWorkspace project={project} />));
  await click("Accept and persist range");
  await click("Review server proposal below");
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
  ["MOVIE_INSERT_SOURCE_RANGE_STALE", 1],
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

it.each(["MOVIE_INSERT_TIMELINE_STALE", "MOVIE_INSERT_SELECT_STALE"] as const)(
  "refreshes and removes a proposal when review detects %s",
  async (code) => {
  const pendingDecision = {
    ...decision,
    status: "PendingReview",
    anchorSelectId: "range",
    selectedTakeId: null,
    selectedSelectId: null,
  };
  api.materializeMovieMissingInsertDecisions.mockResolvedValue([pendingDecision]);
  api.reviewMovieMissingInsertDecision.mockRejectedValueOnce(
    new ApiError(409, "The canonical timeline revision or source range changed.", undefined, code),
  );

  await click("Review server proposal below");
  expect(button("movieBody.selects.approveInsert")).toBeDefined();
  revision = 2;
  await click("movieBody.selects.approveInsert");

  expect(api.reviewMovieMissingInsertDecision).toHaveBeenCalledExactlyOnceWith("decision", {
    decision: "Approved", takeId: "take", selectId: "range",
  });
  expect(container.querySelector('[role="alert"]')?.textContent).toContain("Review the current revision");
  expect(api.getMovieTimeline).toHaveBeenCalledTimes(2);
  expect(button("movieBody.selects.approveInsert")).toBeUndefined();
  expect(api.applyMovieMissingInsertDecision).not.toHaveBeenCalled();
  if (code === "MOVIE_INSERT_SELECT_STALE")
    expect(container.querySelector('[role="alert"]')?.textContent).toContain("approved source range was revoked");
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
  const materializeCallsBefore = api.materializeMovieMissingInsertDecisions.mock.calls.length;
  api.getMovieMissingInsertPlan.mockResolvedValueOnce({ ...stale, proposals: [] });
  await click("Review server proposal below");
  expect(api.materializeMovieMissingInsertDecisions).toHaveBeenCalledTimes(materializeCallsBefore);
  expect(container.querySelector('[role="alert"]')?.textContent).toContain("Review the current revision");
  expect(api.getMovieTimeline).toHaveBeenCalledTimes(2);
  expect(button("movieBody.selects.applyInsert")).toBeUndefined();
});

it("shows colliding server proposals by destination and reviews/applies only the selected proposal and gap", async () => {
  const proposalA = { ...proposal, id: "proposal-a", gapId: "gap-a", description: "Bridge the first uncovered beat" };
  const proposalB = { ...proposal, id: "proposal-b", gapId: "gap-b", description: "Bridge the second uncovered beat" };
  const gapA = { id: "gap-a", trackId: "track-1", timelineInMilliseconds: 1000, timelineOutMilliseconds: 2000 };
  const gapB = { id: "gap-b", trackId: "track-2", timelineInMilliseconds: 9000, timelineOutMilliseconds: 10000 };
  const decisionA = { ...decision, id: "decision-a", proposalId: "proposal-a", gapId: "gap-a", status: "PendingReview", selectedTakeId: null, selectedSelectId: null, anchorSelectId: "range", trackId: "track-1", timelineInMilliseconds: 1000, timelineOutMilliseconds: 2000 };
  const decisionB = { ...decision, id: "decision-b", proposalId: "proposal-b", gapId: "gap-b", status: "PendingReview", selectedTakeId: null, selectedSelectId: null, anchorSelectId: "range", trackId: "track-2", timelineInMilliseconds: 9000, timelineOutMilliseconds: 10000 };
  api.getMovieMissingInsertPlan.mockResolvedValueOnce({ timelineRevisionId: "revision-1", timelineRevisionNumber: 1, proposals: [proposalA, proposalB], gaps: [gapA, gapB] });
  api.materializeMovieMissingInsertDecisions.mockResolvedValueOnce([decisionA, decisionB]);
  api.reviewMovieMissingInsertDecision.mockResolvedValueOnce({ ...decisionB, status: "Approved", selectedTakeId: "take", selectedSelectId: "range" });
  api.applyMovieMissingInsertDecision.mockResolvedValueOnce({ ...decisionB, status: "Applied" });

  await click("Review server proposal below");
  expect(container.textContent).toContain("movieBody.selects.destinationPlacement");
  expect(container.textContent).toContain("movieBody.selects.videoTrack 1 · Main");
  expect(container.textContent).toContain("movieBody.selects.videoTrack 2 · Secondary");
  const firstChoice = container.querySelector('[data-testid="movie-insert-proposal-proposal-a-gap-a"]') as HTMLButtonElement;
  const secondChoice = container.querySelector('[data-testid="movie-insert-proposal-proposal-b-gap-b"]') as HTMLButtonElement;
  expect(firstChoice?.getAttribute("aria-pressed")).toBe("false");
  expect(secondChoice?.getAttribute("aria-pressed")).toBe("false");

  await act(async () => secondChoice.click());
  expect(secondChoice.getAttribute("aria-pressed")).toBe("true");
  await click("movieBody.selects.approveInsert");
  expect(api.reviewMovieMissingInsertDecision).toHaveBeenCalledExactlyOnceWith("decision-b", {
    decision: "Approved", takeId: "take", selectId: "range",
  });
  await click("movieBody.selects.applyInsert");
  expect(api.applyMovieMissingInsertDecision).toHaveBeenCalledExactlyOnceWith("decision-b");
});
