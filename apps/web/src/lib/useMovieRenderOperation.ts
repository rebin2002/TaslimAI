import { useEffect, useMemo, useRef } from "react";
import { api, type MovieProductionPriceIntent, type MovieProject } from "@/lib/api";
import { bindMovieProductionRenderQuote } from "@/lib/movieProductionQuote";

type RenderTarget = {
  shotId: string;
  sourceVersionId: string;
  previousRenderId: string | null;
  targetResolution: string;
  qualityTier: string;
};
type Input = Parameters<typeof api.queueMovieProductionRender>[1];
type Operation = { idempotencyKey: string; input: Input };
type Dispatch = (operation: Operation) => Promise<unknown>;
const storageError = "This browser could not preserve the confirmed render request for retry. No render was submitted.";

export async function queueMovieRenderWithReceipt(...args: Parameters<typeof api.queueMovieProductionRender>) {
  const receipt = await api.queueMovieProductionRender(...args);
  if (!receipt?.job?.id || !receipt.clipId || !receipt.version?.id)
    throw new Error("The render confirmation could not be read. Retry the same render to check its status.");
  return receipt;
}

export function confirmedMovieRenderInput(target: Pick<RenderTarget, "sourceVersionId" | "targetResolution" | "qualityTier">,
  retry: boolean, price: MovieProductionPriceIntent): Input {
  return {
    ...bindMovieProductionRenderQuote({
      sourceVersionId: target.sourceVersionId, targetResolution: target.targetResolution,
      qualityTier: target.qualityTier, label: retry ? "Master retry" : "Master pass",
    }, { quoteFingerprint: price.quoteFingerprint, estimatedProviderCostUsd: price.expectedMaximumAmountUsd, currency: price.currency }),
    expectedMaximumAmountUsd: price.expectedMaximumAmountUsd,
  };
}

function matchesTarget(value: unknown, target: RenderTarget): value is Operation {
  if (!value || typeof value !== "object") return false;
  const { idempotencyKey, input } = value as Partial<Operation>;
  return typeof idempotencyKey === "string" && Boolean(idempotencyKey.trim())
    && input?.sourceVersionId === target.sourceVersionId && input.targetResolution === target.targetResolution
    && input.qualityTier === target.qualityTier && input.label === (target.previousRenderId ? "Master retry" : "Master pass")
    && input.confirmationAccepted === true && Number.isFinite(input.expectedMaximumAmountUsd) && input.expectedMaximumAmountUsd >= 0
    && typeof input.expectedQuoteFingerprint === "string" && Boolean(input.expectedQuoteFingerprint.trim());
}

export function useMovieRenderOperation(accountId: string | undefined, project: Pick<MovieProject, "id" | "workspaceId">) {
  const memory = useRef(new Map<string, Operation[]>());
  const listeners = useRef(new Set<() => void>());
  const scope = useMemo(() => [accountId, project.workspaceId, project.id], [accountId, project.workspaceId, project.id]);
  const currentScope = useRef<typeof scope | null>(scope);
  useEffect(() => {
    currentScope.current = scope;
    return () => { currentScope.current = null; };
  }, [scope]);

  function storageKey(target: RenderTarget) {
    return "taslim:movie:render:v2:" + JSON.stringify([...scope, target.shotId, target.sourceVersionId,
      target.previousRenderId, target.targetResolution, target.qualityTier]);
  }

  function read(target: RenderTarget, durable: boolean): Operation[] {
    const key = storageKey(target);
    let raw: string | null = null;
    try { if (accountId) raw = window.sessionStorage.getItem(key); }
    catch { if (durable) throw new Error("This browser could not read the saved render retry safely. No new render was submitted."); }
    if (!raw) return memory.current.get(key) ?? [];
    let saved: unknown;
    try { saved = JSON.parse(raw); }
    catch { throw new Error("A saved render retry could not be read safely. Verify the persisted Production state before starting another pass."); }
    if (!Array.isArray(saved) || !saved.every(item => matchesTarget(item, target)))
      throw new Error("A saved render retry is incomplete. Verify the persisted Production state before starting another pass.");
    return saved;
  }

  function write(target: RenderTarget, list: Operation[], durable: boolean) {
    const key = storageKey(target);
    try {
      if (accountId && list.length) window.sessionStorage.setItem(key, JSON.stringify(list));
      else if (accountId) window.sessionStorage.removeItem(key);
      else if (durable) throw new Error(storageError);
    } catch { if (durable) throw new Error(storageError); }
    if (list.length) memory.current.set(key, list);
    else memory.current.delete(key);
    listeners.current.forEach(notify => notify());
  }

  function status(target: RenderTarget) {
    try {
      if (read(target, true).length) return "pending";
      // The original shot-only format carried no account identity. Never adopt its approval.
      if (window.sessionStorage.getItem("taslim:full-movie:pending-render:" + target.shotId)) return "unowned";
      return "none";
    } catch { return "unavailable"; }
  }

  async function send(target: RenderTarget, operation: Operation, dispatch: Dispatch) {
    const receipt = await dispatch(operation);
    // Another quote may have been confirmed while this request was in flight.
    const remaining = read(target, false).filter(item => item.idempotencyKey !== operation.idempotencyKey);
    write(target, remaining, false);
    return receipt;
  }

  return {
    status,
    subscribe(listener: () => void) {
      const set = listeners.current;
      set.add(listener);
      return () => { set.delete(listener); };
    },
    async retry(target: RenderTarget, dispatch: Dispatch) {
      if (currentScope.current !== scope) return;
      const previous = read(target, true)[0];
      if (!previous) return;
      return send(target, previous, dispatch);
    },
    async submit(target: RenderTarget, price: MovieProductionPriceIntent, dispatch: Dispatch, durable = false) {
      if (currentScope.current !== scope) return;
      const input = confirmedMovieRenderInput(target, target.previousRenderId !== null, price);
      const list = read(target, durable);
      const matched = list.find(item => item.input.expectedMaximumAmountUsd === input.expectedMaximumAmountUsd
        && item.input.expectedQuoteFingerprint === input.expectedQuoteFingerprint);
      const operation = matched ?? { input, idempotencyKey: globalThis.crypto?.randomUUID?.()
        ?? `movie-${Date.now().toString(36)}-${Math.random().toString(36).slice(2)}` };
      write(target, [operation, ...list.filter(item => item !== matched)], durable);
      return send(target, operation, dispatch);
    },
  };
}
