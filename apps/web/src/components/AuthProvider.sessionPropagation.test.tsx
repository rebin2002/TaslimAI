// @vitest-environment jsdom
/**
 * Synthetic auth lifecycle regression coverage. The two React roots represent
 * two tabs sharing a mocked server cookie/session. No network or provider call
 * is made; the private marker and read controllers exist only in this fixture.
 */
import { act, useEffect, useState } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { AuthResponse } from "@/lib/api";

const harness = vi.hoisted(() => {
  class TestApiError extends Error {
    constructor(public status: number, public code?: string) { super("synthetic auth failure"); }
  }
  return {
    TestApiError,
    serverUserId: "account-a" as string | null,
    me: vi.fn(),
    login: vi.fn(),
    logout: vi.fn(),
    register: vi.fn(),
    updateProfile: vi.fn(),
    completeOnboarding: vi.fn(),
  };
});
const localeHarness = vi.hoisted(() => ({
  t: (key: string) => key,
  getLocaleSource: () => "default" as const,
  languagePackId: "en",
  setLanguagePack: vi.fn(),
}));
const routerHarness = vi.hoisted(() => ({ push: vi.fn(), replace: vi.fn(), pathname: "/projects" }));

vi.mock("@/lib/api", () => ({
  ApiError: harness.TestApiError,
  api: {
    me: () => harness.me(),
    login: (input: unknown) => harness.login(input),
    register: (input: unknown) => harness.register(input),
    logout: () => harness.logout(),
    updateProfile: (input: unknown) => harness.updateProfile(input),
    completeOnboarding: (input: unknown) => harness.completeOnboarding(input),
  },
}));
vi.mock("@/components/LocaleProvider", () => ({ useLocale: () => localeHarness }));
vi.mock("next/navigation", () => ({ useRouter: () => routerHarness, usePathname: () => routerHarness.pathname }));

import { AuthProvider, useAuth } from "./AuthProvider";
import { ProtectedPage } from "./ProtectedPage";
import { assertPrivateReadAllowed, trackSessionRead } from "@/lib/sessionReadLifecycle";

type SessionListener = (event: MessageEvent) => void;
const channelPeers = new Map<string, Set<SyntheticBroadcastChannel>>();
class SyntheticBroadcastChannel {
  private listeners = new Set<SessionListener>();
  constructor(private readonly name: string) {
    const peers = channelPeers.get(name) ?? new Set<SyntheticBroadcastChannel>();
    peers.add(this);
    channelPeers.set(name, peers);
  }
  addEventListener(type: string, listener: EventListenerOrEventListenerObject) {
    if (type === "message" && typeof listener === "function") this.listeners.add(listener as SessionListener);
  }
  removeEventListener(type: string, listener: EventListenerOrEventListenerObject) {
    if (type === "message" && typeof listener === "function") this.listeners.delete(listener as SessionListener);
  }
  postMessage(data: unknown) {
    for (const peer of channelPeers.get(this.name) ?? []) {
      if (peer !== this) queueMicrotask(() => peer.dispatch(data));
    }
  }
  close() {
    channelPeers.get(this.name)?.delete(this);
  }
  private dispatch(data: unknown) {
    const event = new MessageEvent("message", { data });
    for (const listener of this.listeners) listener(event);
  }
}

function authResponse(userId: string): AuthResponse {
  return {
    user: {
      id: userId,
      email: `${userId}@example.test`,
      displayName: "Synthetic Account",
      preferredLanguage: "en",
      personalWorkspaceId: `workspace-${userId}`,
      createdAt: "2026-11-01T00:00:00Z",
      defaultGenerationLanguage: "en",
      timeZone: "UTC",
      outputPreference: "balanced",
      includeSourceLinks: true,
      onboardingCompletedAt: "2026-11-01T00:00:00Z",
      onboardingIntent: "chat",
      isAdmin: false,
    },
    personalWorkspace: { id: `workspace-${userId}`, name: "Personal", slug: "personal", type: "Personal", role: "Owner" },
  };
}

function deferred<T>() {
  let resolve!: (value: T) => void;
  const promise = new Promise<T>((done) => { resolve = done; });
  return { promise, resolve };
}

