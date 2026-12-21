"use client";

import { useEffect, useState } from "react";
import { AdminWorkspaceLink } from "./AdminWorkspaceLink";
import { Clapperboard, Network, RefreshCw } from "lucide-react";
import { api, ApiError, type ProviderChoice, type ProviderRule, type RoutingOverview } from "@/lib/api";
import styles from "./ProviderRoutingPanel.module.css";

const names: Record<string, string> = {
  all: "All activities · emergency pause", chat: "Chat · shared assistant", documents: "Document Studio", presentations: "Presentation Studio",
  research: "Research · writing", academy: "Academy", social: "Social Media", "movie-writing": "Movie · planning",
  voice: "Voice Studio", music: "Music Studio", images: "Image Studio", "web-search": "Research · web search",
  "movie-video": "Movie · video", "movie-dialogue": "Movie · dialogue", "movie-sound": "Movie · sound",
  "voice-enrollment": "Movie · voice enrollment",
};
const modes: Record<string, string> = {
  Default: "Use existing studio settings. Routing controls and additional spending limits are off.",
  Economy: "Choose the least expensive eligible model.",
  Smart: "Balance quality (40%), reliability (25%), price (25%) and priority (10%).",
  Premium: "Prefer the highest quality score, then reliability.",
  Manual: "Use the pinned model only. If it is unavailable the request stops.",
  Paused: "Stop new dispatches for this activity. Work already sent to a provider may still incur charges.",
};
const fields = [
  ["maxRequestUsd", "Per request ($)", 10000000], ["dayUsd", "Per day ($)", 10000000], ["monthUsd", "Per month ($)", 100000000],
  ["minQuality", "Minimum quality", 100], ["minSuccessPercent", "Minimum success (%)", 100], ["minMarginPercent", "Target margin floor (%)", 99.99],
] as const;
const usd = (n: number) => n.toLocaleString("en-US", { style: "currency", currency: "USD", maximumFractionDigits: 8 });
const forbidden = (error: unknown) => error instanceof ApiError && [401, 403].includes(error.status);

