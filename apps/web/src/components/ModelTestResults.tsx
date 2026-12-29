"use client";

import { useRef, useState } from "react";
import { Download, Film, Pause, Play } from "lucide-react";
import { ModelTestReceipt } from "./ModelTestReceipt";
import { activeClip, economics, modelTests, usd, type Clip, type Comparison, type Review, type VideoModel } from "@/lib/modelTests";
import s from "./ModelTestingCenter.module.css";

const phases: Record<string,string> = {
  submitting: "Sending request", queued: "Queued", rendering: "Generating", saving: "Saving private copy",
  ready: "Ready", failed: "Stopped",
};
const errors: Record<string,string> = {
  unknown: "Outcome uncertain. Check the provider dashboard before paying for another attempt.",
  reference: "Audio upload failed. No video generation was submitted.",
  paused: "Paused before submission.", rejected: "Provider rejected the request. Check model access and prompt.",
  access: "Check this provider’s key and model permissions.", balance: "Check the provider’s available funds.",
  limited: "Provider request limit reached.", generation: "Provider stopped generation.",
  poll: "Checking status again shortly. No new generation will be sent.",
  transfer: "Retrying the private download. No new generation will be sent.",
};

function Remix({ id, reload }: { id: string; reload: () => void }) {
  const [busy,setBusy]=useState(false);
  const [failed,setFailed]=useState(false);
  async function mix() {
    setBusy(true);
    setFailed(false);
    try { await modelTests.remix(id); reload(); }
    catch { setFailed(true); }
    finally { setBusy(false); }
  }
  return <>
    <button type="button" className={s.secondary} disabled={busy} onClick={()=>void mix()}>
      {busy ? "Mixing…" : "Retry local mix · free"}
    </button>
    {failed && <small role="alert">Mix unavailable. The original clip is saved.</small>}
  </>;
}

function SoraniPlayer({ clip, title, reload }: { clip: Clip; title: string; reload: () => void }) {
  const [original, setOriginal] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState(false);
  const [outcome, setOutcome] = useState<Clip["timing"]>();
  const status = outcome ?? clip.timing;
  const partial = status === "partial";
  const ready = status === "ready" || partial;
  const timed = ready && !original;
  const pending = useRef(false);

  async function prepare() {
    if (pending.current) return;
    pending.current = true;
    setBusy(true);
    setError(false);
    try {
      const { timing } = await modelTests.prepareTiming(clip.id);
      setOutcome(timing);
      setOriginal(false);
      reload();
    } catch {
      setError(true);
    } finally {
      pending.current = false;
      setBusy(false);
    }
  }

  return <div className={s.column}>
    {ready && <div className={s.versions} role="group" aria-label="Playback version">
      <button type="button" aria-pressed={timed} onClick={() => setOriginal(false)}>Method 2</button>
      <button type="button" aria-pressed={!timed} onClick={() => setOriginal(true)}>MAGI-2 original</button>
    </div>}
    {partial && <div className={s.timingInfo} role="status">
      <strong>Method 2 · Partial match</strong>
      <small>Only the ending matched reliably. The preview keeps all the spoken words. Check the opening lip movements and any shortened pauses.</small>
    </div>}
    <video key={timed ? "timed" : "original"} aria-label={title + (timed ? " · Method 2" : " · Original")}
      src={timed ? modelTests.timed(clip.id) : modelTests.video(clip.id)}
      crossOrigin="use-credentials" controls playsInline preload="metadata"
      onError={() => { if (timed) { setOriginal(true); setError(true); } }} />
    {ready ? <div className={s.row}>
      <small>{timed ? "Original KurdishTTS voice · Adjusted frame timing" : "Original MAGI-2 picture and sound"}</small>
      <a className={s.text} href={modelTests.timed(clip.id, true)} download><Download size={16} /> {partial ? "Method 2 preview MP4" : "Method 2 MP4"}</a>
    </div> : <div className={s.timingInfo}>
      <strong>Method 2 · Original KurdishTTS voice</strong>
      <small role="status">{busy ? "Matching speech and frame timing…" :
        status === "review" ? "No reliable match. Method 2 could not align enough speech for a preview. Compare the original and the WAV below." :
        status === "unavailable" ? "Timing unavailable. Your original files are unchanged." :
        "Use the saved video and WAV. No new render or provider charge."}</small>
      <button className={s.secondary} type="button" disabled={busy} onClick={() => void prepare()}>
        {busy ? "Adjusting timing…" : status ? "Retry timing only" : "Apply Method 2"}
      </button>
    </div>}
    {error && <small role="alert">Could not load Method 2. Refresh to check the saved result. No new render was sent.</small>}
  </div>;
}

