import { beforeEach, describe, expect, it, vi } from "vitest";

function json(body: unknown, status = 200) {
  return new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } });
}

beforeEach(() => {
  vi.resetModules();
  vi.unstubAllGlobals();
});

describe("missing-insert review request transport", () => {
  it.each(["Approved", "Rejected"] as const)("sends the caller's explicit %s decision with CSRF protection", async (decision) => {
    const fetchMock = vi.fn(async (_input: string, init?: RequestInit) => {
      if ((init?.method ?? "GET") === "GET") return json({ token: "review-csrf" });
      return json({ id: "decision-1", status: decision });
    });
    vi.stubGlobal("fetch", fetchMock);
    const { api } = await import("./api");

    await expect(api.reviewMovieMissingInsertDecision("decision-1", {
      decision, takeId: "take-1", selectId: "select-1", comment: "Explicit review decision",
    })).resolves.toMatchObject({ id: "decision-1", status: decision });

    const post = fetchMock.mock.calls.find((call) => (call[1] as RequestInit | undefined)?.method === "POST") as unknown as [string, RequestInit];
    expect(post[0]).toContain("/api/movie-studio/insert-planner/decisions/decision-1/review");
    expect(JSON.parse(String(post[1].body))).toEqual({ decision, takeId: "take-1", selectId: "select-1", comment: "Explicit review decision" });
    expect(new Headers(post[1].headers).get("X-CSRF-TOKEN")).toBe("review-csrf");
  });
});
