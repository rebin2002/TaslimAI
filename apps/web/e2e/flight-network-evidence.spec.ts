import { createServer } from "node:http";
import { createGzip } from "node:zlib";
import { expect, test } from "@playwright/test";
import { observeFlightNetwork } from "./flight-network-evidence";

test("loopback Flight capture distinguishes completed HTTP bodies from partial or ambiguous bytes", async ({ page }) => {

  const prefix = '0:["synthetic first chunk"]\n';
  const suffix = '1:["synthetic final chunk"]\n';
  const complete = prefix + suffix;
  const oversized = complete.repeat(30);
  const server = createServer((request, response) => {
    const mode = new URL(request.url!, "http://127.0.0.1").searchParams.get("_rsc");
    if (!mode) {
      response.writeHead(200, { "content-type": "text/html" });
      response.end("<title>Local browser transport fixture</title>");
      return;
    }
    response.setHeader("Cache-Control", "no-store");
    response.setHeader("Content-Type", "text/x-component");
    if (mode === "gzip") {
      response.setHeader("Content-Encoding", "gzip");
      const gzip = createGzip();
      gzip.pipe(response);
      gzip.write(prefix);
      gzip.flush(() => gzip.end(suffix));
      return;
    }
    if (mode === "oversize") {
      response.end(oversized);
      return;
    }
    if (mode !== "chunked") response.setHeader("Content-Length", Buffer.byteLength(complete));
    response.write(prefix);
    // The abort case intentionally holds the suffix until the client closes.
    if (mode !== "partial" && mode !== "cancel") setImmediate(() => response.end(suffix));
  });
  await new Promise<void>(resolve => server.listen(0, "127.0.0.1", resolve));
  try {
    const address = server.address();
    if (!address || typeof address !== "object") throw new Error("Missing loopback listener");
    const origin = "http://127.0.0.1:" + address.port;
    const evidence = await observeFlightNetwork(page, 1024);

    await page.goto(origin);
    const get = async (mode: string) => {
      const url = origin + "/fixture?_rsc=" + mode;
      const matched = page.waitForRequest(r => r.url() === url);
      const received = await page.evaluate(async ({ url, mode }) => {
        const controller = new AbortController();
        const response = await fetch(url, { signal: controller.signal });
        const reader = response.body!.getReader();
        const decoder = new TextDecoder();
        let text = "";
        while (true) {
          const part = await reader.read();
          if (part.done) return text;
          text += decoder.decode(part.value, { stream: true });
          if (mode === "partial") { controller.abort(); return text; }
          if (mode === "cancel") { await reader.cancel(); await reader.read(); return text; }
        }
      }, { url, mode });
      return { request: await matched, received };
    };
    const full = await get("complete");
    expect(full.received).toBe(complete);
    await expect.poll(async () => (await evidence(full.request)).body?.toString()).toBe(complete);
    for (const mode of ["partial", "cancel"]) {
      const partial = await get(mode);
      expect(partial.received).toBe(prefix);
      expect(evidence(partial.request).body).toBeUndefined();
    }

    for (const mode of ["chunked", "gzip"]) {
      const other = await get(mode);
      expect(other.received).toBe(complete);
      await expect.poll(() => evidence(other.request).body?.toString()).toBe(complete);
    }

    const large = await get("oversize");
    expect(large.received).toBe(oversized);
    expect(evidence(large.request).body).toBeUndefined();

    const repeated = await get("complete");
    expect(repeated.received).toBe(complete);
    expect(evidence(repeated.request).reason).toBe("request-identity-missing-or-ambiguous");
    expect(evidence(full.request).reason).toBe("request-identity-missing-or-ambiguous");
  } finally {
    server.closeAllConnections();
    await new Promise<void>((resolve, reject) => server.close(error => error ? reject(error) : resolve()));
  }
});

test("existing Next request IDs distinguish overlapping Flight reads without rescuing a canceled reader", async ({ page, browserName }) => {
  test.skip(browserName !== "chromium", "The per-request byte count is from Chromium");
  const waiting = new Map<string, import("node:http").ServerResponse>();
  const server = createServer((request, response) => {
    const id = request.headers["x-nextjs-request-id"];
    if (typeof id !== "string") {
      response.writeHead(200, { "Content-Type": "text/html" });
      response.end("<title>Overlapping loopback fetches</title>");
      return;
    }
    waiting.set(id, response);
    if (waiting.size === 3) {
      // Open all three responses only after every same-URL GET has arrived.
      for (const [key, pending] of waiting) {
        pending.writeHead(200, { "Content-Type": "text/x-component", "Cache-Control": "no-store" });
        pending.write("first-" + key);
        if (key !== "cut") setImmediate(() => pending.end("-last"));
      }
    }
  });
  await new Promise<void>(resolve => server.listen(0, "127.0.0.1", resolve));
  try {
    const address = server.address();
    if (!address || typeof address !== "object") throw new Error("Missing loopback listener");
    const url = "http://127.0.0.1:" + address.port;
    const evidence = await observeFlightNetwork(page, 1024);
    const requests = new Map<string, import("@playwright/test").Request>();
    page.on("request", request => {
      const id = request.headers()["x-nextjs-request-id"];
      if (id) requests.set(id, request);
    });
    await page.goto(url);
    const result = await page.evaluate(async () => Promise.all(["one", "two", "cut"].map(async id => {
      const response = await fetch("/fixture?_rsc=shared", { cache: "no-store", headers: { "x-nextjs-request-id": id } });
      const reader = response.body!.getReader();
      const decoder = new TextDecoder();
      let body = "";
      while (true) {
        const piece = await reader.read();
        if (piece.done) return body;
        body += decoder.decode(piece.value, { stream: true });
        if (id === "cut") {
          await reader.cancel();
          return body;
        }
      }
    })));
    expect(result).toEqual(["first-one-last", "first-two-last", "first-cut"]);
    for (const id of ["one", "two"]) {
      const request = requests.get(id);
      if (!request) throw new Error("Missing fixture network request " + id);
      await expect.poll(() => evidence(request).reason).toBe("native-reader-eof-and-matching-network-id");
      expect(evidence(request).body?.toString()).toBe("first-" + id + "-last");
    }
    const cut = requests.get("cut");
    if (!cut) throw new Error("Missing canceled fixture request");
    expect(evidence(cut).body).toBeUndefined();
  } finally {
    server.closeAllConnections();
    await new Promise<void>((resolve, reject) => server.close(error => error ? reject(error) : resolve()));
  }
});