function Scorecard({ clip, audio, blind, reload }: { clip: Clip; audio: boolean; blind: boolean; reload: () => void }) {
  const [busy, setBusy] = useState(false);
  const [note, setNote] = useState("");
  const [marks, setMarks] = useState<Review>(clip.rating ?? { realism: 0, motion: 0, adherence: 0, audio: null, billedUsd: null });
  const fields = [
    ["realism","Realism"], ["motion","Motion"], ["adherence","Prompt match"], ["audio","Audio"],
  ] as const;
  async function save() {
    setBusy(true);
    try { await modelTests.review(clip.id, marks); setNote("Saved"); reload(); }
    catch { setNote("Could not save. Check your scores and try again."); }
    finally { setBusy(false); }
  }
  const scores = clip.rating && [clip.rating.realism,clip.rating.motion,clip.rating.adherence,clip.rating.audio ?? 0];
  return <details className={s.review}>
    <summary>{scores ? "Your score · " + (scores.reduce((a,b) => a + b, 0) / (scores[3] ? 4 : 3)).toFixed(1) + " / 5" : "Rate this clip"}</summary>
    <form onSubmit={e => { e.preventDefault(); void save(); }} onChange={() => setNote("")}>
      <div className={s.grid}>
        {fields.map(([key, label]) => key === "audio" && !audio ? null : <label key={key}>{label}
          <select required={key !== "audio"} value={marks[key] || ""} onChange={e =>
            setMarks({ ...marks, [key]: Number(e.target.value) || null })}>
            <option value="">{key === "audio" ? "Optional" : "Choose"}</option>
            {[1,2,3,4,5].map(n => <option value={n} key={n}>{n} / 5</option>)}
          </select>
        </label>)}
      </div>
      {!blind && <label>Actual bill in USD (optional)
        <input type="number" min={0} max={1000} step="any" placeholder="From provider statement"
          value={marks.billedUsd ?? ""} onChange={e => setMarks({ ...marks, billedUsd: e.target.value === "" ? null : Number(e.target.value) })} />
      </label>}
      <div className={s.row}><button type="submit" className={s.secondary} disabled={busy}>Save rating</button>
        <small role="status">{note}</small></div>
    </form>
  </details>;
}

