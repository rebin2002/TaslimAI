import { readFileSync } from "node:fs";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { GenerationJob } from "./api";
import { clearSocialActiveJobId, clearSocialDraft, clearSocialSubmission, displaySocialProgress, formatSocialPostForCopy, isSocialJobForWorkspace, isSocialSourceReady, nextSocialRestoreDelay, normalizeSocialPreviewPlatform, parseSocialJobResult, persistSocialActiveJobId, persistSocialDraft, readSocialActiveJobId, readSocialDraft, socialActiveJobStorageKey, socialDraftStorageKey, socialStudioState, resolveSocialSubmission } from "./socialStudioState";

const job = (overrides: Partial<GenerationJob> = {}): GenerationJob => ({ id: "job-1", workspaceId: "workspace-1", projectId: null, jobType: "social.generate", status: "Running", title: null, progressPercent: 100, resultJson: null, errorCode: null, errorMessage: null, cancellationRequested: false, createdAt: "2026-01-01T00:00:00Z", queuedAt: null, startedAt: null, completedAt: null, failedAt: null, cancelledAt: null, outputs: [], ...overrides });

afterEach(() => vi.unstubAllGlobals());

describe("socialStudioState", () => {
  it("caps active progress at 99 and permits terminal 100", () => {
    expect(displaySocialProgress(job({ progressPercent: 100 }))).toBe(99);
    expect(displaySocialProgress(job({ status: "Succeeded", progressPercent: 100 }))).toBe(100);
  });
  it("uses immediate then bounded exponential backoff for persisted job recovery", () => {
    expect(nextSocialRestoreDelay(0)).toBe(0);
    expect(nextSocialRestoreDelay(1)).toBe(700);
    expect(nextSocialRestoreDelay(3)).toBe(2_800);
    expect(nextSocialRestoreDelay(20)).toBe(8_000);
  });
  it("defensively parses a completed result and rejects malformed posts", () => {
    const parsed = parseSocialJobResult(job({ status: "Succeeded", resultJson: JSON.stringify({ assetId: "asset-1", title: "Launch", posts: [{ order: 1, hook: "Hook", body: "Body", hashtags: ["#taslim"] }, { order: 2, body: "missing hook" }] }) }));
    expect(parsed?.assetId).toBe("asset-1");
    expect(parsed?.posts).toHaveLength(1);
    expect(socialStudioState(job({ status: "Succeeded" }), parsed)).toBe("succeeded");
  });
  it("formats a post for review and copy without HTML", () => {
    expect(formatSocialPostForCopy({ order: 1, hook: "Hook", body: "Body", callToAction: "Join", hashtags: ["#taslim"] })).toBe("Hook\n\nBody\n\nJoin\n\n#taslim");
  });
  it("only treats supported extracted source files as ready", () => {
    expect(isSocialSourceReady({ id: "file-1", originalFileName: "brief.pdf", extension: ".pdf", status: "Ready", textExtractionStatus: "Ready", sizeBytes: 100 } as never)).toBe(true);
    expect(isSocialSourceReady({ id: "file-2", originalFileName: "image.png", extension: ".png", status: "Ready", textExtractionStatus: "Ready", sizeBytes: 100 } as never)).toBe(false);
  });
  it("normalizes unknown result platforms to the safe multi-platform preview", () => {
    expect(normalizeSocialPreviewPlatform(" LinkedIn ")).toBe("linkedin");
    expect(normalizeSocialPreviewPlatform("provider-specific")).toBe("multi");
  });
  it("accepts only Social jobs belonging to the active workspace", () => {
    expect(isSocialJobForWorkspace(job({ jobType: " SOCIAL.GENERATE " }), "workspace-1")).toBe(true);
    expect(isSocialJobForWorkspace(job(), "workspace-2")).toBe(false);
    expect(isSocialJobForWorkspace(job({ jobType: "image.generate" }), "workspace-1")).toBe(false);
    expect(isSocialJobForWorkspace(null, "workspace-1")).toBe(false);
  });
  it("persists the active job by workspace and clears it when the user starts over", () => {
    const values = new Map<string, string>();
    vi.stubGlobal("window", { sessionStorage: { getItem: (key: string) => values.get(key) ?? null, setItem: (key: string, value: string) => values.set(key, value), removeItem: (key: string) => values.delete(key) } });
    persistSocialActiveJobId("workspace-1", "job-1");
    expect(values.get(socialActiveJobStorageKey("workspace-1"))).toBe("job-1");
    expect(readSocialActiveJobId("workspace-1")).toBe("job-1");
    expect(readSocialActiveJobId("workspace-2")).toBeNull();
    clearSocialActiveJobId("workspace-1");
    expect(readSocialActiveJobId("workspace-1")).toBeNull();
  });
  it("retains a legacy unresolved submission while a different brief starts, and clears only acknowledged intents", async () => {
    const values = new Map<string, string>();
    const storage = {
      getItem: (k: string) => values.get(k) ?? null,
      setItem: (k: string, v: string) => values.set(k, v),
      removeItem: (k: string) => values.delete(k),
    };
    const scope = "taslim:social-submission:acct:ws";
    const first = "private original brief";
    const bytes = await crypto.subtle.digest("SHA-256", new TextEncoder().encode(first));
    const originalDigest = Array.from(new Uint8Array(bytes), (byte) => byte.toString(16).padStart(2, "0")).join("");
    values.set(scope, JSON.stringify({ digest: originalDigest, key: "legacy-unanswered" }));
    vi.stubGlobal("window", { sessionStorage: storage });
    const resolve = (brief: string) => resolveSocialSubmission("acct", "ws", brief, () => true);
    const other = await resolve("private edited brief");
    expect(values.has(scope)).toBe(true);
    vi.stubGlobal("window", { sessionStorage: storage });
    const recovered = await resolve(first);
    expect(recovered.key).toBe("legacy-unanswered");
    expect(values.has(scope)).toBe(false);
    expect((await resolve("private edited brief")).key).toBe(other.key);
    clearSocialSubmission("acct", "ws", other);
    vi.stubGlobal("window", { sessionStorage: storage });
    expect((await resolve(first)).key).toBe(recovered.key);
    expect(JSON.stringify([...values])).not.toContain("private");
    clearSocialSubmission("acct", "ws", recovered);
    expect(values.size).toBe(0);
    expect((await resolve(first)).key).not.toBe(recovered.key);
  });

  it.each(["reads", "writes"])("retains distinct unresolved briefs when storage rejects %s", async (failure) => {
    const unavailable = () => { throw new Error("Storage unavailable"); };
    const getItem = failure === "reads" ? unavailable : () => null;
    vi.stubGlobal("window", { sessionStorage: { getItem, setItem: unavailable, removeItem: unavailable } });
    const resolve = (brief: string, account = "acct", workspace = "ws") => resolveSocialSubmission(account, workspace, brief, () => true);
    const a = await resolve("A"), b = await resolve("B");
    expect(a.key).not.toBe(b.key);
    expect((await resolve("A")).key).toBe(a.key);
    expect((await resolve("A", "other")).key).not.toBe(a.key);
    expect((await resolve("A", "acct", "other")).key).not.toBe(a.key);
    clearSocialSubmission("acct", "ws", b);
    expect((await resolve("B")).key).not.toBe(b.key);
    expect((await resolve("A")).key).toBe(a.key);
  });
  it("persists drafts by workspace and bounds values restored from session storage", () => {
    const values = new Map<string, string>();
    vi.stubGlobal("window", { sessionStorage: { getItem: (key: string) => values.get(key) ?? null, setItem: (key: string, value: string) => values.set(key, value), removeItem: (key: string) => values.delete(key) } });
    persistSocialDraft("workspace-1", { projectId: "project-1", selectedFiles: ["file-1"], selectedAssets: ["asset-1"], prompt: "Brief", socialType: "announcement", platform: "linkedin", tone: "professional", language: "en", audience: "Owners", brandVoice: "Clear", callToAction: "Learn more", includeHashtags: true, includeEmojis: false, generateVariants: true });
    expect(values.has(socialDraftStorageKey("workspace-1"))).toBe(true);
    expect(readSocialDraft("workspace-2")).toBeNull();
    expect(readSocialDraft("workspace-1")?.prompt).toBe("Brief");
    values.set(socialDraftStorageKey("workspace-1"), JSON.stringify({ prompt: "x".repeat(7000), selectedFiles: ["a", "b", "c", "d", "e", "f"] }));
    const restored = readSocialDraft("workspace-1");
    expect(restored?.prompt).toHaveLength(6000);
    expect(restored?.selectedFiles).toEqual(["a", "b", "c", "d", "e"]);
    values.set(socialDraftStorageKey("workspace-1"), JSON.stringify({ socialType: "unsupported", platform: "provider-only", tone: "unknown", language: "fr" }));
    expect(readSocialDraft("workspace-1")).toMatchObject({ socialType: "auto", platform: "multi", tone: "professional", language: "auto" });
    clearSocialDraft("workspace-1");
    expect(readSocialDraft("workspace-1")).toBeNull();
  });
  it("ignores malformed draft storage instead of breaking the studio", () => {
    vi.stubGlobal("window", { sessionStorage: { getItem: () => "{not-json", setItem: vi.fn(), removeItem: vi.fn() } });
    expect(readSocialDraft("workspace-1")).toBeNull();
  });
  it("keeps generated drafts out of broad live announcements", () => {
    const source = readFileSync(new URL("../components/SocialStudioView.tsx", import.meta.url), "utf8");
    expect(source).toContain('role="status" aria-live="polite" aria-atomic="true"');
    expect(source).toContain('aria-busy={shouldPollSocialJob(visibleCurrent)}');
    expect(source).toContain('aria-labelledby="social-result-title"');
    expect(source).toContain('<h2 id="social-result-title">');
    expect(source).not.toContain('<section className="social-result-shell" aria-live="polite">');
  });
});
