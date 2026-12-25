"use client";

import { useEffect, useRef, useState } from "react";
import { ApiError } from "@/lib/api";
import { modelTests, usd, type Offer, type SoraniPreview, type SoraniVoice, type VideoInput, type VideoModel } from "@/lib/modelTests";
import s from "./ModelTestingCenter.module.css";

const direction = (voice: SoraniVoice, seconds: number, duration?: number) =>
  `One continuous ${seconds}-second photorealistic close-up of a fictional 30-year-old Kurdish ${voice === "Zana" ? "man" : "woman"} from Erbil in a quiet apartment. Static eye-level camera, soft natural daylight, face centered, lips and teeth sharp. The person on camera speaks exactly the Sorani dialogue in the supplied audio reference once. ${duration ? `Start the ${duration.toFixed(2)}-second recording at the beginning of the shot and follow it at normal speed. ` : ""}Start with the very first word. Speak every phrase in order. During a pause, relax your mouth and wait for the voice to resume. Keep the reference voice, words, pronunciation, pace and pauses. Synchronize the lips and jaw with the recording from the first sound to the final syllable. Look into the camera. After the last word, stop talking, smile gently and listen silently for the rest of the shot. Keep the face and teeth consistent. No other speakers, music, narration, subtitles, text or cuts.`;

function PreviewAudio({ preview }: { preview: SoraniPreview }) {
  const player = useRef<HTMLAudioElement>(null);
  useEffect(() => {
    const audio = player.current!;
    const wav = Uint8Array.from(atob(preview.track.wav), ch => ch.charCodeAt(0));
    const url = URL.createObjectURL(new Blob([wav], { type: "audio/wav" }));
    audio.src = url;
    return () => { audio.pause(); audio.removeAttribute("src"); URL.revokeObjectURL(url); };
  }, [preview]);
  return <audio ref={player} controls className={s.speech} aria-label={preview.track.voice + " preview"} />;
}

