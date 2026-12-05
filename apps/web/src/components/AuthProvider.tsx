"use client";

import { Fragment, createContext, useCallback, useContext, useEffect, useLayoutEffect, useMemo, useRef, useState } from "react";
import { usePathname, useRouter } from "next/navigation";
import { api, type AuthResponse, type LoginInput, type OnboardingInput, type ProfileInput, type RegisterInput, type User } from "@/lib/api";
import { purgeSocialDraftsOnAccountBoundary } from "@/lib/socialStudioState";
import { useLocale } from "@/components/LocaleProvider";
import { accountLocaleStorageKey, anonymousLocaleStorageKey, readStoredLocale, writeStoredLocale } from "@/lib/localePersistence";
import { accountLanguagePackStorageKey, anonymousLanguagePackStorageKey, readStoredLanguagePack, writeStoredLanguagePack } from "@/lib/languagePackPersistence";
import { defaultLanguagePackRegistry, legacyLocaleForLanguagePack } from "@/lib/languagePackRegistry";
import { abortSessionReads, AUTH_SESSION_INVALIDATED_EVENT, AUTH_SESSION_ROTATED_EVENT, pausePrivateReads, resumePrivateReads } from "@/lib/sessionReadLifecycle";

type AuthContextValue = {
  user: User | null;
  workspace: AuthResponse["personalWorkspace"] | null;
  loading: boolean;
  revalidatingSession: boolean;
  sessionInvalidatedPathname: string | null;
  signIn: (input: LoginInput, redirectTo?: string) => Promise<void>;
  register: (input: RegisterInput) => Promise<void>;
  signOut: () => Promise<void>;
  updateProfile: (input: ProfileInput) => Promise<void>;
  completeOnboarding: (input: OnboardingInput) => Promise<void>;
  refresh: () => Promise<void>;
};

const AuthContext = createContext<AuthContextValue | null>(null);
const AUTH_SESSION_CHANNEL_NAME = "taslim-auth-session";
const AUTH_SESSION_STORAGE_KEY = "taslim:auth-session-change";
const LEGACY_AUTH_SESSION_STORAGE_KEY = "taslim.auth.session-change";
export const AUTH_SESSION_REVALIDATION_INTERVAL_MS = 15_000;

function isTemporarySessionFailure(error: unknown): boolean {
  if (typeof error !== "object" || error === null) return false;
  return ("code" in error && error.code === "NETWORK_ERROR")
    || ("status" in error && (error.status === 503 || error.status === 504));
}

// Session DTOs contain scalar JSON fields. Keep unchanged objects stable so
// consumers do not reinitialize their forms after a routine /me response.
function reuseUnchangedRecord<T extends Record<string, unknown>>(previous: T, next: T): T {
  const keys = Object.keys(next);
  return keys.length === Object.keys(previous).length && keys.every(key => previous[key] === next[key])
    ? previous : next;
}

// #992 compatibility: the pack key represents every installed language, while
// the legacy account key must still record explicit EN/AR/Sorani choices.
function saveExplicitAccountLanguagePack(storage: Storage, userId: string, packId: string) {
  writeStoredLanguagePack(storage, accountLanguagePackStorageKey(userId), packId);
  const legacy = legacyLocaleForLanguagePack(packId);
  if (legacy === packId) {
    writeStoredLocale(storage, accountLocaleStorageKey(userId), legacy);
  } else {
    storage.removeItem(accountLocaleStorageKey(userId));
  }
}

