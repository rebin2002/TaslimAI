import type { Asset, GenerationJob, SocialJobResult, SocialPost, StoredFile } from "./api";
import { requestId } from "./api";

const terminalStatuses = new Set(["Succeeded", "Failed", "Cancelled"]);
const socialPlatforms = new Set(["instagram", "facebook", "linkedin", "x", "tiktok", "multi"]);
const socialTypes = new Set(["auto", "announcement", "product_launch", "promotion", "educational", "thought_leadership", "company_update", "event", "community", "general"]);
const socialTones = new Set(["professional", "friendly", "persuasive", "educational", "playful", "concise", "thoughtful"]);
const socialLanguages = new Set(["auto", "en", "ar", "ku"]);
const activeJobStoragePrefix = "taslim:social-generation:";
const draftStoragePrefix = "taslim:social-draft:";
export type SocialStudioState = "compose" | "pending" | "queued" | "running" | "succeeded" | "completed-unavailable" | "failed" | "cancelled";
export type SocialPreviewPlatform = "instagram" | "facebook" | "linkedin" | "x" | "tiktok" | "multi";
export type SocialStudioDraft = {
  projectId: string;
  selectedFiles: string[];
  selectedAssets: string[];
  prompt: string;
  socialType: string;
  platform: string;
  tone: string;
  language: string;
  audience: string;
  brandVoice: string;
  callToAction: string;
  includeHashtags: boolean;
  includeEmojis: boolean;
  generateVariants: boolean;
};

export function socialActiveJobStorageKey(workspaceId: string) { return `${activeJobStoragePrefix}${workspaceId}`; }
export function readSocialActiveJobId(workspaceId: string) {
  if (typeof window === "undefined") return null;
  try {
    const jobId = window.sessionStorage.getItem(socialActiveJobStorageKey(workspaceId));
    return jobId?.trim() || null;
  } catch {
    return null;
  }
}
export function persistSocialActiveJobId(workspaceId: string, jobId: string) {
  if (typeof window === "undefined" || !jobId.trim()) return;
  try { window.sessionStorage.setItem(socialActiveJobStorageKey(workspaceId), jobId); } catch { /* Storage may be unavailable. */ }
}
export function clearSocialActiveJobId(workspaceId: string) {
  if (typeof window === "undefined") return;
  try { window.sessionStorage.removeItem(socialActiveJobStorageKey(workspaceId)); } catch { /* Storage may be unavailable. */ }
}

function submissionStorageKey(accountId: string, workspaceId: string) {
  return `taslim:social-submission:${encodeURIComponent(accountId)}:${encodeURIComponent(workspaceId)}`;
}

function readSocialSubmission(storageKey: string): { digest: string; key: string } | null {
  try {
    const previous = JSON.parse(window.sessionStorage.getItem(storageKey) ?? "null");
    return typeof previous?.digest === "string" && typeof previous.key === "string"
      && previous.key.length > 0 && previous.key.length <= 80 ? previous : null;
  } catch { return null; }
}

// The tab can recover an unanswered create after reload without storing another copy of the brief.
export async function socialSubmissionKey(accountId: string, workspaceId: string, payload: string, isCurrent: () => boolean) {
  const freshKey = requestId();
  try {
    const bytes = await crypto.subtle.digest("SHA-256", new TextEncoder().encode(payload));
    if (!isCurrent()) return freshKey;
    const digest = Array.from(new Uint8Array(bytes), (byte) => byte.toString(16).padStart(2, "0")).join("");
    const storageKey = submissionStorageKey(accountId, workspaceId);
    const previous = readSocialSubmission(storageKey);
    if (previous?.digest === digest) return previous.key;
    window.sessionStorage.setItem(storageKey, JSON.stringify({ digest, key: freshKey }));
  } catch { /* The mounted form still retains its key when tab storage is unavailable. */ }
  return freshKey;
}

