import type { MovieProductionPreflight, MovieProductionPriceIntent } from "@/lib/api";

export type MovieProductionRenderQuote = MovieProductionPriceIntent;

export function readMovieProductionRenderQuote(preflight: MovieProductionPreflight): MovieProductionRenderQuote {
  const requiresConfirmation = preflight.rejectionCode === "GENERATION_CONFIRMATION_REQUIRED"
    || preflight.decision === "cost_confirmation_required";
  if (!preflight.canProceed && !requiresConfirmation) {
    throw new Error(preflight.rejectionMessage || preflight.summary || "Production preflight is not ready.");
  }
  const quote = preflight.priceIntent;
  if (preflight.schemaVersion !== 2 || !quote?.quoteFingerprint
    || !Number.isFinite(quote.expectedMaximumAmountUsd) || quote.expectedMaximumAmountUsd < 0
    || typeof quote.currency !== "string" || quote.currency.trim().toUpperCase() !== "USD") {
    throw new Error("A complete current production quote is unavailable. Refresh the price before continuing.");
  }
  return { ...quote, currency: "USD" };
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
  return formatMovieQuoteAmount(quote.expectedMaximumAmountUsd, quote.currency, locale);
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
