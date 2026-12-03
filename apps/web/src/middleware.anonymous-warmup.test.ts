import { describe, expect, it } from "vitest";
import { NextRequest } from "next/server";
import middleware, {
  PRIVATE_DOC_CACHE_CONTROL,
  PRIVATE_DOC_ROBOTS,
  config,
} from "./middleware";

// Provenance: PR #1089 source commit 8421cad404030666997746f148c5785dcb6c13b2.
// This provider-free contract uses only normal documents, credential forms,
// route payloads and an inert synthetic session cookie. No socket is opened.
const SYNTHETIC_SESSION_COOKIE = "taslim.auth=synthetic-session-fixture-00000000";
interface RequestOptions {
  session?: boolean;
}
function requestFor(pathWithQuery: string, options: RequestOptions = {}): NextRequest {
  const headers = new Headers();
  if (options.session) headers.set("cookie", SYNTHETIC_SESSION_COOKIE);
  return new NextRequest(`http://localhost:3000${pathWithQuery}`, { headers });
}
// Mirrors how Next evaluates config.matcher: a request runs middleware when
// any entry matches the whole pathname.
function matcherAdmits(pathname: string): boolean {
  return config.matcher.some((pattern) => new RegExp(`^${pattern}$`).test(pathname));
}
function policyFor(pathWithQuery: string, options: RequestOptions = {}) {
  const headers = middleware(requestFor(pathWithQuery, options)).headers;
  return {
    cacheControl: headers.get("Cache-Control"),
    robots: headers.get("X-Robots-Tag"),
    setCookie: headers.get("set-cookie"),
    location: headers.get("location"),
  };
}
function expectSharedCacheRefusal(cacheControl: string | null, label: string): void {
  expect(cacheControl, label).toBe(PRIVATE_DOC_CACHE_CONTROL);
  expect(cacheControl ?? "", label).toMatch(/no-store/);
  expect(cacheControl ?? "", label).not.toMatch(/s-maxage|public|max-age=(?!0[ ,]|0$)/);
}
describe("anonymous cache-warm-up vs authenticated response (SSR cache isolation)", () => {
  it("gives anonymous and authenticated requests the identical private policy on auth-gated documents", () => {
    for (const path of ["/", "/chat", "/projects", "/account/billing", "/personal/health"]) {
      const warmUp = policyFor(path);
      const authenticated = policyFor(path, { session: true });
      expect(authenticated, path).toEqual(warmUp);
      expectSharedCacheRefusal(warmUp.cacheControl, `${path} anonymous`);
      expectSharedCacheRefusal(authenticated.cacheControl, `${path} authenticated`);
      expect(warmUp.robots, `${path} anonymous`).toBe(PRIVATE_DOC_ROBOTS);
      expect(authenticated.robots, `${path} authenticated`).toBe(PRIVATE_DOC_ROBOTS);
      expect(warmUp.setCookie, path).toBeNull();
      expect(authenticated.setCookie, path).toBeNull();
    }
  });

  it("stays a pass-through so ordinary redirect and error variants inherit the fenced policy", () => {
    for (const path of ["/chat", "/account/billing", "/personal/health"]) {
      for (const variant of [undefined, { session: true }]) {
        const response = middleware(requestFor(path, variant ?? {}));
        expect(response.status, path).toBeLessThan(300);
        expect(response.headers.get("location"), path).toBeNull();
        expectSharedCacheRefusal(response.headers.get("Cache-Control"), path);
      }
    }
  });

  it("fences ordinary RSC payload variants identically under warm-up and authenticated requests", () => {
    for (const path of ["/chat.rsc", "/projects.rsc", "/projects?_rsc=0123"]) {
      const warmUp = policyFor(path);
      const authenticated = policyFor(path, { session: true });
      expect(matcherAdmits(new URL(`http://localhost:3000${path}`).pathname), path).toBe(true);
      expect(authenticated, path).toEqual(warmUp);
      expectSharedCacheRefusal(warmUp.cacheControl, `${path} anonymous`);
      expectSharedCacheRefusal(authenticated.cacheControl, `${path} authenticated`);
    }
  });

  it("fences ordinary case-sensitive and unknown-route error documents for both session states", () => {
    for (const path of ["/Login", "/LOGIN", "/some-future-private-surface"]) {
      const warmUp = policyFor(path);
      const authenticated = policyFor(path, { session: true });
      expect(matcherAdmits(new URL(`http://localhost:3000${path}`).pathname), path).toBe(true);
      expect(authenticated, path).toEqual(warmUp);
      expectSharedCacheRefusal(warmUp.cacheControl, `${path} anonymous`);
      expectSharedCacheRefusal(authenticated.cacheControl, `${path} authenticated`);
      expect(warmUp.setCookie, path).toBeNull();
      expect(authenticated.setCookie, path).toBeNull();
    }
  });

  it("keeps the warm-up sequence stateless across authenticated follow-ups", () => {
    const warmUp = policyFor("/chat");
    const first = policyFor("/chat", { session: true });
    const second = policyFor("/chat", { session: true });
    expect(first).toEqual(warmUp);
    expect(second).toEqual(first);
    expectSharedCacheRefusal(second.cacheControl, "/chat follow-up");
  });

  it("keeps the public login form outside the fence while its private redirect origin stays fenced", () => {
    expectSharedCacheRefusal(policyFor("/chat?next=%2Fprojects").cacheControl, "/chat?next=%2Fprojects");
    expect(policyFor("/login?next=%2Fchat").cacheControl).toBeNull();
  });
});
