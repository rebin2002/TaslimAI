/* @vitest-environment jsdom */
import { act, type ReactNode } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { GenerationJob, GenerationRetryQuote } from "@/lib/api";
import { persistSocialActiveJobId, readSocialActiveJobId } from "@/lib/socialStudioState";

const harness = vi.hoisted(() => {
  const messages: Record<string, string> = {
    "research.retryPaidWarning": "This retry may incur provider costs.",
    "research.retryPriorSpend": "Previously verified provider spend: {amount}.",
    "research.retryNextEstimate": "Estimated cost for the next attempt: {amount}.",
    "research.retryCostCaveat": "Actual provider cost can vary; current spending caps are checked again before dispatch.",
    "research.retryCostUnknown": "Unknown",
    "research.retryPaidButton": "Paid retry — confirm provider cost",
    "research.retryButton": "Retry generation",
    "research.retryQuoteLoading": "Checking retry availability…",
    "research.retryQuoteError": "Retry is unavailable; create something else instead.",
    "research.retrySubmitError": "Could not start retry.",
    "research.retryWorking": "Submitting retry…",
    "research.createAnother": "Create another research",
    "social.retryPaidWarning": "This retry may incur provider costs.",
    "social.retryPriorSpend": "Previously verified provider spend: {amount}.",
    "social.retryNextEstimate": "Estimated cost for the next attempt: {amount}.",
    "social.retryCostCaveat": "Actual provider cost can vary; current spending caps are checked again before dispatch.",
    "social.retryCostUnknown": "Unknown",
    "social.retryPaidButton": "Paid retry — confirm provider cost",
    "social.retryButton": "Retry generation",
    "social.retryQuoteLoading": "Checking retry availability…",
    "social.retryQuoteError": "Retry is unavailable; create something else instead.",
    "social.retrySubmitError": "Could not start retry.",
    "social.retryWorking": "Submitting retry…",
    "social.createAnother": "Create another social draft",
  };
  const api = {
    listProjects: vi.fn(), listFiles: vi.fn(), listAssets: vi.fn(), getGenerationJob: vi.fn(),
    getResearchGenerationRetryQuote: vi.fn(), retryResearchGenerationJob: vi.fn(),
    getSocialGenerationRetryQuote: vi.fn(), retrySocialGenerationJob: vi.fn(),
    getResearchSources: vi.fn(),
  };
  return {
    auth: { workspace: { id: "workspace-1" }, user: { id: "user-1" } },
    api,
    searchParams: new URLSearchParams(),
    t: (key: string, values?: Record<string, string>) => Object.entries(values ?? []).reduce(
      (text, [name, value]) => text.replaceAll(`{${name}}`, value),
      messages[key] ?? key,
    ),
  };
});

vi.mock("@/components/AuthProvider", () => ({ useAuth: () => harness.auth }));
vi.mock("@/components/LocaleProvider", () => ({ useLocale: () => ({ locale: "en", t: harness.t }) }));
vi.mock("next/navigation", () => ({ useSearchParams: () => harness.searchParams }));
vi.mock("@/lib/researchStudioState", async (importOriginal) => ({
  ...await importOriginal<typeof import("@/lib/researchStudioState")>(),
  isRestorableResearchJob: () => true,
}));
vi.mock("next/link", () => ({ default: ({ href, children }: { href: string; children?: ReactNode }) => <a href={href}>{children}</a> }));
vi.mock("lucide-react", () => {
  const Icon = () => null;
  return { ArrowUpRight: Icon, BookOpen: Icon, Check: Icon, CheckCircle2: Icon, Copy: Icon, Download: Icon, ExternalLink: Icon, FileText: Icon, FolderOpen: Icon, Image: Icon, LoaderCircle: Icon, RefreshCw: Icon, Search: Icon, Share2: Icon, ShieldCheck: Icon, Sparkles: Icon, WandSparkles: Icon, XCircle: Icon };
});
vi.mock("@/lib/api", () => ({
  api: harness.api,
  ApiError: class ApiError extends Error { status = 500; code = null; },
}));

