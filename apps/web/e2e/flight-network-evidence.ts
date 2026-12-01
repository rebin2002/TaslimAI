import { randomUUID } from "node:crypto";
import type { Page, Request } from "@playwright/test";

type Delivery = { url: string; body: string } | { url: string; decodedSize: number };

export async function observeFlightNetwork(page: Page, maxBytes: number) {
  const requests = new Map<string, Request | null>();
  const deliveries = new Map<string, Buffer | null>();
  const completedSizes = new Map<string, number | null>();
  const binding = "__flightDelivery_" + randomUUID().replaceAll("-", "");
  page.on("request", request => {
    const parsed = new URL(request.url());
    if (["127.0.0.1", "localhost", "[::1]"].includes(parsed.hostname) && parsed.searchParams.has("_rsc")) {
      requests.set(request.url(), requests.has(request.url()) ? null : request);
    }
  });
  await page.exposeBinding(binding, ({ frame }, event: Delivery) => {
    const { url } = event;
    if (frame !== page.mainFrame() || !requests.has(url)) return;
    if ("decodedSize" in event) {
      completedSizes.set(url, completedSizes.has(url) ? null : event.decodedSize);
      return;
    }
    const { body } = event;
    // A second Response with the same URL cannot be paired to a Playwright
    // Request using public APIs. Keep ambiguous evidence out of the classifier.
    if (deliveries.has(url) || !body || body.length > 4 * Math.ceil(maxBytes / 3)) {
      deliveries.set(url, null);
      return;
    }
    const bytes = Buffer.from(body, "base64");
    deliveries.set(url, bytes.length <= maxBytes ? bytes : null);
  });
  await page.addInitScript(({ binding, maxBytes }) => {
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
                publish({ url: url.href, body: btoa(binary) });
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
  }, { binding, maxBytes });
  return (request: Request) => {
    const url = request.url();
    if (requests.get(url) !== request || request.method() !== "GET") return { reason: "request-identity-missing-or-ambiguous" };
    const bytes = deliveries.get(url);
    const decodedSize = completedSizes.get(url);
    if (bytes && decodedSize === bytes.length) return { body: bytes, reason: "native-reader-eof-and-resource-timing" };
    return { reason: "full-read-unconfirmed", readerBytes: bytes?.length, timingBytes: decodedSize };
  };
}
