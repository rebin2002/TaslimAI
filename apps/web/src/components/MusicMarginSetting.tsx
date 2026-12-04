"use client";

import { useEffect, useState, type FormEvent } from "react";
import { CheckCircle2, Music2, RefreshCw } from "lucide-react";
import { api, ApiError } from "@/lib/api";
import { useLocale } from "./LocaleProvider";
import styles from "./MusicMarginSetting.module.css";

export function MusicMarginSetting() {
  const { t } = useLocale();
  const [saved, setSaved] = useState<number | null>(null);
  const [draft, setDraft] = useState("");
  const [state, setState] = useState<"loading" | "ready" | "saving" | "saved" | "conflict" | "error" | "forbidden">("loading");
  const [reload, setReload] = useState(0);

  useEffect(() => {
    const controller = new AbortController();
    api.musicMargin(controller.signal).then(({ minimumMarginPercent }) => {
      if (controller.signal.aborted) return;
      setSaved(minimumMarginPercent);
      setDraft(String(minimumMarginPercent));
      setState("ready");
    }).catch((error: unknown) => {
      if (controller.signal.aborted) return;
      setState(error instanceof ApiError && [401, 403].includes(error.status) ? "forbidden" : "error");
    });
    return () => controller.abort();
  }, [reload]);

  const value = draft.trim() ? Number(draft) : NaN;
  const outOfRange = value < 0 || value > 100;
  const canSave = saved !== null && state !== "saving" && Number.isFinite(value) && !outOfRange && value !== saved;

  async function save(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!canSave || saved === null) return;
    setState("saving");
    try {
      const result = await api.updateMusicMargin(value, saved);
      setSaved(result.minimumMarginPercent);
      setDraft(String(result.minimumMarginPercent));
      setState("saved");
    } catch (error) {
      if (error instanceof ApiError && [401, 403].includes(error.status)) setState("forbidden");
      else setState(error instanceof ApiError && error.status === 409 ? "conflict" : "error");
    }
  }

  if (state === "loading" || state === "forbidden") return null;
  return (
    <section className={styles.card} aria-labelledby="music-margin-title">
      <div className={styles.intro}>
        <span className={styles.icon}><Music2 size={20} aria-hidden="true" /></span>
        <div>
          <h2 id="music-margin-title">{t("admin.musicMargin")}</h2>
          <p id="music-margin-help">{t("admin.marginHelp")}</p>
        </div>
      </div>
      {state === "conflict" || state === "error" ? (
        <div className={styles.feedback}>
          <p role="alert">{t(state === "conflict" ? "admin.marginConflict" : "admin.marginError")}</p>
          <button type="button" className={styles.retry} onClick={() => {
            setState("loading");
            setReload(current => current + 1);
          }}><RefreshCw size={16} aria-hidden="true" />{t("admin.marginReload")}</button>
        </div>
      ) : (
        <form className={styles.form} onSubmit={save} aria-busy={state === "saving"}>
          <label htmlFor="music-margin-value">{t("admin.marginPercent")}</label>
          <div className={styles.controls}>
            <div className={styles.field}>
              <input id="music-margin-value" aria-invalid={outOfRange || undefined}
                aria-describedby={outOfRange ? "music-margin-help music-margin-range" : "music-margin-help"} type="number" inputMode="decimal"
                min="0" max="100" step="any" required value={draft} disabled={state === "saving"}
                onChange={event => {
                  setDraft(event.target.value);
                  setState("ready");
                }} />
              <span aria-hidden="true">%</span>
            </div>
            <button className={styles.save} type="submit" disabled={!canSave}>
              {t(state === "saving" ? "common.saving" : "admin.marginSave")}
            </button>
          </div>
          {outOfRange && <p id="music-margin-range" className={styles.range} role="status">{t("admin.marginRange")}</p>}
          {state === "saved" && <p className={styles.saved} role="status">
            <CheckCircle2 size={16} aria-hidden="true" />{t("admin.marginSaved")}
          </p>}
        </form>
      )}
    </section>
  );
}
