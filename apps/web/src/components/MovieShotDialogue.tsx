"use client";

import { movieShotLabel } from "@/lib/movieShotTitle";
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { api, type ShotSpeech, type MovieCastVoiceCatalog, type MovieDialogueLine, type MovieProject, type MovieShot } from "@/lib/api";
import { useLocale } from "./LocaleProvider";
import { savedVoiceLabel } from "./movieSoundLabels";
import { movieDialogueLabel } from "@/lib/movieDialogueLabels";
import { assetFileUrl } from "@/lib/apiBase";
import { MovieVoicedPreview } from "./MovieVoicedPreview";
import { ChevronDown } from "lucide-react";
import style from "./MovieSpeech.module.css";
import picker from "./MovieDialogueRoom.module.css";

function useLabels() {
  const { locale } = useLocale();
  return useCallback((key: Parameters<typeof movieDialogueLabel>[1]) => movieDialogueLabel(locale, key), [locale]);
}

export function MovieDialogueRoom({ movie }: { movie: MovieProject }) {
  const label = useLabels();
  const [sceneId, setScene] = useState("");
  const [shotId, setShot] = useState("");
  const scene = movie.scenes.find(s => s.id === sceneId) ?? movie.scenes[0];
  const shot = scene?.shots.find(s => s.id === shotId) ?? scene?.shots[0];
  if (!scene) return null;
  return <section className="movie-workspace-section">
    <h3>{label("room")}</h3>
    <div className={picker.selectors}>
      <label className={picker.scene}>{label("scene")}
        <select value={scene.id} onChange={e => { setScene(e.target.value); setShot(""); }}>
          {movie.scenes.map(s => <option key={s.id} value={s.id}>{s.sequence} · {s.title}</option>)}
        </select>
      </label>
      {shot && <ShotPicker key={scene.id} shots={scene.shots} selected={shot} onSelect={setShot} />}
    </div>
    {shot && <MovieShotDialogue key={shot.id} movie={movie} shot={shot} />}
  </section>;
}

function ShotPicker({ shots, selected, onSelect }: { shots: MovieShot[]; selected: MovieShot; onSelect: (id: string) => void }) {
  const label = useLabels();
  const disclosure = useRef<HTMLDetailsElement>(null);
  const trigger = useRef<HTMLElement>(null);
  function close() {
    if (disclosure.current) disclosure.current.open = false;
    trigger.current?.focus();
  }
  function shotText(shot: MovieShot) {
    return <bdi>{movieShotLabel(shot, label("shot"))}</bdi>;
  }
  return <details ref={disclosure} className={picker.shots} onKeyDown={e => {
    if (e.key === "Escape" && e.currentTarget.open) { e.preventDefault(); close(); }
  }}>
    <summary ref={trigger}>
      <span className={picker.shotText}>{shotText(selected)}</span>
      <ChevronDown size={16} aria-hidden="true" />
    </summary>
    <div className={picker.options} role="group" aria-label={label("shot")} onKeyDown={e => {
      const button = e.target;
      if (!(button instanceof HTMLButtonElement)) return;
      const group = e.currentTarget;
      const target = {
        ArrowDown: button.nextElementSibling ?? button,
        ArrowUp: button.previousElementSibling ?? button,
        Home: group.firstElementChild,
        End: group.lastElementChild,
      }[e.key];
      if (target instanceof HTMLButtonElement) {
        e.preventDefault();
        target.focus();
      }
    }}>
      {shots.map(shot => <button key={shot.id} type="button" aria-current={shot.id === selected.id ? "true" : undefined}
        className={picker.shotText} onClick={() => { onSelect(shot.id); close(); }}>{shotText(shot)}</button>)}
    </div>
  </details>;
}

export function MovieShotDialogue({ movie, shot, picture }: { movie: MovieProject; shot: MovieShot; picture?: string | null }) {
  const label = useLabels();
  const [open, setOpen] = useState(false);
  const scripted = Boolean(shot.dialogue || shot.narration);
  const previewAsset = picture ?? shot.takes?.find(t => t.selectedAt)?.assetId;
  return <details className={picker.panel} onToggle={e => setOpen(e.currentTarget.open)}>
    <summary className={picker.panelHeading}>
      <span className={picker.panelTitle}>{label("panel")}</span>
      {scripted && <span className={picker.badge}>{label("scripted")}</span>}
      <ChevronDown size={18} aria-hidden="true" />
      {previewAsset && scripted && <small className={picker.pictureNote}>{label("picture")}</small>}
    </summary>
    {open && <DialogueEditor key={shot.id} movie={movie} shot={shot} picture={previewAsset} />}
  </details>;
}

