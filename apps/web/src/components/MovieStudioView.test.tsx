import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import { locales, translate } from "@/lib/i18n";
import { isQuickMovieProviderReady, movieDraftDurationLimit, movieModeDurationLimit, nextMovieMode } from "./MovieStudioView";

const source = readFileSync(new URL("./MovieStudioView.tsx", import.meta.url), "utf8");

describe("Movie Studio mode switch accessibility", () => {
  it("keeps Quick clips bounded while allowing Full projects up to 120 minutes", () => {
    expect(movieModeDurationLimit("Quick")).toBe(3_600);
    expect(movieModeDurationLimit("Full")).toBe(7_200);
    expect(source).toContain('mode==="Quick" && quickLimit ? quickLimit : movieModeDurationLimit(mode)');
  });

  it("cycles modes with standard tab-list keys", () => {
    expect(nextMovieMode("Quick", "ArrowRight")).toBe("Full");
    expect(nextMovieMode("Full", "ArrowRight")).toBe("Quick");
    expect(nextMovieMode("Quick", "ArrowLeft")).toBe("Full");
    expect(nextMovieMode("Quick", "Home")).toBe("Quick");
    expect(nextMovieMode("Quick", "End")).toBe("Full");
    expect(nextMovieMode("Quick", "Enter")).toBeNull();
  });

  it("keeps the quick result inside the shared application landmark", () => {
    expect((source.match(/<main\b/g) ?? [])).toHaveLength(0);
  });

  it("exposes the mode switch as a labelled, roving-focus tablist", () => {
    expect(source).toContain('role="tablist"');
    expect(source.match(/role="tab"/g)).toHaveLength(2);
    expect(source).toContain('aria-selected={mode === "Quick"}');
    expect(source).toContain('aria-selected={mode === "Full"}');
    expect(source).toContain('aria-controls="movie-brief-panel"');
    expect(source).toContain('tabIndex={mode === "Quick" ? 0 : -1}');
    expect(source).toContain('tabIndex={mode === "Full" ? 0 : -1}');
    expect(source).toContain('onKeyDown={(event) => handleModeKeyDown(event, "Quick")}');
    expect(source).toContain('onKeyDown={(event) => handleModeKeyDown(event, "Full")}');
    expect(source).toContain('id="movie-brief-panel" role="tabpanel"');
    expect(source).toContain('aria-labelledby={`movie-mode-tab-${mode.toLowerCase()}`}');
  });

  it("routes the quick-result status chip through translation keys instead of hardcoded English", () => {
    const chipLine = source.split("\n").find((line) => line.includes("const label = outputAssetId"));
    expect(chipLine, "quick-result status chip line").toBeDefined();
    // Regression: the chip previously rendered raw "Ready to review"/"Brief saved",
    // which bypassed key lookup so no locale or installable zh-CN pack could cover it.
    expect(chipLine).not.toContain('"Ready to review"');
    expect(chipLine).not.toContain('"Brief saved"');
    expect(chipLine).toContain('t("movie.completed")');
    expect(chipLine).toContain('t("movie.briefSaved")');
  });

  it("keeps every status chip value translated in every launch locale", () => {
    for (const locale of locales) {
      expect(translate(locale, "movie.briefSaved"), `${locale}: movie.briefSaved`).not.toBe("movie.briefSaved");
      expect(translate(locale, "movie.briefSaved").trim(), `${locale}: movie.briefSaved`).not.toBe("");
      expect(translate(locale, "movie.completed"), `${locale}: movie.completed`).not.toBe("movie.completed");
      for (const status of ["preparing", "queued", "generating", "completed", "failed"]) {
        expect(translate(locale, `movie.state.${status}`), `${locale}: movie.state.${status}`).not.toBe(`movie.state.${status}`);
      }
    }
    expect(translate("en", "movie.briefSaved")).toBe("Brief saved");
    expect(translate("en", "movie.completed")).toBe("Ready to review");
  });
});

describe("Movie Studio Quick Movie provider readiness", () => {
  it("lets users save Quick and Full Movie briefs without a video-generation provider", () => {
    // The create-project API saves metadata and returns job:null in both modes;
    // it never submits a paid generation job. Readiness gates belong to later
    // video-generation operations, not the safe brief-save flow.
    expect(source).toContain("await api.createMovieProject({");
    expect(source).toContain("setSaved(result.project)");
    expect(source).toContain("setJob(result.job)");
    expect(source).not.toContain("canCreateMovieMode(");
    expect(source).toContain("disabled={!canSubmit || form.description.trim().length < 3}");
    expect(source).toContain('t("movieBody.quick.quickNote")');
  });

  it("advertises Quick Movie only when the configured provider is ready for quick_movie", () => {
    expect(isQuickMovieProviderReady(null)).toBe(false);
    expect(isQuickMovieProviderReady({ ready: false, supportedOperations: ["quick_movie"] })).toBe(false);
    expect(isQuickMovieProviderReady({ ready: true, supportedOperations: [] })).toBe(false);
    expect(isQuickMovieProviderReady({ ready: true, supportedOperations: ["scene_clip"] })).toBe(false);
    expect(isQuickMovieProviderReady({ ready: true, supportedOperations: ["scene_clip", "quick_movie"] })).toBe(true);
    expect(isQuickMovieProviderReady({ ready: true, supportedOperations: ["QUICK_MOVIE"] })).toBe(true);
  });
});

// Keep 120-minute film *plans* distinct from any single provider clip.
// Mode switching must not apply the Full timeline limit to Quick briefs.
describe("Movie Studio project duration controls", () => {
  it("allows two-hour Full Movie planning without expanding Quick brief limits", () => {
    expect(movieDraftDurationLimit("Quick")).toBe(3_600);
    expect(movieDraftDurationLimit("Full")).toBe(7_200);
    expect(source).toContain("return movieDraftDurationLimit(mode)");
  });

  it("keeps the full draft request independent of the Quick brief and its chosen duration", () => {
    expect(source).toContain("await api.startFullMovie({ workspaceId: workspace.id, title })");
    expect(source).toContain("const title = fullTitle.trim()");
    expect(source).toContain("durationSeconds: duration,");
    expect(source).toContain("setDuration(Number(event.target.value))");
    expect(source).not.toContain("movie-continuity-form");
  });
});
