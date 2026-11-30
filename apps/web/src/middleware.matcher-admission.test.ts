import { describe, expect, it } from "vitest";
import { NextRequest } from "next/server";
import middleware, {
  PRIVATE_DOC_CACHE_CONTROL,
  PRIVATE_DOC_ROBOTS,
  config,
  isPublicDocPath,
} from "./middleware";

// Provenance: PR #1163 source commit 139afcf72701a91f9b9a2410e3cd3aafa9d13c34.
// This integration retains its fixed ordinary-route matrix and adds one
// normalized mixed-case payload/private-policy control from the source draft.
// Other non-standard request-shape cases remain outside this contract.
function admits(pathname: string): boolean {
  return config.matcher.some((pattern) => new RegExp(`^${pattern}$`).test(pathname));
}
function resolved(pathWithQuery: string): string {
  return new URL(`http://localhost:3000${pathWithQuery}`).pathname;
}
function policyFor(path: string) {
  const headers = middleware(new NextRequest(`http://localhost:3000${path}`)).headers;
  return {
    cacheControl: headers.get("Cache-Control"),
    robots: headers.get("X-Robots-Tag"),
  };
}

const PRIVATE_DOCUMENTS = [
  "/",
  "/chat",
  "/projects",
  "/account/billing",
  "/personal/health",
  "/chat.rsc",
  "/projects.rsc",
  "/create/image.rsc",
];
const PUBLIC_AND_ASSET_SURFACES = [
  "/api/auth/me",
  "/api/projects/1/files",
  "/_next/static/chunks/main.js",
  "/_next/image",
  "/robots.txt",
  "/favicon.ico",
  "/manifest.webmanifest",
];

describe("#1038 matcher admission for ordinary routes and assets", () => {
  it("admits normal private documents and App Router RSC payloads", () => {
    for (const path of PRIVATE_DOCUMENTS) {
      const pathname = new URL(`http://localhost:3000${path}`).pathname;
      expect(admits(pathname), path).toBe(true);
      const policy = policyFor(path);
      expect(policy.cacheControl, path).toBe(PRIVATE_DOC_CACHE_CONTROL);
      expect(policy.robots, path).toBe(PRIVATE_DOC_ROBOTS);
    }
  });

  it("keeps a normalized mixed-case RSC payload on the private policy path", () => {
    const path = "/activity.Rsc";
    expect(isPublicDocPath(resolved(path)), path).toBe(false);
    expect(policyFor(path).cacheControl, path).toBe(PRIVATE_DOC_CACHE_CONTROL);
  });

  it("keeps public credential forms outside the middleware policy", () => {
    for (const path of ["/login", "/register", "/login/"]) {
      const pathname = new URL(`http://localhost:3000${path}`).pathname;
      expect(admits(pathname), path).toBe(true);
      expect(isPublicDocPath(pathname), path).toBe(true);
      expect(policyFor(path).cacheControl, path).toBeNull();
      expect(policyFor(path).robots, path).toBeNull();
    }
  });

  it("keeps API, framework and ordinary static-asset paths outside the document fence", () => {
    for (const path of PUBLIC_AND_ASSET_SURFACES) {
      const pathname = new URL(`http://localhost:3000${path}`).pathname;
      expect(admits(pathname), path).toBe(false);
    }
  });

  it("does not replace public credential forms with the private document policy", () => {
    for (const path of ["/login", "/register"]) {
      const policy = policyFor(path);
      expect(policy.cacheControl, path).not.toBe(PRIVATE_DOC_CACHE_CONTROL);
      expect(policy.robots, path).not.toBe(PRIVATE_DOC_ROBOTS);
    }
  });
});
