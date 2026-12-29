"use client";
import { SupportLink } from "./SupportLink";

import { estimateMs, extractDialogue, suggestLines } from "@/lib/dialoguePlan";
import { inLanguage } from "./retail/copy";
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
  const { locale, languagePackId } = useLocale();
  return useCallback((key: Parameters<typeof movieDialogueLabel>[1]) => movieDialogueLabel(languagePackId === "zh-CN" ? "zh-CN" : locale, key), [locale,languagePackId]);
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
  const scripted = Boolean(shot.dialogue || shot.narration || extractDialogue(shot.description??"").length);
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

function shotScript(shot:MovieShot, movie:MovieProject) {
  const dialogue=extractDialogue(shot.dialogue??"",true);
  const narration=extractDialogue(shot.narration??"",true).map(l=>({...l,speaker:l.speaker||"Narrator"}));
  const lines=dialogue.length || narration.length?[...dialogue,...narration]:extractDialogue(shot.description??"");
  return suggestLines(lines,shot.durationSeconds||5,movie.language,shot.description??"");
}

export function DialogueEditor({ movie, shot, picture, onReady, canRecord=true, offerFirstPrice=false }: {
  movie: MovieProject; shot: MovieShot; picture?: string | null;
  onReady?:(ready:boolean)=>void; canRecord?:boolean; offerFirstPrice?:boolean;
}) {
  const quick = movie.mode === "Quick";
  const label = useLabels();
  const { locale, languagePackId } = useLocale();
  const copy = inLanguage(languagePackId ?? locale);
  const languageNames = useMemo(() => new Intl.DisplayNames(locale === "ku" ? "ckb" : locale, { type: "language" }), [locale]);
  const detected=useMemo(()=>quick?[]:shotScript(shot,movie),[quick,shot,movie]);
  const first=detected[0];
  const seed = {text:first?.text??"",notes:""};
  const castFor=(name:string)=>movie.characters.find(c=>c.name.toLowerCase()===name.split(",")[0].trim().toLowerCase());
  const actor=first && castFor(first.name);
  const [text, setText] = useState(seed.text);
  const [notes, setNotes] = useState(seed.notes);
  const [character, setCharacter] = useState(actor?.id??"");
  const [lang, setLang] = useState(actor?.speechLanguage || first?.language || (({ arabic: "ar", english: "en", chinese: "zh", kurdish: "ckb", ku: "ckb" } as Record<string, string>)[movie.language.toLowerCase()] ?? movie.language.split("-")[0].toLowerCase()));
  const [start, setStart] = useState(0);
  const [end, setEnd] = useState(first?first.endMilliseconds/1000:shot.durationSeconds || 5);
  const [catalog, setCatalog] = useState<MovieCastVoiceCatalog>();
  const [speech, setSpeech] = useState<ShotSpeech>();
  const [heard, setHeard] = useState<Set<string>>(new Set());
  const [archive, setArchive] = useState("");
  const [lines, setLines] = useState<MovieDialogueLine[]>();
  const [error, setError] = useState("");
  const [busy, setBusy] = useState(false);
  const [quote, setQuote] = useState<{ line: string; usd: number; voice: string }>();
  const [revision, setRevision] = useState(0);
  const [initialPrice, setInitialPrice] = useState(quick && offerFirstPrice);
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

  // Only a freshly submitted brief requests its first line price. Loading a
  // saved movie, retrying a read or cancelling never queues a recording.
  const firstId=lines?.[0]?.id;
  const showEstimate=initialPrice && canRecord && catalog?.available && firstId && !lines?.[0]?.takes.length;
  useEffect(()=>{
    if (!showEstimate || !firstId) return;
    let live=true;
    void api.quoteMovieDialogue(firstId).then(result=>{
      if (!live) return;
      if (!result.estimatedUsd || !result.castVoiceId) throw new Error(label("noPrice"));
      setQuote({line:firstId,usd:result.estimatedUsd,voice:result.castVoiceId});
    }).catch(e=>{if(live)setError(e instanceof Error ? e.message : label("failed"));})
      .finally(()=>{if(live)setInitialPrice(false);});
    return ()=>{live=false;};
  },[showEstimate,firstId,label]);

  const selected=!!lines?.length && lines.every(l=>l.selectedTakeId && l.takes.some(t=>t.id===l.selectedTakeId));
  useEffect(()=>{
    onReady?.(selected && !!speech?.recorded && !speech.error && !busy && !active && !quote && !text.trim() && !archive && !error);
  }, [selected,speech,busy,active,quote,text,archive,error,onReady]);

  const inFlight = useRef(false);
  const operate = async (action: () => Promise<void>) => {
    if (inFlight.current) return;
    inFlight.current = true;
    setBusy(true); setError("");
    if(quick) setSpeech(undefined);
    try { await action(); setRevision(i => i + 1); }
    catch (e) { setError(e instanceof Error ? e.message : label("failed")); }
    finally { inFlight.current = false; setBusy(false); }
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
    {speech && (!quick || speech.recorded || speech.error) && <div className={style.review}>
      <strong>{speech.recorded ? copy("Approved voice takes selected","تم اختيار التسجيلات المعتمدة","تۆمارە پەسەندکراوەکان هەڵبژێردران","已选用批准的录音") : copy("Review before rendering","راجع قبل الإنتاج","پێش بەرهەمهێنان بپشکنە","生成前复核")}</strong>
      <p>{speech.error ?? (quick && speech.recorded ? copy("Your approved audio will be added to the final clip.","سيُضاف الصوت المعتمد إلى المقطع النهائي.","دەنگی پەسەندکراو زیاد دەکرێت بۆ کلیپی کۆتایی.","最终视频将加入已批准的录音。") : speech.recorded ? copy("Hear your approved recordings in the voiced preview and final export.","استمع إلى تسجيلاتك المعتمدة في المعاينة والتصدير النهائي.","لە پێشبینین و دەرکردنی کۆتاییدا گوێ لە تۆمارە پەسەندکراوەکانت بگرە.","可在有声预览和最终导出时听到已批准的录音。")
        : copy("Save a line, review the price and listen before approving it.","احفظ الجملة وراجع السعر واستمع إليها قبل اعتمادها.","دێڕەکە پاشەکەوت بکە، نرخ بپشکنە و پێش پەسەندکردن گوێی لێ بگرە.","保存台词，核对价格，听完录音后再批准。"))}</p>
    </div>}
    {!quick && <>
    {detected.length>0 && <div className={style.review}>
      <strong>Lines from this shot</strong>
      <p>Choose a line to review its character and timing before saving.</p>
      {detected.map((l,i)=><button key={i} type="button" className="movie-workspace-button is-secondary" disabled={busy}
        onClick={()=>{
          const speaker=castFor(l.name);
          setCharacter(speaker?.id??"");setLang(speaker?.speechLanguage||l.language);
          setStart(l.startMilliseconds/1000);setEnd(l.endMilliseconds/1000);setText(l.text);setNotes("");
        }}>{i+1} · <bdi>{l.name}</bdi> · <bdi>{l.text}</bdi></button>)}
    </div>}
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
    {text.trim() && <small>Estimated speech · {estimateMs(text)/1000}s. {estimateMs(text)>(end-start)*1000 && "Allow more time or shorten this line."}</small>}
    <button type="button" className="movie-workspace-button is-primary" disabled={busy || !catalog?.languages.includes(lang) || !character || !text.trim() || !(start >= 0 && end > start) || (!!shot.durationSeconds && end > shot.durationSeconds)} onClick={() => void operate(save)}>{label("save")}</button>
    </>}
    {error && <p role="alert">{error} <button type="button" onClick={() => {setError("");setRevision(i => i+1);}}>{label("retry")}</button> <SupportLink topic="Movie Studio" /></p>}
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
        <span>{t.label} · {l.selectedTakeId===t.id ? copy("Selected for video","محدد للفيديو","بۆ ڤیدیۆ هەڵبژێردرا","已选用于视频") : t.status}</span>
        {!!t.durationMilliseconds && <small>Recording · {(t.durationMilliseconds/1000).toFixed(2)}s / {((l.endMilliseconds-l.startMilliseconds)/1000).toFixed(2)}s</small>}
        {(t.durationMilliseconds??0)>l.endMilliseconds-l.startMilliseconds && <small role="alert">Too long for this line. {quick?"Edit a copy and":"Adjust the shot or"} increase the time or shorten the dialogue before recording again.</small>}
        {t.assetId && <audio controls preload="none" onEnded={() => setHeard(old => new Set([...old, t.id]))} src={assetFileUrl(t.assetId, true)} aria-label={l.speakerName + " " + t.label} />}
        {t.status === "Succeeded" && !heard.has(t.id) && <small>{copy("Listen to the complete take to enable approval.","استمع إلى التسجيل كاملاً لتفعيل الاعتماد.","گوێ لە تەواوی تۆمارەکە بگرە بۆ چالاککردنی پەسەندکردن.","听完全部录音即可批准。")}</small>}
        {t.status === "Succeeded" && <button type="button" className="movie-workspace-button is-secondary" disabled={busy || !heard.has(t.id) || (t.durationMilliseconds??0)>l.endMilliseconds-l.startMilliseconds} onClick={() => void operate(async () => { await api.approveMovieDialogueTake(t.id, { decision: "Approved" }); })}>{label("approve")}</button>}
        {t.status === "Approved" && l.selectedTakeId !== t.id && <button type="button" className="movie-workspace-button is-secondary" disabled={busy} onClick={() => void operate(async () => { await api.selectMovieDialogueTake(t.id); })}>{label("select")} · {copy("Use for video","استخدم للفيديو","بەکاری بێنە بۆ ڤیدیۆ","用于视频")}</button>}
      </div>)}
      {!assigned(l.movieCharacterId) ? <p>{label("missing")}</p> : !catalog?.available ? <p>{label("down")}</p> :
        <div className={picker.actions}>
          {showEstimate && firstId===l.id ? <small role="status">{copy("Checking voice price…","جارٍ التحقق من سعر الصوت…","نرخی دەنگ دەپشکنرێت…","正在查询配音价格…")}</small> : quote?.line === l.id ? <>
            <small className={picker.confirmNote} role="status">{label("voiceOnly")}</small>
            <button type="button" className="movie-workspace-button is-primary" disabled={busy || !canRecord} onClick={() => void operate(() => generate(l.id, quote.usd, quote.voice))}>{label("confirm")} · {catalog.voices.find(v => v.id === quote.voice)?.label ?? catalog.privateVoices?.find(v => v.id === quote.voice)?.label ?? savedVoiceLabel(languagePackId ?? locale)} · USD {quote.usd}</button>
            <button type="button" className="movie-workspace-button is-secondary" disabled={busy} onClick={() => setQuote(undefined)}>{label("cancel")}</button>
          </> : <button type="button" className={"movie-workspace-button "+(quick && l.takes.length ? "is-secondary" : "is-primary")} disabled={busy || !canRecord || !!showEstimate || l.takes.some(t => ["Queued", "Running", "Planned"].includes(t.status))} onClick={() => void operate(() => price(l.id))}>{label("price")}</button>}
        </div>}
    </section>)}
    {picture && lines?.some(l => l.selectedTakeId) && <MovieVoicedPreview picture={picture} lines={lines} mixed={movie.outputSettings?.independentSound} />}
  </div>;
}

function languageName(code: string, names: Intl.DisplayNames) {
  try { return names.of(code) ?? code; }
  catch { return code; }
}
