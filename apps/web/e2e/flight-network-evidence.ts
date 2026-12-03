import { randomUUID } from "node:crypto";
import type { Page, Request } from "@playwright/test";

const nextRequestIdHeader = "x-nextjs-request-id";
type Delivery = { url: string; body: string; nextId?: string } | { url: string; decodedSize: number };
type NetworkRead = { url: string; status?: number; flight: boolean; bytes: number; terminal?: string };

function setUnique<T>(map: Map<string, T | null>, key: string, value: T) {
  map.set(key, map.has(key) ? null : value);
}

// Next dev supplies a per-fetch request ID. Chromium can report the byte count
// for that exact HTTP exchange, even when a second GET for the same URL overlaps.
async function observeNextIds(page: Page) {
  const keyed = new Map<string, NetworkRead | null>();
  if (page.context().browser()?.browserType().name() !== "chromium") return keyed;
  const session = await page.context().newCDPSession(page);
  const active = new Map<string, NetworkRead>();
  session.on("Network.requestWillBeSent", ({ requestId, request, redirectResponse }) => {
    // A redirect reuses a DevTools ID. Neither exchange may borrow its counters.
    if (redirectResponse) {
      const previous = active.get(requestId);
      if (previous) previous.flight = false;
      active.delete(requestId);
      return;
    }
    const id = Object.entries(request.headers).find(([name]) => name.toLowerCase() === nextRequestIdHeader)?.[1];
    if (typeof id !== "string" || !id || request.method !== "GET") return;
    const parsed = new URL(request.url);
    if (!["127.0.0.1", "localhost", "[::1]"].includes(parsed.hostname) || !parsed.searchParams.has("_rsc")) return;
    const read: NetworkRead = { url: request.url, flight: false, bytes: 0 };
    setUnique(keyed, id, read);
    active.set(requestId, read);
  });
  session.on("Network.responseReceived", ({ requestId, response }) => {
    const read = active.get(requestId);
    if (read) {
      read.status = response.status;
      read.flight = read.url === response.url && response.mimeType === "text/x-component" &&
        !response.fromServiceWorker && !response.fromDiskCache;
    }
  });
  session.on("Network.dataReceived", ({ requestId, dataLength }) => {
    const read = active.get(requestId);
    if (read) read.bytes += dataLength;
  });
  function finish(requestId: string, terminal: string) {
    const read = active.get(requestId);
    if (read) read.terminal = terminal;
    active.delete(requestId);
  }
  session.on("Network.loadingFinished", ({ requestId }) => finish(requestId, "finished"));
  session.on("Network.loadingFailed", ({ requestId, errorText }) => finish(requestId, errorText));
  await session.send("Network.enable");
  return keyed;
}