const probes = new Map<string, ReturnType<typeof useAuth>>();
const readControllers: Array<{ userId: string | null; controller: AbortController }> = [];
function DraftEditor() {
  const [draft, setDraft] = useState("");
  return <textarea aria-label="Draft" value={draft} onInput={(event) => setDraft(event.currentTarget.value)} />;
}

function PrivateProbe({ tab }: Readonly<{ tab: string }>) {
  const auth = useAuth();
  const { user } = auth;
  const [privateMarker] = useState(() => user ? `PRIVATE_${user.id}` : "SIGNED_OUT");
  useEffect(() => {
    const controller = new AbortController();
    readControllers.push({ userId: user?.id ?? null, controller });
    return () => controller.abort();
  }, [user?.id]);
  probes.set(tab, auth);
  return <>
    <div data-testid={tab}>{user ? privateMarker : "SIGNED_OUT"}</div>
    <ProtectedPage><DraftEditor /></ProtectedPage>
  </>;
}

const roots: Root[] = [];
const containers = new Map<string, HTMLDivElement>();
async function flushMicrotasks() {
  for (let tick = 0; tick < 8; tick += 1) await Promise.resolve();
}
async function mountTab(tab: string) {
  const container = document.createElement("div");
  document.body.append(container);
  containers.set(tab, container);
  const root = createRoot(container);
  roots.push(root);
  await act(async () => {
    root.render(<AuthProvider><PrivateProbe tab={tab} /></AuthProvider>);
    await flushMicrotasks();
  });
  return root;
}
function tabText(tab: string) {
  return containers.get(tab)?.querySelector("[data-testid]")?.textContent ?? "";
}

function privateContentBoundary(tab: string) {
  return containers.get(tab)?.querySelector<HTMLElement>("[data-auth-private-content]") ?? null;
}

function draftEditor(tab: string) {
  return containers.get(tab)?.querySelector("textarea");
}

function typeDraft(tab: string, text: string) {
  const editor = draftEditor(tab)!;
  act(() => {
    editor.value = text;
    editor.dispatchEvent(new Event("input", { bubbles: true }));
  });
}

beforeEach(() => {
  harness.serverUserId = "account-a";
  harness.me.mockReset().mockImplementation(async () => {
    if (!harness.serverUserId) throw new harness.TestApiError(401, "UNAUTHORIZED");
    return authResponse(harness.serverUserId);
  });
  harness.login.mockReset().mockImplementation(async () => {
    harness.serverUserId = "account-b";
    return authResponse("account-b");
  });
  harness.logout.mockReset().mockImplementation(async () => {
    harness.serverUserId = null;
    return { success: true };
  });
  harness.register.mockReset();
  harness.updateProfile.mockReset();
  harness.completeOnboarding.mockReset();
  localeHarness.setLanguagePack.mockReset();
  routerHarness.push.mockReset();
  routerHarness.replace.mockReset();
  routerHarness.pathname = "/projects";
  roots.length = 0;
  containers.clear();
  probes.clear();
  readControllers.length = 0;
  channelPeers.clear();
  vi.stubGlobal("BroadcastChannel", SyntheticBroadcastChannel);
  Object.defineProperty(document, "visibilityState", { configurable: true, value: "visible" });
  vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
});

afterEach(() => {
  act(() => roots.forEach((root) => root.unmount()));
  for (const container of containers.values()) container.remove();
  channelPeers.clear();
  vi.unstubAllGlobals();
});

