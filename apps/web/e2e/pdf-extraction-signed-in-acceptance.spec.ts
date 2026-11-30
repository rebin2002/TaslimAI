import { randomInt, randomUUID } from "node:crypto";
import { execFile as execFileCallback } from "node:child_process";
import { promisify } from "node:util";
import type { Route } from "@playwright/test";
import { apiJson, E2E_API_URL, expect, registerInUi, test } from "./fixtures";

const execFileAsync = promisify(execFileCallback);
const workerMemoryLimitBytes = 512 * 1024 * 1024;
const workerTimeoutMilliseconds = 10_000;
const exactRegressionSizeBytes = 1_394_606;
const nearUploadCeilingSizeBytes = 25 * 1024 * 1024 - 1_024;
const timeoutFixtureSizeBytes = 4_096;
const timeoutSentinel = "PDF_ACCEPTANCE_TIMEOUT_SENTINEL";

const relationships = ["routes-to", "feeds", "calibrates", "unlocks"] as const;

function escapePdfText(value: string): string {
  return value.replace(/\\/g, "\\\\").replace(/\(/g, "\\(").replace(/\)/g, "\\)");
}

type StoredFile = {
  id: string;
  workspaceId: string;
  projectId: string | null;
  conversationId: string | null;
  originalFileName: string;
  contentType: string;
  extension: string;
  sizeBytes: number;
  storageProvider: string;
  status: string;
  textExtractionStatus: string;
  extractedTextLength: number | null;
};

type PersistedChatMessage = {
  id: string;
  role: string;
  content: string;
  status: string;
  isTestResponse: boolean;
};

type DiagramFixture = {
  source: string;
  relationship: string;
  target: string;
  bytes: Buffer;
};

function makePdf(text: string, targetSizeBytes: number, diagram?: { source: string; relationship: string; target: string }): Buffer {
  const escaped = escapePdfText(text);
  const streamText = [
    "q",
    "0.1 0.2 0.25 RG",
    "2 w",
    "72 630 180 70 re S",
    "360 630 180 70 re S",
    "252 665 m 360 665 l S",
    "350 671 m 360 665 l 350 659 l S",
    `BT /F1 11 Tf 82 660 Td (${escapePdfText(diagram?.source ?? "SOURCE NODE")}) Tj ET`,
    `BT /F1 11 Tf 372 660 Td (${escapePdfText(diagram?.target ?? "TARGET NODE")}) Tj ET`,
    `BT /F1 10 Tf 275 681 Td (${escapePdfText(diagram?.relationship ?? "RELATIONSHIP")}) Tj ET`,
    `BT /F1 9 Tf 72 545 Td (${escaped}) Tj ET`,
    "Q",
  ].join("\n");
  const objects = [
    "<< /Type /Catalog /Pages 2 0 R >>",
    "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
    "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >>",
    `<< /Length ${Buffer.byteLength(streamText, "ascii")} >>\nstream\n${streamText}\nendstream`,
    "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
  ];

  let prefix = "%PDF-1.4\n";
  const offsets = [0];
  objects.forEach((object, index) => {
    offsets.push(Buffer.byteLength(prefix, "ascii"));
    prefix += `${index + 1} 0 obj\n${object}\nendobj\n`;
  });

  const buildXref = (offset: number) => {
    let value = `xref\n0 ${objects.length + 1}\n0000000000 65535 f \n`;
    for (const item of offsets.slice(1)) value += `${String(item).padStart(10, "0")} 00000 n \n`;
    return Buffer.from(`${value}trailer\n<< /Size ${objects.length + 1} /Root 1 0 R >>\nstartxref\n${offset}\n%%EOF\n`, "ascii");
  };

  const prefixBytes = Buffer.byteLength(prefix, "ascii");
  let paddingBytes = targetSizeBytes - prefixBytes - buildXref(prefixBytes).length;
  let suffix = Buffer.alloc(0);
  for (let attempt = 0; attempt < 8; attempt += 1) {
    if (paddingBytes < 0) throw new Error(`PDF fixture target ${targetSizeBytes} is too small.`);
    suffix = buildXref(prefixBytes + paddingBytes);
    const nextPadding = targetSizeBytes - prefixBytes - suffix.length;
    if (nextPadding === paddingBytes) break;
    paddingBytes = nextPadding;
  }
  if (paddingBytes < 0) throw new Error(`PDF fixture target ${targetSizeBytes} is too small.`);
  suffix = buildXref(prefixBytes + paddingBytes);
  const pdf = Buffer.concat([Buffer.from(prefix, "ascii"), Buffer.alloc(paddingBytes, 0x20), suffix]);
  if (pdf.length !== targetSizeBytes) throw new Error(`Expected ${targetSizeBytes} PDF bytes, built ${pdf.length}.`);
  return pdf;
}

