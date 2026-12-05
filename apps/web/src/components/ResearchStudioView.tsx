"use client";
import { localeTag } from "@/lib/i18n";

import Link from "next/link";
import { useSearchParams } from "next/navigation";
import { useCallback, useEffect, useLayoutEffect, useRef, useState } from "react";
import { ArrowUpRight, BookOpen, CheckCircle2, Download, ExternalLink, FileText, FolderOpen, LoaderCircle, RefreshCw, Search, Sparkles, XCircle } from "lucide-react";
import { useAuth } from "@/components/AuthProvider";
import { AccessibleProgressBar } from "@/components/AccessibleProgressBar";
import { useLocale } from "@/components/LocaleProvider";
import { academicRoute } from "@/components/academic/academicRoutes";
import { isAcademicResearchVisible } from "@/lib/academicResearchVisibility";
import { createAcademicTranslator } from "@/components/academic/academicStrings";
import { ApiError, api, type Asset, type GenerationJob, type GenerationRetryQuote, type Project, type ResearchJobResult, type ResearchSource, type StoredFile } from "@/lib/api";
import {
  filterStudioDownloadableRepresentations,
  readStudioRepresentationDownloadability,
  type StudioRepresentationAvailabilityFacts,
} from "@/lib/studioRepresentationAvailability";
import { canCancelResearchJob, clearResearchActiveJobId, displayResearchProgress, isCurrentResearchJob, isResearchSourceReady, isRestorableResearchJob, isSafeExternalUrl, mergeResearchSources, nextResearchPollDelay, parseResearchJobResult, persistResearchActiveJobId, readResearchActiveJobId, researchSourcesPanelStatus, researchStudioState, shouldPollResearchJob, type ResearchSourcesLoadStatus } from "@/lib/researchStudioState";

const extensions = [".pdf", ".docx", ".txt", ".md", ".csv", ".xlsx"];
const useIsomorphicLayoutEffect = typeof window === "undefined" ? useEffect : useLayoutEffect;
type Depth = "quick" | "standard" | "deep";
type ReportType = "research_report" | "market_research" | "competitor_research" | "company_research" | "product_research" | "industry_research" | "general_research";
type Language = "auto" | "en" | "ar" | "ku";

type Translate = (key: string, values?: Record<string, string>) => string;
type ResearchDownloadOperation = { jobId: string; workspaceId: string; workspaceGeneration: number; assetId: string; representationId: string; jobSnapshot: GenerationJob };

function researchRetryIdempotencyKey(jobId: string) { return `taslim-research-retry-${jobId}`; }

function formatRetryProviderCost(amount: number | null, currency: string, locale: string, t: Translate) {
  if (amount === null || !Number.isFinite(amount)) return t("research.retryCostUnknown");
  try { return new Intl.NumberFormat(locale, { style: "currency", currency }).format(amount); }
  catch { return `${amount.toFixed(2)} ${currency}`; }
}

export function sameResearchDownloadContext(previous: GenerationJob | null, next: GenerationJob | null) {
  const snapshot = (job: GenerationJob | null) => {
    const parsed = job ? parseResearchJobResult(job) : null;
    const representations = (parsed?.representations ?? [])
      .filter((representation) => ["docx", "pdf"].includes(representation.type))
      .map((representation) => [representation.id, representation.type, representation.fileName, representation.contentType]);
    return [job?.id ?? null, job?.workspaceId ?? null, parsed?.assetId ?? null, representations];
  };
  return JSON.stringify(snapshot(previous)) === JSON.stringify(snapshot(next));
}

