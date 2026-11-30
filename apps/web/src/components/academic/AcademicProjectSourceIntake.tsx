"use client";

import { useEffect, useRef, useState } from "react";
import { api, ApiError, type AcademicCatalogCandidate, type AcademicCatalogLookup, type AcademicProjectDto, type AcademicWorkflowSource } from "@/lib/api";
import type { AcademicStringKey, AcademicTranslate } from "./academicStrings";
import { AcademicPdfSourceForm } from "./AcademicPdfSourceForm";
import { isSelectable } from "./AcademicWorkflowReview";
import styles from "./AcademicResearchStudio.module.css";

export type SourceChange = (submit: () => Promise<AcademicProjectDto>, onFailure?: (cause: unknown) => void) => Promise<AcademicProjectDto | void>;
type CatalogMatches = AcademicCatalogLookup & { query: string; revision: number };

function savedSource(project: AcademicProjectDto, candidate: AcademicCatalogCandidate) {
  // The API returns canonical DOI/ISBN values. Merging with a PDF may preserve a different project source ID.
  return project.sources?.find(source => source.sourceId === candidate.sourceId ||
    (candidate.doi && candidate.doi.toLowerCase() === source.doi?.toLowerCase()) ||
    (candidate.isbn && candidate.isbn === source.isbn));
}

function addsPublisherByline(saved: AcademicWorkflowSource | undefined, candidate: AcademicCatalogCandidate) {
  return Boolean(saved && !saved.hasAuthorByline && candidate.hasAuthorByline && candidate.doi &&
    saved.doi?.toLowerCase() === candidate.doi.toLowerCase());
}

function canUpdate(saved: AcademicWorkflowSource | undefined, candidate: AcademicCatalogCandidate) {
  if (!saved) return false;
  return Boolean(addsPublisherByline(saved, candidate) || (candidate.isRetracted && !saved.isRetracted) || (candidate.needsEditorialReview && !saved.needsEditorialReview) ||
    (saved.accessLevel.toLowerCase() === "metadataonly" && !saved.abstract?.trim() && !saved.reviewedPdf &&
      candidate.accessLevel.toLowerCase() === "abstract"));
}

function addProblem(cause: unknown): AcademicStringKey {
  if (cause instanceof ApiError) {
    if (cause.code === "ACADEMIC_SOURCE_LIMIT") return "intake.limitForAdd";
    if (cause.code === "ACADEMIC_CATALOG_CHANGED" || cause.code === "ACADEMIC_CATALOG_INVALID") return "intake.findAgainHint";
    if (cause.code === "ACADEMIC_SOURCE_REVIEW_CONFLICT" || cause.code === "ACADEMIC_SOURCE_REVIEW_UNAVAILABLE") return "intake.staleAdd";
    if (cause.status === 429) return "workflow.searchThrottled";
    if (cause.status === 403 || cause.status === 404) return "workflow.accessChanged";
  }
  return "intake.addUnconfirmed";
}

