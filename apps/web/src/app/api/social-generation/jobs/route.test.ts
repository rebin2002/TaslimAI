import { afterEach, expect, it, vi } from "vitest";
import { POST } from "./route";

afterEach(() => vi.unstubAllGlobals());

it.each([undefined, " "])("refuses a browser submission with no issuing account before reading or forwarding the draft", async (user) => {
  const upstream = vi.fn();
  vi.stubGlobal("fetch", upstream);
  const headers = new Headers();
  if (user !== undefined) headers.set("X-Taslim-Expected-User", user);
  const request = new Request("https://web.example/api/social-generation/jobs", {
    method: "POST", headers, body: "synthetic draft",
  });

  const response = await POST(request);

  expect(response.status).toBe(409);
  expect((await response.json()).error.code).toBe("SOCIAL_CLIENT_REFRESH_REQUIRED");
  expect(response.headers.get("cache-control")).toBe("no-store");
  expect(request.bodyUsed).toBe(false);
  expect(upstream).not.toHaveBeenCalled();
});

it("forwards the original account and passes through the API's account-change refusal", async () => {
  const issuingUser = "b767856a-a41e-495d-af34-c2792f481979";
  const body = JSON.stringify({ prompt: "synthetic draft" });
  const upstream = vi.fn(async (url: string, init: RequestInit) => {
    expect(new URL(url).pathname).toBe("/api/social-generation/jobs");
    expect(init.method).toBe("POST");
    const headers = new Headers(init.headers);
    expect(headers.get("X-Taslim-Expected-User")).toBe(issuingUser);
    expect(headers.get("Idempotency-Key")).toBe("draft-submission");
    expect(new TextDecoder().decode(init.body as ArrayBuffer)).toBe(body);
    return Response.json({ error: { code: "AUTHENTICATED_USER_CHANGED" } }, { status: 409 });
  });
  vi.stubGlobal("fetch", upstream);
  const response = await POST(new Request("https://web.example/api/social-generation/jobs", {
    method: "POST", headers: { "X-Taslim-Expected-User": issuingUser, "Idempotency-Key": "draft-submission" }, body,
  }));

  expect(response.status).toBe(409);
  expect((await response.json()).error.code).toBe("AUTHENTICATED_USER_CHANGED");
  expect(upstream).toHaveBeenCalledTimes(1);
});
