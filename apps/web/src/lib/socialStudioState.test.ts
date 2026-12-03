import { readFileSync } from "node:fs";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { GenerationJob } from "./api";
import { clearSocialActiveJobId, clearSocialDraft, clearSocialSubmission, displaySocialProgress, formatSocialPostForCopy, isSocialDraftScopeActive, isSocialJobForWorkspace, isSocialSourceReady, legacySocialActiveJobStorageKey, legacySocialDraftStorageKey, nextSocialRestoreDelay, normalizeSocialPreviewPlatform, parseSocialJobResult, persistSocialActiveJobId, persistSocialDraft, purgeSocialDraftsOnAccountBoundary, readSocialActiveJobId, readSocialDraft, resolveSocialDraftScope, resolveSocialSubmission, retireLegacySocialActiveJob, retireLegacySocialDraft, socialActiveJobStorageKey, socialDraftScopeToken, socialDraftStorageKey, socialStudioState } from "./socialStudioState";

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
    const accountA = socialDraftScopeToken({ userId: "user-a", workspaceId: "workspace-1" });
    const accountB = socialDraftScopeToken({ userId: "user-b", workspaceId: "workspace-1" });
    expect(isSocialDraftScopeActive(accountA, accountA)).toBe(true);
    expect(isSocialDraftScopeActive(accountA, accountB)).toBe(false);
    expect(isSocialDraftScopeActive(accountA, null)).toBe(false);
  });
  it("persists active jobs by identity + workspace and quarantines legacy pointers", () => {
    const values = new Map<string, string>();
    vi.stubGlobal("window", { sessionStorage: { getItem: (key: string) => values.get(key) ?? null, setItem: (key: string, value: string) => values.set(key, value), removeItem: (key: string) => values.delete(key) } });
    const owner = { userId: "user-1", workspaceId: "workspace-1" };
    persistSocialActiveJobId(owner, "job-1");
    expect(values.has(socialActiveJobStorageKey(owner) as string)).toBe(true);
    expect(readSocialActiveJobId(owner)).toBe("job-1");
    expect(readSocialActiveJobId({ userId: "user-2", workspaceId: "workspace-1" })).toBeNull();
    expect(readSocialActiveJobId({ userId: "user-1", workspaceId: "workspace-2" })).toBeNull();
    const legacyKey = legacySocialActiveJobStorageKey("workspace-1");
    values.set(legacyKey, "unattributed-old-job");
    expect(readSocialActiveJobId({ userId: "user-2", workspaceId: "workspace-1" })).toBeNull();
    expect(retireLegacySocialActiveJob(owner)).toBe("quarantined-retained");
    expect(values.has(legacyKey)).toBe(false);
    expect([...values.values()]).toContain("unattributed-old-job");
    clearSocialActiveJobId(owner);
    expect(readSocialActiveJobId(owner)).toBeNull();
    purgeSocialDraftsOnAccountBoundary("user-1");
    expect(values.has(legacyKey)).toBe(false);
    expect([...values.values()]).toContain("unattributed-old-job");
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
  it("persists drafts for an identity + workspace pair and bounds values restored from session storage", () => {
    const values = new Map<string, string>();
    vi.stubGlobal("window", { sessionStorage: { getItem: (key: string) => values.get(key) ?? null, setItem: (key: string, value: string) => values.set(key, value), removeItem: (key: string) => values.delete(key) } });
    const owner = { userId: "user-1", workspaceId: "workspace-1" };
    persistSocialDraft(owner, { projectId: "project-1", selectedFiles: ["file-1"], selectedAssets: ["asset-1"], prompt: "Brief", socialType: "announcement", platform: "linkedin", tone: "professional", language: "en", audience: "Owners", brandVoice: "Clear", callToAction: "Learn more", includeHashtags: true, includeEmojis: false, generateVariants: true });
    expect(values.has(socialDraftStorageKey(owner) as string)).toBe(true);
    // Neither a neighbouring workspace nor a neighbouring identity can address this entry.
    expect(readSocialDraft({ userId: "user-1", workspaceId: "workspace-2" })).toBeNull();
    expect(readSocialDraft({ userId: "user-2", workspaceId: "workspace-1" })).toBeNull();
    expect(readSocialDraft(owner)?.prompt).toBe("Brief");
    values.set(socialDraftStorageKey(owner) as string, JSON.stringify({ v: 1, u: "user-1", w: "workspace-1", savedAt: 1, d: { prompt: "x".repeat(7000), selectedFiles: ["a", "b", "c", "d", "e", "f"] } }));
    const restored = readSocialDraft(owner);
    expect(restored?.prompt).toHaveLength(6000);
    expect(restored?.selectedFiles).toEqual(["a", "b", "c", "d", "e"]);
    values.set(socialDraftStorageKey(owner) as string, JSON.stringify({ v: 1, u: "user-1", w: "workspace-1", savedAt: 1, d: { socialType: "unsupported", platform: "provider-only", tone: "unknown", language: "fr" } }));
    expect(readSocialDraft(owner)).toMatchObject({ socialType: "auto", platform: "multi", tone: "professional", language: "auto", includeHashtags: true, includeEmojis: false, generateVariants: true, selectedFiles: [], selectedAssets: [] });
    // An entry claiming a different owner is never surfaced to this identity, and is purged.
    values.set(socialDraftStorageKey(owner) as string, JSON.stringify({ v: 1, u: "user-2", w: "workspace-1", savedAt: 1, d: { prompt: "SYNTHETIC foreign private" } }));
    expect(readSocialDraft(owner)).toBeNull();
    expect(values.has(socialDraftStorageKey(owner) as string)).toBe(false);
    persistSocialDraft(owner, { projectId: "", selectedFiles: [], selectedAssets: [], prompt: "Brief", socialType: "auto", platform: "multi", tone: "professional", language: "auto", audience: "", brandVoice: "", callToAction: "", includeHashtags: true, includeEmojis: false, generateVariants: true });
    clearSocialDraft(owner);
    expect(readSocialDraft(owner)).toBeNull();
  });
  it("refuses to address a persisted draft by workspace alone (#688)", () => {
    const values = new Map<string, string>();
    vi.stubGlobal("window", { sessionStorage: { getItem: (key: string) => values.get(key) ?? null, setItem: (key: string, value: string) => values.set(key, value), removeItem: (key: string) => values.delete(key) } });
    // A bare workspace id is an authorisation scope, not an authentication result: it resolves to no
    // address at all, so an un-migrated or unauthenticated call site fails closed instead of leaking.
    expect(socialDraftStorageKey("workspace-1")).toBeNull();
    expect(resolveSocialDraftScope("workspace-1")).toBeNull();
    expect(socialDraftScopeToken({ userId: null, workspaceId: "workspace-1" })).toBeNull();
    const draft = { projectId: "", selectedFiles: [], selectedAssets: [], prompt: "SYNTHETIC private brief", socialType: "auto", platform: "multi", tone: "professional", language: "auto", audience: "", brandVoice: "", callToAction: "", includeHashtags: true, includeEmojis: false, generateVariants: true };
    expect(persistSocialDraft("workspace-1", draft)).toBe(false);
    expect(readSocialDraft("workspace-1")).toBeNull();
    expect(clearSocialDraft("workspace-1")).toBe(false);
    expect([...values.keys()]).toEqual([]);
    // Sentinel identities are refused the same way, and trimming does not launder one into a real id.
    expect(resolveSocialDraftScope({ userId: "anonymous", workspaceId: "workspace-1" })).toBeNull();
    expect(resolveSocialDraftScope({ userId: "  ", workspaceId: "workspace-1" })).toBeNull();
    expect(resolveSocialDraftScope({ userId: "user-1", workspaceId: "workspace-1" })).toEqual({ userId: "user-1", workspaceId: "workspace-1" });
  });
  it("quarantines a pre-#688 workspace-only draft without ever surfacing it", () => {
    const values = new Map<string, string>();
    vi.stubGlobal("window", { sessionStorage: { getItem: (key: string) => values.get(key) ?? null, setItem: (key: string, value: string) => values.set(key, value), removeItem: (key: string) => values.delete(key) } });
    const legacyKey = legacySocialDraftStorageKey("workspace-1");
    values.set(legacyKey, JSON.stringify({ prompt: "SYNTHETIC pre-688 private draft", selectedAssets: ["synthetic-asset-688"] }));
    // The arriving identity cannot obtain the ownerless payload; original bytes remain in the tab.
    expect(readSocialDraft({ userId: "user-1", workspaceId: "workspace-1" })).toBeNull();
    expect(retireLegacySocialDraft({ userId: "user-1", workspaceId: "workspace-1" })).toBe("quarantined-retained");
    expect(values.has(legacyKey)).toBe(false);
    expect([...values.values()]).toContain(JSON.stringify({ prompt: "SYNTHETIC pre-688 private draft", selectedAssets: ["synthetic-asset-688"] }));
    expect(readSocialDraft({ userId: "user-1", workspaceId: "workspace-1" })).toBeNull();
  });
  it("scrubs only the proven signing-out identity's drafts at the account boundary", () => {
    const values = new Map<string, string>();
    vi.stubGlobal("window", { sessionStorage: { getItem: (key: string) => values.get(key) ?? null, setItem: (key: string, value: string) => values.set(key, value), removeItem: (key: string) => values.delete(key), key: (index: number) => [...values.keys()][index] ?? null, get length() { return values.size; } } });
    const draft = (prompt: string) => ({ projectId: "", selectedFiles: [], selectedAssets: [], prompt, socialType: "auto", platform: "multi", tone: "professional", language: "auto", audience: "", brandVoice: "", callToAction: "", includeHashtags: true, includeEmojis: false, generateVariants: true });
    persistSocialDraft({ userId: "user-1", workspaceId: "workspace-1" }, draft("A private"));
    persistSocialDraft({ userId: "user-2", workspaceId: "workspace-1" }, draft("B private"));
    persistSocialActiveJobId({ userId: "user-1", workspaceId: "workspace-1" }, "job-a");
    persistSocialActiveJobId({ userId: "user-2", workspaceId: "workspace-1" }, "job-b");
    expect(purgeSocialDraftsOnAccountBoundary("user-1")).toEqual({ removedCount: 2, refusedInvalidIdentity: false });
    expect(readSocialDraft({ userId: "user-1", workspaceId: "workspace-1" })).toBeNull();
    expect(readSocialDraft({ userId: "user-2", workspaceId: "workspace-1" })?.prompt).toBe("B private");
    expect(readSocialActiveJobId({ userId: "user-1", workspaceId: "workspace-1" })).toBeNull();
    expect(readSocialActiveJobId({ userId: "user-2", workspaceId: "workspace-1" })).toBe("job-b");
    // An unproven identity destroys nothing at all, so a half-resolved session cannot wipe state.
    expect(purgeSocialDraftsOnAccountBoundary(null)).toEqual({ removedCount: 0, refusedInvalidIdentity: true });
    expect(purgeSocialDraftsOnAccountBoundary("anonymous")).toEqual({ removedCount: 0, refusedInvalidIdentity: true });
    expect(readSocialDraft({ userId: "user-2", workspaceId: "workspace-1" })?.prompt).toBe("B private");
  });
  it("ignores malformed draft storage instead of breaking the studio", () => {
    vi.stubGlobal("window", { sessionStorage: { getItem: () => "{not-json", setItem: vi.fn(), removeItem: vi.fn() } });
    expect(readSocialDraft({ userId: "user-1", workspaceId: "workspace-1" })).toBeNull();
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
