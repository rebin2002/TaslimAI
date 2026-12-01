"use client";

import { useEffect, useRef, useState, type FormEvent } from "react";
import { api, ApiError, type AcademicCatalogLookup, type AcademicProjectDto } from "@/lib/api";
import { AcademicPdfSourceForm } from "./AcademicPdfSourceForm";
import type { SourceChange } from "./AcademicProjectSourceIntake";
import { workflowCopy } from "./academicWorkflowView";
import type { AcademicTranslate } from "./academicStrings";
import styles from "./AcademicResearchStudio.module.css";
import view from "./AcademicWorkflowView.module.css";

const normalized = (value: string) => value.trim().replace(/\s+/gu, " ");

export function AcademicManuscriptSources({project, busy, commit, refresh, openChapters, language, t}: {
  project: AcademicProjectDto;
  busy: boolean;
  commit: SourceChange;
  refresh: () => Promise<void>;
  openChapters: () => void;
  language: string;
  t: AcademicTranslate;
}) {
  const copy = workflowCopy(language);
  const [mode, setMode] = useState<"catalog" | "pdf" | null>(null);
  const [query, setQuery] = useState("");
  const [matches, setMatches] = useState<(AcademicCatalogLookup & {query: string; revision: number}) | null>(null);
  const [passages, setPassages] = useState<Record<string, string>>({});
  const [problem, setProblem] = useState("");
  const [notice, setNotice] = useState("");
  const [loading, setLoading] = useState(false);
  const lookup = useRef<AbortController | null>(null);
  const {projectId, revision} = project.project;
  useEffect(() => () => lookup.current?.abort(), []);

  async function search(event: FormEvent) {
    event.preventDefault();
    const term = query.trim();
    if (busy || term.length < 2) return;
    lookup.current?.abort();
    const controller = new AbortController();
    lookup.current = controller;
    setLoading(true);
    setProblem("");
    setNotice("");
    setMatches(null);
    setPassages({});
    try {
      const found = await api.lookupAcademicSource(projectId, term, revision, controller.signal, true);
      if (!controller.signal.aborted) setMatches({...found, query: term, revision});
    } catch (cause) {
      if (!controller.signal.aborted) {
        if (cause instanceof ApiError && cause.status === 409) await refresh().catch(() => {});
        if (!controller.signal.aborted) setProblem(t(cause instanceof ApiError && cause.status === 429 ? "workflow.searchThrottled" : "intake.lookupFailed"));
      }
    } finally {
      if (!controller.signal.aborted) setLoading(false);
    }
  }

  const savePassage: SourceChange = async submit => {
    setProblem("");
    setNotice("");
    const saved = await commit(submit, cause => {
      setProblem(cause instanceof ApiError && cause.message ? cause.message : t("intake.addFailed"));
    });
    if (saved) {
      setNotice(copy.alreadySaved);
      setMatches(null);
      setPassages({});
    }
    return saved;
  };
  return <section className={view.content}>
    <header className={view.sectionIntro}><h4>{copy.manuscriptSources}</h4><p>{copy.manuscriptHint}</p></header>
    <div className={view.nav}>
      <button type="button" className={styles.secondaryButton} aria-expanded={mode === "catalog"} onClick={() => setMode("catalog")} disabled={busy}>{t("intake.catalogTab")}</button>
      <button type="button" className={styles.secondaryButton} aria-expanded={mode === "pdf"} onClick={() => setMode("pdf")} disabled={busy}>{t("intake.pdfTab")}</button>
    </div>
    {problem && <p className={styles.workflowError} role="alert">{problem}</p>}
    {notice && <div className={view.meta}><p className={view.hint} role="status">{notice}</p>
      <button type="button" className={styles.secondaryButton} onClick={openChapters}>{copy.chapters}</button></div>}
    {mode === "pdf" ? <AcademicPdfSourceForm key={projectId} projectId={projectId} revision={revision}
      busy={busy} commit={savePassage} onConflict={refresh} t={t} forManuscript /> : null}
    {mode === "catalog" ? <>
      <form onSubmit={search} className={styles.workflowControls}>
        <label className={styles.field}>{t("intake.query")}<input value={query} maxLength={500} className={styles.control}
          onChange={event => { setQuery(event.target.value); setMatches(null); }} disabled={busy || loading} /></label>
        <button className={styles.secondaryButton} disabled={busy || loading || query.trim().length < 2}>{t(loading ? "workflow.working" : "intake.find")}</button>
      </form>
      {matches?.partial && <p className={styles.workflowNotice}>{t("workflow.partialDiscovery")}</p>}
      {matches && !matches.candidates.length && <p>{t("intake.noMatch")}</p>}
      {matches?.candidates.map(source => {
        const abstract = normalized(source.abstractText ?? "");
        const passage = normalized(passages[source.sourceId] ?? "");
        const valid = passage.length > 0 && passage.length <= 400 && passage.split(" ").length <= 25 && abstract.includes(passage);
        const allowed = !source.isRetracted && !source.needsEditorialReview && !project.plan?.requireFullText && Boolean(abstract);
        return <article className={view.record} key={source.sourceId}>
          <h5 className={view.recordTitle}>{source.title}</h5><p className={view.recordMeta}>{[source.authors.join(", "), source.publicationYear, source.doi || source.isbn].filter(Boolean).join(" · ")}</p>
          {allowed ? <>
            <label className={view.passageField}>{t("workflow.readAbstract")}
              <textarea value={abstract} dir="auto" className={styles.control} readOnly rows={5}
                onSelect={event => {
                  const field = event.currentTarget;
                  if (field.selectionEnd > field.selectionStart) setPassages(old => ({...old, [source.sourceId]: field.value.slice(field.selectionStart, field.selectionEnd)}));
                }} /></label>
            <label className={view.passageField}>{t("intake.passage")}
              <textarea className={styles.control} value={passages[source.sourceId] ?? ""} maxLength={400} placeholder={copy.excerptHint}
                onChange={event => setPassages({...passages, [source.sourceId]: event.target.value})} /></label>
            <div><button type="button" className={styles.primaryButton} disabled={busy || !valid || revision !== matches.revision}
              onClick={() => void savePassage(() => api.addAcademicCatalogSource(projectId, matches.query, source.sourceId, matches.revision,
                source.confirmationToken, passage))}>{copy.savePassage}</button></div>
            {revision !== matches.revision && <p>{t("intake.staleAdd")}</p>}
          </> : <p>{t(source.isRetracted || source.needsEditorialReview ? "intake.seeScreening" : project.plan?.requireFullText ? "workflow.fullTextRequirement" : "intake.referenceOnly")}</p>}
        </article>;
      })}
    </> : null}
    {project.manuscriptSources?.map(source => <div className={view.record} key={source.evidenceId}>
      <h5 className={view.recordTitle}>{source.title}</h5><p dir="auto" className={view.excerpt}>{source.passage}</p><small>{source.locator || t("workflow.abstractAvailable")}</small>
    </div>)}
  </section>;
}
