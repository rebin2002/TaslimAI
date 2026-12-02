import { readFileSync } from "node:fs";
import { afterEach, describe, expect, it, vi } from "vitest";
import {
  api,
  confirmedMovieGenerationInputFromPreview,
  type MovieSceneGenerationPreview,
} from "../lib/api";

const workspaceSource = readFileSync(new URL("./FullMovieWorkspaceView.tsx", import.meta.url), "utf8");
const apiSource = readFileSync(new URL("../lib/api.ts", import.meta.url), "utf8");

afterEach(() => vi.unstubAllGlobals());

function publicQuotePreview(): MovieSceneGenerationPreview {
  return {
    durationSeconds: 7,
    sourceResolution: "720p",
    targetResolution: "1080p",
    qualityTier: "Standard",
    processingPath: "native",
    executionProfileVerified: true,
    canConfirmCost: true,
    costGuardrails: {
      estimateStatus: "known",
      estimatedProviderCostUsd: 0.14,
      estimatedProviderCostKnown: true,
      currency: "USD",
      unknownReason: null,
      warning: false,
      confirmationRequired: true,
      canProceed: true,
      workspaceCap: null,
      userCap: null,
      projectCap: null,
      warnings: [],
    },
    rejectionCode: null,
    rejectionMessage: null,
    providerKey: "synthetic-video",
    providerModelKey: "synthetic-v3",
    priceIntent: {
      durationSeconds: 7,
      sourceResolution: "720p",
      targetResolution: "1080p",
      qualityTier: "Standard",
      processingPath: "native",
      retryAttempts: 0,
      upscalingRequested: false,
      upscalePasses: 0,
    },
    quoteFingerprint: "server-preview-fingerprint-001",
  };
}

