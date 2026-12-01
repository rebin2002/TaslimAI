"use client";

import { useState } from "react";
import Link from "next/link";
import type { AcademicProjectDto, AcademicWorkflowSource } from "@/lib/api";
import { workflowCopy, type AcademicWorkflowSection } from "./academicWorkflowView";
import view from "./AcademicWorkflowView.module.css";
import { AcademicAssessment } from "./AcademicDeliverableFields";
import { academicExportRoute } from "./academicRoutes";
import { type AcademicStringKey, type AcademicTranslate } from "./academicStrings";
import styles from "./AcademicResearchStudio.module.css";

const approvals: Record<string, { title: AcademicStringKey; action: AcademicStringKey }> = {
  Plan: { title: "workflow.reviewTitle", action: "workflow.approveAction" },
  SourceLibrary: { title: "workflow.reviewSources", action: "workflow.approveSources" },
  Synthesis: { title: "workflow.reviewEvidence", action: "workflow.approveEvidence" },
  ChapterDraft: { title: "workflow.reviewDraft", action: "workflow.approveDraft" },
  FinalVerification: { title: "workflow.reviewFinal", action: "workflow.approveFinal" },
};

function sourceLabel(source: AcademicWorkflowSource, t: AcademicTranslate) {
  const kind = source.sourceType.replace(/[^a-z]/gi, "").toLowerCase();
  if (kind === "book") return t("sourceType.book");
  if (kind === "bookchapter") return t("sourceType.book_chapter");
  if (kind === "journalarticle" || kind === "article") return t("sourceType.journal_article");
  return t("sourceType.other");
}

export function isSelectable(source: AcademicWorkflowSource) {
  return source.screening === "Included" && !source.isRetracted && !source.needsEditorialReview && Boolean(source.abstract?.trim() || source.reviewedPdf?.passage.trim());
}

function sourceUrl(value: string | null) {
  if (!value) return null;
  try {
    const url = new URL(value);
    return (url.protocol === "https:" || url.protocol === "http:") && !url.username && !url.password ? url.href : null;
  } catch {
    return null;
  }
}

function SourceDetails({ source, t, language }: { source: AcademicWorkflowSource; t: AcademicTranslate; language: string }) {
  const url = sourceUrl(source.url);
  return (
    <>
      <p className={view.recordMeta}>
        {source.userProvided ? `${t("intake.fromStudent")} · ` : ""}{sourceLabel(source, t)} · {source.reviewedPdf ? t("intake.pdfPage", { page: String(source.reviewedPdf.pageNumber) }) : source.abstract ? t("workflow.abstractAvailable") : t("access.metadata")}
        {source.authors?.length ? ` · ${source.authors.join(", ")}` : null}
        {source.year ? ` · ${source.year}` : null}
        {source.doi ? ` · DOI ${source.doi}` : null}
        {source.isbn ? ` · ISBN ${source.isbn}` : null}
      </p>
      <div className={view.meta}>
      {url ? <a href={url} target="_blank" rel="noopener noreferrer" className={styles.textLink}>{t("workflow.openSource")}</a> : null}
      {source.reviewedPdf ? <details><summary>{t("intake.readPdf")}</summary>
        <p>{source.reviewedPdf.fileName} · {t("intake.pdfPage", { page: String(source.reviewedPdf.pageNumber) })}</p>
        <blockquote dir="auto">{source.reviewedPdf.passage}</blockquote>
      </details> : null}
      {source.abstract ? <details><summary>{t("workflow.readAbstract")}</summary><p>{source.abstract}</p></details> : null}
      {(source.accessNote || source.screeningReason) && <details>
        <summary>{workflowCopy(language).recordNotes}</summary>
        {source.accessNote && <p>{source.accessNote}</p>}
        {source.screeningReason && <p>{source.screeningReason}</p>}
      </details>}
      </div>
    </>
  );
}

