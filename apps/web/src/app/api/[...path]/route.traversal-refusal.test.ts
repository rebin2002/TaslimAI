import { afterEach, describe, expect, it, vi } from "vitest";
import { MAX_USER_UPLOAD_FILE_BYTES } from "../../../lib/fileUploadLimits";
import { GET, POST } from "./route";

const origin = (process.env.NEXT_PUBLIC_API_URL ?? "http://localhost:5000").replace(/\/$/, "");
const sample = "https://web.invalid/api/catalog/example";
const context = (path: string[]) => ({ params: Promise.resolve({ path }) });
const session = { cookie: "taste=test-only", "x-csrf-token": "test-only" };
const invalidPath = { error: { code: "INVALID_PATH", message: "The requested path is not valid." } };

describe("proxy route validation and accepted request fidelity", () => {
  afterEach(() => vi.unstubAllGlobals());

  it.each([".", "%2e", "%252e", "%25252e"])("rejects a relative catalog segment (%s) before reading a POST body", async segment => {
    const upstream = vi.fn();
    vi.stubGlobal("fetch", upstream);
    const pull = vi.fn((controller: ReadableStreamDefaultController<Uint8Array>) => {
      controller.enqueue(new Uint8Array([42]));
      controller.close();
    });
    const stream = new ReadableStream<Uint8Array>({ pull }, { highWaterMark: 0 });
    const request = new Request(sample, {
      method: "POST", headers: session, body: stream, duplex: "half",
    } as RequestInit & { duplex: "half" });

    const result = await POST(request, context(["catalog", segment, "example"]));
    expect(result.status).toBe(400);
    expect(await result.json()).toEqual(invalidPath);
    expect(request.bodyUsed).toBe(false);
    expect(pull).not.toHaveBeenCalled();
    expect(upstream).not.toHaveBeenCalled();
  });

  it("returns the path refusal before checking the declared request size", async () => {
    const upstream = vi.fn();
    vi.stubGlobal("fetch", upstream);
    const request = new Request(sample, {
      method: "POST",
      body: "fixture",
      headers: { ...session, "content-length": String(MAX_USER_UPLOAD_FILE_BYTES + 1) },
    });
    const result = await POST(request, context(["catalog", ".", "example"]));
    expect(result.status).toBe(400);
    expect(await result.json()).toEqual(invalidPath);
    expect(request.bodyUsed).toBe(false);
    expect(upstream).not.toHaveBeenCalled();
  });

  it("forwards an ordinary authenticated POST with the original query, body, cookie and CSRF token", async () => {
    const upstream = vi.fn<(target: string, init: RequestInit) => Promise<Response>>()
      .mockResolvedValue(Response.json({ ok: true }));
    vi.stubGlobal("fetch", upstream);
    const body = JSON.stringify({ title: "Example" });
    const query = "?view=list&tag=one&tag=two";
    const response = await POST(new Request(sample + query, {
      method: "POST", headers: { ...session, "content-type": "application/json" }, body,
    }), context(["catalog", "example"]));

    expect(response.status).toBe(200);
    expect(upstream).toHaveBeenCalledTimes(1);
    const [target, init] = upstream.mock.calls[0];
    expect(target).toBe(origin + "/api/catalog/example" + query);
    expect(init.method).toBe("POST");
    expect(new Headers(init.headers).get("cookie")).toBe(session.cookie);
    expect(new Headers(init.headers).get("x-csrf-token")).toBe(session["x-csrf-token"]);
    expect(await new Response(init.body).text()).toBe(body);
  });

  it.each([
    ["...", "..."], ["..sample", "..sample"], ["report.v2", "report.v2"],
    ["....", "...."], ["sample%2fpage", "sample%252fpage"],
    ["sample%5cpage", "sample%255cpage"], ["%zz", "%25zz"],
  ])("preserves ordinary non-relative catalog name %s and query", async (name, encoded) => {
    const upstream = vi.fn<(target: string, init: RequestInit) => Promise<Response>>()
      .mockResolvedValue(Response.json({ ok: true }));
    vi.stubGlobal("fetch", upstream);
    const result = await GET(new Request(sample + "?tag=one&tag=two", { headers: session }), context(["catalog", name]));
    expect(result.status).toBe(200);
    expect(upstream).toHaveBeenCalledTimes(1);
    const [target, init] = upstream.mock.calls[0];
    expect(target).toBe(origin + "/api/catalog/" + encoded + "?tag=one&tag=two");
    expect(new Headers(init.headers).get("cookie")).toBe(session.cookie);
  });

  // Preserve the exact legitimate-path controls from #1107 without restoring
  // its unsafe relative-segment rewrite expectations.
  it.each<{ path: string[]; expected: string }>([
    { path: ["v1", "documents", "doc-1", "download"], expected: "v1/documents/doc-1/download" },
    { path: ["v1", "...", "admin"], expected: "v1/.../admin" },
    { path: ["v1", "..admin"], expected: "v1/..admin" },
    { path: ["a.dot.com", "x"], expected: "a.dot.com/x" },
    { path: ["%zz", "health"], expected: "%25zz/health" },
  ])("forwards exact legitimate path $expected without rewriting", async ({ path, expected }) => {
    const upstream = vi.fn<(target: string, init: RequestInit) => Promise<Response>>()
      .mockResolvedValue(Response.json({ ok: true }));
    vi.stubGlobal("fetch", upstream);
    const query = "?tag=one&tag=two";
    const result = await GET(new Request(sample + query, { headers: session }), context(path));

    expect(result.status).toBe(200);
    expect(upstream).toHaveBeenCalledTimes(1);
    const [target, init] = upstream.mock.calls[0];
    const exactTarget = origin + "/api/" + expected + query;
    expect(target).toBe(exactTarget);
    expect(new Request(target).url).toBe(new Request(exactTarget).url);
    expect(init.method).toBe("GET");
    expect(new Headers(init.headers).get("cookie")).toBe(session.cookie);
  });
});