describe("Movie scene and shot generation quote boundary", () => {
  it("keeps the visible scene action on a read-only preview followed by explicit confirmation", () => {
    expect(workspaceSource).toContain('api.previewMovieSceneGeneration(projectId, sceneId, verifiedMovieClipProfile)');
    expect(workspaceSource).toContain("confirmedMovieGenerationInputFromPreview(preview)");
    expect(workspaceSource).toContain("generationReview.preview");
    expect(workspaceSource).toContain("Confirm estimate and queue");
    expect(workspaceSource).toContain("Estimated provider cost (maximum)");
    const confirmationHandler = workspaceSource.slice(
      workspaceSource.indexOf("async function confirmSceneGeneration()"),
      workspaceSource.indexOf("const refresh = async () =>", workspaceSource.indexOf("async function confirmSceneGeneration()")),
    );
    expect(confirmationHandler).toContain("generationReview.preview");
    expect(confirmationHandler).not.toContain("previewMovieSceneGeneration");
    expect(apiSource).toContain("expectedPriceIntent?: MovieGenerationCostIntent | null");
    expect(apiSource).toContain("expectedQuoteFingerprint?: string | null");
    expect(apiSource).toContain("expectedProviderCostUsd: number");
    expect(apiSource).toContain("priceIntent: MovieGenerationCostIntent | null");
    expect(apiSource).toContain("quoteFingerprint: string | null");
  });

  it("copies the server's USD maximum, provider/model, canonical intent, and fingerprint without recomputing them", () => {
    const preview = publicQuotePreview();
    const confirmed = confirmedMovieGenerationInputFromPreview(preview);
    expect(confirmed).toEqual({
      sourceResolution: "720p",
      targetResolution: "1080p",
      qualityTier: "Standard",
      processingPath: "native",
      retryAttempts: 0,
      upscalingRequested: false,
      upscalePasses: 0,
      confirmationAccepted: true,
      expectedProviderKey: "synthetic-video",
      expectedProviderModelKey: "synthetic-v3",
      expectedProviderCostUsd: 0.14,
      expectedPriceIntent: preview.priceIntent,
      expectedQuoteFingerprint: preview.quoteFingerprint,
    });
  });

  it("declines missing, stale, unknown, or non-USD previews rather than fabricating a new quote", () => {
    const valid = publicQuotePreview();
    expect(() => confirmedMovieGenerationInputFromPreview({ ...valid, canConfirmCost: false })).toThrow(/no valid USD quote/i);
    expect(() => confirmedMovieGenerationInputFromPreview({ ...valid, quoteFingerprint: null })).toThrow(/no valid USD quote/i);
    expect(() => confirmedMovieGenerationInputFromPreview({
      ...valid,
      costGuardrails: { ...valid.costGuardrails!, currency: "EUR" },
    })).toThrow(/no valid USD quote/i);
    expect(() => confirmedMovieGenerationInputFromPreview({
      ...valid,
      costGuardrails: { ...valid.costGuardrails!, estimatedProviderCostKnown: false, estimatedProviderCostUsd: null },
    })).toThrow(/no valid USD quote/i);
  });

  it("performs the real API-client scene and shot preview-to-submit calls with the exact server fields and idempotency keys", async () => {
    const preview = publicQuotePreview();
    const calls: Array<{ url: string; init: RequestInit }> = [];
    vi.stubGlobal("fetch", vi.fn(async (input: RequestInfo | URL, init: RequestInit = {}) => {
      const url = String(input);
      if (url.endsWith("/api/auth/csrf")) {
        return new Response(JSON.stringify({ token: "csrf-test-token" }), {
          status: 200,
          headers: { "Content-Type": "application/json" },
        });
      }
      calls.push({ url, init });
      return new Response(JSON.stringify(url.includes("generation-preview") ? preview : { project: {}, job: {}, clipId: "clip-test" }), {
        status: url.includes("generation-preview") ? 200 : 202,
        headers: { "Content-Type": "application/json" },
      });
    }));

    const projectId = "project-test";
    const sceneId = "scene-test";
    const shotId = "shot-test";
    const profile = { sourceResolution: "720p", targetResolution: "1080p", qualityTier: "Standard", processingPath: "native" };
    const scenePreview = await api.previewMovieSceneGeneration(projectId, sceneId, profile);
    const sceneInput = confirmedMovieGenerationInputFromPreview(scenePreview);
    await api.generateMovieScene(projectId, sceneId, sceneInput, "scene-exact-idempotency-key");

    const shotPreview = await api.previewMovieShotGeneration(shotId, profile);
    const shotInput = confirmedMovieGenerationInputFromPreview(shotPreview);
    await api.generateMovieShot(shotId, shotInput, "shot-exact-idempotency-key");

    const previewCalls = calls.filter(({ url }) => url.includes("generation-preview"));
    const submitCalls = calls.filter(({ url }) => url.endsWith("/generate"));
    expect(previewCalls.map(({ url }) => url)).toEqual([
      expect.stringContaining(`/api/movie-studio/projects/${projectId}/scenes/${sceneId}/generation-preview`),
      expect.stringContaining(`/api/movie-studio/shots/${shotId}/generation-preview`),
    ]);
    expect(JSON.parse(String(previewCalls[0].init.body))).toEqual(profile);
    expect(JSON.parse(String(previewCalls[1].init.body))).toEqual(profile);
    expect(submitCalls.map(({ url }) => url)).toEqual([
      expect.stringContaining(`/api/movie-studio/projects/${projectId}/scenes/${sceneId}/generate`),
      expect.stringContaining(`/api/movie-studio/shots/${shotId}/generate`),
    ]);
    expect(JSON.parse(String(submitCalls[0].init.body))).toEqual(sceneInput);
    expect(JSON.parse(String(submitCalls[1].init.body))).toEqual(shotInput);
    expect(new Headers(submitCalls[0].init.headers).get("Idempotency-Key")).toBe("scene-exact-idempotency-key");
    expect(new Headers(submitCalls[1].init.headers).get("Idempotency-Key")).toBe("shot-exact-idempotency-key");
  });
});