export function ModelTestResults({ run, models, blind, markup, reload, retryDisabled, prepareRetry }: {
  retryDisabled: boolean; prepareRetry: (clip: Clip, title: string) => void;
  run: Comparison; models: VideoModel[]; blind: boolean; markup: number; reload: () => void;
}) {
  const gallery = useRef<HTMLDivElement>(null);
  const [syncNotice, setSyncNotice] = useState("");
  const ready = run.clips.filter(c => c.phase === "ready").length;
  function play(start: boolean) {
    setSyncNotice("");
    gallery.current?.querySelectorAll("video").forEach(video => {
      video.pause();
      if (start) {
        video.currentTime = 0;
        video.muted = true;
        void video.play().catch(() => setSyncNotice("Use the playback controls on each video if your browser blocks simultaneous playback."));
      }
    });
  }
  return <>
    <div className={s.row}>
      <small>{ready} of {run.clips.length} ready · Select a video’s volume control to hear its audio.</small>
      {ready > 1 && <div className={s.actions}>
        <button className={s.secondary} onClick={() => play(true)}><Play size={15} /> Play all muted</button>
        <button className={s.secondary} onClick={() => play(false)}><Pause size={15} /> Pause all</button>
      </div>}
    </div>
    {syncNotice && <p role="status">{syncNotice}</p>}
    <div ref={gallery} className={s.gallery} data-sorani={run.clips.length === 1 && !!run.clips[0].voice}>
      {run.clips.map((clip,i) => {
        const model = models.find(m => m.id === clip.modelKey);
        const title = blind ? "Clip " + String.fromCharCode(65 + i) : (model?.name ?? clip.modelKey) + (clip.voice ? " · " + clip.voice : "");
        const manual = clip.rating?.billedUsd ?? clip.statementUsd;
        const billed = clip.diagnostic?.billedUsd;
        const cost = manual ?? billed ?? clip.usageUsd ?? clip.charge.estimate;
        const { sale, profit, margin } = economics(cost, markup);
        return <article className={s.clip} key={clip.id} aria-label={title}>
          <div className={s.row}>
            <h3>{title}</h3><span className={s.badge} data-state={clip.phase}>
              {!blind && clip.voice && clip.phase === "ready" && clip.timing !== "ready" ?
                (clip.timing === "partial" ? "Preview ready" : "Original ready") : phases[clip.phase] ?? clip.phase}
            </span>
          </div>
          {clip.phase === "ready" && clip.voice && clip.modelKey === "magi-2" && !blind ?
            <SoraniPlayer clip={clip} title={title} reload={reload} /> :
            clip.phase === "ready" ?
            <video key={clip.timing} aria-label={title} src={modelTests.video(clip.id)} crossOrigin="use-credentials" controls playsInline preload="metadata" /> :
            clip.phase === "failed" && !blind ? null : <div className={s.placeholder}><Film size={28} /><strong>{phases[clip.phase]}</strong>
              {clip.error && <small>{errors[clip.error]}</small>}
              {!clip.error && activeClip(clip) && <small>Results update automatically.</small>}
            </div>}
          <div className={s.row}>
            <small>{!blind && model && (run.action ? "1080p" : model.resolution) + " · "}{clip.elapsedMs != null ? (clip.elapsedMs / 1000).toFixed(1) + "s elapsed" : "Waiting for result"}</small>
            {clip.phase === "ready" && <a href={modelTests.video(clip.id, true)} className={s.text} download><Download size={16} /> {clip.voice && !blind ? "Original MP4" : "MP4"}</a>}
          </div>
          {clip.voice && !blind && <div className={s.column}>
            <div className={s.row}><small>KurdishTTS V6 · Original Sorani reference</small>
              <a href={modelTests.reference(clip.id, true)} className={s.text} download>WAV</a></div>
            <audio aria-label={clip.voice + " reference"} className={s.speech} controls preload="metadata"
              crossOrigin="use-credentials" src={modelTests.reference(clip.id)} />
          </div>}
          {!blind && <>
            {clip.phase === "failed" || clip.phase === "ready" ? <ModelTestReceipt clip={clip}
              reload={reload} retryDisabled={retryDisabled || !model?.configured}
              fallback={errors[clip.error ?? ""] ?? "No failure details were recorded."}
              retry={() => prepareRetry(clip, title)} /> : null}
            {clip.phase !== "failed" && <dl className={s.metrics}>
              <div><dt>{manual != null ? "Billed · manual" : billed != null ? "Billed · provider" : clip.usageUsd != null ? "Usage × list rate" : "Estimate"}</dt><dd>{usd(cost)}</dd></div>
              <div><dt>Sale preview</dt><dd>{usd(sale)}</dd></div>
              <div><dt>Gross profit</dt><dd>{usd(profit)}</dd></div>
              <div><dt>Margin</dt><dd>{margin.toFixed(1)}%</dd></div>
            </dl>}
            {clip.phase !== "failed" && <small>{clip.tokens != null && clip.tokens.toLocaleString() + " tokens · "}Estimate {usd(clip.charge.estimate)} · Pricing simulation only</small>}
          </>}
          {run.action && clip.phase === "ready" && <small role="status">
            {clip.timing === "unavailable" ? "Mix failed. Original picture only. Do not repeat the paid render." :
              clip.timing === "adjusted" ? "Voice and effects · picture timing adjusted" : "Voice and effects · original picture timing"}
          </small>}
          {run.action && clip.phase === "ready" && clip.timing === "unavailable" && <Remix id={clip.id} reload={reload}/>}
          {clip.phase === "ready" && <Scorecard clip={clip} audio={run.audio || (!!run.action && clip.timing !== "unavailable")} blind={blind} reload={reload} />}
        </article>;
      })}
    </div>
  </>;
}
