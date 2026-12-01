import { randomUUID } from "node:crypto";
import { createServer } from "node:http";
import type { BrowserContext, Locator, Page, Request, Route } from "@playwright/test";
import { test, expect, apiJson, E2E_API_URL, loginInUi, registerInUi, type TestUser } from "./fixtures";
import { observeFlightNetwork } from "./flight-network-evidence";

const webUrl = process.env.E2E_WEB_URL ?? "http://localhost:3000";
const syntheticSessionMode = process.env.E2E_SYNTHETIC_AUTH === "1";
const requireProductionPrefetch = process.env.E2E_EXPECT_PRODUCTION_PREFETCH === "1";
const responseBodyReadTimeoutMs = 5_000;
const responseBodyReadTimeoutMarker = "<response-body-read-timeout>";
const maxCapturedResponseBodyBytes = 2 * 1024 * 1024;
const conversationId = "11111111-1111-4111-8111-111111111111";
const stamp = "7F3A";
const privateMarkers = [
  `PRIVATE_CHAT_SENTINEL_${stamp}`,
  `PRIVATE_CHAT_BODY_SENTINEL_${stamp}`,
  `PRIVATE_DOCUMENT_SENTINEL_${stamp}`,
  `PRIVATE_IMAGE_SENTINEL_${stamp}`,
  `PRIVATE_PRESENTATION_SENTINEL_${stamp}`,
  `PRIVATE_PROJECT_SENTINEL_${stamp}`,
  `PRIVATE_FILE_SENTINEL_${stamp}.pdf`,
];

type StudioCase = {
  name: string;
  path: string;
  sourcePath: string;
  navKind: "link" | "chat-button";
  assetType: "document" | "image" | "presentation";
  markers: string[];
};

type TestAccount = "A" | "B";
type AccountState = TestAccount | "loggedOut";
type ResponseCaptureOutcome = "complete-body" | "browser-cancelled-no-response" | "incomplete";

const studios: StudioCase[] = [
  {
    name: "Chat",
    path: `/chat/${conversationId}`,
    sourcePath: "/chat",
    navKind: "chat-button",
    assetType: "document",
    markers: [`PRIVATE_CHAT_SENTINEL_${stamp}`, `PRIVATE_CHAT_BODY_SENTINEL_${stamp}`],
  },
  {
    name: "Document",
    path: "/create/document",
    sourcePath: "/create",
    navKind: "link",
    assetType: "document",
    markers: [`PRIVATE_DOCUMENT_SENTINEL_${stamp}`, `PRIVATE_FILE_SENTINEL_${stamp}.pdf`, `PRIVATE_PROJECT_SENTINEL_${stamp}`],
  },
  {
    name: "Image",
    path: "/create/image",
    sourcePath: "/create",
    navKind: "link",
    assetType: "image",
    markers: [`PRIVATE_IMAGE_SENTINEL_${stamp}`, `PRIVATE_PROJECT_SENTINEL_${stamp}`],
  },
  {
    name: "Presentation",
    path: "/create/presentation",
    sourcePath: "/create",
    navKind: "link",
    assetType: "presentation",
    markers: [`PRIVATE_PRESENTATION_SENTINEL_${stamp}`, `PRIVATE_FILE_SENTINEL_${stamp}.pdf`, `PRIVATE_PROJECT_SENTINEL_${stamp}`],
  },
];

type RequestRow = {
  request: Request;
  url: string;
  path: string;
  method: string;
  time: number;
  rsc: boolean;
  prefetch: boolean;
  navigation: boolean;
  accountAtRequest?: AccountState;
  status?: number;
  browserStatus?: number;
  browserResponseTime?: number;
  browserResponseReceived?: boolean;
  browserTerminalEvent?: "requestfinished" | "requestfailed";
  browserResponseBodyComplete?: boolean;
  responseSource?: "test-fixture" | "loopback-upstream";
  responseUrl?: string;
  responseTime?: number;
  settledAt?: number;
  contentType?: string;
  bodyBytes?: number;
  body?: Promise<string>;
  bodyReadStatus?: "pending" | "read" | "timeout" | "error";
  bodyCaptureSource?: "response-body-api" | "route-fetch" | "test-fixture" | "browser-network";
  readFlightEvidence?: Awaited<ReturnType<typeof observeFlightNetwork>>;
  bodyReadError?: string;
  browserResponseBodyReadStatus?: "pending" | "read" | "timeout" | "error";
  browserResponseBodyReadError?: string;
  browserResponseBodyBytes?: number;
  browserResponseBodyText?: string;
  browserResponseBodyCapture?: Promise<void>;
  failure?: string;
  noResponseProof?: "route-aborted-before-upstream";
  requestCompletion?: Promise<void>;
  markRequestComplete?: () => void;
  completeBodyRead?: (status: "read" | "timeout" | "error", body: string, error?: string, bodyBytes?: number) => void;
};

type PositiveMarkerReadEvidence = {
  requestUrl: string;
  status: number;
  marker: string;
  responseSource: string | null;
  bodyCaptureSource: string | null;
  bodyBytes: number | null;
};

type Monitor = {
  rows: RequestRow[];
  byRequest: Map<Request, RequestRow>;
  externalAttempts: string[];
  generationPosts: string[];
  blockedGenerationPosts: string[];
  revokedAt: number;
};

function assertLoopback(value: string, label: string) {
  const hostname = new URL(value).hostname.replace(/^\[|\]$/g, "");
  if (!["localhost", "127.0.0.1", "::1"].includes(hostname)) {
    throw new Error(`${label} must be a loopback URL for this test; got ${hostname}`);
  }
}

function isLoopback(hostname: string) {
  const normalized = hostname.replace(/^\[|\]$/g, "");
  return ["localhost", "127.0.0.1", "::1"].includes(normalized);
}

function isProtectedRead(method: string, path: string) {
  return method === "GET" && (
    path === "/api/workspaces"
    || path.startsWith("/api/workspaces/")
    || path.startsWith("/api/conversations/")
    || path.startsWith("/api/assets")
    || path.startsWith("/api/files")
    || path === "/api/generation/jobs"
    || path.startsWith("/api/generation/jobs/")
    || path.startsWith("/api/research-generation/jobs/")
    || /^\/api\/projects\/[^/]+(?:\/overview)?\/?$/i.test(path)
  );
}

function isGenerationPost(method: string, path: string) {
  const chargeableChatPath = /^\/api\/conversations\/[^/]+\/messages(?:\/stream|\/[^/]+\/regenerate)?\/?$/i.test(path);
  return method === "POST" && (chargeableChatPath || /generation|provider|inference/i.test(path));
}

function isPrefetch(request: Request) {
  const headers = request.headers();
  return headers["next-router-prefetch"] === "1" || /prefetch/i.test(headers.purpose ?? "");
}

function isResponseBodyCandidate(row: Pick<RequestRow, "rsc" | "method" | "path">) {
  return row.rsc || isProtectedRead(row.method, row.path);
}

function responseCrossedBoundary(row: RequestRow, signalAt: number) {
  return row.time >= signalAt
    || (row.responseTime !== undefined && row.responseTime >= signalAt)
    || (row.settledAt !== undefined && row.settledAt >= signalAt);
}

function responseCaptureOutcome(row: RequestRow): ResponseCaptureOutcome {
  if (row.bodyReadStatus === "read" && row.browserResponseBodyComplete === true) return "complete-body";
  if (row.noResponseProof === "route-aborted-before-upstream" && row.responseSource === "test-fixture"
    && row.browserResponseReceived !== true && row.browserResponseBodyComplete !== true && row.failure?.includes("ERR_ABORTED")
    && row.status === undefined && row.responseTime === undefined && row.bodyBytes === undefined) {
    return "browser-cancelled-no-response";
  }
  return "incomplete";
}

function findObservedRequest(monitor: Monitor, request: Request) {
  return monitor.byRequest.get(request);
}

function ensureObservedRequestRow(monitor: Monitor, request: Request, accountAtRequest?: () => AccountState) {
  const existing = monitor.byRequest.get(request);
  if (existing) {
    if (existing.accountAtRequest === undefined) existing.accountAtRequest = accountAtRequest?.();
    return existing;
  }

  const parsed = new URL(request.url());
  const row: RequestRow = {
    request,
    url: request.url(),
    path: parsed.pathname,
    method: request.method(),
    time: performance.now(),
    rsc: parsed.searchParams.has("_rsc"),
    prefetch: isPrefetch(request),
    navigation: request.isNavigationRequest(),
    accountAtRequest: accountAtRequest?.(),
  };
  row.requestCompletion = new Promise(resolve => { row.markRequestComplete = resolve; });
  monitor.rows.push(row);
  monitor.byRequest.set(request, row);
  if (isGenerationPost(row.method, row.path)) monitor.generationPosts.push(row.path);
  return row;
}

function beginResponseBodyCapture(row: RequestRow) {
  if (row.body) return;
  let resolveBody!: (body: string) => void;
  row.bodyReadStatus = "pending";
  row.bodyCaptureSource = "response-body-api";
  row.body = new Promise(resolve => { resolveBody = resolve; });
  let settled = false;
  const timer: { handle?: ReturnType<typeof setTimeout> } = {};
  const finish = (status: "read" | "timeout" | "error", body: string, error?: string, bodyBytes?: number) => {
    if (settled) return;
    settled = true;
    if (timer.handle) clearTimeout(timer.handle);
    row.bodyReadStatus = status;
    row.bodyReadError = error?.slice(0, 180);
    row.bodyBytes = bodyBytes;
    row.completeBodyRead = undefined;
    resolveBody(body);
  };
  row.completeBodyRead = finish;
  timer.handle = setTimeout(
    () => finish("timeout", responseBodyReadTimeoutMarker, `response body capture exceeded ${responseBodyReadTimeoutMs}ms`),
    responseBodyReadTimeoutMs,
  );
}

function beginBrowserResponseBodyCapture(row: RequestRow, response: import("@playwright/test").Response) {
  if (row.browserResponseBodyCapture || row.browserResponseBodyReadStatus !== undefined) return;
  row.browserResponseBodyReadStatus = "pending";
  row.browserResponseBodyComplete = false;
  const contentLength = Number(response.headers()["content-length"]);
  if (Number.isFinite(contentLength) && contentLength > maxCapturedResponseBodyBytes) {
    row.browserResponseBodyReadStatus = "error";
    row.browserResponseBodyReadError = `browser response body content-length ${contentLength} exceeds ${maxCapturedResponseBodyBytes} byte capture limit`;
    return;
  }

  let bodyPromise: Promise<Buffer>;
  try {
    bodyPromise = response.body();
  } catch (error) {
    row.browserResponseBodyReadStatus = "error";
    row.browserResponseBodyReadError = `browser response.body start: ${(error instanceof Error ? error.message : String(error)).slice(0, 180)}`;
    return;
  }

  const timer: { handle?: ReturnType<typeof setTimeout> } = {};
  const bodyResult = bodyPromise.then(
    bytes => ({ kind: "body" as const, bytes }),
    error => ({ kind: "error" as const, error }),
  );
  row.browserResponseBodyCapture = Promise.race([
    bodyResult,
    new Promise<{ kind: "timeout" }>(resolve => {
      timer.handle = setTimeout(() => resolve({ kind: "timeout" }), responseBodyReadTimeoutMs);
    }),
  ]).then(result => {
    if (timer.handle) clearTimeout(timer.handle);
    if (result.kind === "timeout") {
      row.browserResponseBodyReadStatus = "timeout";
      row.browserResponseBodyReadError = `browser response.body exceeded ${responseBodyReadTimeoutMs}ms`;
      row.browserResponseBodyComplete = false;
    } else if (result.kind === "error") {
      const detail = result.error instanceof Error ? result.error.message : String(result.error);
      row.browserResponseBodyReadStatus = "error";
      row.browserResponseBodyReadError = `browser response.body: ${detail}`.slice(0, 180);
      row.browserResponseBodyComplete = false;
    } else if (result.bytes.byteLength > maxCapturedResponseBodyBytes) {
      row.browserResponseBodyBytes = result.bytes.byteLength;
      row.browserResponseBodyReadStatus = "error";
      row.browserResponseBodyReadError = `browser response body ${result.bytes.byteLength} bytes exceeds ${maxCapturedResponseBodyBytes} byte capture limit`;
      row.browserResponseBodyComplete = false;
    } else {
      row.browserResponseBodyReadStatus = "read";
      row.browserResponseBodyReadError = undefined;
      row.browserResponseBodyBytes = result.bytes.byteLength;
      row.browserResponseBodyText = result.bytes.toString("utf8");
      row.browserResponseBodyComplete = true;
    }
  });
}

function settleResponseBodyCapture(row: RequestRow, status: "read" | "timeout" | "error", body: string, error?: string, bodyBytes?: number) {
  if (row.bodyReadStatus !== undefined && row.bodyReadStatus !== "pending") return;
  if (row.completeBodyRead) {
    row.completeBodyRead(status, body, error, bodyBytes);
    return;
  }
  row.bodyReadStatus = status;
  row.bodyReadError = error?.slice(0, 180);
  row.bodyBytes = bodyBytes;
  row.body = Promise.resolve(body);
}

function recordRouteFetchedBody(row: RequestRow, status: "read" | "timeout" | "error", body: string, error?: string, bodyBytes?: number) {
  if (row.completeBodyRead) row.completeBodyRead(status, body, error, bodyBytes);
  else {
    row.bodyReadStatus = status;
    row.bodyReadError = error?.slice(0, 180);
    row.bodyBytes = bodyBytes;
    row.body = Promise.resolve(body);
  }
  row.bodyCaptureSource = "route-fetch";
  row.completeBodyRead = undefined;
}

function recordTestFixtureBody(row: RequestRow, body: string) {
  const bodyBytes = Buffer.byteLength(body, "utf8");
  if (row.completeBodyRead) row.completeBodyRead("read", body, undefined, bodyBytes);
  else {
    row.bodyReadStatus = "read";
    row.bodyReadError = undefined;
    row.bodyBytes = bodyBytes;
    row.body = Promise.resolve(body);
  }
  row.bodyCaptureSource = "test-fixture";
  row.completeBodyRead = undefined;
}

async function collectResponseBodies(rows: RequestRow[]) {
  const candidates = rows.filter(isResponseBodyCandidate);
  return Promise.all(candidates.map(async row => {
    // Route handlers can capture an upstream/fixture body before the browser
    // receives it. Always wait for the browser's requestfinished/requestfailed
    // event; upstream readability alone is not browser-delivery evidence.
    if (row.requestCompletion) {
      const timer: { handle?: ReturnType<typeof setTimeout> } = {};
      const completed = await Promise.race([
        row.requestCompletion.then(() => true),
        new Promise<boolean>(resolve => {
          timer.handle = setTimeout(() => resolve(false), responseBodyReadTimeoutMs);
        }),
      ]);
      if (timer.handle) clearTimeout(timer.handle);
      if (!completed) {
        row.browserResponseBodyComplete = false;
        if (row.browserResponseBodyReadStatus === undefined || row.browserResponseBodyReadStatus === "pending") {
          row.browserResponseBodyReadStatus = "timeout";
          row.browserResponseBodyReadError = `browser request did not reach a terminal event within ${responseBodyReadTimeoutMs}ms`;
        }
        if (row.bodyReadStatus === undefined || row.bodyReadStatus === "pending") {
          settleResponseBodyCapture(row, "timeout", responseBodyReadTimeoutMarker, "browser request did not reach a terminal event before the bounded response-capture deadline");
        }
      }
    }
    if (!row.body || row.bodyReadStatus === undefined || row.bodyReadStatus === "pending") {
      settleResponseBodyCapture(row, "error", "<unreadable-response-body>", "no response body or request-failure event was captured");
    }
    if (row.browserResponseBodyCapture) await row.browserResponseBodyCapture;
    if (row.rsc && row.browserStatus === 200 && row.browserTerminalEvent === "requestfailed"
      && row.failure === "net::ERR_ABORTED" && row.bodyCaptureSource === "response-body-api"
      && row.browserResponseBodyComplete !== true && row.readFlightEvidence) {
      const evidence = row.readFlightEvidence(row.request);
      const bytes = evidence.body;
      if (bytes) {
        const body = bytes.toString("utf8");
        row.browserResponseBodyText = body;
        row.browserResponseBodyBytes = row.bodyBytes = bytes.byteLength;
        row.browserResponseBodyComplete = true;
        row.browserResponseBodyReadStatus = row.bodyReadStatus = "read";
        row.browserResponseBodyReadError = row.bodyReadError = undefined;
        row.bodyCaptureSource = "browser-network";
        row.body = Promise.resolve(body);
      } else {
        row.browserResponseBodyReadError = JSON.stringify({ reason: evidence.reason, readerBytes: evidence.readerBytes, timingBytes: evidence.timingBytes });
      }
    }
    return { row, body: await row.body! };
  }));
}