function makeDiagramFixture(targetSizeBytes: number): DiagramFixture {
  const token = () => randomUUID().replace(/-/g, "").slice(0, 12).toUpperCase();
  const source = `NODE_${token()}`;
  const target = `DEST_${token()}`;
  const relationship = relationships[randomInt(relationships.length)];
  const record = `SOURCE=${source} RELATION=${relationship} TARGET=${target}`;
  return { source, relationship, target, bytes: makePdf(record, targetSizeBytes, { source, relationship, target }) };
}

function makeTimeoutFixture(): Buffer {
  return makePdf(`${timeoutSentinel}_${randomUUID().replace(/-/g, "").toUpperCase()}`, timeoutFixtureSizeBytes);
}

function parseDockerBytes(value: string): number {
  const match = value.trim().match(/^([0-9]+(?:\.[0-9]+)?)\s*(B|kB|KB|KiB|MB|MiB|GB|GiB|TB|TiB)$/i);
  if (!match) throw new Error(`Unrecognized docker-stats memory value: ${value}`);
  const factors: Record<string, number> = {
    b: 1,
    kb: 1_000,
    kib: 1_024,
    mb: 1_000_000,
    mib: 1_048_576,
    gb: 1_000_000_000,
    gib: 1_073_741_824,
    tb: 1_000_000_000_000,
    tib: 1_099_511_627_776,
  };
  return Math.round(Number(match[1]) * factors[match[2].toLowerCase()]);
}

async function measureUpload<T>(fixture: string, sizeBytes: number, containerId: string, action: () => Promise<T>): Promise<T> {
  let peakSampledBytes = 0;
  let sampleCount = 0;
  let sampleInFlight = false;
  let sampleError: unknown;
  const sample = async () => {
    if (sampleInFlight || sampleError) return;
    sampleInFlight = true;
    try {
      const { stdout } = await execFileAsync("docker", ["stats", "--no-stream", "--format", "{{.MemUsage}}", containerId], { timeout: 5_000 });
      const usage = stdout.trim().split("/")[0];
      peakSampledBytes = Math.max(peakSampledBytes, parseDockerBytes(usage));
      sampleCount += 1;
    } catch (error) {
      sampleError = error;
    } finally {
      sampleInFlight = false;
    }
  };

  await sample();
  const sampler = setInterval(() => { void sample(); }, 100);
  const startedAt = performance.now();
  try {
    return await action();
  } finally {
    const durationMs = Math.round(performance.now() - startedAt);
    clearInterval(sampler);
    await sample();
    if (sampleError) throw new Error(`Could not sample isolated worker memory: ${String(sampleError)}`);
    const observedMarginBytes = workerMemoryLimitBytes - peakSampledBytes;
    expect(sampleCount, "Worker cgroup memory sampling must produce measurements during the upload.").toBeGreaterThan(1);
    expect(peakSampledBytes, "Worker cgroup memory usage must remain below its finite limit.").toBeGreaterThan(0);
    expect(observedMarginBytes, "Worker must retain positive observed memory headroom.").toBeGreaterThan(0);
    console.log(`[PDF_ACCEPTANCE_METRIC] fixture=${fixture} size_bytes=${sizeBytes} duration_ms=${durationMs} memory_limit_bytes=${workerMemoryLimitBytes} peak_sampled_bytes=${peakSampledBytes} observed_margin_bytes=${observedMarginBytes} samples=${sampleCount} sample_interval_ms=100 source=docker-stats`);
  }
}

