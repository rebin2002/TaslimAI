"use client";

import Link from "next/link";
import { useSearchParams } from "next/navigation";
import { useCallback, useEffect, useRef, useState } from "react";
import { Check, CheckCircle2, Copy, FileText, Image as ImageIcon, LoaderCircle, RefreshCw, Share2, ShieldCheck, Sparkles, WandSparkles, XCircle } from "lucide-react";
import { useAuth } from "@/components/AuthProvider";
import { useLocale } from "@/components/LocaleProvider";
import { ApiError, api, type Asset, type GenerationJob, type GenerationRetryQuote, type Project, type SocialJobResult, type SocialPost, type StoredFile } from "@/lib/api";
import { canCancelSocialJob, clearSocialActiveJobId, clearSocialDraft, displaySocialProgress, formatSocialPostForCopy, isSocialAssetSelectable, isSocialJobForWorkspace, isSocialSourceReady, nextSocialPollDelay, nextSocialRestoreDelay, normalizeSocialPreviewPlatform, parseSocialJobResult, persistSocialActiveJobId, persistSocialDraft, readSocialActiveJobId, readSocialDraft, shouldPollSocialJob, socialStudioState, type SocialPreviewPlatform } from "@/lib/socialStudioState";

const extensions = [".pdf", ".docx", ".txt", ".md", ".csv", ".xlsx"];
type Language = "auto" | "en" | "ar" | "ku";
type Platform = SocialPreviewPlatform;
type SocialType = "auto" | "announcement" | "product_launch" | "promotion" | "educational" | "thought_leadership" | "company_update" | "event" | "community" | "general";
type Tone = "professional" | "friendly" | "persuasive" | "educational" | "playful" | "concise" | "thoughtful";

function socialRetryIdempotencyKey(jobId: string) { return `taslim-social-retry-${jobId}`; }

function formatRetryProviderCost(amount: number | null, currency: string, locale: string, t: (key: string) => string) {
  if (amount === null || !Number.isFinite(amount)) return t("social.retryCostUnknown");
  try { return new Intl.NumberFormat(locale, { style: "currency", currency }).format(amount); }
  catch { return `${amount.toFixed(2)} ${currency}`; }
}

type SocialCopy = {
  draftOnly: string;
  noPublish: string;
  noSchedule: string;
  noCredentials: string;
  preview: string;
  notPublished: string;
  variant: string;
  caption: string;
  visualDirection: string;
  hashtags: string;
  reviewHint: string;
  startHint: string;
  briefLabel: string;
  sourceLabel: string;
  selected: string;
};

const socialCopy: Record<"en" | "ar" | "ku", SocialCopy> = {
  en: {
    draftOnly: "Draft workspace",
    noPublish: "No publishing",
    noSchedule: "No scheduling",
    noCredentials: "No social credentials",
    preview: "Preview, not a live post",
    notPublished: "Not published",
    variant: "Variant",
    caption: "Caption",
    visualDirection: "Visual direction",
    hashtags: "Hashtags",
    reviewHint: "Compare the copy, CTA, and visual direction before you take it anywhere.",
    startHint: "Your generated variants will appear here as clean, mobile-ready drafts.",
    briefLabel: "Campaign brief",
    sourceLabel: "Context & assets",
    selected: "selected",
  },
  ar: {
    draftOnly: "مساحة مسودات",
    noPublish: "لا يوجد نشر",
    noSchedule: "لا توجد جدولة",
    noCredentials: "لا توجد بيانات دخول اجتماعية",
    preview: "معاينة وليست منشورًا مباشرًا",
    notPublished: "لم يتم النشر",
    variant: "النسخة",
    caption: "التعليق",
    visualDirection: "التوجيه البصري",
    hashtags: "الوسوم",
    reviewHint: "قارن النص والدعوة والتوجيه البصري قبل استخدامه في أي مكان.",
    startHint: "ستظهر النسخ المنشأة هنا كمسودات واضحة ومناسبة للهاتف.",
    briefLabel: "موجز الحملة",
    sourceLabel: "السياق والأصول",
    selected: "محدد",
  },
  ku: {
    draftOnly: "شوێنی ڕەشنووس",
    noPublish: "بڵاوکردنەوە نییە",
    noSchedule: "خشتەکردن نییە",
    noCredentials: "زانیاری چوونەژوورەوەی سۆشیال نییە",
    preview: "پێشبینینە، پۆستی ڕاستەوخۆ نییە",
    notPublished: "بڵاونەکراوەتەوە",
    variant: "وەشان",
    caption: "دەقی پۆست",
    visualDirection: "ڕێنمایی بینراوی",
    hashtags: "هاشتاگەکان",
    reviewHint: "دەق، بانگەشە و ڕێنمایی بینراوی بەراورد بکە پێش ئەوەی لە شوێنێکی تر بەکاری بهێنیت.",
    startHint: "وەشانە دروستکراوەکان لێرە وەک ڕەشنووسی پاک و گونجاو بۆ مۆبایل دەردەکەون.",
    briefLabel: "کورتەی کەمپەین",
    sourceLabel: "کۆنتێکست و ئاسێتەکان",
    selected: "هەڵبژێردراو",
  },
};