import { ResearchStudioView } from "./ResearchStudioView";
import { SocialStudioView } from "./SocialStudioView";

const workspaceId = "workspace-1";
function makeJob(studio: "research" | "social", status: GenerationJob["status"], id = `${studio}-source-1`): GenerationJob {
  return {
    id, workspaceId, projectId: null, jobType: `${studio}.generate`, status,
    title: `Test ${studio} job`, progressPercent: status === "Running" ? 15 : 100,
    resultJson: null, errorCode: status === "Failed" ? "PROVIDER_REJECTED" : null,
    errorMessage: null, cancellationRequested: false, createdAt: "2026-12-01T00:00:00Z",
    queuedAt: "2026-12-01T00:00:00Z", startedAt: null, completedAt: null,
    failedAt: status === "Failed" ? "2026-12-01T00:01:00Z" : null,
    cancelledAt: status === "Cancelled" ? "2026-12-01T00:01:00Z" : null, outputs: [],
  };
}
function makeQuote(jobId: string, overrides: Partial<GenerationRetryQuote> = {}): GenerationRetryQuote {
  return { jobId, confirmationRequired: false, priorVerifiedProviderSpendUsd: 0, estimatedNextAttemptProviderCostUsd: 0, currency: "USD", confirmationToken: "quote-token", ...overrides };
}
type Deferred<T> = { promise: Promise<T>; resolve: (value: T) => void; reject: (reason?: unknown) => void };
function deferred<T>(): Deferred<T> {
  let resolve!: (value: T) => void;
  let reject!: (reason?: unknown) => void;
  const promise = new Promise<T>((res, rej) => { resolve = res; reject = rej; });
  return { promise, resolve, reject };
}
let root: Root;
let container: HTMLDivElement;
async function drain() { await Promise.resolve(); await new Promise((resolve) => setTimeout(resolve, 0)); await Promise.resolve(); }
async function settle(action: () => void) { await act(async () => { action(); await drain(); }); }
async function mount(view: ReactNode) {
  await act(async () => { root = createRoot(container); root.render(view); await drain(); });
}
function buttonContaining(label: string) {
  return [...container.querySelectorAll("button")].find((button) => button.textContent?.includes(label)) ?? null;
}
function resetApi() {
  Object.values(harness.api).forEach((mock) => mock.mockReset());
  harness.api.listProjects.mockResolvedValue([]);
  harness.api.listFiles.mockResolvedValue([]);
  harness.api.listAssets.mockResolvedValue({ items: [], page: 1, pageSize: 100, totalCount: 0, totalPages: 1 });
  harness.api.getGenerationJob.mockResolvedValue(makeJob("research", "Failed"));
  harness.api.getResearchGenerationRetryQuote.mockResolvedValue(makeQuote("research-source-1"));
  harness.api.getSocialGenerationRetryQuote.mockResolvedValue(makeQuote("social-source-1"));
}
async function mountResearch(source: GenerationJob) {
  sessionStorage.setItem(`taslim:research-generation:${workspaceId}`, source.id);
  harness.api.getGenerationJob.mockResolvedValue(source);
  await mount(<ResearchStudioView />);
}
async function mountSocial(source: GenerationJob) {
  persistSocialActiveJobId({ userId: "user-1", workspaceId }, source.id);
  harness.api.getGenerationJob.mockResolvedValue(source);
  await mount(<SocialStudioView />);
}

beforeEach(() => {
  container = document.createElement("div");
  document.body.appendChild(container);
  sessionStorage.clear();
  harness.auth.workspace = { id: workspaceId };
  harness.auth.user = { id: "user-1" };
  resetApi();
  vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
});
afterEach(() => {
  act(() => root?.unmount());
  container.remove();
  vi.unstubAllGlobals();
});

