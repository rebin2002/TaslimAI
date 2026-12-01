"use client";

import { useCallback, useEffect, useLayoutEffect, useRef, useState, type ReactNode } from "react";
import { ApiError, api, type AcademicDeliverableSettings, type AcademicProjectCreateInput, type AcademicProjectDto, type AcademicProjectSummary, type AcademicResearchPlan } from "@/lib/api";
import { AcademicRevisionForm, deliverableLabel } from "./AcademicDeliverableFields";
import { AcademicProjectSourceIntake, type SourceChange } from "./AcademicProjectSourceIntake";
import dynamic from "next/dynamic";
import { currentResearchSection, workflowCopy, type AcademicWorkflowSection } from "./academicWorkflowView";
export type { AcademicWorkflowSection } from "./academicWorkflowView";
import view from "./AcademicWorkflowView.module.css";
import { AcademicManuscriptSources } from "./AcademicManuscriptSources";
import { AcademicWritingReview } from "./AcademicWritingReview";
import { AcademicWorkflowReview, AcademicWorkflowOutputs } from "./AcademicWorkflowReview";
import type { AcademicBrief, Methodology } from "./academicBrief";
import type { AcademicSourceType, CitationStyleId } from "./academicSourceLibrary";
import { asKey, type AcademicLabelers, type AcademicTranslate } from "./academicStrings";
import styles from "./AcademicResearchStudio.module.css";

const AcademicManuscriptEditor = dynamic(() => import("./AcademicManuscriptEditor").then(module => module.AcademicManuscriptEditor));

const methodologyCode: Record<Methodology, string> = {
  systematic_review: "SystematicReview",
  narrative_review: "NarrativeReview",
  scoping_review: "ScopingReview",
  qualitative: "Qualitative",
  quantitative: "Quantitative",
  mixed_methods: "MixedMethods",
  case_study: "CaseStudy",
  comparative: "Comparative",
  doctrinal_legal: "DoctrinalLegal",
  secondary_desktop: "SecondaryDesktop",
};

const citationStyleCode: Record<CitationStyleId, string> = {
  apa7: "Apa7",
  harvard: "Harvard",
  chicago: "Chicago",
  ieee: "Ieee",
  vancouver: "Vancouver",
};

const stageLabelKeys: Record<string, string> = {
  Plan: "stage.plan.label",
  Discover: "stage.discovery.label",
  Screen: "stage.screen.label",
  Extract: "stage.extract.label",
  Synthesize: "stage.compare.label",
  DraftChapter: "stage.chapters.label",
  Verify: "stage.verify.label",
};
const ACADEMIC_PROJECT_PAGE_SIZE = 100;

function requestKey(): string {
  return globalThis.crypto?.randomUUID?.() ?? `academic-${Date.now().toString(36)}-${Math.random().toString(36).slice(2)}`;
}

function toSnakeCase(value: string): string {
  return value.replace(/[A-Z]/g, (letter) => `_${letter.toLowerCase()}`).replace(/^_/, "");
}

function safeAcademicError(cause: unknown, t: AcademicTranslate): string {
  if (cause instanceof ApiError && cause.status === 429) return t("workflow.searchThrottled");
  if (cause instanceof ApiError && cause.status === 503) return t("workflow.searchUnavailable");
  if (cause instanceof ApiError && cause.status === 501) return t("workflow.discoverNotConnected");
  if (cause instanceof ApiError && (cause.status === 403 || cause.status === 404)) return t("workflow.accessChanged");
  return t("workflow.actionFailure");
}

export function isCurrentAcademicWorkspaceOperation(
  operationWorkspaceId: string | null,
  operationGeneration: number,
  currentWorkspaceId: string | null,
  currentGeneration: number,
): boolean {
  return operationWorkspaceId === currentWorkspaceId && operationGeneration === currentGeneration;
}

export function isCurrentAcademicProjectIntent(
  operationWorkspaceId: string | null,
  operationWorkspaceGeneration: number,
  operationIntentGeneration: number,
  currentWorkspaceId: string | null,
  currentWorkspaceGeneration: number,
  currentIntentGeneration: number,
): boolean {
  return isCurrentAcademicWorkspaceOperation(
    operationWorkspaceId, operationWorkspaceGeneration, currentWorkspaceId, currentWorkspaceGeneration,
  ) && operationIntentGeneration === currentIntentGeneration;
}

export function isSelectedAcademicProject(
  projectId: string | null | undefined,
  selectedProjectId: string,
): boolean {
  return Boolean(projectId && projectId === selectedProjectId);
}