export function ResearchStudioView() {
  const { workspace } = useAuth();
  const { t, locale } = useLocale();
  const searchParams = useSearchParams();
  const [projects, setProjects] = useState<Project[]>([]);
  const [files, setFiles] = useState<StoredFile[]>([]);
  const [recentResearch, setRecentResearch] = useState<Asset[]>([]);
  const [projectId, setProjectId] = useState(() => searchParams.get("projectId") ?? "");
  const [selected, setSelected] = useState<string[]>([]);
  const [title, setTitle] = useState("");
  const [question, setQuestion] = useState("");
  const [objective, setObjective] = useState("");
  const [depth, setDepth] = useState<Depth>("standard");
  const [reportType, setReportType] = useState<ReportType>("research_report");
  const [language, setLanguage] = useState<Language>("auto");
  const [audience, setAudience] = useState("");
  const [geographicFocus, setGeographicFocus] = useState("");
  const [timePeriod, setTimePeriod] = useState("");
  const [preferredDomains, setPreferredDomains] = useState("");
  const [excludedDomains, setExcludedDomains] = useState("");
  const [additionalInstructions, setAdditionalInstructions] = useState("");
  const [useWebSources, setUseWebSources] = useState(true);
  const [current, setCurrentState] = useState<GenerationJob | null>(null);
  const [sourceDetails, setSourceDetails] = useState<ResearchSource[]>([]);
  const [loadingSources, setLoadingSources] = useState(true);
  const [sourcesLoadStatus, setSourcesLoadStatus] = useState<ResearchSourcesLoadStatus>("loading");
  const [working, setWorking] = useState(false);
  const [pollRetry, setPollRetry] = useState(0);
  const [retryingCompleted, setRetryingCompleted] = useState(false);
  const [retryQuote, setRetryQuote] = useState<GenerationRetryQuote | null>(null);
  const [retryQuoteLoading, setRetryQuoteLoading] = useState(false);
  const [retrySubmitting, setRetrySubmitting] = useState(false);
  const [retryError, setRetryError] = useState("");
  const [error, setError] = useState("");
  const [downloadError, setDownloadError] = useState("");
  const [downloadingRepresentationId, setDownloadingRepresentationId] = useState<string | null>(null);
  const currentJobRef = useRef<GenerationJob | null>(null);
  const activeDownloadRef = useRef<ResearchDownloadOperation | null>(null);
  const retryingJobIdRef = useRef<string | null>(null);
  const restoreJobId = useRef<string | null>(null);
  const observedWorkspaceId = useRef<string | null>(workspace?.id ?? null);
  const workspaceGeneration = useRef(0);

  const invalidateActiveDownload = useCallback(() => {
    const wasActive = activeDownloadRef.current !== null;
    activeDownloadRef.current = null;
    setDownloadingRepresentationId(null);
    if (wasActive) setWorking(false);
  }, []);

  const setCurrentJob = useCallback((next: GenerationJob | null) => {
    const previous = currentJobRef.current;
    if (!sameResearchDownloadContext(previous, next)) invalidateActiveDownload();
    currentJobRef.current = next;
    setCurrentState(next);
  }, [invalidateActiveDownload]);

  // Invalidate before a late download continuation can cross a committed workspace change.
  useIsomorphicLayoutEffect(() => {
    if (observedWorkspaceId.current !== (workspace?.id ?? null)) activeDownloadRef.current = null;
  }, [workspace?.id]);

  useEffect(() => () => { activeDownloadRef.current = null; }, []);

  const loadInputs = useCallback(async () => {
    if (!workspace) return;
    const workspaceId = workspace.id;
    const workspaceVersion = workspaceGeneration.current;
    setLoadingSources(true);
    try {
      const [active, available, researchAssets] = await Promise.all([
        api.listProjects(workspaceId, "Active"),
        api.listFiles(workspaceId),
        api.listAssets(workspaceId, { assetType: "research", pageSize: 4, sort: "recent" }),
      ]);
      if (observedWorkspaceId.current !== workspaceId || workspaceGeneration.current !== workspaceVersion) return;
      setProjects(active);
      setFiles(available.filter((file) => extensions.includes(file.extension.toLowerCase())));
      setRecentResearch(researchAssets.items);
    } catch {
      if (observedWorkspaceId.current !== workspaceId || workspaceGeneration.current !== workspaceVersion) return;
      setProjects([]);
      setFiles([]);
      setRecentResearch([]);
    } finally {
      if (observedWorkspaceId.current === workspaceId && workspaceGeneration.current === workspaceVersion) setLoadingSources(false);
    }
  }, [workspace]);

  // Workspace-scoped jobs, briefs, selections, and source lists must not survive an ownership boundary.
  // The generation counter fences responses and actions that started in the previous workspace.
  useEffect(() => {
    const nextWorkspaceId = workspace?.id ?? null;
    if (observedWorkspaceId.current === nextWorkspaceId) return;
    observedWorkspaceId.current = nextWorkspaceId;
    workspaceGeneration.current += 1;
    invalidateActiveDownload();
    restoreJobId.current = null;
    setCurrentJob(null);
    setSourceDetails([]);
    setSourcesLoadStatus("loading");
    setProjects([]);
    setFiles([]);
    setRecentResearch([]);
    setProjectId(searchParams.get("projectId") ?? "");
    setSelected([]);
    setTitle("");
    setQuestion("");
    setObjective("");
    setDepth("standard");
    setReportType("research_report");
    setLanguage("auto");
    setAudience("");
    setGeographicFocus("");
    setTimePeriod("");
    setPreferredDomains("");
    setExcludedDomains("");
    setAdditionalInstructions("");
    setUseWebSources(true);
    setPollRetry(0);
    setRetryingCompleted(false);
    setRetryQuote(null);
    setRetryQuoteLoading(false);
    setRetrySubmitting(false);
    retryingJobIdRef.current = null;
    setWorking(false);
    setLoadingSources(true);
    setError("");
    setRetryError("");
    setDownloadError("");
  }, [searchParams, workspace?.id, invalidateActiveDownload, setCurrentJob]);

  // This effect synchronizes authenticated workspace inputs into the local form.
  // eslint-disable-next-line react-hooks/set-state-in-effect
  useEffect(() => { void loadInputs(); }, [loadInputs]);
  useEffect(() => {
    if (!workspace || current) return;
    const workspaceId = workspace.id;
    const workspaceVersion = workspaceGeneration.current;
    const storedJobId = readResearchActiveJobId(workspaceId);
    if (!storedJobId) return;
    restoreJobId.current = storedJobId;
    let active = true;
    void api.getGenerationJob(storedJobId).then((job) => {
      if (!active || workspaceGeneration.current !== workspaceVersion || restoreJobId.current !== storedJobId) return;
      if (!isRestorableResearchJob(job, workspaceId)) {
        clearResearchActiveJobId(workspaceId);
        return;
      }
      setCurrentJob(job);
      setPollRetry(0);
    }).catch((cause) => {
      if (!active || workspaceGeneration.current !== workspaceVersion || restoreJobId.current !== storedJobId) return;
      if (cause instanceof ApiError && (cause.status === 403 || cause.status === 404)) clearResearchActiveJobId(workspaceId);
    });
    return () => { active = false; };
  }, [workspace, current, setCurrentJob]);
  // Keep an in-view completed report readable, but never restore terminal jobs
  // when Research Studio is opened again from Create. Saved assets live in Assets.
  useEffect(() => {
    if (current && !shouldPollResearchJob(current) && isCurrentResearchJob(current, workspace?.id ?? "")) {
      clearResearchActiveJobId(current.workspaceId);
      restoreJobId.current = null;
    }
  }, [current, workspace?.id]);
  useEffect(() => {
    if (!current || !shouldPollResearchJob(current)) return;
    const jobId = current.id;
    const workspaceVersion = workspaceGeneration.current;
    let active = true;
    const timer = window.setTimeout(async () => {
      try {
        const next = await api.getGenerationJob(jobId);
        if (!active || workspaceGeneration.current !== workspaceVersion || current.id !== jobId || !isCurrentResearchJob(next, current.workspaceId, jobId)) return;
        setCurrentJob(next);
        setPollRetry(0);
        setError("");
      } catch {
        if (!active || workspaceGeneration.current !== workspaceVersion || current.id !== jobId) return;
        setPollRetry((attempt) => attempt + 1);
        setError(t("research.pollError"));
      }
    }, nextResearchPollDelay(current, pollRetry) ?? 700);
    return () => { active = false; window.clearTimeout(timer); };
  }, [current, pollRetry, t, setCurrentJob]);
  useEffect(() => {
    if (!current || current.status !== "Succeeded") return;
    const parsed = parseResearchJobResult(current);
    if (!parsed?.assetId) return;
    const jobId = current.id;
    const workspaceVersion = workspaceGeneration.current;
    let active = true;
    void api.getResearchSources(jobId).then((response) => {
      if (active && workspaceGeneration.current === workspaceVersion && current.id === jobId) {
        setSourceDetails(response.sources);
        setSourcesLoadStatus("ready");
      }
    }).catch(() => {
      if (active && workspaceGeneration.current === workspaceVersion && current.id === jobId) {
        setSourceDetails([]);
        setSourcesLoadStatus("error");
      }
    });
    return () => { active = false; };
  }, [current]);

  const retryQuoteJobId = current && ["Failed", "Cancelled"].includes(current.status) ? current.id : null;
  useEffect(() => {
    if (!retryQuoteJobId) return;
    const jobId = retryQuoteJobId;
    const workspaceVersion = workspaceGeneration.current;
    let active = true;
    void Promise.resolve().then(() => {
      if (!active) return null;
      setRetryQuote(null);
      setRetryError("");
      setRetryQuoteLoading(true);
      return api.getResearchGenerationRetryQuote(jobId);
    }).then((quote) => {
      if (!quote) return;
      if (!active || workspaceGeneration.current !== workspaceVersion || currentJobRef.current?.id !== jobId) return;
      if (quote.jobId !== jobId || typeof quote.confirmationRequired !== "boolean" || !quote.confirmationToken) throw new Error("Invalid retry quote");
      setRetryQuote(quote);
    }).catch(() => {
      if (!active || workspaceGeneration.current !== workspaceVersion || currentJobRef.current?.id !== jobId) return;
      setRetryQuote(null);
      setRetryError(t("research.retryQuoteError"));
    }).finally(() => {
      if (active && workspaceGeneration.current === workspaceVersion && currentJobRef.current?.id === jobId) setRetryQuoteLoading(false);
    });
    return () => { active = false; };
  }, [retryQuoteJobId, t]);

  function toggleFile(file: StoredFile) {
    if (!isResearchSourceReady(file)) return;
    setSelected((value) => value.includes(file.id) ? value.filter((id) => id !== file.id) : value.length >= 5 ? value : [...value, file.id]);
  }

  async function create(event: React.FormEvent) {
    event.preventDefault();
    if (!workspace || question.trim().length < 3 || (!useWebSources && selected.length === 0)) {
      setError(t("research.required"));
      return;
    }
    const instructions = [
      objective.trim() ? `${t("research.objective")}: ${objective.trim()}` : "",
      additionalInstructions.trim(),
    ].filter(Boolean).join("\n\n");
    const workspaceId = workspace.id;
    const workspaceVersion = workspaceGeneration.current;
    setWorking(true);
    setError("");
    setDownloadError("");
    setSourceDetails([]);
    setSourcesLoadStatus("loading");
    restoreJobId.current = null;
    clearResearchActiveJobId(workspaceId);
    try {
      const job = await api.createResearchGenerationJob({
        workspaceId,
        projectId: projectId || null,
        question: question.trim(),
        title: title.trim() || null,
        depth,
        reportType,
        language,
        audience: audience.trim() || null,
        geographicFocus: geographicFocus.trim() || null,
        timePeriod: timePeriod.trim() || null,
        additionalInstructions: instructions || null,
        preferredDomains: preferredDomains.trim() || null,
        excludedDomains: excludedDomains.trim() || null,
        useWebSources,
        attachmentIds: selected,
      });
      if (workspaceGeneration.current !== workspaceVersion || observedWorkspaceId.current !== workspaceId || !isCurrentResearchJob(job, workspaceId)) return;
      persistResearchActiveJobId(workspaceId, job.id);
      setCurrentJob(job);
      setPollRetry(0);
    } catch {
      if (workspaceGeneration.current === workspaceVersion && observedWorkspaceId.current === workspaceId) setError(t("research.createError"));
    } finally {
      if (workspaceGeneration.current === workspaceVersion && observedWorkspaceId.current === workspaceId) setWorking(false);
    }
  }

  async function cancel() {
    if (!current || !canCancelResearchJob(current)) return;
    const workspaceId = current.workspaceId;
    const workspaceVersion = workspaceGeneration.current;
    const jobId = current.id;
    setWorking(true);
    setError("");
    try {
      await api.cancelGenerationJob(jobId);
      const next = await api.getGenerationJob(jobId);
      if (workspaceGeneration.current !== workspaceVersion || current.id !== jobId || !isCurrentResearchJob(next, workspaceId, jobId)) return;
      setCurrentJob(next);
    } catch {
      if (workspaceGeneration.current === workspaceVersion && current.id === jobId) setError(t("research.cancelError"));
    } finally {
      if (workspaceGeneration.current === workspaceVersion && current.id === jobId) setWorking(false);
    }
  }

  async function retryCompleted() {
    if (!current) return;
    const workspaceId = current.workspaceId;
    const workspaceVersion = workspaceGeneration.current;
    const jobId = current.id;
    setRetryingCompleted(true);
    setError("");
    try {
      const next = await api.getGenerationJob(jobId);
      if (workspaceGeneration.current === workspaceVersion && current.id === jobId && isCurrentResearchJob(next, workspaceId, jobId)) setCurrentJob(next);
    } catch {
      if (workspaceGeneration.current === workspaceVersion && current.id === jobId) setError(t("research.completedLoadError"));
    } finally {
      if (workspaceGeneration.current === workspaceVersion && current.id === jobId) setRetryingCompleted(false);
    }
  }

  async function retryFailedJob() {
    if (!current || !retryQuote || retryingJobIdRef.current === current.id || !["Failed", "Cancelled"].includes(current.status)) return;
    const sourceJob = current;
    const workspaceId = sourceJob.workspaceId;
    const workspaceVersion = workspaceGeneration.current;
    const jobId = sourceJob.id;
    retryingJobIdRef.current = jobId;
    setRetrySubmitting(true);
    setRetryError("");
    try {
      const next = await api.retryResearchGenerationJob(jobId, { confirmationToken: retryQuote.confirmationToken, confirmed: retryQuote.confirmationRequired }, researchRetryIdempotencyKey(jobId));
      if (workspaceGeneration.current !== workspaceVersion || currentJobRef.current?.id !== jobId) return;
      if (!isCurrentResearchJob(next, workspaceId)) {
        setRetryQuote(null);
        setRetryError(t("research.retrySubmitError"));
        return;
      }
      persistResearchActiveJobId(workspaceId, next.id);
      setRetryQuote(null);
      setRetryQuoteLoading(false);
      setRetryError("");
      setCurrentJob(next);
      setPollRetry(0);
    } catch {
      if (workspaceGeneration.current === workspaceVersion && currentJobRef.current?.id === jobId) {
        setRetryQuote(null);
        setRetryError(t("research.retrySubmitError"));
      }
    } finally {
      if (retryingJobIdRef.current === jobId) {
        retryingJobIdRef.current = null;
        if (workspaceGeneration.current === workspaceVersion) setRetrySubmitting(false);
      }
    }
  }

  async function retrySources() {
    if (!current) return;
    const workspaceVersion = workspaceGeneration.current;
    const jobId = current.id;
    setSourcesLoadStatus("loading");
    try {
      const response = await api.getResearchSources(jobId);
      if (workspaceGeneration.current === workspaceVersion && current.id === jobId) {
        setSourceDetails(response.sources);
        setSourcesLoadStatus("ready");
      }
    } catch {
      if (workspaceGeneration.current === workspaceVersion && current.id === jobId) setSourcesLoadStatus("error");
    }
  }

  async function downloadRepresentation(representationId: string, fileName: string) {
    if (!result?.assetId || !current || !workspace || current.workspaceId !== workspace.id) return;
    const assetId = result.assetId;
    const operation: ResearchDownloadOperation = {
      jobId: current.id,
      workspaceId: workspace.id,
      workspaceGeneration: workspaceGeneration.current,
      assetId,
      representationId,
      jobSnapshot: current,
    };
    activeDownloadRef.current = operation;
    setWorking(true);
    setDownloadingRepresentationId(representationId);
    setDownloadError("");
    const isCurrentContext = () => {
      const activeJob = currentJobRef.current;
      const activeResult = activeJob ? parseResearchJobResult(activeJob) : null;
      return workspaceGeneration.current === operation.workspaceGeneration
        && observedWorkspaceId.current === operation.workspaceId
        && activeJob !== null
        && activeJob.id === operation.jobId
        && activeJob.workspaceId === operation.workspaceId
        && activeResult?.assetId === operation.assetId
        && sameResearchDownloadContext(operation.jobSnapshot, activeJob)
        && (activeResult?.representations ?? []).some((representation) => representation.id === operation.representationId && ["docx", "pdf"].includes(representation.type));
    };
    const isCurrentOperation = () => activeDownloadRef.current === operation && isCurrentContext();
    try {
      const blob = await api.downloadAssetRepresentation(operation.assetId, operation.representationId);
      if (!isCurrentOperation()) return;
      const url = URL.createObjectURL(blob);
      const anchor = window.document.createElement("a");
      anchor.href = url;
      anchor.download = fileName;
      anchor.click();
      window.setTimeout(() => URL.revokeObjectURL(url), 0);
    } catch {
      if (isCurrentOperation()) setDownloadError(t("research.downloadError"));
    } finally {
      if (activeDownloadRef.current !== operation) return;
      activeDownloadRef.current = null;
      if (!isCurrentContext()) {
        setWorking(false);
        setDownloadingRepresentationId(null);
        return;
      }
      setWorking(false);
      setDownloadingRepresentationId(null);
    }
  }

  async function downloadSourceManifest() {
    if (!current) return;
    const workspaceVersion = workspaceGeneration.current;
    const jobId = current.id;
    setWorking(true);
    setDownloadError("");
    try {
      const blob = await api.downloadResearchSourcesExport(jobId);
      if (workspaceGeneration.current !== workspaceVersion || current?.id !== jobId) return;
      const url = URL.createObjectURL(blob);
      const anchor = window.document.createElement("a");
      anchor.href = url;
      anchor.download = `research-sources-${jobId}.csv`;
      anchor.click();
      window.setTimeout(() => URL.revokeObjectURL(url), 0);
    } catch {
      if (workspaceGeneration.current === workspaceVersion && current?.id === jobId) setDownloadError(t("research.downloadError"));
    } finally {
      if (workspaceGeneration.current === workspaceVersion && current?.id === jobId) setWorking(false);
    }
  }

  function createAnother() {
    if (retryingJobIdRef.current) return;
    invalidateActiveDownload();
    setWorking(false);
    restoreJobId.current = null;
    if (workspace) clearResearchActiveJobId(workspace.id);
    setCurrentJob(null);
    setSourceDetails([]);
    setSourcesLoadStatus("loading");
    setError("");
    setDownloadError("");
    setRetryQuote(null);
    setRetryQuoteLoading(false);
    setRetrySubmitting(false);
    retryingJobIdRef.current = null;
    setRetryError("");
    setPollRetry(0);
  }

  const parsed = parseResearchJobResult(current);
  const result = mergeResearchSources(parsed, sourceDetails);
  // #1049: the published ResultJson snapshot is immutable, so a rendition can be pruned after
  // completion while the snapshot still advertises its download button. The live per-representation
  // facts arrive as the optional `representationDownloads` companion field (#1117/#1124 API half),
  // read through the shared studio helper. No field, no change: legacy payloads keep advertising
  // every rendition exactly as before.
  const representationDownloadability = readStudioRepresentationDownloadability(current);
  const state = researchStudioState(current, result);
  const readyFiles = files.filter((file) => isResearchSourceReady(file));
  const progress = displayResearchProgress(current);
  const statusKey = current?.status ?? "Queued";
  return (
    <div className="research-studio-page">
      <header className="research-studio-header ui-hero">
        <div>
          <p className="section-eyebrow">{t("research.eyebrow")}</p>
          <h1>{t("research.title")}</h1>
          <p>{t("research.subtitle")}</p>
          {isAcademicResearchVisible() ? (
            <Link className="secondary-button" href={academicRoute}>{createAcademicTranslator(locale)("mode.academicTitle")}</Link>
          ) : null}
        </div>
        <span className="research-studio-header-icon" aria-hidden="true"><BookOpen size={26} /></span>
      </header>

      {!current ? (
        <form className="research-studio-layout" onSubmit={(event) => void create(event)}>
          <section className="account-card research-studio-form-card">
            <div className="card-title">
              <span className="card-title-icon teal"><Search size={17} /></span>
              <div><h2>{t("research.createTitle")}</h2><p>{t("research.createSubtitle")}</p></div>
            </div>
            <label className="image-primary-field">
              <span>{t("research.questionLabel")}</span>
              <textarea value={question} onChange={(event) => setQuestion(event.target.value)} maxLength={8000} placeholder={t("research.questionPlaceholder")} required />
              <small>{question.length}/8000</small>
            </label>
            <label className="image-primary-field research-objective-field">
              <span>{t("research.objective")}</span>
              <textarea value={objective} onChange={(event) => setObjective(event.target.value)} maxLength={1200} placeholder={t("research.objectivePlaceholder")} />
              <small>{objective.length}/1200</small>
            </label>
            <div className="research-control-grid">
              <label className="field"><span>{t("research.depth")}</span><select value={depth} onChange={(event) => setDepth(event.target.value as Depth)}><option value="quick">{t("research.depth.quick")}</option><option value="standard">{t("research.depth.standard")}</option><option value="deep">{t("research.depth.deep")}</option></select></label>
              <label className="field"><span>{t("research.reportType")}</span><select value={reportType} onChange={(event) => setReportType(event.target.value as ReportType)}>{(["research_report", "market_research", "competitor_research", "company_research", "product_research", "industry_research", "general_research"] as ReportType[]).map((value) => <option key={value} value={value}>{t(`research.reportType.${value}`)}</option>)}</select></label>
              <label className="field"><span>{t("research.language")}</span><select value={language} onChange={(event) => setLanguage(event.target.value as Language)}><option value="auto">{t("research.language.auto")}</option><option value="en">{t("research.language.en")}</option><option value="ar">{t("research.language.ar")}</option><option value="ku">{t("research.language.ku")}</option></select></label>
              <label className="field"><span>{t("research.project")}</span><select value={projectId} onChange={(event) => setProjectId(event.target.value)} disabled={loadingSources}><option value="">{t("research.noProject")}</option>{projects.map((project) => <option key={project.id} value={project.id}>{project.name}</option>)}</select></label>
            </div>
            <details className="research-advanced">
              <summary>{t("research.advanced")}</summary>
              <div className="research-advanced-grid">
                <label className="field"><span>{t("research.audience")}</span><input value={audience} onChange={(event) => setAudience(event.target.value)} maxLength={400} placeholder={t("research.audiencePlaceholder")} /></label>
                <label className="field"><span>{t("research.titleLabel")}</span><input value={title} onChange={(event) => setTitle(event.target.value)} maxLength={160} placeholder={t("research.titlePlaceholder")} /></label>
                <label className="field"><span>{t("research.geographicFocus")}</span><input value={geographicFocus} onChange={(event) => setGeographicFocus(event.target.value)} maxLength={240} placeholder={t("research.geographicFocusPlaceholder")} /></label>
                <label className="field"><span>{t("research.timePeriod")}</span><input value={timePeriod} onChange={(event) => setTimePeriod(event.target.value)} maxLength={120} placeholder={t("research.timePeriodPlaceholder")} /></label>
                <label className="field"><span>{t("research.preferredDomains")}</span><input value={preferredDomains} onChange={(event) => setPreferredDomains(event.target.value)} maxLength={2000} placeholder={t("research.preferredDomainsPlaceholder")} /></label>
                <label className="field"><span>{t("research.excludedDomains")}</span><input value={excludedDomains} onChange={(event) => setExcludedDomains(event.target.value)} maxLength={2000} placeholder={t("research.excludedDomainsPlaceholder")} /></label>
                <label className="field research-advanced-wide"><span>{t("research.additionalInstructions")}</span><textarea value={additionalInstructions} onChange={(event) => setAdditionalInstructions(event.target.value)} maxLength={3000} placeholder={t("research.additionalInstructionsPlaceholder")} /></label>
              </div>
            </details>
            <label className="research-checkbox"><input type="checkbox" checked={useWebSources} onChange={(event) => setUseWebSources(event.target.checked)} /> <span>{t("research.useWebSources")}</span></label>
            <div className="research-source-heading"><div><h3>{t("research.contextTitle")}</h3><p>{t("research.sourcesHint")}</p></div><strong>{selected.length}/5</strong></div>
            <div className="research-source-list">
              {loadingSources ? <p className="usage-empty">{t("research.loadingSources")}</p> : readyFiles.length === 0 ? <p className="usage-empty">{t("research.noSources")}</p> : readyFiles.map((file) => <label className={`research-source-option ${selected.includes(file.id) ? "is-selected" : ""}`} key={file.id}><input type="checkbox" checked={selected.includes(file.id)} onChange={() => toggleFile(file)} /><FileText size={16} /><span><strong>{file.originalFileName}</strong><small>{file.extension.toUpperCase()} · {Math.ceil(file.sizeBytes / 1024)} KB</small></span></label>)}
            </div>
            {error && <div className="form-error"><XCircle size={15} /> {error}</div>}
            <button className="primary-button research-submit-button" type="submit" disabled={working || question.trim().length < 3 || (!useWebSources && selected.length === 0)}><Sparkles size={16} /> {working ? t("research.working") : t("research.generate")}</button>
          </section>
          <aside className="research-compose-rail">
            <section className="account-card research-studio-guidance"><BookOpen size={27} /><p className="section-eyebrow">{t("research.guidanceEyebrow")}</p><h2>{t("research.guidanceTitle")}</h2><p>{t("research.guidanceText")}</p><ul><li>{t("research.guidanceOne")}</li><li>{t("research.guidanceTwo")}</li><li>{t("research.guidanceThree")}</li></ul><Link className="secondary-button" href="/assets">{t("research.openAssets")}</Link></section>
            <RecentResearch assets={recentResearch} loading={loadingSources} locale={locale} t={t} />
          </aside>
        </form>
      ) : state === "failed" || state === "cancelled" ? (
        <section className="account-card research-generation-state research-terminal-state" aria-live="polite"><XCircle size={28} /><p className="section-eyebrow">{t(`jobs.status${statusKey}`)}</p><h2>{current.errorMessage || t("research.failedSafe")}</h2>
          {retryQuoteLoading && <p role="status">{t("research.retryQuoteLoading")}</p>}
          {retryQuote?.confirmationRequired && <div className="form-error research-retry-cost-warning" role="alert"><strong>{t("research.retryPaidWarning")}</strong><p>{t("research.retryPriorSpend", { amount: formatRetryProviderCost(retryQuote.priorVerifiedProviderSpendUsd, retryQuote.currency, locale, t) })}</p><p>{t("research.retryNextEstimate", { amount: formatRetryProviderCost(retryQuote.estimatedNextAttemptProviderCostUsd, retryQuote.currency, locale, t) })}</p><p>{t("research.retryCostCaveat")}</p></div>}
          {retryError && <div className="form-error" role="alert"><XCircle size={15} /> {retryError}</div>}
          <div className="research-result-actions">{retryQuote && <button className="primary-button" type="button" onClick={() => void retryFailedJob()} disabled={retrySubmitting}>{retrySubmitting ? t("research.retryWorking") : retryQuote.confirmationRequired ? t("research.retryPaidButton") : t("research.retryButton")}</button>}<button className="primary-button" onClick={createAnother} disabled={retrySubmitting}><RefreshCw size={15} /> {t("research.createAnother")}</button><Link className="secondary-button" href="/assets">{t("research.openAssets")}</Link></div></section>
      ) : state === "succeeded" && result?.assetId ? (
        <ResearchResultView result={result} downloadability={representationDownloadability} sourcesLoadStatus={sourcesLoadStatus} onRetrySources={() => void retrySources()} working={working} downloadingRepresentationId={downloadingRepresentationId} downloadError={downloadError} onDownload={(id, name) => void downloadRepresentation(id, name)} onExport={() => void downloadSourceManifest()} onCreateAnother={createAnother} t={t} />
      ) : state === "completed-unavailable" ? (
        <section className="account-card research-generation-state research-terminal-state"><RefreshCw size={28} /><p className="section-eyebrow">{t("jobs.statusSucceeded")}</p><h2>{t("research.completedLoadError")}</h2><p>{t("research.completedLoadHint")}</p><div className="research-result-actions"><button className="primary-button" onClick={() => void retryCompleted()} disabled={retryingCompleted}>{retryingCompleted ? t("research.working") : t("research.retry")}</button><Link className="secondary-button" href="/assets">{t("research.openAssets")}</Link><button className="secondary-button" onClick={createAnother}><RefreshCw size={15} /> {t("research.createAnother")}</button></div></section>
      ) : (
        <ResearchProgressView current={current} statusKey={statusKey} progress={progress} error={error} working={working} onCancel={() => void cancel()} t={t} />
      )}
      <p className="research-studio-footnote">{t("research.safetyNote")}</p>
    </div>
  );
}