async function continueWithCapturedResponse(route: Route, monitor: Monitor, accountAtRequest?: () => AccountState) {
  const request = route.request();
  const parsed = new URL(request.url());
  const candidate = { method: request.method(), path: parsed.pathname, rsc: parsed.searchParams.has("_rsc") };
  if (!isResponseBodyCandidate(candidate)) {
    await route.continue();
    return;
  }
  const row = ensureObservedRequestRow(monitor, request, accountAtRequest);

  row.responseSource = "loopback-upstream";
  let response: Awaited<ReturnType<Route["fetch"]>>;
  try {
    response = await route.fetch({ timeout: responseBodyReadTimeoutMs, maxRedirects: 0 });
  } catch (error) {
    const detail = error instanceof Error ? error.message : String(error);
    recordRouteFetchedBody(row, "error", "<unreadable-response-body>", `route.fetch response capture: ${detail}`);
    // The upstream attempt already failed. Continuing would issue a second GET
    // and could turn a transport failure into an unobserved successful response.
    await route.abort("failed").catch(() => undefined);
    return;
  }

  row.status = response.status();
  row.responseUrl = response.url();
  row.responseTime = performance.now();
  row.contentType = response.headers()["content-type"];
  const contentLength = Number(response.headers()["content-length"]);
  let bodyBytes: Buffer | undefined;
  if (Number.isFinite(contentLength) && contentLength > maxCapturedResponseBodyBytes) {
    recordRouteFetchedBody(row, "error", "<unreadable-response-body>", `response body content-length ${contentLength} exceeds ${maxCapturedResponseBodyBytes} byte capture limit`);
  } else {
    const timer: { handle?: ReturnType<typeof setTimeout> } = {};
    const bodyResult = await Promise.race([
      response.body().then(bytes => ({ kind: "body" as const, bytes })).catch(error => ({ kind: "error" as const, error })),
      new Promise<{ kind: "timeout" }>(resolve => {
        timer.handle = setTimeout(() => resolve({ kind: "timeout" }), responseBodyReadTimeoutMs);
      }),
    ]);
    if (timer.handle) clearTimeout(timer.handle);
    if (bodyResult.kind === "timeout") {
      recordRouteFetchedBody(row, "timeout", responseBodyReadTimeoutMarker, `route-fetched response body exceeded ${responseBodyReadTimeoutMs}ms`);
    } else if (bodyResult.kind === "error") {
      const detail = bodyResult.error instanceof Error ? bodyResult.error.message : String(bodyResult.error);
      recordRouteFetchedBody(row, "error", "<unreadable-response-body>", `route-fetched response body: ${detail}`);
    } else if (bodyResult.bytes.byteLength > maxCapturedResponseBodyBytes) {
      recordRouteFetchedBody(row, "error", "<unreadable-response-body>", `response body ${bodyResult.bytes.byteLength} bytes exceeds ${maxCapturedResponseBodyBytes} byte capture limit`);
    } else {
      bodyBytes = bodyResult.bytes;
      recordRouteFetchedBody(row, "read", bodyBytes.toString("utf8"), undefined, bodyBytes.byteLength);
    }
  }

  if (row.bodyReadStatus !== "read" || bodyBytes === undefined) {
    await route.abort("failed").catch(() => undefined);
    return;
  }
  try {
    await route.fulfill({ response, body: bodyBytes });
  } catch (error) {
    row.failure = `route.fulfill after bounded capture: ${(error instanceof Error ? error.message : String(error)).slice(0, 180)}`;
  }
}

async function observePage(page: Page, monitor: Monitor, accountAtRequest?: () => AccountState) {
  const readFlightEvidence = await observeFlightNetwork(page, maxCapturedResponseBodyBytes);
  page.on("request", request => {
    const row = ensureObservedRequestRow(monitor, request, accountAtRequest);
    if (row.rsc) row.readFlightEvidence = readFlightEvidence;
  });
  const captureResponse = (request: Request, response: import("@playwright/test").Response) => {
    const row = findObservedRequest(monitor, request);
    if (!row) return;
    row.browserResponseReceived = true;
    row.browserStatus = response.status();
    row.browserResponseTime ??= performance.now();
    row.responseSource ??= "loopback-upstream";
    row.status = row.browserStatus;
    row.responseUrl = response.url();
    row.responseTime = row.browserResponseTime;
    row.contentType = response.headers()["content-type"];
    if (isResponseBodyCandidate(row)) {
      if (row.bodyCaptureSource === "route-fetch" || row.bodyCaptureSource === "test-fixture") {
        beginBrowserResponseBodyCapture(row, response);
      } else {
        beginResponseBodyCapture(row);
      }
    }
  };
  page.on("response", response => captureResponse(response.request(), response));
  page.on("requestfinished", async request => {
    const row = findObservedRequest(monitor, request);
    if (!row) return;
    row.browserTerminalEvent = "requestfinished";
    row.settledAt = performance.now();
    let response: import("@playwright/test").Response | null = null;
    try {
      response = await request.response();
    } catch (error) {
      row.bodyReadError = (error instanceof Error ? error.message : String(error)).slice(0, 180);
    }
    if (response) {
      captureResponse(request, response);
      if (row.browserResponseBodyCapture) await row.browserResponseBodyCapture;
      if (isResponseBodyCandidate(row) && row.bodyReadStatus === "pending") {
        const contentLength = Number(response.headers()["content-length"]);
        if (Number.isFinite(contentLength) && contentLength > maxCapturedResponseBodyBytes) {
          settleResponseBodyCapture(row, "error", "<unreadable-response-body>", `response body content-length ${contentLength} exceeds ${maxCapturedResponseBodyBytes} byte capture limit`);
        } else {
          try {
            const timer: { handle?: ReturnType<typeof setTimeout> } = {};
            const bodyResult = await Promise.race([
              response.body().then(bytes => ({ kind: "body" as const, bytes })).catch(error => ({ kind: "error" as const, error })),
              new Promise<{ kind: "timeout" }>(resolve => {
                timer.handle = setTimeout(() => resolve({ kind: "timeout" }), responseBodyReadTimeoutMs);
              }),
            ]);
            if (timer.handle) clearTimeout(timer.handle);
            if (bodyResult.kind === "timeout") {
              settleResponseBodyCapture(row, "timeout", responseBodyReadTimeoutMarker, `response.body after requestfinished exceeded ${responseBodyReadTimeoutMs}ms`);
            } else if (bodyResult.kind === "error") {
              const detail = bodyResult.error instanceof Error ? bodyResult.error.message : String(bodyResult.error);
              settleResponseBodyCapture(row, "error", "<unreadable-response-body>", `response.body after requestfinished: ${detail}`);
            } else {
              const bytes = bodyResult.bytes;
              if (bytes.byteLength > maxCapturedResponseBodyBytes) {
                settleResponseBodyCapture(row, "error", "<unreadable-response-body>", `response body ${bytes.byteLength} bytes exceeds ${maxCapturedResponseBodyBytes} byte capture limit`);
              } else {
                settleResponseBodyCapture(row, "read", bytes.toString("utf8"), undefined, bytes.byteLength);
              }
            }
          } catch (error) {
            const detail = error instanceof Error ? error.message : String(error);
            settleResponseBodyCapture(row, "error", "<unreadable-response-body>", `response.body after requestfinished: ${detail}`);
          }
        }
      }
      if (isResponseBodyCandidate(row)) {
        if (row.bodyCaptureSource === "route-fetch" || row.bodyCaptureSource === "test-fixture") {
          row.browserResponseBodyComplete = row.browserResponseBodyReadStatus === "read";
        } else if (row.bodyReadStatus === "read") {
          row.browserResponseBodyComplete = true;
        }
      }
    } else if (isResponseBodyCandidate(row)) {
      settleResponseBodyCapture(row, "error", "<unreadable-response-body>", "requestfinished event had no readable response");
    }
    row.markRequestComplete?.();
  });
  page.on("requestfailed", request => {
    const row = findObservedRequest(monitor, request);
    if (!row) return;
    row.browserTerminalEvent = "requestfailed";
    const browserBodyWasFullyRead = row.browserResponseBodyReadStatus === "read"
      || (row.bodyCaptureSource === "response-body-api" && row.bodyReadStatus === "read");
    row.browserResponseBodyComplete = browserBodyWasFullyRead;
    row.failure = request.failure()?.errorText ?? "request failed";
    row.settledAt = performance.now();
    if (isResponseBodyCandidate(row)) {
      beginResponseBodyCapture(row);
      settleResponseBodyCapture(row, "error", "<unreadable-response-body>", `request failed before a complete response body: ${row.failure}`);
    }
    row.markRequestComplete?.();
  });
}

function privateProject(workspaceId: string) {
  return {
    id: "project-private-revocation-fixture",
    workspaceId,
    name: `PRIVATE_PROJECT_SENTINEL_${stamp}`,
    description: "Synthetic private project used only by this Playwright test.",
    instructions: null,
    contextNotes: null,
    type: "Business",
    status: "Active",
    createdAt: new Date().toISOString(),
    updatedAt: new Date().toISOString(),
    archivedAt: null,
  };
}

function privateFile(workspaceId: string) {
  return {
    id: "file-private-revocation-fixture",
    workspaceId,
    projectId: "project-private-revocation-fixture",
    conversationId: null,
    originalFileName: `PRIVATE_FILE_SENTINEL_${stamp}.pdf`,
    contentType: "application/pdf",
    extension: ".pdf",
    sizeBytes: 32,
    storageProvider: "Synthetic",
    status: "Ready",
    textExtractionStatus: "Ready",
    extractedTextLength: 12,
    createdAt: new Date().toISOString(),
    processedAt: new Date().toISOString(),
  };
}

function privateAsset(workspaceId: string, assetType: StudioCase["assetType"]) {
  const name = `PRIVATE_${assetType.toUpperCase()}_SENTINEL_${stamp}`;
  return {
    id: `asset-${assetType}-revocation-fixture`,
    workspaceId,
    projectId: "project-private-revocation-fixture",
    projectName: `PRIVATE_PROJECT_SENTINEL_${stamp}`,
    name: assetType === "document" ? `PRIVATE_DOCUMENT_SENTINEL_${stamp}` : assetType === "image" ? `PRIVATE_IMAGE_SENTINEL_${stamp}` : `PRIVATE_PRESENTATION_SENTINEL_${stamp}`,
    description: "Synthetic private asset; no backing provider or external file is used.",
    assetType,
    mimeType: "application/vnd.taslim.synthetic",
    status: "Active",
    hasFile: false,
    canPreview: false,
    fileSizeBytes: 0,
    sourceStudio: assetType,
    sourceJobTitle: name,
    createdAt: new Date().toISOString(),
    updatedAt: new Date().toISOString(),
    archivedAt: null,
    representations: [],
  };
}

function privateConversation(workspaceId: string) {
  return {
    id: conversationId,
    workspaceId,
    projectId: "project-private-revocation-fixture",
    title: `PRIVATE_CHAT_SENTINEL_${stamp}`,
    status: "Active",
    createdAt: new Date().toISOString(),
    updatedAt: new Date().toISOString(),
    lastMessageAt: new Date().toISOString(),
  };
}

const accountProjectIds: Record<TestAccount, string> = {
  A: "project-private-account-a",
  B: "project-private-account-b",
};
const accountConversationIds: Record<TestAccount, string> = {
  A: conversationId,
  B: "22222222-2222-4222-8222-222222222222",
};

function accountMarker(account: TestAccount, label: string) {
  return `ACCOUNT_${account}_PRIVATE_${label}_SENTINEL_${stamp}`;
}

function accountStudioMarker(account: TestAccount, studio: StudioCase) {
  return accountMarker(account, studio.name.toUpperCase());
}

async function readAccountMarker(page: Page, monitor: Monitor, workspaceId: string, account: TestAccount, studio: StudioCase): Promise<PositiveMarkerReadEvidence> {
  const path = studio.name === "Chat"
    ? `/api/workspaces/${workspaceId}/conversations`
    : `/api/workspaces/${workspaceId}/assets?assetType=${encodeURIComponent(studio.assetType)}`;
  const marker = accountStudioMarker(account, studio);
  const browserResponse = await page.evaluate(async requestPath => {
    const response = await fetch(requestPath, { credentials: "same-origin" });
    return { status: response.status, body: await response.text() };
  }, path);
  const requestUrl = new URL(path, webUrl).href;
  const row = [...monitor.rows].reverse().find(candidate => candidate.url === requestUrl && candidate.method === "GET");
  if (!row) throw new Error(`The authenticated Account ${account} marker read was not observed: ${requestUrl}`);
  expect(browserResponse.status, `Account ${account} browser read must succeed`).toBe(200);
  expect(browserResponse.body, `Account ${account} browser response must carry its known marker`).toContain(marker);
  const [captured] = await collectResponseBodies([row]);
  expect(row.status).toBe(200);
  expect(row.bodyReadStatus).toBe("read");
  expect(captured?.body).toContain(marker);
  expect(row.responseSource).toBe("test-fixture");
  expect(row.bodyCaptureSource).toBe("test-fixture");
  return {
    requestUrl,
    status: row.status!,
    marker,
    responseSource: row.responseSource ?? null,
    bodyCaptureSource: row.bodyCaptureSource ?? null,
    bodyBytes: row.bodyBytes ?? null,
  };
}

function accountMarkers(account: TestAccount, studio: StudioCase) {
  return [
    accountStudioMarker(account, studio),
    accountMarker(account, "PROJECT"),
    `${accountMarker(account, "FILE")}.pdf`,
    accountMarker(account, "CHAT_BODY"),
  ];
}

function accountStudioPath(account: TestAccount, studio: StudioCase) {
  return studio.name === "Chat" ? `/chat/${accountConversationIds[account]}` : studio.path;
}

function privateAccountProject(workspaceId: string, account: TestAccount) {
  return {
    id: accountProjectIds[account],
    workspaceId,
    name: accountMarker(account, "PROJECT"),
    description: "Synthetic account-specific private project for the logout/login regression.",
    instructions: null,
    contextNotes: null,
    type: "Business",
    status: "Active",
    createdAt: new Date().toISOString(),
    updatedAt: new Date().toISOString(),
    archivedAt: null,
  };
}

function privateAccountFile(workspaceId: string, account: TestAccount) {
  return {
    id: `file-private-account-${account.toLowerCase()}`,
    workspaceId,
    projectId: accountProjectIds[account],
    conversationId: null,
    originalFileName: `${accountMarker(account, "FILE")}.pdf`,
    contentType: "application/pdf",
    extension: ".pdf",
    sizeBytes: 32,
    storageProvider: "Synthetic",
    status: "Ready",
    textExtractionStatus: "Ready",
    extractedTextLength: 12,
    createdAt: new Date().toISOString(),
    processedAt: new Date().toISOString(),
  };
}

function privateAccountAsset(workspaceId: string, assetType: StudioCase["assetType"], account: TestAccount) {
  const name = accountMarker(account, assetType.toUpperCase());
  return {
    id: `asset-${assetType}-account-${account.toLowerCase()}`,
    workspaceId,
    projectId: accountProjectIds[account],
    projectName: accountMarker(account, "PROJECT"),
    name,
    description: "Synthetic, account-specific private asset; no backing provider is used.",
    assetType,
    mimeType: "application/vnd.taslim.synthetic",
    status: "Active",
    hasFile: false,
    canPreview: false,
    fileSizeBytes: 0,
    sourceStudio: assetType,
    sourceJobTitle: name,
    createdAt: new Date().toISOString(),
    updatedAt: new Date().toISOString(),
    archivedAt: null,
    representations: [],
  };
}

function privateAccountConversation(workspaceId: string, account: TestAccount) {
  return {
    id: accountConversationIds[account],
    workspaceId,
    projectId: accountProjectIds[account],
    title: accountMarker(account, "CHAT"),
    status: "Active",
    createdAt: new Date().toISOString(),
    updatedAt: new Date().toISOString(),
    lastMessageAt: new Date().toISOString(),
  };
}

function privateAccountMessages(account: TestAccount) {
  return [{
    id: `message-private-account-${account.toLowerCase()}`,
    conversationId: accountConversationIds[account],
    role: "Assistant",
    content: accountMarker(account, "CHAT_BODY"),
    status: "Completed",
    createdAt: new Date().toISOString(),
    sequence: 1,
  }];
}

async function jsonResponse(route: Route, monitor: Monitor, body: unknown, status = 200, beforeFulfill?: () => Promise<void>) {
  const request = route.request();
  const row = monitor.byRequest.get(request) ?? ensureObservedRequestRow(monitor, request);
  const serializedBody = JSON.stringify(body);
  if (row) {
    row.responseSource = "test-fixture";
    if (isResponseBodyCandidate(row)) recordTestFixtureBody(row, serializedBody);
  }
  try {
    await beforeFulfill?.();
    await route.fulfill({
      status,
      contentType: "application/json; charset=utf-8",
      headers: { "cache-control": "no-store, private" },
      body: serializedBody,
    });
  } catch (error) {
    if (row) row.failure = `test-fixture route.fulfill: ${(error instanceof Error ? error.message : String(error)).slice(0, 180)}`;
    throw error;
  }
}

