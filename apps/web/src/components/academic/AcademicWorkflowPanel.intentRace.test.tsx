// @vitest-environment jsdom
import { act } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { ApiError, api, type AcademicProjectDto, type AcademicProjectSummary } from "@/lib/api";
import { manuscriptApi } from "@/lib/academicManuscriptApi";
import { createDefaultBrief } from "./academicBrief";
import { createAcademicLabels, createAcademicTranslator } from "./academicStrings";
import { AcademicWorkflowPanel, type AcademicWorkflowPanelProps } from "./AcademicWorkflowPanel";

const workspaceId = "synthetic-workspace";
const now = "2026-11-25T00:00:00Z";

function deferred<T>() {
  let resolve!: (value: T) => void;
  const promise = new Promise<T>((resolvePromise) => { resolve = resolvePromise; });
  return { promise, resolve };
}

function summary(projectId: string): AcademicProjectSummary {
  return {
    projectId,
    workspaceId,
    requestKey: `request-${projectId}`,
    researchQuestion: `Synthetic market-access question ${projectId}`,
    discipline: "pharmacy_and_pharmacotherapy",
    level: "Masters",
    state: "PlanApprovalPending",
    stateCode: null,
    revision: 1,
    createdAtUtc: now,
    updatedAtUtc: now,
  };
}

function project(projectId: string): AcademicProjectDto {
  return {
    project: summary(projectId),
    stages: [{
      stage: "Plan",
      state: "Completed",
      attemptCount: 1,
      outputCheckpointRevision: 1,
      lastErrorCode: null,
      lastErrorDetail: null,
      startedAtUtc: now,
      completedAtUtc: now,
    }],
    activeAttemptId: null,
    pendingApproval: {
      kind: "Plan",
      approvalKey: `${projectId}:Plan:1`,
      checkpointRevision: 1,
      requestedAtUtc: now,
      reviewerPrompts: [`Review the synthetic Plan ${projectId}`],
    },
    approvals: [],
    usage: { spentUsd: 0, ceilingUsd: 0, remainingUsd: 0, callsUsed: 0, callCeiling: 0, callsRemaining: 0 },
    connectedStages: ["Plan"],
    missingStages: ["Discover"],
    evidenceCurrent: true,
    planVersion: 1,
    sourceCount: 0,
    includedCount: 0,
    excludedCount: 0,
    undeterminedCount: 0,
    evidenceCount: 0,
    themeCount: 0,
    chapterCount: 0,
    verification: null,
    plan: {
      planVersion: 1,
      researchQuestion: `Synthetic market-access question ${projectId}`,
      workingTitle: `Plan ${projectId}`,
      level: "Masters",
      method: "NarrativeReview",
      methodologies: ["NarrativeReview"],
      citationStyle: "Harvard",
      objectives: [],
      inclusionCriteria: [],
      exclusionCriteria: [],
      searchStrategy: [],
      chapterOutline: [],
      geographicScope: "Kurdistan Region of Iraq",
      populationOrContext: null,
      timePeriod: "2015-2026",
      subQuestions: [],
      keywords: [],
      minimumSources: 60,
      minimumPeerReviewed: 40,
      allowedSourceTypes: ["journal_article", "book"],
      requireFullText: true,
      programmeRequirements: null,
    },
    code: null,
  };
}

function approvedProject(projectId: string, state: string): AcademicProjectDto {
  const pending = project(projectId);
  return {
    ...pending,
    project: { ...pending.project, state, revision: 2 },
    pendingApproval: null,
    approvals: [{
      kind: "Plan",
      checkpointRevision: 1,
      decision: "Approved",
      notes: null,
      decidedAtUtc: now,
    }],
  };
}

function buttonNamed(container: HTMLElement, label: string): HTMLButtonElement {
  const button = Array.from(container.querySelectorAll("button")).find((candidate) => candidate.textContent?.trim() === label);
  if (!button) throw new Error(`Expected a button named "${label}"`);
  return button;
}

