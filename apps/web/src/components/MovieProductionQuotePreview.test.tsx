// @vitest-environment jsdom
import { act, createElement, type ReactNode } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, describe, expect, it, vi } from "vitest";
import { api, type MovieProductionCheckpoint, type MovieProductionExecution, type MovieProductionPreflight, type MovieProductionVersion, type MovieProject, type MovieShot } from "@/lib/api";
import { languagePackIds, legacyLocaleForLanguagePack, translateLanguagePack } from "@/lib/languagePackRegistry";
import type { LanguagePackId } from "@/lib/languagePackTypes";
import { formatMovieProductionRenderQuote } from "@/lib/movieProductionQuote";
import { productionIntentForTier } from "@/lib/movieProductionResolution";
import { FullMovieWorkspaceView, ProductionModule } from "./FullMovieWorkspaceView";
import { MovieProductionWorkspace } from "./MovieProductionWorkspace";

const authHarness = vi.hoisted(() => ({ userId: "account-a" }));
vi.mock("@/components/AuthProvider", () => ({ useAuth: () => ({ user: { id: authHarness.userId } }) }));

const localeHarness = vi.hoisted(() => ({ packId: "en" }));
vi.mock("@/components/LocaleProvider", async (importOriginal) => {
  const actual = await importOriginal<typeof import("@/components/LocaleProvider")>();
  const registry = await import("@/lib/languagePackRegistry");
  return {
    ...actual,
    useLocale: () => {
      const packId = localeHarness.packId as LanguagePackId;
      return {
        locale: registry.legacyLocaleForLanguagePack(packId),
        t: (key: string, variables?: Record<string, string>) => registry.translateLanguagePack(packId, key, variables),
      };
    },
  };
});