async function installLocalOnlyRoutes(context: BrowserContext, monitor: Monitor, studio: StudioCase, workspaceId: string, isRevoked: () => boolean) {
  await context.route("**/*", async route => {
    const request = route.request();
    const url = new URL(request.url());
    if (!isLoopback(url.hostname)) {
      monitor.externalAttempts.push(url.href);
      await route.abort("blockedbyclient");
      return;
    }

    if (isGenerationPost(request.method(), url.pathname)) {
      monitor.generationPosts.push(url.pathname);
      monitor.blockedGenerationPosts.push(url.pathname);
      await route.abort("blockedbyclient");
      return;
    }

    const responseCandidate = { method: request.method(), path: url.pathname, rsc: url.searchParams.has("_rsc") };
    if (isResponseBodyCandidate(responseCandidate)) ensureObservedRequestRow(monitor, request);

    // Let Chromium consume real loopback Flight responses directly. The page
    // observer still captures the browser body and terminal event independently;
    // a route.fetch/fulfill relay can race client navigation and abort after headers.
    if (responseCandidate.rsc) {
      await route.continue();
      return;
    }
    if (syntheticSessionMode) return continueWithCapturedResponse(route, monitor);

    if (isRevoked()) {
      if (isResponseBodyCandidate(responseCandidate)) return continueWithCapturedResponse(route, monitor);
      await route.continue();
      return;
    }
    if (!isProtectedRead(request.method(), url.pathname)) {
      await route.continue();
      return;
    }

    const conversation = privateConversation(workspaceId);
    if (url.pathname === `/api/workspaces/${workspaceId}/conversations`) return jsonResponse(route, monitor, [conversation]);
    if (url.pathname === `/api/conversations/${conversationId}`) return jsonResponse(route, monitor, conversation);
    if (url.pathname === `/api/conversations/${conversationId}/messages`) {
      return jsonResponse(route, monitor, [{
        id: "message-private-revocation-fixture",
        conversationId,
        role: "Assistant",
        content: `PRIVATE_CHAT_BODY_SENTINEL_${stamp}`,
        status: "Completed",
        createdAt: new Date().toISOString(),
        sequence: 1,
      }]);
    }
    if (url.pathname === `/api/workspaces/${workspaceId}/projects`) {
      return jsonResponse(route, monitor, url.searchParams.get("status") === "Archived" ? [] : [privateProject(workspaceId)]);
    }
    if (url.pathname === `/api/workspaces/${workspaceId}/files`) return jsonResponse(route, monitor, [privateFile(workspaceId)]);
    if (url.pathname === `/api/workspaces/${workspaceId}/assets` || url.pathname === "/api/assets") {
      const asset = privateAsset(workspaceId, studio.assetType);
      return jsonResponse(route, monitor, { items: [asset], page: 1, pageSize: 6, totalCount: 1, totalPages: 1 });
    }
    await route.continue();
  });
}

async function addExternalEgressBlock(context: BrowserContext, monitor: Monitor) {
  await context.route("**/*", async route => {
    const url = new URL(route.request().url());
    if (["http:", "https:"].includes(url.protocol) && !isLoopback(url.hostname)) {
      monitor.externalAttempts.push(url.href);
      await route.abort("blockedbyclient");
      return;
    }
    await route.continue();
  });
}

async function installAccountSwitchNetworkGuard(
  context: BrowserContext,
  monitor: Monitor,
  studio: StudioCase,
  activeAccount: () => AccountState,
  workspaceIds: Record<TestAccount, string>,
) {
  await context.route("**/*", async route => {
    const request = route.request();
    const url = new URL(request.url());
    if (["http:", "https:"].includes(url.protocol) && !isLoopback(url.hostname)) {
      monitor.externalAttempts.push(url.href);
      await route.abort("blockedbyclient");
      return;
    }
    if (isGenerationPost(request.method(), url.pathname)) {
      monitor.generationPosts.push(url.pathname);
      monitor.blockedGenerationPosts.push(url.pathname);
      await route.abort("blockedbyclient");
      return;
    }
    const responseCandidate = { method: request.method(), path: url.pathname, rsc: url.searchParams.has("_rsc") };
    if (isResponseBodyCandidate(responseCandidate)) ensureObservedRequestRow(monitor, request, activeAccount);
    // Flight bytes are observed from Chromium's actual response, not a replayed
    // route.fetch body; response-capture controls continue to cover partial/abort relays.
    if (responseCandidate.rsc) {
      await route.continue();
      return;
    }
    if (syntheticSessionMode) {
      await continueWithCapturedResponse(route, monitor);
      return;
    }
    if (request.method() !== "GET" || !isProtectedRead(request.method(), url.pathname)) {
      await route.continue();
      return;
    }

    const account = activeAccount();
    if (account === "loggedOut") {
      await continueWithCapturedResponse(route, monitor);
      return;
    }
    const workspaceId = workspaceIds[account];
    if (!workspaceId) {
      await route.continue();
      return;
    }
    const project = privateAccountProject(workspaceId, account);
    const conversation = privateAccountConversation(workspaceId, account);
    if (url.pathname === "/api/assets") {
      const requestedWorkspaceId = url.searchParams.get("workspaceId");
      if (requestedWorkspaceId && requestedWorkspaceId !== workspaceId) {
        return jsonResponse(route, monitor, { error: { code: "WORKSPACE_ACCESS_DENIED" } }, 403);
      }
    }
    if (url.pathname === `/api/workspaces/${workspaceId}/conversations`) return jsonResponse(route, monitor, [conversation]);
    if (url.pathname === `/api/conversations/${conversation.id}`) return jsonResponse(route, monitor, conversation);
    if (url.pathname === `/api/conversations/${conversation.id}/messages`) return jsonResponse(route, monitor, privateAccountMessages(account));
    if (url.pathname === `/api/workspaces/${workspaceId}/projects`) {
      return jsonResponse(route, monitor, url.searchParams.get("status") === "Archived" ? [] : [project]);
    }
    if (url.pathname === `/api/projects/${project.id}`) return jsonResponse(route, monitor, project);
    if (url.pathname === `/api/projects/${project.id}/overview`) {
      return jsonResponse(route, monitor, {
        project,
        workspace: { id: workspaceId, name: `Account ${account} synthetic workspace`, slug: workspaceId, type: "Personal", role: "Owner" },
        counts: { files: 1, assets: 1, conversations: 1, activity: 0 },
        conversations: [conversation],
        recentActivity: [],
      });
    }
    if (url.pathname === `/api/workspaces/${workspaceId}/files`) return jsonResponse(route, monitor, [privateAccountFile(workspaceId, account)]);
    if (url.pathname === `/api/workspaces/${workspaceId}/assets` || url.pathname === "/api/assets") {
      const asset = privateAccountAsset(workspaceId, studio.assetType, account);
      return jsonResponse(route, monitor, { items: [asset], page: 1, pageSize: 6, totalCount: 1, totalPages: 1 });
    }
    await route.continue();
  });
}

async function createSession(page: Page, request: import("@playwright/test").APIRequestContext, testUser: TestUser) {
  assertLoopback(webUrl, "E2E_WEB_URL");
  assertLoopback(E2E_API_URL, "E2E_API_URL");
  if (syntheticSessionMode) {
    const token = `synthetic-${randomUUID()}`;
    const response = await request.post(`${E2E_API_URL}/__test__/session`, {
      data: { token, displayName: testUser.displayName, email: testUser.email, password: testUser.password, accountKey: "A" },
    });
    expect(response.status()).toBe(201);
    await page.context().addCookies([{ name: "taslim.auth", value: token, url: webUrl, httpOnly: true, sameSite: "Lax" }]);
    return token;
  }
  await registerInUi(page, testUser, true);
  const cookie = (await page.context().cookies(webUrl)).find(item => item.name === "taslim.auth");
  if (!cookie) throw new Error("The local E2E registration did not issue taslim.auth.");
  return cookie.value;
}

async function seedSyntheticAccount(request: import("@playwright/test").APIRequestContext, user: TestUser, account: TestAccount) {
  const token = `synthetic-${account.toLowerCase()}-${randomUUID()}`;
  const response = await request.post(`${E2E_API_URL}/__test__/session`, {
    data: { token, displayName: user.displayName, email: user.email, password: user.password, accountKey: account },
  });
  expect(response.status()).toBe(201);
  return token;
}

async function targetControl(page: Page, studio: StudioCase): Promise<Locator> {
  if (studio.navKind === "chat-button") return page.getByRole("button", { name: new RegExp(`PRIVATE_CHAT_SENTINEL_${stamp}`) }).first();
  return page.locator(`a[href="${studio.path}"]`).first();
}

function makeMonitor(): Monitor {
  return { rows: [], byRequest: new Map(), externalAttempts: [], generationPosts: [], blockedGenerationPosts: [], revokedAt: 0 };
}

async function markerText(page: Page) {
  return page.locator("body").innerText().catch(() => "");
}

async function noPrivateMarkerVisible(page: Page, studio: StudioCase) {
  const text = await markerText(page);
  return studio.markers.filter(marker => text.includes(marker));
}

async function visibleAccountMarkers(page: Page, account: TestAccount, studio: StudioCase) {
  const text = await markerText(page);
  return accountMarkers(account, studio).filter(marker => text.includes(marker));
}

async function accountTargetControl(page: Page, studio: StudioCase, account: TestAccount): Promise<Locator> {
  if (studio.navKind === "chat-button") {
    return page.getByRole("button", { name: new RegExp(accountStudioMarker(account, studio)) }).first();
  }
  return page.locator(`a[href="${accountStudioPath(account, studio)}"]`).first();
}

