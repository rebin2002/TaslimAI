import { describe, expect, it } from "vitest";
import type { MovieProductionPreflight } from "@/lib/api";
import {
  bindMovieProductionRenderQuote,
  formatMovieProductionRenderQuote,
  readMovieProductionRenderQuote,
} from "@/lib/movieProductionQuote";

function preflight(overrides: Partial<MovieProductionPreflight> = {}): MovieProductionPreflight {
  return {
    canProceed: true,
    summary: "Ready",
    rejectionCode: null,
    rejectionMessage: null,
    quoteFingerprint: "current-price-bound-fingerprint",
    costGuardrails: {
      estimatedProviderCostUsd: 0.125,
      estimatedProviderCostKnown: true,
      currency: "USD",
    },
    ...overrides,
  } as MovieProductionPreflight;
}

describe("movie production quote binding", () => {
  it("presents a complete current quote and binds the exact fingerprint after explicit confirmation", () => {
    const quote = readMovieProductionRenderQuote(preflight({
      canProceed: false,
      rejectionCode: "GENERATION_CONFIRMATION_REQUIRED",
    }));

    expect(quote).toEqual({
      quoteFingerprint: "current-price-bound-fingerprint",
      estimatedProviderCostUsd: 0.125,
      currency: "USD",
    });
    expect(formatMovieProductionRenderQuote(quote, "en-US")).toContain("0.125");
    expect(bindMovieProductionRenderQuote({ sourceVersionId: "motion-1" }, quote)).toEqual({
      sourceVersionId: "motion-1",
      confirmationAccepted: true,
      expectedQuoteFingerprint: "current-price-bound-fingerprint",
    });
  });

  it("does not make an unavailable or unsupported preflight quote actionable", () => {
    expect(() => readMovieProductionRenderQuote(preflight({ quoteFingerprint: null })))
      .toThrow(/complete current production quote/i);
    expect(() => readMovieProductionRenderQuote(preflight({
      canProceed: false,
      rejectionCode: "MOVIE_CLIP_DURATION_UNSUPPORTED",
    }))).toThrow(/ready/i);
  });

  it.each(["EUR", "", undefined])("rejects a quote with currency %s before it can be confirmed", (currency) => {
    expect(() => readMovieProductionRenderQuote(preflight({
      costGuardrails: {
        ...preflight().costGuardrails,
        currency: currency as string,
      },
    }))).toThrow(/denominated in USD/i);
  });
});
