import { randomUUID } from "node:crypto";
import type { BrowserContext, Page } from "@playwright/test";
import { apiJson, E2E_API_URL, expect } from "./fixtures";

export type AuthSnapshot = {
  user: { id: string; displayName: string };
  personalWorkspace: { id: string };
};

export type StoredFile = {
  id: string;
  workspaceId: string;
  originalFileName: string;
  extension: string;
  status: string;
  textExtractionStatus: string;
  extractedTextLength: number | null;
};

export type TestAsset = {
  id: string;
  name: string;
  assetType: string;
  status: string;
  hasFile: boolean;
};

type AssetList = { items: TestAsset[] };
type GenerationJob = { id: string; workspaceId: string; status: string };
export type SocialSubmission = {
  workspaceId: string;
  prompt: string;
  assetIds: string[];
  attachmentIds: string[];
};

type SyntheticJob = {
  id: string;
  workspaceId: string;
  projectId: string | null;
  jobType: string;
  status: "Queued";
  title: string;
  progressPercent: number;
  resultJson: string | null;
  errorCode: string | null;
  errorMessage: string | null;
  cancellationRequested: boolean;
  createdAt: string;
  queuedAt: string | null;
  startedAt: string | null;
  completedAt: string | null;
  failedAt: string | null;
  cancelledAt: string | null;
  outputs: never[];
};

export type SyntheticSocialRoutes = {
  submissions: { payload: SocialSubmission; expectedUserId: string | null }[];
  generationJobReads: string[];
  projectedAssetIds: Set<string>;
  blockedExternalRequests: string[];
};

export async function seedSocialResources(page: Page, workspaceId: string, ownerLabel: string) {
  const unique = randomUUID().replace(/-/g, "").slice(0, 12);
  const fileName = `social-${ownerLabel.toLowerCase()}-${unique}.txt`;
  const csrfResponse = await page.request.get(`${E2E_API_URL}/api/auth/csrf`);
  if (!csrfResponse.ok()) throw new Error(`CSRF request failed: ${csrfResponse.status()} ${await csrfResponse.text()}`);
  const csrfToken = (await csrfResponse.json() as { token: string }).token;
  const uploadResponse = await page.request.post(`${E2E_API_URL}/api/workspaces/${workspaceId}/files`, {
    multipart: {
      file: {
        name: fileName,
        mimeType: "text/plain",
        buffer: Buffer.from(`Synthetic Social source for ${ownerLabel}. Reference ${unique}.`),
      },
    },
    headers: { "X-CSRF-TOKEN": csrfToken },
  });
  if (uploadResponse.status() !== 201) throw new Error(`Synthetic Social file upload failed: ${uploadResponse.status()} ${await uploadResponse.text()}`);
  const file = await uploadResponse.json() as StoredFile;
  expect(file).toMatchObject({ workspaceId, originalFileName: fileName, status: "Ready", textExtractionStatus: "Ready" });
  expect(file.extractedTextLength).toBeGreaterThan(0);

  const assetName = `Social ${ownerLabel} deterministic source ${unique}`;
  const created = await apiJson<GenerationJob>(page.request, "POST", "/api/generation/jobs", {
    workspaceId,
    jobType: "system.test",
    title: assetName,
    inputJson: JSON.stringify({ purpose: "issue-688-social-browser-isolation" }),
  });
  await expect.poll(
    async () => (await apiJson<GenerationJob>(page.request, "GET", `/api/generation/jobs/${created.id}`)).status,
    { timeout: 30_000, intervals: [100, 250, 500, 1_000] },
  ).toBe("Succeeded");

  const assetList = await apiJson<AssetList>(page.request, "GET", `/api/assets?workspaceId=${workspaceId}&status=Active&page=1&pageSize=100`);
  const asset = assetList.items.find((item) => item.name === assetName);
  expect(asset, "provider-free system.test must publish a real file-backed Asset").toBeDefined();
  expect(asset).toMatchObject({ assetType: "file", status: "Active", hasFile: true });
  return { file, asset: asset! };
}

export async function installSocialIsolationRoutes(context: BrowserContext): Promise<SyntheticSocialRoutes> {
  const jobs = new Map<string, SyntheticJob>();
  const result: SyntheticSocialRoutes = {
    submissions: [],
    generationJobReads: [],
    projectedAssetIds: new Set<string>(),
    blockedExternalRequests: [],
  };
  const loopbackHosts = new Set(["localhost", "127.0.0.1", "::1"]);

  // No browser path can reach a remote AI endpoint or any other non-loopback host.
  await context.route("**/*", async (route) => {
    const url = new URL(route.request().url());
    if (url.protocol === "http:" && loopbackHosts.has(url.hostname)) {
      await route.fallback();
      return;
    }
    result.blockedExternalRequests.push(`${route.request().method()} ${url.origin}`);
    await route.abort("blockedbyclient");
  });

  // A system.test Asset is real and file-backed, but its generic `file` type is deliberately
  // not selectable by Social. The narrow response projection below changes only the display
  // type for these actual Asset ids, allowing this browser case to exercise selected-id scoping
  // without changing the production allow-list or fabricating an Asset row.
  await context.route("**/api/assets**", async (route) => {
    const requestUrl = new URL(route.request().url());
    if (route.request().method() !== "GET" || requestUrl.pathname !== "/api/assets") {
      await route.fallback();
      return;
    }
    const response = await route.fetch();
    if (!response.ok()) {
      await route.fulfill({ response });
      return;
    }
    const assetList = await response.json() as AssetList;
    const projected = {
      ...assetList,
      items: assetList.items.map((asset) => result.projectedAssetIds.has(asset.id) ? { ...asset, assetType: "document" } : asset),
    };
    await route.fulfill({ response, body: JSON.stringify(projected) });
  });

  // Social generation and job polling are the only synthetic API responses. Auth, file upload,
  // file/Asset reads, and provider-independent system.test execution use the real local API.
  await context.route("**/api/social-generation/jobs", async (route) => {
    if (route.request().method() !== "POST") {
      await route.fallback();
      return;
    }
    const payload = route.request().postDataJSON() as SocialSubmission;
    const expectedUserId = route.request().headers()["x-taslim-expected-user"] ?? null;
    result.submissions.push({ payload, expectedUserId });
    const now = new Date().toISOString();
    const job: SyntheticJob = {
      id: randomUUID(),
      workspaceId: payload.workspaceId,
      projectId: null,
      jobType: "social.generate",
      status: "Queued",
      title: "Synthetic Social browser acceptance",
      progressPercent: 0,
      resultJson: null,
      errorCode: null,
      errorMessage: null,
      cancellationRequested: false,
      createdAt: now,
      queuedAt: now,
      startedAt: null,
      completedAt: null,
      failedAt: null,
      cancelledAt: null,
      outputs: [],
    };
    jobs.set(job.id, job);
    await route.fulfill({ status: 202, contentType: "application/json", body: JSON.stringify({ job }) });
  });

  await context.route("**/api/generation/jobs/*", async (route) => {
    const url = new URL(route.request().url());
    const jobId = decodeURIComponent(url.pathname.split("/").at(-1) ?? "");
    if (route.request().method() !== "GET") {
      await route.fallback();
      return;
    }
    result.generationJobReads.push(jobId);
    const job = jobs.get(jobId);
    if (!job) {
      await route.fallback();
      return;
    }
    await route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify(job) });
  });

  return result;
}
