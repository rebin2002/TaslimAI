// @vitest-environment jsdom
import { act, createElement, type ReactNode } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, describe, expect, it, vi } from "vitest";
import { api, type MovieProductionCheckpoint, type MovieProductionExecution, type MovieProductionPreflight, type MovieProductionVersion, type MovieProject, type MovieShot } from "@/lib/api";
import { languagePackIds, legacyLocaleForLanguagePack, translateLanguagePack } from "@/lib/languagePackRegistry";
import type { LanguagePackId } from "@/lib/languagePackTypes";
import { formatMovieProductionRenderQuote } from "@/lib/movieProductionQuote";
import { productionIntentForTier } from "@/lib/movieProductionResolution";
import { ProductionModule } from "./FullMovieWorkspaceView";
import { MovieProductionWorkspace } from "./MovieProductionWorkspace";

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
const quoteAmount = 0.375;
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
  window.sessionStorage.clear();
  vi.restoreAllMocks();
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

function quotePreflight(): MovieProductionPreflight {
  return {
    schemaVersion: 1,
    movieShotId: "shot-1",
    sourceProductionVersionId: "motion-1",
    isExpensiveProduction: true,
    canProceed: false,
    decision: "cost_confirmation_required",
    summary: "Synthetic server quote is ready for explicit confirmation.",
    checks: [],
    recommendations: [],
    adaptiveResolution: {
      sourceResolution: "480p",
      targetResolution: renderIntent.targetResolution,
      processingPath: "native",
      qualityTier: renderIntent.qualityTier,
      qualityConfidence: 1,
      minimumQualityConfidence: 0,
      qcEscalationRequired: false,
      escalateToSourceResolution: null,
      reasonCodes: [],
    },
    costGuardrails: { estimatedProviderCostUsd: quoteAmount, estimatedProviderCostKnown: true, currency: "USD" } as unknown as MovieProductionPreflight["costGuardrails"],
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
  it.each(["en", "ar", "ku", "zh-CN"] as LanguagePackId[])("renders localized quote and pending behavior for %s on Create and Retry", async (packId) => {
    expect(languagePackIds).toEqual(["en", "ar", "ku", "zh-CN"]);
    localeHarness.packId = packId;
    for (const retry of [false, true]) {
      vi.restoreAllMocks();
      const preflight = deferred<MovieProductionPreflight>();
      const getPreflight = vi.spyOn(api, "getMovieProductionPreflight").mockReturnValue(preflight.promise);
      const queueRender = vi.spyOn(api, "queueMovieProductionRender").mockResolvedValue({} as never);
      const project = projectWithApprovedMotion(retry);
      const onRefresh = vi.fn(async () => undefined);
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
      const formattedAmount = formatMovieProductionRenderQuote({ quoteFingerprint, estimatedProviderCostUsd: quoteAmount, currency: "USD" }, legacyLocaleForLanguagePack(packId));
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
    expect(prompt).toContain(formatMovieProductionRenderQuote({ quoteFingerprint, estimatedProviderCostUsd: quoteAmount, currency: "USD" }, "en"));
    expect(prompt).toContain(translateLanguagePack("zh-CN", "movieBody.production.renderQuoteDetail", {
      resolution: renderIntent.targetResolution,
      quality: renderIntent.qualityTier,
    }));
    expect(queueRender).not.toHaveBeenCalled();
    dispose(root, container);
  });

  it("replays the exact confirmed render payload and idempotency key after an ambiguous response", async () => {
    localeHarness.packId = "en";
    vi.spyOn(api, "getMovieProductionCheckpoint").mockResolvedValue(checkpoint());
    const getPreflight = vi.spyOn(api, "getMovieProductionPreflight").mockResolvedValue(quotePreflight());
    const confirm = vi.spyOn(window, "confirm").mockReturnValue(true);
    const queueRender = vi.spyOn(api, "queueMovieProductionRender")
      .mockRejectedValueOnce(new Error("The response was lost after submission."))
      .mockResolvedValueOnce({} as never);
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
    const queueRender = vi.spyOn(api, "queueMovieProductionRender").mockResolvedValue({} as never);
    const onRefresh = vi.fn<() => Promise<void>>()
      .mockRejectedValueOnce(new Error("Project refresh failed after the render was accepted."))
      .mockResolvedValueOnce(undefined);
    const { root, container } = mount(createElement(ProductionModule, {
      project: projectWithApprovedMotion(false),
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
    expect(window.sessionStorage.getItem("taslim:full-movie:pending-render:shot-1"))
      .toContain(queueRender.mock.calls[0][2]);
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
    expect(window.sessionStorage.getItem("taslim:full-movie:pending-render:shot-1")).toBeNull();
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
