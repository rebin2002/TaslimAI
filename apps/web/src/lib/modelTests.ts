import { request } from "./api";
import { API_URL } from "./apiBase";

export type VideoModel = {
  id: string; name: string; provider: string; resolution: string; configured: boolean; perSecond: number;
  promptLimit?: number; actionPerSecond?: number;
};
export type SoraniVoice = "Zana" | "Bahar";
export type SoraniPreview = { track: { voice: SoraniVoice; wav: string; proof: string }; duration: number };
export type ActionOption = {id: string; title: string; revision: string; direction: string};
export type VideoInput = { action?: {movieId:string; revision:string}; sorani?: SoraniPreview["track"]; prompt: string; seconds: number; ratio: string; audio: boolean; models: string[] };
export type Charge = { id: string; estimate: number; reserve: number };
export type Offer = { id: string; token: string; expiresUtc: string; charges: Charge[] };
export type Review = { realism: number; motion: number; adherence: number; audio: number | null; billedUsd: number | null };
export type Diagnostic = {
  status: string; code: string | null; category: string; explanation: string; advice: string;
  billedUsd: number | null; checkedAt: string; canRetry: boolean;
};
export type Clip = {
  voice?: SoraniVoice | null;
  timing?: "adjusted" | "original" | "ready" | "partial" | "review" | "unavailable" | null;
  diagnostic?: Diagnostic | null; canCheck?: boolean; canRetry?: boolean; statementUsd?: number | null;
  id: string; modelKey: string; phase: string; charge: Charge; rating: Review | null;
  elapsedMs: number | null; error: string | null; tokens: number | null; seconds: number | null; usageUsd: number | null;
};
export type Comparison = {
  action?: boolean;
  id: string; startedAt: string; seconds: number; ratio: string; audio: boolean; promptId: string; clips: Clip[];
};
export type ModelOverview = { soraniReady?: boolean; paused: boolean; budget: number; reserved: number; models: VideoModel[]; runs: Comparison[]; maxPromptCharacters?: number };
const base = "/api/admin/owner/model-tests";
export const modelTests = {
  tracks: () => request<ActionOption[]>(base + "/action-tracks", { cache: "no-store" }),
  list: (signal?: AbortSignal) => request<ModelOverview>(base, { signal, cache: "no-store" }),
  previewSorani: (voice: SoraniVoice, dialogue: string) => request<SoraniPreview>(base + "/sorani-preview",
    { method: "POST", cache: "no-store", body: JSON.stringify({ voice, dialogue }) }, true, false, false),
  remix: (id: string) => request<{ timing: string }>(base + "/" + encodeURIComponent(id) + "/action-mix",
    { method:"POST", cache:"no-store" }, true, false, false),
  prepareTiming: (id: string) => request<{ timing: NonNullable<Clip["timing"]> }>(
    base + "/" + encodeURIComponent(id) + "/method-2", { method: "POST", cache: "no-store" }, true, false, false),
  timed: (id: string, download = false) => API_URL + base + "/" + encodeURIComponent(id) + "/method-2" + (download ? "?download=true" : ""),
  reference: (id: string, download = false) => API_URL + base + "/" + encodeURIComponent(id) + "/reference" + (download ? "?download=true" : ""),
  quote: (input: VideoInput) => request<Offer>(base + "/quote", { method: "POST", body: JSON.stringify(input) }, true),
  confirm: (input: VideoInput, token: string) => request<{ id: string }>(base + "/run",
    { method: "POST", body: JSON.stringify({ input, token, confirmPaid: true }) }, true, false, false),
  checkStatus: (id: string) => request<Diagnostic>(base + "/" + encodeURIComponent(id) + "/check-status",
    { method: "POST", cache: "no-store" }, true, false, false),
  retryQuote: (id: string, input: VideoInput) => request<Offer>(base + "/" + encodeURIComponent(id) + "/retry-quote",
    { method: "POST", body: JSON.stringify(input) }, true),
  statement: (id: string, billedUsd: number | null) => request<{ billedUsd: number | null }>(
    base + "/" + encodeURIComponent(id) + "/statement", { method: "PUT", body: JSON.stringify({ billedUsd }) }, true),
  review: (id: string, review: Review) => request<Review>(base + "/" + encodeURIComponent(id) + "/rating",
    { method: "PUT", body: JSON.stringify(review) }, true),
  video: (id: string, download = false) => API_URL + base + "/" + encodeURIComponent(id) + "/video" + (download ? "?download=true" : ""),
};

export const usd = (value: number) => value.toLocaleString("en-US", {
  style: "currency", currency: "USD", minimumFractionDigits: 2, maximumFractionDigits: 6,
});
export function economics(cost: number, markup: number) {
  const sale = Math.round(cost * (100 + markup) + 1e-8) / 100;
  return { sale, profit: sale - cost, margin: sale ? 100 * (sale - cost) / sale : 0 };
}
export const activeClip = (clip: Clip) => !["ready", "failed"].includes(clip.phase);