export function toCreateInput(brief: AcademicBrief, chapterHeadings: readonly string[], language: string, key: string): AcademicProjectCreateInput {
  const methods = brief.methodologies.map((method) => methodologyCode[method]);
  const localeCode = language.toLowerCase().split(/[-_]/)[0];
  return {
    requestKey: key,
    deliverable: brief.deliverable,
    researchRationale: brief.deliverable !== "EvidenceReview" ? brief.researchRationale.trim() || null : null,
    plannedMethods: brief.deliverable !== "EvidenceReview" ? brief.plannedMethods.trim() || null : null,
    researchQuestion: brief.researchQuestion.trim(),
    discipline: brief.discipline,
    level: brief.level === "doctoral" ? "Doctoral" : "Masters",
    method: methods[0] ?? "NarrativeReview",
    methodologies: methods,
    citationStyle: citationStyleCode[brief.citationStyle],
    language: localeCode === "ckb" ? "ku" : ["ar", "ku", "zh"].includes(localeCode) ? localeCode : "en",
    targetChapterHeadings: chapterHeadings.map((heading) => heading.trim()).filter(Boolean),
    workingTitle: brief.workingTitle.trim() || null,
    geographicScope: brief.geographicScope.trim() || null,
    populationOrContext: brief.populationOrContext.trim() || null,
    timePeriod: brief.timePeriod.trim() || null,
    subQuestions: brief.reviewQuestions.map((question) => question.trim()).filter(Boolean),
    keywords: brief.keywords.map((keyword) => keyword.trim()).filter(Boolean),
    universityWordLimit: brief.requirements.wordCount,
    minimumSources: brief.requirements.minimumSources,
    minimumPeerReviewed: brief.requirements.minimumPeerReviewed,
    allowedSourceTypes: brief.requirements.allowedSourceTypes,
    requireFullText: brief.requirements.requireFullText,
    programmeRequirements: brief.requirements.referencingGuideNotes.trim() || null,
  };
}

export function formatSavedProjectContext(discipline: string, level: string, revision: number, labels: AcademicLabelers, t: AcademicTranslate): string {
  return `${labels.discipline(discipline)} · ${level} · ${t("workflow.revision", { revision: String(revision) })}`;
}

export function formatPlanSourceTargets(plan: AcademicResearchPlan, t: AcademicTranslate): string | null {
  if (plan.minimumSources === null && plan.minimumPeerReviewed === null) return null;
  return t("workflow.sourceTargetsValue", {
    total: plan.minimumSources === null ? t("workflow.notSpecified") : String(plan.minimumSources),
    peer: plan.minimumPeerReviewed === null ? t("workflow.notSpecified") : String(plan.minimumPeerReviewed),
  });
}

export function formatPlanKeywords(plan: AcademicResearchPlan): string | null {
  return plan.keywords.length > 0 ? plan.keywords.join(", ") : null;
}

export type AcademicWorkflowPanelProps = {
  workspaceId: string | null;
  initialProjectId?: string;
  section?: AcademicWorkflowSection;
  onSectionChange?: (section: AcademicWorkflowSection) => void;
  onProjectChange?: (project: AcademicProjectDto | null) => void;
  onManuscriptDirtyChange?: (dirty: boolean) => void;
  canLeaveProject?: () => boolean;
  briefForm?: ReactNode;
  sectionFallback?: ReactNode;
  brief: AcademicBrief;
  chapterHeadings: readonly string[];
  language: string;
  canStart: boolean;
  t: AcademicTranslate;
  labels: AcademicLabelers;
};