export function AcademicWorkflowReview({ project, busy, onApprove, onRemove, language = "en", t }: {
  project: AcademicProjectDto;
  busy: boolean;
  onApprove: (includedSourceIds?: string[]) => Promise<void>;
  onRemove: (sourceId: string) => Promise<void>;
  language?: string;
  t: AcademicTranslate;
}) {
  const revision = project.project.revision;
  const [selection, setSelection] = useState<{ revision: number; ids: string[] }>({ revision, ids: [] });
  const kind = project.pendingApproval?.kind;
  if (!kind || !Object.hasOwn(approvals, kind)) return null;
  const { title, action } = approvals[kind];
  const reviewingSources = kind === "SourceLibrary";
  const sources = [...(project.sources ?? [])].sort((a, b) => Number(Boolean(b.userProvided)) - Number(Boolean(a.userProvided)));
  const atSourceLimit = project.canEditSources && project.maxDiscoverySources !== undefined && sources.length >= project.maxDiscoverySources;
  const selectedEligible = sources.filter(source => isSelectable(source) && selection.ids.includes(source.sourceId)).map(source => source.sourceId);
  if (selection.revision !== revision) setSelection({ revision, ids: selectedEligible });
  const planSearch = kind === "Plan" && project.connectedStages.includes("Discover");
  return (
    <div className={styles.workflowApproval}>
      <div>
        {!reviewingSources && <h4 className={styles.workflowSubheading}>{t(title)}</h4>}
        {kind === "Plan" ? <p>{t("workflow.reviewPrompt")}</p> : null}
        {reviewingSources ? (
          <fieldset className={view.library} id="academic-review-sources" tabIndex={-1} disabled={busy}>
            <legend>{t("workflow.reviewSources")}</legend>
            <p>{t("workflow.sourceSelectionHint")}</p>
            {atSourceLimit ? <p role="status">{t("intake.full")}</p> : null}
            <p className={view.count} aria-live="polite">{workflowCopy(language).selected} · {selectedEligible.length} / {sources.length}</p>
            <div className={view.recordList}>
            {sources.length ? sources.map(source => (
              <div key={source.sourceId} className={view.record}
                id={isSelectable(source) ? undefined : `academic-source-${source.sourceId}`} tabIndex={isSelectable(source) ? undefined : -1}>
                <label>
                  <input id={isSelectable(source) ? `academic-source-${source.sourceId}` : undefined}
                    type="checkbox" checked={selectedEligible.includes(source.sourceId)}
                    disabled={!isSelectable(source)}
                    onChange={event => {
                      const checked = event.currentTarget.checked;
                      setSelection(previous => ({ revision, ids: checked
                        ? [...previous.ids, source.sourceId] : previous.ids.filter(id => id !== source.sourceId) }));
                    }} />
                  {" "}{source.title}
                </label>
                <SourceDetails source={source} language={language} t={t} />
                {atSourceLimit ? <div><button type="button" className={styles.secondaryButton}
                  aria-label={t("intake.removeNamed", { title: source.title })} onClick={() => void onRemove(source.sourceId)}>
                  {t("intake.remove")}
                </button></div> : null}
              </div>
            )) : <p>{t("workflow.noRecords")}</p>}
            {sources.length > 0 && !sources.some(isSelectable) ? <p role="status">{t("workflow.noEligible")}</p> : null}
            </div>
          </fieldset>
        ) : null}
      </div>
      <button type="button" className={styles.primaryButton}
        onClick={() => void onApprove(reviewingSources ? selectedEligible : undefined)}
        disabled={busy || (kind === "Plan" && !project.plan) || (reviewingSources && !selectedEligible.length)
          || (kind === "FinalVerification" && project.verification?.reportPassed !== true)}>
        {busy ? t("workflow.working") : t(planSearch ? "workflow.approveAndSearch" : action)}
      </button>
    </div>
  );
}