function ResearchProgressView({ current, statusKey, progress, error, working, onCancel, t }: { current: GenerationJob; statusKey: string; progress: number; error: string; working: boolean; onCancel: () => void; t: Translate }) {
  return <section className="account-card research-generation-state research-progress-state" aria-live="polite"><div className="research-progress-topline"><div className="research-progress-icon"><LoaderCircle size={24} aria-hidden="true" /></div><div><p className="section-eyebrow">{t("research.progressEyebrow")}</p><h2>{t(`jobs.status${statusKey}`)}</h2></div></div><p className="research-progress-copy">{t("research.progressText")}</p><div className="research-job-status-line"><span className={`research-job-dot research-job-dot-${current.status.toLowerCase()}`} aria-hidden="true" /><strong>{t(`jobs.status${statusKey}`)}</strong><span>{t("research.jobProgress")}</span><b>{progress}%</b></div><AccessibleProgressBar className="generation-progress-track" label={t("jobs.progress")} value={progress} />{error && <div className="form-error" role="alert"><XCircle size={15} /> {error}</div>}{canCancelResearchJob(current) && <button className="secondary-button generation-cancel-button" onClick={onCancel} disabled={working}><XCircle size={15} /> {t("research.cancel")}</button>}</section>;
}

export function ResearchResultView({ result, downloadability = null, sourcesLoadStatus, onRetrySources, working, downloadingRepresentationId = null, downloadError, onDownload, onExport, onCreateAnother, t }: { result: ResearchJobResult; sourcesLoadStatus: ResearchSourcesLoadStatus; onRetrySources: () => void; working: boolean; downloadError: string; onDownload: (id: string, name: string) => void; onExport: () => void; onCreateAnother: () => void; t: Translate; downloadability?: StudioRepresentationAvailabilityFacts | null; downloadingRepresentationId?: string | null }) {
  const sources = result.sources ?? [];
  // Only the report renditions the Research result advertises are download controls, and only
  // for as long as the API says their stored file is Ready. The gate runs after the type filter
  // so a withheld PDF never disturbs the ready DOCX beside it, and the sources-CSV export keeps
  // its own route (it is not a representation download).
  const advertisedRepresentations = (result.representations ?? []).filter((representation) => ["docx", "pdf"].includes(representation.type));
  const downloadableRepresentations = filterStudioDownloadableRepresentations(advertisedRepresentations, downloadability);
  return <section className="research-report-shell" aria-live="polite" aria-labelledby="research-result-title">
    <div className="research-result-heading"><div><p className="section-eyebrow">{t("research.resultEyebrow")}</p><h2 id="research-result-title">{result.title || t("research.resultTitle")}</h2>{result.subtitle && <p className="research-report-subtitle">{result.subtitle}</p>}</div><span className="form-success"><CheckCircle2 size={16} /> {t("research.savedToAssets")}</span></div>
    <div className="research-result-meta"><span>{t("research.sourceCount", { count: String(result.sourceCount ?? sources.length) })}</span><span>·</span><span>{t("research.references")}</span></div>
    <div className="research-report-layout">
      <article className="research-report-content">
        {result.executiveSummary && <section className="research-summary"><p className="research-section-kicker">{t("research.executiveSummary")}</p><p>{result.executiveSummary}</p></section>}
        {result.keyFindings?.length ? <section className="research-findings"><div className="research-section-heading"><p className="research-section-kicker">{t("research.keyFindings")}</p><span>{result.keyFindings.length}</span></div>{result.keyFindings.slice(0, 8).map((block, index) => <ResearchBlock key={index} block={block} />)}</section> : null}
        {result.sections?.slice(0, 8).map((section) => <section className="research-report-section" key={section.heading}><h3>{section.heading}</h3>{section.blocks.slice(0, 8).map((block, index) => <ResearchBlock key={index} block={block} />)}</section>)}
        {result.conclusion && <section className="research-conclusion"><p className="research-section-kicker">{t("research.conclusion")}</p><p>{result.conclusion}</p></section>}
      </article>
      <aside className="research-evidence-rail"><ResearchSourcesPanel sources={sources} load={sourcesLoadStatus} onRetry={onRetrySources} t={t} /></aside>
    </div>
    <details className="research-mobile-sources"><summary><span>{t("research.sourcesTitle")}</span><strong>{sources.length}</strong></summary><ResearchSourcesPanel sources={sources} load={sourcesLoadStatus} onRetry={onRetrySources} t={t} /></details>
    {downloadError && <div className="form-error" role="alert"><XCircle size={15} /> {downloadError}</div>}
    <div className="research-result-actions">
      {downloadableRepresentations.map((representation) => (
        <button
          className="secondary-button"
          key={representation.id}
          type="button"
          onClick={() => onDownload(representation.id, representation.fileName)}
          disabled={working}
          aria-label={`${t("document.downloadLabel")} ${representation.type.toUpperCase()}`}
          aria-busy={downloadingRepresentationId === representation.id}
        >
          <Download size={15} /> {representation.type.toUpperCase()}
        </button>
      ))}
      {downloadableRepresentations.length === 0 && <span className="research-no-downloads">{t("research.noDownloads")}</span>}
      <button className="secondary-button" type="button" onClick={onExport} disabled={working}><Download size={15} /> {t("research.references")} CSV</button>
      <Link className="secondary-button" href="/assets">{t("research.openAssets")}</Link>
      <button className="primary-button" onClick={onCreateAnother}><RefreshCw size={15} /> {t("research.createAnother")}</button>
    </div>
  </section>;
}