async function uploadThroughComposer(
  page: Parameters<typeof registerInUi>[0],
  workspaceId: string,
  conversationId: string,
  fileName: string,
  bytes: Buffer,
): Promise<StoredFile> {
  const apiUrl = new URL(E2E_API_URL);
  const uploadResponsePromise = page.waitForResponse(response => {
    const url = new URL(response.url());
    return response.request().method() === "POST"
      && url.origin === apiUrl.origin
      && url.pathname === `/api/workspaces/${workspaceId}/files`;
  });
  await page.locator(".chat-composer input[type=file]").setInputFiles({
    name: fileName,
    mimeType: "application/pdf",
    buffer: bytes,
  });
  const response = await uploadResponsePromise;
  const responseBody = await response.text();
  expect(response.status(), responseBody).toBe(201);
  expect(response.request().headers()["x-csrf-token"]).toBeTruthy();
  expect(response.request().headers()["content-type"]).toMatch(/^multipart\/form-data; boundary=/i);
  const file = JSON.parse(responseBody) as StoredFile;
  await expect(page.locator(".chat-attachment-chip").getByText(fileName, { exact: true })).toBeVisible();
  return file;
}

async function ownerReadback(page: Parameters<typeof registerInUi>[0], fileId: string): Promise<StoredFile> {
  const response = await page.request.get(`${E2E_API_URL}/api/files/${fileId}`);
  expect(response.status()).toBe(200);
  return await response.json() as StoredFile;
}

async function readTimeoutProcessIds(containerId: string): Promise<number[]> {
  const { stdout } = await execFileAsync("docker", ["exec", containerId, "cat", "/tmp/pdf-acceptance-timeout-pids"], { timeout: 5_000 });
  const pids = stdout.trim().split(/\s+/).map(value => Number(value));
  if (pids.length !== 2 || pids.some(pid => !Number.isSafeInteger(pid) || pid <= 0))
    throw new Error("The test-only worker did not record its controlled parser process tree.");
  return pids;
}

async function timeoutProcessesHaveExited(containerId: string, pids: number[]): Promise<boolean> {
  const probe = 'for pid in "$@"; do if [ -r "/proc/$pid/stat" ]; then state=$(awk \'{print $3}\' "/proc/$pid/stat"); [ "$state" = Z ] || { printf "%s:%s\\n" "$pid" "$state"; exit 1; }; fi; done';
  try {
    const { stdout } = await execFileAsync("docker", ["exec", containerId, "sh", "-c", probe, "sh", ...pids.map(String)], { timeout: 5_000 });
    return stdout.trim().length === 0;
  } catch {
    return false;
  }
}