export function AcademicWorkflowPanel({ workspaceId, initialProjectId, brief, chapterHeadings, language, canStart, t, labels,
  section: controlledSection, onSectionChange, onProjectChange, onManuscriptDirtyChange, canLeaveProject,
  briefForm, sectionFallback }: AcademicWorkflowPanelProps) {
  const [localSection, setLocalSection] = useState<AcademicWorkflowSection>("plan");
  const section = controlledSection ?? localSection;
  const sectionGenerationRef = useRef(0);
  useLayoutEffect(() => { sectionGenerationRef.current += 1; }, [section]);
  const copy = workflowCopy(language);
  const navigateRef = useRef(onSectionChange);
  useLayoutEffect(() => { navigateRef.current = onSectionChange; }, [onSectionChange]);
  const showSection = useCallback((next: AcademicWorkflowSection) => {
    setLocalSection(next);
    navigateRef.current?.(next);
  }, []);
  const [projects, setProjects] = useState<AcademicProjectSummary[]>([]);
  const [selectedId, setSelectedId] = useState("");
  const [project, setProject] = useState<AcademicProjectDto | null>(null);
  const [hasMoreProjects, setHasMoreProjects] = useState(false);
  const [nextProjectPage, setNextProjectPage] = useState(2);
  const [listing, setListing] = useState(true);
  const [busy, setBusy] = useState(false);
  const [writingBusy, setWritingBusy] = useState(false);
  const [sourceNotice, setSourceNotice] = useState<{ projectId: string; revision: number } | null>(null);
  const [error, setError] = useState("");
  const requestKeyRef = useRef<{ signature: string; key: string } | null>(null);
  const workspaceIdRef = useRef(workspaceId);
  const workspaceGenerationRef = useRef(0);
  const intentGenerationRef = useRef(0);
  const selectedIdRef = useRef(selectedId);
  const translateRef = useRef(t);

  useLayoutEffect(() => {
    translateRef.current = t;
  }, [t]);

  // The parent keys this panel by workspace, so UI state resets by remount. This
  // also fences any in-flight action if a caller reuses the instance across workspaces.
  useLayoutEffect(() => {
    const workspaceChanged = workspaceIdRef.current !== workspaceId;
    workspaceIdRef.current = workspaceId;
    workspaceGenerationRef.current += 1;
    intentGenerationRef.current += 1;
    requestKeyRef.current = null;
    if (workspaceChanged) {
      selectedIdRef.current = "";
      setSelectedId("");
      setProject(null);
      setProjects([]);
      setHasMoreProjects(false);
      setNextProjectPage(2);
      setListing(Boolean(workspaceId));
      setBusy(false);
      setError("");
    }
    return () => { intentGenerationRef.current += 1; };
  }, [workspaceId]);

  const remember = useCallback((next: AcademicProjectDto, openCurrentStep = false) => {
    if (openCurrentStep) showSection(currentResearchSection(next));
    selectedIdRef.current = next.project.projectId;
    setProject(next);
    setSelectedId(next.project.projectId);
    setProjects((current) => [next.project, ...current.filter((item) => item.projectId !== next.project.projectId)]
      .sort((left, right) => right.updatedAtUtc.localeCompare(left.updatedAtUtc)));
  }, [showSection]);

  useEffect(() => {
    let active = true;
    if (!workspaceId) return () => { active = false; };
    const initialSectionGeneration = sectionGenerationRef.current;
    const operationWorkspaceGeneration = workspaceGenerationRef.current;
    const operationIntentGeneration = intentGenerationRef.current;
    const isCurrentOperation = () => active && isCurrentAcademicProjectIntent(
      workspaceId, operationWorkspaceGeneration, operationIntentGeneration,
      workspaceIdRef.current, workspaceGenerationRef.current, intentGenerationRef.current,
    );

    void api.listAcademicProjects(workspaceId, 1, ACADEMIC_PROJECT_PAGE_SIZE).then(async (saved) => {
      if (!isCurrentOperation()) return;
      setProjects(saved);
      setHasMoreProjects(saved.length === ACADEMIC_PROJECT_PAGE_SIZE);
      setNextProjectPage(2);
      setListing(false);
      const target = initialProjectId ?? saved[0]?.projectId;
      if (!target) return;
      selectedIdRef.current = target;
      setSelectedId(target);
      setProject(null);
      const loaded = await api.getAcademicProject(target);
      if (!isCurrentOperation() || selectedIdRef.current !== target) return;
      if (loaded.project.projectId === target && loaded.project.workspaceId === workspaceId) {
        // Resume the saved stage only when the researcher hasn't already chosen another.
        remember(loaded, sectionGenerationRef.current === initialSectionGeneration);
      } else setError(translateRef.current("workflow.accessChanged"));
    }).catch(() => {
      if (isCurrentOperation()) {
        setListing(false);
        setError(translateRef.current("workflow.loadFailure"));
      }
    });
    return () => { active = false; };
  }, [workspaceId, initialProjectId, remember]);

  async function loadMoreProjects() {
    if (!workspaceId || !hasMoreProjects || listing || busy) return;
    const operationGeneration = workspaceGenerationRef.current;
    const operationPage = nextProjectPage;
    const isCurrentOperation = () => isCurrentAcademicWorkspaceOperation(
      workspaceId, operationGeneration, workspaceIdRef.current, workspaceGenerationRef.current,
    );
    setListing(true);
    setError("");
    try {
      const saved = await api.listAcademicProjects(workspaceId, operationPage, ACADEMIC_PROJECT_PAGE_SIZE);
      if (!isCurrentOperation()) return;
      setProjects((current) => {
        const byId = new Map(current.map((item) => [item.projectId, item]));
        for (const item of saved) byId.set(item.projectId, item);
        return [...byId.values()].sort((left, right) => right.updatedAtUtc.localeCompare(left.updatedAtUtc));
      });
      setHasMoreProjects(saved.length === ACADEMIC_PROJECT_PAGE_SIZE);
      setNextProjectPage(operationPage + 1);
    } catch {
      if (isCurrentOperation()) setError(t("workflow.loadFailure"));
    } finally {
      if (isCurrentOperation()) setListing(false);
    }
  }

  async function createAndRun(original?: AcademicProjectDto, settings?: AcademicDeliverableSettings) {
    if (!workspaceId || busy || listing || writingBusy) return;
    if (original ? !original.canStartRevision || original.project.projectId !== selectedIdRef.current : !canStart) return;
    const operationWorkspaceGeneration = workspaceGenerationRef.current;
    const operationIntentGeneration = ++intentGenerationRef.current;
    if (!original) {
      selectedIdRef.current = "";
      setSelectedId("");
      setProject(null);
    }
    const isCurrentOperation = () => isCurrentAcademicProjectIntent(
      workspaceId, operationWorkspaceGeneration, operationIntentGeneration,
      workspaceIdRef.current, workspaceGenerationRef.current, intentGenerationRef.current,
    );
    const signature = original
      ? JSON.stringify(["revision", original.project.projectId, original.project.revision, settings])
      : JSON.stringify(toCreateInput(brief, chapterHeadings, language, ""));
    if (!requestKeyRef.current || requestKeyRef.current.signature !== signature) {
      requestKeyRef.current = { signature, key: requestKey() };
    }
    const operationRequestKey = requestKeyRef.current.key;
    setBusy(true);
    setError("");
    try {
      const created = original
        ? await api.startAcademicRevision(original.project.projectId, original.project.revision, operationRequestKey, settings)
        : await api.createAcademicProject(workspaceId, toCreateInput(brief, chapterHeadings, language, operationRequestKey));
      // The server accepted this logical Create. A later click is a new project,
      // while failures before this response keep the key available for a retry.
      if (requestKeyRef.current?.key === operationRequestKey) requestKeyRef.current = null;
      if (!isCurrentOperation()) return;
      if (created.project.workspaceId !== workspaceId || created.project.projectId === original?.project.projectId) {
        setError(t("workflow.accessChanged"));
        return;
      }
      remember(created, true);
      const prepared = await api.runAcademicProject(created.project.projectId);
      if (isCurrentOperation() && prepared.project.projectId === created.project.projectId
        && prepared.project.workspaceId === workspaceId) remember(prepared, true);
    } catch (cause) {
      if (!isCurrentOperation()) return;
      if (original && cause instanceof ApiError && cause.status === 409 && selectedIdRef.current === original.project.projectId) {
        await refreshAfterConflict(original.project.projectId, workspaceId, isCurrentOperation);
        return;
      }
      setError(safeAcademicError(cause, t));
      if (!original && requestKeyRef.current?.key === operationRequestKey) {
        try {
          const rows = await api.listAcademicProjects(workspaceId);
          if (!isCurrentOperation()) return;
          setProjects(rows);
          const match = rows.find((row) => row.requestKey === operationRequestKey);
          if (match) {
            const recovered = await api.getAcademicProject(match.projectId);
            if (isCurrentOperation() && recovered.project.projectId === match.projectId
              && recovered.project.workspaceId === workspaceId) {
              if (requestKeyRef.current?.key === operationRequestKey) requestKeyRef.current = null;
              remember(recovered, true);
            }
          }
        } catch { /* Keep the primary action error; the next load can recover from server state. */ }
      }
    } finally {
      if (isCurrentOperation()) setBusy(false);
    }
  }

  async function loadSelected(writingRefresh?: "saved" | "stale") {
    const targetProjectId = selectedIdRef.current;
    if (!targetProjectId || busy) return;
    const operationWorkspaceId = workspaceId;
    const operationWorkspaceGeneration = workspaceGenerationRef.current;
    const operationIntentGeneration = ++intentGenerationRef.current;
    const isCurrentOperation = () => isCurrentAcademicProjectIntent(
      operationWorkspaceId, operationWorkspaceGeneration, operationIntentGeneration,
      workspaceIdRef.current, workspaceGenerationRef.current, intentGenerationRef.current,
    ) && selectedIdRef.current === targetProjectId;
    setBusy(true);
    setError("");
    try {
      const loaded = await api.getAcademicProject(targetProjectId);
      if (!isCurrentOperation()) return;
      if (loaded.project.projectId === targetProjectId && loaded.project.workspaceId === operationWorkspaceId) remember(loaded, !writingRefresh);
      else {
        setProject(null);
        setWritingBusy(false);
        setError(t("workflow.accessChanged"));
      }
    } catch (cause) {
      if (!isCurrentOperation()) return;
      if (writingRefresh) {
        setProject(null);
        setWritingBusy(false);
        setError(t(writingRefresh === "saved" ? "writing.reopenSaved" : "workflow.loadFailure"));
        throw cause;
      }
      setError(safeAcademicError(cause, t));
    } finally {
      if (isCurrentOperation()) setBusy(false);
    }
  }

  async function refreshAfterConflict(
    targetProjectId: string,
    operationWorkspaceId: string,
    isCurrentOperation: () => boolean,
    keepSourceCard = false,
  ) {
    if (!isCurrentOperation()) return;
    if (!keepSourceCard) {
      setProject(null);
      setError(t("workflow.conflictReloading"));
    }
    try {
      const latest = await api.getAcademicProject(targetProjectId);
      if (!isCurrentOperation()) return;
      if (latest.project.projectId !== targetProjectId || latest.project.workspaceId !== operationWorkspaceId) {
        setProject(null);
        setError(t("workflow.accessChanged"));
        return;
      }
      const canContinueReview = latest.canEditSources || (latest.project.state === "Completed" && Boolean(latest.reportJobId));
      remember(latest, !keepSourceCard || !canContinueReview);
      if (!keepSourceCard || !canContinueReview) setError(t("workflow.conflictReloaded"));
    } catch {
      if (isCurrentOperation()) {
        setProject(null);
        setError(t("workflow.conflictReloadFailed"));
      }
    }
  }

  const changeSources: SourceChange = async (submit, onFailure) => {
    const target = project?.project.projectId;
    if (!workspaceId || !target || busy || selectedIdRef.current !== target) return;
    const generation = ++intentGenerationRef.current;
    const workspaceGeneration = workspaceGenerationRef.current;
    const current = () => isCurrentAcademicProjectIntent(workspaceId, workspaceGeneration, generation,
      workspaceIdRef.current, workspaceGenerationRef.current, intentGenerationRef.current) && selectedIdRef.current === target;
    setBusy(true);
    setError("");
    try {
      const next = await submit();
      if (!current()) return;
      if (next.project.projectId === target && next.project.workspaceId === workspaceId) {
        remember(next);
        if (!onFailure) setSourceNotice({ projectId: target, revision: next.project.revision });
        return next;
      }
      setError(t("workflow.accessChanged"));
    } catch (cause) {
      if (!current()) return;
      if (onFailure) {
        onFailure(cause);
        if (cause instanceof ApiError && cause.status === 409 &&
          (cause.code === "ACADEMIC_SOURCE_REVIEW_CONFLICT" || cause.code === "ACADEMIC_SOURCE_REVIEW_UNAVAILABLE" || cause.code === "ACADEMIC_SOURCE_LIMIT")) {
          await refreshAfterConflict(target, workspaceId, current, true);
        }
      } else if (cause instanceof ApiError && cause.status === 409) await refreshAfterConflict(target, workspaceId, current);
      else setError(cause instanceof ApiError && (cause.status === 400 || cause.status === 422)
        ? t("intake.addFailed") : safeAcademicError(cause, t));
    } finally {
      if (current()) setBusy(false);
    }
  };

  async function resume() {
    const targetProjectId = project?.project.projectId;
    if (!workspaceId || !project || !targetProjectId || busy || project.pendingApproval || project.activeAttemptId
      || !isSelectedAcademicProject(targetProjectId, selectedId) || selectedIdRef.current !== targetProjectId) return;
    const operationWorkspaceId = workspaceId;
    const operationWorkspaceGeneration = workspaceGenerationRef.current;
    const operationIntentGeneration = ++intentGenerationRef.current;
    const isCurrentOperation = () => isCurrentAcademicProjectIntent(
      operationWorkspaceId, operationWorkspaceGeneration, operationIntentGeneration,
      workspaceIdRef.current, workspaceGenerationRef.current, intentGenerationRef.current,
    ) && selectedIdRef.current === targetProjectId;
    setBusy(true);
    setError("");
    try {
      const resumed = await api.runAcademicProject(targetProjectId);
      if (!isCurrentOperation()) return;
      if (resumed.project.projectId === targetProjectId && resumed.project.workspaceId === operationWorkspaceId) remember(resumed, true);
    } catch (cause) {
      if (!isCurrentOperation()) return;
      if (cause instanceof ApiError && cause.status === 409) {
        await refreshAfterConflict(targetProjectId, operationWorkspaceId, isCurrentOperation);
      } else {
        setError(safeAcademicError(cause, t));
      }
      if (cause instanceof ApiError && cause.status === 501) {
        try {
          const latest = await api.getAcademicProject(targetProjectId);
          if (isCurrentOperation() && latest.project.projectId === targetProjectId
            && latest.project.workspaceId === operationWorkspaceId) remember(latest);
        } catch { /* Preserve the clear not-connected status. */ }
      }
    } finally {
      if (isCurrentOperation()) setBusy(false);
    }
  }

  async function approveCheckpoint(includedSourceIds?: string[]) {
    const targetProjectId = project?.project.projectId;
    const pendingApproval = project?.pendingApproval;
    if (!workspaceId || !project || !targetProjectId || !pendingApproval || busy
      || !isSelectedAcademicProject(targetProjectId, selectedId)
      || selectedIdRef.current !== targetProjectId) return;
    const operationWorkspaceId = workspaceId;
    const operationWorkspaceGeneration = workspaceGenerationRef.current;
    const operationIntentGeneration = ++intentGenerationRef.current;
    const isCurrentOperation = () => isCurrentAcademicProjectIntent(
      operationWorkspaceId, operationWorkspaceGeneration, operationIntentGeneration,
      workspaceIdRef.current, workspaceGenerationRef.current, intentGenerationRef.current,
    ) && selectedIdRef.current === targetProjectId;
    setBusy(true);
    setError("");
    try {
      const { kind, approvalKey, checkpointRevision } = pendingApproval;
      const approved = kind === "SourceLibrary"
        ? await api.submitAcademicApproval(targetProjectId, kind, approvalKey, checkpointRevision, "Approved", null, includedSourceIds)
        : await api.submitAcademicApproval(targetProjectId, kind, approvalKey, checkpointRevision, "Approved");
      if (!isCurrentOperation()) return;
      if (approved.project.projectId !== targetProjectId || approved.project.workspaceId !== operationWorkspaceId) {
        setError(t("workflow.accessChanged"));
        return;
      }
      const next = approved.stages.find(stage => stage.state !== "Completed");
      const canRun = approved.project.state === "Running" && !approved.pendingApproval && !approved.activeAttemptId
        && (next ? approved.connectedStages.includes(next.stage) : kind === "FinalVerification");
      remember(approved, !canRun);
      if (canRun) {
        const resumed = await api.runAcademicProject(targetProjectId);
        if (!isCurrentOperation()) return;
        if (resumed.project.projectId === targetProjectId && resumed.project.workspaceId === operationWorkspaceId) remember(resumed, true);
        else setError(t("workflow.accessChanged"));
      }
    } catch (cause) {
      if (!isCurrentOperation()) return;
      if (cause instanceof ApiError && cause.status === 409) {
        await refreshAfterConflict(targetProjectId, operationWorkspaceId, isCurrentOperation);
      } else {
        setError(safeAcademicError(cause, t));
      }
    } finally {
      if (isCurrentOperation()) setBusy(false);
    }
  }

  const displayedProject = project && isSelectedAcademicProject(project.project.projectId, selectedId) ? project : null;
  const plan = displayedProject?.plan ?? null;
  const planApproved = Boolean(displayedProject?.approvals.some((approval) => approval.kind === "Plan" && approval.decision === "Approved"));
  const nextStageMissing = Boolean(plan && planApproved && displayedProject?.missingStages.includes("Discover"));

  const currentStep = displayedProject ? currentResearchSection(displayedProject) : "plan";
  const isCurrentStep = currentStep === section;
  const reviewingPacket = section === "chapters" && displayedProject?.pendingApproval?.kind === "ChapterDraft";
  const verifyingPacket = section === "export" && displayedProject?.pendingApproval?.kind === "FinalVerification";
  const isManuscriptView = section === "chapters" || section === "export";
  const hasSavedReport = Boolean(displayedProject?.reportJobId && displayedProject.project.state === "Completed");

  useEffect(() => { onProjectChange?.(displayedProject); }, [displayedProject, onProjectChange]);

  const manuscriptProjectId = displayedProject?.project.projectId;
  const syncManuscriptRevision = useCallback((revision: number) => {
    setProject(current => current && current.project.projectId === manuscriptProjectId && current.project.revision < revision
      ? { ...current, project: { ...current.project, revision } } : current);
  }, [manuscriptProjectId]);

  function selectProject(id: string) {
    if (id === selectedIdRef.current || canLeaveProject?.() === false) return;
    intentGenerationRef.current += 1;
    selectedIdRef.current = id;
    setSelectedId(id);
    setProject(null);
    setError("");
    if (!id) showSection("plan");
  }

  function goToCurrentStep() {
    return <button type="button" className={styles.secondaryButton} onClick={() => showSection(currentStep)}>
      {copy.choose} {copy[currentStep]}
    </button>;
  }

  const toolbar = (
    <div className={view.toolbar}>
      <label className={styles.workflowSelectLabel}>
        <span>{t("workflow.savedProjects")}</span>
        <select value={selectedId} onChange={event => selectProject(event.currentTarget.value)}
          disabled={listing || busy || writingBusy}>
          <option value="">{listing ? t("workflow.loadingProjects") : t("workflow.selectProject")}</option>
          {projects.map(item => <option key={item.projectId} value={item.projectId}>{item.researchQuestion}</option>)}
        </select>
      </label>
      <button type="button" className={styles.secondaryButton}
        onClick={() => { if (canLeaveProject?.() !== false) void loadSelected(); }} disabled={!selectedId || busy || listing || writingBusy}>
        {busy ? t("workflow.working") : t("workflow.loadAction")}
      </button>
      <button type="button" className={styles.secondaryButton} onClick={() => selectProject("")}
        disabled={!selectedId || busy || listing || writingBusy}>{copy.newProject}</button>
      {hasMoreProjects ? <button type="button" className={styles.secondaryButton}
        onClick={() => void loadMoreProjects()} disabled={listing || busy || writingBusy}>
        {t("workflow.loadMoreProjects")}
      </button> : null}
    </div>
  );

  return (
    <section className={view.workspace} aria-label={t("workflow.title")}>
      {workspaceId && (listing || projects.length > 0 || selectedId) ? (
        displayedProject && isManuscriptView ? <details className={view.switcher}>
          <summary>{copy.switchProject}</summary>{toolbar}
        </details> : toolbar
      ) : null}
      {error ? <p className={styles.workflowError} role="alert">{error}</p> : null}
      {workspaceId && listing && !displayedProject && !selectedId ? (
        <p className={view.hint} role="status">{t("workflow.loadingProjects")}</p>
      ) : null}
      {!workspaceId ? <p className={styles.workflowNotice} role="status">{t("workflow.workspaceRequired")}</p> : null}
      {!displayedProject && !selectedId && (!listing || !workspaceId) ? section === "plan" ? <>
        {briefForm}
        {workspaceId && <div>
          <button type="button" className={styles.primaryButton} onClick={() => void createAndRun()}
            disabled={!canStart || busy || listing || writingBusy}>{busy ? t("workflow.working") : t("workflow.createAction")}</button>
        </div>}
      </> : sectionFallback : null}
      {!displayedProject && selectedId ? <p role="status" className={view.hint}>{copy.waiting}</p> : null}
      {displayedProject ? (
        <div className={view.project} key={displayedProject.project.projectId}>
          <header className={view.projectHeading}>
            <h3>{plan?.workingTitle || displayedProject.project.researchQuestion}</h3>
            <p>{labels.discipline(displayedProject.project.discipline)} · {t(displayedProject.project.level === "Doctoral" ? "level.doctoral" : "level.masters")}
              {plan?.deliverable ? ` · ${deliverableLabel(plan.deliverable, t)}` : ""}</p>
          </header>
          {controlledSection === undefined && (
            <nav className={view.nav} aria-label={copy.project}>
              {(["plan", "sources", "evidence", "chapters", "export"] as const).map(item => (
                <button type="button" key={item} className={styles.secondaryButton} aria-current={section === item ? "step" : undefined}
                  onClick={() => showSection(item)}>{copy[item]}</button>
              ))}
            </nav>
          )}
          {section === "plan" ? <>
            {plan ? <PlanArtifact plan={plan} language={language} t={t} labels={labels} /> :
              <p className={styles.workflowNotice} role="status">{t("workflow.planNotPrepared")}</p>}
            {displayedProject.canStartRevision ? <details className={view.disclosure}>
              <summary>{t("report.newVersion")}</summary>
              <div className={view.inner}><AcademicRevisionForm project={displayedProject} disabled={listing || busy || writingBusy}
                onStart={settings => void createAndRun(displayedProject, settings)} t={t} /></div>
            </details> : null}
            <details className={view.disclosure}><summary>{copy.reviewHistory}</summary>
              <div className={view.inner}><ol className={styles.workflowStageList}>
                {displayedProject.stages.map(stage => <li key={stage.stage} data-state={stage.state}>
                  <span>{stageLabelKeys[stage.stage] ? t(asKey(stageLabelKeys[stage.stage])) : stage.stage}</span>
                  <strong>{t(asKey(`workflow.stageStatus.${stage.state.toLowerCase()}`))}</strong>
                </li>)}
              </ol></div>
            </details>
            {!isCurrentStep && <div>{goToCurrentStep()}</div>}
          </> : null}
          {displayedProject.canEditSources ? (
            <div hidden={section !== "sources"}><AcademicProjectSourceIntake project={displayedProject} busy={busy || writingBusy}
              commit={changeSources} onConflict={() => loadSelected("stale")} t={t} /></div>
          ) : null}
          {section === "sources" && hasSavedReport && (
            <AcademicManuscriptSources project={displayedProject} busy={busy} commit={changeSources} refresh={() => loadSelected("stale")}
              openChapters={() => showSection("chapters")} language={language} t={t}/>
          )}
          {section === "sources" && sourceNotice?.projectId === displayedProject.project.projectId && sourceNotice.revision === displayedProject.project.revision
            ? <p role="status" className={styles.workflowSubtle}>{t("intake.ready")}</p> : null}
          {section === "sources" && !hasSavedReport && !displayedProject.canEditSources && !displayedProject.sources?.length && !isCurrentStep
            ? <div className={view.content}><p className={view.hint}>{copy.sourceEmpty}</p><div>{goToCurrentStep()}</div></div> : null}
          {section === "evidence" && !displayedProject.evidence?.length && !displayedProject.manuscriptSources?.length && !isCurrentStep
            ? <div className={view.content}><p className={view.hint}>{copy.evidenceEmpty}</p><div>{goToCurrentStep()}</div></div> : null}
          {(!isManuscriptView || reviewingPacket || verifyingPacket) && (
            <AcademicWorkflowOutputs project={displayedProject} section={section} language={language} t={t} />
          )}
          {displayedProject.pendingApproval ? (
            <div hidden={!isCurrentStep}><AcademicWorkflowReview key={displayedProject.pendingApproval.kind === "SourceLibrary" ? "sources" : displayedProject.pendingApproval.approvalKey}
              project={displayedProject} busy={busy} onApprove={approveCheckpoint}
              onRemove={async sourceId => {
                await changeSources(() => api.reviewAcademicSources(displayedProject.project.projectId, displayedProject.project.revision, sourceId));
              }} language={language} t={t} /></div>
          ) : null}
          {isManuscriptView && (
            <AcademicManuscriptEditor key={section} projectId={displayedProject.project.projectId} language={language}
              view={section} onDirtyChange={onManuscriptDirtyChange} onRevisionChange={syncManuscriptRevision} />
          )}
          {section === "export" && hasSavedReport ? (
            <details className={view.disclosure}>
              <summary>{copy.savedReport} · {deliverableLabel((displayedProject.deliverable ?? plan?.deliverable) === "ResearchProposal" ? "ResearchProposal" : "EvidenceReview", t)}</summary>
              <div className={view.inner}>
                <p className={view.hint}>{copy.reportHint}</p>
                <AcademicWorkflowOutputs project={displayedProject} section="export" language={language} t={t} />
                {displayedProject.writingMode && displayedProject.reportJobId ? (
                  <AcademicWritingReview projectId={displayedProject.project.projectId} reportJobId={displayedProject.reportJobId}
                    mode={displayedProject.writingMode} t={t} disabled={busy}
                    onReload={saved => loadSelected(saved ? "saved" : "stale")} onSavingChange={setWritingBusy} />
                ) : null}
              </div>
            </details>
          ) : null}
          {displayedProject.activeAttemptId && <p className={view.hint} role="status">{t("workflow.stageStatus.running")}</p>}
          {nextStageMissing && section === "plan" ? <p className={styles.workflowNotice} role="status">{t("workflow.discoverNotConnected")}</p> : null}
          {isCurrentStep && (!plan || planApproved) && !displayedProject.pendingApproval && !displayedProject.activeAttemptId
            && displayedProject.project.state === "Running" ? <div>
              <button type="button" className={styles.secondaryButton} onClick={() => void resume()} disabled={busy}>
                {busy ? t("workflow.working") : t("workflow.resumeAction")}
              </button></div> : null}
        </div>
      ) : null}
    </section>
  );
}

