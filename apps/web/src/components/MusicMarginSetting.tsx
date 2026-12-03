"use client";

import { useEffect, useState, type FormEvent } from "react";
import { api, ApiError } from "@/lib/api";
import { useLocale } from "./LocaleProvider";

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

  async function save(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const value = Number(draft);
    if (saved === null || state === "saving" || !draft.trim() || !Number.isFinite(value) || value < 0 || value > 100) return;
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
    <section className="account-card" aria-labelledby="music-margin-title">
      <h2 id="music-margin-title">{t("admin.musicMargin")}</h2>
      {state === "conflict" || state === "error" ? (
        <>
          <p role="alert">{t(state === "conflict" ? "admin.marginConflict" : "admin.marginError")}</p>
          <button type="button" className="secondary-button" onClick={() => {
            setState("loading");
            setReload(current => current + 1);
          }}>{t("admin.marginReload")}</button>
        </>
      ) : (
        <form onSubmit={save}>
          <p id="music-margin-help">{t("admin.marginHelp")}</p>
          <label htmlFor="music-margin-value">{t("admin.marginPercent")}</label>
          <input id="music-margin-value" aria-describedby="music-margin-help" type="number" min="0" max="100" step="any" required
            value={draft} disabled={state === "saving"} onChange={event => {
              setDraft(event.target.value);
              setState("ready");
            }} />
          <button className="primary-button" type="submit" disabled={state === "saving" || !draft || Number(draft) === saved}>
            {t("admin.marginSave")}
          </button>
          {state === "saved" && <p role="status">{t("admin.marginSaved")}</p>}
        </form>
      )}
    </section>
  );
}
