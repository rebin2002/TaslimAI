"use client";

import { useEffect, useRef, useState, type FormEvent } from "react";
import { api, ApiError, type AcademicCatalogLookup, type AcademicProjectDto } from "@/lib/api";
import type { AcademicTranslate } from "./academicStrings";
import { AcademicPdfSourceForm } from "./AcademicPdfSourceForm";
import styles from "./AcademicResearchStudio.module.css";

export type SourceChange = (submit: () => Promise<AcademicProjectDto>) => Promise<void>;

export function AcademicProjectSourceIntake({ project, busy, commit, onConflict, t }: {
  project: AcademicProjectDto;
  busy: boolean;
  commit: SourceChange;
  onConflict: () => Promise<void>;
  t: AcademicTranslate;
}) {
  const [mode, setMode] = useState<"catalog" | "pdf" | null>(null);
  const [query, setQuery] = useState("");
  const [matches, setMatches] = useState<(AcademicCatalogLookup & { query: string }) | null>(null);
  const [searching, setSearching] = useState(false);
  const [problem, setProblem] = useState("");
  const active = useRef<AbortController | null>(null);
  useEffect(() => () => active.current?.abort(), []);
  const { projectId, revision } = project.project;
  const revising = project.pendingApproval?.kind !== "SourceLibrary";

  function resetSearch() {
    active.current?.abort();
    active.current = null;
    setMatches(null);
    setProblem("");
    setSearching(false);
  }

  async function search(event: FormEvent) {
    event.preventDefault();
    const term = query.trim();
    if (term.length < 2 || busy || searching) return;
    resetSearch();
    const controller = new AbortController();
    active.current = controller;
    setSearching(true);
    try {
      const found = await api.lookupAcademicSource(projectId, term, revision, controller.signal);
      if (!controller.signal.aborted) setMatches({ ...found, query: term });
    } catch (error) {
      if (controller.signal.aborted) return;
      if (error instanceof ApiError && error.status === 409) await onConflict().catch(() => {});
      else setProblem(t(error instanceof ApiError && error.status === 429 ? "workflow.searchThrottled" : "intake.lookupFailed"));
    } finally {
      if (!controller.signal.aborted) setSearching(false);
    }
  }

  function changeMode(next: "catalog" | "pdf") {
    resetSearch();
    setMode(next);
  }
  return (
    <section className={styles.workflowArtifact} aria-label={t("intake.heading")}>
      <h5 className={styles.workflowSubheading}>{t("intake.heading")}</h5>
      {revising ? <p>{t("intake.rebuildHint")}</p> : <p>{t("intake.addHint")}</p>}
      <div className={styles.barActions}>
        <button type="button" className={styles.secondaryButton} disabled={busy} aria-pressed={mode === "catalog"}
          onClick={() => changeMode("catalog")}>{t("intake.catalogTab")}</button>
        <button type="button" className={styles.secondaryButton} disabled={busy} aria-pressed={mode === "pdf"}
          onClick={() => changeMode("pdf")}>{t("intake.pdfTab")}</button>
        {revising ? <button type="button" className={styles.secondaryButton} disabled={busy}
          onClick={() => void commit(() => api.reviewAcademicSources(projectId, revision))}>{t("intake.reopen")}</button> : null}
      </div>
      {mode === "catalog" ? <>
        <form onSubmit={search} className={styles.workflowControls}>
          <label className={styles.field}><span className={styles.labelText}>{t("intake.query")}</span>
            <input className={styles.control} type="text" value={query} maxLength={500} disabled={busy}
              onChange={event => { resetSearch(); setQuery(event.target.value); }} />
          </label>
          <button type="submit" className={styles.secondaryButton} disabled={busy || searching || query.trim().length < 2}>
            {t(searching ? "workflow.working" : "intake.find")}
          </button>
        </form>
        {problem ? <p role="alert">{problem}</p> : null}
        {matches?.partial ? <p role="status">{t("workflow.partialDiscovery")}</p> : null}
        {matches && !matches.candidates.length ? <p role="status">{t("intake.noMatch")}</p> : null}
        {matches?.candidates.map(source => (
          <article key={source.sourceId} className={styles.workflowArtifact} aria-label={source.title}>
            <h6 dir="auto">{source.title}</h6>
            {source.authors.length || source.publicationYear ? <p>{[source.authors.join(", "), source.publicationYear].filter(Boolean).join(" · ")}</p> : null}
            {source.doi || source.isbn ? <p>{[source.doi && `DOI ${source.doi}`, source.isbn && `ISBN ${source.isbn}`].filter(Boolean).join(" · ")}</p> : null}
            <p>{t(source.accessLevel.toLowerCase() === "abstract" ? "workflow.abstractAvailable" : "access.metadata")}</p>
            <div><button type="button" disabled={busy} className={styles.secondaryButton}
              onClick={() => void commit(() => api.addAcademicCatalogSource(projectId, matches.query, source.sourceId, revision))}>
              {t("intake.addCatalog")}
            </button></div>
          </article>
        ))}
      </> : null}
      {mode === "pdf" ? <AcademicPdfSourceForm projectId={projectId} revision={revision} busy={busy}
        commit={commit} onConflict={onConflict} t={t} /> : null}
    </section>
  );
}