function initialLine(shot: MovieShot) {
  const script = (shot.dialogue || shot.narration || "").trim();
  const match = /^([^«“"]{0,160}):\s*[«“"]([^«»“”"]+)[»”"]\s*$/u.exec(script);
  return { text: match?.[2] || script, notes: match?.[1] || "" };
}

export function DialogueEditor({ movie, shot, picture, onReady, canRecord=true }: {
  movie: MovieProject; shot: MovieShot; picture?: string | null;
  onReady?:(ready:boolean)=>void; canRecord?:boolean;
}) {
  const quick = movie.mode === "Quick";
  const label = useLabels();
  const { locale, languagePackId } = useLocale();
  const languageNames = useMemo(() => new Intl.DisplayNames(locale === "ku" ? "ckb" : locale, { type: "language" }), [locale]);
  const seed = quick ? {text:"",notes:""} : initialLine(shot);
  const [text, setText] = useState(seed.text);
  const [notes, setNotes] = useState(seed.notes);
  const [character, setCharacter] = useState("");
  const [lang, setLang] = useState(({ arabic: "ar", english: "en", chinese: "zh", kurdish: "ckb", ku: "ckb" } as Record<string, string>)[movie.language.toLowerCase()] ?? movie.language.split("-")[0].toLowerCase());
  const [start, setStart] = useState(0);
  const [end, setEnd] = useState(shot.durationSeconds || 5);
  const [catalog, setCatalog] = useState<MovieCastVoiceCatalog>();
  const [speech, setSpeech] = useState<ShotSpeech>();
  const [heard, setHeard] = useState<Set<string>>(new Set());
  const [archive, setArchive] = useState("");
  const [lines, setLines] = useState<MovieDialogueLine[]>();
  const [error, setError] = useState("");
  const [busy, setBusy] = useState(false);
  const [quote, setQuote] = useState<{ line: string; usd: number; voice: string }>();
  const [revision, setRevision] = useState(0);
  const pendingSave = useRef({ signature: "", key: "" });
  const jobKeys = useRef(new Map<string, string>());
  const active = lines?.some(l => l.takes.some(t => ["Queued", "Running", "Planned"].includes(t.status)));
  useEffect(() => {
    let live = true;
    void api.getMovieCastVoices().then(c => { if (live) setCatalog(c); }).catch(e => { if (live) setError(String(e.message)); });
    return () => { live = false; };
  }, [label]);
  useEffect(() => {
    let live = true;
    let timer: ReturnType<typeof setTimeout>;
    async function refresh() {
      try {
        const result = await api.getMovieShotDialogue(shot.id);
        if (live) setLines(result);
        if (catalog?.languageNames) {
          const review = await api.shotSpeech(shot.id);
          if (live) setSpeech(review);
        }
      } catch (e) { if (live) setError(e instanceof Error ? e.message : label("loadError")); }
      if (live && active) timer = setTimeout(refresh, 3500);
    }
    void refresh();
    return () => { live = false; clearTimeout(timer); };
  }, [shot.id, shot.dialogue, shot.narration, revision, active, label, catalog, movie.characters]);

  useEffect(()=>{
    onReady?.(!!speech?.recorded && !speech.error && !busy && !active && !quote && !text.trim() && !archive && !error);
  }, [speech,busy,active,quote,text,archive,error,onReady]);

  const operate = async (action: () => Promise<void>) => {
    setBusy(true); setError("");
    if(quick) setSpeech(undefined);
    try { await action(); setRevision(i => i + 1); }
    catch (e) { setError(e instanceof Error ? e.message : label("failed")); }
    finally { setBusy(false); }
  };
  async function save() {
    const input = { movieCharacterId: character, speakerName: "", language: lang, text: text.trim(), startMilliseconds: Math.round(start * 1000), endMilliseconds: Math.round(end * 1000), deliveryNotes: notes.trim() };
    const signature = JSON.stringify(input);
    if (signature !== pendingSave.current.signature) pendingSave.current = { signature, key: crypto.randomUUID() };
    await api.addMovieShotDialogue(shot.id, { ...input, lineId: pendingSave.current.key });
    pendingSave.current = { signature: "", key: "" }; setText(""); setNotes("");
  }
  async function price(line: string) {
    const result = await api.quoteMovieDialogue(line);
    if (!result.estimatedUsd || !result.castVoiceId) throw new Error(label("noPrice"));
    setQuote({ line, usd: result.estimatedUsd, voice: result.castVoiceId });
  }
  async function generate(line: string, usd: number, voice: string) {
    const key = jobKeys.current.get(line) ?? crypto.randomUUID();
    jobKeys.current.set(line, key);
    await api.queueMovieDialogueTake(line, { maximumEstimatedUsd: usd, expectedCastVoiceId: voice }, key);
    jobKeys.current.delete(line); setQuote(undefined);
  }
  const assigned = (id: string | null) => {
    const voice = movie.characters.find(c => c.id === id)?.castVoiceId;
    return voice?.startsWith("private:") ? catalog?.privateVoices?.some(v => v.id === voice && v.status === "ready") : !!voice;
  };
  return <div className={picker.editor}>
    {!quick && <p className={picker.instructions}>{label("instructions")}</p>}
    {speech && <div className={style.review}>
      <strong>{speech.nativeApproved ? "Script approved" : speech.recorded ? "Approved voice takes selected" : "Review before rendering"}</strong>
      <p>{speech.error ?? (quick && speech.recorded ? "Your approved audio will be added to the final clip." : speech.recorded ? "Render uses a silent performance. Hear the approved recordings in the voiced preview and final export."
        : speech.nativeApproved ? "Keep sound on. Speech will be created with the video." : "Save a line, review the price and listen before approving it.")}</p>
      {!quick && speech.nativeOffer && <>
        <p><bdi>{speech.dialogue}</bdi> <bdi>{speech.narration}</bdi></p><small>{speech.direction}</small>
        <p>Automatic speech is included in the video price. You cannot preview or lock the voice before paying for the video.</p>
        <button type="button" className="movie-workspace-button is-secondary" disabled={busy}
          onClick={() => void operate(async () => { await api.approveNative(shot.id, speech.nativeOffer!, !speech.nativeApproved); })}>
          {speech.nativeApproved ? "Withdraw script approval" : "Approve this script for automatic speech"}</button>
      </>}
    </div>}
    {!quick && <>
    <div className={picker.fields}>
      <label>
        <span>{label("speaker")}</span>
        <select value={character} onChange={e => {
          setCharacter(e.target.value);
          const actor = movie.characters.find(c => c.id === e.target.value);
          setLang(actor?.speechLanguage || (({ arabic: "ar", english: "en", chinese: "zh", kurdish: "ckb", ku: "ckb" } as Record<string, string>)[movie.language.toLowerCase()] ?? movie.language.split("-")[0].toLowerCase()));
        }}>
          <option value="">{label("chooseActor")}</option>
          {movie.characters.map(c => <option value={c.id} key={c.id}>{c.name}</option>)}
        </select>
      </label>
      <label>
        <span>{label("language")}</span>
        <select value={lang} onChange={e => setLang(e.target.value)}>
          <option value="">{label("chooseLanguage")}</option>
          {(catalog?.languages ?? ["en", "ar"]).map(code =>
            <option key={code} value={code}>{catalog?.languageNames?.[code] ?? languageName(code, languageNames)}</option>)}
        </select>
      </label>
      <label>
        <span>{label("words")}</span>
        {movie.characters.filter(c => c.id === character && c.speechLanguage === lang && c.speechDialect).map(c =>
          <small key={c.id}>{c.speechDialect} · Check the accent in the preview</small>)}
        <textarea dir="auto" rows={3} value={text} onChange={e => setText(e.target.value)} />
      </label>
      <label>
        <span>{label("notes")}</span>
        <textarea dir="auto" rows={3} value={notes} onChange={e => setNotes(e.target.value)} />
      </label>
      <label>
        <span>{label("start")}</span>
        <input type="number" step="0.001" min="0" value={start} onChange={e => setStart(e.target.valueAsNumber)} />
      </label>
      <label>
        <span>{label("end")}</span>
        <input type="number" step="0.001" min="0" max={shot.durationSeconds || undefined} value={end} onChange={e => setEnd(e.target.valueAsNumber)} />
      </label>
    </div>
    <button type="button" className="movie-workspace-button is-primary" disabled={busy || !catalog?.languages.includes(lang) || !character || !text.trim() || !(start >= 0 && end > start) || (!!shot.durationSeconds && end > shot.durationSeconds)} onClick={() => void operate(save)}>{label("save")}</button>
    </>}
    {error && <p role="alert">{error} <button type="button" onClick={() => setRevision(i => i+1)}>{label("retry")}</button></p>}
    {!lines && <p role="status">{label("loading")}</p>}
    {lines?.map(l => <section key={l.id} className={picker.line}>
      <header className={picker.lineMeta}>
        <strong><bdi>{l.speakerName}</bdi></strong>
        <bdi dir="ltr">{l.startMilliseconds / 1000}–{l.endMilliseconds / 1000}s</bdi>
      </header>
      <p dir="auto" className={picker.spokenText}>{l.text}</p>
      <small>{catalog?.languageNames?.[l.language] ?? languageName(l.language, languageNames)}</small>
      {catalog?.languageNames && !l.movieClipId && !quick && <button type="button" className="movie-workspace-button is-secondary"
        disabled={busy || active} onClick={() => {
          if (archive !== l.id) { setArchive(l.id); return; }
          void operate(async () => {
            await api.archiveShotLine(shot.id, l.id);
            setArchive(""); setQuote(undefined);
          });
        }}>{archive === l.id ? "Confirm removal from this shot" : "Remove line"}</button>}
      {archive === l.id && <button type="button" onClick={() => setArchive("")}>{label("cancel")}</button>}
      {l.takes.map(t => <div key={t.id} className={picker.take}>
        <span>{t.label} · {l.selectedTakeId===t.id ? "Selected for video" : t.status}</span>
        {t.assetId && <audio controls preload="none" onEnded={() => setHeard(old => new Set([...old, t.id]))} src={assetFileUrl(t.assetId, true)} aria-label={l.speakerName + " " + t.label} />}
        {t.status === "Succeeded" && !heard.has(t.id) && <small>Listen to the complete take to enable approval.</small>}
        {t.status === "Succeeded" && <button type="button" className="movie-workspace-button is-secondary" disabled={busy || !heard.has(t.id)} onClick={() => void operate(async () => { await api.approveMovieDialogueTake(t.id, { decision: "Approved" }); })}>{label("approve")}</button>}
        {t.status === "Approved" && l.selectedTakeId !== t.id && <button type="button" className="movie-workspace-button is-secondary" disabled={busy} onClick={() => void operate(async () => { await api.selectMovieDialogueTake(t.id); })}>{label("select")} · Use for video</button>}
      </div>)}
      {!assigned(l.movieCharacterId) ? <p>{label("missing")}</p> : !catalog?.available ? <p>{label("down")}</p> :
        <div className={picker.actions}>
          {quote?.line === l.id ? <>
            <button type="button" className="movie-workspace-button is-primary" disabled={busy || !canRecord} onClick={() => void operate(() => generate(l.id, quote.usd, quote.voice))}>{label("confirm")} · {catalog.voices.find(v => v.id === quote.voice)?.label ?? catalog.privateVoices?.find(v => v.id === quote.voice)?.label ?? savedVoiceLabel(languagePackId ?? locale)} · USD {quote.usd}</button>
            <button type="button" className="movie-workspace-button is-secondary" disabled={busy} onClick={() => setQuote(undefined)}>{label("cancel")}</button>
          </> : <button type="button" className="movie-workspace-button is-secondary" disabled={busy || !canRecord || l.takes.some(t => ["Queued", "Running", "Planned"].includes(t.status))} onClick={() => void operate(() => price(l.id))}>{label("price")}</button>}
        </div>}
    </section>)}
    {picture && lines?.some(l => l.selectedTakeId) && <MovieVoicedPreview picture={picture} lines={lines} />}
  </div>;
}

function languageName(code: string, names: Intl.DisplayNames) {
  try { return names.of(code) ?? code; }
  catch { return code; }
}
