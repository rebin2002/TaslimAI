import { describe, expect, it } from "vitest";
import type { MovieProductionPreflight } from "@/lib/api";
import {
  bindMovieProductionRenderQuote,
  formatMovieProductionRenderQuote,
  readEconomyRenderOffer,
  readMovieProductionRenderQuote,
} from "@/lib/movieProductionQuote";

function preflight(overrides: Partial<MovieProductionPreflight> = {}): MovieProductionPreflight {
  return {
    schemaVersion: 2,
    canProceed: true,
    priceIntent: { expectedMaximumAmountUsd: 0.26, quoteFingerprint: "current-price-bound-fingerprint", currency: "USD" },
    summary: "Ready",
    rejectionCode: null,
    rejectionMessage: null,
    quoteFingerprint: "current-price-bound-fingerprint",
    costGuardrails: {
      estimatedProviderCostUsd: 0.20,
      estimatedProviderCostKnown: true,
      currency: "USD",
    },
    ...overrides,
  } as MovieProductionPreflight;
}

describe("movie production quote binding", () => {
  it("keeps real-time as the default and binds a separate explicit Economy confirmation", () => {
    const priceIntent = { expectedMaximumAmountUsd: 0.16, quoteFingerprint: "batch-bound", currency: "USD" };
    const preview = preflight({ economyOffer: { priceIntent } });
    const regular = readMovieProductionRenderQuote(preview);
    expect(regular).toEqual(preview.priceIntent);
    expect(bindMovieProductionRenderQuote({}, regular)).not.toHaveProperty("economyRender");
    const economy = readEconomyRenderOffer(preview)!;
    expect(economy).toEqual({ ...priceIntent, economyRender: true });
    expect(bindMovieProductionRenderQuote({}, economy)).toEqual({
      economyRender: true, confirmationAccepted: true, expectedQuoteFingerprint: "batch-bound",
    });
  });

  it("preserves native audio on a regular quote and never offers a silent batch instead", () => {
    const preview = preflight({ economyOffer: { priceIntent: {
      expectedMaximumAmountUsd: 0.16, quoteFingerprint: "batch-only", currency: "USD",
    } } });
    expect(readEconomyRenderOffer(preview, true)).toBeNull();
    const input = bindMovieProductionRenderQuote({ generateAudio: true }, readMovieProductionRenderQuote(preview));
    expect(input.generateAudio).toBe(true);
    expect(input).not.toHaveProperty("economyRender");
    expect(input.expectedQuoteFingerprint).toBe("current-price-bound-fingerprint");
  });

  it("hides unavailable, incomplete, replayed or non-saving Economy offers", () => {
    expect(readEconomyRenderOffer(preflight())).toBeNull();
    expect(readEconomyRenderOffer(preflight({ economyOffer: { priceIntent: null } }))).toBeNull();
    for (const invalid of [{ expectedMaximumAmountUsd: 0 }, { expectedMaximumAmountUsd: 0.26 },
      { expectedMaximumAmountUsd: NaN }, { currency: "EUR" }, { quoteFingerprint: " " },
      { quoteFingerprint: "current-price-bound-fingerprint" }]) {
      const priceIntent = { expectedMaximumAmountUsd: 0.16, quoteFingerprint: "batch", currency: "USD", ...invalid };
      expect(readEconomyRenderOffer(preflight({ economyOffer: { priceIntent } }))).toBeNull();
    }
  });

  it("presents a complete current quote and binds the exact fingerprint after explicit confirmation", () => {
    const quote = readMovieProductionRenderQuote(preflight({
      canProceed: false,
      rejectionCode: "GENERATION_CONFIRMATION_REQUIRED",
    }));

    expect(quote).toEqual({
      quoteFingerprint: "current-price-bound-fingerprint",
      expectedMaximumAmountUsd: 0.26,
      currency: "USD",
    });
    expect(formatMovieProductionRenderQuote(quote, "en-US")).toBe("$0.26");
    expect(bindMovieProductionRenderQuote({ sourceVersionId: "motion-1" }, quote)).toEqual({
      sourceVersionId: "motion-1",
      confirmationAccepted: true,
      expectedQuoteFingerprint: "current-price-bound-fingerprint",
    });
  });

  it("requires an explicit customer price even when an older preflight has a provider estimate", () => {
    expect(() => readMovieProductionRenderQuote(preflight({ schemaVersion: 1 }))).toThrow(/complete current production quote/i);
    expect(() => readMovieProductionRenderQuote(preflight({ priceIntent: null }))).toThrow(/complete current production quote/i);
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
    expect(quote).toEqual({ expectedMaximumAmountUsd: 0.00001234, currency: "USD", quoteFingerprint: "structured" });
    expect(formatMovieProductionRenderQuote(quote, "en-US")).toBe("$0.00001234");
  });

  it("does not make an unavailable or unsupported preflight quote actionable", () => {
    expect(() => readMovieProductionRenderQuote(preflight({ priceIntent: null })))
      .toThrow(/complete current production quote/i);
    expect(() => readMovieProductionRenderQuote(preflight({
      canProceed: false,
      rejectionCode: "MOVIE_CLIP_DURATION_UNSUPPORTED",
    }))).toThrow(/ready/i);
  });

});