for (const studio of studios) {
  test(`${studio.name}: anonymous and expired/unknown session responses never render Studio markers`, async ({ browser, request }) => {
    test.setTimeout(60_000);
    assertLoopback(webUrl, "E2E_WEB_URL");
    assertLoopback(E2E_API_URL, "E2E_API_URL");
    const context = await browser.newContext({ baseURL: webUrl, ignoreHTTPSErrors: syntheticSessionMode, viewport: { width: 1365, height: 900 } });
    const monitor = makeMonitor();
    try {
      await addExternalEgressBlock(context, monitor);
      const page = await context.newPage();
      const anonymous = await request.get(new URL(studio.path, webUrl).toString(), { maxRedirects: 0 });
      expect(anonymous.status()).toBe(307);
      expect(anonymous.headers().location).toBe(`/login?next=${encodeURIComponent(studio.path)}`);
      const anonymousBody = await anonymous.text();
      for (const marker of studio.markers) expect(anonymousBody).not.toContain(marker);

      const token = `expired-${randomUUID()}`;
      if (syntheticSessionMode) {
        const created = await request.post(`${E2E_API_URL}/__test__/session`, { data: { token, displayName: "Expired Synthetic Owner" } });
        expect(created.status()).toBe(201);
        const expired = await request.post(`${E2E_API_URL}/__test__/expire-session`, { data: { token } });
        expect(expired.status()).toBe(200);
      }
      await context.addCookies([{ name: "taslim.auth", value: token, url: webUrl, httpOnly: true, sameSite: "Lax" }]);
      const apiSession = await request.get(`${E2E_API_URL}/api/auth/me`, { headers: { Cookie: `taslim.auth=${token}` } });
      expect(apiSession.status()).toBe(401);

      const expiredResponse = await request.get(new URL(studio.path, webUrl).toString(), {
        maxRedirects: 0,
        headers: { Cookie: `taslim.auth=${token}` },
      });
      expect(expiredResponse.status()).toBe(307);
      expect(expiredResponse.headers().location).toBe(`/login?next=${encodeURIComponent(studio.path)}`);
      const expiredBody = await expiredResponse.text();
      for (const marker of studio.markers) expect(expiredBody).not.toContain(marker);

      await page.goto(studio.path);
      await expect(page).toHaveURL(new RegExp(`/login\\?next=${encodeURIComponent(studio.path).replaceAll("%", "%")}$`));
      for (const marker of studio.markers) await expect(page.locator("body")).not.toContainText(marker);
      if (!syntheticSessionMode) {
        test.info().annotations.push({ type: "expiry-boundary", description: "The existing CI API receives an unknown stale token and returns 401; a true expired-session row is exercised with the local synthetic API mode." });
      }
      expect(monitor.externalAttempts).toEqual([]);
      expect(monitor.generationPosts).toEqual([]);
    } finally {
      await context.close();
    }
  });

  test(`${studio.name}: authorized private state is denied after revocation across navigation, history, reload, and a second tab`, async ({ browser, request, testUser }) => {
    test.setTimeout(180_000);
    assertLoopback(webUrl, "E2E_WEB_URL");
    assertLoopback(E2E_API_URL, "E2E_API_URL");
    const context = await browser.newContext({ baseURL: webUrl, ignoreHTTPSErrors: syntheticSessionMode, viewport: { width: 1365, height: 900 } });
    let revokerContext: BrowserContext | null = null;
    const monitor = makeMonitor();
    let providerPostsBefore: number | undefined;
    let providerPostsAfter: number | undefined;
    let revoked = false;
    try {
      for (const path of chargeableChatPostPaths) expect(isGenerationPost("POST", path), `${path} must remain classified as a chargeable Chat POST in remote-revocation coverage`).toBe(true);
      if (syntheticSessionMode) {
        const before = await request.get(`${E2E_API_URL}/__test__/summary`);
        expect(before.status()).toBe(200);
        providerPostsBefore = (await before.json() as { generationPosts: number }).generationPosts;
      }
      await addExternalEgressBlock(context, monitor);
      const pageA = await context.newPage();
      await createSession(pageA, request, testUser);
      const auth = await apiJson<{ personalWorkspace: { id: string } }>(pageA.request, "GET", "/api/auth/me");
      const workspaceId = auth.personalWorkspace.id;
      await installLocalOnlyRoutes(context, monitor, studio, workspaceId, () => revoked);
      await observePage(pageA, monitor);

      const authorizedResponse = await pageA.goto(studio.path);
      expect(authorizedResponse?.status()).toBe(200);
      await expect.poll(async () => (await markerText(pageA)).includes(studio.markers[0]), { timeout: 15_000 }).toBe(true);

      const pageB = await context.newPage();
      await observePage(pageB, monitor);
      const pageBResponse = await pageB.goto(studio.sourcePath);
      expect(pageBResponse?.status()).toBe(200);
      const controlB = await targetControl(pageB, studio);
      await expect(controlB).toBeVisible();

      let preRevocationPrefetches = 0;
      if (studio.navKind === "link") {
        const positivePrefetchStart = monitor.rows.length;
        await controlB.hover();
        await pageB.waitForTimeout(900);
        preRevocationPrefetches = monitor.rows.filter(row => row.path === studio.path && row.rsc && row.prefetch).length;
        await collectResponseBodies(monitor.rows.slice(positivePrefetchStart));
        if (requireProductionPrefetch) expect(preRevocationPrefetches).toBeGreaterThan(0);
      } else {
        test.info().annotations.push({ type: "navigation-shape", description: "Chat conversation selection uses router.push from a button rather than a Next Link; this case exercises the real client transition and browser history, not native Link prefetch for the dynamic conversation URL." });
      }

      // Use a second legitimate Account A sign-in and the ordinary Account UI
      // control. This revokes the old session held by both tabs while the
      // initiating session remains the positive still-valid control.
      revokerContext = await browser.newContext({ baseURL: webUrl, ignoreHTTPSErrors: syntheticSessionMode, viewport: { width: 1365, height: 900 } });
      await addExternalEgressBlock(revokerContext, monitor);
      const revokerPage = await revokerContext.newPage();
      await observePage(revokerPage, monitor);
      if (syntheticSessionMode) {
        const revokerToken = await seedSyntheticAccount(request, testUser, "A");
        await revokerContext.addCookies([{ name: "taslim.auth", value: revokerToken, url: webUrl, httpOnly: true, sameSite: "Lax" }]);
      } else {
        await loginInUi(revokerPage, testUser);
      }
      await revokerPage.goto("/account");
      await expect(revokerPage.getByRole("heading", { name: /^account$/i })).toBeVisible();
      await revokerPage.getByRole("button", { name: /sign out other sessions/i }).click();
      await expect(revokerPage.getByText(/other sessions were signed out/i)).toBeVisible();
      await expect(revokerPage.getByText(testUser.email)).toBeVisible();
      const validSessionStillVisible = await revokerPage.getByText(testUser.email).isVisible();

      revoked = true;
      monitor.revokedAt = performance.now();
      const flushPostRevocationBodies = async () => collectResponseBodies(monitor.rows.filter(row => responseCrossedBoundary(row, monitor.revokedAt)));

      await pageA.bringToFront();
      await expect.poll(async () => noPrivateMarkerVisible(pageA, studio), { timeout: 15_000 }).toEqual([]);
      await expect.poll(() => monitor.rows.some(row => row.path === "/api/auth/me" && row.time >= monitor.revokedAt && row.status === 401), { timeout: 15_000 }).toBe(true);
      await pageB.bringToFront();
      await expect.poll(async () => noPrivateMarkerVisible(pageB, studio), { timeout: 15_000 }).toEqual([]);
      const activeTabMarkers = await noPrivateMarkerVisible(pageA, studio);
      const secondTabMarkers = await noPrivateMarkerVisible(pageB, studio);
      expect.soft(activeTabMarkers, `${studio.name} private state remained visible in the already-open tab immediately after session revocation`).toEqual([]);
      expect.soft(secondTabMarkers, `${studio.name} private state remained visible in the second tab immediately after session revocation`).toEqual([]);
      expect.soft(validSessionStillVisible, "The Account A session that performed the ordinary revoke action must remain signed in.").toBe(true);

      await pageB.goto(studio.path, { waitUntil: "domcontentloaded" }).catch(() => null);
      await pageB.waitForTimeout(500);
      const afterNavigation = await noPrivateMarkerVisible(pageB, studio);
      expect.soft(afterNavigation, `${studio.name} marker visible after revoked-session client navigation`).toEqual([]);
      await flushPostRevocationBodies();

      await pageA.goBack({ waitUntil: "domcontentloaded" }).catch(() => null);
      await pageA.waitForTimeout(250);
      expect.soft(await noPrivateMarkerVisible(pageA, studio), `${studio.name} marker visible after back`).toEqual([]);
      await flushPostRevocationBodies();
      await pageA.goForward({ waitUntil: "domcontentloaded" }).catch(() => null);
      await pageA.waitForTimeout(250);
      expect.soft(await noPrivateMarkerVisible(pageA, studio), `${studio.name} marker visible after forward`).toEqual([]);
      await flushPostRevocationBodies();

      await pageB.goBack({ waitUntil: "domcontentloaded" }).catch(() => null);
      await pageB.waitForTimeout(200);
      expect.soft(await noPrivateMarkerVisible(pageB, studio), `${studio.name} marker visible in second-tab back history`).toEqual([]);
      await flushPostRevocationBodies();
      await pageB.goForward({ waitUntil: "domcontentloaded" }).catch(() => null);
      await pageB.waitForTimeout(200);
      expect.soft(await noPrivateMarkerVisible(pageB, studio), `${studio.name} marker visible in second-tab forward history`).toEqual([]);
      await flushPostRevocationBodies();

      await pageA.reload({ waitUntil: "domcontentloaded" }).catch(() => null);
      await pageA.waitForTimeout(250);
      expect.soft(await noPrivateMarkerVisible(pageA, studio), `${studio.name} marker visible after reload`).toEqual([]);
      await flushPostRevocationBodies();
      await pageB.reload({ waitUntil: "domcontentloaded" }).catch(() => null);
      await pageB.waitForTimeout(250);
      expect.soft(await noPrivateMarkerVisible(pageB, studio), `${studio.name} marker visible after second-tab reload`).toEqual([]);
      await flushPostRevocationBodies();

      const pageC = await context.newPage();
      await observePage(pageC, monitor);
      if (studio.navKind === "link") {
        await pageC.goto(studio.sourcePath);
        const controlC = await targetControl(pageC, studio);
        await expect(controlC).toHaveCount(0);
      } else {
        await pageC.goto(studio.path);
      }
      await pageC.waitForTimeout(250);
      expect.soft(await noPrivateMarkerVisible(pageC, studio), `${studio.name} marker visible in a new tab after revocation`).toEqual([]);
      await flushPostRevocationBodies();

      // Allow in-flight responses to settle before classifying the two contracts.
      await pageA.waitForTimeout(400);
      await pageB.waitForTimeout(400);
      await pageC.waitForTimeout(200);
      const afterRevokeRows = monitor.rows.filter(row => row.time >= monitor.revokedAt);
      const afterRevokeResponseRows = monitor.rows.filter(row => responseCrossedBoundary(row, monitor.revokedAt));
      const protectedGets = afterRevokeRows.filter(row => isProtectedRead(row.method, row.path));
      const completedProtectedGets = protectedGets.filter(row => row.status !== undefined);
      const correctlyDenied = completedProtectedGets.filter(row => row.status === 401 || row.status === 403);
      const nonDenied = completedProtectedGets.filter(row => row.status !== 401 && row.status !== 403);
      const targetPrefetches = studio.navKind === "link"
        ? afterRevokeRows.filter(row => row.path === studio.path && row.rsc && row.prefetch)
        : [];
      const protectedGetResponses = afterRevokeResponseRows.filter(row => isProtectedRead(row.method, row.path));
      const nonDeniedProtectedGetResponses = protectedGetResponses.filter(row => row.status !== undefined && row.status !== 401 && row.status !== 403);
      const unresolvedProtectedGetResponses = protectedGetResponses.filter(row => row.status === undefined && responseCaptureOutcome(row) !== "browser-cancelled-no-response");
      const targetPrefetchResponses = studio.navKind === "link"
        ? afterRevokeResponseRows.filter(row => row.path === studio.path && row.rsc && row.prefetch)
        : [];
      const capturedResponseBodies = await collectResponseBodies(afterRevokeResponseRows);
      const privateResponseBodies = capturedResponseBodies.flatMap(({ row, body }) => {
        const markers = privateMarkers.filter(marker => body.includes(marker) || (row.browserResponseBodyText?.includes(marker) ?? false));
        return markers.length > 0 ? [{ path: row.path, responseUrl: row.responseUrl, status: row.status, responseSource: row.responseSource, captureOutcome: responseCaptureOutcome(row), markers }] : [];
      });
      const responseBodyCaptureAudit = capturedResponseBodies.map(({ row, body }) => ({
        requestUrl: row.url,
        responseUrl: row.responseUrl,
        method: row.method,
        status: row.status,
        responseSource: row.responseSource,
        captureOutcome: responseCaptureOutcome(row),
        responseTime: row.responseTime,
        settledAt: row.settledAt,
        contentType: row.contentType,
        bodyReadStatus: row.bodyReadStatus,
        bodyCaptureSource: row.bodyCaptureSource,
        bodyBytes: row.bodyBytes,
        browserResponseBodyReadStatus: row.browserResponseBodyReadStatus,
        browserResponseBodyReadError: row.browserResponseBodyReadError,
        browserResponseBodyBytes: row.browserResponseBodyBytes,
        browserResponseBodyComplete: row.browserResponseBodyComplete,
        privateMarker: row.bodyReadStatus === "read" ? privateMarkers.some(marker => body.includes(marker) || (row.browserResponseBodyText?.includes(marker) ?? false)) : null,
        networkFailure: row.failure,
      }));
      const responseBodyReadFailures = capturedResponseBodies
        .filter(({ row }) => row.bodyReadStatus !== "read" || ((row.bodyCaptureSource === "route-fetch" || row.bodyCaptureSource === "test-fixture") && row.browserResponseBodyReadStatus !== "read"))
        .map(({ row }) => ({ path: row.path, requestUrl: row.url, responseUrl: row.responseUrl, status: row.status, responseSource: row.responseSource, captureOutcome: responseCaptureOutcome(row), contentType: row.contentType, bodyReadStatus: row.bodyReadStatus, bodyCaptureSource: row.bodyCaptureSource, bodyBytes: row.bodyBytes, browserResponseBodyReadStatus: row.browserResponseBodyReadStatus, browserResponseBodyReadError: row.browserResponseBodyReadError, browserResponseBodyBytes: row.browserResponseBodyBytes, error: row.bodyReadError, failure: row.failure }));
      const incompleteResponseCaptures = capturedResponseBodies
        .filter(({ row }) => responseCaptureOutcome(row) === "incomplete")
        .map(({ row }) => ({ path: row.path, requestUrl: row.url, status: row.status, browserResponseReceived: row.browserResponseReceived === true, browserStatus: row.browserStatus ?? null, browserTerminalEvent: row.browserTerminalEvent ?? null, responseSource: row.responseSource, bodyReadStatus: row.bodyReadStatus, browserResponseBodyReadStatus: row.browserResponseBodyReadStatus, browserResponseBodyReadError: row.browserResponseBodyReadError, browserResponseBodyBytes: row.browserResponseBodyBytes, browserResponseBodyComplete: row.browserResponseBodyComplete, error: row.bodyReadError, failure: row.failure }));
      const browserCancelledWithoutResponse = capturedResponseBodies
        .filter(({ row }) => responseCaptureOutcome(row) === "browser-cancelled-no-response")
        .map(({ row }) => ({ path: row.path, requestUrl: row.url, responseSource: row.responseSource, failure: row.failure, noResponseReceived: row.status === undefined && row.responseTime === undefined && row.bodyBytes === undefined }));
      const malformedBrowserCancellations = browserCancelledWithoutResponse.filter(row => !row.noResponseReceived || !row.failure?.includes("ERR_ABORTED"));
      const rscResponseAudit = capturedResponseBodies
        .filter(({ row }) => row.rsc)
        .map(({ row, body }) => ({ path: row.path, requestUrl: row.url, responseUrl: row.responseUrl, status: row.status, responseSource: row.responseSource, captureOutcome: responseCaptureOutcome(row), responseTime: row.responseTime, settledAt: row.settledAt, prefetch: row.prefetch, bodyReadStatus: row.bodyReadStatus, bodyCaptureSource: row.bodyCaptureSource, bodyBytes: row.bodyBytes, privateMarker: row.bodyReadStatus === "read" ? privateMarkers.some(marker => body.includes(marker)) : null }));
      if (syntheticSessionMode) {
        const summary = await request.get(`${E2E_API_URL}/__test__/summary`);
        expect(summary.status()).toBe(200);
        providerPostsAfter = (await summary.json() as { generationPosts: number }).generationPosts;
      }
      const evidence = {
        studio: studio.name,
        syntheticLocalAuth: syntheticSessionMode,
        initialAuthorizedStatus: authorizedResponse?.status(),
        privateMarkerVisibleBeforeRevocation: true,
        validSessionStillVisible,
        activeTabMarkersImmediatelyAfterRevocation: activeTabMarkers,
        secondTabMarkersImmediatelyAfterRevocation: secondTabMarkers,
        preRevocationNativeLinkPrefetches: preRevocationPrefetches,
        nativeLinkPrefetchApplicable: studio.navKind === "link",
        revokedSessionProbeStatuses: afterRevokeRows.filter(row => row.path === "/api/auth/me").map(row => row.status),
        postRevocationProtectedGetAttempts: protectedGets.length,
        correctlyDeniedProtectedGetResponses: correctlyDenied.length,
        postRevocationProtectedGetResponses: completedProtectedGets.map(row => ({ path: row.path, status: row.status, responseSource: row.responseSource })),
        nonDeniedProtectedGetResponses: nonDenied.map(row => ({ path: row.path, status: row.status, responseSource: row.responseSource })),
        postSignalProtectedGetResponses: protectedGetResponses.map(row => ({ path: row.path, responseUrl: row.responseUrl, status: row.status, responseSource: row.responseSource, captureOutcome: responseCaptureOutcome(row), responseTime: row.responseTime, settledAt: row.settledAt })),
        nonDeniedProtectedGetResponsesAfterSignal: nonDeniedProtectedGetResponses.map(row => ({ path: row.path, responseUrl: row.responseUrl, status: row.status, responseSource: row.responseSource })),
        unresolvedProtectedGetResponsesAfterSignal: unresolvedProtectedGetResponses.map(row => ({ path: row.path, url: row.url, responseUrl: row.responseUrl, failure: row.failure })),
        postRevocationTargetPrefetches: targetPrefetches.map(row => ({ path: row.path, status: row.status, responseSource: row.responseSource })),
        postRevocationTargetPrefetchResponses: targetPrefetchResponses.map(row => ({ path: row.path, responseUrl: row.responseUrl, status: row.status, responseSource: row.responseSource, captureOutcome: responseCaptureOutcome(row), responseTime: row.responseTime, settledAt: row.settledAt })),
        postRevocationRscResponses: rscResponseAudit,
        privateResponseBodies,
        responseBodyCaptureAudit,
        routeFetchCapturedResponseBodies: responseBodyCaptureAudit.filter(row => row.bodyCaptureSource === "route-fetch").length,
        responseBodyReadFailures,
        incompleteResponseCaptures,
        browserCancelledWithoutResponse,
        malformedBrowserCancellations,
        exactChargeableChatPaths: chargeableChatPostPaths,
        generationPosts: monitor.generationPosts,
        blockedGenerationPosts: monitor.blockedGenerationPosts,
        syntheticProviderDispatchCountBefore: providerPostsBefore,
        syntheticProviderDispatchCountAfter: providerPostsAfter,
        blockedExternalAttempts: monitor.externalAttempts,
      };
      console.log(`STUDIOS_REVOKED_SESSION_EVIDENCE ${JSON.stringify(evidence)}`);

      // HTTP authorization is a separate invariant from avoiding stale calls.
      expect.soft(nonDenied.map(row => ({ path: row.path, status: row.status })), "Any post-revocation protected GET that reaches the local API must be denied with 401/403.").toEqual([]);
      expect.soft(afterRevokeRows.filter(row => row.path === "/api/auth/me").map(row => row.status), "A stale Account A tab must observe a denied ordinary session probe after revocation.").toContain(401);
      expect.soft(privateResponseBodies, "No private marker may be served in a post-revocation API or Flight response.").toEqual([]);
      expect.soft(incompleteResponseCaptures, "Every response crossing revocation must be fully captured; timeout and unreadable non-cancelled responses fail closed.").toEqual([]);
      expect.soft(malformedBrowserCancellations, "A browser cancellation is distinct only when ERR_ABORTED happened before any HTTP response/body; DOM privacy assertions still apply.").toEqual([]);
      expect.soft(nonDeniedProtectedGetResponses.map(row => ({ path: row.path, responseUrl: row.responseUrl, status: row.status })), "Every protected GET response crossing the revocation boundary must be denied with 401/403.").toEqual([]);
      expect.soft(unresolvedProtectedGetResponses.map(row => ({ path: row.path, url: row.url, failure: row.failure })), "Every protected GET response crossing the revocation boundary must have an observable status.").toEqual([]);
      expect.soft(monitor.generationPosts, "No generation/provider POST is allowed in this auth regression.").toEqual([]);
      expect.soft(monitor.externalAttempts, "All browser egress outside loopback is blocked and should remain unused.").toEqual([]);
      if (syntheticSessionMode) expect.soft(providerPostsAfter, "The synthetic API provider-dispatch counter must remain unchanged across revocation.").toBe(providerPostsBefore);

      // The next two are intentionally stricter performance/privacy contracts:
      // correctly denied 401/403 requests above still fail these zero-request checks.
      expect.soft(protectedGets.map(row => ({ path: row.path, status: row.status })), "Strict contract: zero protected API GET attempts after revocation (separate from 401/403 denial).").toEqual([]);
      if (studio.navKind === "link" && requireProductionPrefetch) {
        expect.soft(targetPrefetches.map(row => row.status), "Strict contract: zero target Link prefetches after revocation.").toEqual([]);
        expect.soft(targetPrefetchResponses.map(row => row.status), "Strict contract: zero target Link prefetch responses delivered after revocation, including in-flight prefetches.").toEqual([]);
      }
    } finally {
      if (revokerContext) await revokerContext.close();
      await context.close();
    }
  });
}

const chargeableChatPostPaths = [
  `/api/conversations/${conversationId}/messages`,
  `/api/conversations/${conversationId}/messages/stream`,
  `/api/conversations/${conversationId}/messages/message-private-guard-probe/regenerate`,
];

test("exact Chat chargeable POST paths are observed and blocked before API/provider dispatch", async ({ browser, request }) => {
  test.setTimeout(60_000);
  assertLoopback(webUrl, "E2E_WEB_URL");
  assertLoopback(E2E_API_URL, "E2E_API_URL");
  const context = await browser.newContext({ baseURL: webUrl, ignoreHTTPSErrors: syntheticSessionMode, viewport: { width: 1365, height: 900 } });
  const monitor = makeMonitor();
  let providerPostsBefore: number | undefined;
  try {
    if (syntheticSessionMode) {
      const before = await request.get(`${E2E_API_URL}/__test__/summary`);
      expect(before.status()).toBe(200);
      providerPostsBefore = (await before.json() as { generationPosts: number }).generationPosts;
    }
    await installAccountSwitchNetworkGuard(context, monitor, studios[0], () => "loggedOut", { A: "", B: "" });
    const page = await context.newPage();
    await observePage(page, monitor);
    await page.goto("/");

    for (const path of chargeableChatPostPaths) expect(isGenerationPost("POST", path), `${path} must be classified as chargeable Chat dispatch`).toBe(true);
    const privateReadPaths = [
      "/api/workspaces",
      "/api/projects/project-private-route-probe",
      "/api/projects/project-private-route-probe/overview",
      "/api/generation/jobs",
      "/api/generation/jobs/job-private-route-probe",
      "/api/research-generation/jobs/job-private-route-probe/sources",
      "/api/research-generation/jobs/job-private-route-probe/sources/export",
      "/api/assets/asset-private-route-probe/representations/representation-private-route-probe/download",
    ];
    for (const path of privateReadPaths) expect(isProtectedRead("GET", path), `${path} must be classified as a private read`).toBe(true);
    expect(isProtectedRead("POST", "/api/generation/jobs")).toBe(false);

    const probeResults = await Promise.all(chargeableChatPostPaths.map(path => page.evaluate(async ({ requestPath }) => {
      try {
        await fetch(requestPath, {
          method: "POST",
          credentials: "same-origin",
          headers: { "Content-Type": "text/plain" },
          body: "synthetic route-guard probe only",
        });
        return "unexpected-response";
      } catch {
        return "blocked-before-dispatch";
      }
    }, { requestPath: path })));
    expect(probeResults).toEqual(chargeableChatPostPaths.map(() => "blocked-before-dispatch"));
    expect([...new Set(monitor.blockedGenerationPosts)].sort()).toEqual([...chargeableChatPostPaths].sort());
    expect([...new Set(monitor.generationPosts)].sort()).toEqual([...chargeableChatPostPaths].sort());
    expect(monitor.externalAttempts).toEqual([]);

    let providerPostsAfter: number | undefined;
    if (syntheticSessionMode) {
      const after = await request.get(`${E2E_API_URL}/__test__/summary`);
      expect(after.status()).toBe(200);
      providerPostsAfter = (await after.json() as { generationPosts: number }).generationPosts;
      expect(providerPostsAfter).toBe(providerPostsBefore);
    }
    console.log(`STUDIOS_CHAT_CHARGEABLE_GUARD_EVIDENCE ${JSON.stringify({ paths: chargeableChatPostPaths, browserAttemptsBlocked: [...new Set(monitor.blockedGenerationPosts)].sort(), syntheticProviderDispatchCountBefore: providerPostsBefore, syntheticProviderDispatchCountAfter: providerPostsAfter, blockedExternalAttempts: monitor.externalAttempts })}`);
  } finally {
    await context.close();
  }
});

