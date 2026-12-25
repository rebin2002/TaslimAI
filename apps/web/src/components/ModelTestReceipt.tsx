"use client";

import { useRef, useState } from "react";
import { RefreshCw } from "lucide-react";
import { ApiError } from "@/lib/api";
import { modelTests, usd, type Clip } from "@/lib/modelTests";
import s from "./ModelTestingCenter.module.css";

export function ModelTestReceipt({ clip, fallback, reload, retry, retryDisabled }: {
  clip: Clip; fallback: string; reload: () => void; retry: () => void; retryDisabled: boolean;
}) {
  const [busy, setBusy] = useState(false);
  const lock = useRef(false);
  const [note, setNote] = useState("");
  const [amount, setAmount] = useState(clip.statementUsd?.toString() ?? "");
  const [latest, setLatest] = useState(clip.diagnostic);
  const info = latest ?? clip.diagnostic;
  const failed = clip.phase === "failed";
  const charge = info?.billedUsd;
  async function update(mode: "status" | "bill") {
    if (lock.current) return;
    lock.current = true;
    setBusy(true);
    setNote("");
    try {
      if (mode === "status") {
        const result = await modelTests.checkStatus(clip.id);
        setLatest(result);
        setNote("Original task checked. No new render requested.");
      } else {
        await modelTests.statement(clip.id, amount === "" ? null : Number(amount));
        setNote(amount === "" ? "Statement amount cleared." : "Statement amount saved.");
      }
      reload();
    } catch (error) {
      setNote(error instanceof ApiError ? error.message : "Could not update this result. Try again later.");
    } finally { lock.current = false; setBusy(false); }
  }

  return <div className={s.receipt}>
    {failed && <div className={s.diagnosis}>
      <div className={s.row}>
        <strong>{info?.category ?? "Generation stopped"}</strong>
        {info && <small>Provider status · {info.status}</small>}
      </div>
      {info?.code && <code dir="ltr">{info.code}</code>}
      <p>{info?.explanation ?? fallback}</p>
      <small>{info?.advice ?? (clip.canCheck ? "Check the original task for the provider’s reason." :
        "No task receipt is available to look up. Check the provider account before submitting again.")}</small>
    </div>}
    <div className={s.row}>
      <small>Provider charge</small>
      <strong>{charge != null ? usd(charge) : "Unconfirmed"}</strong>
    </div>
    {failed && <div className={s.row}>
      <small>Original estimate · {usd(clip.charge.estimate)}</small>
      {clip.statementUsd != null && <small>Statement · {usd(clip.statementUsd)} (manual)</small>}
    </div>}
    <div className={s.actions}>
      {clip.canCheck && <button type="button" className={s.secondary} disabled={busy} onClick={() => void update("status")}>
        <RefreshCw size={15} />Check original status
      </button>}
      {failed && (info?.canRetry ?? clip.canRetry) && <button type="button" className={s.text}
        disabled={busy || retryDisabled} onClick={retry}>Prepare paid retry</button>}
    </div>
    {clip.canCheck && <small>Read-only check · No new render{info && " · " + new Date(info.checkedAt).toLocaleString()}</small>}
    {failed && <details className={s.review}>
      <summary>Record a statement charge</summary>
      <form onSubmit={e => { e.preventDefault(); void update("bill"); }}>
        <label>Actual bill in USD
          <input type="number" min="0" max="1000" step="any" placeholder="Leave empty if unknown"
            value={amount} onChange={e => setAmount(e.target.value)} />
        </label>
        <button type="submit" className={s.secondary} disabled={busy}>Save statement</button>
      </form>
    </details>}
    {(busy || note) && <small role="status">{busy ? "Updating…" : note}</small>}
  </div>;
}