/**
 * Render-boundary mirror of the server-side citation policy (apps/api/Research/
 * ResearchCitationUrlPolicy.cs, pinned by ResearchCitationUrlIngestTests.cs). A stored
 * locator such as "https://taslim.ai:secret@evil.example/report" names one host in the
 * prefix the reader checks while the browser navigates to the authority after the "@".
 * The ingest policy rejects that shape, but persisted rows reach this view verbatim
 * from the detail endpoint and were never backfilled, so the evidence rail must fail
 * closed on the click itself: absolute http(s), a host, and no "@" below the authority.
 * An "@" in the path, query or fragment is a legitimate locator and stays clickable.
 */
export function isSafeCitationLocator(value: string | null) {
  if (!value || !isSafeExternalUrl(value)) return false;
  const locator = value.replace(/[\t\n\r]/g, "").trim();
  try {
    const url = new URL(locator);
    if (!url.hostname) return false;
    const authority = locator.slice(url.protocol.length).replace(/^\/\//, "").split(/[/?#\\]/, 1)[0] ?? "";
    return !authority.includes("@");
  } catch { return false; }
}

export function EvidenceRail({ sources, t }: { sources: ResearchSource[]; t: Translate }) {
  return <div className="research-evidence-panel"><div className="research-sources-heading"><div><p className="research-section-kicker">{t("research.evidenceRail")}</p><h3>{t("research.sourcesTitle")}</h3></div><span>{sources.length}</span></div>{sources.length === 0 ? <p className="research-no-evidence">{t("research.noSources")}</p> : sources.map((source) => <article className="research-source-card" key={source.citationId}><div className="research-source-card-heading"><span className="research-citation">[{source.citationId}]</span><div><h4>{source.title}</h4><small>{source.publisher || source.domain} · {source.sourceType}</small></div>{isSafeCitationLocator(source.url) ? <a href={source.url ?? undefined} target="_blank" rel="noreferrer" aria-label={`${t("research.openSource")} ${source.citationId}: ${source.title}`}><ExternalLink size={15} /></a> : null}</div>{source.snippet && <p>{source.snippet}</p>}{source.evidence?.slice(0, 3).map((evidence, index) => <div className="research-evidence" key={`${source.citationId}-${index}`}><strong>{evidence.topic || t("research.evidence")}</strong><span>{evidence.excerpt}</span></div>)}</article>)}</div>;
}

function RecentResearch({ assets, loading, locale, t }: { assets: Asset[]; loading: boolean; locale: string; t: Translate }) {
  return <section className="account-card research-recent-card"><div className="research-recent-heading"><div><p className="research-section-kicker">{t("research.recentEyebrow")}</p><h2>{t("research.recentTitle")}</h2></div><FolderOpen size={18} /></div><p className="research-recent-description">{t("research.recentDescription")}</p>{loading ? <p className="research-recent-empty">{t("research.loadingSources")}</p> : assets.length === 0 ? <p className="research-recent-empty">{t("research.recentEmpty")}</p> : <div className="research-recent-list">{assets.map((asset) => <Link className="research-recent-item" href={`/assets?search=${encodeURIComponent(asset.name)}`} key={asset.id}><span className="research-recent-icon"><FileText size={15} /></span><span><strong>{asset.name}</strong><small>{asset.projectName || t("research.workspaceReport")} · {formatAssetDate(asset.createdAt, locale)}</small></span><ArrowUpRight size={15} /></Link>)}</div>}</section>;
}

function formatAssetDate(value: string, locale: string) {
  const date = new Date(value);
  return Number.isNaN(date.getTime()) ? value : new Intl.DateTimeFormat(localeTag(locale), { month: "short", day: "numeric", year: "numeric" }).format(date);
}

function ResearchBlock({ block }: { block: { type: string; text?: string | null; items?: string[] | null; rows?: { cells: string[] }[] | null; citationIds?: string[] } }) {
  return <div className={`research-report-block research-report-block-${block.type}`}>
    {block.text && <p>{block.text}</p>}
    {block.items?.length ? <ul>{block.items.slice(0, 8).map((item) => <li key={item}>{item}</li>)}</ul> : null}
    {block.rows?.length ? <div className="research-report-table">{block.rows.slice(0, 8).map((row, index) => <div key={index}>{row.cells.map((cell) => <span key={cell}>{cell}</span>)}</div>)}</div> : null}
    {block.citationIds?.length ? <div className="research-citation-list">{block.citationIds.map((citation) => <span key={citation}>[{citation}]</span>)}</div> : null}
  </div>;
}

/**
 * Evidence panel for a finished report. It keeps the three zero-source conditions apart:
 * a ledger still loading, a ledger whose retrieval failed (localized, with a retry that
 * never touches the saved report), and a genuine no-citation report with its own copy.
 * The picker's "no ready source files" message is not reused here: on the results page it
 * misreads as a file-attachment problem, and on a failed ledger fetch it reports an error
 * as a terminal empty state.
 */
export function ResearchSourcesPanel({ sources, load, onRetry, t }: { sources: ResearchSource[]; load: ResearchSourcesLoadStatus; onRetry: () => void; t: Translate }) {
  const status = researchSourcesPanelStatus(load, sources.length);
  if (status === "populated") return <EvidenceRail sources={sources} t={t} />;
  if (status === "loading") return <p className="research-no-evidence" role="status">{t("research.loadingEvidence")}</p>;
  if (status === "error") return <div role="status"><div className="form-error"><XCircle size={15} /> {t("research.sourcesLoadError")}</div><p className="research-no-evidence">{t("research.sourcesLoadErrorHint")}</p><button className="secondary-button" type="button" onClick={onRetry}><RefreshCw size={15} /> {t("research.retrySources")}</button></div>;
  return <div role="status"><p className="research-no-evidence">{t("research.emptyEvidence")}</p><p className="research-no-evidence">{t("research.emptyEvidenceHint")}</p></div>;
}