const platformValues: Platform[] = ["multi", "instagram", "facebook", "linkedin", "x", "tiktok"];
const socialTypes: SocialType[] = ["auto", "announcement", "product_launch", "promotion", "educational", "thought_leadership", "company_update", "event", "community", "general"];
const tones: Tone[] = ["professional", "friendly", "persuasive", "educational", "playful", "concise", "thoughtful"];

export function SocialStudioView() {
  const { workspace, user } = useAuth();
  const { t, locale } = useLocale();
  const copy = socialCopy[locale];
  const searchParams = useSearchParams();
  const workspaceId = workspace?.id ?? null;
  const accountId = user?.id ?? null;
  const [projects, setProjects] = useState<Project[]>([]);
  const [files, setFiles] = useState<StoredFile[]>([]);
  const [assets, setAssets] = useState<Asset[]>([]);
  const [projectId, setProjectId] = useState(() => searchParams.get("projectId") ?? "");
  const [selectedFiles, setSelectedFiles] = useState<string[]>([]);
  const [selectedAssets, setSelectedAssets] = useState<string[]>([]);
  const [prompt, setPrompt] = useState("");
  const [socialType, setSocialType] = useState<SocialType>("auto");
  const [platform, setPlatform] = useState<Platform>("multi");
  const [tone, setTone] = useState<Tone>("professional");
  const [language, setLanguage] = useState<Language>("auto");
  const [audience, setAudience] = useState("");
  const [brandVoice, setBrandVoice] = useState("");
  const [callToAction, setCallToAction] = useState("");
  const [includeHashtags, setIncludeHashtags] = useState(true);
  const [includeEmojis, setIncludeEmojis] = useState(false);
  const [generateVariants, setGenerateVariants] = useState(true);
  const [current, setCurrent] = useState<GenerationJob | null>(null);
  const [loadingInputs, setLoadingInputs] = useState(true);
  const [working, setWorking] = useState(false);
  const [retryQuote, setRetryQuote] = useState<GenerationRetryQuote | null>(null);
  const [retryQuoteLoading, setRetryQuoteLoading] = useState(false);
  const [retrySubmitting, setRetrySubmitting] = useState(false);
  const [retryError, setRetryError] = useState("");
  const [pollRetry, setPollRetry] = useState(0);
  const [error, setError] = useState("");
  const [inputsError, setInputsError] = useState(false);
  const [restoreRetry, setRestoreRetry] = useState(0);
  const [restoreError, setRestoreError] = useState("");
  const [copyState, setCopyState] = useState("");
  const restoreJobId = useRef<string | null>(null);
  const retryInFlightJobId = useRef<string | null>(null);
  const workspaceIdRef = useRef<string | null>(workspaceId);
  const accountIdRef = useRef<string | null>(accountId);
  // Counts session replacements. A workspace id cannot identify a session: leaving a workspace and
  // returning to it reuses the same id, so requests started by the replaced session would still
  // match an id comparison. Every identity change advances this counter.
  const sessionGeneration = useRef(0);
  const initializedDraftWorkspace = useRef<string | null>(null);
  const skipNextDraftSave = useRef(false);
  const inputsRequest = useRef(0);

  const loadInputs = useCallback(async () => {
    const request = ++inputsRequest.current;
    if (!workspace) return;
    setLoadingInputs(true);
    try {
      const [active, archived, available, assetList] = await Promise.all([api.listProjects(workspace.id, "Active"), api.listProjects(workspace.id, "Archived"), api.listFiles(workspace.id), api.listAssets(workspace.id, { status: "Active", page: 1, pageSize: 100 })]);
      if (request !== inputsRequest.current) return;
      const nextProjects = [...active, ...archived];
      const nextFiles = available.filter((file) => extensions.includes(file.extension.toLowerCase()));
      const nextAssets = assetList.items.filter(isSocialAssetSelectable);
      setProjects(nextProjects);
      setFiles(nextFiles);
      setAssets(nextAssets);
      setProjectId((value) => nextProjects.some((project) => project.id === value) ? value : "");
      setSelectedFiles((value) => value.filter((id) => nextFiles.some((file) => file.id === id && isSocialSourceReady(file))));
      setSelectedAssets((value) => value.filter((id) => nextAssets.some((asset) => asset.id === id)));
      setInputsError(false);
    } catch {
      if (request !== inputsRequest.current) return;
      setProjects([]); setFiles([]); setAssets([]); setInputsError(true);
    } finally {
      if (request === inputsRequest.current) setLoadingInputs(false);
    }
  }, [workspace]);

  // Synchronize authenticated workspace choices into the form.
  // eslint-disable-next-line react-hooks/set-state-in-effect
  useEffect(() => { void loadInputs(); }, [loadInputs]);
  // A workspace switch must not retain or reintroduce a job from the previous workspace.
  useEffect(() => {
    const previousWorkspaceId = workspaceIdRef.current;
    const previousAccountId = accountIdRef.current;
    workspaceIdRef.current = workspaceId;
    accountIdRef.current = accountId;
    if (previousWorkspaceId === workspaceId && previousAccountId === accountId) return;
    sessionGeneration.current += 1;
    restoreJobId.current = null;
    setCurrent(null);
    setProjects([]);
    setFiles([]);
    setAssets([]);
    setSelectedFiles([]);
    setSelectedAssets([]);
    setProjectId("");
    setInputsError(false);
    setPrompt("");
    setSocialType("auto");
    setPlatform("multi");
    setTone("professional");
    setLanguage("auto");
    setAudience("");
    setBrandVoice("");
    setCallToAction("");
    setIncludeHashtags(true);
    setIncludeEmojis(false);
    setGenerateVariants(true);
    setPollRetry(0);
    setWorking(false);
    setRetryQuote(null);
    setRetryQuoteLoading(false);
    setRetrySubmitting(false);
    retryInFlightJobId.current = null;
    setRetryError("");
    setError("");
    setRestoreError("");
    setRestoreRetry(0);
    setCopyState("");
  }, [workspaceId, accountId]);
  // Hydrate the workspace-scoped draft after authentication/workspace changes.
  useEffect(() => {
    const workspaceId = workspace?.id ?? null;
    if (!workspaceId) {
      initializedDraftWorkspace.current = null;
      return;
    }
    initializedDraftWorkspace.current = workspaceId;
    skipNextDraftSave.current = true;
    restoreJobId.current = null;
    const draft = readSocialDraft(workspaceId);
    // eslint-disable-next-line react-hooks/set-state-in-effect
    setCurrent(null);
    setSelectedFiles(draft?.selectedFiles ?? []);
    setSelectedAssets(draft?.selectedAssets ?? []);
    setPrompt(draft?.prompt ?? "");
    setSocialType((draft?.socialType as SocialType | undefined) ?? "auto");
    setPlatform((draft?.platform as Platform | undefined) ?? "multi");
    setTone((draft?.tone as Tone | undefined) ?? "professional");
    setLanguage((draft?.language as Language | undefined) ?? "auto");
    setAudience(draft?.audience ?? "");
    setBrandVoice(draft?.brandVoice ?? "");
    setCallToAction(draft?.callToAction ?? "");
    setIncludeHashtags(draft?.includeHashtags ?? true);
    setIncludeEmojis(draft?.includeEmojis ?? false);
    setGenerateVariants(draft?.generateVariants ?? true);
    setProjectId(draft?.projectId || searchParams.get("projectId") || "");
    setError(""); setInputsError(false); setCopyState(""); setPollRetry(0);
  }, [workspace?.id, searchParams]);
  useEffect(() => {
    const workspaceId = workspace?.id;
    if (!workspaceId || initializedDraftWorkspace.current !== workspaceId) return;
    if (skipNextDraftSave.current) {
      skipNextDraftSave.current = false;
      return;
    }
    persistSocialDraft(workspaceId, { projectId, selectedFiles, selectedAssets, prompt, socialType, platform, tone, language, audience, brandVoice, callToAction, includeHashtags, includeEmojis, generateVariants });
  }, [workspace?.id, projectId, selectedFiles, selectedAssets, prompt, socialType, platform, tone, language, audience, brandVoice, callToAction, includeHashtags, includeEmojis, generateVariants]);
  useEffect(() => {
    if (!workspaceId || current) return;
    const storedJobId = readSocialActiveJobId(workspaceId);
    if (!storedJobId) { restoreJobId.current = null; return; }
    if (restoreJobId.current !== storedJobId) {
      restoreJobId.current = storedJobId;
      setRestoreRetry(0);
    }
    let active = true;
    const timer = window.setTimeout(() => {
      void api.getGenerationJob(storedJobId).then((job) => {
        if (!active || restoreJobId.current !== storedJobId) return;
        if (!isSocialJobForWorkspace(job, workspaceId)) {
          clearSocialActiveJobId(workspaceId);
          setRestoreError("");
          return;
        }
        setRestoreError("");
        setCurrent(job);
        setPollRetry(0);
      }).catch((cause) => {
        if (!active || restoreJobId.current !== storedJobId) return;
        if (cause instanceof ApiError && (cause.status === 403 || cause.status === 404)) {
          clearSocialActiveJobId(workspaceId);
          setRestoreError("");
          return;
        }
        setRestoreError(t("social.pollError"));
        setRestoreRetry((attempt) => attempt + 1);
      });
    }, nextSocialRestoreDelay(restoreRetry));
    return () => { active = false; window.clearTimeout(timer); };
  }, [workspaceId, current, restoreRetry, t]);
  useEffect(() => {
    const pollWorkspaceId = workspaceId;
    if (!current || !pollWorkspaceId || !isSocialJobForWorkspace(current, pollWorkspaceId) || !shouldPollSocialJob(current)) return;
    const jobId = current.id;
    let active = true;
    const timer = window.setTimeout(async () => {
      try {
        const next = await api.getGenerationJob(jobId);
        if (!active || workspaceIdRef.current !== pollWorkspaceId) return;
        if (!isSocialJobForWorkspace(next, pollWorkspaceId)) {
          clearSocialActiveJobId(pollWorkspaceId);
          setCurrent(null);
          setPollRetry(0);
          setError(t("social.routeError"));
          return;
        }
        setCurrent(next); setPollRetry(0); setError("");
      }
      catch { if (!active || workspaceIdRef.current !== pollWorkspaceId) return; setPollRetry((attempt) => attempt + 1); setError(t("social.pollError")); }
    }, nextSocialPollDelay(current, pollRetry) ?? 700);
    return () => { active = false; window.clearTimeout(timer); };
  }, [current, pollRetry, t, workspaceId]);

  const retryQuoteJobId = current && ["Failed", "Cancelled"].includes(current.status) && isSocialJobForWorkspace(current, workspaceId) ? current.id : null;
  const retryQuoteWorkspaceId = retryQuoteJobId ? current?.workspaceId ?? null : null;
  useEffect(() => {
    if (!retryQuoteJobId || !retryQuoteWorkspaceId) return;
    const jobId = retryQuoteJobId;
    const requestWorkspaceId = retryQuoteWorkspaceId;
    const requestSession = sessionGeneration.current;
    let active = true;
    void Promise.resolve().then(() => {
      if (!active) return null;
      setRetryQuote(null);
      setRetryError("");
      setRetryQuoteLoading(true);
      return api.getSocialGenerationRetryQuote(jobId);
    }).then((quote) => {
      if (!quote) return;
      if (!active || workspaceIdRef.current !== requestWorkspaceId || sessionGeneration.current !== requestSession) return;
      if (quote.jobId !== jobId || typeof quote.confirmationRequired !== "boolean" || !quote.confirmationToken) throw new Error("Invalid retry quote");
      setRetryQuote(quote);
    }).catch(() => {
      if (!active || workspaceIdRef.current !== requestWorkspaceId || sessionGeneration.current !== requestSession) return;
      setRetryQuote(null);
      setRetryError(t("social.retryQuoteError"));
    }).finally(() => {
      if (active && workspaceIdRef.current === requestWorkspaceId && sessionGeneration.current === requestSession) setRetryQuoteLoading(false);
    });
    return () => { active = false; };
  }, [retryQuoteJobId, retryQuoteWorkspaceId, t]);

  function toggleFile(file: StoredFile) {
    if (!isSocialSourceReady(file)) return;
    setSelectedFiles((value) => value.includes(file.id) ? value.filter((id) => id !== file.id) : value.length >= 5 ? value : [...value, file.id]);
  }
  function toggleAsset(asset: Asset) {
    if (!isSocialAssetSelectable(asset)) return;
    setSelectedAssets((value) => value.includes(asset.id) ? value.filter((id) => id !== asset.id) : value.length >= 8 ? value : [...value, asset.id]);
  }
  async function create(event: React.FormEvent) {
    event.preventDefault();
    if (!workspace || prompt.trim().length < 3) { setError(t("social.required")); return; }
    const requestWorkspaceId = workspace.id;
    restoreJobId.current = null;
    setWorking(true); setError(""); setRestoreError(""); setCopyState("");
    try {
      const job = await api.createSocialGenerationJob({ workspaceId: requestWorkspaceId, projectId: projectId || null, prompt: prompt.trim(), socialType, platform, tone, language, audience: audience.trim() || null, brandVoice: brandVoice.trim() || null, callToAction: callToAction.trim() || null, includeHashtags, includeEmojis, generateVariants, assetIds: selectedAssets, attachmentIds: selectedFiles });
      if (!isSocialJobForWorkspace(job, requestWorkspaceId)) {
        if (workspaceIdRef.current === requestWorkspaceId) setError(t("social.createError"));
        return;
      }
      persistSocialActiveJobId(requestWorkspaceId, job.id);
      if (workspaceIdRef.current !== requestWorkspaceId) return;
      setCurrent(job); setPollRetry(0);
    } catch { if (workspaceIdRef.current === requestWorkspaceId) setError(t("social.createError")); } finally { setWorking(false); }
  }
  async function cancel() {
    const cancelWorkspaceId = workspaceIdRef.current;
    if (!current || !cancelWorkspaceId || !isSocialJobForWorkspace(current, cancelWorkspaceId) || !canCancelSocialJob(current)) return;
    const jobId = current.id;
    // The cancellation belongs to the session that issued it, and every write below settles after
    // awaits. A superseded session may not release the busy lock, report an error, or install a job
    // frame in the session that replaced it: releasing the lock re-enables generation while the new
    // session is still submitting, and an older frame rewinds the status that session is showing.
    const cancelSession = sessionGeneration.current;
    const settledInIssuingSession = () => workspaceIdRef.current === cancelWorkspaceId && sessionGeneration.current === cancelSession;
    setWorking(true); setError("");
    try {
      await api.cancelGenerationJob(jobId);
      const next = await api.getGenerationJob(jobId);
      if (!settledInIssuingSession()) return;
      if (!isSocialJobForWorkspace(next, cancelWorkspaceId)) {
        clearSocialActiveJobId(cancelWorkspaceId);
        setCurrent(null);
        setError(t("social.routeError"));
        return;
      }
      setCurrent(next);
    } catch { if (settledInIssuingSession()) setError(t("social.cancelError")); } finally { if (settledInIssuingSession()) setWorking(false); }
  }
  async function retryFailedJob() {
    const sourceJob = current;
    if (!sourceJob || !retryQuote || retryInFlightJobId.current === sourceJob.id || !["Failed", "Cancelled"].includes(sourceJob.status) || !isSocialJobForWorkspace(sourceJob, workspaceId)) return;
    const jobId = sourceJob.id;
    const requestWorkspaceId = sourceJob.workspaceId;
    const requestSession = sessionGeneration.current;
    retryInFlightJobId.current = jobId;
    setRetrySubmitting(true);
    setRetryError("");
    try {
      const next = await api.retrySocialGenerationJob(jobId, { confirmationToken: retryQuote.confirmationToken, confirmed: retryQuote.confirmationRequired }, socialRetryIdempotencyKey(jobId));
      if (workspaceIdRef.current !== requestWorkspaceId || sessionGeneration.current !== requestSession || retryInFlightJobId.current !== jobId) return;
      if (!isSocialJobForWorkspace(next, requestWorkspaceId)) {
        setRetryQuote(null);
        setRetryError(t("social.retrySubmitError"));
        return;
      }
      persistSocialActiveJobId(requestWorkspaceId, next.id);
      setRetryQuote(null);
      setCurrent(next);
      setPollRetry(0);
    } catch {
      if (workspaceIdRef.current === requestWorkspaceId && sessionGeneration.current === requestSession && retryInFlightJobId.current === jobId) {
        setRetryQuote(null);
        setRetryError(t("social.retrySubmitError"));
      }
    } finally {
      if (retryInFlightJobId.current === jobId) {
        retryInFlightJobId.current = null;
        if (workspaceIdRef.current === requestWorkspaceId && sessionGeneration.current === requestSession) setRetrySubmitting(false);
      }
    }
  }
  async function copyPost(post: SocialPost) {
    try { await navigator.clipboard.writeText(formatSocialPostForCopy(post)); setCopyState(String(post.order)); window.setTimeout(() => setCopyState(""), 1800); }
    catch { setError(t("social.copyError")); }
  }
  function createAnother() { if (retryInFlightJobId.current) return; restoreJobId.current = null; retryInFlightJobId.current = null; if (workspaceIdRef.current) clearSocialActiveJobId(workspaceIdRef.current); if (workspaceIdRef.current) clearSocialDraft(workspaceIdRef.current); setCurrent(null); setRetryQuote(null); setRetryQuoteLoading(false); setRetrySubmitting(false); setRetryError(""); setError(""); setRestoreError(""); setRestoreRetry(0); setCopyState(""); setPollRetry(0); }

  const visibleCurrent = isSocialJobForWorkspace(current, workspaceId) ? current : null;
  const result = parseSocialJobResult(visibleCurrent);
  const state = socialStudioState(visibleCurrent, result);
  const readyFiles = files.filter(isSocialSourceReady);
  const progress = displaySocialProgress(visibleCurrent);
  const statusKey = visibleCurrent?.status ?? "Queued";
  const statusLabel = visibleCurrent ? t(`jobs.status${statusKey}`) : "";
  const statusAnnouncement = !visibleCurrent
    ? ""
    : state === "succeeded" && result
      ? `${t("social.resultTitle")}. ${t("social.savedToAssets")}.`
      : state === "completed-unavailable"
        ? `${t("jobs.statusSucceeded")}. ${t("social.completedLoadError")}`
        : state === "failed"
          ? `${statusLabel}. ${t("social.failedSafe")}`
          : state === "cancelled"
            ? statusLabel
            : t("jobs.progressAnnouncement", { title: visibleCurrent.title || t("social.title"), status: statusLabel, progress: String(progress) });
  return <div className="social-studio-page">
    <div className="social-studio-header">
      <div><p className="section-eyebrow">{t("social.eyebrow")}</p><h1>{t("social.title")}</h1><p>{t("social.subtitle")}</p></div>
      <div className="social-studio-header-tools"><span className="social-draft-badge"><ShieldCheck size={14} /> {copy.draftOnly}</span><span className="social-studio-header-icon"><Share2 size={26} /></span></div>
    </div>
    <p className="sr-only" role="status" aria-live="polite" aria-atomic="true">{statusAnnouncement}</p>
    {!visibleCurrent ? <form className="social-studio-layout" onSubmit={(event) => void create(event)}>
      <section className="account-card social-studio-form-card">
        <div className="social-form-intro"><div className="social-form-intro-mark"><WandSparkles size={17} /></div><div><p className="section-eyebrow">{copy.briefLabel}</p><h2>{t("social.createTitle")}</h2><p>{t("social.createSubtitle")}</p></div></div>
        <label className="social-prompt-field" htmlFor="social-prompt"><span>{t("social.promptLabel")}</span><textarea id="social-prompt" value={prompt} onChange={(event) => setPrompt(event.target.value)} maxLength={6000} placeholder={t("social.promptPlaceholder")} aria-describedby="social-prompt-count" required /><small id="social-prompt-count">{prompt.length}/6000</small></label>
        <div className="social-section-label"><span>01</span><div><strong>{t("social.platform")}</strong><small>{t("social.type")} · {t("social.tone")}</small></div></div>
        <div className="social-control-grid"><label className="field"><span>{t("social.platform")}</span><select value={platform} onChange={(event) => setPlatform(event.target.value as Platform)}>{platformValues.map((value) => <option key={value} value={value}>{t(`social.platform.${value}`)}</option>)}</select></label><label className="field"><span>{t("social.type")}</span><select value={socialType} onChange={(event) => setSocialType(event.target.value as SocialType)}>{socialTypes.map((value) => <option key={value} value={value}>{t(`social.type.${value}`)}</option>)}</select></label><label className="field"><span>{t("social.tone")}</span><select value={tone} onChange={(event) => setTone(event.target.value as Tone)}>{tones.map((value) => <option key={value} value={value}>{t(`social.tone.${value}`)}</option>)}</select></label><label className="field"><span>{t("social.language")}</span><select value={language} onChange={(event) => setLanguage(event.target.value as Language)}><option value="auto">{t("social.language.auto")}</option><option value="en">{t("social.language.en")}</option><option value="ar">{t("social.language.ar")}</option><option value="ku">{t("social.language.ku")}</option></select></label><label className="field social-project-field"><span>{t("social.project")}</span><select value={projectId} onChange={(event) => setProjectId(event.target.value)} disabled={loadingInputs}><option value="">{t("social.noProject")}</option>{projects.map((project) => <option key={project.id} value={project.id}>{project.name}</option>)}</select></label></div>
        <details className="social-advanced"><summary><span>{t("social.advanced")}</span><small>{t("social.audience")}, {t("social.brandVoice")}, {t("social.callToAction")}</small></summary><div className="social-advanced-grid"><label className="field"><span>{t("social.audience")}</span><input value={audience} onChange={(event) => setAudience(event.target.value)} maxLength={400} placeholder={t("social.audiencePlaceholder")} /></label><label className="field"><span>{t("social.brandVoice")}</span><input value={brandVoice} onChange={(event) => setBrandVoice(event.target.value)} maxLength={1000} placeholder={t("social.brandVoicePlaceholder")} /></label><label className="field"><span>{t("social.callToAction")}</span><input value={callToAction} onChange={(event) => setCallToAction(event.target.value)} maxLength={400} placeholder={t("social.callToActionPlaceholder")} /></label><div className="social-checkboxes"><label className="social-checkbox"><input type="checkbox" checked={includeHashtags} onChange={(event) => setIncludeHashtags(event.target.checked)} /> <span>{t("social.includeHashtags")}</span></label><label className="social-checkbox"><input type="checkbox" checked={includeEmojis} onChange={(event) => setIncludeEmojis(event.target.checked)} /> <span>{t("social.includeEmojis")}</span></label><label className="social-checkbox"><input type="checkbox" checked={generateVariants} onChange={(event) => setGenerateVariants(event.target.checked)} /> <span>{t("social.generateVariants")}</span></label></div></div></details>
        <div className="social-section-label"><span>02</span><div><strong>{copy.sourceLabel}</strong><small>{t("social.sourceFilesHint")} · {t("social.assetsHint")}</small></div></div>
        <div className="social-source-columns"><SelectionList title={t("social.sourceFiles")} hint={t("social.sourceFilesHint")} count={`${selectedFiles.length}/5`} loading={loadingInputs} loadingLabel={t("social.loadingInputs")} empty={readyFiles.length === 0 ? t("social.noSourceFiles") : ""}>{readyFiles.map((file) => <label className={`social-selection-option ${selectedFiles.includes(file.id) ? "is-selected" : ""}`} key={file.id}><input type="checkbox" checked={selectedFiles.includes(file.id)} onChange={() => toggleFile(file)} /><FileText size={16} /><span><strong>{file.originalFileName}</strong><small>{file.extension.toUpperCase()} · {Math.ceil(file.sizeBytes / 1024)} KB</small></span></label>)}</SelectionList><SelectionList title={t("social.assets")} hint={t("social.assetsHint")} count={`${selectedAssets.length}/8`} loading={loadingInputs} loadingLabel={t("social.loadingInputs")} empty={assets.length === 0 ? t("social.noAssets") : ""}>{assets.map((asset) => <label className={`social-selection-option ${selectedAssets.includes(asset.id) ? "is-selected" : ""}`} key={asset.id}><input type="checkbox" checked={selectedAssets.includes(asset.id)} onChange={() => toggleAsset(asset)} />{asset.assetType === "image" ? <ImageIcon size={16} /> : <Share2 size={16} />}<span><strong>{asset.name}</strong><small>{t(`assets.type.${asset.assetType}`)}</small></span></label>)}</SelectionList></div>
        {restoreError && <div className="form-error" role="alert"><XCircle size={15} /><span>{restoreError}</span><button className="secondary-button" type="button" onClick={() => { setRestoreRetry(0); setRestoreError(""); }}><RefreshCw size={14} /> {t("social.retry")}</button></div>}{inputsError && <div className="form-error" role="alert"><XCircle size={15} /><span>{t("social.createError")}</span><button className="secondary-button" type="button" onClick={() => void loadInputs()} disabled={loadingInputs}><RefreshCw size={14} /> {t("social.retry")}</button></div>}{error && <div className="form-error" role="alert"><XCircle size={15} /> {error}</div>}<button className="primary-button social-generate-button" type="submit" disabled={working || prompt.trim().length < 3}><Sparkles size={16} /> {working ? t("social.working") : t("social.generate")}<span>{generateVariants ? "· 3" : "· 1"}</span></button>
      </section>
      <aside className="social-compose-rail"><div className="social-guardrail-card"><div className="social-guardrail-icon"><ShieldCheck size={18} /></div><p className="section-eyebrow">{copy.preview}</p><h2>{copy.startHint}</h2><div className="social-guardrail-list"><span><CheckCircle2 size={14} /> {copy.noPublish}</span><span><CheckCircle2 size={14} /> {copy.noSchedule}</span><span><CheckCircle2 size={14} /> {copy.noCredentials}</span></div></div><div className="social-empty-preview"><div className="social-empty-preview-top"><span>{copy.preview}</span><span>{t("social.platform.multi")}</span></div><div className="social-empty-art"><WandSparkles size={22} /></div><div className="social-empty-lines"><i /><i /><i /></div><p>{copy.reviewHint}</p></div><Link className="secondary-button social-asset-link" href="/assets"><ImageIcon size={14} /> {t("social.openAssets")}</Link></aside>
    </form> : state === "failed" || state === "cancelled" ? <section className="account-card social-generation-state social-terminal-state" aria-live="polite"><XCircle size={28} /><p className="section-eyebrow">{t(`jobs.status${statusKey}`)}</p><h2>{visibleCurrent?.errorMessage || t("social.failedSafe")}</h2>
      {retryQuoteLoading && <p role="status">{t("social.retryQuoteLoading")}</p>}
      {retryQuote?.confirmationRequired && <div className="form-error social-retry-cost-warning" role="alert"><strong>{t("social.retryPaidWarning")}</strong><p>{t("social.retryPriorSpend", { amount: formatRetryProviderCost(retryQuote.priorVerifiedProviderSpendUsd, retryQuote.currency, locale, t) })}</p><p>{t("social.retryNextEstimate", { amount: formatRetryProviderCost(retryQuote.estimatedNextAttemptProviderCostUsd, retryQuote.currency, locale, t) })}</p><p>{t("social.retryCostCaveat")}</p></div>}
      {retryError && <div className="form-error" role="alert"><XCircle size={15} /> {retryError}</div>}
      <div className="social-result-actions">{retryQuote && <button className="primary-button" type="button" onClick={() => void retryFailedJob()} disabled={retrySubmitting}>{retrySubmitting ? t("social.retryWorking") : retryQuote.confirmationRequired ? t("social.retryPaidButton") : t("social.retryButton")}</button>}<button className="primary-button" onClick={createAnother} disabled={retrySubmitting}><RefreshCw size={15} /> {t("social.createAnother")}</button><Link className="secondary-button" href="/assets">{t("social.openAssets")}</Link></div>
    </section> : state === "succeeded" && result ? <SocialResult result={result} copy={copy} copyState={copyState} onCopy={(post) => void copyPost(post)} onCreateAnother={createAnother} t={t} /> : state === "completed-unavailable" ? <section className="account-card social-generation-state social-terminal-state"><RefreshCw size={28} /><p className="section-eyebrow">{t("jobs.statusSucceeded")}</p><h2>{t("social.completedLoadError")}</h2><p>{t("social.completedLoadHint")}</p><div className="social-result-actions"><button className="primary-button" onClick={createAnother}><RefreshCw size={15} /> {t("social.createAnother")}</button><Link className="secondary-button" href="/assets">{t("social.openAssets")}</Link></div></section> : <section className="account-card social-generation-state" aria-busy={shouldPollSocialJob(visibleCurrent)}><div className="image-progress-icon"><LoaderCircle size={26} /></div><p className="section-eyebrow">{t("social.progressEyebrow")}</p><h2>{t(`jobs.status${statusKey}`)}</h2><p className="image-progress-copy">{t("social.progressText")}</p><div className="generation-progress-label"><span>{t("jobs.progress")}</span><strong>{progress}%</strong></div><div className="generation-progress-track" role="progressbar" aria-valuemin={0} aria-valuemax={100} aria-valuenow={progress} aria-label={t("jobs.progress")}><span style={{ width: `${progress}%` }} /></div>{error && <div className="form-error" role="alert"><XCircle size={15} /> {error}</div>}{canCancelSocialJob(visibleCurrent) && <button className="secondary-button generation-cancel-button" onClick={() => void cancel()} disabled={working}><XCircle size={15} /> {t("social.cancel")}</button>}</section>}
    <p className="social-studio-footnote"><ShieldCheck size={13} /> {t("social.safetyNote")} · {copy.noSchedule} · {copy.noCredentials}</p>
  </div>;
}