async function mountPanel(canStart = true, initialProjectId?: string, navigation?: Pick<AcademicWorkflowPanelProps, "section" | "onSectionChange">) {
  const translate = createAcademicTranslator("en");
  await act(async () => {
    root.render(
      <AcademicWorkflowPanel
        workspaceId={workspaceId}
        initialProjectId={initialProjectId}
        {...navigation}
        brief={createDefaultBrief("masters")}
        chapterHeadings={[]}
        language="en"
        canStart={canStart}
        t={translate}
        labels={createAcademicLabels(translate)}
      />,
    );
    await new Promise((resolve) => setTimeout(resolve, 0));
  });
  return translate;
}

let container: HTMLDivElement;
let root: Root;

beforeEach(() => {
  vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
  container = document.createElement("div");
  document.body.appendChild(container);
  root = createRoot(container);
});

afterEach(() => {
  act(() => root.unmount());
  container.remove();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
});

describe("Academic workflow latest-intent guard", () => {
  it("honours a stage selected while the latest project is reopening", async () => {
    vi.spyOn(api, "listAcademicProjects").mockResolvedValue([summary("project-a")]);
    const loading = deferred<AcademicProjectDto>();
    vi.spyOn(api, "getAcademicProject").mockReturnValue(loading.promise);
    const onSectionChange = vi.fn();

    await mountPanel(true, undefined, { section: "plan", onSectionChange });
    await mountPanel(true, undefined, { section: "sources", onSectionChange });
    await act(async () => loading.resolve(project("project-a")));

    expect(container.textContent).toContain("Plan project-a");
    expect(onSectionChange).not.toHaveBeenCalled();
  });

  it("keeps Plan B selected and approves B when the automatic get(A) resolves late", async () => {
    const initialProjectA = deferred<AcademicProjectDto>();
    const projects = [summary("project-a"), summary("project-b")];
    const getProject = vi.spyOn(api, "getAcademicProject").mockImplementation((projectId) => {
      if (projectId === "project-a") return initialProjectA.promise;
      if (projectId === "project-b") return Promise.resolve(project("project-b"));
      return Promise.reject(new Error(`Unexpected project ${projectId}`));
    });
    vi.spyOn(api, "listAcademicProjects").mockResolvedValue(projects);
    const submitApproval = vi.spyOn(api, "submitAcademicApproval").mockResolvedValue(project("project-b"));

    const translate = createAcademicTranslator("en");
    await act(async () => {
      root.render(
        <AcademicWorkflowPanel
          workspaceId={workspaceId}
          brief={createDefaultBrief("masters")}
          chapterHeadings={[]}
          language="en"
          canStart={true}
          t={translate}
          labels={createAcademicLabels(translate)}
        />,
      );
      await new Promise((resolve) => setTimeout(resolve, 0));
    });

    const select = container.querySelector("select");
    expect(select).not.toBeNull();
    expect(select?.value).toBe("project-a");
    expect(getProject).toHaveBeenCalledWith("project-a");

    await act(async () => {
      select!.value = "project-b";
      select!.dispatchEvent(new Event("change", { bubbles: true }));
    });
    expect(select!.value).toBe("project-b");

    await act(async () => {
      buttonNamed(container, translate("workflow.loadAction")).click();
      await new Promise((resolve) => setTimeout(resolve, 0));
    });
    expect(container.textContent).toContain("Plan project-b");

    await act(async () => {
      initialProjectA.resolve(project("project-a"));
      await new Promise((resolve) => setTimeout(resolve, 0));
    });

    expect(select!.value).toBe("project-b");
    expect(container.textContent).toContain("Plan project-b");
    expect(container.textContent).not.toContain("Plan project-a");

    await act(async () => {
      buttonNamed(container, translate("workflow.approveAction")).click();
      await new Promise((resolve) => setTimeout(resolve, 0));
    });
    expect(submitApproval).toHaveBeenCalledTimes(1);
    expect(submitApproval).toHaveBeenCalledWith(
      "project-b",
      "Plan",
      "project-b:Plan:1",
      1,
      "Approved",
    );
  });
});

