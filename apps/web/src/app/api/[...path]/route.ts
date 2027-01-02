import { MAX_USER_UPLOAD_FILE_BYTES, MAX_USER_UPLOAD_REQUEST_BODY_BYTES } from "../../../lib/fileUploadLimits";

const configuredApiUrl = process.env.NEXT_PUBLIC_API_URL;
if (process.env.NODE_ENV === "production" && (!configuredApiUrl || !configuredApiUrl.startsWith("https://")))
  throw new Error("NEXT_PUBLIC_API_URL must be an HTTPS URL in production.");
const apiOrigin = (configuredApiUrl ?? "http://localhost:5000").replace(/\/$/, "");
const MAX_PROXY_BODY_BYTES = MAX_USER_UPLOAD_FILE_BYTES;
const UPSTREAM_TIMEOUT_MS = 30_000;
const DIRECTOR_PROPOSAL_TIMEOUT_MS = 180_000;
// Every extra percent-encoding round is another spelling of the same relative
// segment (%2e%2e, %252e%252e, ...), so decoding is iterated a bounded number of
// times instead of assumed to stop after one pass.
const MAX_RELATIVE_DECODE_ROUNDS = 4;
// The namespace this proxy may forward into, resolved once from the configured
// origin so a base path in NEXT_PUBLIC_API_URL keeps being respected.
const apiNamespacePathname = new URL(`${apiOrigin}/api/`).pathname;
// Remove the entire client-controlled forwarding namespace, not just today's
// commonly recognized names (e.g. X-Forwarded-Client-Cert and future variants).
// The upstream HTTPS/cookie trust boundary must never depend on client metadata.
function stripUntrustedForwardingHeaders(headers: Headers): void {
  // Snapshot names: deleting during a live Headers iterator can skip the next key.
  for (const name of [...headers.keys()]) {
    if (name === "forwarded" || name === "via" || name === "x-real-ip" || name.startsWith("x-forwarded-")) {
      headers.delete(name);
    }
  }
}

// RFC 9110 §7.6.1 reserves these fields for a single transport hop, and Proxy-*
// carries that hop's own auth challenge and credentials. The browser's hop ends
// at this proxy, not the API behind it, so these fields must not cross either boundary.
const HOP_BY_HOP_HEADERS: readonly string[] = [
  "connection",
  "keep-alive",
  "proxy-authenticate",
  "proxy-authorization",
  "te",
  "trailer",
  "transfer-encoding",
  "upgrade",
];

function stripHopByHopHeaders(headers: Headers): void {
  const removable = new Set(HOP_BY_HOP_HEADERS);
  // A sender may extend the set by naming fields in its own Connection header.
  for (const token of (headers.get("connection") ?? "").split(",")) {
    const name = token.trim().toLowerCase();
    if (name) removable.add(name);
  }
  // Snapshot names: deleting during a live Headers iterator can skip the next key.
  for (const name of [...headers.keys()]) {
    if (removable.has(name)) headers.delete(name);
  }
}

type RouteContext = { params: Promise<{ path: string[] }> };

const bodyMethods = new Set(["POST", "PUT", "PATCH", "DELETE"]);

// Response status text is untrusted upstream data. Accept only HTTP reason-phrase
// bytes (HTAB, SP/VCHAR, and obs-text); otherwise degrade to the empty phrase.
function safeStatusText(value: unknown): string {
  if (typeof value !== "string") return "";
  for (const character of value) {
    const code = character.codePointAt(0) ?? 0;
    if (code !== 0x09 && !(code >= 0x20 && code <= 0x7e) && !(code >= 0x80 && code <= 0xff)) return "";
  }
  return value;
}

// Fetch Response bodies are forbidden for these statuses.
const NULL_BODY_STATUSES = new Set([101, 103, 204, 205, 304]);

function hasWorkspaceFileUploadAllowance(request: Request, path: string[]): boolean {
  return request.method === "POST"
    && path.length === 3
    && path[0] === "workspaces"
    && path[2] === "files"
    && (request.headers.get("content-type") ?? "").toLowerCase().startsWith("multipart/form-data");
}