(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true;
const mounted: Array<{ root: Root; container: HTMLDivElement }> = [];
const quoteAmount = 0.26;
const quoteFingerprint = "synthetic-current-quote-fingerprint";
const renderIntent = productionIntentForTier("Draft");

function mount(element: ReactNode) {
  const container = document.createElement("div");
  document.body.appendChild(container);
  const root = createRoot(container);
  mounted.push({ root, container });
  act(() => root.render(element));
  return { root, container };
}

function dispose(root: Root, container: HTMLDivElement) {
  act(() => root.unmount());
  container.remove();
  const index = mounted.findIndex((item) => item.root === root);
  if (index >= 0) mounted.splice(index, 1);
}

afterEach(() => {
  for (const { root, container } of mounted.splice(0)) {
    act(() => root.unmount());
    container.remove();
  }
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  window.sessionStorage.clear();
  authHarness.userId = "account-a";
});

function deferred<T>() {
  let resolve!: (value: T) => void;
  const promise = new Promise<T>((resolvePromise) => { resolve = resolvePromise; });
  return { promise, resolve };
}

function buttonWithText(container: HTMLElement, text: string): HTMLButtonElement {
  const button = [...container.querySelectorAll<HTMLButtonElement>("button")]
    .find((candidate) => candidate.textContent?.includes(text));
  if (!button) throw new Error(`Could not find button containing ${JSON.stringify(text)} in: ${container.textContent}`);
  return button;
}

function execution(status: string): MovieProductionExecution {
  return {
    generationJobId: "job-render-1",
    jobType: "movie_video_render",
    status,
    progressPercent: status === "Failed" ? 100 : 0,
    retryCount: 0,
    attemptCount: 1,
    qualityControlStatus: "Pending",
    errorCode: status === "Failed" ? "SYNTHETIC_FAILURE" : null,
    errorMessage: status === "Failed" ? "Synthetic failed render for retry UI." : null,
    assetId: null,
    assetType: null,
    attempts: [],
  };
}

function version(overrides: Partial<MovieProductionVersion> & Pick<MovieProductionVersion, "id" | "versionNumber" | "stage" | "status">): MovieProductionVersion {
  return {
    id: overrides.id,
    movieShotId: "shot-1",
    versionNumber: overrides.versionNumber,
    stage: overrides.stage,
    status: overrides.status,
    label: overrides.label ?? "Synthetic production version",
    compositionJson: "{}",
    regenerationMetadataJson: null,
    stageProvenanceJson: null,
    continuitySnapshotReferenceJson: null,
    cinematographyReferenceJson: null,
    sourceVersionId: overrides.sourceVersionId ?? null,
    generationJobId: overrides.generationJobId ?? null,
    assetId: null,
    firstFrameAssetId: null,
    lastFrameAssetId: null,
    firstFrameNotes: null,
    lastFrameNotes: null,
    rejectionReason: null,
    createdAt: "2026-09-30T00:00:00Z",
    updatedAt: "2026-09-30T00:00:00Z",
    reviewedAt: overrides.status === "Approved" ? "2026-09-30T00:00:00Z" : null,
    assetReferences: [],
    execution: overrides.execution ?? null,
  };
}

function projectWithApprovedMotion(retry: boolean): MovieProject {
  const versions = [
    version({ id: "storyboard-1", versionNumber: 1, stage: "ApprovedStoryboard", status: "Approved", label: "Approved visual plan" }),
    version({ id: "keyframe-1", versionNumber: 2, stage: "ApprovedKeyframe", status: "Approved", label: "Approved source frame", sourceVersionId: "storyboard-1" }),
    version({ id: "motion-1", versionNumber: 3, stage: "MotionPreview", status: "Approved", label: "Approved motion check", sourceVersionId: "keyframe-1" }),
  ];
  if (retry) versions.push(version({ id: "render-1", versionNumber: 4, stage: "ProductionRender", status: "Draft", label: "Failed master pass", sourceVersionId: "motion-1", generationJobId: "job-render-1", execution: execution("Failed") }));
  const shot: MovieShot = {
    id: "shot-1",
    sequence: 1,
    description: "A train enters the frame.",
    purpose: "Establish the journey",
    subjects: "Train",
    subjectCharacterIds: [],
    locationSet: "Station",
    durationSeconds: 8,
    productionRequirements: null,
    continuityReferences: null,
    cameraAndFraming: "Wide · 35mm",
    cameraMotion: "Slow push",
    cinematographyJson: null,
    cinematographySummary: "Quiet wide shot",
    narration: null,
    dialogue: null,
    visualContinuityNotes: "Red scarf remains visible.",
    status: "Active",
    planState: "ReadyForStoryboard",
    readiness: { ready: true, checks: [], missing: [], summary: "Shot plan is ready." },
    productionStage: "ProductionRender",
    clips: [],
    productionVersions: versions,
    takes: [],
  };
  return {
    id: "movie-1",
    workspaceId: "workspace-1",
    projectId: null,
    mode: "Full",
    status: "Draft",
    title: "Night train",
    description: "A quiet journey through the city.",
    durationSeconds: 60,
    aspectRatio: "16:9",
    style: "cinematic",
    language: "en",
    additionalInstructions: null,
    createdAt: "2026-09-30T00:00:00Z",
    updatedAt: "2026-09-30T00:00:00Z",
    guide: {
      id: "guide-1",
      visualLanguage: "Natural",
      cameraLanguage: "Handheld",
      colorAndLighting: "Blue hour",
      soundAndNarration: "Sparse",
      continuityRules: "Keep the red scarf visible.",
      updatedAt: "2026-09-30T00:00:00Z",
    },
    scenes: [{ id: "scene-1", sequence: 1, title: "Platform", summary: "The train arrives.", durationSeconds: 8, continuityNotes: null, narration: null, dialogue: null, clips: [], shots: [shot] }],
    characters: [],
    locations: [],
    clips: [],
    assemblies: [],
    world: { locations: [], sets: [], props: [], references: [], usages: [], facts: [], locks: [] },
  };
}

function projectWithFailedProductionRender(project: MovieProject, renderId: string, jobId = `job-${renderId}`): MovieProject {
  const result = structuredClone(project);
  const shot = result.scenes[0].shots[0];
  const versions = shot.productionVersions ?? [];
  const failedExecution = execution("Failed");
  failedExecution.generationJobId = jobId;
  shot.productionVersions = [...versions, version({
    id: renderId,
    versionNumber: Math.max(0, ...versions.map(item => item.versionNumber)) + 1,
    stage: "ProductionRender",
    status: "Draft",
    label: "Synthetic failed render",
    sourceVersionId: "motion-1",
    generationJobId: jobId,
    execution: failedExecution,
  })];
  return result;
}

function quotePreflight(intent = renderIntent): MovieProductionPreflight {
  return {
    schemaVersion: 2,
    movieShotId: "shot-1",
    sourceProductionVersionId: "motion-1",
    isExpensiveProduction: true,
    canProceed: false,
    decision: "cost_confirmation_required",
    summary: "Synthetic server quote is ready for explicit confirmation.",
    checks: [],
    recommendations: [],
    adaptiveResolution: {
      sourceResolution: intent.targetResolution,
      targetResolution: intent.targetResolution,
      processingPath: "native",
      qualityTier: intent.qualityTier,
      qualityConfidence: 1,
      minimumQualityConfidence: 0,
      qcEscalationRequired: false,
      escalateToSourceResolution: null,
      reasonCodes: [],
    },
    costGuardrails: { estimatedProviderCostUsd: 0.20, estimatedProviderCostKnown: true, currency: "USD" } as unknown as MovieProductionPreflight["costGuardrails"],
    rejectionCode: "GENERATION_CONFIRMATION_REQUIRED",
    rejectionMessage: "The exact maximum quote needs confirmation.",
    priceIntent: { expectedMaximumAmountUsd: quoteAmount, currency: "USD", quoteFingerprint },
    quoteFingerprint,
  };
}

function checkpoint(): MovieProductionCheckpoint {
  return {
    movieProjectId: "movie-1",
    version: 1,
    state: "NotStarted",
    progressPercent: 0,
    totalShots: 1,
    completedShots: 0,
    runningShots: 0,
    blockedShots: 0,
    recoverableShots: 0,
    pendingApprovalShots: 0,
    observedAt: "2026-09-30T00:00:00Z",
    lastRecoveredAt: null,
    items: [],
    recoveryActions: [],
  };
}

describe("Movie production quote confirmation", () => {
  it.each([
    ["480p Draft", "480p", "Fast"],
    ["720p Standard", "720p", "Standard"],
  ] as const)("quotes and queues the selected %s pass only after confirmation", async (label, targetResolution, qualityTier) => {
    localeHarness.packId = "en";
    const intent = { targetResolution, qualityTier };
    const getPreflight = vi.spyOn(api, "getMovieProductionPreflight").mockResolvedValue(quotePreflight(intent));
    const queueRender = vi.spyOn(api, "queueMovieProductionRender").mockResolvedValue({
      job: { id: "job" }, clipId: "clip", version: { id: "version" },
    } as never);
    vi.spyOn(api, "getMovieProductionCheckpoint").mockResolvedValue(checkpoint());
    const project = projectWithApprovedMotion(false);
    const { container } = mount(createElement(MovieProductionWorkspace, {
      project, completionPercent: 0, onRefresh: async () => project,
    }));

    const tier = buttonWithText(container, label);
    await act(async () => { tier.click(); });
    expect(tier.getAttribute("aria-pressed")).toBe("true");
    expect(getPreflight).not.toHaveBeenCalled();
    await act(async () => { buttonWithText(container, "Create master pass").click(); });
    expect(getPreflight).toHaveBeenCalledWith("shot-1", { sourceVersionId: "motion-1", ...intent });
    const dialog = container.querySelector<HTMLElement>('[role="dialog"]')!;
    expect(dialog.textContent).toContain(translateLanguagePack("en", "movieBody.production.renderQuoteDetail", {
      resolution: intent.targetResolution, quality: intent.qualityTier,
    }));
    expect(queueRender).not.toHaveBeenCalled();
    await act(async () => { buttonWithText(dialog, translateLanguagePack("en", "movieBody.production.confirmAndQueue")).click(); });
    expect(queueRender).toHaveBeenCalledWith("shot-1", expect.objectContaining({
      ...intent, sourceVersionId: "motion-1", confirmationAccepted: true,
      expectedMaximumAmountUsd: quoteAmount, expectedQuoteFingerprint: quoteFingerprint,
    }), expect.any(String));
  });

  it.each(["en", "ar", "ku", "zh-CN"] as LanguagePackId[])("renders localized quote and pending behavior for %s on Create and Retry", async (packId) => {
    expect(languagePackIds).toEqual(["en", "ar", "ku", "zh-CN"]);
    localeHarness.packId = packId;
    for (const retry of [false, true]) {
      vi.restoreAllMocks();
      const preflight = deferred<MovieProductionPreflight>();
      const getPreflight = vi.spyOn(api, "getMovieProductionPreflight").mockReturnValue(preflight.promise);
      const queueRender = vi.spyOn(api, "queueMovieProductionRender").mockResolvedValue({ job: { id: "job" }, clipId: "clip", version: { id: "version" } } as never);
      const project = projectWithApprovedMotion(retry);
      const onRefresh = vi.fn(async () => projectWithFailedProductionRender(project, "version", "job"));
      const { root, container } = mount(createElement(MovieProductionWorkspace, { project, completionPercent: 0, onRefresh }));
      const initiatingButton = buttonWithText(container, retry ? "Retry master pass" : "Create master pass");

      await act(async () => { initiatingButton.click(); });
      expect(getPreflight).toHaveBeenCalledTimes(1);
      expect(getPreflight).toHaveBeenCalledWith("shot-1", {
        sourceVersionId: "motion-1",
        targetResolution: renderIntent.targetResolution,
        qualityTier: renderIntent.qualityTier,
      });
      const checkingQuote = translateLanguagePack(packId, "movieBody.production.checkingQuote");
      const pendingButton = buttonWithText(container, checkingQuote);
      expect(pendingButton.textContent).toContain(checkingQuote);
      expect(pendingButton.disabled).toBe(true);
      pendingButton.click();
      expect(getPreflight).toHaveBeenCalledTimes(1);

      await act(async () => {
        preflight.resolve(quotePreflight());
        await preflight.promise;
      });
      const dialog = container.querySelector<HTMLElement>('[role="dialog"]');
      expect(dialog).not.toBeNull();
      const titleKey = retry ? "movieBody.production.confirmRetry" : "movieBody.production.confirmPass";
      const expectedTitle = translateLanguagePack(packId, titleKey);
      const expectedDetail = translateLanguagePack(packId, "movieBody.production.renderQuoteDetail", {
        resolution: renderIntent.targetResolution,
        quality: renderIntent.qualityTier,
      });
      expect(dialog?.querySelector("h3")?.textContent).toBe(expectedTitle);
      expect(dialog?.querySelector("p")?.textContent).toContain(expectedDetail);
      expect(dialog?.querySelector(".movie-production-confirmation-preview > span")?.textContent)
        .toBe(translateLanguagePack(packId, "movieBody.production.maximumEstimatedPrice"));
      const formattedAmount = formatMovieProductionRenderQuote({ quoteFingerprint, expectedMaximumAmountUsd: quoteAmount, currency: "USD" }, legacyLocaleForLanguagePack(packId));
      expect(dialog?.textContent).toContain(formattedAmount);
      const confirmLabel = translateLanguagePack(packId, "movieBody.production.confirmAndQueue");
      expect(buttonWithText(container, confirmLabel)).toBeDefined();
      expect(queueRender).not.toHaveBeenCalled();

      await act(async () => {
        buttonWithText(container, confirmLabel).click();
        await Promise.resolve();
      });
      expect(queueRender).toHaveBeenCalledWith("shot-1", expect.objectContaining({
        sourceVersionId: "motion-1",
        targetResolution: renderIntent.targetResolution,
        qualityTier: renderIntent.qualityTier,
        label: retry ? "Master retry" : "Master pass",
        confirmationAccepted: true,
        expectedMaximumAmountUsd: quoteAmount,
        expectedQuoteFingerprint: quoteFingerprint,
      }), expect.any(String));
      dispose(root, container);
    }
  });

  it.each(["workspace", "full"])("blocks a non-USD render price intent in the %s production interface", async (view) => {
    const preview = quotePreflight();
    preview.priceIntent!.currency = "IQD";
    vi.spyOn(api, "getMovieProductionCheckpoint").mockResolvedValue(checkpoint());
    const getPreflight = vi.spyOn(api, "getMovieProductionPreflight").mockResolvedValue(preview);
    const confirm = vi.spyOn(window, "confirm").mockReturnValue(true);
    const queueRender = vi.spyOn(api, "queueMovieProductionRender").mockResolvedValue({} as never);
    const props = { project: projectWithApprovedMotion(false), completionPercent: 0, onRefresh: async () => undefined };
    const { root, container } = mount(view === "full" ? createElement(ProductionModule, props) : createElement(MovieProductionWorkspace, props));

    await act(async () => { buttonWithText(container, "Create master pass").click(); });
    expect(getPreflight).toHaveBeenCalledTimes(1);
    expect(container.querySelector('[role="dialog"]')).toBeNull();
    expect(confirm).not.toHaveBeenCalled();
    expect(queueRender).not.toHaveBeenCalled();
    expect(container.textContent).toMatch(/complete current production quote is unavailable/i);
    dispose(root, container);
  });

  it.each([
    { surface: "routed", retry: false }, { surface: "routed", retry: true },
    { surface: "alternate", retry: false }, { surface: "alternate", retry: true },
  ])("replays a confirmed $surface render (retry=$retry) after the server commits and the response is lost", async ({ surface, retry }) => {
    localeHarness.packId = "en";
    const project = projectWithApprovedMotion(retry);
    let currentProject = project;
    vi.spyOn(api, "getMovieProject").mockImplementation(async () => currentProject);
    vi.spyOn(api, "getMovieOverview").mockRejectedValue(new Error("No overview fixture"));
    vi.spyOn(api, "getCinematographyPresets").mockResolvedValue([]);
    vi.spyOn(api, "getMovieProductionCheckpoint").mockResolvedValue(checkpoint());
    let preview = quotePreflight();
    vi.spyOn(api, "getMovieProductionPreflight").mockImplementation(async () => preview);
    vi.spyOn(window, "confirm").mockReturnValue(true);
    const posted: Array<{ key: string; body: string }> = [];
    const accepted = new Map<string, string>();
    let response: "lost" | "truncated" | "received" = "lost";
    vi.stubGlobal("fetch", async (url: string, init: RequestInit) => {
      if (url.endsWith("/api/auth/csrf")) return Response.json({ token: "test-token" });
      expect(url).toMatch(/\/api\/movie-studio\/shots\/shot-1\/production\/render$/);
      expect(init.method).toBe("POST");
      const key = new Headers(init.headers).get("Idempotency-Key");
      expect(key).toBeTruthy();
      const body = String(init.body);
      posted.push({ key: key!, body });
      if (accepted.has(key!)) expect(accepted.get(key!)).toBe(body);
      else {
        accepted.set(key!, body);
        currentProject = projectWithFailedProductionRender(currentProject, `version-${key}`, `job-${key}`);
      }
      if (response === "truncated") return new Response("{", { status: 200 });
      if (response === "lost") throw new TypeError("Response lost after durable acceptance");
      return Response.json({ version: { id: "version-" + key }, job: { id: "job-" + key }, clipId: "clip-" + key });
    });
    async function open() {
      const view = surface === "routed"
        ? mount(createElement(FullMovieWorkspaceView, { projectId: project.id, module: "production" }))
        : mount(createElement(ProductionModule, { project: currentProject, completionPercent: 0, onRefresh: async () => currentProject }));
      await act(async () => { await Promise.resolve(); });
      return view;
    }
    async function submit(container: HTMLElement, action?: string) {
      const reviewLabel = translateLanguagePack("en", "movieBody.production.reviewCurrentQuote");
      const review = surface === "alternate" && [...container.querySelectorAll("button")].some(button => button.textContent === reviewLabel);
      const exactRetry = [...container.querySelectorAll("button")].some(button => button.textContent?.includes("Retry master pass"));
      const label = action ?? (review ? reviewLabel : exactRetry ? "Retry master pass" : retry ? "Retry master pass" : "Create master pass");
      await act(async () => { buttonWithText(container, label).click(); await new Promise(resolve => setTimeout(resolve, 0)); });
      if (surface === "routed") {
        const dialog = container.querySelector<HTMLElement>('[role="dialog"]');
        if (dialog) {
          expect(dialog.textContent).toContain(String(preview.priceIntent!.expectedMaximumAmountUsd));
          await act(async () => { buttonWithText(dialog, translateLanguagePack("en", "movieBody.production.confirmAndQueue")).click(); });
        }
      }
    }

    let view = await open();
    await submit(view.container);
    expect(view.container.querySelector('[role="alert"]')?.textContent || view.container.textContent).toContain("temporarily unavailable");
    expect(accepted.size).toBe(1);
    await submit(view.container);
    expect(posted).toHaveLength(2);
    expect(posted[1]).toEqual(posted[0]);
    expect(accepted.size).toBe(1);

    if (surface === "routed") {
      await submit(view.container, "Retry last action");
      expect(posted[2]).toEqual(posted[0]);
    }
    dispose(view.root, view.container);
    view = await open();
    response = "truncated";
    await submit(view.container);
    expect(view.container.textContent).toContain("The render confirmation could not be read.");
    const truncatedOperation = posted.at(-1)!;
    response = "received";
    await submit(view.container);
    expect(posted.at(-1)).toEqual(truncatedOperation);
    expect(accepted.size).toBe(2);

    await submit(view.container);
    expect(posted.at(-1)?.key).not.toBe(truncatedOperation.key);
    expect(accepted.size).toBe(3);

    response = "lost";
    await submit(view.container);
    const prior = posted.at(-1)!;
    response = "received";
    await submit(view.container);
    expect(posted.at(-1)).toEqual(prior);
    preview = {
      ...preview,
      costGuardrails: { ...preview.costGuardrails, estimatedProviderCostUsd: 0.625 },
      priceIntent: { ...preview.priceIntent!, expectedMaximumAmountUsd: 0.625 },
    };
    await submit(view.container);
    const repriced = posted.at(-1)!;
    expect(repriced.key).not.toBe(prior.key);
    expect(JSON.parse(repriced.body).expectedMaximumAmountUsd).toBe(0.625);

    preview = {
      ...preview, quoteFingerprint: "changed-provider-quote",
      priceIntent: { ...preview.priceIntent!, quoteFingerprint: "changed-provider-quote" },
    };
    await submit(view.container);
    const requoted = posted.at(-1)!;
    expect(requoted.key).not.toBe(repriced.key);
    expect(JSON.parse(requoted.body).expectedQuoteFingerprint).toBe("changed-provider-quote");

    dispose(view.root, view.container);
    authHarness.userId = "account-b";
    view = await open();
    await submit(view.container);
    expect(posted.at(-1)?.body).toBe(requoted.body);
    expect(posted.at(-1)?.key).not.toBe(requoted.key);

    if (retry) {
      const beforeNewFailure = posted.at(-1)!;
      // A later failed pass is a new action even when its approved motion and price are identical.
      currentProject = projectWithFailedProductionRender(currentProject, "later-failed-version");
      dispose(view.root, view.container);
      view = await open();
      await submit(view.container);
      expect(posted.at(-1)?.body).toBe(beforeNewFailure.body);
      expect(posted.at(-1)?.key).not.toBe(beforeNewFailure.key);
    }
  });

  it("localizes the separate Full Movie render prompt without dropping the maximum quote", async () => {
    localeHarness.packId = "zh-CN";
    vi.spyOn(api, "getMovieProductionCheckpoint").mockResolvedValue(checkpoint());
    vi.spyOn(api, "getMovieProductionPreflight").mockResolvedValue(quotePreflight());
    const confirm = vi.spyOn(window, "confirm").mockReturnValue(false);
    const queueRender = vi.spyOn(api, "queueMovieProductionRender").mockResolvedValue({} as never);
    const { root, container } = mount(createElement(ProductionModule, {
      project: projectWithApprovedMotion(false),
      completionPercent: 0,
      onRefresh: async () => undefined,
    }));

    await act(async () => { await Promise.resolve(); await Promise.resolve(); });
    await act(async () => {
      buttonWithText(container, "Create master pass").click();
      await new Promise((resolve) => setTimeout(resolve, 0));
    });
    expect(confirm).toHaveBeenCalledTimes(1);
    const prompt = confirm.mock.calls[0][0];
    expect(prompt).toContain(translateLanguagePack("zh-CN", "movieBody.production.confirmPass"));
    expect(prompt).toContain(translateLanguagePack("zh-CN", "movieBody.production.maximumEstimatedPrice"));
    expect(prompt).toContain(formatMovieProductionRenderQuote({ quoteFingerprint, expectedMaximumAmountUsd: quoteAmount, currency: "USD" }, "en"));
    expect(prompt).toContain(translateLanguagePack("zh-CN", "movieBody.production.renderQuoteDetail", {
      resolution: renderIntent.targetResolution,
      quality: renderIntent.qualityTier,
    }));
    expect(queueRender).not.toHaveBeenCalled();
    dispose(root, container);
  });

  it("replays a routed confirmation through the alternate retry without a second quote or consent", async () => {
    localeHarness.packId = "en";
    const project = projectWithApprovedMotion(false);
    const acceptedProject = projectWithFailedProductionRender(project, "v", "j");
    vi.spyOn(api, "getMovieProject").mockResolvedValue(project);
    vi.spyOn(api, "getMovieOverview").mockRejectedValue(new Error("No overview fixture"));
    vi.spyOn(api, "getCinematographyPresets").mockResolvedValue([]);
    vi.spyOn(api, "getMovieProductionCheckpoint").mockResolvedValue(checkpoint());
    const quote = vi.spyOn(api, "getMovieProductionPreflight").mockResolvedValueOnce(quotePreflight())
      .mockRejectedValue(new Error("A fresh quote is unavailable."));
    const prompt = vi.spyOn(window, "confirm").mockReturnValue(false);
    const queue = vi.spyOn(api, "queueMovieProductionRender")
      .mockRejectedValueOnce(new Error("Response lost after acceptance"))
      .mockResolvedValueOnce({ version: { id: "v" }, job: { id: "j" }, clipId: "c" } as never);
    const page = mount(createElement(FullMovieWorkspaceView, { projectId: project.id, module: "production" }));
    await act(async () => { await Promise.resolve(); });
    await act(async () => { buttonWithText(page.container, "Create master pass").click(); });
    await act(async () => { buttonWithText(page.container, translateLanguagePack("en", "movieBody.production.confirmAndQueue")).click(); });
    dispose(page.root, page.container);

    const alternate = mount(createElement(ProductionModule, { project, completionPercent: 0, onRefresh: async () => acceptedProject }));
    await act(async () => { await Promise.resolve(); });
    await act(async () => { buttonWithText(alternate.container, "Retry master pass").click(); });
    expect(queue).toHaveBeenCalledTimes(2);
    expect(queue.mock.calls[1]).toEqual(queue.mock.calls[0]);
    expect(quote).toHaveBeenCalledTimes(1);
    expect(prompt).not.toHaveBeenCalled();
    expect(buttonWithText(alternate.container, "Create master pass")).toBeDefined();
  });

  it("keeps the public routed render exact through refresh failure and remount until authoritative state reconciles", async () => {
    localeHarness.packId = "en";
    const initialProject = projectWithApprovedMotion(false);
    const acceptedProject = projectWithFailedProductionRender(initialProject, "accepted-render", "accepted-job");
    const laterProject = projectWithFailedProductionRender(acceptedProject, "later-render", "later-job");
    const projectResponses: Array<MovieProject | Error> = [
      initialProject,
      new Error("First project refresh failed after acceptance."),
      new Error("Second project refresh failed after replay."),
      initialProject,
      acceptedProject,
      laterProject,
    ];
    let projectRead = 0;
    vi.spyOn(api, "getMovieProject").mockImplementation(async () => {
      const response = projectResponses[projectRead++] ?? laterProject;
      if (response instanceof Error) throw response;
      return response;
    });
    vi.spyOn(api, "getMovieOverview").mockRejectedValue(new Error("No overview fixture"));
    vi.spyOn(api, "getCinematographyPresets").mockResolvedValue([]);
    const quote = vi.spyOn(api, "getMovieProductionPreflight").mockResolvedValue(quotePreflight());
    const posted: Array<{ key: string; body: string }> = [];
    let acceptedKey = "";
    const queue = vi.spyOn(api, "queueMovieProductionRender").mockImplementation(async (_shotId, input, idempotencyKey) => {
      const key = idempotencyKey!;
      posted.push({ key, body: JSON.stringify(input) });
      if (!acceptedKey) acceptedKey = key;
      return (key === acceptedKey
        ? { version: { id: "accepted-render" }, job: { id: "accepted-job" }, clipId: "accepted-clip" }
        : { version: { id: "later-render" }, job: { id: "later-job" }, clipId: "later-clip" }) as never;
    });
    async function open() {
      const view = mount(createElement(FullMovieWorkspaceView, { projectId: initialProject.id, module: "production" }));
      await act(async () => { await Promise.resolve(); });
      return view;
    }
    async function clickPrimary(container: HTMLElement) {
      const retry = [...container.querySelectorAll("button")].some(button => button.textContent?.includes("Retry master pass"));
      await act(async () => { buttonWithText(container, retry ? "Retry master pass" : "Create master pass").click(); await new Promise(resolve => setTimeout(resolve, 0)); });
      const dialog = container.querySelector<HTMLElement>('[role="dialog"]');
      if (dialog) {
        await act(async () => {
          buttonWithText(dialog, translateLanguagePack("en", "movieBody.production.confirmAndQueue")).click();
          await new Promise(resolve => setTimeout(resolve, 0));
        });
      }
    }

    let view = await open();
    await clickPrimary(view.container);
    expect(posted).toHaveLength(1);
    expect(view.container.textContent).toContain("Production status could not be refreshed");
    const storedKey = Object.keys(sessionStorage).find(key => key.startsWith("taslim:movie:render:v2:"));
    expect(storedKey).toBeDefined();
    expect(sessionStorage.getItem(storedKey!)).toContain(posted[0].key);

    await clickPrimary(view.container);
    expect(posted).toHaveLength(2);
    expect(posted[1]).toEqual(posted[0]);
    dispose(view.root, view.container);

    view = await open();
    await clickPrimary(view.container);
    expect(posted).toHaveLength(3);
    expect(posted[2]).toEqual(posted[0]);
    expect(quote).toHaveBeenCalledTimes(1);
    expect(projectRead).toBe(5);
    expect(sessionStorage.getItem(storedKey!)).toBeNull();

    await clickPrimary(view.container);
    expect(quote).toHaveBeenCalledTimes(2);
    expect(posted).toHaveLength(4);
    expect(posted[3].key).not.toBe(posted[0].key);
    expect(queue).toHaveBeenCalledTimes(4);
    expect(projectRead).toBe(6);
    expect(sessionStorage.getItem(storedKey!)).toBeNull();
    dispose(view.root, view.container);
  });

  it("retains the alternate view's durable-save requirement before submitting", async () => {
    localeHarness.packId = "en";
    vi.spyOn(api, "getMovieProductionCheckpoint").mockResolvedValue(checkpoint());
    vi.spyOn(api, "getMovieProductionPreflight").mockResolvedValue(quotePreflight());
    vi.spyOn(window, "confirm").mockReturnValue(true);
    vi.spyOn(Storage.prototype, "setItem").mockImplementation(() => { throw new Error("storage full"); });
    const queue = vi.spyOn(api, "queueMovieProductionRender");
    const view = mount(createElement(ProductionModule, { project: projectWithApprovedMotion(false), completionPercent: 0, onRefresh: async () => undefined }));
    await act(async () => { await Promise.resolve(); });
    await act(async () => { buttonWithText(view.container, "Create master pass").click(); });
    expect(queue).not.toHaveBeenCalled();
    expect(view.container.textContent).toContain("No render was submitted");
  });

  it("leaves an ownerless saved render untouched and requires fresh consent for a new account", async () => {
    localeHarness.packId = "en";
    authHarness.userId = "different-account";
    const legacyKey = "taslim:full-movie:pending-render:shot-1";
    const old = JSON.stringify({ idempotencyKey: "other-operation", input: {
      sourceVersionId: "motion-1", ...renderIntent, label: "Master pass", confirmationAccepted: true,
      expectedMaximumAmountUsd: quoteAmount, expectedQuoteFingerprint: quoteFingerprint,
    } });
    sessionStorage.setItem(legacyKey, old);
    vi.spyOn(api, "getMovieProductionCheckpoint").mockResolvedValue(checkpoint());
    const getPreflight = vi.spyOn(api, "getMovieProductionPreflight").mockResolvedValue(quotePreflight());
    const confirm = vi.spyOn(window, "confirm").mockReturnValueOnce(false).mockReturnValueOnce(true);
    const queue = vi.spyOn(api, "queueMovieProductionRender").mockResolvedValue({ version: { id: "v" }, job: { id: "j" }, clipId: "c" } as never);
    const { container } = mount(createElement(ProductionModule, {
      project: projectWithApprovedMotion(false), completionPercent: 0, onRefresh: async () => undefined,
    }));
    await act(async () => { await Promise.resolve(); });
    expect(container.textContent).toContain("production history");
    expect(container.textContent).not.toContain("Retry master pass");
    const review = buttonWithText(container, "Review current quote");
    await act(async () => { review.click(); });
    expect(queue).not.toHaveBeenCalled();
    await act(async () => { review.click(); });
    expect(getPreflight).toHaveBeenCalledTimes(2);
    expect(confirm).toHaveBeenCalledTimes(2);
    expect(queue).toHaveBeenCalledTimes(1);
    expect(queue.mock.calls[0][2]).not.toBe("other-operation");
    expect(sessionStorage.getItem(legacyKey)).toBe(old);
  });

  it("replays the exact confirmed render payload and idempotency key after an ambiguous response", async () => {
    localeHarness.packId = "en";
    vi.spyOn(api, "getMovieProductionCheckpoint").mockResolvedValue(checkpoint());
    const getPreflight = vi.spyOn(api, "getMovieProductionPreflight").mockResolvedValue(quotePreflight());
    const confirm = vi.spyOn(window, "confirm").mockReturnValue(true);
    const queueRender = vi.spyOn(api, "queueMovieProductionRender")
      .mockRejectedValueOnce(new Error("The response was lost after submission."))
      .mockResolvedValueOnce({ job: { id: "j" }, clipId: "c", version: { id: "v" } } as never);
    const project = projectWithApprovedMotion(false);
    const onRefresh = vi.fn(async () => undefined);
    const firstMount = mount(createElement(ProductionModule, { project, completionPercent: 0, onRefresh }));

    await act(async () => { await Promise.resolve(); await Promise.resolve(); });
    await act(async () => {
      buttonWithText(firstMount.container, "Create master pass").click();
      await new Promise((resolve) => setTimeout(resolve, 0));
    });
    expect(queueRender).toHaveBeenCalledTimes(1);
    const firstOperation = queueRender.mock.calls[0];
    expect(firstOperation[2]).toEqual(expect.any(String));
    expect(confirm).toHaveBeenCalledTimes(1);
    dispose(firstMount.root, firstMount.container);

    const retryMount = mount(createElement(ProductionModule, { project, completionPercent: 0, onRefresh }));
    await act(async () => { await Promise.resolve(); await Promise.resolve(); });
    expect(buttonWithText(retryMount.container, "Retry master pass")).toBeDefined();
    await act(async () => {
      buttonWithText(retryMount.container, "Retry master pass").click();
      await new Promise((resolve) => setTimeout(resolve, 0));
    });

    expect(queueRender).toHaveBeenCalledTimes(2);
    expect(queueRender.mock.calls[1]).toEqual(firstOperation);
    expect(getPreflight).toHaveBeenCalledTimes(1);
    expect(confirm).toHaveBeenCalledTimes(1);
    dispose(retryMount.root, retryMount.container);
  });

  it("reuses an accepted Full Movie render operation after the project refresh fails", async () => {
    localeHarness.packId = "en";
    vi.spyOn(api, "getMovieProductionCheckpoint").mockResolvedValue(checkpoint());
    const getPreflight = vi.spyOn(api, "getMovieProductionPreflight").mockResolvedValue(quotePreflight());
    const confirm = vi.spyOn(window, "confirm").mockReturnValue(true);
    const project = projectWithApprovedMotion(false);
    const acceptedProject = projectWithFailedProductionRender(project, "accepted-render", "accepted-job");
    const queueRender = vi.spyOn(api, "queueMovieProductionRender").mockResolvedValue({ version: { id: "accepted-render" }, job: { id: "accepted-job" }, clipId: "accepted-clip" } as never);
    const onRefresh = vi.fn<() => Promise<MovieProject | void>>()
      .mockRejectedValueOnce(new Error("Project refresh failed after the render was accepted."))
      .mockResolvedValueOnce(acceptedProject);
    const { root, container } = mount(createElement(ProductionModule, {
      project,
      completionPercent: 0,
      onRefresh,
    }));

    await act(async () => { await Promise.resolve(); await Promise.resolve(); });
    await act(async () => {
      buttonWithText(container, "Create master pass").click();
      await new Promise((resolve) => setTimeout(resolve, 0));
    });

    expect(queueRender).toHaveBeenCalledTimes(1);
    expect(onRefresh).toHaveBeenCalledTimes(1);
    const savedKey = Object.keys(window.sessionStorage).find(key => key.startsWith("taslim:movie:render:v2:"));
    expect(savedKey).toBeDefined();
    expect(window.sessionStorage.getItem(savedKey!)).toContain(queueRender.mock.calls[0][2]);
    expect(buttonWithText(container, "Retry master pass")).toBeDefined();
    const acceptedOperation = queueRender.mock.calls[0];

    await act(async () => {
      buttonWithText(container, "Retry master pass").click();
      await new Promise((resolve) => setTimeout(resolve, 0));
    });

    expect(queueRender).toHaveBeenCalledTimes(2);
    expect(queueRender.mock.calls[1]).toEqual(acceptedOperation);
    expect(getPreflight).toHaveBeenCalledTimes(1);
    expect(confirm).toHaveBeenCalledTimes(1);
    expect(onRefresh).toHaveBeenCalledTimes(2);
    expect(window.sessionStorage.getItem(savedKey!)).toBeNull();
    dispose(root, container);
  });

  it.each([
    { description: "non-USD", currency: "EUR" },
    { description: "missing", currency: undefined },
  ])("does not request confirmation for a $description quote currency", async ({ currency }) => {
    localeHarness.packId = "en";
    vi.spyOn(api, "getMovieProductionCheckpoint").mockResolvedValue(checkpoint());
    const validPreflight = quotePreflight();
    vi.spyOn(api, "getMovieProductionPreflight").mockResolvedValue({
      ...validPreflight,
      priceIntent: { ...validPreflight.priceIntent!, currency: currency as string },
    });
    const confirm = vi.spyOn(window, "confirm").mockReturnValue(true);
    const queueRender = vi.spyOn(api, "queueMovieProductionRender").mockResolvedValue({} as never);
    const { root, container } = mount(createElement(ProductionModule, {
      project: projectWithApprovedMotion(false),
      completionPercent: 0,
      onRefresh: async () => undefined,
    }));

    await act(async () => { await Promise.resolve(); await Promise.resolve(); });
    await act(async () => {
      buttonWithText(container, "Create master pass").click();
      await new Promise((resolve) => setTimeout(resolve, 0));
    });

    expect(confirm).not.toHaveBeenCalled();
    expect(queueRender).not.toHaveBeenCalled();
    dispose(root, container);
  });
});

it("offers both source image paths on an already approved planning frame", async () => {
  const project = { ...projectWithApprovedMotion(false), projectId: "linked-project" };
  const generate = vi.spyOn(api, "generateMovieKeyframe").mockResolvedValue({} as Awaited<ReturnType<typeof api.generateMovieKeyframe>>);
  vi.spyOn(api, "listMoviePropPhotos").mockResolvedValue([{ id: "photo", name: "Green Jawda.jpg" }]);
  const attach = vi.spyOn(api, "createMovieProductionVersion").mockResolvedValue({} as Awaited<ReturnType<typeof api.createMovieProductionVersion>>);
  const { container } = mount(<MovieProductionWorkspace project={project} completionPercent={0} onRefresh={async () => project} />);
  await act(async () => buttonWithText(container, "Generate source image").click());
  const dialog = container.querySelector<HTMLElement>('[role="dialog"]')!;
  expect(dialog.textContent).toContain("may use credits");
  expect(generate).not.toHaveBeenCalled();
  await act(async () => buttonWithText(dialog, translateLanguagePack("en", "movieBody.production.continue")).click());
  expect(generate).toHaveBeenCalledWith("shot-1", expect.objectContaining({ sourceStoryboardVersionId: "storyboard-1" }), "shot-1/keyframe-1");
  await act(async () => buttonWithText(container, "Choose from project files").click());
  const select = container.querySelector<HTMLSelectElement>(".movie-source-frame-controls select")!;
  await act(async () => { select.value = "photo"; select.dispatchEvent(new Event("change", { bubbles: true })); });
  await act(async () => buttonWithText(container, "Use as source frame").click());
  expect(attach).toHaveBeenCalledWith("shot-1", expect.objectContaining({ stage: "ProductionKeyframe", projectPhotoFileId: "photo", sourceVersionId: "storyboard-1" }));
  expect(generate).toHaveBeenCalledTimes(1);
});

it("explains a failed source-image reservation and waits for a confirmed retry", async () => {
  const project = projectWithApprovedMotion(false);
  const shot = project.scenes[0].shots[0];
  shot.productionVersions!.push(version({
    id: "failed-frame", versionNumber: 4, stage: "ProductionKeyframe", status: "PendingApproval",
    sourceVersionId: "storyboard-1", generationJobId: "failed-job",
    execution: { ...execution("Failed"), errorCode: "GENERATION_RESERVATION_REQUIRED" },
  }));
  const generate = vi.spyOn(api, "generateMovieKeyframe").mockResolvedValue({} as Awaited<ReturnType<typeof api.generateMovieKeyframe>>);
  const { container } = mount(<MovieProductionWorkspace project={project} completionPercent={0} onRefresh={async () => project} />);
  expect(container.textContent).toContain("Image generation failed");
  expect(container.textContent).toContain("could not reserve");
  expect(container.textContent).not.toContain("Awaiting source image review");
  await act(async () => buttonWithText(container, "Generate source image").click());
  expect(generate).not.toHaveBeenCalled();
  const dialog = container.querySelector<HTMLElement>('[role="dialog"]')!;
  await act(async () => buttonWithText(dialog, translateLanguagePack("en", "movieBody.production.continue")).click());
  expect(generate).toHaveBeenCalledWith(shot.id, expect.anything(), "shot-1/failed-frame");
});

it("confirms a separate scene still using the approved photo from this shot", async () => {
  const project = projectWithApprovedMotion(false);
  const shot = project.scenes[0].shots[0];
  const board = shot.productionVersions.find(v => v.stage === "ApprovedStoryboard")!;
  const photo = shot.productionVersions.find(v => v.stage === "ApprovedKeyframe")!;
  Object.assign(photo, { assetId: "product-photo", generationJobId: null, sourceVersionId: board.id });
  const generate = vi.spyOn(api, "generateMovieKeyframe").mockResolvedValue({} as Awaited<ReturnType<typeof api.generateMovieKeyframe>>);
  const { container } = mount(<MovieProductionWorkspace project={project} completionPercent={0} onRefresh={async () => project} />);
  await act(async () => buttonWithText(container, "Generate scene from approved photo").click());
  expect(generate).not.toHaveBeenCalled();
  const dialog = container.querySelector<HTMLElement>('[role="dialog"]')!;
  await act(async () => buttonWithText(dialog, translateLanguagePack("en", "movieBody.production.continue")).click());
  expect(generate).toHaveBeenCalledWith(shot.id, expect.objectContaining({
    referenceFrameVersionId: photo.id, sourceStoryboardVersionId: board.id,
  }), shot.id + "/" + photo.id + "/ref");
});

it("navigates a feature-length shot plan and restores the selected shot without queuing a render", async () => {
  const project = projectWithApprovedMotion(false);
  const seed = project.scenes[0];
  project.scenes = Array.from({ length: 60 }, (_, scene) => ({
    ...seed, id: "scene-" + (scene + 1), sequence: scene + 1, title: "Platform " + (scene + 1),
    shots: Array.from({ length: 20 }, (_, shot) => ({
      ...seed.shots[0], id: `shot-${scene + 1}-${shot + 1}`, sequence: shot + 1,
      description: scene === 41 && shot === 6 ? "Conductor closes the door" : "Train at the platform",
    })),
  }));
  const queue = vi.spyOn(api, "queueMovieProductionRender");
  const onTarget = vi.fn();
  const view = (accountId: string) => <MovieProductionWorkspace accountId={accountId} project={project} completionPercent={0} onTarget={onTarget} onRefresh={async () => project} />;
  const { root, container } = mount(view("film-editor"));
  const scenes = 'button[aria-controls^="production-scene-"]';
  const shots = 'button[aria-controls^="production-detail-"]';
  expect(container.querySelectorAll(scenes)).toHaveLength(5);
  expect(container.querySelectorAll(".movie-production-shot-card")).toHaveLength(0);
  await act(async () => container.querySelector<HTMLButtonElement>(scenes)!.click());
  expect(container.querySelectorAll(shots)).toHaveLength(5);
  await act(async () => container.querySelector<HTMLButtonElement>(shots)!.click());
  expect(container.querySelectorAll(".movie-production-shot-card")).toHaveLength(1);
  const input = container.querySelector<HTMLInputElement>('input[type="search"]')!;
  async function search(value: string) {
    await act(async () => {
      Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value")!.set!.call(input, value);
      input.dispatchEvent(new Event("input", { bubbles: true }));
    });
  }
  await search("S42.07");
  expect(onTarget).toHaveBeenLastCalledWith("scene-42", "shot-42-7");
  expect(container.querySelector(".movie-production-shot-card")?.textContent).toContain("Conductor closes the door");
  await search("missing shot");
  expect(container.querySelectorAll(scenes)).toHaveLength(0);
  await search("conductor");
  expect(container.querySelectorAll(shots)).toHaveLength(1);
  dispose(root, container);
  const restored = mount(view("film-editor"));
  expect(restored.container.querySelector('[aria-controls="production-detail-shot-42-7"]')?.getAttribute("aria-expanded")).toBe("true");
  expect(restored.container.querySelectorAll(scenes)).toHaveLength(5);
  expect(restored.container.querySelectorAll(shots)).toHaveLength(5);
  const other = mount(view("another-editor"));
  expect(other.container.querySelectorAll(".movie-production-shot-card")).toHaveLength(0);
  expect(queue).not.toHaveBeenCalled();
  window.localStorage.removeItem('taslim:movie:production:navigation:["film-editor","workspace-1","movie-1"]');
});