describe("Academic workflow create idempotency and conflict refresh", () => {
  it("uses a fresh key for each successful logical Create", async () => {
    vi.spyOn(api, "listAcademicProjects").mockResolvedValue([]);
    let createCount = 0;
    const create = vi.spyOn(api, "createAcademicProject").mockImplementation(async () => {
      createCount += 1;
      return project(`created-${createCount}`);
    });
    vi.spyOn(api, "runAcademicProject").mockImplementation(async (projectId) => project(projectId));

    const translate = await mountPanel();
    await act(async () => {
      buttonNamed(container, translate("workflow.createAction")).click();
      await new Promise((resolve) => setTimeout(resolve, 0));
    });
    await act(async () => buttonNamed(container, "New project").click());
    await act(async () => {
      buttonNamed(container, translate("workflow.createAction")).click();
      await new Promise((resolve) => setTimeout(resolve, 0));
    });

    expect(create).toHaveBeenCalledTimes(2);
    const firstKey = create.mock.calls[0][1].requestKey;
    const secondKey = create.mock.calls[1][1].requestKey;
    expect(firstKey).toBeTruthy();
    expect(secondKey).toBeTruthy();
    expect(secondKey).not.toBe(firstKey);
  });

  it("retains the same key when retrying a Create whose response failed", async () => {
    vi.spyOn(api, "listAcademicProjects").mockResolvedValue([]);
    const create = vi.spyOn(api, "createAcademicProject")
      .mockRejectedValueOnce(new Error("request interrupted"))
      .mockResolvedValueOnce(project("created-after-retry"));
    vi.spyOn(api, "runAcademicProject").mockResolvedValue(project("created-after-retry"));

    const translate = await mountPanel();
    await act(async () => {
      buttonNamed(container, translate("workflow.createAction")).click();
      await new Promise((resolve) => setTimeout(resolve, 0));
    });
    await act(async () => {
      buttonNamed(container, translate("workflow.createAction")).click();
      await new Promise((resolve) => setTimeout(resolve, 0));
    });

    expect(create).toHaveBeenCalledTimes(2);
    expect(create.mock.calls[1][1].requestKey).toBe(create.mock.calls[0][1].requestKey);
  });

  it("retries with one key, starts the saved brief independently of the intake form, and keeps the completed report accessible", async () => {
    const original = { ...approvedProject("finished", "Completed"), canStartRevision: true };
    vi.spyOn(api, "listAcademicProjects").mockResolvedValue([original.project]);
    vi.spyOn(api, "getAcademicProject").mockResolvedValue(original);
    const create = vi.spyOn(api, "createAcademicProject");
    const revision = vi.spyOn(api, "startAcademicRevision")
      .mockRejectedValueOnce(new Error("response lost"))
      .mockResolvedValueOnce(approvedProject("new-project", "Running"));
    const run = vi.spyOn(api, "runAcademicProject").mockResolvedValue(project("new-project"));
    const t = await mountPanel(false);
    await act(async () => buttonNamed(container, "Plan").click());
    const select = container.querySelector("select")!;
    const start = () => buttonNamed(container, t("intake.startRevision")).click();

    await act(async () => { start(); });
    expect(select.value).toBe("finished");
    expect(container.querySelector('[role="alert"]')).not.toBeNull();
    await act(async () => { start(); });
    const key = revision.mock.calls[0][2];
    expect(key).toBeTruthy();
    const settings = { deliverable: "EvidenceReview", plannedMethods: "", researchRationale: "" };
    expect(revision.mock.calls).toEqual([["finished", 2, key, settings], ["finished", 2, key, settings]]);
    expect(create).not.toHaveBeenCalled();
    expect(run).toHaveBeenCalledExactlyOnceWith("new-project");
    expect(select.value).toBe("new-project");
    expect(container.textContent).toContain("Plan new-project");
    expect(Array.from(select.options).some(option => option.value === "finished")).toBe(true);
    expect(container.textContent).not.toContain(t("intake.startRevision"));
  });

  it("reopens the exact report from export and creates a proposal using the student's rationale and proposed methods", async () => {
    const original = { ...approvedProject("older-project", "Completed"), canStartRevision: true };
    vi.spyOn(api, "listAcademicProjects").mockResolvedValue([summary("most-recent")]);
    const get = vi.spyOn(api, "getAcademicProject").mockResolvedValue(original);
    const revision = vi.spyOn(api, "startAcademicRevision").mockResolvedValue(approvedProject("new-proposal", "Running"));
    vi.spyOn(api, "runAcademicProject").mockResolvedValue(project("new-proposal"));
    const t = await mountPanel(false, "older-project");
    await act(async () => buttonNamed(container, "Plan").click());
    expect(get).toHaveBeenCalledExactlyOnceWith("older-project");
    const controls = Array.from(container.querySelectorAll("fieldset")).find(group => group.textContent?.includes(t("report.newVersion")))!;
    const choice = controls.querySelector("select")!;
    await act(async () => { choice.value = "ResearchProposal"; choice.dispatchEvent(new Event("change", { bubbles: true })); });
    const [rationale, methods] = Array.from(controls.querySelectorAll("textarea"));
    await act(async () => {
      for (const [node, value] of [[rationale, "Understand a gap in access decisions."], [methods, "Plan purposive sampling and interviews."]] as const) {
        Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, "value")!.set!.call(node, value);
        node.dispatchEvent(new Event("input", { bubbles: true }));
      }
    });
    await act(async () => buttonNamed(controls, t("intake.startRevision")).click());
    expect(revision).toHaveBeenCalledWith("older-project", 2, expect.any(String), {
      deliverable: "ResearchProposal", researchRationale: "Understand a gap in access decisions.",
      plannedMethods: "Plan purposive sampling and interviews.",
    });
    expect(container.querySelector("select")?.value).toBe("new-proposal");
  });

  it("reloads after an approval 409 and replaces the stale approval action", async () => {
    const latest = deferred<AcademicProjectDto>();
    const getProject = vi.spyOn(api, "getAcademicProject")
      .mockResolvedValueOnce(project("approval-conflict"))
      .mockReturnValueOnce(latest.promise);
    vi.spyOn(api, "listAcademicProjects").mockResolvedValue([summary("approval-conflict")]);
    vi.spyOn(api, "submitAcademicApproval").mockRejectedValue(new ApiError(409, "checkpoint changed"));

    const translate = await mountPanel();
    expect(container.textContent).toContain(translate("workflow.approveAction"));
    await act(async () => {
      buttonNamed(container, translate("workflow.approveAction")).click();
      await new Promise((resolve) => setTimeout(resolve, 0));
    });

    expect(getProject).toHaveBeenCalledTimes(2);
    expect(container.textContent).toContain(translate("workflow.conflictReloading"));
    expect(container.textContent).not.toContain(translate("workflow.approveAction"));
    await act(async () => {
      latest.resolve(approvedProject("approval-conflict", "Running"));
      await new Promise((resolve) => setTimeout(resolve, 0));
    });
    expect(container.textContent).toContain(translate("workflow.conflictReloaded"));
    expect(container.textContent).not.toContain(translate("workflow.approveAction"));
    expect(container.textContent).toContain(translate("workflow.resumeAction"));
  });

  it("does not offer Resume after a 409 refresh finds a Running project with an active attempt", async () => {
    const latest = deferred<AcademicProjectDto>();
    const getProject = vi.spyOn(api, "getAcademicProject")
      .mockResolvedValueOnce(approvedProject("resume-conflict", "Running"))
      .mockReturnValueOnce(latest.promise);
    vi.spyOn(api, "listAcademicProjects").mockResolvedValue([summary("resume-conflict")]);
    vi.spyOn(api, "runAcademicProject").mockRejectedValue(new ApiError(409, "checkpoint changed"));

    const translate = await mountPanel();
    expect(container.textContent).toContain(translate("workflow.resumeAction"));
    await act(async () => {
      buttonNamed(container, translate("workflow.resumeAction")).click();
      await new Promise((resolve) => setTimeout(resolve, 0));
    });

    expect(getProject).toHaveBeenCalledTimes(2);
    expect(container.textContent).toContain(translate("workflow.conflictReloading"));
    expect(container.textContent).not.toContain(translate("workflow.resumeAction"));
    await act(async () => {
      latest.resolve({ ...approvedProject("resume-conflict", "Running"), activeAttemptId: "active-attempt-1" });
      await new Promise((resolve) => setTimeout(resolve, 0));
    });
    expect(container.textContent).toContain(translate("workflow.conflictReloaded"));
    expect(container.textContent).toContain(translate("workflow.stageStatus.running"));
    expect(container.textContent).not.toContain(translate("workflow.resumeAction"));
    expect(api.runAcademicProject).toHaveBeenCalledTimes(1);
  });
});