export async function observeFlightNetwork(page: Page, maxBytes: number) {
  const requests = new Map<string, Request | null>();
  const requestsById = new Map<string, Request | null>();
  const bodiesById = new Map<string, { url: string; bytes: Buffer } | null>();
  const networkById = await observeNextIds(page);
  const deliveries = new Map<string, Buffer | null>();
  const completedSizes = new Map<string, number | null>();
  const binding = "__flightDelivery_" + randomUUID().replaceAll("-", "");
  page.on("request", request => {
    const parsed = new URL(request.url());
    if (["127.0.0.1", "localhost", "[::1]"].includes(parsed.hostname) && parsed.searchParams.has("_rsc")) {
      setUnique(requests, request.url(), request);
      const id = request.headers()[nextRequestIdHeader];
      if (id) setUnique(requestsById, id, request);
    }
  });
  await page.exposeBinding(binding, ({ frame }, event: Delivery) => {
    const { url } = event;
    if (frame !== page.mainFrame() || !requests.has(url)) return;
    if ("decodedSize" in event) {
      completedSizes.set(url, completedSizes.has(url) ? null : event.decodedSize);
      return;
    }
    const { body, nextId } = event;
    if (!body || body.length > 4 * Math.ceil(maxBytes / 3)) return;
    const bytes = Buffer.from(body, "base64");
    if (bytes.length > maxBytes) return;
    setUnique(deliveries, url, bytes);
    if (nextId) setUnique(bodiesById, nextId, { url, bytes });
  });
  await page.addInitScript(({ binding, maxBytes, nextRequestIdHeader }) => {
    const publish = (event: Delivery) => {
      const send = (window as unknown as Record<string, (message: Delivery) => Promise<void>>)[binding];
      void send(event).catch(() => undefined);
    };
    new PerformanceObserver(list => {
      for (const entry of list.getEntries() as PerformanceResourceTiming[]) {
        const url = new URL(entry.name);
        if (url.origin === location.origin && url.searchParams.has("_rsc")) {
          const decodedSize = entry.responseStatus === 200 && entry.encodedBodySize > 0 ? entry.decodedBodySize : 0;
          publish({ url: url.href, decodedSize });
        }
      }
    }).observe({ type: "resource", buffered: true });
    const responseIds = new WeakMap<Response, string>();
    const fetch = window.fetch;
    window.fetch = function(input, init) {
      const result = fetch.call(this, input, init);
      // Inspect the existing init and original promise without changing the
      // request, headers, signal, response, or the promise the caller receives.
      try {
        const url = new URL(input instanceof Request ? input.url : input.toString(), location.href);
        if (url.origin === location.origin && url.searchParams.has("_rsc")) {
          const headers = new Headers(init?.headers ?? (input instanceof Request ? input.headers : undefined));
          const id = headers.get(nextRequestIdHeader);
          if (id) void result.then(response => { responseIds.set(response, id); }, () => undefined);
        }
      } catch { /* Leave unsupported input uncorrelated. */ }
      return result;
    };
    const descriptor = Object.getOwnPropertyDescriptor(Response.prototype, "body");
    if (!descriptor?.get) return;
    const getBody = descriptor.get;
    const seen = new WeakSet<ReadableStream>();
    Object.defineProperty(Response.prototype, "body", {
      ...descriptor,
      get(this: Response) {
        const stream = getBody.call(this) as ReadableStream<Uint8Array> | null;
        if (!stream || seen.has(stream) || this.status !== 200 || this.redirected || !this.url) return stream;
        const url = new URL(this.url);
        if (url.origin !== location.origin || !["127.0.0.1", "localhost", "[::1]"].includes(url.hostname)
          || !url.searchParams.has("_rsc") || this.headers.get("content-type")?.split(";")[0].trim() !== "text/x-component") return stream;
        seen.add(stream);
        if (this.bodyUsed || stream.locked) return stream;
        // Observe only an original default reader acquired by the application.
        // No extra read, clone, or tee may consume bytes after cancellation.
        const bodyIsUnused = () => !this.bodyUsed;
        const nextId = responseIds.get(this);
        let acquired = false;
        const getReader = stream.getReader;
        Object.defineProperty(stream, "getReader", { configurable: true, value: function(options?: { mode?: string }) {
          const eligible = this === stream && !options?.mode && !acquired && bodyIsUnused() && !stream.locked;
          const reader = Reflect.apply(getReader, this, options ? [options] : []);
          if (this === stream) acquired = true;
          if (!eligible) return reader;
          const originalRead = reader.read;
          const originalCancel = reader.cancel;
          const originalRelease = reader.releaseLock;
          const chunks: Uint8Array[] = [];
          let size = 0;
          let valid = true;
          function invalidate() { valid = false; chunks.length = 0; }
          Object.defineProperty(reader, "cancel", { configurable: true, value: function(...args: unknown[]) {
            if (this === reader) invalidate();
            return Reflect.apply(originalCancel, this, args);
          } });
          Object.defineProperty(reader, "releaseLock", { configurable: true, value: function(...args: unknown[]) {
            if (this === reader) invalidate();
            return Reflect.apply(originalRelease, this, args);
          } });
          Object.defineProperty(reader, "read", { configurable: true, value: function(...args: unknown[]) {
            const result = Reflect.apply(originalRead, this, args) as Promise<ReadableStreamReadResult<Uint8Array>>;
            if (this === reader) void result.then(part => {
              if (!valid) return;
              if (!part.done) {
                size += part.value.length;
                if (size > maxBytes) invalidate();
                else chunks.push(part.value.slice());
                return;
              }
              if (size > 0) {
                let binary = "";
                for (const chunk of chunks) {
                  for (let offset = 0; offset < chunk.length; offset += 8192) {
                    binary += String.fromCharCode(...chunk.subarray(offset, offset + 8192));
                  }
                }
                publish({ url: url.href, body: btoa(binary), nextId });
              }
              invalidate();
            }, invalidate);
            return result;
          } });
          return reader;
        } });
        return stream;
      },
    });
  }, { binding, maxBytes, nextRequestIdHeader });
  return (request: Request) => {
    const url = request.url();
    if (request.method() !== "GET") return { reason: "unsupported-method" };
    const id = request.headers()[nextRequestIdHeader];
    if (id && requestsById.get(id) === request) {
      const read = networkById.get(id);
      const received = bodiesById.get(id);
      if (read?.url === url && read.status === 200 && read.flight && received?.url === url &&
        received.bytes.length > 0 && received.bytes.length === read.bytes &&
        (read.terminal === "finished" || read.terminal === "net::ERR_ABORTED")) {
        return { body: received.bytes, reason: "native-reader-eof-and-matching-network-id" };
      }
      if (requests.get(url) !== request) {
        return { reason: "incomplete-network-id-capture", readerBytes: received?.bytes.length, timingBytes: read?.bytes };
      }
    }
    if (requests.get(url) !== request) return { reason: "request-identity-missing-or-ambiguous" };
    const bytes = deliveries.get(url);
    const decodedSize = completedSizes.get(url);
    if (bytes && decodedSize === bytes.length) return { body: bytes, reason: "native-reader-eof-and-resource-timing" };
    return { reason: "full-read-unconfirmed", readerBytes: bytes?.length, timingBytes: decodedSize };
  };
}