describe("AuthProvider session propagation", () => {
  it("keeps private children neutral across client navigation until the session is revalidated", async () => {
    const validSessionProbe = deferred<AuthResponse>();
    const root = await mountTab("tab-a");
    expect(tabText("tab-a")).toBe("PRIVATE_account-a");
    harness.me.mockReset().mockReturnValue(validSessionProbe.promise);
    routerHarness.pathname = "/chat/previous-conversation";

    await act(async () => {
      root.render(<AuthProvider><PrivateProbe tab="tab-a" /></AuthProvider>);
      await flushMicrotasks();
    });

    expect(tabText("tab-a")).toBe("SIGNED_OUT");
    expect(privateContentBoundary("tab-a")?.hidden).toBe(true);
    expect(privateContentBoundary("tab-a")?.hasAttribute("inert")).toBe(true);
    expect(readControllers.find((read) => read.userId === "account-a")?.controller.signal.aborted).toBe(true);

    await act(async () => {
      validSessionProbe.resolve(authResponse("account-a"));
      await flushMicrotasks();
    });

    expect(tabText("tab-a")).toBe("PRIVATE_account-a");
  });

  it("keeps the initial private tree hidden until its first session probe resolves", async () => {
    const initialSession = deferred<AuthResponse>();
    harness.me.mockReset().mockReturnValue(initialSession.promise);
    await mountTab("tab-initial");

    expect(privateContentBoundary("tab-initial")?.hidden).toBe(true);
    expect(tabText("tab-initial")).toBe("SIGNED_OUT");

    await act(async () => {
      initialSession.resolve(authResponse("account-a"));
      await flushMicrotasks();
    });

    expect(privateContentBoundary("tab-initial")?.hidden).toBe(false);
    expect(tabText("tab-initial")).toBe("PRIVATE_account-a");
  });

  it("preserves an unsaved protected editor across a tab switch after confirming the same account", async () => {
    const validSessionProbe = deferred<AuthResponse>();
    await mountTab("tab-a");
    const originalSession = probes.get("tab-a")!;
    typeDraft("tab-a", "Unsaved literature review");
    const pendingRead = trackSessionRead();
    harness.me.mockReset().mockReturnValue(validSessionProbe.promise);

    await act(async () => {
      Object.defineProperty(document, "visibilityState", { configurable: true, value: "hidden" });
      document.dispatchEvent(new Event("visibilitychange"));
      expect(harness.me).not.toHaveBeenCalled();
      Object.defineProperty(document, "visibilityState", { configurable: true, value: "visible" });
      document.dispatchEvent(new Event("visibilitychange"));
      window.dispatchEvent(new Event("focus"));
      await flushMicrotasks();
    });

    expect(harness.me).toHaveBeenCalledTimes(1);
    expect(privateContentBoundary("tab-a")?.hidden).toBe(true);
    expect(privateContentBoundary("tab-a")?.hasAttribute("inert")).toBe(true);
    expect(pendingRead.signal.aborted).toBe(true);
    expect(() => assertPrivateReadAllowed("/api/projects")).toThrow();
    pendingRead.release();

    await act(async () => {
      validSessionProbe.resolve(authResponse("account-a"));
      await flushMicrotasks();
    });

    expect(tabText("tab-a")).toBe("PRIVATE_account-a");
    expect(draftEditor("tab-a")?.value).toBe("Unsaved literature review");
    expect(probes.get("tab-a")?.user).toBe(originalSession.user);
    expect(probes.get("tab-a")?.workspace).toBe(originalSession.workspace);
    expect(privateContentBoundary("tab-a")?.hidden).toBe(false);
    expect(() => assertPrivateReadAllowed("/api/projects")).not.toThrow();
  });

  it("discards an unsaved editor when returning to a tab under a different account", async () => {
    await mountTab("tab-a");
    typeDraft("tab-a", "Private account A draft");
    harness.serverUserId = "account-b";

    await act(async () => {
      window.dispatchEvent(new Event("pageshow"));
      await flushMicrotasks();
    });

    expect(tabText("tab-a")).toBe("PRIVATE_account-b");
    expect(draftEditor("tab-a")?.value).toBe("");
  });

  it.each(["account switch", "same-page navigation"] as const)(
    "does not restore the previous viewport or editor after %s during a pending check",
    async (change) => {
      await mountTab("tab-a");
      const editor = draftEditor("tab-a")!;
      const pending = deferred<AuthResponse>();
      harness.me.mockReturnValueOnce(pending.promise);
      const scrollTo = vi.fn();
      vi.stubGlobal("scrollTo", scrollTo);
      vi.stubGlobal("scrollY", 720);
      editor.focus();
      await act(async () => { window.dispatchEvent(new Event("focus")); });
      expect(privateContentBoundary("tab-a")?.hidden).toBe(true);

      // jsdom has no layout. The spacer retains the old scroll offset, but an
      // anchor navigation can move the viewport while the page is hidden.
      editor.blur();
      const originalUrl = window.location.href;
      try {
        if (change === "same-page navigation") {
          vi.stubGlobal("scrollY", 0);
          window.history.replaceState(null, "", "#another-section");
        }
        await act(async () => {
          pending.resolve(authResponse(change === "account switch" ? "account-b" : "account-a"));
        });
        expect(privateContentBoundary("tab-a")?.hidden).toBe(false);
        expect(document.activeElement).not.toBe(editor);
        expect(scrollTo).not.toHaveBeenCalledWith(expect.objectContaining({ top: 720 }));
        if (change === "account switch") expect(scrollTo).toHaveBeenCalledWith(expect.objectContaining({ top: 0 }));
      } finally {
        window.history.replaceState(null, "", originalUrl);
      }
    },
  );

  it("discards the previous workspace's draft when the same account returns under another workspace", async () => {
    await mountTab("tab-a");
    typeDraft("tab-a", "Private workspace draft");
    const session = authResponse("account-a");
    session.user.personalWorkspaceId = "replacement-workspace";
    session.personalWorkspace.id = "replacement-workspace";
    harness.me.mockResolvedValueOnce(session);

    await act(async () => {
      window.dispatchEvent(new Event("focus"));
      await flushMicrotasks();
    });

    expect(probes.get("tab-a")?.workspace?.id).toBe("replacement-workspace");
    expect(draftEditor("tab-a")?.value).toBe("");
  });

  it("applies updated profile and role data without discarding a draft in the same workspace", async () => {
    await mountTab("tab-a");
    typeDraft("tab-a", "Draft before profile update");
    const session = authResponse("account-a");
    session.user.displayName = "Updated name";
    session.personalWorkspace.role = "Member";
    harness.me.mockResolvedValueOnce(session);

    await act(async () => {
      window.dispatchEvent(new Event("focus"));
      await flushMicrotasks();
    });

    expect(probes.get("tab-a")?.user?.displayName).toBe("Updated name");
    expect(probes.get("tab-a")?.workspace?.role).toBe("Member");
    expect(draftEditor("tab-a")?.value).toBe("Draft before profile update");
  });

  it("clears both open private views when one tab observes a revoked server session", async () => {
    await mountTab("tab-a");
    await mountTab("tab-b");
    harness.serverUserId = null;
    harness.me.mockReset().mockImplementation(async () => { throw new harness.TestApiError(401, "UNAUTHORIZED"); });

    await act(async () => {
      await probes.get("tab-a")!.refresh();
      await flushMicrotasks();
    });

    expect(tabText("tab-a")).toBe("SIGNED_OUT");
    expect(tabText("tab-b")).toBe("SIGNED_OUT");
    expect(readControllers.filter((read) => read.userId === "account-a").every((read) => read.controller.signal.aborted)).toBe(true);
  });

  it("removes Account A's retained component state in both tabs on logout, then mounts only Account B state", async () => {
    await mountTab("tab-a");
    await mountTab("tab-b");
    expect(tabText("tab-a")).toBe("PRIVATE_account-a");
    expect(tabText("tab-b")).toBe("PRIVATE_account-a");
    typeDraft("tab-b", "Private account A draft");

    await act(async () => {
      await probes.get("tab-a")!.signOut();
      await flushMicrotasks();
    });
    expect(tabText("tab-a")).toBe("SIGNED_OUT");
    expect(tabText("tab-b")).toBe("SIGNED_OUT");
    expect(draftEditor("tab-b")).toBeNull();
    expect(readControllers.filter((read) => read.userId === "account-a").every((read) => read.controller.signal.aborted)).toBe(true);

    await act(async () => {
      await probes.get("tab-a")!.signIn({ email: "account-b@example.test", password: "synthetic-only" });
      await flushMicrotasks();
    });
    expect(tabText("tab-a")).toBe("PRIVATE_account-b");
    expect(tabText("tab-b")).toBe("PRIVATE_account-b");
    expect(tabText("tab-b")).not.toContain("account-a");
    expect(draftEditor("tab-b")?.value).toBe("");
  });

  it("accepts the legacy storage fallback from an older tab without BroadcastChannel", async () => {
    vi.stubGlobal("BroadcastChannel", undefined);
    await mountTab("new-tab");
    expect(tabText("new-tab")).toBe("PRIVATE_account-a");

    const accountBSession = deferred<AuthResponse>();
    harness.serverUserId = "account-b";
    harness.me.mockClear().mockReturnValueOnce(accountBSession.promise);
    const legacySignal = "1700000000000:0.125";

    await act(async () => {
      window.dispatchEvent(new StorageEvent("storage", {
        key: "taslim.auth.session-change",
        oldValue: null,
        newValue: legacySignal,
      }));
      await flushMicrotasks();
    });

    expect(harness.me).toHaveBeenCalledTimes(1);
    expect(tabText("new-tab")).toBe("SIGNED_OUT");
    expect(privateContentBoundary("new-tab")?.hidden).toBe(true);
    expect(readControllers.find((read) => read.userId === "account-a")?.controller.signal.aborted).toBe(true);

    await act(async () => {
      accountBSession.resolve(authResponse("account-b"));
      await flushMicrotasks();
    });

    expect(tabText("new-tab")).toBe("PRIVATE_account-b");
    expect(tabText("new-tab")).not.toContain("account-a");
  });

  it("publishes the legacy opaque storage payload so an older tab observes logout without BroadcastChannel", async () => {
    vi.stubGlobal("BroadcastChannel", undefined);
    const oldTabSignals: string[] = [];
    let oldTabSession: string | null = "account-a";
    const oldTabStorageListener = (event: StorageEvent) => {
      // This is the #717 reader contract: the legacy key is the signal; its value is opaque.
      if (event.key !== "taslim.auth.session-change") return;
      oldTabSignals.push(event.newValue ?? "");
      oldTabSession = harness.serverUserId;
    };
    const localStorageDescriptor = Object.getOwnPropertyDescriptor(window, "localStorage");
    const writes: Array<{ key: string; value: string }> = [];
    const storedValues = new Map<string, string>();
    const syntheticStorage = {
      getItem: (key: string) => storedValues.get(key) ?? null,
      setItem: (key: string, value: string) => {
        const serialized = String(value);
        storedValues.set(key, serialized);
        writes.push({ key, value: serialized });
        oldTabStorageListener({ key, newValue: serialized } as StorageEvent);
      },
      removeItem: (key: string) => { storedValues.delete(key); },
      clear: () => storedValues.clear(),
      key: (index: number) => [...storedValues.keys()][index] ?? null,
      get length() { return storedValues.size; },
    } as unknown as Storage;
    Object.defineProperty(window, "localStorage", { configurable: true, value: syntheticStorage });

    try {
      await mountTab("new-tab");
      await act(async () => {
        await probes.get("new-tab")!.signOut();
        await flushMicrotasks();
      });

      const wireWrites = writes.filter(({ key }) => key === "taslim:auth-session-change" || key === "taslim.auth.session-change");
      expect(wireWrites.map(({ key }) => key)).toEqual(["taslim:auth-session-change", "taslim.auth.session-change"]);
      expect(wireWrites[0]?.value).toMatch(/^[0-9]+:[0-9.]+$/);
      expect(wireWrites[1]?.value).toBe(wireWrites[0]?.value);
      expect(oldTabSignals).toEqual([wireWrites[0]?.value]);
      expect(oldTabSession).toBeNull();
      expect(tabText("new-tab")).toBe("SIGNED_OUT");
    } finally {
      if (localStorageDescriptor) Object.defineProperty(window, "localStorage", localStorageDescriptor);
      else Reflect.deleteProperty(window, "localStorage");
    }
  });

  it("fences an older session response that settles after a cross-tab identity signal", async () => {
    const staleAccountARead = deferred<AuthResponse>();
    harness.me.mockReset()
      .mockReturnValueOnce(staleAccountARead.promise)
      .mockResolvedValueOnce(authResponse("account-b"));
    await mountTab("tab-a");
    expect(harness.me).toHaveBeenCalledTimes(1);

    const publisher = new SyntheticBroadcastChannel("taslim-auth-session");
    await act(async () => {
      publisher.postMessage({ type: "session-changed" });
      await flushMicrotasks();
    });
    expect(harness.me).toHaveBeenCalledTimes(2);
    expect(tabText("tab-a")).toBe("PRIVATE_account-b");

    await act(async () => {
      staleAccountARead.resolve(authResponse("account-a"));
      await flushMicrotasks();
    });
    expect(tabText("tab-a")).toBe("PRIVATE_account-b");
    publisher.close();
  });

  it("checks peer tabs when a successful server-side session rotation preserves the initiating user", async () => {
    await mountTab("tab-a");
    await mountTab("tab-b");
    harness.me.mockClear();
    await act(async () => {
      window.dispatchEvent(new Event("taslim:auth-session-rotated"));
      await flushMicrotasks();
    });
    expect(harness.me.mock.calls.length).toBeGreaterThanOrEqual(2);
    expect(tabText("tab-a")).toBe("PRIVATE_account-a");
    expect(tabText("tab-b")).toBe("PRIVATE_account-a");
  });

  it("preserves a hidden draft and the latest scroll position through a failed check and retry", async () => {
    await mountTab("tab-a");
    typeDraft("tab-a", "Unsaved during connection loss");
    const check = deferred<void>();
    const scrollTo = vi.fn();
    vi.stubGlobal("scrollTo", scrollTo);
    vi.stubGlobal("scrollY", 720);
    harness.me.mockImplementationOnce(async () => {
      await check.promise;
      throw new harness.TestApiError(503, "NETWORK_ERROR");
    });

    await act(async () => {
      window.dispatchEvent(new Event("focus"));
      await flushMicrotasks();
    });

    expect(privateContentBoundary("tab-a")?.hidden).toBe(true);
    expect(privateContentBoundary("tab-a")?.hasAttribute("inert")).toBe(true);
    expect(() => assertPrivateReadAllowed("/api/projects")).toThrow();

    // The reader scrolls while the check is pending. Displaying the shorter
    // retry screen then resets the browser viewport to the top.
    vi.stubGlobal("scrollY", 490);
    await act(async () => { check.resolve(); await flushMicrotasks(); });
    vi.stubGlobal("scrollY", 0);
    await act(async () => {
      const retry = containers.get("tab-a")?.querySelector<HTMLButtonElement>("button");
      expect(retry?.textContent).toBe("chat.retry");
      retry!.click();
      await flushMicrotasks();
    });

    expect(tabText("tab-a")).toBe("PRIVATE_account-a");
    expect(draftEditor("tab-a")?.value).toBe("Unsaved during connection loss");
    expect(privateContentBoundary("tab-a")?.hidden).toBe(false);
    expect(scrollTo).toHaveBeenCalledWith(expect.objectContaining({ top: 490 }));
  });

  it("clears the private view when a successful session response is unreadable", async () => {
    await mountTab("tab-a");
    harness.me.mockRejectedValueOnce(new harness.TestApiError(502, "INVALID_RESPONSE"));

    await act(async () => {
      window.dispatchEvent(new Event("focus"));
      await flushMicrotasks();
    });

    expect(tabText("tab-a")).toBe("SIGNED_OUT");
  });

  it.each([
    ["missing account", { personalWorkspace: authResponse("account-a").personalWorkspace }],
    ["missing workspace", { user: authResponse("account-a").user }],
    ["blank account ID", { ...authResponse("account-a"), user: { ...authResponse("account-a").user, id: "  " } }],
    ["mismatched workspace", { user: authResponse("account-a").user, personalWorkspace: authResponse("account-b").personalWorkspace }],
  ])("closes a previously valid editor after a foreground probe returns a %s", async (_case, response) => {
    await mountTab("tab-a");
    typeDraft("tab-a", "Private draft");
    harness.me.mockResolvedValueOnce(response);

    await act(async () => {
      window.dispatchEvent(new Event("focus"));
      await flushMicrotasks();
    });

    expect(tabText("tab-a")).toBe("SIGNED_OUT");
    expect(draftEditor("tab-a")).toBeNull();
    expect(() => assertPrivateReadAllowed("/api/projects")).toThrow();
  });
});