function SelectionList({ title, hint, count, loading, loadingLabel, empty, children }: { title: string; hint: string; count: string; loading: boolean; loadingLabel: string; empty: string; children: React.ReactNode }) {
  return <div className="social-selection-list"><div className="social-selection-heading"><div><h3>{title}</h3><p>{hint}</p></div><strong>{count}</strong></div>{loading ? <p className="usage-empty">{loadingLabel}</p> : empty ? <p className="usage-empty">{empty}</p> : children}</div>;
}

function SocialResult({ result, copy, copyState, onCopy, onCreateAnother, t }: { result: SocialJobResult; copy: SocialCopy; copyState: string; onCopy: (post: SocialPost) => void; onCreateAnother: () => void; t: (key: string, values?: Record<string, string>) => string }) {
  const platform = normalizeSocialPreviewPlatform(result.platform);
  const platformLabel = t(`social.platform.${platform}`);
  const posts = result.posts ?? [];
  return <section className="social-result-shell" aria-labelledby="social-result-title"><div className="social-result-topbar"><div><p className="section-eyebrow">{t("social.resultEyebrow")}</p><h2 id="social-result-title">{result.title || t("social.resultTitle")}</h2><p className="social-result-meta">{t("social.postCount", { count: String(result.postCount ?? posts.length) })} · {platformLabel}</p></div><div className="social-result-status"><CheckCircle2 size={15} /> {t("social.savedToAssets")}</div></div><div className="social-review-banner"><div><strong>{copy.preview}</strong><span>{copy.reviewHint}</span></div><span className="social-not-live"><span className="social-live-dot" /> {copy.notPublished}</span></div><div className={`social-post-list social-post-list-${platform}`}>{posts.map((post) => <article className={`social-post-card social-preview-${platform}`} key={post.order}><div className="social-preview-bar"><span className="social-preview-platform">{platformLabel}</span><span>{copy.variant} {post.order}</span><button className="secondary-button" type="button" onClick={() => onCopy(post)}>{copyState === String(post.order) ? <><Check size={14} /> {t("social.copied")}</> : <><Copy size={14} /> {t("social.copy")}</>}</button></div><div className="social-preview-identity"><span className="social-preview-avatar">T</span><div><strong>{copy.draftOnly}</strong><small>{copy.notPublished}</small></div><span className="social-preview-menu">•••</span></div><div className="social-preview-copy" dir="auto"><p className="social-preview-label">{copy.caption}</p><h3>{post.hook}</h3><p className="social-preview-body">{post.body}</p>{post.callToAction && <div className="social-preview-cta"><span>{t("social.callToAction")}</span><strong dir="auto">{post.callToAction}</strong></div>}{post.hashtags?.length ? <div className="social-preview-hashtags"><span>{copy.hashtags}</span><p>{post.hashtags.join(" ")}</p></div> : null}</div>{post.visualDirection && <div className="social-preview-detail" dir="auto"><span><ImageIcon size={13} /> {copy.visualDirection}</span><p>{post.visualDirection}</p></div>}{post.altText && <details className="social-post-detail"><summary>{t("social.altText")}</summary><p dir="auto">{post.altText}</p></details>}{post.assetRefs?.length ? <small className="social-post-assets">{t("social.usesAssets")}: {post.assetRefs.join(", ")}</small> : null}</article>)}</div><div className="social-result-actions"><Link className="secondary-button" href="/assets">{t("social.openAssets")}</Link><button className="primary-button" onClick={onCreateAnother}><RefreshCw size={15} /> {t("social.createAnother")}</button></div></section>;
}