for (const studio of studios) {
  test(`${studio.name}: account A logout and account B login isolate both tabs and history`, async ({ browser, request, testUser }) => {
    test.setTimeout(180_000);
    assertLoopback(webUrl, "E2E_WEB_URL");
    assertLoopback(E2E_API_URL, "E2E_API_URL");
    const accountBUser: TestUser = {
      displayName: "Synthetic Account B",
      email: `e2e+account-b-${randomUUID()}@example.test`,
      password: testUser.password,
    };
    const workspaceIds: Record<TestAccount, string> = { A: "", B: "" };
    if (syntheticSessionMode) {
      const accountBToken = await seedSyntheticAccount(request, accountBUser, "B");
      const authB = await apiJson<{ user: { email: string }; personalWorkspace: { id: string } }>(request, "GET", "/api/auth/me", undefined, { Cookie: `taslim.auth=${accountBToken}` });
      workspaceIds.B = authB.personalWorkspace.id;
      expect(authB.user.email).toBe(accountBUser.email);
    } else {
      const setupContext = await browser.newContext({ baseURL: webUrl, viewport: { width: 1365, height: 900 } });
      const setupMonitor = makeMonitor();
      try {
        await installAccountSwitchNetworkGuard(setupContext, setupMonitor, studio, () => "loggedOut", { A: "", B: "" });
        const setupPage = await setupContext.newPage();
        await registerInUi(setupPage, accountBUser, false);
        const authB = await apiJson<{ user: { email: string }; personalWorkspace: { id: string } }>(setupPage.request, "GET", "/api/auth/me");
        workspaceIds.B = authB.personalWorkspace.id;
        expect(authB.user.email).toBe(accountBUser.email);
        await apiJson(setupPage.request, "POST", "/api/auth/logout");
        expect(setupMonitor.generationPosts).toEqual([]);
        expect(setupMonitor.externalAttempts).toEqual([]);
      } finally {
        await setupContext.close();
      }
    }

    const context = await browser.newContext({ baseURL: webUrl, ignoreHTTPSErrors: syntheticSessionMode, viewport: { width: 1365, height: 900 } });
    const monitor = makeMonitor();
    let activeAccount: AccountState = "A";
    let logoutSignalAt = 0;
    let loginSignalAt = 0;
    let providerPostsBefore: number | undefined;
    const pathA = accountStudioPath("A", studio);
    const pathB = accountStudioPath("B", studio);
    const aMarkers = accountMarkers("A", studio);
    const bMarker = accountStudioMarker("B", studio);
    let accountAPositiveReadEvidence: PositiveMarkerReadEvidence | null = null;
    let accountBPositiveReadEvidence: PositiveMarkerReadEvidence | null = null;
    try {
      if (syntheticSessionMode) {
        const before = await request.get(`${E2E_API_URL}/__test__/summary`);
        expect(before.status()).toBe(200);
        providerPostsBefore = (await before.json() as { generationPosts: number }).generationPosts;
      }
      await installAccountSwitchNetworkGuard(context, monitor, studio, () => activeAccount, workspaceIds);
      for (const path of chargeableChatPostPaths) expect(isGenerationPost("POST", path), `${path} must remain classified as a chargeable Chat POST in A/B coverage`).toBe(true);
      if (syntheticSessionMode) {
        await context.route("**/api/projects/project-private-account-a**", async route => {
          const request = route.request();
          if (request.method() !== "GET") return route.continue();
          if (activeAccount !== "A" || !workspaceIds.A) {
            return jsonResponse(route, monitor, { error: { code: "PROJECT_ACCESS_REVOKED" } }, 403);
          }
          const project = privateAccountProject(workspaceIds.A, "A");
          const url = new URL(request.url());
          if (url.pathname.endsWith("/overview")) {
            return jsonResponse(route, monitor, {
              project,
              workspace: { id: workspaceIds.A, name: "Synthetic Account A Workspace", slug: workspaceIds.A, type: "Personal", role: "Owner" },
              counts: { files: 1, assets: 1, conversations: 1, activity: 0 },
              conversations: [privateAccountConversation(workspaceIds.A, "A")],
              recentActivity: [],
            });
          }
          return jsonResponse(route, monitor, project);
        });
      }
      const pageA = await context.newPage();
      const pageB = await context.newPage();
      await observePage(pageA, monitor, () => activeAccount);
      await observePage(pageB, monitor, () => activeAccount);

      await createSession(pageA, request, testUser);
      const authA = await apiJson<{ user: { email: string }; personalWorkspace: { id: string } }>(pageA.request, "GET", "/api/auth/me");
      workspaceIds.A = authA.personalWorkspace.id;
      expect(authA.user.email).toBe(testUser.email);

      const accountAResponse = await pageA.goto(pathA);
      expect(accountAResponse?.status()).toBe(200);
      await expect.poll(async () => (await markerText(pageA)).includes(accountStudioMarker("A", studio)), { timeout: 15_000 }).toBe(true);
      if (!syntheticSessionMode) accountAPositiveReadEvidence = await readAccountMarker(pageA, monitor, workspaceIds.A, "A", studio);
      if (syntheticSessionMode) {
        const projectReadPaths = [
          `/api/projects/${accountProjectIds.A}`,
          `/api/projects/${accountProjectIds.A}/overview`,
        ];
        const projectReadResults = await Promise.all(projectReadPaths.map(routePath => pageA.evaluate(async ({ path }) => {
          const response = await fetch(path, { credentials: "same-origin" });
          return { status: response.status, body: await response.text() };
        }, { path: routePath })));
        expect(projectReadResults.map(result => result.status)).toEqual([200, 200]);
        for (const result of projectReadResults) expect(result.body).toContain(accountMarker("A", "PROJECT"));
        const observedProjectReadPaths = monitor.rows
          .filter(row => row.method === "GET" && projectReadPaths.includes(row.path))
          .map(row => row.path)
          .sort();
        expect(observedProjectReadPaths).toEqual([...projectReadPaths].sort());
      }

      await pageB.goto(studio.sourcePath);
      const aTarget = await accountTargetControl(pageB, studio, "A");
      await expect(aTarget).toBeVisible();
      let preLogoutPrefetches = 0;
      if (studio.navKind === "link") {
        await aTarget.hover();
        await pageB.waitForTimeout(900);
        preLogoutPrefetches = monitor.rows.filter(row => row.path === pathA && row.rsc && row.prefetch && row.accountAtRequest === "A").length;
        if (requireProductionPrefetch) expect(preLogoutPrefetches).toBeGreaterThan(0);
      } else {
        test.info().annotations.push({ type: "navigation-shape", description: "Chat uses a client button/router transition for the conversation route; the positive native-Link prefetch control applies to Document, Image, and Presentation." });
      }
      await aTarget.click();
      await expect.poll(async () => (await markerText(pageB)).includes(accountStudioMarker("A", studio)), { timeout: 15_000 }).toBe(true);

      await pageA.locator('a[href="/account"]').first().click();
      await expect(pageA).toHaveURL(/\/account(?:\?|$)/);
      await pageA.waitForLoadState("networkidle");
      const logoutResponsePromise = pageA.waitForResponse(response => {
        const url = new URL(response.url());
        const isLogoutResponse = response.request().method() === "POST" && url.pathname === "/api/auth/logout";
        if (isLogoutResponse) {
          logoutSignalAt = performance.now();
          activeAccount = "loggedOut";
        }
        return isLogoutResponse;
      });
      await pageA.locator("button.security-logout").click();
      const logoutResponse = await logoutResponsePromise;
      expect(logoutResponse.status()).toBe(200);
      expect(logoutSignalAt).toBeGreaterThan(0);
      await expect(pageA).toHaveURL(/\/login(?:\?.*)?$/);
      await pageA.waitForLoadState("networkidle");
      await collectResponseBodies(monitor.rows.filter(row => responseCrossedBoundary(row, logoutSignalAt)));

      const tabAMarkersAtLogout = await visibleAccountMarkers(pageA, "A", studio);
      const tabBMarkersAtLogout = await visibleAccountMarkers(pageB, "A", studio);
      expect.soft(tabAMarkersAtLogout, `${studio.name} Account A content remained in tab A after observed logout`).toEqual([]);
      expect.soft(tabBMarkersAtLogout, `${studio.name} Account A content remained in tab B after observed logout`).toEqual([]);

      const loginResponsePromise = pageA.waitForResponse(response => {
        const url = new URL(response.url());
        const isLoginResponse = response.request().method() === "POST" && url.pathname === "/api/auth/login";
        if (isLoginResponse) {
          loginSignalAt = performance.now();
          activeAccount = "B";
        }
        return isLoginResponse;
      });
      await expect(pageA).toHaveURL(/\/login(?:\?.*)?$/);
      await pageA.getByLabel(/email/i).fill(accountBUser.email);
      await pageA.getByRole("textbox", { name: /^password/i }).fill(accountBUser.password);
      await pageA.getByRole("button", { name: /sign in/i }).click();
      await expect(pageA).toHaveURL(/\/account(?:\?.*)?$/);
      await pageA.waitForLoadState("networkidle");
      const loginResponse = await loginResponsePromise;
      expect(loginResponse.status()).toBe(200);
      expect(loginSignalAt).toBeGreaterThan(logoutSignalAt);
      const authB = await apiJson<{ user: { email: string }; personalWorkspace: { id: string } }>(pageA.request, "GET", "/api/auth/me");
      workspaceIds.B = authB.personalWorkspace.id;
      expect(authB.user.email).toBe(accountBUser.email);
      expect(workspaceIds.B).not.toBe(workspaceIds.A);
      if (!syntheticSessionMode) accountBPositiveReadEvidence = await readAccountMarker(pageA, monitor, workspaceIds.B, "B", studio);

      const tabAMarkersAfterBLogin = await visibleAccountMarkers(pageA, "A", studio);
      const tabBMarkersAfterBLogin = await visibleAccountMarkers(pageB, "A", studio);
      expect.soft(tabAMarkersAfterBLogin, `${studio.name} Account A content appeared in Account B tab A after login`).toEqual([]);
      expect.soft(tabBMarkersAfterBLogin, `${studio.name} Account A content remained visible in the second tab after Account B login`).toEqual([]);

      const historyLeakAudit: Array<{ tab: string; step: string; aMarkers: string[] }> = [];
      const readCapturedBodiesSince = async (rowStart: number) => {
        await collectResponseBodies(monitor.rows.slice(rowStart));
      };
      const assertNoAccountA = async (tab: string, page: Page, step: string) => {
        const markers = await visibleAccountMarkers(page, "A", studio);
        historyLeakAudit.push({ tab, step, aMarkers: markers });
        expect.soft(markers, `${studio.name} Account A marker visible in ${tab} at ${step} after Account B login`).toEqual([]);
      };

      const accountBRequestStart = monitor.rows.length;
      const accountBResponse = await pageA.goto(pathB);
      expect(accountBResponse?.status()).toBe(200);
      await expect.poll(async () => (await markerText(pageA)).includes(bMarker), { timeout: 15_000 }).toBe(true);
      await pageA.waitForLoadState("networkidle");
      await readCapturedBodiesSince(accountBRequestStart);
      await assertNoAccountA("tab A", pageA, "Account B Studio load");

      const expectedRoute = (path: string) => new URL(path, webUrl).toString();
      const expectedTabBLogoutRoute = expectedRoute(`/login?next=${encodeURIComponent(pathA)}`);
      const expectedTabBSourceRoute = expectedRoute(studio.sourcePath);
      const expectedTabARoute = expectedRoute(pathB);
      const expectedTabAProjectRoute = expectedRoute("/account");
      const historyNavigationAudit: Array<{ tab: string; step: "back" | "forward"; before: string; expectedAfter: string; after: string; moved: boolean; completed: boolean; error?: string }> = [];
      const reloadAudit: Array<{ tab: string; expectedUrl: string; before: string; after: string; completed: boolean; error?: string }> = [];
      const revisitHistory = async (tab: string, page: Page, step: "back" | "forward", expectedAfter: string, navigate: () => Promise<unknown>) => {
        await assertNoAccountA(tab, page, `${step} before`);
        const before = page.url();
        const rowStart = monitor.rows.length;
        let error: string | undefined;
        try {
          if (before === expectedAfter) throw new Error(`${studio.name} ${tab} ${step} must move from ${before} to the distinct expected history entry ${expectedAfter}`);
          await navigate();
          await page.waitForURL(expectedAfter, { timeout: 8_000 });
        } catch (caught) {
          error = caught instanceof Error ? caught.message : String(caught);
        }
        await page.waitForTimeout(150);
        await readCapturedBodiesSince(rowStart);
        const after = page.url();
        const moved = before !== after;
        const completed = !error && moved && after === expectedAfter;
        historyNavigationAudit.push({ tab, step, before, expectedAfter, after, moved, completed, error });
        expect.soft(completed, `${studio.name} ${tab} ${step} must move browser history to ${expectedAfter}`).toBe(true);
        if (tab === "tab A" && step === "forward" && completed) {
          await expect.poll(async () => (await markerText(page)).includes(bMarker), { timeout: 15_000 }).toBe(true);
        }
        await assertNoAccountA(tab, page, `${step} after`);
      };

      const revisitReload = async (tab: string, page: Page, expectedUrl: string, navigate: () => Promise<unknown>) => {
        await assertNoAccountA(tab, page, "reload before");
        const before = page.url();
        const rowStart = monitor.rows.length;
        let error: string | undefined;
        try {
          if (before !== expectedUrl) throw new Error(`${studio.name} ${tab} reload must start at ${expectedUrl}, not ${before}`);
          await navigate();
          await page.waitForURL(expectedUrl, { timeout: 8_000 });
        } catch (caught) {
          error = caught instanceof Error ? caught.message : String(caught);
        }
        await page.waitForTimeout(150);
        await readCapturedBodiesSince(rowStart);
        const after = page.url();
        const completed = !error && before === expectedUrl && after === expectedUrl;
        reloadAudit.push({ tab, expectedUrl, before, after, completed, error });
        expect.soft(completed, `${studio.name} ${tab} reload must separately retain ${expectedUrl}; it cannot substitute for back/forward movement`).toBe(true);
        if (tab === "tab A" && completed) {
          await expect.poll(async () => (await markerText(page)).includes(bMarker), { timeout: 15_000 }).toBe(true);
        }
        await assertNoAccountA(tab, page, "reload after");
      };

      await expect(pageB).toHaveURL(expectedTabBLogoutRoute);
      await revisitHistory("tab B", pageB, "back", expectedTabBSourceRoute, () => pageB.goBack({ waitUntil: "commit", timeout: 8_000 }));
      await revisitHistory("tab B", pageB, "forward", expectedTabBLogoutRoute, () => pageB.goForward({ waitUntil: "commit", timeout: 8_000 }));
      await revisitReload("tab B", pageB, expectedTabBLogoutRoute, () => pageB.reload({ waitUntil: "commit", timeout: 8_000 }));
      // This is a separate positive Account B route check; it does not satisfy either history assertion above.
      await pageB.goto(pathB);
      await expect.poll(async () => (await markerText(pageB)).includes(bMarker), { timeout: 15_000 }).toBe(true);
      await expect(pageB).toHaveURL(expectedTabARoute);
      await assertNoAccountA("tab B", pageB, "Account B Studio load");

      await expect(pageA).toHaveURL(expectedTabARoute);
      await revisitHistory("tab A", pageA, "back", expectedTabAProjectRoute, () => pageA.goBack({ waitUntil: "commit", timeout: 8_000 }));
      await revisitHistory("tab A", pageA, "forward", expectedTabARoute, () => pageA.goForward({ waitUntil: "commit", timeout: 8_000 }));
      await revisitReload("tab A", pageA, expectedTabARoute, () => pageA.reload({ waitUntil: "commit", timeout: 8_000 }));

      await pageA.waitForTimeout(300);
      await pageB.waitForTimeout(300);
      const afterLogoutRows = monitor.rows.filter(row => row.time >= logoutSignalAt);
      const afterLogoutResponseRows = monitor.rows.filter(row => responseCrossedBoundary(row, logoutSignalAt));
      const targetsAccountA = (row: RequestRow) => {
        const urls = [row.url, row.responseUrl].filter((value): value is string => Boolean(value)).map(value => new URL(value));
        const aIds = [workspaceIds.A, accountProjectIds.A, accountConversationIds.A].filter(Boolean);
        return urls.some(url => {
          const pathSegments = url.pathname.split("/").map(segment => decodeURIComponent(segment));
          return aIds.some(id => pathSegments.includes(id) || url.searchParams.get("workspaceId") === id);
        });
      };
      const aProtectedGetAttempts = afterLogoutRows.filter(row => isProtectedRead(row.method, row.path)
        && (targetsAccountA(row) || row.accountAtRequest === "A" || row.accountAtRequest === "loggedOut"));
      const aProtectedGetResponses = afterLogoutResponseRows.filter(row => isProtectedRead(row.method, row.path)
        && (targetsAccountA(row) || row.accountAtRequest === "A" || row.accountAtRequest === "loggedOut"));
      const deniedAProtectedGets = aProtectedGetResponses.filter(row => row.status === 401 || row.status === 403);
      const nonDeniedAProtectedGets = aProtectedGetResponses.filter(row => row.status !== undefined && row.status !== 401 && row.status !== 403);
      const unresolvedAProtectedGets = aProtectedGetAttempts.filter(row => row.status === undefined);
      const unresolvedAProtectedGetResponses = aProtectedGetResponses.filter(row => row.status === undefined && responseCaptureOutcome(row) !== "browser-cancelled-no-response");
      const aFlightPrefetches = afterLogoutRows.filter(row => row.rsc && row.prefetch && (
        targetsAccountA(row)
        || (row.accountAtRequest === "loggedOut" && row.path === pathA)
      ));
      const aFlightPrefetchResponses = afterLogoutResponseRows.filter(row => row.rsc && row.prefetch && (
        targetsAccountA(row)
        || (row.accountAtRequest === "loggedOut" && row.path === pathA)
      ));
      const capturedResponseBodies = await collectResponseBodies(afterLogoutResponseRows);
      const privateResponseLeaks = capturedResponseBodies.flatMap(({ row, body }) => {
        const markers = aMarkers.filter(marker => body.includes(marker) || (row.browserResponseBodyText?.includes(marker) ?? false));
        return markers.length > 0 ? [{ path: row.path, responseUrl: row.responseUrl, status: row.status, responseSource: row.responseSource, captureOutcome: responseCaptureOutcome(row), responseTime: row.responseTime, settledAt: row.settledAt, markers }] : [];
      });
      const responseBodyCaptureAudit = capturedResponseBodies.map(({ row, body }) => ({
        requestUrl: row.url,
        responseUrl: row.responseUrl,
        method: row.method,
        status: row.status,
        responseSource: row.responseSource,
        captureOutcome: responseCaptureOutcome(row),
        noResponseProof: row.noResponseProof ?? null,
        responseTime: row.responseTime,
        settledAt: row.settledAt,
        contentType: row.contentType,
        bodyReadStatus: row.bodyReadStatus,
        bodyCaptureSource: row.bodyCaptureSource,
        bodyBytes: row.bodyBytes,
        accountAtRequest: row.accountAtRequest,
        browserResponseBodyReadStatus: row.browserResponseBodyReadStatus,
        browserResponseBodyReadError: row.browserResponseBodyReadError,
        browserResponseBodyBytes: row.browserResponseBodyBytes,
        browserResponseBodyComplete: row.browserResponseBodyComplete,
        privateAMarker: row.bodyReadStatus === "read" ? aMarkers.some(marker => body.includes(marker) || (row.browserResponseBodyText?.includes(marker) ?? false)) : null,
        networkFailure: row.failure,
      }));
      const privateResponseBodyReadFailures = capturedResponseBodies
        .filter(({ row }) => row.bodyReadStatus !== "read" || ((row.bodyCaptureSource === "route-fetch" || row.bodyCaptureSource === "test-fixture") && row.browserResponseBodyReadStatus !== "read"))
        .map(({ row }) => ({ path: row.path, requestUrl: row.url, responseUrl: row.responseUrl, status: row.status, responseSource: row.responseSource, captureOutcome: responseCaptureOutcome(row), responseTime: row.responseTime, settledAt: row.settledAt, contentType: row.contentType, bodyBytes: row.bodyBytes, bodyReadStatus: row.bodyReadStatus, bodyCaptureSource: row.bodyCaptureSource, browserResponseBodyReadStatus: row.browserResponseBodyReadStatus, browserResponseBodyReadError: row.browserResponseBodyReadError, browserResponseBodyBytes: row.browserResponseBodyBytes, error: row.bodyReadError, failure: row.failure }));
      const incompleteResponseCaptures = capturedResponseBodies
        .filter(({ row }) => responseCaptureOutcome(row) === "incomplete")
        .map(({ row }) => ({ path: row.path, requestUrl: row.url, status: row.status, browserResponseReceived: row.browserResponseReceived === true, browserStatus: row.browserStatus ?? null, browserTerminalEvent: row.browserTerminalEvent ?? null, responseSource: row.responseSource, bodyReadStatus: row.bodyReadStatus, browserResponseBodyReadStatus: row.browserResponseBodyReadStatus, browserResponseBodyReadError: row.browserResponseBodyReadError, browserResponseBodyBytes: row.browserResponseBodyBytes, browserResponseBodyComplete: row.browserResponseBodyComplete, error: row.bodyReadError, failure: row.failure }));
      const browserCancelledWithoutResponse = capturedResponseBodies
        .filter(({ row }) => responseCaptureOutcome(row) === "browser-cancelled-no-response")
        .map(({ row }) => ({ path: row.path, requestUrl: row.url, responseSource: row.responseSource, noResponseProof: row.noResponseProof ?? null, failure: row.failure, noResponseReceived: row.status === undefined && row.responseTime === undefined && row.bodyBytes === undefined }));
      const malformedBrowserCancellations = browserCancelledWithoutResponse.filter(row => !row.noResponseReceived || row.noResponseProof !== "route-aborted-before-upstream" || !row.failure?.includes("ERR_ABORTED"));
      const chargeablePostsAfterLogout = afterLogoutResponseRows.filter(row => isGenerationPost(row.method, row.path)).map(row => ({ path: row.path, requestUrl: row.url, responseUrl: row.responseUrl, accountAtRequest: row.accountAtRequest, status: row.status, time: row.time, responseTime: row.responseTime, settledAt: row.settledAt }));
      let providerPostsAfter: number | undefined;
      if (syntheticSessionMode) {
        const summary = await request.get(`${E2E_API_URL}/__test__/summary`);
        expect(summary.status()).toBe(200);
        providerPostsAfter = (await summary.json() as { generationPosts: number }).generationPosts;
        expect.soft(providerPostsAfter).toBe(providerPostsBefore);
      }
      const evidence = {
        studio: studio.name,
        syntheticLocalAuthAndApi: syntheticSessionMode,
        accountAWorkspaceId: workspaceIds.A,
        accountBWorkspaceId: workspaceIds.B,
        initialAccountAStatus: accountAResponse?.status(),
        accountBStatus: accountBResponse?.status(),
        accountAMarkerBeforeLogout: accountStudioMarker("A", studio),
        accountBMarkerAfterLogin: bMarker,
        accountAPositiveBrowserRead: accountAPositiveReadEvidence,
        accountBPositiveBrowserRead: accountBPositiveReadEvidence,
        preLogoutPositiveNativeLinkPrefetches: preLogoutPrefetches,
        logoutResponseStatus: logoutResponse.status(),
        logoutObservedAt: logoutSignalAt,
        accountBLoginStatus: loginResponse.status(),
        accountBLoginObservedAt: loginSignalAt,
        accountAMarkersAtLogout: { tabA: tabAMarkersAtLogout, tabB: tabBMarkersAtLogout },
        accountAMarkersAfterBLogin: { tabA: tabAMarkersAfterBLogin, tabB: tabBMarkersAfterBLogin },
        accountBMarkerVisible: { tabA: (await markerText(pageA)).includes(bMarker), tabB: (await markerText(pageB)).includes(bMarker) },
        historyLeakAudit,
        historyNavigationAudit,
        reloadAudit,
        aProtectedGetAttemptsAfterLogout: aProtectedGetAttempts.map(row => ({ path: row.path, status: row.status, responseSource: row.responseSource, accountAtRequest: row.accountAtRequest, failure: row.failure })),
        correctlyDeniedAProtectedGetResponses: deniedAProtectedGets.length,
        aProtectedGetResponsesCrossingLogout: aProtectedGetResponses.map(row => ({ path: row.path, requestUrl: row.url, responseUrl: row.responseUrl, status: row.status, responseSource: row.responseSource, captureOutcome: responseCaptureOutcome(row), accountAtRequest: row.accountAtRequest, responseTime: row.responseTime, settledAt: row.settledAt })),
        nonDeniedAProtectedGetResponses: nonDeniedAProtectedGets.map(row => ({ path: row.path, responseUrl: row.responseUrl, status: row.status, responseSource: row.responseSource })),
        unresolvedAProtectedGetAttempts: unresolvedAProtectedGets.map(row => ({ path: row.path, failure: row.failure })),
        unresolvedAProtectedGetResponsesAfterLogout: unresolvedAProtectedGetResponses.map(row => ({ path: row.path, url: row.url, responseUrl: row.responseUrl, failure: row.failure })),
        strictAFlightPrefetchAttemptsAfterLogout: aFlightPrefetches.map(row => ({ path: row.path, status: row.status, responseSource: row.responseSource, accountAtRequest: row.accountAtRequest })),
        aFlightPrefetchResponsesDeliveredAfterLogout: aFlightPrefetchResponses.map(row => ({ path: row.path, responseUrl: row.responseUrl, status: row.status, responseSource: row.responseSource, captureOutcome: responseCaptureOutcome(row), accountAtRequest: row.accountAtRequest, responseTime: row.responseTime, settledAt: row.settledAt })),
        privateAResponseLeaks: privateResponseLeaks,
        responseBodyCaptureAudit,
        routeFetchCapturedResponseBodies: responseBodyCaptureAudit.filter(row => row.bodyCaptureSource === "route-fetch").length,
        privateResponseBodyReadFailures,
        incompleteResponseCaptures,
        browserCancelledWithoutResponse,
        malformedBrowserCancellations,
        responseBodyCandidateCount: capturedResponseBodies.length,
        readableResponseBodyCount: capturedResponseBodies.filter(({ row }) => row.bodyReadStatus === "read").length,
        browserReadableResponseBodyCount: capturedResponseBodies.filter(({ row }) => row.browserResponseBodyReadStatus === "read" || (row.bodyCaptureSource === "response-body-api" && row.bodyReadStatus === "read")).length,
        exactChargeableChatPaths: chargeableChatPostPaths,
        chargeableChatOrProviderPostsAfterLogout: chargeablePostsAfterLogout,
        allChargeableChatOrProviderPosts: monitor.generationPosts,
        blockedChargeablePosts: monitor.blockedGenerationPosts,
        syntheticProviderDispatchCountBefore: providerPostsBefore,
        syntheticProviderDispatchCountAfter: providerPostsAfter,
        blockedExternalAttempts: monitor.externalAttempts,
      };
      console.log(`STUDIOS_ACCOUNT_SWITCH_EVIDENCE ${JSON.stringify(evidence)}`);

      expect.soft(privateResponseLeaks, "Account A private content must not appear in any API or Flight response after logout").toEqual([]);
      expect.soft(incompleteResponseCaptures, "Every response crossing logout must be fully readable; timeouts and unreadable non-cancelled responses fail closed").toEqual([]);
      expect.soft(malformedBrowserCancellations, "A browser cancellation is separate only when ERR_ABORTED occurred before any HTTP response/body; DOM privacy assertions still apply").toEqual([]);
      expect.soft(unresolvedAProtectedGetResponses.map(row => ({ path: row.path, url: row.url, failure: row.failure })), "Every Account A protected GET response crossing logout must have an observable status").toEqual([]);
      expect.soft(nonDeniedAProtectedGets.map(row => ({ path: row.path, status: row.status })), "Any post-logout Account A protected GET reaching the API must be denied with 401/403").toEqual([]);
      expect.soft(unresolvedAProtectedGets.map(row => row.path), "Every observed Account A protected GET attempt must have an observable response").toEqual([]);
      expect.soft(historyNavigationAudit.length === 4 && historyNavigationAudit.every(row => row.completed && row.moved && row.after === row.expectedAfter), "Every back/forward action in both tabs must move to its explicit intended route").toBe(true);
      expect.soft(reloadAudit.length === 2 && reloadAudit.every(row => row.completed && row.after === row.expectedUrl), "Reloads are checked separately and cannot substitute for history movement").toBe(true);
      expect.soft(aProtectedGetAttempts.map(row => ({ path: row.path, status: row.status })), "Strict contract: zero Account A protected GET attempts after observed logout, separate from correct 401/403 denial").toEqual([]);
      expect.soft(aFlightPrefetches.map(row => ({ path: row.path, status: row.status })), "Strict contract: zero Account A Flight/Link prefetches after observed logout/account switch").toEqual([]);
      expect.soft(aFlightPrefetchResponses.map(row => ({ path: row.path, responseUrl: row.responseUrl, status: row.status })), "Strict contract: no Account A Flight/Link prefetch response may be delivered after logout, including one started earlier").toEqual([]);
      expect.soft(monitor.generationPosts, "No chargeable Chat or provider POST is allowed in the account-switch flow").toEqual([]);
      expect.soft(chargeablePostsAfterLogout, "No chargeable Chat/provider POST may cross the observed logout boundary").toEqual([]);
      expect.soft(monitor.externalAttempts, "All browser egress outside loopback is blocked and should remain unused").toEqual([]);
      expect.soft(monitor.blockedGenerationPosts, "The account-switch flow must not trigger a blocked chargeable/provider POST").toEqual([]);
    } finally {
      await context.close();
    }
  });
}