export function clearSocialSubmission(accountId: string, workspaceId: string, key: string) {
  try {
    const storageKey = submissionStorageKey(accountId, workspaceId);
    if (readSocialSubmission(storageKey)?.key === key)
      window.sessionStorage.removeItem(storageKey);
  } catch { /* Storage may be unavailable. */ }
}

export function isSocialJobForWorkspace(job: GenerationJob | null, workspaceId: string | null | undefined) {
  return !!job && !!workspaceId && job.workspaceId === workspaceId && typeof job.jobType === "string" && job.jobType.trim().toLowerCase() === "social.generate";
}
export function socialDraftStorageKey(workspaceId: string) { return `${draftStoragePrefix}${workspaceId}`; }
export function readSocialDraft(workspaceId: string): SocialStudioDraft | null {
  if (typeof window === "undefined") return null;
  try {
    const raw = window.sessionStorage.getItem(socialDraftStorageKey(workspaceId));
    if (!raw) return null;
    const parsed: unknown = JSON.parse(raw);
    if (!isRecord(parsed)) return null;
    return normalizeSocialDraft(parsed);
  } catch {
    return null;
  }
}
export function persistSocialDraft(workspaceId: string, draft: SocialStudioDraft) {
  if (typeof window === "undefined") return;
  try { window.sessionStorage.setItem(socialDraftStorageKey(workspaceId), JSON.stringify(normalizeSocialDraft(draft))); } catch { /* Storage may be unavailable. */ }
}
export function clearSocialDraft(workspaceId: string) {
  if (typeof window === "undefined") return;
  try { window.sessionStorage.removeItem(socialDraftStorageKey(workspaceId)); } catch { /* Storage may be unavailable. */ }
}