export function SoraniTestPanel({ model, disabled, onRecorded, onDenied }: {
  model?: VideoModel; disabled: boolean; onRecorded: (id: string) => void; onDenied: () => void;
}) {
  const [voice, setVoice] = useState<SoraniVoice>("Zana");
  const [dialogue, setDialogue] = useState("ئەمڕۆ کاتت هەیە؟ با پێکەوە بچین بۆ بازاڕ.");
  const [tracks, setTracks] = useState<Partial<Record<SoraniVoice, SoraniPreview>>>({});
  const [directions, setDirections] = useState<Partial<Record<SoraniVoice, string>>>({});
  const [seconds, setSeconds] = useState(5);
  const [offer, setOffer] = useState<Offer>();
  const [busy, setBusy] = useState(false);
  const [message, setMessage] = useState("");
  const running = useRef(false);
  const preview = tracks[voice];
  const prompt = directions[voice] ?? direction(voice, seconds, preview?.duration);
  const locked = busy || disabled || !model?.configured;
  const canPreview = !!dialogue.trim() && dialogue.length <= 500 && !/\[|\]/.test(dialogue);
  const canReview = preview && preview.duration <= seconds && !!prompt.trim()
    && !prompt.includes("--") && Array.from(prompt).length <= (model?.promptLimit ?? 5000);

  async function submit(action: "preview" | "quote" | "confirm") {
    if (running.current || locked) return;
    running.current = true;
    setBusy(true);
    setMessage("");
    try {
      if (action === "preview") {
        if (!canPreview || offer) return;
        const prepared = await modelTests.previewSorani(voice, dialogue);
        if (prepared.track.voice !== voice) throw new Error();
        setTracks(prev => ({ ...prev, [voice]: prepared }));
        return;
      }
      if (!canReview || !preview) return;
      const input: VideoInput = { prompt, seconds, audio: true, ratio: "16:9", models: ["magi-2"], sorani: preview.track };
      if (action === "quote") {
        const quote = await modelTests.quote(input);
        if (quote.charges.length !== 1 || quote.charges[0].id !== "magi-2") throw new Error();
        setOffer(quote);
      } else if (offer) {
        const result = await modelTests.confirm(input, offer.token);
        setOffer(undefined);
        setTracks(prev => ({ ...prev, [voice]: undefined }));
        setMessage(voice + " test recorded. Method 2 runs automatically after rendering. See Comparisons.");
        onRecorded(result.id);
      }
    } catch (e) {
      if (e instanceof ApiError && [401,403].includes(e.status)) onDenied();
      setOffer(undefined);
      if (action === "confirm" && offer) {
        setTracks(prev => ({ ...prev, [voice]: undefined }));
        onRecorded(offer.id);
        setMessage("Confirmation interrupted. Check recent tests before any new submission.");
      } else setMessage(e instanceof ApiError ? e.message : "Could not prepare this test. No video submitted.");
    } finally { setBusy(false); running.current = false; }
  }

  return <details className={s.panel + " " + s.sorani}>
    <summary>Sorani audio reference · MAGI-2
      <small>KurdishTTS V6 · Zana and Bahar · Automatic Method 2 timing</small></summary>
    <fieldset disabled={locked || !!offer} className={s.setup}>
      <div className={s.column}>
        <h2><label htmlFor="sorani-dialogue">Spoken dialogue</label></h2>
        <textarea id="sorani-dialogue" rows={3} dir="rtl" lang="ckb" value={dialogue} onChange={e => {
          setDialogue(e.target.value); setTracks({}); setMessage("");
        }} />
        <small>{dialogue.length} / 500 · Plain Sorani text without bracket tags</small>
        <div className={s.grid}>
          {(["Zana", "Bahar"] as const).map(v => <button key={v} className={v === voice ? s.primary : s.secondary}
            aria-pressed={voice === v} type="button" onClick={() => { setVoice(v); setMessage(""); }}>{v}</button>)}
        </div>
        <button type="button" className={s.secondary} disabled={!canPreview}
          onClick={() => void submit("preview")}>{preview ? "New preview" : "Preview " + voice}</button>
        <small>Preview sends this line to KurdishTTS and uses your character allowance. No video charge.</small>
        {preview && <><PreviewAudio preview={preview} />
          <small>{voice} · {preview.duration.toFixed(2)}s · Preview valid for 30 minutes</small>
          {preview.duration > seconds && <p className={s.alert} role="alert">Choose a longer clip or shorten the dialogue.</p>}</>}
      </div>
      <div className={s.column}>
        <div className={s.row}><h2><label htmlFor="sorani-visual">Visual direction</label></h2>
          <button type="button" className={s.text} onClick={() => setDirections(prev => ({ ...prev, [voice]: undefined }))}>Reset direction</button></div>
        <textarea id="sorani-visual" rows={8} dir="auto" value={prompt} onChange={e => setDirections({ ...directions, [voice]: e.target.value })} />
        <div className={s.row}><label>Clip length <select value={seconds} onChange={e => setSeconds(Number(e.target.value))}>
          {[5,8,10].map(n => <option key={n} value={n}>{n} seconds</option>)}</select></label><small>16:9 · Audio on</small></div>
        <small>Sand AI receives the direction and this WAV when you confirm one 1080p render.</small>
        <div className={s.timingInfo}>
          <strong>Method 2 · Automatic</strong>
          <small>TaslimAI fits the video to your KurdishTTS voice. If only the ending matches, you’ll see a partial preview in Comparisons. No second render or Sync Labs charge.</small>
        </div>
      </div>
    </fieldset>
    {offer && <div className={s.offer}><strong>{voice} · One paid MAGI-2 render · {usd(offer.charges[0].estimate)}</strong>
      <p>One request to Sand AI. No automatic retries. Quote expires at {new Date(offer.expiresUtc).toLocaleTimeString()}.</p></div>}
    <div className={s.footer}>
      <div><small>Video estimate</small><strong>{model && usd(seconds * model.perSecond)}</strong></div>
      <div className={s.actions}>
        {offer && <button type="button" className={s.secondary} disabled={busy} onClick={() => setOffer(undefined)}>Edit test</button>}
        <button type="button" className={s.primary} disabled={locked || !canReview}
          onClick={() => void submit(offer ? "confirm" : "quote")}>{busy ? "Working…" : offer ? "Confirm paid " + voice + " test" : "Review " + voice + " cost"}</button>
      </div>
    </div>
    {message && <p className={s.notice} role="status">{message}</p>}
  </details>;
}