describe("Research and Social Studio retry confirmation", () => {
  it("shows verified spend and the estimate for paid Research retry, confirms once, and follows the returned job", async () => {
    const source = makeJob("research", "Failed");
    const quote = makeQuote(source.id, { confirmationRequired: true, priorVerifiedProviderSpendUsd: 0.12, estimatedNextAttemptProviderCostUsd: 0.34 });
    const post = deferred<GenerationJob>();
    harness.api.getResearchGenerationRetryQuote.mockResolvedValue(quote);
    harness.api.retryResearchGenerationJob.mockReturnValue(post.promise);
    await mountResearch(source);

    expect(container.textContent).toContain("This retry may incur provider costs.");
    expect(container.textContent).toContain("Previously verified provider spend: $0.12.");
    expect(container.textContent).toContain("Estimated cost for the next attempt: $0.34.");
    expect(container.textContent).toContain("Actual provider cost can vary; current spending caps are checked again before dispatch.");
    const paidRetry = buttonContaining("Paid retry — confirm provider cost");
    expect(paidRetry).not.toBeNull();
    await act(async () => { paidRetry!.click(); paidRetry!.click(); await Promise.resolve(); });
    expect(harness.api.retryResearchGenerationJob).toHaveBeenCalledTimes(1);
    expect(harness.api.retryResearchGenerationJob).toHaveBeenCalledWith(source.id, { confirmationToken: "quote-token", confirmed: true }, `taslim-research-retry-${source.id}`);
    expect(buttonContaining("Submitting retry…")?.disabled).toBe(true);
    expect(buttonContaining("Create another research")?.disabled).toBe(true);

    await settle(() => post.resolve(makeJob("research", "Running", "research-retry-2")));
    expect(container.textContent).toContain("jobs.statusRunning");
  });

  it("allows the zero-attempt non-confirmed Social path without a paid warning", async () => {
    const source = makeJob("social", "Cancelled");
    const quote = makeQuote(source.id, { confirmationRequired: false, priorVerifiedProviderSpendUsd: 0, estimatedNextAttemptProviderCostUsd: 0 });
    harness.api.getSocialGenerationRetryQuote.mockResolvedValue(quote);
    harness.api.retrySocialGenerationJob.mockResolvedValue(makeJob("social", "Running", "social-retry-2"));
    await mountSocial(source);

    expect(container.textContent).not.toContain("This retry may incur provider costs.");
    const retry = buttonContaining("Retry generation");
    expect(retry).not.toBeNull();
    await settle(() => retry!.click());
    expect(harness.api.retrySocialGenerationJob).toHaveBeenCalledTimes(1);
    expect(harness.api.retrySocialGenerationJob).toHaveBeenCalledWith(source.id, { confirmationToken: "quote-token", confirmed: false }, `taslim-social-retry-${source.id}`);
    expect(container.textContent).toContain("jobs.statusRunning");
  });

  it("keeps Social Create Another disabled until its retry POST resolves", async () => {
    const source = makeJob("social", "Failed");
    const quote = makeQuote(source.id, { confirmationRequired: true, estimatedNextAttemptProviderCostUsd: 0.2 });
    const post = deferred<GenerationJob>();
    harness.api.getSocialGenerationRetryQuote.mockResolvedValue(quote);
    harness.api.retrySocialGenerationJob.mockReturnValue(post.promise);
    await mountSocial(source);

    const paidRetry = buttonContaining("Paid retry — confirm provider cost");
    expect(paidRetry).not.toBeNull();
    await settle(() => paidRetry!.click());
    expect(harness.api.retrySocialGenerationJob).toHaveBeenCalledTimes(1);
    expect(buttonContaining("Create another social draft")?.disabled).toBe(true);

    await settle(() => post.resolve(makeJob("social", "Running", "social-retry-2")));
    expect(container.textContent).toContain("jobs.statusRunning");
    expect(readSocialActiveJobId({ userId: "user-1", workspaceId })).toBe("social-retry-2");
  });

  it("keeps Research Create Another but exposes no retry when the backend holds a persisted attempt", async () => {
    const heldLegacyRejectedAttempt = makeJob("research", "Failed");
    harness.api.getResearchGenerationRetryQuote.mockRejectedValue(new Error("Retry quote held: persisted legacy attempt"));
    await mountResearch(heldLegacyRejectedAttempt);

    expect(container.textContent).toContain("Retry is unavailable; create something else instead.");
    expect(buttonContaining("Retry generation")).toBeNull();
    expect(buttonContaining("Paid retry — confirm provider cost")).toBeNull();
    expect(buttonContaining("Create another research")).not.toBeNull();
    expect(harness.api.retryResearchGenerationJob).not.toHaveBeenCalled();
  });

  it("does not treat adapter-only positive cost as verified when Social quote eligibility is held", async () => {
    const source = makeJob("social", "Failed");
    // Adapter-reported spend is not a retry quote: the backend fails closed until authenticated proof exists.
    harness.api.getSocialGenerationRetryQuote.mockRejectedValue(new Error("Adapter-only positive cost is not verified; retry held"));
    await mountSocial(source);

    expect(buttonContaining("Paid retry — confirm provider cost")).toBeNull();
    expect(buttonContaining("Retry generation")).toBeNull();
    expect(buttonContaining("Create another social draft")).not.toBeNull();
    expect(harness.api.retrySocialGenerationJob).not.toHaveBeenCalled();
  });

  it("fails closed after a Social retry POST is rejected by current caps", async () => {
    const source = makeJob("social", "Failed");
    harness.api.getSocialGenerationRetryQuote.mockResolvedValue(makeQuote(source.id, { confirmationRequired: true, priorVerifiedProviderSpendUsd: null, estimatedNextAttemptProviderCostUsd: 0.2 }));
    harness.api.retrySocialGenerationJob.mockRejectedValue(new Error("Current cap rejected retry"));
    await mountSocial(source);

    const paidRetry = buttonContaining("Paid retry — confirm provider cost");
    expect(paidRetry).not.toBeNull();
    await settle(() => paidRetry!.click());
    expect(container.textContent).toContain("Could not start retry.");
    expect(buttonContaining("Paid retry — confirm provider cost")).toBeNull();
    expect(buttonContaining("Create another social draft")).not.toBeNull();
    expect(harness.api.retrySocialGenerationJob).toHaveBeenCalledWith(source.id, { confirmationToken: "quote-token", confirmed: true }, `taslim-social-retry-${source.id}`);
  });

  it("does not request a retry quote for a succeeded-but-unavailable Research result", async () => {
    const source = makeJob("research", "Succeeded");
    harness.api.getGenerationJob.mockResolvedValue(source);
    sessionStorage.setItem(`taslim:research-generation:${workspaceId}`, source.id);
    await mount(<ResearchStudioView />);

    expect(container.textContent).toContain("research.completedLoadError");
    expect(harness.api.getResearchGenerationRetryQuote).not.toHaveBeenCalled();
    expect(buttonContaining("research.retry")).not.toBeNull();
    expect(buttonContaining("Paid retry — confirm provider cost")).toBeNull();
  });

  it("preserves Social's succeeded-but-unavailable fallback without requesting a retry quote", async () => {
    const source = makeJob("social", "Succeeded");
    harness.api.getGenerationJob.mockResolvedValue(source);
    persistSocialActiveJobId({ userId: "user-1", workspaceId }, source.id);
    await mount(<SocialStudioView />);

    expect(container.textContent).toContain("social.completedLoadError");
    expect(harness.api.getSocialGenerationRetryQuote).not.toHaveBeenCalled();
    expect(buttonContaining("Create another social draft")).not.toBeNull();
    expect(buttonContaining("Paid retry — confirm provider cost")).toBeNull();
  });
});