export function isSocialTerminal(job: GenerationJob | null) { return !!job && terminalStatuses.has(job.status); }
export function shouldPollSocialJob(job: GenerationJob | null) { return !!job && !isSocialTerminal(job); }
export function nextSocialPollDelay(job: GenerationJob | null, retryAttempt = 0) { return shouldPollSocialJob(job) ? Math.min(700 * Math.max(1, retryAttempt + 1), 2_800) : null; }
export function nextSocialRestoreDelay(retryAttempt = 0) { return retryAttempt <= 0 ? 0 : Math.min(700 * 2 ** Math.min(retryAttempt - 1, 4), 8_000); }
export function canCancelSocialJob(job: GenerationJob | null) { return !!job && ["Pending", "Queued", "Running"].includes(job.status) && !job.cancellationRequested; }
export function displaySocialProgress(job: GenerationJob | null) { if (!job) return 0; const progress = Math.max(0, Math.min(100, job.progressPercent)); return isSocialTerminal(job) ? progress : Math.min(progress, 99); }
export function normalizeSocialPreviewPlatform(platform: string | undefined): SocialPreviewPlatform {
  const normalized = platform?.trim().toLowerCase() ?? "";
  return socialPlatforms.has(normalized) ? normalized as SocialPreviewPlatform : "multi";
}
export function socialStudioState(job: GenerationJob | null, result: SocialJobResult | null): SocialStudioState {
  if (!job) return "compose";
  if (job.status === "Pending") return "pending";
  if (job.status === "Queued") return "queued";
  if (job.status === "Running") return "running";
  if (job.status === "Failed") return "failed";
  if (job.status === "Cancelled") return "cancelled";
  return result?.assetId && result.posts?.length ? "succeeded" : "completed-unavailable";
}
function isRecord(value: unknown): value is Record<string, unknown> { return typeof value === "object" && value !== null; }
function nonEmptyString(value: unknown): value is string { return typeof value === "string" && value.trim().length > 0; }
function boundedString(value: unknown, maxLength: number) { return typeof value === "string" ? value.slice(0, maxLength) : ""; }
function boundedIds(value: unknown, maxLength: number) { return Array.isArray(value) ? value.filter(nonEmptyString).map((id) => id.trim()).slice(0, maxLength) : []; }
function allowedDraftValue(value: unknown, allowed: Set<string>, fallback: string) {
  const normalized = typeof value === "string" ? value.trim().toLowerCase() : "";
  return allowed.has(normalized) ? normalized : fallback;
}
function normalizeSocialDraft(value: Record<string, unknown>): SocialStudioDraft {
  return {
    projectId: boundedString(value.projectId, 100),
    selectedFiles: boundedIds(value.selectedFiles, 5),
    selectedAssets: boundedIds(value.selectedAssets, 8),
    prompt: boundedString(value.prompt, 6000),
    socialType: allowedDraftValue(value.socialType, socialTypes, "auto"),
    platform: allowedDraftValue(value.platform, socialPlatforms, "multi"),
    tone: allowedDraftValue(value.tone, socialTones, "professional"),
    language: allowedDraftValue(value.language, socialLanguages, "auto"),
    audience: boundedString(value.audience, 400),
    brandVoice: boundedString(value.brandVoice, 1000),
    callToAction: boundedString(value.callToAction, 400),
    includeHashtags: value.includeHashtags !== false,
    includeEmojis: value.includeEmojis === true,
    generateVariants: value.generateVariants !== false,
  };
}
function parsePosts(value: unknown): SocialPost[] {
  if (!Array.isArray(value)) return [];
  return value.flatMap((post) => {
    if (!isRecord(post) || typeof post.order !== "number" || !nonEmptyString(post.hook) || !nonEmptyString(post.body)) return [];
    return [{ order: post.order, hook: post.hook, body: post.body, callToAction: typeof post.callToAction === "string" ? post.callToAction : null, hashtags: Array.isArray(post.hashtags) ? post.hashtags.filter(nonEmptyString).slice(0, 12) : [], altText: typeof post.altText === "string" ? post.altText : null, visualDirection: typeof post.visualDirection === "string" ? post.visualDirection : null, assetRefs: Array.isArray(post.assetRefs) ? post.assetRefs.filter(nonEmptyString).slice(0, 8) : [] }];
  });
}
export function parseSocialJobResult(job: GenerationJob | null): SocialJobResult | null {
  if (!job?.resultJson) return null;
  try {
    const parsed: unknown = JSON.parse(job.resultJson);
    if (!isRecord(parsed)) return null;
    return { assetId: nonEmptyString(parsed.assetId) ? parsed.assetId : undefined, socialType: typeof parsed.socialType === "string" ? parsed.socialType : undefined, platform: typeof parsed.platform === "string" ? parsed.platform : undefined, title: typeof parsed.title === "string" ? parsed.title : undefined, language: typeof parsed.language === "string" ? parsed.language : undefined, postCount: typeof parsed.postCount === "number" ? parsed.postCount : undefined, posts: parsePosts(parsed.posts) };
  } catch { return null; }
}
export function isSocialSourceReady(file: StoredFile) {
  // The API generation boundary additionally rejects sources whose ExtractedText is
  // null or whitespace, so a source the API reports as having no extracted text must
  // never be presented as selectable and then deterministically fail generation.
  // `undefined` (field omitted by older callers) preserves the previous behaviour.
  const knownExtractionLength: number | null | undefined = file.extractedTextLength;
  return [".pdf", ".docx", ".txt", ".md", ".csv", ".xlsx"].includes(file.extension.toLowerCase()) && file.status === "Ready" && file.textExtractionStatus === "Ready" && (knownExtractionLength === undefined || (knownExtractionLength !== null && knownExtractionLength > 0));
}
export function isSocialAssetSelectable(asset: Asset) { return asset.status === "Active" && asset.hasFile && ["image", "document", "presentation", "research", "social"].includes(asset.assetType); }
export function formatSocialPostForCopy(post: SocialPost) { return [post.hook, post.body, post.callToAction, post.hashtags?.join(" ")].filter((value) => typeof value === "string" && value.trim()).join("\n\n"); }