export function ProviderRoutingPanel() {
  const [overview, setOverview] = useState<RoutingOverview>();
  const [task, setTask] = useState("chat");
  const [draft, setDraft] = useState<ProviderRule>();
  const [estimates, setEstimates] = useState<Record<string, number>>({});
  const [busy, setBusy] = useState(false);
  const [notice, setNotice] = useState("");
  const [reload, setReload] = useState(0);
  const [hidden, setHidden] = useState(false);

  useEffect(() => {
    const controller = new AbortController();
    if (typeof api.providerRouting !== "function") return;
    api.providerRouting(controller.signal).then(data => {
      if (!controller.signal.aborted) setOverview(data);
    }).catch(error => {
      if (controller.signal.aborted) return;
      if (forbidden(error)) setHidden(true);
      else setNotice("Unable to load provider settings. Please refresh.");
    }).finally(() => { if (!controller.signal.aborted) setBusy(false); });
    return () => controller.abort();
  }, [reload]);

  const stopped = overview?.departments.some(d => d.state.department === "all" && d.state.rule.mode === "Paused");
  const group = overview?.departments.find(d => d.state.department === task);
  const state = group?.state;
  const rule = draft ?? state?.rule;
  const active = rule && !["Default", "Paused"].includes(rule.mode);
  const ready = (key: string) => group?.candidates.some(c => c.key === key && c.ready);
  const valid = rule && (!active || (rule.maxRequestUsd > 0 && rule.maxRequestUsd <= rule.dayUsd && rule.dayUsd <= rule.monthUsd &&
    rule.choices.some(c => c.enabled && ready(c.key) && c.quality >= rule.minQuality &&
      (rule.mode !== "Manual" || rule.pinned === c.key) && c.markupPercent * 100 >= rule.minMarginPercent * (100 + c.markupPercent))));
  const dirty = draft && JSON.stringify(draft) !== JSON.stringify(state?.rule);

  function reset() { setDraft(undefined); setEstimates({}); setNotice(""); }
  function edit(changes: Partial<ProviderRule>) { if (rule) setDraft({ ...rule, ...changes }); setNotice(""); }
  function change(key: string, changes: Partial<ProviderChoice>) {
    edit({ choices: rule?.choices.map(c => c.key === key ? { ...c, ...changes } : c),
      pinned: rule?.pinned === key && changes.enabled === false ? null : rule?.pinned });
  }
  async function run(preview: boolean) {
    if (!group || !rule || !valid || busy) return;
    setBusy(true);
    setNotice("");
    try {
      if (preview) {
        const result = await api.previewProviderRouting(task, rule, estimates);
        setNotice("blocked" in result ? "No eligible route within the current limits." :
          result.key + " · Estimated cost " + usd(result.costUsd) + " · Target price " + usd(result.quotedUsd));
      } else {
        const saved = await api.updateProviderRouting(task, group.state.revision, rule);
        setOverview(previous => previous && ({ ...previous,
          departments: previous.departments.map(d => d.state.department === task ? saved : d) }));
        reset();
        setNotice("Saved " + names[task] + " · " + saved.state.rule.mode);
        setReload(v => v + 1);
      }
    } catch (error) {
      if (forbidden(error)) setHidden(true);
      else setNotice(error instanceof ApiError && error.status === 409 ?
        "Settings changed elsewhere. Discard your draft and refresh before editing." : "Request failed. Review your values and try again.");
    } finally { setBusy(false); }
  }
  if (hidden || (!overview && !notice)) return null;
  return <>
    {overview && <AdminWorkspaceLink href="/account/admin/model-tests" icon={Clapperboard} tone="testing"
      title="AI Model Testing Center" description="Compare private video tests, costs and ratings without changing live routing." />}
    <details className={styles.panel} lang="en" dir="ltr">
    <summary><Network size={20} aria-hidden /> Provider selection
      <span>{stopped ? "All paused" : (overview?.departments.filter(d => d.state.rule.mode !== "Default").length ?? 0) + " custom rules"}</span>
    </summary>
    <div className={styles.body}>
      {stopped && <p role="alert">All routed activities are paused. Select All activities and save Default to restore individual rules.</p>}
      <div className={styles.row}>
        <label>Department or activity
          <select disabled={busy || !!dirty} value={task} onChange={e => { reset(); setTask(e.target.value); }}>
            {overview?.departments.map(({ state: s }) =>
              <option key={s.department} value={s.department}>{names[s.department] ?? s.department} · {s.rule.mode}</option>)}
          </select>
        </label>
        <button type="button" disabled={busy || !!dirty} onClick={() => { reset(); setBusy(true); setReload(v => v + 1); }}><RefreshCw size={15} /> Refresh</button>
      </div>
      {state && rule && group && <form onSubmit={e => { e.preventDefault(); void run(false); }}>
        <fieldset disabled={busy}>
          <div className={styles.row}>
            <label>Selection mode
              <select value={rule.mode} onChange={e => edit({mode: e.target.value, pinned: null})}>
                {Object.keys(modes).filter(key => task !== "all" || ["Default", "Paused"].includes(key)).map(key => <option key={key}>{key}</option>)}
              </select>
            </label>
            <div><small>Today · UTC</small><strong>{usd(state.todayUsd)}</strong></div>
            <div><small>Month · UTC</small><strong>{usd(state.monthUsd)}</strong></div>
          </div>
          {task === "all" ? <p>Paused blocks new requests across all listed activities. Default restores individual rules. Jobs already at a provider may still incur charges.</p>
            : <p>{modes[rule.mode]} Spending includes outstanding estimates for managed requests.</p>}
          {active && <>
            <div className={styles.grid}>
              {fields.map(([key,label,max]) => <label key={key}>{label}
                <input type="number" min={0} max={max} step={key === "minQuality" || key === "minSuccessPercent" ? 1 : "any"}
                  value={Number.isFinite(rule[key]) ? rule[key] : ""} required onChange={e => edit({[key]: e.target.valueAsNumber})} />
              </label>)}
            </div>
            <p>Quality and priority use a 0–100 scale. Success is checked after five completed attempts this month. Margin uses the target price before fees. Credit plans and separate billing rules still apply.</p>
          </>}
          {task !== "all" && !rule.choices.length && <p>No models configured for this activity.</p>}
          {rule.choices.map(choice => {
            const c = group.candidates.find(item => item.key === choice.key);
            const h = state.health[choice.key];
            if (!c) return null;
            return <div key={choice.key} className={styles.model}>
              <div className={styles.row}>
                <label className={styles.check}>
                  {active && <input type="checkbox" checked={choice.enabled} disabled={!c.ready && !choice.enabled}
                    onChange={e => change(c.key,{enabled: e.target.checked})} />}
                  <b>{choice.key}</b>
                </label>
                <span>{!c.ready ? "Unavailable" : c.unit === "tokens" && c.rate && c.outputRate ?
                  usd(c.rate) + " in / " + usd(c.outputRate) + " out per 1M tokens" :
                  c.rate ? usd(c.rate) + (c.unit === "track" ? " per 30s" : " per 1M characters") : "Requires a job quote"}</span>
                {rule.mode === "Manual" && <label className={styles.check}>
                  <input type="radio" name="pinned" disabled={!choice.enabled || !c.ready}
                    checked={choice.key === rule.pinned} onChange={() => edit({pinned: c.key})} /> Pin
                </label>}
              </div>
              <p>{h ? [h.completed + " completed", h.failed + " failed", h.pending + " pending",
                h.successPercent == null ? "" : h.successPercent + "% success", h.averageMs == null ? "" : Math.round(h.averageMs) + " ms",
                usd(h.exposureUsd) + " total", usd(h.verifiedUsd) + " reported"].filter(Boolean).join(" · ") : "No managed activity this month"}</p>
              {active && choice.enabled && <div className={styles.grid}>
                {([["quality","Quality"],["priority","Priority"],["markupPercent","Target markup (%)"]] as const).map(([key,label]) =>
                  <label key={key}>{label}<input type="number" min={0} max={key === "markupPercent" ? 1000 : 100}
                    required step={key === "markupPercent" ? "any" : 1} value={Number.isFinite(choice[key]) ? choice[key] : ""}
                    onChange={e => change(c.key,{[key]: e.target.valueAsNumber})} /></label>)}
                <label>Trial cost ($)<input type="number" min={0} step="any" placeholder="Optional" value={estimates[c.key] || ""}
                  onChange={e => { setEstimates({...estimates,[c.key]: Number(e.target.value)}); setNotice(""); }} /></label>
              </div>}
            </div>;
          })}
          {active && <p>Enter a trial cost for each model to compare. Preview skips blank or zero costs and makes no paid calls. The studio checks compatibility again for each real request.</p>}
          {!valid && <p role="alert">Enable a ready model that meets the quality and margin floors. Check the limits and pin a model in Manual mode.</p>}
          {dirty && <p>Saving changes applies to new requests. Jobs waiting for dispatch may require fresh approval.</p>}
          <div className={styles.row}>
            <button className={styles.primary} type="submit" disabled={!dirty || !valid}>Save rule</button>
            {active && <button type="button" disabled={!valid || !rule.choices.some(c => c.enabled && estimates[c.key] > 0)} onClick={() => void run(true)}>Preview selection</button>}
            {dirty && <button type="button" onClick={reset}>Discard draft</button>}
          </div>
        </fieldset>
      </form>}
      {notice && <strong role="status">{notice}</strong>}
      {!!overview?.history.length && <details><summary>Recent owner changes</summary>
        {overview.history.map((h,i) => <p key={i}>{new Date(h.createdAt).toLocaleString()} · {names[h.targetType]} · {h.beforeState} → {h.afterState}</p>)}
      </details>}
    </div>
  </details></>;
}
