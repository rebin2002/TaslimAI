export const AUTH_SESSION_ROTATED_EVENT = "taslim:auth-session-rotated";
export const AUTH_SESSION_INVALIDATED_EVENT = "taslim:auth-session-invalidated";

type SessionRead = {
  signal: AbortSignal;
  release: () => void;
};

const activeSessionReads = new Set<AbortController>();
let privateReadsPaused = false;

export function pausePrivateReads() {
  privateReadsPaused = true;
  abortSessionReads();
}

export function resumePrivateReads() {
  privateReadsPaused = false;
}

export function assertPrivateReadAllowed(path: string) {
  if (privateReadsPaused && /^\/api\/(?:workspaces|conversations|assets|files|projects|generation\/jobs|research-generation\/jobs)(?:[/?]|$)/.test(path)) {
    throw new DOMException("The session changed before this read started.", "AbortError");
  }
}

/** Track one authenticated GET so an identity transition can cancel its body read. */
export function trackSessionRead(externalSignal?: AbortSignal): SessionRead {
  const controller = new AbortController();
  activeSessionReads.add(controller);
  const forwardAbort = () => controller.abort(externalSignal?.reason);

  if (externalSignal?.aborted) forwardAbort();
  else externalSignal?.addEventListener("abort", forwardAbort, { once: true });

  return {
    signal: controller.signal,
    release: () => {
      externalSignal?.removeEventListener("abort", forwardAbort);
      activeSessionReads.delete(controller);
    },
  };
}

/** Stop every outstanding authenticated read at an auth-session boundary. */
export function abortSessionReads() {
  for (const controller of activeSessionReads) controller.abort();
  activeSessionReads.clear();
}

/** Let the mounted auth provider fail closed after a protected API read is denied. */
export function notifySessionInvalidated() {
  if (typeof window !== "undefined") {
    window.dispatchEvent(new Event(AUTH_SESSION_INVALIDATED_EVENT));
  }
}