export function AcademicWorkflowOutputs({ project, section, t, language = "en" }: {
  project: AcademicProjectDto; section?: AcademicWorkflowSection; t: AcademicTranslate; language?: string;
}) {
  const copy = workflowCopy(language);
  const sources = project.sources ?? [];
  const sourceTitles = new Map(sources.map(source => [source.sourceId, source.title]));
  const extra = project.manuscriptSources ?? [];
  const evidence = project.evidence ?? [];
  const themes = project.themes ?? [];
  const chapters = project.chapters ?? [];
  const verified = project.verification;
  const failedStage = project.stages.find(stage => stage.state === "Failed");
  const showSources = !section || section === "sources";
  const showEvidence = !section || section === "evidence";
  const showPacket = !section || section === "chapters" || section === "export";
  return (
    <>
      {failedStage ? <p className={styles.workflowError} role="alert">{t("workflow.stepFailed")}{failedStage.lastErrorDetail ? ` ${failedStage.lastErrorDetail}` : ""}</p> : null}
      {showSources && project.discoveryPartial ? <p className={styles.workflowNotice} role="status">{t("workflow.partialDiscovery")}</p> : null}
      {showSources && sources.length > 0 && project.pendingApproval?.kind !== "SourceLibrary" ? (
        <section className={view.content} aria-label={t("workflow.sourceRecords")}>
          <h4 className={styles.workflowSubheading}>{t("workflow.sourceRecords")} · {sources.length}</h4>
          <div className={view.recordList}>{sources.map(source => <div key={source.sourceId} className={view.record}>
            <h5 className={view.recordTitle}>{source.title}</h5><SourceDetails source={source} language={language} t={t} />
          </div>)}</div>
        </section>
      ) : null}
      {project.assessment && (showEvidence || showPacket) ? <AcademicAssessment assessment={project.assessment} t={t} heading="h4" /> : null}
      {showEvidence && (evidence.length || themes.length || extra.length) ? (
        <section className={view.content}>
          <h4 className={styles.workflowSubheading}>{t("workflow.evidenceTitle")} · {evidence.length + extra.length}</h4>
          {evidence.map(item => (
            <div key={item.evidenceId} className={view.record}><h5 className={view.recordTitle}>{sourceTitles.get(item.sourceId)}</h5><p dir="auto" className={view.excerpt}>{item.content}</p></div>
          ))}
          {extra.map(source => <div key={source.evidenceId} className={view.record}><h5 className={view.recordTitle}>{source.title}</h5>
            <p dir="auto" className={view.excerpt}>{source.passage}</p><small>{source.locator ?? t("workflow.abstractAvailable")}</small></div>)}
          {themes.length > 0 && <details className={view.disclosure}>
            <summary>{copy.comparisons} · {themes.length}</summary><div className={view.inner}>
            {themes.map(theme => {
              const gaps = [...new Set(theme.researchGaps?.map(gap => gap.trim()))].filter(gap => gap && gap !== theme.statement.trim());
              return <div key={theme.themeId}><p>{theme.statement}</p>
                {gaps.length ? <ul>{gaps.map(gap => <li key={gap}>{gap}</li>)}</ul> : null}
              </div>;
            })}
            </div>
          </details>}
        </section>
      ) : null}
      {showPacket && chapters.length > 0 ? (
        <article className={view.content}>
          <h4 className={styles.workflowSubheading}>{(project.deliverable ?? project.plan?.deliverable) === "ResearchProposal" ? t("report.proposal") : copy.report}</h4>
          {chapters.map(chapter => (
            <details key={chapter.chapterId} className={view.chapter}><summary>{chapter.heading}</summary>
              <div className={view.inner}>{chapter.blocks.map((block, i) => <div key={i}><p dir="auto">{block.text}</p>
                {block.citationSourceIds.length ? <ul aria-label={t("workflow.citations")}>
                  {block.citationSourceIds.map(id => <li key={id}>{sourceTitles.get(id) ?? t("workflow.unresolvedCitation")}</li>)}
                </ul> : null}
              </div>)}</div>
            </details>
          ))}
        </article>
      ) : null}
      {showPacket && verified && (verified.reportPassed != null || verified.findings?.length > 0) ? <div className={view.content}>
        <strong>{t(verified.reportPassed ? "workflow.checksPassed" : "workflow.checksIncomplete")}</strong>
        {verified.findings?.length ? <details className={view.disclosure}>
          <summary>{copy.checks} · {verified.findings.length}</summary>
          <div className={view.inner}><ul>{verified.findings.map((finding, i) => <li key={i}>{finding.detail}</li>)}</ul></div>
        </details> : null}
      </div> : null}
      {showPacket && project.project.state === "Completed" && project.reportJobId ? (
        <div><Link className={styles.primaryButton} href={`${academicExportRoute}?job=${encodeURIComponent(project.reportJobId)}`}>
          {t("workflow.exportReport")}
        </Link></div>
      ) : null}
    </>
  );
}
