import type { MovieProductionPreflight, MovieProductionPriceIntent } from "@/lib/api";

export type MovieProductionRenderQuote = MovieProductionPriceIntent;

export function readMovieProductionRenderQuote(preflight: MovieProductionPreflight): MovieProductionRenderQuote {
  const requiresConfirmation = preflight.rejectionCode === "GENERATION_CONFIRMATION_REQUIRED"
    || preflight.decision === "cost_confirmation_required";
  if (!preflight.canProceed && !requiresConfirmation) {
    throw new Error(preflight.rejectionMessage || preflight.summary || "Production preflight is not ready.");
  }
  const quote = preflight.priceIntent;
  if (preflight.schemaVersion !== 2 || !quote?.quoteFingerprint || quote.economyRender
    || !Number.isFinite(quote.expectedMaximumAmountUsd) || quote.expectedMaximumAmountUsd < 0
    || typeof quote.currency !== "string" || quote.currency.trim().toUpperCase() !== "USD") {
    throw new Error("A complete current production quote is unavailable. Refresh the price before continuing.");
  }
  return { ...quote, currency: "USD" };
}

// A missing or invalid alternative never changes the regular quote. The mode
// is supplied by the review UI only after the user selects the separate price.
export function readEconomyRenderOffer(preflight: MovieProductionPreflight, generateAudio = false): MovieProductionRenderQuote | null {
  // The delayed adapter cannot satisfy a native-audio request.
  if (generateAudio) return null;
  const regular = readMovieProductionRenderQuote(preflight);
  const offer = preflight.economyOffer?.priceIntent;
  if (!offer || typeof offer.quoteFingerprint !== "string" || !offer.quoteFingerprint.trim()
    || offer.quoteFingerprint === regular.quoteFingerprint || offer.currency !== "USD"
    || !Number.isFinite(offer.expectedMaximumAmountUsd) || offer.expectedMaximumAmountUsd <= 0
    || offer.expectedMaximumAmountUsd >= regular.expectedMaximumAmountUsd) return null;
  return { ...offer, economyRender: true };
}

/** Bind the exact preview fingerprint to the user's explicit render confirmation. */
export function bindMovieProductionRenderQuote<T extends object>(
  input: T,
  quote: MovieProductionRenderQuote,
): T & { confirmationAccepted: true; expectedQuoteFingerprint: string } {
  return {
    ...input,
    ...(quote.economyRender ? { economyRender: true as const } : {}),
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
