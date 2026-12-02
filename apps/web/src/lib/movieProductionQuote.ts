import type { MovieProductionPreflight } from "@/lib/api";

export type MovieProductionRenderQuote = {
  quoteFingerprint: string;
  estimatedProviderCostUsd: number;
  currency: string;
};

/**
 * Turn the read-only preflight into an actionable quote only when the server
 * supplied a price-bound fingerprint and no non-confirmation admission blocker.
 * A cost-confirmation-required result is expected here: the UI will present the
 * quoted amount before setting confirmationAccepted on the render request.
 */
export function readMovieProductionRenderQuote(preflight: MovieProductionPreflight): MovieProductionRenderQuote {
  const amount = preflight.costGuardrails.estimatedProviderCostUsd;
  if (!preflight.quoteFingerprint
    || !preflight.costGuardrails.estimatedProviderCostKnown
    || typeof amount !== "number"
    || !Number.isFinite(amount)
    || amount < 0) {
    throw new Error("A complete current production quote is unavailable. Refresh preflight before continuing.");
  }
  if (!preflight.canProceed && preflight.rejectionCode !== "GENERATION_CONFIRMATION_REQUIRED") {
    throw new Error(preflight.rejectionMessage || preflight.summary || "Production preflight is not ready.");
  }
  const currency = preflight.costGuardrails.currency;
  if (typeof currency !== "string" || currency.trim().toUpperCase() !== "USD") {
    throw new Error("The current production quote must be denominated in USD before confirmation.");
  }
  return {
    quoteFingerprint: preflight.quoteFingerprint,
    estimatedProviderCostUsd: amount,
    currency: "USD",
  };
}

/** Bind the exact preview fingerprint to the user's explicit render confirmation. */
export function bindMovieProductionRenderQuote<T extends object>(
  input: T,
  quote: MovieProductionRenderQuote,
): T & { confirmationAccepted: true; expectedQuoteFingerprint: string } {
  return {
    ...input,
    confirmationAccepted: true,
    expectedQuoteFingerprint: quote.quoteFingerprint,
  };
}

export function formatMovieProductionRenderQuote(quote: MovieProductionRenderQuote, locale: string): string {
  return formatMovieQuoteAmount(quote.estimatedProviderCostUsd, quote.currency, locale);
}

export function formatMovieQuoteAmount(amount: number, currency: string, locale: string): string {
  try {
    return new Intl.NumberFormat(locale, {
      style: "currency",
      currency,
      maximumFractionDigits: 8,
    }).format(amount);
  } catch {
    return `${currency} ${amount.toFixed(8)}`;
  }
}