function PlanArtifact({ plan, language, t, labels }: { plan: AcademicResearchPlan; language: string; t: AcademicTranslate; labels: AcademicLabelers }) {
  const copy = workflowCopy(language);
  const methodologies = plan.methodologies.map((method) => t(asKey(`methodology.${toSnakeCase(method)}`))).join(", ");
  const citationStyle = t(asKey(`style.${toSnakeCase(plan.citationStyle)}`));
  const sourceTypeLabels = plan.allowedSourceTypes.map((type) => labels.sourceType(type as AcademicSourceType)).join(", ");
  const sourceTargets = formatPlanSourceTargets(plan, t);
  const keywords = formatPlanKeywords(plan);
  return (
    <div className={styles.workflowArtifact}>
      <h4 className={styles.workflowSubheading}>{t("workflow.planArtifact")}</h4>
      <p><strong>{t("workflow.question")}</strong> {plan.researchQuestion}</p>
      <p><strong>{t("workflow.methodAndStyle")}</strong> {methodologies || labels.methodology("narrative_review")} · {citationStyle}</p>
      <details className={view.disclosure}><summary>{copy.planDetails}</summary><div className={view.inner}>
      {plan.researchRationale ? <p><strong>{t("report.rationale")}</strong> {plan.researchRationale}</p> : null}
      {plan.plannedMethods ? <p><strong>{t("report.methods")}</strong> {plan.plannedMethods}</p> : null}
      {keywords ? <p><strong>{t("summary.keywords")}</strong> {keywords}</p> : null}
      {plan.geographicScope ? <p><strong>{t("summary.scope")}</strong> {plan.geographicScope}</p> : null}
      {plan.populationOrContext ? <p><strong>{t("summary.population")}</strong> {plan.populationOrContext}</p> : null}
      {plan.timePeriod ? <p><strong>{t("summary.period")}</strong> {plan.timePeriod}</p> : null}
      {plan.subQuestions.length > 0 ? <PlanList title={t("workflow.subQuestions")} items={plan.subQuestions} /> : null}
      {plan.objectives.length > 0 ? <PlanList title={t("workflow.objectives")} items={plan.objectives} /> : null}
      {plan.chapterOutline.length > 0 ? <PlanList title={t("workflow.chapters")} items={plan.chapterOutline} /> : null}
      </div></details>
      <details className={view.disclosure}><summary>{copy.criteria}</summary><div className={view.inner}>
      {plan.inclusionCriteria.length > 0 ? <PlanList title={t("workflow.inclusion")} items={plan.inclusionCriteria} /> : null}
      {plan.exclusionCriteria.length > 0 ? <PlanList title={t("workflow.exclusion")} items={plan.exclusionCriteria} /> : null}
      {sourceTypeLabels ? <p><strong>{t("workflow.allowedSources")}</strong> {sourceTypeLabels}</p> : null}
      {plan.universityWordLimit ? <p><strong>{t("summary.wordCount")}</strong> {new Intl.NumberFormat(language).format(plan.universityWordLimit)}</p> : null}
      {sourceTargets !== null ? <p><strong>{t("workflow.sourceTargets")}</strong> {sourceTargets}</p> : null}
      {plan.requireFullText ? <p>{t("workflow.fullTextRequirement")}</p> : null}
      {plan.programmeRequirements ? <p><strong>{t("workflow.programmeRules")}</strong> {plan.programmeRequirements}</p> : null}
      </div></details>
      <details className={view.disclosure}><summary>{t("workflow.searchStrategy")}</summary><div className={view.inner}>
        <ul className={styles.workflowSearchList}>
          {[...new Set(plan.searchStrategy.map(item => item.query))].map(query => (
            <li key={query}>
              <strong>{query}</strong>
              <span>{[...new Set(plan.searchStrategy.filter(item => item.query === query).map(item => t(asKey(`workflow.collection.${item.collection}`))))].join(" · ")}</span>
            </li>
          ))}
        </ul>
      </div></details>
    </div>
  );
}

function PlanList({ title, items }: { title: string; items: string[] }) {
  return <div className={styles.workflowListBlock}><h5>{title}</h5><ul>{items.map((item, index) => <li key={`${index}-${item}`}>{item}</li>)}</ul></div>;
}