describe("Academic discovery and evidence review", () => {
  const base = project("review");
  const stages = [
    base.stages[0],
    { ...base.stages[0], stage: "Discover", state: "NotStarted", completedAtUtc: null },
    { ...base.stages[0], stage: "Screen", state: "NotStarted", completedAtUtc: null },
  ];
  const prepared: AcademicProjectDto = { ...base, stages, connectedStages: ["Plan", "Discover", "Screen"], missingStages: [] };
  const approved = { ...approvedProject("review", "Running"), stages, connectedStages: prepared.connectedStages };
  const reviewing: AcademicProjectDto = {
    ...prepared,
    pendingApproval: { ...base.pendingApproval!, kind: "SourceLibrary", approvalKey: "review:library", checkpointRevision: 6 },
    discoveryPartial: true,
    sources: [
      { sourceId: "article", title: "Article with reviewed abstract", abstract: "Abstract retained.", sourceType: "journal_article", screening: "Included", accessLevel: "Abstract", doi: "10.1234/review", url: null },
      { sourceId: "book", title: "Catalogue entry", abstract: null, sourceType: "book", screening: "Excluded", accessLevel: "MetadataOnly", doi: null, url: "javascript:alert(0)" },
    ],
  };

  it("runs discovery after Plan approval and submits only the explicitly selected eligible sources", async () => {
    vi.spyOn(api, "listAcademicProjects").mockResolvedValue([base.project]);
    vi.spyOn(api, "getAcademicProject").mockResolvedValue(prepared);
    const approve = vi.spyOn(api, "submitAcademicApproval").mockResolvedValueOnce(approved).mockResolvedValueOnce(reviewing);
    const run = vi.spyOn(api, "runAcademicProject").mockResolvedValue(reviewing);
    const t = await mountPanel();
    await act(async () => { buttonNamed(container, t("workflow.approveAndSearch")).click(); });
    expect(run).toHaveBeenCalledWith("review");
    expect(container.textContent).toContain(t("workflow.partialDiscovery"));
    const [article, book] = Array.from(container.querySelectorAll<HTMLInputElement>('input[type="checkbox"]'));
    expect(book.disabled).toBe(true);
    expect(container.querySelector('a[href^="javascript:"]')).toBeNull();
    expect(buttonNamed(container, t("workflow.approveSources")).disabled).toBe(true);
    await act(async () => { article.click(); });
    await act(async () => { buttonNamed(container, t("workflow.approveSources")).click(); });
    expect(approve).toHaveBeenLastCalledWith("review", "SourceLibrary", "review:library", 6, "Approved", null, ["article"]);
  });

  it("keeps the result and previous selections through a source save, while the new evidence choice stays unchecked", async () => {
    const before = { ...reviewing, canEditSources: true };
    const previous = before.sources![0];
    const added = { ...previous, sourceId: "fresh", title: "Decision-making style and performance", doi: "10.1234/new" };
    const after = { ...before, project: { ...base.project, revision: 7 }, sources: [previous, added],
      pendingApproval: { ...before.pendingApproval!, approvalKey: "sources:7", checkpointRevision: 7 } };
    vi.spyOn(api, "listAcademicProjects").mockResolvedValue([base.project]);
    vi.spyOn(api, "getAcademicProject").mockResolvedValue(before);
    vi.spyOn(api, "lookupAcademicSource").mockResolvedValue({ partial: false, candidates: [{ ...added,
      publicationYear: null, isbn: null, authors: [], confirmationToken: "server-confirmation" }] });
    vi.spyOn(api, "addAcademicCatalogSource").mockResolvedValue(after);
    const submit = vi.spyOn(api, "submitAcademicApproval").mockResolvedValue(after);
    const t = await mountPanel();
    await act(async () => {
      container.querySelector<HTMLInputElement>("#academic-source-article")!.click();
      buttonNamed(container, t("intake.catalogTab")).click();
    });
    await act(async () => {
      const query = container.querySelector<HTMLInputElement>('input[type="text"]')!;
      Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value")!.set!.call(query, added.title);
      query.dispatchEvent(new Event("input", { bubbles: true }));
    });
    await act(async () => buttonNamed(container, t("intake.find")).click());
    await act(async () => buttonNamed(container, t("intake.addCatalog")).click());
    const card = container.querySelector("article")!;
    expect(buttonNamed(card, t("intake.added")).disabled).toBe(true);
    expect(card.querySelector("a")?.getAttribute("href")).toBe("#academic-source-fresh");
    expect(container.querySelector<HTMLInputElement>("#academic-source-article")?.checked).toBe(true);
    expect(container.querySelector<HTMLInputElement>("#academic-source-fresh")?.checked).toBe(false);
    await act(async () => buttonNamed(container, "Plan").click());
    expect(container.querySelector("#academic-review-sources")?.closest("[hidden]")).not.toBeNull();
    await act(async () => buttonNamed(container, "Sources").click());
    expect(container.querySelector("#academic-review-sources")?.closest("[hidden]")).toBeNull();
    expect(container.querySelector<HTMLInputElement>("#academic-source-article")?.checked).toBe(true);
    expect(submit).not.toHaveBeenCalled();
    await act(async () => buttonNamed(container, t("workflow.approveSources")).click());
    expect(submit).toHaveBeenCalledWith("review", "SourceLibrary", "sources:7", 7, "Approved", null, ["article"]);
  });

  it("commits the saved report after final approval even when every stage is already complete", async () => {
    const finalized = {
      ...approved, stages: stages.map(stage => ({ ...stage, state: "Completed" })),
      pendingApproval: null, verification: { reportPassed: true, findings: [], checksRun: [] },
    };
    vi.spyOn(api, "listAcademicProjects").mockResolvedValue([base.project]);
    vi.spyOn(api, "getAcademicProject").mockResolvedValue({
      ...finalized, pendingApproval: { ...base.pendingApproval!, kind: "FinalVerification" },
    });
    vi.spyOn(api, "submitAcademicApproval").mockResolvedValue(finalized);
    const run = vi.spyOn(api, "runAcademicProject").mockResolvedValue({
      ...finalized, project: { ...base.project, state: "Completed" }, reportJobId: "saved-job",
    });
    const t = await mountPanel();
    await act(async () => { buttonNamed(container, t("workflow.approveFinal")).click(); });
    expect(run).toHaveBeenCalledWith(base.project.projectId);
    await act(async () => buttonNamed(container, "Export").click());
    expect(container.querySelector('a[href$="?job=saved-job"]')).not.toBeNull();
  });

  it("reopens the persisted chapters and links the completed report to its own export", async () => {
    vi.spyOn(api, "listAcademicProjects").mockResolvedValue([base.project]);
    vi.spyOn(api, "getAcademicProject").mockResolvedValue({
      ...reviewing, project: { ...base.project, state: "Completed" }, pendingApproval: null,
      chapters: [{ chapterId: "c1", heading: "Reviewed studies", blocks: [{text: "Saved evidence from the abstract.", citationSourceIds: ["article"]}] }],
      reportJobId: "8e2ea012-f29b-42a7-8294-95df50fe685d",
    });
    await mountPanel();
    expect(container.querySelector('a[href*="?job="]')).toBeNull();
    await act(async () => buttonNamed(container, "Export").click());
    const report = container.querySelector("article");
    expect(report?.textContent).toContain("Evidence report");
    expect(report?.textContent).toContain("Saved evidence from the abstract.");
    expect(report?.textContent).toContain("Article with reviewed abstract");
    expect(container.querySelector('a[href*="?job="]')?.getAttribute("href"))
      .toBe("/create/research/academic/export?job=8e2ea012-f29b-42a7-8294-95df50fe685d");
  });
});

