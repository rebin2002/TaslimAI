"use client";

import Link from "next/link";
import { useEffect, useRef, useState } from "react";
import { ArrowLeft, ArrowRight, Check, Clapperboard, Eye, EyeOff, LockKeyhole, RefreshCw } from "lucide-react";
import { ApiError } from "@/lib/api";
import { chaseScripts, pursuit } from "@/lib/actionComparison";
import { type ActionOption, activeClip, modelTests, usd, type ModelOverview, type Offer, type VideoInput } from "@/lib/modelTests";
import { SoraniTestPanel } from "./SoraniTestPanel";
import { ModelTestResults } from "./ModelTestResults";
import s from "./ModelTestingCenter.module.css";

const example = "A photorealistic action sequence in a single continuous shot. An athletic man in a dark jacket sprints through a narrow rain-soaked city street at night. He vaults over the hood of a stationary black car, lands naturally on the wet asphalt and continues running. Water splashes beneath his shoes. The camera tracks alongside him at waist height, maintaining his facial identity throughout. Realistic body mechanics, natural gravity, accurate reflections, believable clothing movement, cinematic practical lighting, subtle handheld camera movement and realistic motion blur. Shot on a 35mm cinema lens. No slow motion or cuts.";
const initial: VideoInput = { prompt: "", models: [], seconds: 5, ratio: "16:9", audio: true };
const formatCount = (n: number) => n.toLocaleString("en-US");
function seedanceGuidance(prompt: string) {
  return (prompt.match(/\p{Script=Han}/gu)?.length ?? 0) > 500 ||
    (prompt.match(/[A-Za-z]+(?:['’-][A-Za-z]+)*/g)?.length ?? 0) > 1000;
}
const message = (error: unknown) => error instanceof ApiError ? error.message : "Unable to reach the testing center.";
const denied = (error: unknown) => error instanceof ApiError && [401,403].includes(error.status);

export function ModelTestingCenter() {
  const [data, setData] = useState<ModelOverview>();
  const [input, setInput] = useState(initial);
  const [tracks,setTracks] = useState<ActionOption[]>();
  const [loadingTracks,setLoadingTracks] = useState(false);
  const track = tracks?.find(t => t.id === input.action?.movieId && t.revision === input.action?.revision);
  const [retry, setRetry] = useState<{ clipId: string; title: string; promptId: string }>();
  const [offer, setOffer] = useState<Offer>();
  const [busy, setBusy] = useState(false);
  const [blocked, setBlocked] = useState(false);
  const [notice, setNotice] = useState("");
  const [loadError, setLoadError] = useState("");
  const [selected, setSelected] = useState("");
  const [refresh, setRefresh] = useState(0);
  const [blind, setBlind] = useState(false);
  const [expanded, setExpanded] = useState(false);
  const [markup, setMarkup] = useState(30);
  const running = useRef(false);
  const results = useRef<HTMLElement>(null);

  useEffect(() => {
    const controller = new AbortController();
    let timer: ReturnType<typeof setTimeout>;
    async function update() {
      try {
        const value = await modelTests.list(controller.signal);
        if (controller.signal.aborted) return;
        setData(value);
        setLoadError("");
        if (value.runs.some(run => run.clips.some(activeClip))) timer = setTimeout(update, 10000);
      } catch (error) {
        if (controller.signal.aborted) return;
        if (denied(error)) { setBlocked(true); setData(undefined); }
        else { setLoadError("Status unavailable. Retrying without creating new clips."); timer = setTimeout(update, 15000); }
      }
    }
    void update();
    return () => { controller.abort(); clearTimeout(timer); };
  }, [refresh]);

  const reload = () => setRefresh(n => n + 1);
  const edit = (changes: Partial<VideoInput>) => {
    setOffer(undefined);
    setNotice("");
    setInput(prev => ({ ...prev, ...changes }));
  };
  async function loadTracks() {
    setLoadingTracks(true);
    try {
      const items = await modelTests.tracks();
      setTracks(items);
      if (input.action && !items.some(t => t.id === input.action?.movieId && t.revision === input.action?.revision))
        edit({action:undefined});
    } catch (error) { setNotice(message(error)); }
    finally { setLoadingTracks(false); }
  }
  async function submit() {
    if (running.current) return;
    running.current = true;
    setBusy(true);
    setNotice("");
    try {
      if (!offer) {
        setOffer(retry ? await modelTests.retryQuote(retry.clipId, input) : await modelTests.quote(input));
      } else {
        const receipt = await modelTests.confirm(input, offer.token);
        setSelected(receipt.id);
        setRetry(undefined);
        setOffer(undefined);
        setNotice("Test recorded. You can leave this page while the clips finish.");
        reload();
        results.current?.scrollIntoView?.({ block: "start" });
      }
    } catch (error) {
      if (denied(error)) setBlocked(true);
      setOffer(undefined);
      if (offer) {
        setSelected(offer.id);
        reload();
      }
      setNotice(offer && (!(error instanceof ApiError) || error.status >= 500)
        ? "Confirmation interrupted. Check recent tests before trying again. A supplier may already have received the job."
        : message(error));
    } finally { running.current = false; setBusy(false); }
  }

  const back = <Link className={s.back} href="/account/admin"><ArrowLeft size={15} /> Owner Admin Center</Link>;
  if (blocked) return <section className={s.page}>{back}<p role="alert">Only the configured platform owner can view this page.</p></section>;
  if (!data) return <section className={s.page}>{back}<p role="status">{loadError || "Checking owner access…"}</p></section>;
  const models = data.models.map(m => input.action ? {...m, resolution:"1080p", perSecond:m.actionPerSecond ?? m.perSecond} : m);
  const options = models.filter(m => m.configured);
  const chosen = options.filter(m => input.models.includes(m.id));
  const all = chosen.length === options.length;
  const estimate = chosen.reduce((total, m) => total + m.perSecond * input.seconds, 0);
  const run = data.runs.find(x => x.id === selected) ?? data.runs[0];
  const providers = Array.from(new Set(data.models.map(m => m.provider)));
  // Keep the whole draft on paste. HTML maxLength silently clips text and counts UTF-16 units.
  const limit = data.maxPromptCharacters ?? 5000;
  const count = Array.from(input.prompt + (track ? "\n" + track.direction : "")).length;
  const over = count - limit;
  const incompatible = chosen.filter(m => m.promptLimit === 0 || count > (m.promptLimit ?? limit));
  const flags = input.prompt.includes("--");
  const invalid = over > 0 || incompatible.length > 0 || flags;
  const advise = !invalid && chosen.some(m => m.provider === "BytePlus") && seedanceGuidance(input.prompt);
  const allow = !data.paused && !!chosen.length && chosen.length === input.models.length && !!input.prompt.trim()
    && !invalid && !loadError && !loadingTracks && (!input.action || !!track);
  const pending = data.runs.filter(r => r.clips.some(activeClip)).length;

  return <main lang="en" dir="ltr" className={s.page}>
    {back}
    <header className={s.hero}>
      <div><span className={s.tag}><LockKeyhole size={13} /> Owner only</span>
        <h1>AI Model Testing Center</h1>
        <p>Compare one prompt across video models. Estimates use regular provider rates before discounts. Customer settings stay unchanged.</p>
      </div>
      <div className={s.budget}>
        <span>Test reservations today · UTC</span>
        <strong>{usd(data.reserved)} <small>of {usd(data.budget)}</small></strong>
        <progress aria-label="Daily reservations" value={Math.min(data.reserved, data.budget)} max={data.budget || 1} />
        <span>Internal limit · separate from provider balances</span>
      </div>
    </header>
    {loadError && <p className={s.alert} role="alert">{loadError}</p>}
    {data.paused && <p className={s.alert} role="alert">Video generation is paused in Provider selection. Saved results remain available.</p>}
    {data.soraniReady && <SoraniTestPanel disabled={data.paused || !!loadError || busy || !!offer || !!retry}
      model={data.models.find(m => m.id === "magi-2")} onDenied={() => setBlocked(true)}
      onRecorded={id => {
        setSelected(id);
        setBlind(false);
        reload();
        results.current?.scrollIntoView?.({ block: "start" });
      }} />}
    <section aria-label="New video comparison" className={s.panel}>
      {retry && <div className={s.notice}>
        <strong>Paid retry · {retry.title} only</strong>
        <span>Paste the exact prompt for {retry.promptId}. We’ll verify it before quoting. The original comparison stays saved.</span>
        <button type="button" className={s.text} disabled={busy} onClick={() => { setRetry(undefined); edit({ models: [] }); }}>
          Cancel retry
        </button>
      </div>}
      {!retry && <details className={s.chase}>
        <summary>Action comparison · approved voices and car chase effects</summary>
        <p>Open a 10-second Quick Movie script. Use the same voice for Dilan in every test. Preview, approve and select each recording, then return here before rendering any video.</p>
        <div className={s.actions}>
          <Link className={s.primary} target="_blank" rel="noopener" href="/create/movie?chase=mixed">All three languages ↗</Link>
          {chaseScripts.map(script => <Link key={script.code} className={s.secondary} target="_blank" rel="noopener"
            href={"/create/movie?chase="+script.code}>{script.label} ↗</Link>)}
          <button type="button" className={s.secondary} onClick={() => void loadTracks()} disabled={loadingTracks || busy || !!offer}>
            {loadingTracks ? "Loading…" : "Load approved recordings"}</button>
        </div>
        {tracks?.length === 0 && <small>No approved recordings found in your last 20 ten-second voice projects.</small>}
        {!!tracks?.length && <label>Approved Quick Movie
          <select value={track?.id ?? ""} disabled={busy || !!offer || loadingTracks} onChange={e=>{
            const choice=tracks.find(t=>t.id===e.target.value);
            edit(choice ? {prompt:pursuit, seconds:10, audio:false, models:options.map(m=>m.id),
              action:{movieId:choice.id,revision:choice.revision}} : {action:undefined});
          }}>
            <option value="">Text only</option>
            {tracks.map(t=><option key={t.id} value={t.id}>{t.title} · {t.revision.slice(0,6)}</option>)}
          </select>
        </label>}
        {track && <>
          <p dir="auto" className={s.script}>{track.direction}</p>
          <small>Each model receives the visual prompt and timed script. MAGI-2 also receives the approved recording. Taslim checks lip timing and mixes the same voice with footsteps, engine, braking and gate impact on every clip. No new voice charge.</small>
        </>}
      </details>}
      <fieldset disabled={busy || !!offer} className={s.setup}>
        <div className={s.column}>
          <div className={s.row}><h2><label htmlFor="video-prompt">Video prompt</label></h2>
            <div className={s.actions}>
              {!retry && !track && <button className={s.text} type="button" onClick={() => edit({ prompt: example })}>Use action example</button>}
              <button className={s.text} type="button" aria-expanded={expanded} aria-controls="video-prompt"
                onClick={() => setExpanded(v => !v)}>{expanded ? "Collapse" : "Expand"}</button>
            </div>
          </div>
          <textarea id="video-prompt" dir="auto" rows={expanded ? 24 : 10} value={input.prompt}
            aria-invalid={invalid} aria-describedby={invalid ? "prompt-count prompt-error" : "prompt-count"}
            onChange={e => edit({ prompt: e.target.value })} placeholder="Describe the action, camera movement and lighting…" />
          <div className={s.row}><small>{track ? "Voice and effects · 1080p" : "Text only"} · one clip per model</small>
            <small id="prompt-count">{formatCount(count)} / {formatCount(limit)} characters</small></div>
          {invalid && <div id="prompt-error" className={s.alert} role="alert">
            {over > 0 && <span>Full draft kept. Remove {formatCount(over)} {over === 1 ? "character" : "characters"} before reviewing costs.</span>}
            {incompatible.filter(m => (m.promptLimit ?? limit) < limit).map(m =>
              <span key={m.id}>{m.name} · {m.promptLimit === 0 ? "Check the configured prompt limit or deselect this model."
                : "Limit of " + formatCount(m.promptLimit!) + " characters. Shorten the prompt or deselect this model."}</span>)}
            {flags && <span>Remove double hyphen flags. Choose settings below.</span>}
          </div>}
          {advise && <small role="status">Seedance recommends up to 1,000 English words or 500 Chinese characters. Longer prompts may lose detail. You can still continue.</small>}
          <fieldset disabled={!!retry || !!track} className={s.options}>
            <label>Length<select value={input.seconds} onChange={e => edit({ seconds: Number(e.target.value) })}>
              {[5,8,10].map(x => <option key={x} value={x}>{x} seconds</option>)}</select></label>
            <label>Frame<select value={input.ratio} onChange={e => edit({ ratio: e.target.value })}>
              <option>16:9</option><option>9:16</option></select></label>
            <label>{track ? "Provider audio" : "Audio"}<select value={input.audio ? "on" : "off"} onChange={e => edit({ audio: e.target.value === "on" })}>
              <option value="on">On</option><option value="off">Off</option></select></label>
          </fieldset>
          <small>Each selected provider receives this prompt. History keeps a prompt ID, so save the text separately if you want to reuse it.</small>
        </div>
        <fieldset disabled={!!retry} className={s.column}>
          <div className={s.row}><h2>Models · {chosen.length} selected</h2>
            <button className={s.text} type="button" disabled={!options.length}
              onClick={() => edit({ models: all ? [] : options.map(x => x.id) })}>{all ? "Clear all" : "Select all"}</button>
          </div>
          {providers.map(provider => <div key={provider}>
            <div className={s.provider}>{provider}{provider === "Sand AI" ? " · Real-time, billed separately" : " · Seedance"}</div>
            <div className={s.grid}>
              {models.filter(m => m.provider === provider).map(model => {
                const checked = input.models.includes(model.id);
                return <label key={model.id} className={s.choice} data-checked={checked}>
                  <input type="checkbox" disabled={!model.configured} checked={checked}
                    onChange={() => edit({ models: checked ? input.models.filter(x => x !== model.id) : [...input.models, model.id] })} />
                  <span>{model.name}<small>{model.configured ? model.resolution + " · " + usd(model.perSecond * input.seconds) : "Unavailable"}</small></span>
                </label>;
              })}
            </div>
          </div>)}
        </fieldset>
      </fieldset>
      {offer && <section className={s.offer} aria-label="Paid confirmation">
        <h3>{retry ? "One new paid render · " + retry.title : "Review supplier charges"}</h3>
        {retry && <small>This will create a new clip at an additional cost. The original job may also be billed.</small>}
        {providers.map(provider => {
          const lines = offer.charges.filter(c => chosen.some(m => m.id === c.id && m.provider === provider));
          return lines.length ? <div className={s.row} key={provider}>
            <span>{provider} · {lines.length} {lines.length === 1 ? "clip" : "clips"}</span>
            <strong>{usd(lines.reduce((n,c) => n + c.estimate, 0))}</strong></div> : null;
        })}
        <small>Confirming sends paid requests. BytePlus may continue billing after prepaid funds run out. Sand AI uses its own balance.
          The daily budget reserves {usd(offer.charges.reduce((n,c) => n + c.reserve, 0))}, including a 10% BytePlus buffer rounded up per clip.
          Final bills can vary. Quote expires at {new Date(offer.expiresUtc).toLocaleTimeString()}.</small>
      </section>}
      <div className={s.footer}>
        <div><small>Estimated provider cost</small><strong>{usd(offer ? offer.charges.reduce((n,c) => n + c.estimate, 0) : estimate)}</strong></div>
        <div className={s.actions}>
          {offer && <button className={s.secondary} disabled={busy} onClick={() => setOffer(undefined)}>Back to editing</button>}
          <button className={s.primary} disabled={!allow || busy} onClick={() => void submit()}>
            {busy ? (offer ? "Submitting…" : "Checking…") : offer ? (retry ? "Confirm paid retry" : "Confirm paid test") : (retry ? "Review retry cost" : "Review costs")}
            {offer ? <Check size={17} /> : <ArrowRight size={17} />}
          </button>
        </div>
      </div>
      {notice && <p className={s.notice} role="status">{notice}</p>}
    </section>
    <section aria-labelledby="results-title" ref={results} className={s.results}>
      <div className={s.row}>
        <h2 id="results-title">Comparisons {pending > 0 && <small> · {pending} in progress</small>}</h2>
        <div className={s.actions}>
          {run && <select aria-label="Recent tests" value={run.id} onChange={e => setSelected(e.target.value)}>
            {data.runs.map(item => <option key={item.id} value={item.id}>{new Date(item.startedAt).toLocaleString()} · {!blind && item.clips[0]?.voice ? item.clips[0].voice : item.clips.length === 1 ? "1 clip" : item.clips.length + " clips"} · {item.promptId}</option>)}
          </select>}
          <button className={s.secondary} onClick={reload}><RefreshCw size={15} /> Refresh</button>
        </div>
      </div>
      {!run ? <div className={s.empty}><Clapperboard size={34} /><h3>Your clips will appear here</h3>
        <p>Choose a prompt and models above. Reviewing costs is free.</p></div> :
        <>
          <div className={s.row}>
            <p>{run.seconds}s · {run.ratio} · {run.action ? "Action · voice and effects" : run.audio ? "Audio on" : "Audio off"} · Prompt {run.promptId}</p>
            <div className={s.actions}>
              {!blind && <label>Markup % <input type="number" min={0} max={1000} value={markup}
                onChange={e => setMarkup(Math.max(0, Math.min(1000, Number(e.target.value) || 0)))} /></label>}
              <button className={s.secondary} aria-pressed={blind} onClick={() => setBlind(!blind)}>
                {blind ? <Eye size={16} /> : <EyeOff size={16} />}{blind ? "Reveal models" : "Blind review"}
              </button>
            </div>
          </div>
          <ModelTestResults key={run.id} run={run} models={data.models} blind={blind} markup={markup} reload={reload}
            retryDisabled={busy || !!offer || !!retry || data.paused || !!loadError}
            prepareRetry={(clip, title) => {
              setRetry({ clipId: clip.id, title, promptId: run.promptId });
              edit({ action: undefined, models: [clip.modelKey], seconds: run.seconds, ratio: run.ratio, audio: run.audio });
              const prompt = document.getElementById("video-prompt");
              prompt?.focus({ preventScroll: true });
              prompt?.closest("section")?.scrollIntoView?.({ block: "start" });
            }} />
        </>}
    </section>
  </main>;
}
