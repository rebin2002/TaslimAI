// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from "vitest";
import { api } from "@/lib/api";
import { abortSessionReads, AUTH_SESSION_INVALIDATED_EVENT, pausePrivateReads, resumePrivateReads, trackSessionRead } from "./sessionReadLifecycle";

function deferred<T>() {
  let resolve!: (value: T) => void;
  const promise = new Promise<T>((done) => { resolve = done; });
  return { promise, resolve };
}

afterEach(() => {
  resumePrivateReads();
  abortSessionReads();
  vi.unstubAllGlobals();
});

describe("authenticated read lifecycle", () => {
  it("suppresses new private reads until reauthentication and leaves the session probe available", async () => {
    const fetchMock = vi.fn(async () => new Response("{}", { headers: { "content-type": "application/json" } }));
    vi.stubGlobal("fetch", fetchMock);
    pausePrivateReads();
    await expect(api.listProjects("previous-user", "Active")).rejects.toMatchObject({ name: "AbortError" });
    expect(fetchMock).not.toHaveBeenCalled();
    await api.me();
    resumePrivateReads();
    await api.listProjects("current-user", "Active");
    expect(fetchMock).toHaveBeenCalledTimes(2);
  });

  it("combines the caller's abort signal with the auth-session boundary", () => {
    const caller = new AbortController();
    const tracked = trackSessionRead(caller.signal);

    caller.abort();

    expect(tracked.signal.aborted).toBe(true);
    tracked.release();
  });

  it("aborts an API response body that is still being read when identity changes", async () => {
    const bodyStarted = deferred<void>();
    let requestSignal: AbortSignal | undefined;
    const fetchMock = vi.fn(async (_input: RequestInfo | URL, init?: RequestInit) => {
      requestSignal = init?.signal ?? undefined;
      return {
        ok: true,
        status: 200,
        headers: new Headers(),
        json: () => new Promise((_, reject) => {
          bodyStarted.resolve();
          requestSignal?.addEventListener("abort", () => reject(new DOMException("Aborted", "AbortError")), { once: true });
        }),
      } as Response;
    });
    vi.stubGlobal("fetch", fetchMock);

    const pending = api.listConversations("workspace-account-a");
    await bodyStarted.promise;
    expect(requestSignal?.aborted).toBe(false);

    abortSessionReads();

    expect(requestSignal?.aborted).toBe(true);
    await expect(pending).rejects.toMatchObject({ name: "AbortError" });
  });

  it("does not resolve an unreadable successful API body as a safe null value", async () => {
    vi.stubGlobal("fetch", vi.fn(async () => ({
      ok: true,
      status: 200,
      headers: new Headers(),
      json: async () => { throw new Error("synthetic body read failure"); },
    } as unknown as Response)));

    await expect(api.listProjects("workspace-account-a", "Active")).rejects.toMatchObject({
      status: 502,
      code: "INVALID_RESPONSE",
    });
  });

  it("signals session invalidation when a protected read returns 401", async () => {
    const dispatchEvent = vi.fn();
    vi.stubGlobal("window", { dispatchEvent });
    vi.stubGlobal("fetch", vi.fn(async () => ({
      ok: false,
      status: 401,
      headers: new Headers(),
      json: async () => ({ error: { code: "UNAUTHORIZED", message: "Authentication required." } }),
    } as unknown as Response)));

    await expect(api.listProjects("workspace-account-a", "Active")).rejects.toMatchObject({ status: 401 });
    expect(dispatchEvent).toHaveBeenCalledWith(expect.objectContaining({ type: AUTH_SESSION_INVALIDATED_EVENT }));
  });
});