describe("saved-plan deletion in two tabs", () => {
  it("keeps unsaved writing from the open plan when another tab deletes it during a different deletion", async () => {
    const channel = {
      onmessage: null as ((event: {data: string}) => Promise<void>) | null,
      close: vi.fn(), postMessage: vi.fn(),
    };
    vi.stubGlobal("BroadcastChannel", class { constructor() { return channel; } });
    const opened = approvedProject("opened", "Completed");
    const picked = { ...summary("picked"), canDelete: true, revision: 7 };
    vi.spyOn(api, "listAcademicProjects").mockResolvedValueOnce([opened.project, picked])
      .mockResolvedValueOnce([picked]).mockResolvedValue([]);
    vi.spyOn(api, "getAcademicProject").mockResolvedValueOnce(opened)
      .mockRejectedValue(new ApiError(404, "Plan deleted", undefined, "PROJECT_NOT_FOUND"));
    vi.spyOn(manuscriptApi, "get").mockResolvedValue({
      projectId: "opened", title: "Open manuscript", language: "en", revision: 2, targetWords: 20000, wordCount: 0,
      sources: [], chapters: [{id: "intro", heading: "Introduction", text: "", targetWords: 2000, wordCount: 0}],
    });
    const deleting = deferred<void>();
    const remove = vi.spyOn(api, "deleteAcademicProject").mockReturnValue(deleting.promise);
    await mountPanel(true, "opened", {section: "chapters"});
    const editor = () => container.querySelector<HTMLTextAreaElement>('textarea[aria-label="Chapter text"]');
    await vi.waitFor(async () => {
      await act(async () => { await new Promise(resolve => setTimeout(resolve, 10)); });
      expect(editor()).not.toBeNull();
    });
    const passage = "My unsaved interview analysis.";
    await act(async () => {
      Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, "value")!.set!.call(editor(), passage);
      editor()!.dispatchEvent(new Event("input", {bubbles: true}));
    });
    const picker = container.querySelector("select")!;
    await act(async () => {
      picker.value = "picked";
      picker.dispatchEvent(new Event("change", {bubbles: true}));
    });
    await act(async () => buttonNamed(container, "Delete saved plan").click());
    await act(async () => buttonNamed(container, "Delete plan").click());
    expect(remove).toHaveBeenCalledOnce();
    expect(remove).toHaveBeenCalledWith("picked", 7);

    expect(channel.onmessage).toBeTypeOf("function");
    await act(async () => channel.onmessage!({data: "opened"}));
    expect(buttonNamed(container, "Cancel").disabled).toBe(true);
    const recovered = container.querySelector<HTMLTextAreaElement>('[aria-label="Unsaved writing"] textarea');
    expect(recovered?.value).toBe(passage);
    expect(recovered?.readOnly).toBe(true);
    await act(async () => deleting.resolve());
    expect(channel.postMessage).toHaveBeenCalledWith("picked");
    expect(container.querySelector('[role="dialog"]')).toBeNull();
    expect(container.querySelector('option[value="picked"], option[value="opened"]')).toBeNull();
    expect(recovered?.isConnected).toBe(true);
  });
});
