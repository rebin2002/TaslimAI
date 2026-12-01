"use client";

import { useState } from "react";
import type { AcademicDeliverable, AcademicDeliverableSettings, AcademicProjectDto, AcademicReportAssessment } from "@/lib/api";
import { briefLimits } from "./academicBrief";
import { useFieldId } from "./AcademicPrimitives";
import type { AcademicTranslate } from "./academicStrings";
import styles from "./AcademicResearchStudio.module.css";

export function deliverableLabel(deliverable: AcademicDeliverable, t: AcademicTranslate) {
  if (deliverable === "Dissertation") return t("report.dissertation");
  return t(deliverable === "ResearchProposal" ? "report.proposal" : "report.review");
}

export function AcademicDeliverableFields({ values, onChange, t, revision = false }: {
  values: AcademicDeliverableSettings;
  onChange: (patch: Partial<AcademicDeliverableSettings>) => void;
  t: AcademicTranslate;
  revision?: boolean;
}) {
  const id = useFieldId("deliverable");
  const dissertation = values.deliverable === "Dissertation";
  const proposal = values.deliverable === "ResearchProposal";
  return <>
    <div className={styles.field}>
      <label htmlFor={id} className={styles.labelText}>{t(revision ? "report.revisionDeliverable" : "report.deliverable")}</label>
      <select id={id} value={values.deliverable} className={styles.control} aria-describedby={`${id}-hint`}
        onChange={event => onChange({ deliverable: event.target.value as AcademicDeliverable })}>
        <option value="Dissertation">{t("report.dissertation")}</option>
        <option value="EvidenceReview">{t("report.review")}</option>
        <option value="ResearchProposal">{t("report.proposal")}</option>
      </select>
      <p id={`${id}-hint`} className={styles.fieldHint}>{t(dissertation ? "report.dissertationHint" : proposal ? "report.proposalHint" : "report.reviewHint")}</p>
    </div>
    {dissertation || proposal ? <details className={styles.workflowArtifact} open={proposal || undefined}>
      <summary>{t("report.studyDesign")}</summary>
      <div className={styles.field}>
        <label htmlFor={`${id}-researchRationale`} className={styles.labelText}>{t("report.rationale")}</label>
        <span id={`${id}-researchRationale-hint`} className={styles.fieldHint}>{t("report.rationaleHint")}</span>
        <textarea id={`${id}-researchRationale`} aria-describedby={`${id}-researchRationale-hint`} className={styles.control} maxLength={briefLimits.proposalText.max}
          rows={3} dir="auto" value={values.researchRationale} onChange={event => onChange({ researchRationale: event.target.value })} />
      </div>
      <div className={styles.field}>
        <label htmlFor={`${id}-plannedMethods`} className={styles.labelText}>{t("report.methods")}</label>
        <span id={`${id}-plannedMethods-hint`} className={styles.fieldHint}>{t("report.methodsHint")}</span>
        <textarea id={`${id}-plannedMethods`} aria-describedby={`${id}-plannedMethods-hint`} className={styles.control} maxLength={briefLimits.proposalText.max}
          rows={3} dir="auto" value={values.plannedMethods} onChange={event => onChange({ plannedMethods: event.target.value })} />
      </div>
    </details> : null}
  </>;
}

export function AcademicRevisionForm({ project, disabled, onStart, t }: {
  project: AcademicProjectDto;
  disabled: boolean;
  onStart: (settings: AcademicDeliverableSettings) => void;
  t: AcademicTranslate;
}) {
  const [settings, setSettings] = useState<AcademicDeliverableSettings>(() => ({
    deliverable: project.deliverable ?? project.plan?.deliverable ?? "EvidenceReview",
    plannedMethods: project.plannedMethods ?? project.plan?.plannedMethods ?? "",
    researchRationale: project.researchRationale ?? project.plan?.researchRationale ?? "",
  }));
  return <fieldset disabled={disabled} className={styles.workflowArtifact}>
    <legend className={styles.legend}>{t("report.newVersion")}</legend>
    <p className={styles.workflowSubtle}>{t("intake.revisionHint")}</p>
    <AcademicDeliverableFields values={settings} onChange={patch => setSettings(previous => ({ ...previous, ...patch }))} t={t} revision />
    <button type="button" className={styles.secondaryButton} onClick={() => onStart(settings)}>{t("intake.startRevision")}</button>
  </fieldset>;
}

export function AcademicAssessment({ assessment, t, heading: Heading = "h5" }: { assessment: AcademicReportAssessment; t: AcademicTranslate; heading?: "h4" | "h5" }) {
  return <section className={styles.workflowArtifact} aria-label={t("report.basis")}>
    <Heading className={styles.workflowSubheading}>{assessment.kind === "PreliminaryEvidenceBrief"
      ? t("report.preliminary") : deliverableLabel(assessment.kind, t)}</Heading>
    <p>{t("report.access", { count: String(assessment.reviewedSourceCount), pdf: String(assessment.reviewedPdfSourceCount) })}</p>
    <p>{t(assessment.hasCrossSourceComparison ? "report.comparison" : "report.noComparison")}</p>
    {assessment.kind === "ResearchProposal" ? <p>{t("report.proposalBasis")}</p> : null}
    {assessment.isPreliminary ? <p>{t("report.preliminaryHint")}</p> : null}
  </section>;
}
