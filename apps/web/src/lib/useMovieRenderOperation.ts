import { useEffect, useMemo, useRef } from "react";
import { api, type MovieProductionPriceIntent, type MovieProject } from "@/lib/api";

type RenderIntent = {
  shotId: string;
  sourceVersionId: string;
  previousRenderId: string | null;
  targetResolution: string;
  qualityTier: string;
  priceIntent: MovieProductionPriceIntent;
};

export async function queueMovieRenderWithReceipt(...args: Parameters<typeof api.queueMovieProductionRender>) {
  const receipt = await api.queueMovieProductionRender(...args);
  if (!receipt?.job?.id || !receipt.clipId || !receipt.version?.id)
    throw new Error("The render confirmation could not be read. Retry the same render to check its status.");
  return receipt;
}

export function useMovieRenderOperation(accountId: string | undefined, project: Pick<MovieProject, "id" | "workspaceId">) {
  const pending = useRef(new Map<string, string>());
  const scope = useMemo(() => [accountId, project.workspaceId, project.id], [accountId, project.workspaceId, project.id]);
  const currentScope = useRef<typeof scope | null>(scope);
  useEffect(() => {
    currentScope.current = scope;
    return () => { currentScope.current = null; };
  }, [scope]);

  return async (intent: RenderIntent, submit: (operationKey: string) => Promise<unknown>) => {
    if (currentScope.current !== scope) return;
    const { shotId, sourceVersionId, previousRenderId, targetResolution, qualityTier, priceIntent } = intent;
    const signature = "taslim:movie:confirmed-render:" + JSON.stringify([
      ...scope, shotId, sourceVersionId, previousRenderId, targetResolution,
      qualityTier, priceIntent.expectedMaximumAmountUsd, priceIntent.currency, priceIntent.quoteFingerprint,
    ]);
    // Keep unresolved renders in this signed-in tab so a reload can replay the same key.
    // If browser storage is unavailable, the mounted workspace still retains it.
    let storage: Storage | null = null;
    let previous = pending.current.get(signature);
    try {
      if (accountId) storage = window.sessionStorage;
      previous ??= storage?.getItem(signature) ?? undefined;
    } catch { /* Browser storage is optional. */ }
    const key = previous ?? (globalThis.crypto?.randomUUID?.() ?? `movie-${Date.now().toString(36)}-${Math.random().toString(36).slice(2)}`);
    pending.current.set(signature, key);
    try { storage?.setItem(signature, key); } catch { /* The in-memory key still protects this attempt. */ }

    const response = await submit(key);
    if (pending.current.get(signature) === key) pending.current.delete(signature);
    try { if (storage?.getItem(signature) === key) storage.removeItem(signature); } catch { /* Storage may be unavailable. */ }
    return response;
  };
}
