// @vitest-environment jsdom
import { act } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { MovieProject } from "@/lib/api";

const harness = vi.hoisted(() => ({
  user: { id: "user-a" },
  api: {
    getMovieCollaboration: vi.fn(),
    addMovieComment: vi.fn(),
    resolveMovieComment: vi.fn(),
    requestMovieReview: vi.fn(),
    decideMovieReview: vi.fn(),
  },
}));
vi.mock("@/components/AuthProvider", () => ({ useAuth: () => ({ user: harness.user, loading: false }) }));
vi.mock("@/components/LocaleProvider", () => ({ useLocale: () => ({ t: (key: string) => key }) }));
vi.mock("@/lib/api", () => ({ api: harness.api }));

import { MovieTeamWorkspace } from "./MovieTeamWorkspace";

function snapshot(comment = "Private note") {
  return {
    currentUserPermissions: ["View", "Comment"],
    team: [],
    comments: [{
      id: "note", authorDisplayName: "Writer", createdAt: "2026-01-01T00:00:00Z",
      body: comment, resolvedAt: null, targetType: "project", mentions: [],
    }],
    reviews: [],
    assignments: [],
  };
}
function project(id: string) {
  return { id, workspaceId: "workspace" } as MovieProject;
}
function deferred<T>() {
  let resolve!: (value: T) => void;
  let reject!: (error: Error) => void;
  const promise = new Promise<T>((resolveValue, rejectValue) => { resolve = resolveValue; reject = rejectValue; });
  return { promise, resolve, reject };
}
async function flush() {
  await act(async () => { await new Promise(resolve => setTimeout(resolve, 0)); });
}
function button(container: HTMLElement, label: string) {
  const node = [...container.querySelectorAll("button")].find(item => item.textContent?.includes(label));
  if (!node) throw new Error(`Missing button: ${label}`);
  return node;
}

