"use client";

import { useEffect, useRef, useState, type FormEvent, type KeyboardEvent } from "react";
import dynamic from "next/dynamic";
import { newSpeaker, QuickVoices, speakersReady } from "./QuickVoices";
import type { QuickSpeaker } from "@/lib/movieOutput";
import { inLanguage } from "./retail/copy";
import Link from "next/link";
import { useRouter, useSearchParams } from "next/navigation";
import { Check, Clapperboard, Download, Film, Sparkles, WandSparkles, XCircle } from "lucide-react";
import { useAuth } from "@/components/AuthProvider";
import { CameraMovement } from "./MovieCameraMovement";
import { cameraContext } from "@/lib/cameraMoves";
import { DirectorCheck, MovieSettings, QuickReview, useMovieOptions } from "./MovieOutput";
import { briefOutput, defaults, eligible, type Output } from "@/lib/movieOutput";
import { SavedMovies } from "@/components/SavedMovies";
import { useLocale } from "@/components/LocaleProvider";
import { ApiError, api, type GenerationJob, type MovieProject, type MovieProviderReadiness, type Project } from "@/lib/api";
import { assetFileUrl } from "@/lib/apiBase";
import {
  isMovieQuickJobTerminal,
  markMovieQuickJobUnreachable,
  nextMovieQuickPoll,
  shouldSubmitMovieQuickGeneration,
} from "@/lib/movieQuickJobPolling";

const aspects = ["16:9", "9:16", "1:1", "4:5", "4:3"];
const styles = ["cinematic", "documentary", "animation", "commercial", "experimental"];
type MovieMode = "Quick" | "Full";
const movieModes: readonly MovieMode[] = ["Quick", "Full"];

// A Full Movie is a timeline plan, not one provider-submitted clip. Keep its
// two-hour ceiling independent from the legacy Quick brief input limit.
export function movieDraftDurationLimit(mode: MovieMode): number {
  return mode === "Full" ? 7_200 : 3_600;
}

// Availability alone does not guarantee the configured adapter can perform
// Quick Movie generation. A scene-clip-only adapter must not be advertised as
// available for Quick Movie, even while full-film planning remains usable.
export function isQuickMovieProviderReady(provider: MovieProviderReadiness | null): boolean {
  return Boolean(provider?.ready
    && provider.supportedOperations?.some((operation) => operation.toLowerCase() === "quick_movie"));
}

export function nextMovieMode(currentMode: MovieMode, key: string): MovieMode | null {
  const currentIndex = movieModes.indexOf(currentMode);
  if (key === "Home") return movieModes[0];
  if (key === "End") return movieModes[movieModes.length - 1];
  if (key === "ArrowRight" || key === "ArrowDown") return movieModes[(currentIndex + 1) % movieModes.length];
  if (key === "ArrowLeft" || key === "ArrowUp") return movieModes[(currentIndex - 1 + movieModes.length) % movieModes.length];
  return null;
}

export function movieModeDurationLimit(mode: MovieMode): number {
  return movieDraftDurationLimit(mode);
}

type QuickStatus = "empty" | "preparing" | "queued" | "generating" | "completed" | "failed";

function quickStatus(job: GenerationJob | null): QuickStatus {
  if (!job) return "empty";
  if (job.status === "Pending") return "preparing";
  if (job.status === "Queued") return "queued";
  if (job.status === "Running") return "generating";
  if (job.status === "Succeeded") return "completed";
  return "failed";
}

function readyAsset(project: MovieProject | null) {
  if (!project) return null;
  return project.clips.find((clip) => Boolean(clip.assetId) && ["Completed", "Succeeded", "Ready"].includes(clip.status))?.assetId ?? null;
}

export function MovieStudioView() {
  const { user, workspace } = useAuth();
  const quickMovieId = useSearchParams().get("quickMovieId");
  const scope = `${user?.id}:${workspace?.id}`;
  if (quickMovieId && workspace) {
    return <ReopenedQuickMovie key={`${scope}:${quickMovieId}`} id={quickMovieId} workspaceId={workspace.id} />;
  }
  return <MovieBriefForm key={scope} />;
}

