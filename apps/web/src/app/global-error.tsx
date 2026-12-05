"use client";

import "./design-system.css";
import { localeDirection, localeTag, translate } from "@/lib/i18n";
import { readBrowserRootErrorLocale } from "@/lib/globalErrorI18n";

/* The root fallback must hard-navigate because the Next router may be part of the failed tree. */
/* eslint-disable @next/next/no-html-link-for-pages */

/**
 * The root layout is outside app/error.tsx. Keep this fallback independent of
 * providers so it can render when LocaleProvider, AuthProvider, or AppShell failed.
 * Never expose the error object: it may contain private or provider details.
 */
export default function GlobalError({
  error,
  reset,
}: {
  error: Error & { digest?: string };
  reset: () => void;
}) {
  if (typeof window !== "undefined") {
    console.error("Taslim global route recovery", error.digest ? "digest-present" : "digest-unavailable");
  }
  const locale = readBrowserRootErrorLocale();
  const t = (key: string) => translate(locale, key);

  return (
    <html lang={localeTag(locale)} dir={localeDirection(locale)}>
      <body dir={localeDirection(locale)} style={{ margin: 0, background: "var(--ui-canvas)", color: "var(--ui-ink)", fontFamily: "system-ui, sans-serif" }}>
        <main style={{ minHeight: "100vh", display: "grid", placeItems: "center", padding: "24px" }}>
          <section role="alert" aria-live="assertive" aria-labelledby="global-error-title" aria-describedby="global-error-description" style={{ maxWidth: "530px", padding: "48px 32px", textAlign: "center", border: "1px solid var(--ui-border)", borderRadius: "18px", background: "var(--ui-panel)", boxShadow: "0 20px 50px rgba(23,38,57,.07)" }}>
            <p style={{ margin: 0, color: "var(--ui-accent)", fontSize: "11px", fontWeight: 800, letterSpacing: ".12em", textTransform: "uppercase" }}>Taslim.ai</p>
            <h1 id="global-error-title" style={{ margin: "12px 0 14px", fontSize: "32px", letterSpacing: "-.05em" }}>{t("error.title")}</h1>
            <p id="global-error-description" style={{ margin: 0, color: "var(--ui-muted)", fontSize: "14px", lineHeight: 1.7 }}>{t("error.description")}</p>
            <div style={{ display: "flex", justifyContent: "center", gap: "9px", marginTop: "28px", flexWrap: "wrap" }}>
              <button type="button" onClick={reset} style={{ cursor: "pointer", border: 0, borderRadius: "8px", padding: "11px 14px", color: "var(--ui-on-accent)", background: "var(--ui-accent)", fontSize: "11px", fontWeight: 800 }}>{t("error.retry")}</button>
              <a href="/assets" style={{ display: "inline-flex", alignItems: "center", borderRadius: "8px", padding: "11px 14px", color: "var(--ui-accent)", background: "var(--ui-raised)", fontSize: "11px", fontWeight: 800, textDecoration: "none" }}>{t("error.openAssets")}</a>
            </div>
          </section>
        </main>
      </body>
    </html>
  );
}