// encodeURIComponent() leaves "." and ".." untouched, so a relative segment
// supplied to the catch-all survives into the target string and the URL parser
// collapses it out of the forwarded namespace: `/api/v1/../../admin` is parsed
// as `/admin`, still carrying the caller's session cookie.
//
// Such a segment must be refused, never dropped. Removing it keeps the request
// inside `/api/` but silently retargets it onto a *different* live endpoint
// (`/api/users/../delete` -> `/api/users/delete`), so for a state-changing
// method an authenticated request executes against a resource nobody
// addressed. Refusal is the only outcome that preserves both containment and
// the caller's intent.
//
// A percent-decode failure is treated as an ordinary segment: the encoded form
// cannot be parsed as a dot segment by the URL parser.
function isRelativePathSegment(segment: string): boolean {
  let candidate = segment;
  for (let round = 0; round < MAX_RELATIVE_DECODE_ROUNDS; round++) {
    if (candidate === "." || candidate === "..") return true;
    let decoded: string;
    try {
      decoded = decodeURIComponent(candidate);
    } catch {
      return false;
    }
    if (decoded === candidate) return false;
    candidate = decoded;
  }
  return candidate === "." || candidate === "..";
}

// Fixed-text, non-disclosing envelope: it echoes neither the offending path nor
// the segment nor the upstream origin, so it cannot be used to probe routing
// internals the way the scanner traffic pinned by this lane does.
function refuseInvalidPath(): Response {
  return Response.json(
    { error: { code: "INVALID_PATH", message: "The requested path is not valid." } },
    { status: 400 },
  );
}

function splitCombinedSetCookieHeader(value: string): string[] {
  return value.split(/,(?=\s*[^;,=\s]+=[^;,]*)/).map(cookie => cookie.trim()).filter(Boolean);
}

function getSetCookieHeaders(headers: Headers): string[] {
  const headersWithSetCookie = headers as Headers & { getSetCookie?: () => string[] };
  const setCookies = headersWithSetCookie.getSetCookie?.call(headersWithSetCookie);
  if (setCookies && setCookies.length > 0) return setCookies;
  const combined = headers.get("set-cookie");
  return combined ? splitCombinedSetCookieHeader(combined) : [];
}

async function readBoundedBody(request: Request, maxBodyBytes: number): Promise<ArrayBuffer | Response> {
  const declaredLength = request.headers.get("content-length");
  if (declaredLength && Number.isFinite(Number(declaredLength)) && Number(declaredLength) > maxBodyBytes)
    return Response.json({ error: { code: "REQUEST_TOO_LARGE", message: "The request body is too large." } }, { status: 413 });
  if (!request.body) return new ArrayBuffer(0);

  const reader = request.body.getReader();
  const chunks: Uint8Array[] = [];
  let total = 0;
  try {
    while (true) {
      const { done, value } = await reader.read();
      if (done) break;
      total += value.byteLength;
      if (total > maxBodyBytes)
        return Response.json({ error: { code: "REQUEST_TOO_LARGE", message: "The request body is too large." } }, { status: 413 });
      chunks.push(value);
    }
  } finally {
    reader.releaseLock();
  }

  const body = new Uint8Array(total);
  let offset = 0;
  for (const chunk of chunks) {
    body.set(chunk, offset);
    offset += chunk.byteLength;
  }
  return body.buffer;
}