function ReopenedQuickMovie({ id, workspaceId }: { id: string; workspaceId: string }) {
  const { t } = useLocale();
  const router = useRouter();
  const [movie, setMovie] = useState<MovieProject | null>(null);
  const [provider, setProvider] = useState<MovieProviderReadiness | null>(null);
  const [failed, setFailed] = useState(false);
  const [copy,setCopy]=useState<MovieProject>();
  const [started, setStarted] = useState<GenerationJob | null>(null);
  const jobId=started?.id ?? movie?.clips.find(clip=>clip.generationJobId)?.generationJobId;
  useEffect(()=>{
    if (!jobId) return;
    let active=true;
    let timer=0;
    async function read(){
      try {
        const job=await api.getGenerationJob(jobId!);
        if(!active) return;
        setStarted(job);
        if(!isMovieQuickJobTerminal(job)) timer=window.setTimeout(read,8000);
        else {
          const updated=await api.getMovieProject(id);
          if(active && updated.workspaceId===workspaceId && updated.mode==="Quick") setMovie(updated);
        }
      } catch { if(active) setFailed(true); }
    }
    void read();
    return ()=>{active=false;window.clearTimeout(timer);};
  },[id,workspaceId,jobId]);

  useEffect(() => {
    let active = true;
    void api.getMovieProject(id).then((project) => {
      if (!active) return;
      if (project.workspaceId === workspaceId && project.mode === "Quick") setMovie(project);
      else setFailed(true);
    }).catch(() => { if (active) setFailed(true); });
    void api.getMovieProvider().then((response) => {
      if (active) setProvider(response.provider);
    }).catch(() => undefined);
    return () => { active = false; };
  }, [id, workspaceId]);

  if (copy) return <MovieBriefForm initial={copy}/>;
  if (failed) return <section role="alert"><p>{t("movieLibrary.openError")}</p><Link href="/create/movie">{t("movieLibrary.saved")}</Link></section>;
  if (!movie) return <p role="status">{t("movieLibrary.loading")}</p>;
  return <QuickMovieResult project={movie} job={started} started={setStarted} edit={()=>setCopy(movie)} provider={provider} t={t} onReset={() => router.push("/create/movie#movie-new-brief")} />;
}

const FullMoviePreview = dynamic(() => import("./FullMovieWorkspaceView").then(m => m.FullMoviePreview));