test("signed-in Chat uses extracted PDF relationships and the isolated worker recovers after a controlled timeout", async ({ page, testUser }) => {
  test.skip(process.env.PDF_ACCEPTANCE_E2E !== "true", "Runs only in the dedicated, disposable PDF acceptance lane.");
  test.setTimeout(240_000);

  const containerId = process.env.PDF_WORKER_CONTAINER_ID;
  const workerEndpoint = process.env.PDF_WORKER_ENDPOINT;
  expect(containerId, "Dedicated finite-memory worker container id is required.").toBeTruthy();
  expect(workerEndpoint, "The private worker endpoint is required.").toBeTruthy();
  const endpoint = new URL(workerEndpoint!);
  const { stdout: inspection } = await execFileAsync("docker", ["inspect", containerId!]);
  const [worker] = JSON.parse(inspection);
  const networkName = "taslim-pdf-acceptance";
  expect(Object.keys(worker.NetworkSettings.Networks)).toEqual([networkName]);
  expect(Object.keys(worker.HostConfig.PortBindings ?? {})).toEqual([]);
  const { stdout: internal } = await execFileAsync("docker", ["network", "inspect", "--format", "{{.Internal}}", networkName]);
  expect(internal.trim()).toBe("true");
  expect(endpoint.href).toBe(`http://${worker.NetworkSettings.Networks[networkName].IPAddress}:8080/`);
  expect(Number(process.env.PDF_WORKER_MEMORY_LIMIT_BYTES)).toBe(workerMemoryLimitBytes);

  const readinessResponse = await fetch(`${endpoint.origin}/health/ready`);
  expect(readinessResponse.status).toBe(200);
  const readiness = await readinessResponse.json() as { status: string; memoryLimitBytes: number; timeoutMilliseconds: number; maximumConcurrency: number };
  expect(readiness).toMatchObject({
    status: "ready",
    memoryLimitBytes: workerMemoryLimitBytes,
    timeoutMilliseconds: workerTimeoutMilliseconds,
    maximumConcurrency: 1,
  });

  const loopbackHosts = new Set(["localhost", "127.0.0.1", "::1"]);
  const apiUrl = new URL(E2E_API_URL);
  const webUrl = new URL(process.env.E2E_WEB_URL ?? "http://localhost:3000");
  for (const url of [apiUrl, webUrl]) {
    expect(url.protocol).toBe("http:");
    expect(loopbackHosts.has(url.hostname)).toBe(true);
  }

  const blockedExternalRequests: string[] = [];
  const directStoragePuts: string[] = [];
  const guardLoopbackTraffic = async (route: Route) => {
    const url = new URL(route.request().url());
    if (url.protocol === "http:" && loopbackHosts.has(url.hostname)) {
      await route.fallback();
      return;
    }
    blockedExternalRequests.push(`${route.request().method()} ${url.origin}`);
    await route.abort("blockedbyclient");
  };
  await page.route("**/*", guardLoopbackTraffic);
  page.on("request", request => {
    if (request.method() === "PUT") directStoragePuts.push(new URL(request.url()).origin);
  });

  let ownerRegistered = false;
  try {
    await registerInUi(page, testUser);
    ownerRegistered = true;
    const auth = await apiJson<{ personalWorkspace: { id: string } }>(page.request, "GET", "/api/auth/me");
    const conversation = await apiJson<{ id: string; title: string }>(
      page.request,
      "POST",
      `/api/workspaces/${auth.personalWorkspace.id}/conversations`,
      { title: "Synthetic PDF Extraction Acceptance" },
    );
    await page.goto(`/chat/${conversation.id}`);
    await expect(page.getByRole("heading", { name: conversation.title })).toBeVisible();

    const timeoutFileName = `synthetic-timeout-${randomUUID().slice(0, 8)}.pdf`;
    const timeoutFile = await measureUpload("controlled-timeout-4096-bytes", timeoutFixtureSizeBytes, containerId!, () =>
      uploadThroughComposer(page, auth.personalWorkspace.id, conversation.id, timeoutFileName, makeTimeoutFixture()));
    expect(timeoutFile).toMatchObject({
      workspaceId: auth.personalWorkspace.id,
      conversationId: conversation.id,
      originalFileName: timeoutFileName,
      contentType: "application/pdf",
      sizeBytes: timeoutFixtureSizeBytes,
      storageProvider: "Local",
      status: "Failed",
      textExtractionStatus: "Failed",
      extractedTextLength: null,
    });
    const failedReadback = await ownerReadback(page, timeoutFile.id);
    expect(failedReadback).toMatchObject({ id: timeoutFile.id, status: "Failed", textExtractionStatus: "Failed", extractedTextLength: null });

    const timeoutPids = await readTimeoutProcessIds(containerId!);
    await expect.poll(() => timeoutProcessesHaveExited(containerId!, timeoutPids), {
      timeout: 5_000,
      intervals: [100, 200, 500],
      message: "The controlled timeout must stop the parser wrapper and child before recovery.",
    }).toBe(true);
    const afterTimeoutHealth = await fetch(`${endpoint.origin}/health/ready`);
    expect(afterTimeoutHealth.status).toBe(200);

    const failedChip = page.locator(".chat-attachment-chip").filter({ hasText: timeoutFileName });
    await expect(failedChip.getByRole("status")).toHaveText("This file could not be read. Remove it and try again.");
    await failedChip.getByRole("button").click();
    await expect(failedChip).toHaveCount(0);

    const diagram = makeDiagramFixture(exactRegressionSizeBytes);
    const diagramFileName = `synthetic-diagram-${randomUUID().slice(0, 8)}.pdf`;
    const extractedDiagram = await measureUpload("grounded-diagram-1394606-bytes", exactRegressionSizeBytes, containerId!, () =>
      uploadThroughComposer(page, auth.personalWorkspace.id, conversation.id, diagramFileName, diagram.bytes));
    expect(extractedDiagram).toMatchObject({
      workspaceId: auth.personalWorkspace.id,
      conversationId: conversation.id,
      originalFileName: diagramFileName,
      contentType: "application/pdf",
      sizeBytes: exactRegressionSizeBytes,
      storageProvider: "Local",
      status: "Ready",
      textExtractionStatus: "Ready",
    });
    expect(extractedDiagram.extractedTextLength).toBeGreaterThan(0);
    const diagramReadback = await ownerReadback(page, extractedDiagram.id);
    expect(diagramReadback).toMatchObject({
      id: extractedDiagram.id,
      status: "Ready",
      textExtractionStatus: "Ready",
      sizeBytes: exactRegressionSizeBytes,
    });
    expect(diagramReadback.extractedTextLength).toBeGreaterThan(0);

    const question = `From the attached diagram, which destination node is reached from ${diagram.source} by the ${diagram.relationship} relationship? Reply with the destination label only.`;
    expect(question).toContain(diagram.source);
    expect(question).toContain(diagram.relationship);
    expect(question).not.toContain(diagram.target);
    const streamPath = `/api/conversations/${conversation.id}/messages/stream`;
    const sendRequestPromise = page.waitForRequest(request => request.method() === "POST" && new URL(request.url()).pathname === streamPath);
    const sendResponsePromise = page.waitForResponse(response => response.request().method() === "POST" && new URL(response.url()).pathname === streamPath);
    await page.getByLabel("Message Taslim...").fill(question);
    await page.getByRole("button", { name: /send message/i }).click();
    const sendRequest = await sendRequestPromise;
    const sendResponse = await sendResponsePromise;
    expect(sendResponse.status()).toBe(200);
    expect(sendRequest.headers()["x-csrf-token"]).toBeTruthy();
    expect(sendRequest.postDataJSON()).toMatchObject({ content: question, attachmentIds: [extractedDiagram.id] });
    await expect(page.locator(".chat-message-user").getByText(question, { exact: true })).toBeVisible();
    await expect(page.locator(".chat-message-assistant").getByText(diagram.target, { exact: true })).toBeVisible();

    const messagesPath = `/api/conversations/${conversation.id}/messages`;
    const beforeReload = await apiJson<PersistedChatMessage[]>(page.request, "GET", messagesPath);
    expect(beforeReload.map(message => message.role)).toEqual(["User", "Assistant"]);
    expect(beforeReload[0]).toMatchObject({ content: question, status: "Completed" });
    expect(beforeReload[1]).toMatchObject({ content: diagram.target, status: "Completed", isTestResponse: true });

    await page.reload();
    await expect(page.getByRole("heading", { name: conversation.title })).toBeVisible();
    await expect(page.locator(".chat-message-assistant").getByText(diagram.target, { exact: true })).toBeVisible();
    const afterReload = await apiJson<PersistedChatMessage[]>(page.request, "GET", messagesPath);
    expect(afterReload.map(message => message.id)).toEqual(beforeReload.map(message => message.id));

    const nearLimit = makeDiagramFixture(nearUploadCeilingSizeBytes);
    const nearLimitFileName = `synthetic-near-ceiling-${randomUUID().slice(0, 8)}.pdf`;
    const nearLimitFile = await measureUpload("near-25-MiB-26213376-bytes", nearUploadCeilingSizeBytes, containerId!, () =>
      uploadThroughComposer(page, auth.personalWorkspace.id, conversation.id, nearLimitFileName, nearLimit.bytes));
    expect(nearLimitFile).toMatchObject({
      workspaceId: auth.personalWorkspace.id,
      conversationId: conversation.id,
      originalFileName: nearLimitFileName,
      contentType: "application/pdf",
      sizeBytes: nearUploadCeilingSizeBytes,
      storageProvider: "Local",
      status: "Ready",
      textExtractionStatus: "Ready",
    });
    expect(nearLimitFile.extractedTextLength).toBeGreaterThan(0);
    const nearLimitReadback = await ownerReadback(page, nearLimitFile.id);
    expect(nearLimitReadback).toMatchObject({ id: nearLimitFile.id, status: "Ready", textExtractionStatus: "Ready", sizeBytes: nearUploadCeilingSizeBytes });
    expect(nearLimitReadback.extractedTextLength).toBeGreaterThan(0);

    console.log(`[PDF_ACCEPTANCE_RESULT] timeout_status=${timeoutFile.status}/${timeoutFile.textExtractionStatus} timeout_tree_not_running=true recovery_answer_grounded=true exact_fixture_bytes=${exactRegressionSizeBytes} exact_status=${extractedDiagram.status}/${extractedDiagram.textExtractionStatus} near_limit_fixture_bytes=${nearUploadCeilingSizeBytes} near_limit_status=${nearLimitFile.status}/${nearLimitFile.textExtractionStatus} worker_timeout_ms=${workerTimeoutMilliseconds} worker_memory_limit_bytes=${workerMemoryLimitBytes}`);
    expect(directStoragePuts).toEqual([]);
    expect(blockedExternalRequests).toEqual([]);
  } finally {
    if (ownerRegistered) {
      try {
        await apiJson(page.request, "POST", "/api/auth/logout");
      } catch {
        // A failed browser assertion may close the disposable context before logout.
      }
    }
  }
});