async function forward(request: Request, context: RouteContext): Promise<Response> {
  const { path } = await context.params;
  // First guard: refuse dot-relative segments before the target is composed,
  // before any header is copied and before the request body is read.
  if (path.some(isRelativePathSegment)) return refuseInvalidPath();
  const target = `${apiOrigin}/api/${path.map((segment) => encodeURIComponent(segment)).join("/")}${new URL(request.url).search}`;
  // Second, independent guard: if composition ever normalizes outside the
  // forwarding namespace for any other reason, refuse before fetch() so neither
  // the request line nor any credential header can leave it. Valid paths, auth
  // forwarding and the existing 413/503/504 envelopes are unchanged.
  let targetPathname: string;
  try {
    targetPathname = new URL(target).pathname;
  } catch {
    return refuseInvalidPath();
  }
  if (!targetPathname.startsWith(apiNamespacePathname)) return refuseInvalidPath();
  const headers = new Headers(request.headers);
  headers.delete("host");
  headers.delete("content-length");
  headers.delete("accept-encoding");
  if (headers.has("range")) headers.set("accept-encoding", "identity");
  // The API trusts one hosting-proxy hop for the original HTTPS scheme so it
  // can issue Secure cookies. Never let a browser manufacture that metadata
  // through this same-origin proxy.
  stripUntrustedForwardingHeaders(headers);
  // Keep transport-hop metadata (including Proxy-Authorization) out of the API.
  stripHopByHopHeaders(headers);

  const init: RequestInit & { duplex?: "half" } = {
    method: request.method,
    headers,
    redirect: "manual",
    cache: "no-store",
  };
  if (bodyMethods.has(request.method)) {
    const maxBodyBytes = hasWorkspaceFileUploadAllowance(request, path)
      ? MAX_USER_UPLOAD_REQUEST_BODY_BYTES
      : MAX_PROXY_BODY_BYTES;
    const body = await readBoundedBody(request, maxBodyBytes);
    if (body instanceof Response) return body;
    init.body = body;
  }

  let upstream: Response;
  const controller = new AbortController();
  const directorProposal = request.method === "POST" && path.length === 4 &&
    path[0] === "movie-director" && path[1] === "projects" && !!path[2] && path[3] === "proposals";
  const timeout = setTimeout(() => controller.abort(), directorProposal ? DIRECTOR_PROPOSAL_TIMEOUT_MS : UPSTREAM_TIMEOUT_MS);
  const upstreamSignal = AbortSignal.any([request.signal, controller.signal]);
  try {
    upstream = await fetch(target, { ...init, signal: upstreamSignal });
  } catch (error) {
    if (error instanceof DOMException && error.name === "AbortError")
      return Response.json({ error: { code: "API_TIMEOUT", message: directorProposal ? "The Director took too long to respond. Your draft is still here. Retry the proposal." : "The service took too long to respond. Please try again." } }, { status: 504 });
    return Response.json(
      { error: { code: "API_UNAVAILABLE", message: "The service is temporarily unavailable. Please try again." } },
      { status: 503 },
    );
  } finally {
    clearTimeout(timeout);
  }

  // Treat every upstream-owned part of the response head as untrusted: invalid
  // metadata must map to the existing safe 503 contract, not escape as a framework error.
  try {
    const responseHeaders = new Headers(upstream.headers);
    // A partial media response carries the exact number of bytes the player requested.
    // Fetch decodes encoded bodies, so only forward a length for unencoded ranges.
    if (upstream.status !== 206 || responseHeaders.has("content-encoding") || !responseHeaders.has("content-range"))
      responseHeaders.delete("content-length");
    responseHeaders.delete("content-encoding");
    stripHopByHopHeaders(responseHeaders);
    // A personalized API response must never be stored by a shared cache.
    // Public, unauthenticated API responses retain their upstream cache policy.
    if (request.headers.has("cookie") || request.headers.has("authorization")) {
      responseHeaders.set("cache-control", "private, no-store");
    }

    const setCookies = getSetCookieHeaders(responseHeaders);
    responseHeaders.delete("set-cookie");
    if (setCookies.length > 0) {
      for (const cookie of setCookies) responseHeaders.append("set-cookie", cookie);
    }

    const bodylessStatus = NULL_BODY_STATUSES.has(upstream.status);
    if (bodylessStatus && upstream.body) {
      try {
        void upstream.body.cancel().catch(() => {});
      } catch {
        // The stream may already be locked or errored; still return a bodyless response.
      }
    }
    return new Response(bodylessStatus ? null : upstream.body, {
      status: upstream.status,
      statusText: safeStatusText(upstream.statusText),
      headers: responseHeaders,
    });
  } catch {
    try {
      await upstream.body?.cancel();
    } catch {
      // The stream is already errored; nothing left to release.
    }
    return Response.json(
      { error: { code: "API_UNAVAILABLE", message: "The service is temporarily unavailable. Please try again." } },
      { status: 503 },
    );
  }
}

export const GET = forward;
export const POST = forward;
export const PUT = forward;
export const PATCH = forward;
export const DELETE = forward;
export const OPTIONS = forward;