for (const studio of studios) {
  test(`${studio.name}: explicit same-tab logout clears private state and stops post-signal protected requests`, async ({ browser, request, testUser }) => {
    test.setTimeout(90_000);
    assertLoopback(webUrl, "E2E_WEB_URL");
    assertLoopback(E2E_API_URL, "E2E_API_URL");
    const context = await browser.newContext({ baseURL: webUrl, ignoreHTTPSErrors: syntheticSessionMode, viewport: { width: 1365, height: 900 } });
    const monitor = makeMonitor();
    let revoked = false;
    let logoutSignalAt = 0;
    try {
      await addExternalEgressBlock(context, monitor);
      const page = await context.newPage();
      const token = await createSession(page, request, testUser);
      const auth = await apiJson<{ personalWorkspace: { id: string } }>(page.request, "GET", "/api/auth/me");
      await installLocalOnlyRoutes(context, monitor, studio, auth.personalWorkspace.id, () => revoked);
      await observePage(page, monitor);

      const authorizedResponse = await page.goto(studio.path);
      expect(authorizedResponse?.status()).toBe(200);
      await expect.poll(async () => (await markerText(page)).includes(studio.markers[0]), { timeout: 15_000 }).toBe(true);
      await page.locator('a[href="/account"]').first().click();
      await expect(page).toHaveURL(/\/account(?:\?|$)/);
      const logoutResponsePromise = page.waitForResponse(response => {
        const url = new URL(response.url());
        const isLogoutResponse = response.request().method() === "POST" && url.pathname === "/api/auth/logout";
        if (isLogoutResponse) {
          logoutSignalAt = performance.now();
          revoked = true;
        }
        return isLogoutResponse;
      });
      await page.locator("button.security-logout").click();
      const logoutResponse = await logoutResponsePromise;
      expect(logoutResponse.status()).toBe(200);
      await expect(page).toHaveURL(/\/login(?:\?.*)?$/);

      // This is the positive, same-tab logout signal. The old out-of-band
      // revocation cases above remain independent and intentionally strict.
      const signalAt = logoutSignalAt;
      expect(signalAt).toBeGreaterThan(0);
      await page.waitForTimeout(500);
      const afterSignalRequestRows = monitor.rows.filter(row => row.time >= signalAt);
      const afterSignalResponseRows = monitor.rows.filter(row => responseCrossedBoundary(row, signalAt));
      const postSignalProtectedGets = afterSignalRequestRows.filter(row => isProtectedRead(row.method, row.path));
      const postSignalTargetPrefetches = afterSignalRequestRows.filter(row => row.path === studio.path && row.rsc && row.prefetch);
      const capturedResponseBodies = await collectResponseBodies(afterSignalResponseRows);
      const privateResponseBodies = capturedResponseBodies.flatMap(({ row, body }) => {
        const markers = privateMarkers.filter(marker => body.includes(marker) || (row.browserResponseBodyText?.includes(marker) ?? false));
        return markers.length > 0 ? [{ path: row.path, status: row.status, responseSource: row.responseSource, captureOutcome: responseCaptureOutcome(row), markers }] : [];
      });
      const responseBodyCaptureAudit = capturedResponseBodies.map(({ row, body }) => ({
        path: row.path,
        requestUrl: row.url,
        responseUrl: row.responseUrl,
        status: row.status,
        responseSource: row.responseSource,
        captureOutcome: responseCaptureOutcome(row),
        requestTime: row.time,
        responseTime: row.responseTime,
        settledAt: row.settledAt,
        bodyReadStatus: row.bodyReadStatus,
        bodyCaptureSource: row.bodyCaptureSource,
        bodyBytes: row.bodyBytes,
        browserResponseBodyReadStatus: row.browserResponseBodyReadStatus,
        browserResponseBodyReadError: row.browserResponseBodyReadError,
        browserResponseBodyBytes: row.browserResponseBodyBytes,
        browserResponseBodyComplete: row.browserResponseBodyComplete,
        privateMarker: row.bodyReadStatus === "read" ? privateMarkers.some(marker => body.includes(marker) || (row.browserResponseBodyText?.includes(marker) ?? false)) : null,
        networkFailure: row.failure,
      }));
      const incompleteResponseCaptures = capturedResponseBodies.filter(({ row }) => responseCaptureOutcome(row) === "incomplete")
        .map(({ row }) => ({ path: row.path, status: row.status, browserResponseReceived: row.browserResponseReceived === true, browserStatus: row.browserStatus ?? null, browserTerminalEvent: row.browserTerminalEvent ?? null, responseSource: row.responseSource, bodyReadStatus: row.bodyReadStatus, browserResponseBodyReadStatus: row.browserResponseBodyReadStatus, browserResponseBodyReadError: row.browserResponseBodyReadError, browserResponseBodyBytes: row.browserResponseBodyBytes, browserResponseBodyComplete: row.browserResponseBodyComplete, error: row.bodyReadError, failure: row.failure }));
      const browserCancelledWithoutResponse = capturedResponseBodies.filter(({ row }) => responseCaptureOutcome(row) === "browser-cancelled-no-response")
        .map(({ row }) => ({ path: row.path, responseSource: row.responseSource, failure: row.failure, noResponseReceived: row.status === undefined && row.responseTime === undefined && row.bodyBytes === undefined }));
      const malformedBrowserCancellations = browserCancelledWithoutResponse.filter(row => !row.noResponseReceived || !row.failure?.includes("ERR_ABORTED"));
      const visibleMarkers = await noPrivateMarkerVisible(page, studio);
      console.log(`STUDIOS_EXPLICIT_LOGOUT_EVIDENCE ${JSON.stringify({ studio: studio.name, syntheticLocalAuth: syntheticSessionMode, logoutStatus: logoutResponse.status(), postSignalProtectedGets: postSignalProtectedGets.map(row => ({ path: row.path, status: row.status, responseSource: row.responseSource })), postSignalTargetPrefetches: postSignalTargetPrefetches.map(row => ({ path: row.path, status: row.status, responseSource: row.responseSource })), privateResponseBodies, responseBodyCaptureAudit, incompleteResponseCaptures, browserCancelledWithoutResponse, malformedBrowserCancellations, visibleMarkers, generationPosts: monitor.generationPosts, blockedExternalAttempts: monitor.externalAttempts })}`);

      expect(visibleMarkers, `${studio.name} private marker remained visible after explicit same-tab logout completed`).toEqual([]);
      expect(postSignalProtectedGets.map(row => ({ path: row.path, status: row.status })), `${studio.name} issued a protected GET after the explicit logout signal`).toEqual([]);
      expect(postSignalTargetPrefetches.map(row => ({ path: row.path, status: row.status })), `${studio.name} prefetched its private route after the explicit logout signal`).toEqual([]);
      expect(privateResponseBodies, `${studio.name} served private data in a response after the explicit logout signal`).toEqual([]);
      expect(incompleteResponseCaptures, `${studio.name} had an unreadable/timed-out API or Flight response crossing logout; fail closed`).toEqual([]);
      expect(malformedBrowserCancellations, `${studio.name} cancellation lacked proof of ERR_ABORTED before any HTTP response/body`).toEqual([]);
      expect(monitor.generationPosts, "No generation/provider POST is allowed in this auth regression.").toEqual([]);
      expect(monitor.externalAttempts, "All browser egress outside loopback is blocked and should remain unused.").toEqual([]);
      expect(token).toBeTruthy();
    } finally {
      await context.close();
    }
  });
}

