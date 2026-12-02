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

  it.each([null, undefined, "", "   ", "IQD"])("rejects a legacy maximum with currency %s", (currency) => {
    const preview = preflight();
    Object.assign(preview.costGuardrails, { currency });
    expect(() => readMovieProductionRenderQuote(preview)).toThrow(/complete current production quote/i);
  });

  it.each([null, undefined, "", "IQD"])("rejects a structured maximum with currency %s even if guardrails say USD", (currency) => {
    const preview = preflight({
      priceIntent: { expectedMaximumAmountUsd: 0.00001234, currency: "USD", quoteFingerprint: "structured" },
    });
    Object.assign(preview.priceIntent!, { currency });
    expect(() => readMovieProductionRenderQuote(preview)).toThrow(/complete current production quote/i);
  });

  it("uses the structured USD maximum and fingerprint even if the legacy estimate differs", () => {
    const preview = preflight({
      priceIntent: { expectedMaximumAmountUsd: 0.00001234, currency: "usd", quoteFingerprint: "structured" },
    });
    preview.costGuardrails.currency = "IQD";

    const quote = readMovieProductionRenderQuote(preview);
    expect(quote).toEqual({ estimatedProviderCostUsd: 0.00001234, currency: "USD", quoteFingerprint: "structured" });
    expect(formatMovieProductionRenderQuote(quote, "en-US")).toBe("$0.00001234");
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
