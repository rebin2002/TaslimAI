"use client";

import { useState } from "react";
import Link from "next/link";
import type { AcademicProjectDto, AcademicWorkflowSource } from "@/lib/api";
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

function SourceDetails({ source, t }: { source: AcademicWorkflowSource; t: AcademicTranslate }) {
  const url = sourceUrl(source.url);
  return (
    <>
      <p className={styles.workflowSubtle}>
        {source.userProvided ? `${t("intake.fromStudent")} · ` : ""}{sourceLabel(source, t)} · {source.reviewedPdf ? t("intake.pdfPage", { page: String(source.reviewedPdf.pageNumber) }) : source.abstract ? t("workflow.abstractAvailable") : t("access.metadata")}
        {source.authors?.length ? ` · ${source.authors.join(", ")}` : null}
        {source.year ? ` · ${source.year}` : null}
        {source.doi ? ` · DOI ${source.doi}` : null}
        {source.isbn ? ` · ISBN ${source.isbn}` : null}
      </p>
      {url ? <a href={url} target="_blank" rel="noopener noreferrer" className={styles.textLink}>{t("workflow.openSource")}</a> : null}
      {source.reviewedPdf ? <details><summary>{t("intake.readPdf")}</summary>
        <p>{source.reviewedPdf.fileName} · {t("intake.pdfPage", { page: String(source.reviewedPdf.pageNumber) })}</p>
        <blockquote dir="auto">{source.reviewedPdf.passage}</blockquote>
      </details> : null}
      {source.abstract ? <details><summary>{t("workflow.readAbstract")}</summary><p>{source.abstract}</p></details> : null}
      {source.accessNote ? <p className={styles.workflowSubtle}>{source.accessNote}</p> : null}
      {source.screeningReason ? <p className={styles.workflowSubtle}>{source.screeningReason}</p> : null}
    </>
  );
}

export function AcademicWorkflowReview({ project, busy, onApprove, onRemove, t }: {
  project: AcademicProjectDto;
  busy: boolean;
  onApprove: (includedSourceIds?: string[]) => Promise<void>;
  onRemove: (sourceId: string) => Promise<void>;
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
        <h5 className={styles.workflowSubheading}>{t(title)}</h5>
        {kind === "Plan" ? <p>{t("workflow.reviewPrompt")}</p> : null}
        {reviewingSources ? (
          <fieldset id="academic-review-sources" tabIndex={-1} disabled={busy}>
            <legend>{t("workflow.reviewSources")}</legend>
            <p>{t("workflow.sourceSelectionHint")}</p>
            {atSourceLimit ? <p role="status">{t("intake.full")}</p> : null}
            {sources.length ? sources.map(source => (
              <div key={source.sourceId} className={styles.workflowArtifact}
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
                <SourceDetails source={source} t={t} />
                {atSourceLimit ? <div><button type="button" className={styles.secondaryButton}
                  aria-label={t("intake.removeNamed", { title: source.title })} onClick={() => void onRemove(source.sourceId)}>
                  {t("intake.remove")}
                </button></div> : null}
              </div>
            )) : <p>{t("workflow.noRecords")}</p>}
            {sources.length > 0 && !sources.some(isSelectable) ? <p role="status">{t("workflow.noEligible")}</p> : null}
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

export function AcademicWorkflowOutputs({ project, t }: { project: AcademicProjectDto; t: AcademicTranslate }) {
  const sources = project.sources ?? [];
  const sourceTitles = new Map(sources.map(source => [source.sourceId, source.title]));
  const evidence = project.evidence ?? [];
  const themes = project.themes ?? [];
  const chapters = project.chapters ?? [];
  const verified = project.verification;
  const failedStage = project.stages.find(stage => stage.state === "Failed");
  return (
    <>
      {project.assessment ? <AcademicAssessment assessment={project.assessment} t={t} /> : null}
      {failedStage ? <p className={styles.workflowError} role="alert">{t("workflow.stepFailed")}{failedStage.lastErrorDetail ? ` ${failedStage.lastErrorDetail}` : ""}</p> : null}
      {project.discoveryPartial ? <p className={styles.workflowNotice} role="status">{t("workflow.partialDiscovery")}</p> : null}
      {sources.length > 0 && project.pendingApproval?.kind !== "SourceLibrary" ? (
        <details><summary>{t("workflow.sourceRecords")}</summary><ul>
          {sources.map(source => <li key={source.sourceId}><strong>{source.title}</strong><SourceDetails source={source} t={t} /></li>)}
        </ul></details>
      ) : null}
      {evidence.length || themes.length ? (
        <section className={styles.workflowArtifact}>
          <h5 className={styles.workflowSubheading}>{t("workflow.evidenceTitle")}</h5>
          {evidence.map(item => (
            <div key={item.evidenceId}><strong>{sourceTitles.get(item.sourceId)}</strong><p>{item.content}</p></div>
          ))}
          {themes.map(theme => {
            const gaps = [...new Set(theme.researchGaps?.map(gap => gap.trim()))].filter(gap => gap && gap !== theme.statement.trim());
            return <div key={theme.themeId}><p>{theme.statement}</p>
              {gaps.length ? <ul>{gaps.map(gap => <li key={gap}>{gap}</li>)}</ul> : null}
            </div>;
          })}
        </section>
      ) : null}
      {chapters.length > 0 ? (
        <article className={styles.workflowArtifact}>
          <h5 className={styles.workflowSubheading}>{t("workflow.reportTitle")}</h5>
          {chapters.map(chapter => (
            <section key={chapter.chapterId}><h6>{chapter.heading}</h6>
              {chapter.blocks.map((block, i) => <div key={i}><p>{block.text}</p>
                {block.citationSourceIds.length ? <ul aria-label={t("workflow.citations")}>
                  {block.citationSourceIds.map(id => <li key={id}>{sourceTitles.get(id) ?? t("workflow.unresolvedCitation")}</li>)}
                </ul> : null}
              </div>)}
            </section>
          ))}
        </article>
      ) : null}
      {verified && (verified.reportPassed != null || verified.findings?.length > 0) ? <div>
        <strong>{t(verified.reportPassed ? "workflow.checksPassed" : "workflow.checksIncomplete")}</strong>
        {verified.findings?.length ? <ul>{verified.findings.map((finding, i) => <li key={i}>{finding.detail}</li>)}</ul> : null}
      </div> : null}
      {project.project.state === "Completed" && project.reportJobId ? (
        <Link className={styles.primaryButton} href={`${academicExportRoute}?job=${encodeURIComponent(project.reportJobId)}`}>
          {t("workflow.exportReport")}
        </Link>
      ) : null}
    </>
  );
}