function MovieBriefForm({initial}:{initial?:MovieProject}) {
  const { t } = useLocale();
  const { workspace } = useAuth();
  const router = useRouter();
  const searchParams = useSearchParams();
  const [mode, setMode] = useState<MovieMode>(searchParams?.get("tour")==="full"?"Full":"Quick");
  useEffect(()=>{
    function restoreMode(){setMode(new URL(window.location.href).searchParams.get("tour")==="full"?"Full":"Quick");}
    window.addEventListener("popstate",restoreMode);
    return ()=>window.removeEventListener("popstate",restoreMode);
  },[]);
  const menu=useMovieOptions();
  const [hasProjectDefaults,setHasProjectDefaults]=useState(false);
  const [choices,setChoices]=useState<Record<MovieMode,Output>>({Quick:initial?.outputSettings??defaults,Full:{...defaults,audio:false}});
  const output=choices[mode];
  const copyText=inLanguage(useLocale().languagePackId);
  const voiced=mode==="Quick" && !!output.voiceover;
  const [speakers,setSpeakers]=useState<QuickSpeaker[]>(()=>initial?.outputSettings?.voiceover ?
    [newSpeaker(initial.language,initial.durationSeconds)] : []);
  const modeTabRefs = useRef<Record<MovieMode, HTMLButtonElement | null>>({ Quick: null, Full: null });
  const [projects, setProjects] = useState<Project[]>([]);
  const [provider, setProvider] = useState<MovieProviderReadiness | null>(null);
  const [saved, setSaved] = useState<MovieProject | null>(null);
  const [job, setJob] = useState<GenerationJob | null>(null);
  const [error, setError] = useState("");
  const sourceShot=initial?.outputSettings?.voiceover ? initial.scenes[0]?.shots[0]?.id : undefined;
  const [copying,setCopying]=useState(!!sourceShot);
  useEffect(()=>{
    if(!initial || !sourceShot)return;
    let live=true;
    void api.getMovieShotDialogue(sourceShot).then(lines=>{
      if(!live || !lines.length)return;
      setSpeakers(lines.map(l=>{
        const actor=initial.characters.find(c=>c.id===l.movieCharacterId);
        return {name:l.speakerName,language:l.language,dialect:actor?.speechDialect??"",voice:actor?.castVoiceId??"",
          text:l.text,startMilliseconds:l.startMilliseconds,endMilliseconds:l.endMilliseconds};
      }));
    }).catch(()=>{if(live)setError("Unable to copy the dialogue. Reopen the original or enter new lines.");})
      .finally(()=>{if(live)setCopying(false);});
    return ()=>{live=false};
  },[initial,sourceShot]);
  const [working, setWorking] = useState(false);
  // Quick and Full are separate drafting workflows. Keep each duration when switching
  // modes rather than leaving a two-hour Full timeline in an invalid Quick input.
  const [durationByMode, setDurationByMode] = useState<Record<MovieMode, number>>({ Quick: initial?.durationSeconds ?? 30, Full: 30 });
  const [form, setForm] = useState({ title: initial?.title??"", description: initial?.description??"", aspectRatio: initial?.aspectRatio??"16:9",
    style: initial?.style??"cinematic", language: initial?.language??"en", projectId: initial?.projectId??searchParams.get("projectId")??"",
    additionalInstructions: initial?.additionalInstructions??"", visualLanguage: "", cameraLanguage: "", colorAndLighting: "", soundAndNarration: "", continuityRules: "" });

  const [quickCamera,setQuickCamera]=useState(initial?.guide?.cameraLanguage??"");
  const camera = mode==="Quick" ? quickCamera : form.cameraLanguage;
  const duration=durationByMode[mode];
  const quickLimit = Math.max(0,...(menu?.options.map(item=>item.maximum)??[]));
  const selection=eligible(menu,output,mode==="Quick"?duration:undefined,form.aspectRatio);
  const scopeKey=JSON.stringify([mode,duration,form.description,form.additionalInstructions,camera,form.language,voiced?speakers:null]);
  const [checked,setChecked]=useState("");
  function setLength(seconds:number){
    if(mode==="Quick" && seconds>=4) setSpeakers(items=>items.map(l=>l.endMilliseconds===duration*1000 && l.startMilliseconds<seconds*1000?
      {...l,endMilliseconds:seconds*1000}:l));
    setDurationByMode(current=>({...current,[mode]:seconds}));
  }
  function showWorkspace(next:MovieMode, scroll=true){
    const preview=next==="Full";
    setMode(next);
    const url=new URL(window.location.href);
    if(preview) url.searchParams.set("tour","full");
    else url.searchParams.delete("tour");
    url.hash="";
    if(url.href!==window.location.href)window.history[preview?"pushState":"replaceState"](null,"",url);
    if(scroll)window.scrollTo(0,0);
  }

  function handleModeKeyDown(event: KeyboardEvent<HTMLButtonElement>, currentMode: MovieMode) {
    const nextMode = nextMovieMode(currentMode, event.key);
    if (!nextMode) return;
    event.preventDefault();
    showWorkspace(nextMode,false);
    modeTabRefs.current[nextMode]?.focus();
  }

  useEffect(() => {
    if (!workspace) return;
    void Promise.all([api.listProjects(workspace.id, "Active"), api.getMovieProvider()]).then(([items, readiness]) => {
      setProjects(items);
      setProvider(readiness.provider);
    }).catch(() => undefined);
  }, [workspace]);

  async function createMovie(event: FormEvent) {
    event.preventDefault();
    // A submission POSTs a new project and enqueues a provider pass, so a second activation while
    // an earlier brief is still generating would be a duplicate generation and a duplicate debit.
    if (!workspace || !shouldSubmitMovieQuickGeneration(working, job)) return;
    if(voiced && (copying || !speakersReady(speakers,duration)))return;
    setWorking(true);
    setError("");
    try {
      const result = await api.createMovieProject({
        workspaceId: workspace.id,
        projectId: form.projectId || null,
        mode,
        ...(voiced ? {quickSpeakers:speakers} : {}),
        outputSettings: briefOutput(mode,menu,output,hasProjectDefaults),
        title: form.title,
        description: form.description,
        durationSeconds: durationByMode[mode],
        aspectRatio: form.aspectRatio,
        style: form.style,
        language: form.language,
        additionalInstructions: form.additionalInstructions || null,
        visualLanguage: form.visualLanguage || null,
        cameraLanguage: camera || null,
        colorAndLighting: form.colorAndLighting || null,
        soundAndNarration: form.soundAndNarration || null,
        continuityRules: form.continuityRules || null,
      });
      if (mode === "Full") {
        router.push(`/create/movie/${result.project.id}/overview`);
        return;
      }
      setSaved(result.project);
      window.scrollTo(0,0);
      setJob(result.job);
    } catch (cause) {
      setError(cause instanceof Error ? cause.message : t("movie.error"));
    } finally {
      setWorking(false);
    }
  }

  function reset() {
    setQuickCamera(""); setSpeakers([]); setChecked(""); setChoices(all=>({...all,Quick:defaults}));
    setSaved(null);
    setJob(null);
    setError("");
    setForm((current) => ({ ...current, title: "", description: "", additionalInstructions: "" }));
  }

  // Derived from the same guard createMovie applies, so the control and the handler can never
  // disagree about whether a brief is already generating.
  const canSubmit = shouldSubmitMovieQuickGeneration(working, job) &&
    (!voiced || (!copying && speakersReady(speakers,duration)));

  // The quick-result poll reads one frame at a time and every scheduling choice comes from
  // nextMovieQuickPoll, so the loop terminates on a terminal frame, on a detail read that reports
  // the job is no longer reachable (401/403/404), and on its time and read budgets. Recovering
  // from either is a re-read of the same job id: this effect never submits, so a stalled or
  // revoked poll cannot turn into a second provider pass for the same brief.
  useEffect(() => {
    const jobId = job?.id ?? null;
    const projectId = saved?.id ?? null;
    if (!jobId || !projectId || isMovieQuickJobTerminal(job)) return;

    // The guard above narrows the ids; the hoisted read closure reads these narrowed copies.
    const trackedJobId = jobId;
    const trackedProjectId = projectId;

    let active = true;
    let timer = 0;
    let attempt = 0;
    let pending = false;
    let frame: GenerationJob | null = job;
    let lastErrorStatus: number | null = null;
    const startedAt = Date.now();

    const readBackProject = () => {
      void api.getMovieProject(trackedProjectId)
        .then((project) => { if (active) setSaved(project); })
        .catch(() => { /* a failed read-back leaves the settled frame on screen */ });
    };

    const advance = () => {
      const decision = nextMovieQuickPoll({
        job: frame,
        errorStatus: lastErrorStatus,
        attempt,
        elapsedMs: Date.now() - startedAt,
        pending,
      });
      if (decision.kind === "stop") {
        if (decision.readBackProject) readBackProject();
        // A job the browser can no longer follow is re-labelled in place, which routes the
        // existing localized failure copy through quickStatus and releases the submit guard.
        if (decision.reason !== "terminal" && frame) setJob(markMovieQuickJobUnreachable(frame, decision.reason));
        return;
      }
      // A read is still in flight and owns the next schedule, so this tick issues nothing.
      if (decision.kind === "wait") return;
      timer = window.setTimeout(read, decision.delayMs);
    };

    function read() {
      if (!active || pending) return;
      pending = true;
      attempt += 1;
      void api.getGenerationJob(trackedJobId)
        .then((nextFrame) => {
          pending = false;
          lastErrorStatus = null;
          if (!active) return;
          frame = nextFrame;
          setJob(nextFrame);
          advance();
        })
        .catch((cause: unknown) => {
          pending = false;
          if (!active) return;
          lastErrorStatus = cause instanceof ApiError ? cause.status : null;
          advance();
        });
    }

    advance();
    return () => { active = false; window.clearTimeout(timer); };
    // The chain re-schedules itself, so it is keyed on job identity rather than on every frame:
    // re-running on `job` would tear down the chain on each read and stack a second one over it.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [job?.id, saved?.id]);

  if (saved) return <QuickMovieResult project={saved} job={job} started={setJob} checked={scopeKey===checked} edit={()=>setSaved(null)} provider={provider} onReset={reset} t={t} />;

  return <div className="movie-studio-page movie-create-page">
    {mode==="Full" ? <FullMoviePreview
      start={()=>document.getElementById("movie-brief-panel")?.scrollIntoView({block:"start"})}
      back={()=>showWorkspace("Quick")}/> : <header className="movie-studio-header ui-hero"><div className="movie-studio-header-copy"><div className="movie-breadcrumb"><span>01</span><span className="movie-breadcrumb-line" />{t("movie.eyebrow")}</div><h1>{t("movie.title")}</h1><p>{t("movie.subtitle")}</p></div><div className="movie-header-emblem" aria-hidden="true"><Film size={23} /><span>STORY / MOTION</span></div></header>}
    {workspace && <SavedMovies workspaceId={workspace.id} />}
    <form className="movie-creation-layout" onSubmit={createMovie}>
      <section className="movie-brief-card" id="movie-brief-panel" role="tabpanel" aria-labelledby={`movie-mode-tab-${mode.toLowerCase()}`}><div className="movie-card-topline"><span>{t("movie.workspaceEyebrow")}</span><a href="#saved-movies-heading">{t("movieLibrary.saved")}</a></div><div className="movie-mode-switch" role="tablist" aria-label={t("movie.workflowLabel")}><button id="movie-mode-tab-quick" type="button" role="tab" aria-selected={mode === "Quick"} aria-controls="movie-brief-panel" tabIndex={mode === "Quick" ? 0 : -1} ref={(element) => { modeTabRefs.current.Quick = element; }} className={mode === "Quick" ? "is-active" : ""} disabled={working} onClick={() => showWorkspace("Quick",false)} onKeyDown={(event) => handleModeKeyDown(event, "Quick")}><WandSparkles size={17} /><span><strong>{t("movie.quick")}</strong><small>{t("movieBody.quick.oneBrief")}</small></span><Check size={14} className="movie-mode-check" /></button><button id="movie-mode-tab-full" type="button" role="tab" aria-selected={mode === "Full"} aria-controls="movie-brief-panel" tabIndex={mode === "Full" ? 0 : -1} ref={(element) => { modeTabRefs.current.Full = element; }} className={mode === "Full" ? "is-active" : ""} disabled={working} onClick={() => showWorkspace("Full")} onKeyDown={(event) => handleModeKeyDown(event, "Full")}><Clapperboard size={17} /><span><strong>{t("movie.full")}</strong><small>{t("movieBody.quick.planProduction")}</small></span><Check size={14} className="movie-mode-check" /></button></div>
        <div className="movie-section-heading"><span className="movie-step-index">01</span><div><p className="section-eyebrow">{t("movie.briefEyebrow")}</p><h2>{mode === "Quick" ? t("movieBody.quick.focused") : t("movieBody.quick.startPlan")}</h2></div></div>
        <label className="movie-field"><span>{t("movie.titleLabel")}</span><input id="movie-new-brief" value={form.title} onChange={(event) => setForm({ ...form, title: event.target.value })} placeholder={t("movie.titlePlaceholder")} maxLength={160} required /></label>
        <label className="movie-field movie-field-large"><span>{t("movie.descriptionLabel")}</span><textarea value={form.description} onChange={(event) => setForm({ ...form, description: event.target.value })} placeholder={t("movie.descriptionPlaceholder")} rows={6} maxLength={8000} required /><small>{form.description.length}/8000</small></label>
        <div className="movie-control-grid"><label className="movie-field"><span>{t("movie.duration")}</span><div className="movie-input-with-suffix"><input type="number" min={mode==="Quick" && quickLimit ? 4 : 1}
          max={mode==="Quick" && quickLimit ? quickLimit : movieModeDurationLimit(mode)} value={durationByMode[mode]||""} onChange={(event) => {
            if(voiced) setLength(Number(event.target.value));
            else setDurationByMode({ ...durationByMode, [mode]: Number(event.target.value) });
          }} /><em>{t("movie.seconds")}</em></div></label><label className="movie-field"><span>{t("movie.aspect")}</span><select value={form.aspectRatio} onChange={(event) => setForm({ ...form, aspectRatio: event.target.value })}>{aspects.map((item) => <option key={item} disabled={mode==="Quick" && !!quickLimit && !eligible(menu,{},undefined,item).length}>{item}</option>)}</select></label><label className="movie-field"><span>{t("movie.style")}</span><select value={form.style} onChange={(event) => setForm({ ...form, style: event.target.value })}>{styles.map((item) => <option key={item} value={item}>{t(`movie.style.${item}`)}</option>)}</select></label><label className="movie-field"><span>{t("movie.language")}</span><select value={form.language} onChange={(event) => setForm({ ...form, language: event.target.value })}><option value="en">English</option><option value="ar">العربية</option><option value="ku">کوردی</option></select></label></div>
        <MovieSettings menu={menu} value={output} ratio={form.aspectRatio} locked={working}
          seconds={mode==="Quick"?duration:undefined} onSeconds={mode==="Quick"?setLength:undefined}
          onChange={next=>{
            if(mode==="Full") setHasProjectDefaults(true);
            setChoices(all=>({...all,[mode]:next}));
          }}/>
        {mode==="Quick" && <CameraMovement value={quickCamera} onChange={setQuickCamera} disabled={working}/>}
        {mode==="Quick" && <QuickVoices value={output} seconds={duration} language={form.language}
          lines={speakers} onLines={setSpeakers} locked={working||copying} onChange={Quick=>setChoices(all=>({...all,Quick}))}/>}
        {mode==="Full" && menu && !menu.managed && !hasProjectDefaults && <small className="movie-field-note">Choose a project default above, or keep the existing finish controls in Production.</small>}
        <label className="movie-field"><span>{t("movie.project")}</span><select value={form.projectId} onChange={(event) => setForm({ ...form, projectId: event.target.value })}><option value="">{t("movie.noProject")}</option>{projects.map((project) => <option key={project.id} value={project.id}>{project.name}</option>)}</select><small>{t("movie.projectHint")}</small></label>
        <label className="movie-field"><span>{t("movie.instructions")}</span><textarea value={form.additionalInstructions} onChange={(event) => setForm({ ...form, additionalInstructions: event.target.value })} placeholder={t("movie.instructionsPlaceholder")} rows={3} maxLength={8000} /></label>
        {mode === "Full" && <div className="movie-continuity-form"><div className="movie-section-heading"><span className="movie-step-index">02</span><div><p className="section-eyebrow">{t("movie.guideEyebrow")}</p><h2>{t("movie.guideTitle")}</h2></div></div><p className="movie-field-note">{t("movie.guideIntro")}</p><div className="movie-control-grid"><label className="movie-field"><span>{t("movie.visualLanguage")}</span><input value={form.visualLanguage} onChange={(event) => setForm({ ...form, visualLanguage: event.target.value })} placeholder={t("movie.visualLanguagePlaceholder")} /></label><label className="movie-field"><span>{t("movie.cameraLanguage")}</span><input value={form.cameraLanguage} onChange={(event) => setForm({ ...form, cameraLanguage: event.target.value })} placeholder={t("movie.cameraLanguagePlaceholder")} /></label><label className="movie-field"><span>{t("movie.colorLighting")}</span><input value={form.colorAndLighting} onChange={(event) => setForm({ ...form, colorAndLighting: event.target.value })} placeholder={t("movie.colorLightingPlaceholder")} /></label><label className="movie-field"><span>{t("movie.soundNarration")}</span><input value={form.soundAndNarration} onChange={(event) => setForm({ ...form, soundAndNarration: event.target.value })} placeholder={t("movie.soundNarrationPlaceholder")} /></label></div><label className="movie-field"><span>{t("movie.continuityRules")}</span><textarea value={form.continuityRules} onChange={(event) => setForm({ ...form, continuityRules: event.target.value })} placeholder={t("movie.continuityRulesPlaceholder")} rows={3} /></label></div>}
        {workspace && <DirectorCheck input={{scope:mode,workspaceId:workspace.id,seconds:duration,prompt:form.description,
          context:cameraContext(camera,form.additionalInstructions,...(voiced ? speakers.map(l=>l.name+" ("+l.startMilliseconds+"–"+l.endMilliseconds+" ms) "+l.text) : [])),language:form.language}} menu={menu} output={output} ratio={form.aspectRatio}
          disabled={working} accept={()=>setChecked(scopeKey)}
          apply={(seconds,description)=>{setLength(seconds);setForm(f=>({...f,description}));}}/>}
        {menu?.managed && selection.length===0 && <small className="movie-field-note">Draft only. Select compatible video settings to render.</small>}
        {error && <div className="form-error"><XCircle size={15} /> {error}</div>}<div className="movie-submit-row"><span>{mode === "Quick" ? (menu?.managed ? "Save the brief, then review the price before rendering." : t("movieBody.quick.quickNote")) : t("movieBody.quick.fullNote")}</span><button className="primary-button movie-submit" type="submit" disabled={!canSubmit || form.description.trim().length < 3}><Sparkles size={16} /> {working ? t("movie.saving") : voiced ? copyText("Save & review voices","حفظ ومراجعة الأصوات","پاشەکەوتکردن و پێداچوونەوەی دەنگەکان","保存并审核配音") : mode === "Quick" ? t("movie.createQuick") : t("movie.createFull")}</button></div>
      </section>
      <aside className="movie-empty-stage"><div className="movie-stage-label"><span>{mode === "Quick" ? t("movieBody.quick.preview") : t("movieBody.quick.canvas")}</span><span>00 / 00</span></div><div className="movie-empty-frame"><div className="movie-frame-grid" /><div className="movie-empty-mark"><Film size={30} /><span>{mode === "Quick" ? t("movieBody.quick.oneFocused") : t("movieBody.quick.grow")}</span><small>{mode === "Quick" ? t("movieBody.quick.concise") : t("movieBody.quick.workspace")}</small></div></div><div className="movie-stage-footer"><span><span className="movie-status-dot" /> {t("movieBody.quick.ready")}</span><span>{mode === "Quick" ? t("movieBody.quick.simple") : t("movieBody.quick.rooms")}</span></div></aside>
    </form>
  </div>;
}

function QuickMovieResult({ project, job, provider, onReset, t, started,edit,checked }: { started:(job:GenerationJob)=>void;edit?:()=>void;checked?:boolean;project: MovieProject; job: GenerationJob | null; provider: MovieProviderReadiness | null; onReset: () => void; t: (key: string, variables?: Record<string, string>) => string }) {
  const status = quickStatus(job);
  const outputAssetId = readyAsset(project);
  // The chip must come from the translation catalogs: hardcoded English here
  // bypasses key lookup entirely, so no launch locale and no installable
  // language pack (including zh-CN) can translate the quick-result status.
  const label = outputAssetId ? t("movie.completed") : status === "empty" ? t("movie.briefSaved") : t(`movie.state.${status}`);
  return <div className="movie-studio-page movie-quick-result"><div className="movie-quick-toolbar"><Link href="/create" className="movie-back-link">← {t("movie.backToStudios")}</Link><div><span>{t("movieBody.quick.brief")}</span><strong>{project.title}</strong></div><button type="button" className="movie-refine-button" onClick={onReset}>{t("movieBody.quick.createAnother")}</button></div><div className="movie-quick-layout"><div className="movie-quick-main"><span className="movie-workspace-kicker">{label}</span><h1>{project.title}</h1><p>{project.description}</p>
    {!outputAssetId && !job && !project.clips.length && project.outputSettings && <QuickReview project={project} started={started} edit={edit} checked={checked}/>}
    {edit && !outputAssetId && (status==="failed" || (!job && !project.outputSettings)) && <button type="button" className="movie-workspace-button is-secondary" onClick={edit}>Edit a copy</button>}
    {job && !outputAssetId && <p role="status">{label} · {job.progressPercent ?? 0}%</p>}
    {outputAssetId ? <div className="movie-quick-video"><video src={assetFileUrl(outputAssetId, true)} controls preload="metadata" aria-label={project.title} /><a href={assetFileUrl(outputAssetId)} className="movie-workspace-button is-primary"><Download size={14} /> {t("movieBody.quick.download")}</a></div> : <div className="movie-quick-empty"><Film size={24} /><strong>{status === "failed" ? t("movieBody.quick.noOutput") : t("movieBody.quick.willAppear")}</strong><p>{status === "failed" ? t("movieBody.quick.failedHint") : t("movieBody.quick.savedHint")}</p></div>}</div><aside className="movie-quick-inspector"><span className="movie-workspace-kicker">{t("movieBody.quick.brief")}</span><div><span>{t("movie.aspect")}</span><strong>{project.aspectRatio}</strong></div><div><span>{t("movie.duration")}</span><strong>{project.durationSeconds}s</strong></div><div><span>{t("movie.style")}</span><strong>{project.style}</strong></div>{!project.outputSettings && <div className="movie-quick-note"><span className="movie-live-dot" />{isQuickMovieProviderReady(provider) ? t("movieBody.quick.available") : t("movieBody.quick.unavailable")}</div>}</aside></div></div>;
}