let container: HTMLDivElement;
let root: Root;
beforeEach(() => {
  vi.clearAllMocks();
  harness.user = { id: "user-a" };
  (globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true;
  container = document.createElement("div");
  document.body.appendChild(container);
  root = createRoot(container);
});
afterEach(async () => {
  await act(async () => root.unmount());
  container.remove();
});

describe("Movie Team permissions and async writes", () => {
  it("hides stale review data during refresh and after a denied permission read", async () => {
    const denied = deferred<ReturnType<typeof snapshot>>();
    harness.api.getMovieCollaboration.mockResolvedValueOnce(snapshot()).mockReturnValueOnce(denied.promise);
    await act(async () => root.render(<MovieTeamWorkspace project={project("movie-a")} />));
    await flush();
    expect(container.textContent).toContain("Private note");

    await act(async () => { button(container, "movieTeam.refresh").click(); });
    expect(container.textContent).not.toContain("Private note");
    await act(async () => { denied.reject(new Error("forbidden")); });
    expect(container.querySelector('[role="alert"]')?.textContent).toContain("Unable to load");
    expect(container.textContent).not.toContain("Private note");
    expect(container.querySelector("#movie-team-comment")).toBeNull();
  });

  it("ignores a late result from a previous project", async () => {
    const old = deferred<ReturnType<typeof snapshot>>();
    harness.api.getMovieCollaboration.mockReturnValueOnce(old.promise).mockResolvedValueOnce(snapshot("New project note"));
    await act(async () => root.render(<MovieTeamWorkspace project={project("movie-a")} />));
    await act(async () => root.render(<MovieTeamWorkspace project={project("movie-b")} />));
    await flush();
    expect(container.textContent).toContain("New project note");

    await act(async () => { old.resolve(snapshot("Old project note")); });
    expect(container.textContent).toContain("New project note");
    expect(container.textContent).not.toContain("Old project note");
  });

  it("ignores a previous user's late response in the same project and workspace", async () => {
    const previousUser = deferred<ReturnType<typeof snapshot>>();
    harness.api.getMovieCollaboration.mockReturnValueOnce(previousUser.promise)
      .mockResolvedValueOnce(snapshot("Current user note"));
    await act(async () => root.render(<MovieTeamWorkspace project={project("movie-a")} />));
    harness.user = { id: "user-b" };
    await act(async () => root.render(<MovieTeamWorkspace project={project("movie-a")} />));
    await flush();
    expect(container.textContent).toContain("Current user note");

    await act(async () => { previousUser.resolve(snapshot("Previous user's private note")); });
    expect(container.textContent).toContain("Current user note");
    expect(container.textContent).not.toContain("Previous user's private note");
  });

  it("sends only one write when the note button is double-clicked before response", async () => {
    const pending = deferred<ReturnType<typeof snapshot>>();
    harness.api.getMovieCollaboration.mockResolvedValue(snapshot());
    harness.api.addMovieComment.mockReturnValue(pending.promise);
    await act(async () => root.render(<MovieTeamWorkspace project={project("movie-a")} />));
    await flush();
    const field = container.querySelector<HTMLTextAreaElement>("#movie-team-comment")!;
    await act(async () => {
      Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, "value")!.set!.call(field, "Please review");
      field.dispatchEvent(new Event("input", { bubbles: true }));
    });
    const save = button(container, "Save note");
    await act(async () => { save.click(); save.click(); });
    expect(harness.api.addMovieComment).toHaveBeenCalledTimes(1);
    expect(harness.api.addMovieComment).toHaveBeenCalledWith("movie-a", expect.objectContaining({ body: "Please review", targetType: "project", targetId: "movie-a" }));
    harness.api.getMovieCollaboration.mockResolvedValueOnce(snapshot("Updated note"));
    await act(async () => { pending.resolve({ id: "new-comment" } as never); });
    expect(container.textContent).toContain("Updated note");
    expect(container.textContent).toContain("Note saved");
  });

  it("offers decisions only for pending reviews assigned to the signed-in reviewer", async () => {
    const data = snapshot();
    data.currentUserPermissions.push("Approve");
    const review = {
      reviewerUserId: "user-a", reviewerDisplayName: "Current reviewer",
      requestedByDisplayName: "Owner", isFinal: false, targetType: "project",
      requestNote: null, decisionNote: null,
    };
    const result = {
      ...data,
      reviews: [
        { ...review, id: "pending", status: "Pending" },
        { ...review, id: "changes", status: "ChangesRequested" },
      ],
    };
    harness.api.getMovieCollaboration.mockResolvedValueOnce(result);
    await act(async () => root.render(<MovieTeamWorkspace project={project("movie-a")} />));
    await flush();
    expect(container.textContent).toContain("1 awaiting decision");
    expect(container.querySelector("#movie-team-decision-note-pending")).not.toBeNull();
    expect(container.querySelector("#movie-team-decision-note-changes")).toBeNull();
    expect([...container.querySelectorAll("button")].filter(item => item.textContent?.trim() === "Approve")).toHaveLength(1);
  });

  it("offers only eligible reviewers for the chosen ordinary or final review", async () => {
    const data = snapshot();
    data.currentUserPermissions.push("FinalApproval");
    const result = {
      ...data,
      team: [
        { id: "ordinary", userId: "ordinary", displayName: "Ordinary reviewer", role: "Editor", isProjectOwner: false, permissions: ["Approve"] },
        { id: "final", userId: "final", displayName: "Final reviewer", role: "Producer", isProjectOwner: false, permissions: ["FinalApproval"] },
        { id: "viewer", userId: "viewer", displayName: "Viewer", role: "Viewer", isProjectOwner: false, permissions: ["View"] },
      ],
    };
    harness.api.getMovieCollaboration.mockResolvedValueOnce(result);
    await act(async () => root.render(<MovieTeamWorkspace project={project("movie-a")} />));
    await flush();
    const reviewer = container.querySelector<HTMLSelectElement>("#movie-team-reviewer")!;
    expect([...reviewer.options].map(option => option.value)).toEqual(["", "ordinary"]);
    await act(async () => {
      reviewer.value = "ordinary";
      reviewer.dispatchEvent(new Event("change", { bubbles: true }));
    });

    const final = [...container.querySelectorAll<HTMLInputElement>('input[type="checkbox"]')][0];
    await act(async () => { final.click(); });
    expect([...reviewer.options].map(option => option.value)).toEqual(["", "final"]);
    expect(reviewer.value).toBe("");
    expect(button(container, "Request review").disabled).toBe(true);
    harness.api.requestMovieReview.mockResolvedValueOnce({ id: "review" });
    harness.api.getMovieCollaboration.mockResolvedValueOnce(result);
    await act(async () => {
      reviewer.value = "final";
      reviewer.dispatchEvent(new Event("change", { bubbles: true }));
    });
    await act(async () => { button(container, "Request review").click(); });
    expect(harness.api.requestMovieReview).toHaveBeenCalledWith("movie-a", expect.objectContaining({
      targetType: "project", targetId: "movie-a", reviewerUserId: "final", isFinal: true,
    }));
  });

  it("reconciles a resolved comment from the authoritative collaboration read", async () => {
    harness.api.getMovieCollaboration.mockResolvedValueOnce(snapshot()).mockResolvedValueOnce(snapshot("Resolved note"));
    harness.api.resolveMovieComment.mockResolvedValueOnce({ id: "note", resolvedAt: "2026-01-01T00:00:01Z" });
    await act(async () => root.render(<MovieTeamWorkspace project={project("movie-a")} />));
    await flush();
    await act(async () => { button(container, "Resolve").click(); });
    await flush();
    expect(harness.api.resolveMovieComment).toHaveBeenCalledWith("movie-a", "note");
    expect(container.textContent).toContain("Resolved note");
    expect(container.textContent).toContain("Note resolved");
  });

  it("recovers the view after an overlapping refresh and failed write", async () => {
    const stale = deferred<ReturnType<typeof snapshot>>();
    harness.api.getMovieCollaboration.mockResolvedValueOnce(snapshot())
      .mockReturnValueOnce(stale.promise)
      .mockResolvedValueOnce(snapshot("Fresh permissions"));
    harness.api.addMovieComment.mockRejectedValueOnce(new Error("Write denied"));
    await act(async () => root.render(<MovieTeamWorkspace project={project("movie-a")} />));
    await flush();
    const field = container.querySelector<HTMLTextAreaElement>("#movie-team-comment")!;
    await act(async () => {
      Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, "value")!.set!.call(field, "Unsent text");
      field.dispatchEvent(new Event("input", { bubbles: true }));
    });
    const refresh = button(container, "movieTeam.refresh");
    const save = button(container, "Save note");
    await act(async () => { refresh.click(); save.click(); });
    await flush();
    expect(harness.api.addMovieComment).toHaveBeenCalledTimes(1);
    expect(container.textContent).toContain("Fresh permissions");
    expect(container.querySelector<HTMLTextAreaElement>("#movie-team-comment")?.value).toBe("Unsent text");

    await act(async () => { stale.resolve(snapshot("Old permissions")); });
    expect(container.textContent).toContain("Fresh permissions");
    expect(container.textContent).not.toContain("Old permissions");
  });

  it("reloads permissions after a rejected write and keeps the unsent note", async () => {
    harness.api.getMovieCollaboration.mockResolvedValueOnce(snapshot()).mockResolvedValueOnce(snapshot("Reloaded permissions"));
    harness.api.addMovieComment.mockRejectedValueOnce(new Error("Write denied"));
    await act(async () => root.render(<MovieTeamWorkspace project={project("movie-a")} />));
    await flush();
    const field = container.querySelector<HTMLTextAreaElement>("#movie-team-comment")!;
    await act(async () => {
      Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, "value")!.set!.call(field, "Unsent text");
      field.dispatchEvent(new Event("input", { bubbles: true }));
    });
    await act(async () => { button(container, "Save note").click(); });
    await flush();
    expect(container.textContent).toContain("Reloaded permissions");
    expect(container.textContent).toContain("Write denied");
    expect(container.querySelector<HTMLTextAreaElement>("#movie-team-comment")?.value).toBe("Unsent text");
  });
});
