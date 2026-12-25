import { useEffect, useMemo, useRef } from "react";
import { api, ApiError, type MovieProductionPriceIntent, type MovieProject } from "@/lib/api";
import { bindMovieProductionRenderQuote } from "@/lib/movieProductionQuote";

type RenderTarget = {
  shotId: string;
  sourceVersionId: string;
  previousRenderId: string | null;
  targetResolution: string;
  qualityTier: string;
  generateAudio?: boolean;
};
type Input = Parameters<typeof api.queueMovieProductionRender>[1];
type Operation = { idempotencyKey: string; input: Input; acceptedVersionId?: string };
type Dispatch = (operation: Operation) => Promise<unknown>;
const storageError = "This browser could not preserve the confirmed render request for retry. No render was submitted.";

export async function queueMovieRenderWithReceipt(...args: Parameters<typeof api.queueMovieProductionRender>) {
  try {
    const receipt = await api.queueMovieProductionRender(...args);
    if (receipt?.job?.id && receipt.clipId && receipt.version?.id) return receipt;
  } catch (error) {
    if (!(error instanceof ApiError && error.code === "INVALID_RESPONSE")) throw error;
  }
  throw new Error("The render confirmation could not be read. Retry the same render to check its status.");
}

export function confirmedMovieRenderInput(target: Pick<RenderTarget, "sourceVersionId" | "targetResolution" | "qualityTier" | "generateAudio">,
  retry: boolean, price: MovieProductionPriceIntent): Input {
  return {
    ...bindMovieProductionRenderQuote({
      sourceVersionId: target.sourceVersionId, targetResolution: target.targetResolution,
      ...(target.generateAudio ? {generateAudio:true} : {}), qualityTier: target.qualityTier, label: retry ? "Master retry" : "Master pass",
    }, price),
    expectedMaximumAmountUsd: price.expectedMaximumAmountUsd,
  };
}

function matchesTarget(value: unknown, target: RenderTarget): value is Operation {
  if (!value || typeof value !== "object") return false;
  const { idempotencyKey, input, acceptedVersionId } = value as Partial<Operation>;
  return typeof idempotencyKey === "string" && Boolean(idempotencyKey.trim())
    && (acceptedVersionId === undefined || typeof acceptedVersionId === "string")
    && input?.sourceVersionId === target.sourceVersionId && input.targetResolution === target.targetResolution
    && Boolean(input.generateAudio) === Boolean(target.generateAudio)
    && input.qualityTier === target.qualityTier && input.label === (target.previousRenderId ? "Master retry" : "Master pass")
    && input.confirmationAccepted === true && (input.economyRender === undefined || input.economyRender === true) && Number.isFinite(input.expectedMaximumAmountUsd) && input.expectedMaximumAmountUsd >= 0
    && typeof input.expectedQuoteFingerprint === "string" && Boolean(input.expectedQuoteFingerprint.trim());
}

export function receiptVersionId(receipt: unknown) {
  if (!receipt || typeof receipt !== "object") return null;
  const version = (receipt as { version?: unknown }).version;
  if (!version || typeof version !== "object") return null;
  const id = (version as { id?: unknown }).id;
  return typeof id === "string" && id.trim() ? id : null;
}

function projectContainsProductionVersion(project: MovieProject, shotId: string, versionId: string) {
  return project.scenes.some(scene => scene.shots.some(shot => shot.id === shotId
    && shot.productionVersions?.some(version => version.stage === "ProductionRender" && version.id === versionId)));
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
      target.previousRenderId, target.targetResolution, target.qualityTier, ...(target.generateAudio ? ["audio"] : [])]);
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
    const acceptedVersionId = receiptVersionId(receipt);
    if (acceptedVersionId) {
      // A successful POST is not the reconciliation boundary: the project refresh may fail
      // or still return stale state. Keep the exact confirmed key/body until that state lands.
      const saved = read(target, false);
      write(target, saved.map(item => item.idempotencyKey === operation.idempotencyKey
        ? { ...item, acceptedVersionId }
        : item), false);
    }
    return receipt;
  }

  function reconcile(target: RenderTarget, receipt: unknown, authoritativeProject: MovieProject | void) {
    const versionId = receiptVersionId(receipt);
    if (!versionId || !authoritativeProject || !projectContainsProductionVersion(authoritativeProject, target.shotId, versionId)) return false;
    const saved = read(target, false);
    const remaining = saved.filter(item => item.acceptedVersionId !== versionId);
    if (remaining.length === saved.length) return false;
    write(target, remaining, false);
    return true;
  }

  return {
    status,
    subscribe(listener: () => void) {
      const set = listeners.current;
      set.add(listener);
      return () => { set.delete(listener); };
    },
    reconcile,
    async retry(target: RenderTarget, dispatch: Dispatch) {
      if (currentScope.current !== scope) return;
      const previous = read(target, true)[0];
      if (!previous) return;
      return send(target, previous, dispatch);
    },
    async submit(target: RenderTarget, price: MovieProductionPriceIntent, dispatch: Dispatch, durable = Boolean(accountId)) {
      if (currentScope.current !== scope) return;
      const input = confirmedMovieRenderInput(target, target.previousRenderId !== null, price);
      const list = read(target, durable);
      const matched = list.find(item => item.input.expectedMaximumAmountUsd === input.expectedMaximumAmountUsd
        && item.input.economyRender === input.economyRender
        && item.input.expectedQuoteFingerprint === input.expectedQuoteFingerprint);
      if (list.length && !matched)
        throw new Error("A previously confirmed render still needs status reconciliation. Retry it before confirming another render.");
      const operation = matched ?? { input, idempotencyKey: globalThis.crypto?.randomUUID?.()
        ?? `movie-${Date.now().toString(36)}-${Math.random().toString(36).slice(2)}` };
      write(target, [operation, ...list.filter(item => item !== matched)], durable);
      return send(target, operation, dispatch);
    },
  };
}