export function AcademicProjectSourceIntake({ project, busy, commit, onConflict, t }: {
  project: AcademicProjectDto;
  busy: boolean;
  commit: SourceChange;
  onConflict: () => Promise<void>;
  t: AcademicTranslate;
}) {
  const [mode, setMode] = useState<"catalog" | "pdf" | null>(null);
  const [query, setQuery] = useState("");
  const [matches, setMatches] = useState<CatalogMatches | null>(null);
  const [searching, setSearching] = useState(false);
  const [problem, setProblem] = useState("");
  const [saving, setSaving] = useState("");
  const [added, setAdded] = useState<{ id: string; updated: boolean } | null>(null);
  const [failed, setFailed] = useState<{ id: string; revision: number; message: AcademicStringKey } | null>(null);
  const active = useRef<AbortController | null>(null);
  const savingRef = useRef("");
  useEffect(() => () => active.current?.abort(), []);
  const { projectId, revision } = project.project;
  const revising = project.pendingApproval?.kind !== "SourceLibrary";
  const atLimit = project.maxDiscoverySources !== undefined && project.sourceCount >= project.maxDiscoverySources;
  const locked = busy || Boolean(saving);

  function resetSearch() {
    active.current?.abort();
    active.current = null;
    setMatches(null);
    setProblem("");
    setAdded(null);
    setFailed(null);
    setSearching(false);
  }

  async function search() {
    const term = query.trim();
    if (term.length < 2 || locked || searching) return;
    resetSearch();
    const controller = new AbortController();
    active.current = controller;
    setSearching(true);
    try {
      const found = await api.lookupAcademicSource(projectId, term, revision, controller.signal);
      if (!controller.signal.aborted) setMatches({ ...found, query: term, revision });
    } catch (error) {
      if (controller.signal.aborted) return;
      if (error instanceof ApiError && error.status === 409) {
        await onConflict().catch(() => {});
        if (!controller.signal.aborted) setProblem(t("intake.staleAdd"));
      } else setProblem(t(error instanceof ApiError && error.status === 429 ? "workflow.searchThrottled" : "intake.lookupFailed"));
    } finally {
      if (!controller.signal.aborted) setSearching(false);
    }
  }

  async function add(source: AcademicCatalogCandidate, found: CatalogMatches) {
    const saved = savedSource(project, source);
    if (busy || savingRef.current || found.revision !== revision || (saved ? !canUpdate(saved, source) : atLimit)) return;
    savingRef.current = source.sourceId;
    setSaving(source.sourceId);
    setFailed(null);
    try {
      const updated = await commit(() => api.addAcademicCatalogSource(projectId, found.query, source.sourceId, revision, source.confirmationToken),
        cause => setFailed({ id: source.sourceId, revision, message: addProblem(cause) }));
      if (updated) {
        const confirmed = savedSource(updated, source);
        if (confirmed && !canUpdate(confirmed, source)) {
          setAdded(updated.code === "ACADEMIC_SOURCE_ALREADY_PRESENT" ? null : { id: source.sourceId, updated: Boolean(saved) });
        } else setFailed({ id: source.sourceId, revision, message: "intake.addUnconfirmed" });
      }
    } finally {
      savingRef.current = "";
      setSaving("");
    }
  }

  function changeMode(next: "catalog" | "pdf") {
    if (mode === next) return;
    resetSearch();
    setMode(next);
  }
  return (
    <section className={styles.workflowArtifact} aria-label={t("intake.heading")}>
      <h5 className={styles.workflowSubheading}>{t("intake.heading")}</h5>
      {revising ? <p>{t("intake.rebuildHint")}</p> : <p>{t("intake.addHint")}</p>}
      <div className={styles.barActions}>
        <button type="button" className={styles.secondaryButton} disabled={locked} aria-pressed={mode === "catalog"}
          onClick={() => changeMode("catalog")}>{t("intake.catalogTab")}</button>
        <button type="button" className={styles.secondaryButton} disabled={locked} aria-pressed={mode === "pdf"}
          onClick={() => changeMode("pdf")}>{t("intake.pdfTab")}</button>
        {revising ? <button type="button" id="academic-reopen-sources" className={styles.secondaryButton} disabled={locked}
          onClick={() => void commit(() => api.reviewAcademicSources(projectId, revision))}>{t("intake.reopen")}</button> : null}
      </div>
      {mode === "catalog" ? <>
        <form onSubmit={event => { event.preventDefault(); void search(); }} className={styles.workflowControls}>
          <label className={styles.field}><span className={styles.labelText}>{t("intake.query")}</span>
            <input className={styles.control} type="text" value={query} maxLength={500} disabled={locked}
              onChange={event => { resetSearch(); setQuery(event.target.value); }} />
          </label>
          <button type="submit" className={styles.secondaryButton} disabled={locked || searching || query.trim().length < 2}>
            {t(searching ? "workflow.working" : "intake.find")}
          </button>
        </form>
        {problem ? <p role="alert">{problem}</p> : null}
        {matches?.partial ? <p role="status">{t("workflow.partialDiscovery")}</p> : null}
        {matches && !matches.candidates.length ? <p role="status">{t("intake.noMatch")}</p> : null}
        {matches?.candidates.map(source => {
          const saved = savedSource(project, source);
          const upgrade = canUpdate(saved, source);
          const complete = Boolean(saved) && !upgrade;
          const error = failed?.id === source.sourceId &&
            (failed.message !== "intake.limitForAdd" || failed.revision === revision) ? failed.message : null;
          const full = !saved && (atLimit || error === "intake.limitForAdd");
          const needsLookup = matches.revision !== revision || error === "intake.findAgainHint" || error === "intake.staleAdd";
          const pending = saving === source.sourceId;
          let action: AcademicStringKey = upgrade ? "intake.updateSource" : "intake.addCatalog";
          if (complete) {
            action = added?.id === source.sourceId ? (added.updated ? "intake.updated" : "intake.added") : "intake.alreadyAdded";
          } else if (pending) action = "intake.adding";
          else if (needsLookup && !full) action = "intake.findAgain";
          return <article key={source.sourceId} className={styles.workflowArtifact} aria-label={source.title}>
            <h6 dir="auto">{source.title}</h6>
            {source.authors.length || source.publicationYear ? <p>{[source.authors.join(", "), source.publicationYear].filter(Boolean).join(" · ")}</p> : null}
            {source.doi || source.isbn ? <p>{[source.doi && `DOI ${source.doi}`, source.isbn && `ISBN ${source.isbn}`].filter(Boolean).join(" · ")}</p> : null}
            <p>{t(source.accessLevel.toLowerCase() === "abstract" ? "workflow.abstractAvailable" : "access.metadata")}</p>
            <button type="button" disabled={locked || complete || full} className={styles.secondaryButton}
              onClick={() => needsLookup ? void search() : void add(source, matches)}>{t(action)}</button>
            {saved && complete ? <>
              <p role="status">{t(revising ? "intake.reopenForEvidence" : isSelectable(saved) ? "intake.chooseForEvidence" :
                saved.isRetracted || saved.needsEditorialReview || saved.abstract || saved.reviewedPdf ? "intake.seeScreening" : "intake.referenceOnly")}</p>
              <a className={styles.textLink} href={revising ? "#academic-reopen-sources" : `#academic-source-${encodeURIComponent(saved.sourceId)}`}>
                {t(revising ? "intake.manageSources" : "intake.reviewThisSource")}
              </a>
            </> : full ? <>
              <p role="status">{t("intake.limitForAdd")}</p>
              <a className={styles.textLink} href={revising ? "#academic-reopen-sources" : "#academic-review-sources"}>{t("intake.manageSources")}</a>
            </> : error ? <p className={styles.workflowError} role="alert">{t(error)}</p>
              : needsLookup ? <p>{t("intake.staleAdd")}</p> : upgrade ? <p>{t(source.isRetracted || source.needsEditorialReview ? "intake.updateWarning" :
                addsPublisherByline(saved, source) ? "intake.updateByline" : "intake.updateHint")}</p> : null}
          </article>;
        })}
      </> : null}
      {mode === "pdf" ? <AcademicPdfSourceForm key={revision} projectId={projectId} revision={revision} busy={locked}
        commit={commit} onConflict={onConflict} t={t} /> : null}
    </section>
  );
}