test("response-capture controls detect late private bytes and fail closed on unavailable bodies", async ({ browser }) => {
  test.setTimeout(45_000);
  assertLoopback(webUrl, "E2E_WEB_URL");
  const context = await browser.newContext({ baseURL: webUrl, viewport: { width: 1365, height: 900 } });
  const monitor = makeMonitor();
  const latePath = "/api/projects/capture-control/overview";
  const cancelledPath = "/api/projects/capture-control-cancel/overview";
  const partialPath = "/api/projects/capture-control-partial/overview";
  const captureFailurePath = "/capture-control-fetch-failure";
  const routeCapturePath = "/api/workspaces/capture-control-workspace-a/projects";
  const fixtureCapturePath = "/api/workspaces/capture-control-workspace-b/projects";
  const browserCompletionPath = "/api/projects/capture-control-browser-completion/overview";
  const abortAfterResponsePath = "/api/projects/capture-control-abort-after-response/overview";
  const controlWorkspaceIds = { A: "capture-control-workspace-a", B: "capture-control-workspace-b" };
  let fixtureWorkspaceMismatchStatus: number | undefined;
  let fixtureWorkspaceMismatchSource: string | undefined;
  const latePrivateMarker = `PRIVATE_CAPTURE_CONTROL_${stamp}`;
  const partialDeliveryBody = `PARTIAL_DELIVERY_CONTROL_${stamp}`;
  const routeCaptureMarker = `UPSTREAM_LATE_OBSERVER_CONTROL_${stamp}`;
  const fixtureCaptureMarker = `FIXTURE_LATE_OBSERVER_CONTROL_${stamp}`;
  const browserCompletionMarker = `BROWSER_COMPLETION_CONTROL_${stamp}`;
  const abortAfterResponseMarker = `PRIVATE_ABORT_AFTER_RESPONSE_CONTROL_${stamp}`;
  const abortAfterResponseTail = `SYNTHETIC_TAIL_${stamp}`;
  let transportServerOrigin = "";
  let partialRequestCount = 0;
  let partialBytesWritten = 0;
  let captureFailureRequestCount = 0;
  let cancelledUpstreamRequestCount = 0;
  let routeCaptureRequestCount = 0;
  let abortAfterResponseCount = 0;
  let transportOrigin = "";
  let signalRouteCaptureStarted!: () => void;
  let releaseRouteCapture!: () => void;
  const routeCaptureStarted = new Promise<void>(resolve => { signalRouteCaptureStarted = resolve; });
  const routeCaptureServerGate = new Promise<void>(resolve => { releaseRouteCapture = resolve; });
  const transportServer = createServer((request, response) => {
    const path = new URL(request.url ?? "/", "http://127.0.0.1").pathname;
    const corsHeaders = {
      "Access-Control-Allow-Origin": transportServerOrigin,
      "Access-Control-Allow-Methods": "GET, OPTIONS",
      "Access-Control-Allow-Headers": "Content-Type",
      "Access-Control-Expose-Headers": "Content-Length",
      "Cache-Control": "no-store",
      Vary: "Origin",
    };
    if (request.method === "GET" && path === "/") {
      response.writeHead(200, { ...corsHeaders, "Content-Type": "text/html; charset=utf-8" });
      response.end("<!doctype html><html><head><title>Local response-capture fixture</title></head><body>Loopback test fixture</body></html>");
      return;
    }
    if (request.method === "OPTIONS") {
      response.writeHead(204, corsHeaders);
      response.end();
      return;
    }
    if (path === routeCapturePath) {
      routeCaptureRequestCount += 1;
      if (routeCaptureRequestCount === 2) signalRouteCaptureStarted();
      void routeCaptureServerGate.then(() => {
        response.writeHead(200, { ...corsHeaders, "Content-Type": "application/json; charset=utf-8" });
        response.end(JSON.stringify({ marker: routeCaptureMarker }));
      });
      return;
    }
    if (path === abortAfterResponsePath) {
      abortAfterResponseCount += 1;
      response.writeHead(200, { ...corsHeaders, "Content-Type": "text/plain; charset=utf-8" });
      response.write(abortAfterResponseMarker);
      void abortAfterResponseGate.then(() => {
        if (!response.destroyed) response.end(abortAfterResponseTail);
      });
      return;
    }
    if (path === partialPath) {
      partialRequestCount += 1;
      response.writeHead(200, {
        ...corsHeaders,
        "Content-Type": "text/plain; charset=utf-8",
        "Content-Length": String(Buffer.byteLength(partialDeliveryBody) + 64),
      });
      response.write(partialDeliveryBody, () => {
        partialBytesWritten += Buffer.byteLength(partialDeliveryBody);
        setTimeout(() => response.destroy(), 250);
      });
      return;
    }
    if (path === captureFailurePath) {
      captureFailureRequestCount += 1;
      request.socket.destroy();
      return;
    }
    if (path === cancelledPath) cancelledUpstreamRequestCount += 1;
    response.writeHead(404, { ...corsHeaders, "Content-Type": "text/plain; charset=utf-8" });
    response.end("not found");
  });
  let signalLateRouteStarted!: () => void;
  let releaseLateRoute!: () => void;
  const lateRouteStarted = new Promise<void>(resolve => { signalLateRouteStarted = resolve; });
  const lateRouteGate = new Promise<void>(resolve => { releaseLateRoute = resolve; });
  let signalCancelledRouteStarted!: () => void;
  let releaseCancelledRoute!: () => void;
  const cancelledRouteStarted = new Promise<void>(resolve => { signalCancelledRouteStarted = resolve; });
  const cancelledRouteGate = new Promise<void>(resolve => { releaseCancelledRoute = resolve; });
  let signalFixtureCaptureStarted!: () => void;
  let releaseFixtureCapture!: () => void;
  const fixtureCaptureStarted = new Promise<void>(resolve => { signalFixtureCaptureStarted = resolve; });
  const fixtureCaptureGate = new Promise<void>(resolve => { releaseFixtureCapture = resolve; });
  let signalBrowserCompletionRouteStarted!: () => void;
  let releaseBrowserCompletionRoute!: () => void;
  const browserCompletionRouteStarted = new Promise<void>(resolve => { signalBrowserCompletionRouteStarted = resolve; });
  const browserCompletionRouteGate = new Promise<void>(resolve => { releaseBrowserCompletionRoute = resolve; });
  let releaseAbortAfterResponse!: () => void;
  const abortAfterResponseGate = new Promise<void>(resolve => { releaseAbortAfterResponse = resolve; });

  try {
    await new Promise<void>((resolve, reject) => {
      const onError = (error: Error) => reject(error);
      transportServer.once("error", onError);
      transportServer.listen(0, "127.0.0.1", () => {
        transportServer.off("error", onError);
        resolve();
      });
    });
    const address = transportServer.address();
    if (!address || typeof address === "string") throw new Error("The local response-capture server did not bind an ephemeral TCP port.");
    transportOrigin = `http://127.0.0.1:${address.port}`;
    transportServerOrigin = transportOrigin;
    const partialUrl = `${transportOrigin}${partialPath}`;
    const captureFailureUrl = `${transportOrigin}${captureFailurePath}?_rsc=${randomUUID()}`;
    const cancelledUrl = `${transportOrigin}${cancelledPath}`;
    const abortAfterResponseUrl = `${transportOrigin}${abortAfterResponsePath}`;
    const routeCaptureUrl = `${transportOrigin}${routeCapturePath}?status=Active&page=1`;
    const fixtureCaptureUrl = `${transportOrigin}${fixtureCapturePath}?status=Active&page=1`;
    await addExternalEgressBlock(context, monitor);
    if (!syntheticSessionMode) {
      await installAccountSwitchNetworkGuard(context, monitor, studios[1], () => "B", controlWorkspaceIds);
    }
    await context.route(`**${routeCapturePath}**`, route => continueWithCapturedResponse(route, monitor));
    await context.route(`**${fixtureCapturePath}**`, route => jsonResponse(route, monitor, { marker: fixtureCaptureMarker }, 200, async () => {
      signalFixtureCaptureStarted();
      await fixtureCaptureGate;
    }));
    await context.route(`**${browserCompletionPath}`, route => jsonResponse(route, monitor, { privateSentinel: browserCompletionMarker }, 200, async () => {
      signalBrowserCompletionRouteStarted();
      await browserCompletionRouteGate;
    }));
    await context.route(`**${latePath}`, async route => {
      const row = ensureObservedRequestRow(monitor, route.request());
      row.responseSource = "test-fixture";
      signalLateRouteStarted();
      await lateRouteGate;
      await jsonResponse(route, monitor, { privateSentinel: latePrivateMarker });
    });
    await context.route(`**${cancelledPath}`, async route => {
      const row = ensureObservedRequestRow(monitor, route.request());
      row.responseSource = "test-fixture";
      row.noResponseProof = "route-aborted-before-upstream";
      signalCancelledRouteStarted();
      await cancelledRouteGate;
      await route.abort("aborted");
    });
    await context.route(`**${partialPath}**`, route => route.continue());
    await context.route(`**${abortAfterResponsePath}`, route => route.continue());
    await context.route(`**${captureFailurePath}**`, route => continueWithCapturedResponse(route, monitor));
    const page = await context.newPage();
    await page.goto(transportOrigin);

    const repeatedRouteCapture = page.evaluate(async url => Promise.all([url, url].map(async requestUrl => {
      const response = await fetch(requestUrl, { credentials: "same-origin", cache: "no-store" });
      return { status: response.status, body: await response.text() };
    })), routeCaptureUrl);
    await routeCaptureStarted;
    const routeCaptureRows = monitor.rows.filter(row => row.url === routeCaptureUrl);
    expect(routeCaptureRows).toHaveLength(2);
    expect(new Set(routeCaptureRows.map(row => row.request)).size).toBe(2);
    const lateFixtureCapture = page.evaluate(async url => {
      const response = await fetch(url, { credentials: "same-origin", cache: "no-store" });
      return { status: response.status, body: await response.text() };
    }, fixtureCaptureUrl);
    await fixtureCaptureStarted;
    const fixtureCaptureRow = monitor.rows.find(row => row.url === fixtureCaptureUrl);
    if (!fixtureCaptureRow) throw new Error("The fixture response row was not captured before page observation.");
    expect(fixtureCaptureRow.bodyReadStatus).toBe("read");
    expect(fixtureCaptureRow.bodyCaptureSource).toBe("test-fixture");
    await observePage(page, monitor);
    releaseRouteCapture();
    releaseFixtureCapture();
    const [routeCaptureResults, fixtureCaptureResult] = await Promise.all([repeatedRouteCapture, lateFixtureCapture]);
    await expect.poll(() => routeCaptureRows.length === 2 && routeCaptureRows.every(row => row.browserResponseBodyComplete === true)).toBe(true);
    await expect.poll(() => fixtureCaptureRow.browserResponseBodyComplete === true).toBe(true);
    expect(routeCaptureRows.every(row => row.browserResponseBodyReadStatus === "read" && row.browserResponseBodyBytes === row.bodyBytes)).toBe(true);
    expect(fixtureCaptureRow.browserResponseBodyReadStatus).toBe("read");
    expect(fixtureCaptureRow.browserResponseBodyBytes).toBe(fixtureCaptureRow.bodyBytes);
    expect(routeCaptureResults).toHaveLength(2);
    expect(routeCaptureResults.every(result => result.status === 200 && result.body.includes(routeCaptureMarker))).toBe(true);
    expect(new Set(routeCaptureRows.map(row => row.request)).size).toBe(2);
    expect(routeCaptureRows.map(row => ({ outcome: responseCaptureOutcome(row), source: row.responseSource, bodySource: row.bodyCaptureSource, status: row.status }))).toEqual([
      { outcome: "complete-body", source: "loopback-upstream", bodySource: "route-fetch", status: 200 },
      { outcome: "complete-body", source: "loopback-upstream", bodySource: "route-fetch", status: 200 },
    ]);
    expect(routeCaptureRequestCount).toBe(2);
    expect(fixtureCaptureResult.status).toBe(200);
    expect(fixtureCaptureResult.body).toContain(fixtureCaptureMarker);
    expect(fixtureCaptureRow.responseSource).toBe("test-fixture");
    expect(fixtureCaptureRow.bodyCaptureSource).toBe("test-fixture");
    expect(responseCaptureOutcome(fixtureCaptureRow)).toBe("complete-body");
    const missingObserverCaptureBodies = await collectResponseBodies([...routeCaptureRows, fixtureCaptureRow]);
    expect(missingObserverCaptureBodies.map(({ body }) => body)).toEqual([
      JSON.stringify({ marker: routeCaptureMarker }),
      JSON.stringify({ marker: routeCaptureMarker }),
      JSON.stringify({ marker: fixtureCaptureMarker }),
    ]);

    if (!syntheticSessionMode) {
      const mismatchResponse = await page.evaluate(async workspaceId => {
        const response = await fetch(`/api/assets?workspaceId=${encodeURIComponent(workspaceId)}`, { credentials: "same-origin" });
        return { status: response.status, body: await response.text() };
      }, controlWorkspaceIds.A);
      const mismatchRow = monitor.rows.find(row => row.path === "/api/assets" && new URL(row.url).searchParams.get("workspaceId") === controlWorkspaceIds.A);
      if (!mismatchRow) throw new Error("The cross-workspace fixture mismatch request was not observed.");
      fixtureWorkspaceMismatchStatus = mismatchResponse.status;
      fixtureWorkspaceMismatchSource = mismatchRow.responseSource;
      expect(mismatchResponse.status).toBe(403);
      expect(mismatchResponse.body).not.toContain("PRIVATE_");
      expect(mismatchRow.responseSource).toBe("test-fixture");
    }

    const lateFetch = page.evaluate(async path => {
      const response = await fetch(path, { credentials: "same-origin" });
      return { status: response.status, body: await response.text() };
    }, latePath);
    await lateRouteStarted;
    const lateBoundaryAt = performance.now();
    releaseLateRoute();
    const lateResult = await lateFetch;
    const lateRow = monitor.rows.find(row => row.path === latePath);
    if (!lateRow) throw new Error("The deferred protected GET was not observed by the request monitor.");
    await expect.poll(() => lateRow.browserResponseBodyComplete === true).toBe(true);
    const lateCapture = await collectResponseBodies(monitor.rows.filter(row => row.path === latePath && responseCrossedBoundary(row, lateBoundaryAt)));
    expect(lateResult.status).toBe(200);
    expect(lateResult.body).toContain(latePrivateMarker);
    expect(lateRow.time).toBeLessThan(lateBoundaryAt);
    expect(lateRow.responseTime).toBeGreaterThanOrEqual(lateBoundaryAt);
    expect(responseCaptureOutcome(lateRow)).toBe("complete-body");
    expect(lateRow.responseSource).toBe("test-fixture");
    const detectedLatePrivateBytes = lateCapture.flatMap(({ row, body }) => {
      const markers = [latePrivateMarker].filter(marker => body.includes(marker));
      return markers.length > 0 ? [{ path: row.path, status: row.status, responseSource: row.responseSource, markers }] : [];
    });
    expect(detectedLatePrivateBytes, "The capture negative control must expose private bytes from a pre-boundary GET that completes afterward.").toEqual([
      { path: latePath, status: 200, responseSource: "test-fixture", markers: [latePrivateMarker] },
    ]);

    const cancellationDomMarker = `${latePrivateMarker}_DOM`;
    await page.evaluate(marker => {
      const element = document.createElement("span");
      element.id = "capture-cancellation-dom-control";
      element.textContent = marker;
      document.body.append(element);
    }, cancellationDomMarker);
    const cancelledFetch = page.evaluate(async url => {
      try {
        const response = await fetch(url, { mode: "cors" });
        return `unexpected-response:${response.status}`;
      } catch {
        return "browser-cancelled-before-response";
      }
    }, cancelledUrl);
    await cancelledRouteStarted;
    const cancellationBoundaryAt = performance.now();
    await page.locator("#capture-cancellation-dom-control").evaluate(element => element.remove());
    releaseCancelledRoute();
    expect(await cancelledFetch).toBe("browser-cancelled-before-response");
    const cancelledRow = monitor.rows.find(row => row.url === cancelledUrl);
    if (!cancelledRow) throw new Error("The controlled cancelled protected GET was not observed by the request monitor.");
    await cancelledRow.requestCompletion;
    const cancelledCapture = await collectResponseBodies([cancelledRow]);
    expect(cancelledRow.time).toBeLessThan(cancellationBoundaryAt);
    expect(cancelledRow.settledAt).toBeGreaterThanOrEqual(cancellationBoundaryAt);
    expect(responseCaptureOutcome(cancelledRow)).toBe("browser-cancelled-no-response");
    expect(cancelledRow.status).toBeUndefined();
    expect(cancelledRow.responseTime).toBeUndefined();
    expect(cancelledRow.bodyBytes).toBeUndefined();
    expect(cancelledRow.noResponseProof).toBe("route-aborted-before-upstream");
    expect(cancelledUpstreamRequestCount).toBe(0);
    expect(await markerText(page)).not.toContain(cancellationDomMarker);
    expect(cancelledCapture).toHaveLength(1);

    const partialResult = await page.evaluate(async url => {
      try {
        const response = await fetch(url, { mode: "cors" });
        const reader = response.body?.getReader();
        if (!reader) return { status: response.status, bodyRead: "missing-stream", bodyPrefix: "", deliveredBytes: 0 };
        const decoder = new TextDecoder();
        let bodyPrefix = "";
        let deliveredBytes = 0;
        try {
          while (true) {
            const chunk = await reader.read();
            if (chunk.done) return { status: response.status, bodyRead: "read", bodyPrefix, deliveredBytes };
            deliveredBytes += chunk.value.byteLength;
            bodyPrefix += decoder.decode(chunk.value, { stream: true });
          }
        } catch (error) {
          bodyPrefix += decoder.decode();
          return { status: response.status, bodyRead: "error", bodyPrefix, deliveredBytes, error: String(error) };
        }
      } catch (error) {
        return { status: null, bodyRead: "fetch-error", bodyPrefix: "", deliveredBytes: 0, error: String(error) };
      }
    }, partialUrl);
    const partialRow = monitor.rows.find(row => row.url === partialUrl);
    if (!partialRow) throw new Error("The truncated HTTP response was not observed by the browser request monitor.");
    await partialRow.requestCompletion;
    await collectResponseBodies([partialRow]);
    expect(partialRequestCount).toBe(1);
    expect(partialBytesWritten).toBe(Buffer.byteLength(partialDeliveryBody));
    expect(partialResult.status).toBe(200);
    expect(partialResult.bodyRead).toBe("error");
    expect(partialResult.deliveredBytes).toBeGreaterThan(0);
    expect(partialResult.bodyPrefix).toContain(partialDeliveryBody);
    expect(partialRow.status).toBe(200);
    expect(partialRow.responseTime).toBeDefined();
    expect(partialRow.bodyReadStatus).toBe("error");
    expect(partialRow.bodyCaptureSource).toBe("response-body-api");
    expect(partialRow.noResponseProof).toBeUndefined();
    expect(responseCaptureOutcome(partialRow)).toBe("incomplete");

    const abortAfterResponseResult = await page.evaluate(async url => {
      const controller = new AbortController();
      const response = await fetch(url, { signal: controller.signal, cache: "no-store" });
      const reader = response.body?.getReader();
      if (!reader) return { status: response.status, bodyPrefix: "", deliveredBytes: 0, firstChunkDone: true };
      const first = await reader.read();
      const deliveredBytes = first.value?.byteLength ?? 0;
      const bodyPrefix = new TextDecoder().decode(first.value ?? new Uint8Array());
      controller.abort();
      return { status: response.status, bodyPrefix, deliveredBytes, firstChunkDone: first.done };
    }, abortAfterResponseUrl);
    const abortAfterResponseRow = monitor.rows.find(row => row.url === abortAfterResponseUrl);
    if (!abortAfterResponseRow) throw new Error("The abort-after-response fixture was not observed by the browser request monitor.");
    await abortAfterResponseRow.requestCompletion;
    releaseAbortAfterResponse();
    const abortAfterResponseCapture = await collectResponseBodies([abortAfterResponseRow]);
    expect(abortAfterResponseCount).toBe(1);
    expect(abortAfterResponseResult.status).toBe(200);
    expect(abortAfterResponseResult.firstChunkDone).toBe(false);
    expect(abortAfterResponseResult.deliveredBytes).toBeGreaterThan(0);
    expect(abortAfterResponseResult.bodyPrefix).toContain(abortAfterResponseMarker);
    expect(abortAfterResponseResult.bodyPrefix).not.toContain(abortAfterResponseTail);
    expect(abortAfterResponseCapture).toHaveLength(1);
    expect(abortAfterResponseRow.browserResponseReceived).toBe(true);
    expect(abortAfterResponseRow.browserStatus).toBe(200);
    expect(abortAfterResponseRow.browserTerminalEvent).toBe("requestfailed");
    expect(abortAfterResponseRow.failure).toContain("ERR_ABORTED");
    expect(abortAfterResponseRow.browserResponseBodyComplete).toBe(false);
    expect(abortAfterResponseRow.noResponseProof).toBeUndefined();
    expect(abortAfterResponseRow.bodyReadStatus).toBe("error");
    expect(responseCaptureOutcome(abortAfterResponseRow)).toBe("incomplete");

    const captureFailureResult = await page.evaluate(async url => {
      try {
        const response = await fetch(url, { mode: "cors" });
        return `unexpected-response:${response.status}`;
      } catch {
        return "upstream-capture-failed";
      }
    }, captureFailureUrl);
    const captureFailureRow = monitor.rows.find(row => row.url === captureFailureUrl);
    if (!captureFailureRow) throw new Error("The upstream-capture-failure request was not observed by the browser request monitor.");
    await captureFailureRow.requestCompletion;
    const captureFailureCapture = await collectResponseBodies([captureFailureRow]);
    expect(captureFailureResult).toBe("upstream-capture-failed");
    expect(captureFailureRequestCount).toBe(1);
    expect(captureFailureCapture).toHaveLength(1);
    expect(captureFailureRow.bodyCaptureSource).toBe("route-fetch");
    expect(captureFailureRow.bodyReadStatus).toBe("error");
    expect(captureFailureRow.noResponseProof).toBeUndefined();
    expect(responseCaptureOutcome(captureFailureRow)).toBe("incomplete");

    const timeoutRow: RequestRow = {
      request: undefined as unknown as Request,
      url: `${webUrl}${latePath}`,
      path: latePath,
      method: "GET",
      time: lateBoundaryAt - 1,
      rsc: false,
      prefetch: false,
      navigation: false,
      status: 200,
      responseUrl: `${webUrl}${latePath}`,
      responseTime: lateBoundaryAt + 1,
      settledAt: lateBoundaryAt + 2,
      responseSource: "test-fixture",
      body: Promise.resolve(responseBodyReadTimeoutMarker),
      bodyReadStatus: "timeout",
      bodyReadError: "deterministic timeout negative control",
    };
    const timedOutCapture = await collectResponseBodies([timeoutRow]);
    const failClosedTimeouts = timedOutCapture.filter(({ row }) => responseCaptureOutcome(row) === "incomplete");
    expect(responseCaptureOutcome(timeoutRow)).toBe("incomplete");
    expect(failClosedTimeouts.map(({ row }) => ({ path: row.path, status: row.status, bodyReadStatus: row.bodyReadStatus }))).toEqual([
      { path: latePath, status: 200, bodyReadStatus: "timeout" },
    ]);

    const browserCompletionFetch = page.evaluate(async path => {
      const response = await fetch(path, { credentials: "same-origin" });
      return { status: response.status, body: await response.text() };
    }, browserCompletionPath);
    await browserCompletionRouteStarted;
    const browserCompletionRow = monitor.rows.find(row => row.path === browserCompletionPath);
    if (!browserCompletionRow) throw new Error("The deferred fixture response was not observed before browser fulfillment.");
    expect(browserCompletionRow.bodyReadStatus).toBe("read");
    expect(browserCompletionRow.bodyCaptureSource).toBe("test-fixture");
    expect(browserCompletionRow.browserResponseReceived).toBeUndefined();
    let browserCaptureFinishedBeforeDelivery = false;
    const browserCompletionCapture = collectResponseBodies([browserCompletionRow]).then(captures => {
      browserCaptureFinishedBeforeDelivery = true;
      return captures;
    });
    await page.waitForTimeout(50);
    expect(browserCaptureFinishedBeforeDelivery, "A captured fixture body must not satisfy the capture barrier before the browser receives a terminal event.").toBe(false);
    const browserCaptureCompletedWhileRouteHeld = browserCaptureFinishedBeforeDelivery;
    releaseBrowserCompletionRoute();
    const [browserCompletionResult, [browserCompletionCaptureRow]] = await Promise.all([browserCompletionFetch, browserCompletionCapture]);
    expect(browserCompletionResult.status).toBe(200);
    expect(browserCompletionResult.body).toContain(browserCompletionMarker);
    expect(browserCompletionCaptureRow.body).toContain(browserCompletionMarker);
    expect(browserCompletionRow.browserResponseReceived).toBe(true);
    expect(browserCompletionRow.settledAt).toBeDefined();
    expect(browserCompletionRow.browserResponseBodyReadStatus).toBe("read");
    expect(browserCompletionRow.browserResponseBodyComplete).toBe(true);
    expect(responseCaptureOutcome(browserCompletionRow)).toBe("complete-body");
    console.log(`STUDIOS_RESPONSE_TERMINAL_CONTROL ${JSON.stringify({ complete: { browserResponseReceived: browserCompletionRow.browserResponseReceived, browserStatus: browserCompletionRow.browserStatus, terminalEvent: browserCompletionRow.browserTerminalEvent, bodyComplete: browserCompletionRow.browserResponseBodyComplete, outcome: responseCaptureOutcome(browserCompletionRow) }, partialBodyError: { browserResponseReceived: partialRow.browserResponseReceived, browserStatus: partialRow.browserStatus, terminalEvent: partialRow.browserTerminalEvent, deliveredBytes: partialResult.deliveredBytes, syntheticMarkerObserved: partialResult.bodyPrefix.includes(partialDeliveryBody), bodyComplete: partialRow.browserResponseBodyComplete, outcome: responseCaptureOutcome(partialRow) }, abortedAfterHeaders: { browserResponseReceived: abortAfterResponseRow.browserResponseReceived, browserStatus: abortAfterResponseRow.browserStatus, terminalEvent: abortAfterResponseRow.browserTerminalEvent, deliveredBytes: abortAfterResponseResult.deliveredBytes, syntheticMarkerObserved: abortAfterResponseResult.bodyPrefix.includes(abortAfterResponseMarker), bodyComplete: abortAfterResponseRow.browserResponseBodyComplete, failure: abortAfterResponseRow.failure, outcome: responseCaptureOutcome(abortAfterResponseRow) } })}`);
    expect(monitor.externalAttempts).toEqual([]);
    console.log(`STUDIOS_RESPONSE_CAPTURE_CONTROL ${JSON.stringify({ lateObserverCapture: { repeatedSameUrlRows: routeCaptureRows.length, uniqueRequests: new Set(routeCaptureRows.map(row => row.request)).size, upstreamGets: routeCaptureRequestCount, outcomes: routeCaptureRows.map(responseCaptureOutcome), fixtureOutcome: responseCaptureOutcome(fixtureCaptureRow) }, fixtureWorkspaceMismatchStatus, fixtureWorkspaceMismatchSource, lateResponseCrossedBoundary: responseCrossedBoundary(lateRow, lateBoundaryAt), detectedLatePrivateBytes, explicitCancellationOutcome: responseCaptureOutcome(cancelledRow), cancellationNoResponseProof: cancelledRow.noResponseProof, cancellationHadNoHttpResponse: cancelledRow.status === undefined && cancelledRow.responseTime === undefined && cancelledRow.bodyBytes === undefined, partialDelivery: { status: partialRow.status, bytesWritten: partialBytesWritten, browserDeliveredBytes: partialResult.deliveredBytes, browserSawPartialMarker: partialResult.bodyPrefix.includes(partialDeliveryBody), bodyReadStatus: partialRow.bodyReadStatus, outcome: responseCaptureOutcome(partialRow), error: partialRow.bodyReadError }, upstreamCaptureFailure: { requestCount: captureFailureRequestCount, bodyReadStatus: captureFailureRow.bodyReadStatus, outcome: responseCaptureOutcome(captureFailureRow), failure: captureFailureRow.failure }, timeoutOutcome: responseCaptureOutcome(timeoutRow), browserCompletionBarrier: { fixtureBodyCapturedBeforeDelivery: browserCompletionRow.bodyReadStatus === "read", captureCompletedWhileRouteHeld: browserCaptureCompletedWhileRouteHeld, browserResponseReceived: browserCompletionRow.browserResponseReceived, browserResponseBodyComplete: browserCompletionRow.browserResponseBodyComplete, outcome: responseCaptureOutcome(browserCompletionRow) }, blockedExternalAttempts: monitor.externalAttempts })}`);
  } finally {
    releaseLateRoute();
    releaseCancelledRoute();
    releaseRouteCapture();
    releaseFixtureCapture();
    releaseBrowserCompletionRoute();
    releaseAbortAfterResponse();
    await context.close();
    if (transportServer.listening) {
      await new Promise<void>(resolve => {
        transportServer.close(() => resolve());
        transportServer.closeAllConnections();
      });
    }
  }
});
