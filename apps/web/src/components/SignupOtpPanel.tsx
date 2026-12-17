"use client";

import { useEffect, useState } from "react";
import { MessageCircle, RefreshCw } from "lucide-react";
import { api, ApiError, type SignupOtpOverview } from "@/lib/api";
import { useLocale } from "./LocaleProvider";
import { asciiDigits } from "./phoneRegistrationCopy";
import { signupOtpCopy } from "./signupOtpCopy";
import styles from "./SignupOtpPanel.module.css";

const denied = (error: unknown) => error instanceof ApiError && [401, 403].includes(error.status);
const number = (value: number) => value.toLocaleString("en-US");

export function SignupOtpPanel() {
  const { languagePackId } = useLocale();
  const copy = signupOtpCopy(languagePackId);
  const [snapshot, setSnapshot] = useState<SignupOtpOverview>();
  const [draft, setDraft] = useState("");
  const [review, setReview] = useState(false);
  const [status, setStatus] = useState<"loading" | "ready" | "saving" | "saved" | "conflict" | "failure" | "hidden">("loading");
  const [reload, setReload] = useState(0);

  useEffect(() => {
    const controller = new AbortController();
    api.signupOtp(controller.signal).then(result => {
      if (controller.signal.aborted) return;
      setSnapshot(result);
      setDraft(String(result.dailyLimit));
      setStatus("ready");
    }).catch(error => {
      if (!controller.signal.aborted) setStatus(denied(error) ? "hidden" : "failure");
    });
    return () => controller.abort();
  }, [reload]);

  if (status === "hidden" || (!snapshot && status === "loading")) return null;
  const busy = status === "loading" || status === "saving";
  const stale = status === "failure" || status === "conflict";
  const amount = Number(draft);
  const valid = /^\d+$/.test(draft) && amount > 0 && amount <= 2147483647;
  const canEdit = snapshot?.enabled && !busy && !stale;
  const changed = valid && amount !== snapshot?.dailyLimit;

  async function save() {
    if (!snapshot || !review || !canEdit || !changed) return;
    setStatus("saving");
    try {
      const updated = await api.updateSignupOtp(snapshot.revision, snapshot.dailyLimit, amount);
      setSnapshot(updated);
      setDraft(String(updated.dailyLimit));
      setStatus("saved");
    } catch (error) {
      setStatus(denied(error) ? "hidden" : error instanceof ApiError && error.status === 409 ? "conflict" : "failure");
    } finally { setReview(false); }
  }

  return <details id="whatsapp-otp" className={styles.panel}>
    <summary>
      <MessageCircle size={20} aria-hidden="true" /> {copy.title}
      {snapshot && !stale && <span dir="ltr">{number(snapshot.used)} / {number(snapshot.dailyLimit)}</span>}
    </summary>
    <div className={styles.body} aria-busy={busy}>
      <div className={styles.row}>
        <p>{copy.hint}</p>
        <button type="button" disabled={busy || review} onClick={() => {
          setStatus("loading"); setReload(n => n + 1);
        }}><RefreshCw size={15} aria-hidden="true" />{copy.refresh}</button>
      </div>
      {stale && <p role="alert">{copy[status]}</p>}
      {snapshot && <>
        <dl>
          <div><dt>{copy.limit}</dt><dd>{number(snapshot.dailyLimit)}</dd></div>
          <div><dt>{copy.used}</dt><dd>{number(snapshot.used)}</dd></div>
          <div><dt>{copy.left}</dt><dd>{number(snapshot.remaining)}</dd></div>
        </dl>
        <progress value={Math.min(snapshot.used, snapshot.dailyLimit)} max={Math.max(1, snapshot.dailyLimit)} aria-label={copy.used} />
        {!snapshot.enabled ? <p role="status">{copy.paused}</p> : <>
          <div className={styles.row}>
            <label>{copy.edit}
              <input inputMode="numeric" dir="ltr" value={draft} disabled={!canEdit || review}
                aria-invalid={!valid} aria-describedby={!valid ? "otp-limit-validation" : undefined}
                onChange={event => { setDraft(asciiDigits(event.target.value.trim())); setStatus("ready"); }} />
            </label>
            {!review && <button type="button" className={styles.primary} disabled={!changed || !canEdit}
              onClick={() => setReview(true)}>{copy.review}</button>}
          </div>
          {!valid && <p role="alert" id="otp-limit-validation">{copy.invalid}</p>}
          {review && <div className={styles.review}>
            <p role="status"><strong dir="ltr">{number(snapshot.dailyLimit)} → {number(amount)}</strong> {copy.cost}</p>
            {amount <= snapshot.used && <p role="alert">{copy.stop}</p>}
            <div className={styles.row}>
              <button type="button" disabled={busy} className={styles.primary} onClick={save}>{copy.confirm}</button>
              <button type="button" disabled={busy} onClick={() => setReview(false)}>{copy.cancel}</button>
            </div>
          </div>}
          {status === "saved" && <p role="status">{copy.saved}</p>}
        </>}
        {snapshot.history.length > 0 && <details>
          <summary>{copy.history}</summary>
          {snapshot.history.map(entry => <p key={entry.createdAt}>
            <time dateTime={entry.createdAt}>{new Date(entry.createdAt).toLocaleString()}</time>
            {" · "}<bdi dir="ltr">{number(Number(entry.beforeState))} → {number(Number(entry.afterState))}</bdi>
          </p>)}
        </details>}
      </>}
    </div>
  </details>;
}
