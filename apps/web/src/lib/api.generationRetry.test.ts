import { afterEach, describe, expect, it, vi } from "vitest";

afterEach(() => { vi.unstubAllGlobals(); vi.resetModules(); });

const quote = {
  jobId: "job-1",
  confirmationRequired: true,
  priorVerifiedProviderSpendUsd: 0.1,
  estimatedNextAttemptProviderCostUsd: 0.2,
  currency: "USD",
  confirmationToken: "signed-quote-token",
};
const rawJob = {
  id: "retry-job-2", workspaceId: "workspace-1", projectId: null, jobType: "research.generate", status: "Queued",
  title: "Retry", progressPercent: 0, resultJson: null, errorCode: null, errorMessage: null,
  cancellationRequested: false, createdAt: "2026-12-01T00:00:00Z", queuedAt: null, startedAt: null,
  completedAt: null, failedAt: null, cancelledAt: null, outputs: [],
};
function jsonResponse(body: unknown) { return new Response(JSON.stringify(body), { status: 200, headers: { "Content-Type": "application/json" } }); }

describe("generation retry API contract", () => {
  it("reads research and social retry quotes from their studio-specific endpoints", async () => {
    const fetchMock = vi.fn().mockResolvedValueOnce(jsonResponse(quote)).mockResolvedValueOnce(jsonResponse({ ...quote, jobId: "job-2" }));
    vi.stubGlobal("fetch", fetchMock);
    const { api } = await import("./api");

    expect(await api.getResearchGenerationRetryQuote("job/1")).toEqual(quote);
    expect(await api.getSocialGenerationRetryQuote("job-2")).toEqual({ ...quote, jobId: "job-2" });
    expect(fetchMock.mock.calls[0]?.[0]).toEqual(expect.stringContaining("/api/research-generation/jobs/job%2F1/retry-quote"));
    expect(fetchMock.mock.calls[1]?.[0]).toEqual(expect.stringContaining("/api/social-generation/jobs/job-2/retry-quote"));
  });

  it.each([
    ["research", "retryResearchGenerationJob", "/api/research-generation/jobs/job-1/retry"],
    ["social", "retrySocialGenerationJob", "/api/social-generation/jobs/job-1/retry"],
  ] as const)("posts %s retry through CSRF and returns the raw GenerationJobDto", async (studio, methodName, path) => {
    const fetchMock = vi.fn().mockResolvedValueOnce(jsonResponse({ token: "csrf-token" })).mockResolvedValueOnce(jsonResponse(rawJob));
    vi.stubGlobal("fetch", fetchMock);
    const { api } = await import("./api");
    const input = { confirmationToken: "signed-quote-token", confirmed: true };
    const key = `taslim-${studio}-retry-job-1`;

    const result = await api[methodName]("job-1", input, key);

    expect(result).toEqual(rawJob);
    expect("job" in result).toBe(false);
    expect(fetchMock).toHaveBeenCalledTimes(2);
    const [url, request] = fetchMock.mock.calls[1] as [string, RequestInit];
    expect(url).toContain(path);
    const headers = new Headers(request.headers);
    expect(headers.get("Idempotency-Key")).toBe(key);
    expect(headers.get("X-CSRF-TOKEN")).toBe("csrf-token");
    expect(JSON.parse(String(request.body))).toEqual(input);
    expect(request.method).toBe("POST");
    expect(request.credentials).toBe("include");
  });
});