export function AuthProvider({ children }: Readonly<{ children: React.ReactNode }>) {
  const [session, setSession] = useState<AuthResponse | null>(null);
  const [loading, setLoading] = useState(true);
  const [sessionInvalidatedPathname, setSessionInvalidatedPathname] = useState<string | null>(null);
  const [sessionIdentityForView, setSessionIdentityForView] = useState<string | null>(null);
  const [privateViewRevalidationPending, setPrivateViewRevalidationPending] = useState(false);
  const [sessionCheckUnavailable, setSessionCheckUnavailable] = useState(false);
  const [maskedPageSize, setMaskedPageSize] = useState<{ width?: number; height: number }>();
  const { getLocaleSource, languagePackId, setLanguagePack, t } = useLocale();
  const router = useRouter();
  const pathname = usePathname();
  const [validatedPathname, setValidatedPathname] = useState(pathname);
  const sessionLanguagePackInitialized = useRef<string | null>(null);
  const authRequestGeneration = useRef(0);
  const authSessionIdentity = useRef<string | null>(null);
  const privateViewRevalidationRequired = useRef(false);
  const privateView = useRef<HTMLDivElement>(null);
  const returnPosition = useRef<{
    identity: string;
    href: string;
    focused: HTMLElement | null;
    retryScroll?: { left: number; top: number };
  } | null>(null);
  const lifecycleRefresh = useRef<Promise<void> | null>(null);
  // Expiry clears the visible session; retain only this identifier to clean the
  // departing account's drafts if a different account subsequently signs in.
  const lastDraftOwner = useRef<string | null>(null);
  const lastPeerSignal = useRef<string | null>(null);
  const authSessionChannel = useRef<BroadcastChannel | null>(null);

  const rememberViewPosition = useCallback(() => {
    const view = privateView.current;
    const identity = authSessionIdentity.current;
    if (!view || view.hidden || !identity || privateViewRevalidationRequired.current) return;
    const active = document.activeElement;
    const root = document.documentElement;
    setMaskedPageSize({
      width: root.scrollWidth > root.clientWidth ? root.scrollWidth : undefined,
      height: root.scrollHeight,
    });
    returnPosition.current = {
      identity,
      href: window.location.href,
      focused: active instanceof window.HTMLElement && view.contains(active) ? active : null,
    };
  }, []);

  const discardViewPosition = useCallback(() => {
    const position = returnPosition.current;
    returnPosition.current = null;
    if (position && position.href === window.location.href && privateView.current?.hidden && (window.scrollX || window.scrollY)) {
      window.scrollTo({ left: 0, top: 0, behavior: "instant" });
    }
  }, []);

  const commitSession = useCallback((response: AuthResponse | null) => {
    setSessionCheckUnavailable(false);
    const workspaceId = response?.personalWorkspace?.id;
    const next = typeof response?.user?.id === "string" && response.user.id.trim()
      && typeof workspaceId === "string" && workspaceId.trim() && response.user.personalWorkspaceId === workspaceId
      ? response : null;
    const userId = next?.user.id;
    const nextIdentity = next ? JSON.stringify([userId, workspaceId]) : null;
    if (userId) {
      if (lastDraftOwner.current && lastDraftOwner.current !== userId) purgeSocialDraftsOnAccountBoundary(lastDraftOwner.current);
      lastDraftOwner.current = userId;
    }
    if (authSessionIdentity.current !== nextIdentity) {
      discardViewPosition();
      abortSessionReads();
      authSessionIdentity.current = nextIdentity;
      setSessionIdentityForView(nextIdentity);
      sessionLanguagePackInitialized.current = null;
    }
    privateViewRevalidationRequired.current = false;
    setPrivateViewRevalidationPending(false);
    if (nextIdentity) resumePrivateReads();
    else pausePrivateReads();
    setSessionInvalidatedPathname(null);
    setSession(previous => {
      if (!previous || !next) return next;
      const user = reuseUnchangedRecord(previous.user, next.user);
      const personalWorkspace = reuseUnchangedRecord(previous.personalWorkspace, next.personalWorkspace);
      return user === previous.user && personalWorkspace === previous.personalWorkspace
        ? previous : { user, personalWorkspace };
    });
  }, [discardViewPosition]);

  const clearSession = useCallback(() => {
    discardViewPosition();
    setSessionCheckUnavailable(false);
    pausePrivateReads();
    authSessionIdentity.current = null;
    setSessionIdentityForView(null);
    privateViewRevalidationRequired.current = false;
    setPrivateViewRevalidationPending(false);
    sessionLanguagePackInitialized.current = null;
    setSessionInvalidatedPathname(null);
    setSession(null);
  }, [discardViewPosition]);

  const announceSessionChange = useCallback(() => {
    const id = `${Date.now()}:${Math.random()}`;
    try { authSessionChannel.current?.postMessage({ type: "session-changed", id }); } catch { /* Storage can still notify peers. */ }
    for (const key of [AUTH_SESSION_STORAGE_KEY, LEGACY_AUTH_SESSION_STORAGE_KEY]) {
      try { window.localStorage.setItem(key, id); } catch { /* Focus and visibility probes remain available. */ }
    }
  }, []);

  const refresh = useCallback(async (reason: "background" | "foreground" | "boundary" = "background") => {
    const request = ++authRequestGeneration.current;
    if (reason !== "background" && authSessionIdentity.current !== null) {
      // Hide the private tree and pause its reads before asking whether a stale
      // browser session is still accepted. Keep the last-known identity until
      // the response settles so a 401 can still be announced to peer tabs.
      if (reason === "foreground") rememberViewPosition();
      else returnPosition.current = null;
      privateViewRevalidationRequired.current = true;
      setPrivateViewRevalidationPending(true);
      pausePrivateReads();
      // On tab return the hidden editor keeps its confirmed scope and draft.
      // A navigation or explicit account-change signal starts with neutral UI.
      if (reason === "boundary") {
        setSession(null);
        setLoading(true);
      }
    }
    try {
      const next = await api.me();
      if (request !== authRequestGeneration.current) return;
      commitSession(next);
    } catch (error) {
      if (request !== authRequestGeneration.current) return;
      if (isTemporarySessionFailure(error) && authSessionIdentity.current !== null) {
        // An unavailable probe is not proof of continued authorization: keep
        // the private view hidden and its reads paused until a successful probe. The
        // existing visible-tab interval and lifecycle events provide retries.
        rememberViewPosition();
        const position = returnPosition.current;
        if (position && !position.retryScroll) {
          // The retry screen replaces the full-height page. Save the user's
          // latest position, including scrolling during the pending check.
          position.retryScroll = { left: window.scrollX, top: window.scrollY };
        }
        privateViewRevalidationRequired.current = true;
        setPrivateViewRevalidationPending(true);
        pausePrivateReads();
        setSessionCheckUnavailable(true);
        return;
      }
      const wasAuthenticated = authSessionIdentity.current !== null;
      clearSession();
      if (wasAuthenticated && error && typeof error === "object" && "status" in error && error.status === 401) {
        announceSessionChange();
      }
    } finally {
      if (request === authRequestGeneration.current && !privateViewRevalidationRequired.current) setLoading(false);
    }
  }, [announceSessionChange, clearSession, commitSession, rememberViewPosition]);

  const refreshForLifecycle = useCallback((force = false) => {
    if (typeof document === "undefined" || (!force && document.visibilityState !== "visible") || authSessionIdentity.current === null) {
      return Promise.resolve();
    }
    if (!force && lifecycleRefresh.current) return lifecycleRefresh.current;
    const pending = refresh(force ? "boundary" : "foreground").finally(() => {
      if (lifecycleRefresh.current === pending) lifecycleRefresh.current = null;
    });
    lifecycleRefresh.current = pending;
    return pending;
  }, [refresh]);

  const invalidateAndRefresh = useCallback(() => {
    // Supersede an older /me result before hiding and remounting private UI.
    void refresh("boundary");
  }, [refresh]);

  // The refresh synchronizes React state with the server session after mount.
  // eslint-disable-next-line react-hooks/set-state-in-effect
  useEffect(() => { void refresh(); }, [refresh]);
  useEffect(() => {
    if (typeof window === "undefined") return;
    const revalidateBeforeShowing = () => {
      void refreshForLifecycle();
    };
    const revalidateWhileVisible = () => {
      if (document.visibilityState === "visible" && authSessionIdentity.current !== null) {
        lifecycleRefresh.current = null;
        void refresh();
      }
    };
    const onPeerSignal = (id?: string) => {
      if (id && lastPeerSignal.current === id) return;
      if (id) lastPeerSignal.current = id;
      invalidateAndRefresh();
    };
    const onSessionMessage = (event: MessageEvent<unknown>) => {
      if (typeof event.data === "object" && event.data !== null
        && (event.data as { type?: unknown }).type === "session-changed") {
        const id = (event.data as { id?: unknown }).id;
        onPeerSignal(typeof id === "string" ? id : undefined);
      }
    };
    const onStorageChange = (event: StorageEvent) => {
      if (event.key === AUTH_SESSION_STORAGE_KEY || event.key === LEGACY_AUTH_SESSION_STORAGE_KEY) onPeerSignal(event.newValue ?? undefined);
    };
    const onSessionInvalidated = () => {
      authRequestGeneration.current += 1;
      clearSession();
      setSessionInvalidatedPathname(pathname);
      setLoading(false);
      announceSessionChange();
    };
    const onSessionRotated = () => {
      // The successful revoke response kept this browser signed in. Other tabs
      // re-check the shared cookie before allowing new private reads.
      announceSessionChange();
      void refresh();
    };
    let channel: BroadcastChannel | null = null;
    try {
      if (typeof BroadcastChannel !== "undefined") {
        channel = new BroadcastChannel(AUTH_SESSION_CHANNEL_NAME);
        authSessionChannel.current = channel;
        channel.addEventListener("message", onSessionMessage);
      }
    } catch { /* A denied channel leaves storage and lifecycle probes available. */ }
    window.addEventListener(AUTH_SESSION_ROTATED_EVENT, onSessionRotated);
    window.addEventListener("focus", revalidateBeforeShowing);
    window.addEventListener("pageshow", revalidateBeforeShowing);
    document.addEventListener("visibilitychange", revalidateBeforeShowing);
    window.addEventListener("storage", onStorageChange);
    window.addEventListener(AUTH_SESSION_INVALIDATED_EVENT, onSessionInvalidated);
    const interval = globalThis.setInterval(revalidateWhileVisible, AUTH_SESSION_REVALIDATION_INTERVAL_MS);
    return () => {
      globalThis.clearInterval(interval);
      window.removeEventListener(AUTH_SESSION_ROTATED_EVENT, onSessionRotated);
      window.removeEventListener("focus", revalidateBeforeShowing);
      window.removeEventListener("pageshow", revalidateBeforeShowing);
      document.removeEventListener("visibilitychange", revalidateBeforeShowing);
      window.removeEventListener("storage", onStorageChange);
      window.removeEventListener(AUTH_SESSION_INVALIDATED_EVENT, onSessionInvalidated);
      if (channel) {
        channel.removeEventListener("message", onSessionMessage);
        channel.close();
        if (authSessionChannel.current === channel) authSessionChannel.current = null;
      }
    };
  }, [announceSessionChange, clearSession, invalidateAndRefresh, pathname, refresh, refreshForLifecycle]);
  // `usePathname` observes back/forward changes after Next updates the route;
  // a raw `popstate` probe here would race the App Router's history restore.
  useLayoutEffect(() => {
    if (pathname === validatedPathname) return;
    let current = true;
    void refreshForLifecycle(true).finally(() => {
      if (current) setValidatedPathname(pathname);
    });
    return () => { current = false; };
  }, [pathname, refreshForLifecycle, validatedPathname]);
  useEffect(() => {
    const user = session?.user;
    if (!user) {
      sessionLanguagePackInitialized.current = null;
      return;
    }
    if (sessionLanguagePackInitialized.current !== user.id) {
      sessionLanguagePackInitialized.current = user.id;
      // Browser storage may be unavailable in privacy-restricted contexts.
      // Never let a denied localStorage getter abort authenticated session adoption.
      let savedLanguagePack: string | null = null;
      let deviceLocaleSelection: string | null = null;
      let storageReadable = true;
      const localeSource = getLocaleSource();
      try {
        const storage = window.localStorage;
        savedLanguagePack = readStoredLanguagePack(storage, accountLanguagePackStorageKey(user.id))
          ?? readStoredLocale(storage, accountLocaleStorageKey(user.id));
        if (localeSource === "anonymous-storage") deviceLocaleSelection = readStoredLocale(storage);
      } catch {
        storageReadable = false;
        // The server profile is the fallback if the browser denies storage.
      }
      const preferredLanguagePack = defaultLanguagePackRegistry.has(user.preferredLanguage) ? user.preferredLanguage : "en";
      // `LocaleProvider` ranks the legacy `taslim-locale` device key above the pack
      // bootstrap key because every lane persists an explicit in-browser selection
      // through it - the Arabic and Sorani right-to-left journeys included. While the
      // account holds no saved choice of its own, that device selection outranks the
      // profile default: adopting the account value instead would flip those readers
      // back to English, and copying it into the account key would strand them on the
      // first language they picked, so a later switch through the same key is ignored.
      const deviceSelectionIsSovereign = storageReadable && Boolean(deviceLocaleSelection) && !savedLanguagePack;
      if (!deviceSelectionIsSovereign && localeSource !== "user"
        && (!storageReadable || localeSource !== "anonymous-storage" || savedLanguagePack)) {
        setLanguagePack(savedLanguagePack ?? preferredLanguagePack, { persist: false, source: "account" });
      }
    }
  }, [getLocaleSource, session?.user, setLanguagePack]);
  useEffect(() => {
    const userId = session?.user.id;
    // The first-login picker is a preview until the server accepts onboarding.
    // Persisting it here would override the saved account profile after reload
    // even when completion fails or the user abandons the flow.
    if (!userId || sessionLanguagePackInitialized.current !== userId || session?.user.onboardingCompletedAt === null) return;
    try {
      // Only an explicit selector choice is local account preference.
      // Server-profile adoption or anonymous bootstrap must never overwrite it.
      if (getLocaleSource() === "user") {
        saveExplicitAccountLanguagePack(window.localStorage, userId, languagePackId);
      }
      // Keep the bootstrap while it is the reader's own authority - nothing is saved on
      // the account to outrank it and it is the value being displayed. Clearing it there
      // would drop the language on the next document load and stop the same contract
      // from carrying a later switch to another language.
      const savedAccountChoice = readStoredLanguagePack(window.localStorage, accountLanguagePackStorageKey(userId))
        ?? readStoredLocale(window.localStorage, accountLocaleStorageKey(userId));
      const deviceBootstrap = readStoredLocale(window.localStorage) ?? readStoredLanguagePack(window.localStorage, anonymousLanguagePackStorageKey);
      const deviceIsAuthority = getLocaleSource() === "anonymous-storage" && deviceBootstrap === languagePackId && !savedAccountChoice;
      if (deviceIsAuthority) {
        // The unsaved device choice survives reload via the pack key, while
        // consuming the legacy device key as the #992 account flow requires.
        // A later legacy-key selection still wins on the next document load.
        writeStoredLanguagePack(window.localStorage, anonymousLanguagePackStorageKey, languagePackId);
        window.localStorage.removeItem(anonymousLocaleStorageKey);
      } else {
        window.localStorage.removeItem(anonymousLanguagePackStorageKey);
        window.localStorage.removeItem(anonymousLocaleStorageKey);
      }
    } catch {
      // Storage can be unavailable; the selected pack remains active in memory.
    }
  }, [getLocaleSource, languagePackId, session?.user.id, session?.user.onboardingCompletedAt]);

  const signIn = useCallback(async (input: LoginInput, redirectTo?: string) => {
    const request = ++authRequestGeneration.current;
    let next: AuthResponse;
    try { next = await api.login(input); }
    catch (error) { announceSessionChange(); await refresh("boundary"); throw error; }
    announceSessionChange();
    if (request !== authRequestGeneration.current) { void refresh("boundary"); return; }
    commitSession(next);
    if (redirectTo) router.replace(redirectTo);
    else router.push("/projects");
  }, [announceSessionChange, commitSession, refresh, router]);

  const register = useCallback(async (input: RegisterInput) => {
    const request = ++authRequestGeneration.current;
    let next: AuthResponse;
    try { next = await api.register(input); }
    catch (error) { announceSessionChange(); await refresh("boundary"); throw error; }
    announceSessionChange();
    if (request !== authRequestGeneration.current) { void refresh("boundary"); return; }
    commitSession(next);
    router.push("/projects");
  }, [announceSessionChange, commitSession, refresh, router]);

  const signOut = useCallback(async () => {
    const request = ++authRequestGeneration.current;
    pausePrivateReads();
    try {
      await api.logout();
    } catch (error) {
      announceSessionChange();
      await refresh("boundary");
      throw error;
    }
    announceSessionChange();
    if (request !== authRequestGeneration.current) { void refresh("boundary"); return; }
    purgeSocialDraftsOnAccountBoundary(lastDraftOwner.current);
    lastDraftOwner.current = null;
    clearSession();
    setLanguagePack("en", { persist: false, source: "default" });
    try {
      window.localStorage.removeItem(anonymousLanguagePackStorageKey);
      window.localStorage.removeItem(anonymousLocaleStorageKey);
    } catch {
      // Storage can be unavailable; signing out and resetting in-memory state still succeeds.
    }
    router.push("/");
  }, [announceSessionChange, clearSession, refresh, router, setLanguagePack]);

  const updateProfile = useCallback(async (input: ProfileInput) => {
    const request = authRequestGeneration.current;
    const next = await api.updateProfile(input);
    if (request !== authRequestGeneration.current) return;
    commitSession(next);
    // The profile endpoint persists the interface language. Apply the same
    // choice immediately so Account does not require a reload to switch copy,
    // document language, or direction.
    if (defaultLanguagePackRegistry.has(input.preferredLanguage)) {
      setLanguagePack(input.preferredLanguage, { persist: false, source: "account" });
      // A successful profile save is an explicit account preference.
      try {
        saveExplicitAccountLanguagePack(window.localStorage, next.user.id, input.preferredLanguage);
      } catch {
        // The saved server preference and in-memory choice remain authoritative.
      }
    }
  }, [commitSession, setLanguagePack]);

  const completeOnboarding = useCallback(async (input: OnboardingInput) => {
    const request = authRequestGeneration.current;
    const next = await api.completeOnboarding(input);
    if (request !== authRequestGeneration.current) return;
    // The picker only marks the locale source as a user choice when the reader actually
    // changed it, so read that before adoption rewrites the source.
    const selectionWasMade = getLocaleSource() === "user";
    commitSession(next);
    if (defaultLanguagePackRegistry.has(input.preferredLanguage)) {
      setLanguagePack(input.preferredLanguage, { persist: false, source: "account" });
      // First-login selection becomes durable only after onboarding succeeds, and only
      // when it really was a selection. Completing the dialog untouched accepts the
      // inherited default, and recording that as an account choice would let it
      // outrank the device language every right-to-left lane selects through
      // `taslim-locale`.
      if (selectionWasMade) {
        try {
          saveExplicitAccountLanguagePack(window.localStorage, next.user.id, input.preferredLanguage);
        } catch {
          // Keep the accepted server value even without browser storage.
        }
      }
    }
  }, [commitSession, getLocaleSource, setLanguagePack]);

  const navigationRevalidationPending = pathname !== validatedPathname;
  const revalidatingSession = sessionIdentityForView !== null && (privateViewRevalidationPending || navigationRevalidationPending);
  const visibleSession = navigationRevalidationPending ? null : session;
  const privateContentUnavailable = loading || navigationRevalidationPending || privateViewRevalidationPending;
  useLayoutEffect(() => {
    if (privateContentUnavailable) return;
    const position = returnPosition.current;
    returnPosition.current = null;
    if (!position || position.identity !== sessionIdentityForView || position.href !== window.location.href) return;

    // Restore the editor without interrupting a native wheel or touch gesture.
    // On an ordinary tab return the spacer already preserves document scroll.
    const active = document.activeElement;
    if (active && active !== document.body && active !== document.documentElement && active !== position.focused) return;
    if (position.focused && active !== position.focused && privateView.current?.contains(position.focused)) {
      position.focused.focus({ preventScroll: true });
    }
    const scroll = position.retryScroll;
    if (scroll && (window.scrollX !== scroll.left || window.scrollY !== scroll.top)) {
      window.scrollTo({ ...scroll, behavior: "instant" });
    }
  }, [privateContentUnavailable, sessionIdentityForView]);
  const value = useMemo(() => ({ user: visibleSession?.user ?? null, workspace: visibleSession?.personalWorkspace ?? null, loading: loading || navigationRevalidationPending, revalidatingSession, sessionInvalidatedPathname, signIn, register, signOut, updateProfile, completeOnboarding, refresh }), [completeOnboarding, loading, navigationRevalidationPending, refresh, register, revalidatingSession, sessionInvalidatedPathname, signIn, signOut, updateProfile, visibleSession]);
  // A shared cookie can change outside this tab. Remount private client state
  // whenever the resolved identity changes, including the signed-out boundary.
  // Foreground probes hide the tree without discarding the current editor.
  // An account or workspace change replaces it before private content returns.
  return <AuthContext.Provider value={value}>
    <div ref={privateView} data-auth-private-content="true" hidden={privateContentUnavailable} inert={privateContentUnavailable} aria-hidden={privateContentUnavailable || undefined} style={{ display: privateContentUnavailable ? "none" : "contents" }}>
      <Fragment key={sessionIdentityForView ?? "signed-out"}>{children}</Fragment>
    </div>
    {privateViewRevalidationPending && session && !navigationRevalidationPending && !sessionCheckUnavailable &&
      <div aria-hidden="true" style={{ ...maskedPageSize, pointerEvents: "none" }} />}
    {sessionCheckUnavailable && <div className="loading-state" role="status" aria-live="polite">
      <p>{t("auth.sessionCheckUnavailable")}</p>
      <button type="button" onClick={() => { void refresh("foreground"); }}>{t("chat.retry")}</button>
    </div>}
  </AuthContext.Provider>;
}

export function useAuth() {
  const value = useContext(AuthContext);
  if (!value) throw new Error("useAuth must be used within AuthProvider");
  return value;
}
