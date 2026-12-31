"use client";
import { DirectorProposalProgress, RetryProposalLabel } from "./DirectorProposalProgress";
import { SupportLink } from "./SupportLink";
/* eslint-disable @next/next/no-img-element -- storyboard previews use authenticated Asset URLs. */
/* eslint-disable react-hooks/exhaustive-deps -- loader callbacks intentionally follow module/project identity. */

import { CameraMovement } from "./MovieCameraMovement";
import { DirectorCheck, useMovieOptions } from "./MovieOutput";
import { MovieShotDirections } from "./MovieShotDirections";
import { movieShotLabel, movieShotName, movieShotTitleLimit } from "@/lib/movieShotTitle";
import { MovieCastVoicePicker } from "./MovieCastVoicePicker";
import Link from "next/link";
import { readShotNotes, writeShotNotes, type ShotNotes } from "@/lib/movieShotNotes";
import { MovieSceneOutline } from "./MovieSceneOutline";
import { movieNavigationKey, readMovieSceneSelection, saveMovieSceneSelection } from "@/lib/movieSceneSelection";
import screenplay from "./FullMovieWorkspaceView.module.css";
import layout from "./MovieScenesWorkspace.module.css";
import { inLanguage } from "./retail/copy";
import entry from "./MovieEntry.module.css";
import { useCallback, useEffect, useId, useMemo, useRef, useState, useSyncExternalStore, type FormEvent, type KeyboardEvent, type ReactNode } from "react";
import {
  AlertCircle,
  AlertTriangle,
  ArrowDown,
  ArrowLeft,
  ArrowUp,
  ArrowUpRight,
  Archive,
  AudioLines,
  BookOpen,
  Check,
  CheckCircle2,
  ChevronRight,
  CircleAlert,
  Clapperboard,
  Clock3,
  Film,
  Gauge,
  ImageOff,
  Layers3,
  ListChecks,
  LockKeyhole,
  Map,
  Package,
  PencilRuler,
  Plus,
  Play,
  RefreshCw,
  Save,
  ShieldCheck,
  SlidersHorizontal,
  Sparkles,
  Target,
  Image as ImageIcon,
  Trash2,
  Users,
  Workflow,
  X,
} from "lucide-react";
import { api, confirmedMovieGenerationInputFromPreview, type Asset, type CinematographyPreset, type DirectorProposal, type DirectorStoryAction, type MovieBudgetDirectorEstimate, type MovieCast, type MovieCharacter, type MovieCharacterProductionSheetInput, type MovieCharacterState, type MovieOverview, type MovieProductionCheckpoint, type MovieProductionVersion, type MovieProject, type MovieTake, type MovieProjectShell, type MovieScene, type MovieSceneGenerationPreview, type MovieSceneShotPlan, type MovieSceneWorkspace, type MovieScenesWorkspace, type MovieScreenplayElementType, type MovieShot, type MovieShotPlanningInput, type MovieStoryboardCandidate, type MovieStoryboardProject, type MovieStoryboardShot, type MovieStory, type MovieStoryRevision, type MovieStoryRevisionInput } from "@/lib/api";
import { assetFileUrl } from "@/lib/apiBase";
import { StoryboardNavigator } from "./StoryboardNavigator";
import { StoryboardProductReferences } from "@/components/StoryboardProductReferences";
import { MovieWorldWorkspace } from "@/components/MovieWorldWorkspace";
import { ShotDesigner, type ShotDesignerDraft } from "@/components/ShotDesigner";
import { MovieDirectorPanel } from "@/components/MovieDirectorPanel";
import { MovieProductionResolutionPanel } from "@/components/MovieProductionResolutionPanel";
import { displayProductionStage, displayProductionStatus, productionIntentForTier, type MovieResolutionTier } from "@/lib/movieProductionResolution";
import { MovieProductionWorkspace } from "@/components/MovieProductionWorkspace";
import { formatMovieProductionRenderQuote, formatMovieQuoteAmount, readMovieProductionRenderQuote } from "@/lib/movieProductionQuote";
import { ProductionKitWorkspace } from "@/components/ProductionKitWorkspace";
import { MovieSelectsWorkspace } from "@/components/MovieSelectsWorkspace";
import { MovieAudioWorkspace } from "@/components/MovieAudioWorkspace";
import { MovieQualityWorkspace } from "@/components/MovieQualityWorkspace";
import { MovieExportsWorkspace } from "@/components/MovieExportsWorkspace";
import { MovieClipSegmentationPanel } from "@/components/MovieClipSegmentationPanel";
import { FullMovieSettingsPanel } from "./FullMovieSettingsPanel";
import { MovieProjectDurationEditor } from "@/components/MovieProjectDurationEditor";
import { MovieTeamWorkspace } from "@/components/MovieTeamWorkspace";
import { useAuth } from "@/components/AuthProvider";
import { queueMovieRenderWithReceipt, useMovieRenderOperation } from "@/lib/useMovieRenderOperation";
import { useLocale } from "@/components/LocaleProvider";
import { languagePackTag } from "@/lib/languagePackRegistry";
import { buildMovieEditModel, clampMovieEditPlayhead, moveMovieEditSelection } from "@/lib/movieEditState";
import { formatMovieTimecode } from "@/lib/movieSalvage";

export const fullMovieModules = [
  { slug: "overview", icon: Gauge },
  { slug: "production-kit", icon: Package },
  { slug: "story", icon: BookOpen },
  { slug: "cast", icon: Users },
  { slug: "world", icon: Map },
  { slug: "scenes", icon: Clapperboard },
  { slug: "storyboard", icon: Layers3 },
  { slug: "production", icon: Workflow },
  { slug: "selects", icon: ListChecks },
  { slug: "edit", icon: PencilRuler },
  { slug: "audio", icon: AudioLines },
  { slug: "qc", icon: ShieldCheck },
  { slug: "exports", icon: Play },
  { slug: "team", icon: Users },
] as const;

type ModuleSlug = (typeof fullMovieModules)[number]["slug"];



const roomGroups = [
  { title: "plan", rooms: ["overview", "production-kit", "story", "cast", "world", "team"] },
  { title: "scenes", rooms: ["scenes", "storyboard"] },
  { title: "produce", rooms: ["production", "selects"] },
  { title: "finish", rooms: ["edit", "audio", "qc", "exports"] },
] as const satisfies ReadonlyArray<{ title: string; rooms: readonly ModuleSlug[] }>;

function ProjectNavigation({ workspace, activeModule, preview }: {
  activeModule: ModuleSlug;
} & ({workspace:{id:string};preview?:never}|{workspace?:never;preview:(slug:ModuleSlug)=>void})) {
  const { t } = useLocale();
  return <nav className="movie-workspace-nav" aria-label={t("movieShell.navAria")}>
    <div className="movie-workspace-nav-label">{t("movieShell.projectMap")}</div>
    {preview && <div className={entry.groups}>
      {roomGroups.map(group=><button key={group.title} type="button"
        aria-pressed={group.rooms.some(room=>room===activeModule)}
        onClick={()=>preview(group.rooms[0])}>{t(`movieBody.group.${group.title}`)}</button>)}
    </div>}
    <div className={layout.roomGroups}>{roomGroups.map((group) => (
      <div key={group.title} className={layout.roomGroup}
        data-tour={preview ? (group.rooms.some(room=>room===activeModule)?"open":"closed") : undefined} role="group" aria-label={t(`movieBody.group.${group.title}`)}>
        <strong>{t(`movieBody.group.${group.title}`)}</strong>
        {group.rooms.map((slug) => {
          const item = fullMovieModules.find((room) => room.slug === slug)!;
          const Icon = item.icon;
          if(preview) return <button key={slug} type="button" onClick={()=>preview(slug)}
            aria-pressed={activeModule===slug} className={`movie-workspace-nav-item ${activeModule===slug?"is-active":""}`}>
            <Icon size={15}/><span>{t(`movieModule.${item.slug}.label`)}</span>
          </button>;
          return <Link key={slug} href={`/create/movie/${workspace.id}/${item.slug}`}
            aria-label={t(`movieModule.${item.slug}.label`)}
            className={`movie-workspace-nav-item ${activeModule === slug ? "is-active" : ""}`}
            aria-current={activeModule === slug ? "page" : undefined} data-module-state="operational">
            <Icon size={15} /><span>{t(`movieModule.${item.slug}.label`)}</span>
          </Link>;
        })}
      </div>
    ))}</div>
    {!preview && <div className="movie-workspace-nav-foot"><span className="movie-live-dot" /> {t("movieShell.planSaved")}</div>}
  </nav>;
}

function moduleFromSlug(slug: string | undefined): ModuleSlug {
  return fullMovieModules.some((item) => item.slug === slug) ? slug as ModuleSlug : "overview";
}

function hasReadyAsset(status: string, assetId: string | null) {
  return Boolean(assetId) && ["Completed", "Succeeded", "Ready"].includes(status);
}

function formatDuration(seconds: number | null | undefined) {
  if (!seconds) return "Duration unset";
  const minutes = Math.floor(seconds / 60);
  const remainder = seconds % 60;
  return minutes ? `${minutes}m ${remainder}s` : `${remainder}s`;
}

const verifiedMovieClipProfile = {
  sourceResolution: "720p",
  targetResolution: "720p",
  qualityTier: "Standard",
  processingPath: "native",
} as const;

export function FullMoviePreview() {
  const { t,languagePackId }=useLocale();
  const copy=inLanguage(languagePackId);
  const [room,setRoom]=useState<ModuleSlug>("overview");
  const order:ModuleSlug[]=roomGroups.flatMap(group=>[...group.rooms]);
  const index=order.indexOf(room);
  const next=order[(index+1)%order.length];
  const example:Record<ModuleSlug,string>={
    overview:copy("A photographer catches the last train. Through the window she spots the friend she came to meet.","تلحق مصورة بآخر قطار. من النافذة تلمح صديقتها التي جاءت للقائها.","وێنەگرێک بە دوا شەمەندەفەر دەگات. لە پەنجەرەکەوە ئەو هاوڕێیەی دەبینێت کە بۆ دیداری هاتبوو.","摄影师赶上末班车，却从车窗看到了她要见的朋友。"),
    "production-kit":copy("Keep the red scarf, brass camera and worn leather bag consistent across shots.","حافظ على الوشاح الأحمر والكاميرا النحاسية والحقيبة الجلدية في كل اللقطات.","شاڵی سوور و کامێرا و جانتای چەرمی لە هەموو گرتەکاندا یەکسان بن.","确保红围巾、黄铜相机和旧皮包在镜头间一致。"),
    story:copy("The doors close. A familiar wave changes her mind. She reaches for the door.","تغلق الأبواب. ترى تلويحة مألوفة فتغير رأيها وتمد يدها إلى الباب.","دەرگاکان دادەخرێن. ئاماژەیەکی ئاشنا بڕیاری دەگۆڕێت. دەستی بۆ دەرگاکە دەبات.","车门关闭。熟悉的挥手让她改变主意，她伸手去开门。"),
    cast:copy("Lina, photographer · Soft, hurried delivery. Approve her recording before production.","لينا، مصورة · نبرة هادئة ومستعجلة. اعتمد تسجيلها قبل الإنتاج.","لینا، وێنەگر · بە دەنگێکی هێمن و بەپەلە. پێش بەرهەمهێنان دەنگەکەی پەسەند بکە.","摄影师莉娜 · 语调轻柔而急促。制作前确认录音。"),
    world:copy("Platform 4 at dusk. Rain on the windows, warm light inside the carriage.","الرصيف الرابع عند الغسق. مطر على الزجاج وإضاءة دافئة في العربة.","سەکۆی چوارەم لە ئێوارەدا. باران لەسەر پەنجەرەکان و ڕووناکی گەرم لە ناو شەمەندەفەر.","黄昏的四号站台，雨打车窗，车厢内灯光温暖。"),
    team:copy("The director approves performances. The editor compares takes and locks the final cut.","يعتمد المخرج الأداء ويقارن المونتير اللقطات ويثبت النسخة النهائية.","دەرهێنەر ئەدا پەسەند دەکات و مۆنتاژکار گرتەکان بەراورد دەکات.","导演确认表演，剪辑师比较镜次并锁定最终剪辑。"),
    scenes:copy("Scene 1 · On the platform. Scene 2 · Inside the carriage.","المشهد الأول على الرصيف. المشهد الثاني داخل العربة.","دیمەنی یەکەم لە سەکۆکە. دیمەنی دووەم لە ناو شەمەندەفەر.","场景一 · 站台。场景二 · 车厢内。"),
    storyboard:copy("Wide view of the station → hand on the glass → a wave through the rain.","لقطة واسعة للمحطة، يد على الزجاج، ثم تلويحة عبر المطر.","وێنەی گشتی وێستگەکە، دەست لەسەر شووشە، ئاماژەیەک لەناو باران.","车站全景 → 玻璃上的手 → 雨中挥手。"),
    production:copy("Shot 2 · Start on the approved frame. Move slowly toward Lina’s reflection.","اللقطة الثانية · ابدأ بالإطار المعتمد ثم اقترب ببطء من انعكاس لينا.","گرتەی دووەم · لە چوارچێوەی پەسەندکراوەوە دەست پێ بکە و بە هێواشی نزیک ببەوە.","镜头二 · 从确认的画面开始，缓慢推向莉娜的倒影。"),
    selects:copy("Compare the two performances and choose the take with the clearest reaction.","قارن الأداءين واختر اللقطة التي تظهر رد الفعل بوضوح.","هەردوو ئەداکە بەراورد بکە و گرتەی ڕوونتر هەڵبژێرە.","比较两次表演，选择反应最清晰的一次。"),
    edit:copy("Hold the close-up for one beat before cutting to the platform.","تريّث لحظة في اللقطة القريبة قبل الانتقال إلى الرصيف.","پێش گواستنەوە بۆ سەکۆکە کەمێک لە گرتەی نزیکدا بمێنەوە.","特写停留片刻后再切回站台。"),
    audio:copy("Bring down the train noise under Lina’s approved dialogue.","اخفض ضجيج القطار أثناء حوار لينا المعتمد.","لە کاتی دیالۆگی پەسەندکراوی لینادا دەنگی شەمەندەفەرەکە کەم بکەوە.","莉娜的对白响起时降低列车噪声。"),
    qc:copy("Check voice timing, subtitle readability and the red scarf in every shot.","راجع توقيت الصوت ووضوح الترجمة والوشاح الأحمر في كل لقطة.","کاتی دەنگ و ڕوونی ژێرنووس و شاڵە سوورەکە لە هەر گرتەیەک بپشکنە.","逐镜检查配音时间、字幕可读性和红围巾。"),
    exports:copy("Review the final 16∶9 movie and download the approved version.","راجع الفيلم النهائي بنسبة 16∶9 ونزّل النسخة المعتمدة.","فیلمی کۆتایی بە ڕێژەی 16∶9 ببینە و وەشانی پەسەندکراو دابگرە.","检查最终的 16∶9 影片并下载确认版本。"),
  };
  return <div className="movie-studio-page movie-full-workspace">
    <header className="movie-workspace-header ui-hero">
      <div className="movie-workspace-heading">
        <div>
          <span className="movie-workspace-kicker">{t("movie.full")}</span>
          <h1>{copy("Workspace preview","معاينة مساحة العمل","پێشبینینی شوێنی کار","工作区预览")}</h1>
          <p>{copy("Explore the rooms with a sample film before you start.",
            "استكشف أقسام العمل بمثال لفيلم قبل البدء.",
            "پێش دەستپێکردن بە فیلمێکی نموونە بەشەکان ببینە.",
            "通过示例影片了解各个工作区。")}</p>
        </div>
      </div>
    </header>
    <div className="movie-workspace-layout">
      <ProjectNavigation activeModule={room} preview={setRoom}/>
      <section className="movie-workspace-main" aria-live="polite">
        <div className="movie-module-heading">
          <div>
            <span className="movie-workspace-kicker">{t(`movieModule.${room}.eyebrow`)}</span>
            <h2>{t(`movieModule.${room}.title`)}</h2>
            <p>{t(`movieModule.${room}.description`)}</p>
          </div>
        </div>
        <article className={entry.example}>
          <span className="movie-workspace-kicker"><Clapperboard size={15}/>
            {copy("Example project","مشروع تجريبي","پڕۆژەی نموونە","示例项目")}
          </span>
          <h3>{copy("The Last Train","آخر قطار","دوا شەمەندەفەر","末班车")}</h3>
          <p>{example[room]}</p>
        </article>
        <div className={entry.steps}>
          <span dir="ltr">{index+1} / {order.length}</span>
          <button type="button" className="movie-workspace-button is-secondary" onClick={()=>setRoom(next)}>
            {copy("Next","التالي","دواتر","下一步")} · {t(`movieModule.${next}.label`)}
          </button>
        </div>
      </section>
    </div>
  </div>;
}

export function FullMovieWorkspaceView({ projectId, module }: { projectId: string; module: string }) {
  if (moduleFromSlug(module) === "world") return <WorldOnlyWorkspace projectId={projectId} />;
  return <FullMovieProjectWorkspace projectId={projectId} module={module} />;
}

function WorldOnlyWorkspace({ projectId }: { projectId: string }) {
  const { t } = useLocale();
  return <div className="movie-studio-page movie-full-workspace"><header className="movie-workspace-header ui-hero"><Link href={`/create/movie/${projectId}/overview`} className="movie-workspace-back"><ArrowLeft size={14} /> {t("movieShell.back")}</Link><div className="movie-workspace-heading"><div><span className="movie-workspace-kicker">{t("movieShell.worldEyebrow")}</span><h2>{t("movieShell.worldTitle")}</h2><p>{t("movieShell.worldText")}</p></div><div className="movie-workspace-meta"><span>{t("movieShell.worldMetaOne")}</span><span>{t("movieShell.worldMetaTwo")}</span></div></div></header><div className={`movie-workspace-layout ${layout.sceneShell}`}><ProjectNavigation workspace={{ id: projectId }} activeModule="world" /><section className="movie-world-only-main movie-workspace-main"><MovieWorldWorkspace projectId={projectId} /></section></div></div>;
}

function FullMovieProjectWorkspace({ projectId, module }: { projectId: string; module: string }) {
  const { t } = useLocale();
  const { user } = useAuth();
  const activeModule = moduleFromSlug(module);
  const [project, setProject] = useState<MovieProject | null>(null);
  const [overview, setOverview] = useState<MovieOverview | null>(null);
  const [budgetEstimate, setBudgetEstimate] = useState<MovieBudgetDirectorEstimate | null>(null);
  const [projectShell, setProjectShell] = useState<MovieProjectShell | null>(null);
  const storyboardRefreshId = useRef(0);
  const [storyboard, setStoryboard] = useState<MovieStoryboardProject | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState("");
  const [selectedSceneId, setSelectedSceneId] = useState<string | null>(null);
  const [selectedShotId, setSelectedShotId] = useState<string | null>(null);
  const [presets, setPresets] = useState<CinematographyPreset[]>([]);
  const [savingShot, setSavingShot] = useState(false);

  const compactRoom = activeModule === "scenes" || activeModule === "production" || activeModule === "storyboard";
  const selectMovieTarget = useCallback((sceneId: string | null, shotId: string | null) => {
    setSelectedSceneId(sceneId);
    setSelectedShotId(shotId);
  }, []);

  const loadProject = useCallback(() => {
    setLoading(true); setError("");
    let mounted = true;
    void api.getMovieProject(projectId).then((result) => { if (mounted) { setProject(result); setSelectedSceneId(result.scenes[0]?.id ?? null); setSelectedShotId(result.scenes[0]?.shots[0]?.id ?? null); } }).catch((cause) => { if (mounted) setError(cause instanceof Error ? cause.message : "This movie project could not be loaded."); }).finally(() => { if (mounted) setLoading(false); });
    return () => { mounted = false; };
  }, [projectId]);
  useEffect(() => {
    let mounted = true;
    const load = activeModule === "overview" ? api.getMovieOverview(projectId) : activeModule === "story" ? api.getMovieProjectShell(projectId) : activeModule === "storyboard" ? api.getMovieStoryboard(projectId) : api.getMovieProject(projectId);
    void load.then((result) => {
      if (!mounted) return;
      if (activeModule === "overview") setOverview(result as MovieOverview);
      else if (activeModule === "story") setProjectShell(result as MovieProjectShell);
      else if (activeModule === "storyboard") setStoryboard(result as MovieStoryboardProject);
      else {
        const fullProject = result as MovieProject;
        setProject(fullProject);
        setSelectedSceneId(activeModule === "production" ? null : fullProject.scenes[0]?.id ?? null);
        setSelectedShotId(compactRoom ? null : fullProject.scenes[0]?.shots[0]?.id ?? null);
      }
    }).catch((cause) => {
      if (mounted) setError(cause instanceof Error ? cause.message : "This movie project could not be loaded.");
    }).finally(() => {
      if (mounted) setLoading(false);
    });
    if (activeModule === "overview") {
      void api.getMovieBudgetDirector(projectId).then((result) => { if (mounted) setBudgetEstimate(result); }).catch(() => undefined);
    }
    if (activeModule === "storyboard") {
      void api.getMovieProject(projectId).then((fullProject) => {
        if (!mounted) return;
        setProject(fullProject);
      }).catch(() => undefined);
    }
    void api.getCinematographyPresets().then((catalog) => { if (mounted) setPresets(catalog); }).catch(() => undefined);
    if (activeModule === "production") {
      void api.getMovieOverview(projectId).then((result) => { if (mounted) setOverview(result); }).catch(() => undefined);
    }
    return () => { mounted = false; };
  }, [activeModule, projectId, compactRoom]);

  const selectedScene = useMemo(() => project?.scenes.find((scene) => scene.id === selectedSceneId) ?? (compactRoom ? null : project?.scenes[0] ?? null), [project, selectedSceneId, compactRoom]);
  const selectedShot = useMemo(() => selectedScene?.shots.find((shot) => shot.id === selectedShotId) ?? (compactRoom ? null : selectedScene?.shots[0] ?? null), [selectedScene, selectedShotId, compactRoom]);
  const readyClips = project?.clips.filter((clip) => hasReadyAsset(clip.status, clip.assetId)) ?? [];
  const outputAssetId = overview?.latestOutputAssetId ?? project?.assemblies.find((assembly) => hasReadyAsset(assembly.status, assembly.assetId))?.assetId ?? readyClips[0]?.assetId ?? null;
  const completionPercent = overview?.progress.production.percent ?? (project ? Math.min(100, Math.round(((project.scenes.length ? readyClips.length : 0) / Math.max(project.scenes.length, 1)) * 100)) : 0);
  const copy = {
    eyebrow: t(`movieModule.${activeModule}.eyebrow`),
    title: t(`movieModule.${activeModule}.title`),
    description: t(`movieModule.${activeModule}.description`),
  };

  function selectScenesTarget(sceneId: string, shotId: string | null = null) {
    setSelectedSceneId(sceneId);
    setSelectedShotId(shotId);
    if (project) saveMovieSceneSelection(movieNavigationKey(user?.id, project), sceneId, shotId);
  }

  async function addShot(sceneId: string, draft: ShotDesignerDraft): Promise<boolean> {
    if (!project) return false;
    setSavingShot(true); setError("");
    try {
      const shot = await api.addMovieShot(sceneId, { title: draft.title.trim(), description: draft.description, durationSeconds: draft.durationSeconds, cameraAndFraming: [draft.cinematography.shotSize, draft.cinematography.focalLength, draft.cinematography.cameraAngle].filter(Boolean).join(" · ") || null, cameraMotion: draft.cinematography.cameraMovement ?? null, visualContinuityNotes: draft.cinematography.compositionNotes ?? null, cinematography: draft.cinematography });
      setProject((current) => current ? { ...current, scenes: current.scenes.map((scene) => scene.id === sceneId ? { ...scene, shots: [...scene.shots, shot] } : scene) } : current);
      selectScenesTarget(sceneId, shot.id);
      return true;
    } catch (cause) { setError(cause instanceof Error ? cause.message : "The shot could not be saved."); return false; } finally { setSavingShot(false); }
  }

  function applyShotPlan(plan: MovieSceneShotPlan) {
    setProject((current) => current ? { ...current, scenes: current.scenes.map((scene) => scene.id === plan.sceneId ? { ...scene, shots: plan.shots } : scene) } : current);

  }

  async function refreshProject() { const result = await api.getMovieProject(projectId); setProject(result); }
  async function refreshProductionProject(): Promise<MovieProject> { const result = await api.getMovieProject(projectId); setProject(result); return result; }

  async function refreshStoryboard() {
    const requestId = ++storyboardRefreshId.current;
    const next = await api.getMovieStoryboard(projectId);
    if (requestId === storyboardRefreshId.current) setStoryboard(next);
  }

  async function generateScene(sceneId: string, idempotencyKey: string, preview: MovieSceneGenerationPreview) {
    if (!project) throw new Error("The Movie project is not available.");
    const result = await api.generateMovieScene(project.id, sceneId, {
      ...confirmedMovieGenerationInputFromPreview(preview),
    }, idempotencyKey);
    setProject(result.project);
  }

  if (loading) return <WorkspaceSkeleton />;
  const workspace = overview?.project ?? project ?? projectShell ?? storyboard;
  const fullProject = project as MovieProject;
  if (!workspace || (activeModule !== "overview" && activeModule !== "story" && activeModule !== "storyboard" && !project)) return <div className="movie-studio-page movie-full-workspace"><div className="movie-workspace-error" role="alert"><XCircleIcon /><h1>{t("movieShell.unavailableTitle")}</h1><p>{error || t("movieShell.unavailableText")}</p><div className="movie-workspace-error-actions"><button type="button" className="movie-workspace-button is-primary" onClick={() => void loadProject()}><RefreshCw size={14} /> {t("movieShell.tryAgain")}</button><Link href="/create/movie" className="movie-workspace-button is-secondary"><ArrowLeft size={14} /> {t("movieShell.backToStudio")}</Link></div></div></div>;

  return (
    <div className="movie-studio-page movie-full-workspace">
      <header className={`movie-workspace-header ui-hero ${compactRoom ? layout.compactHeader : ""}`}>
        <Link href="/create/movie" className="movie-workspace-back"><ArrowLeft size={14} /> {t("movieShell.back")}</Link>
        <div className="movie-workspace-heading">
          <div>
            <span className="movie-workspace-kicker">{t(`movieModule.${activeModule}.label`)} · {workspace.status}</span>
            <h1>{workspace.title}</h1>
            {compactRoom ? <details className={layout.brief}><summary>{t("movieBody.projectBrief")}</summary><p>{workspace.description}</p></details> : <p>{workspace.description}</p>}
          </div>
          <div className="movie-workspace-meta"><span>{workspace.aspectRatio}</span><span>{formatDuration(workspace.durationSeconds)}</span><span>{workspace.style}</span></div>
        </div>
      </header>

      <div className={`movie-workspace-layout ${activeModule === "story" ? "is-story-layout" : ""} ${activeModule === "scenes" ? layout.sceneShell : ""}`}>
        <ProjectNavigation workspace={workspace} activeModule={activeModule} />

        <section className="movie-workspace-main">
          {!compactRoom && <div className="movie-module-heading"><div><span className="movie-workspace-kicker">{copy.eyebrow}</span><h2>{copy.title}</h2><p>{copy.description}</p></div><span className="movie-module-index">{String(fullMovieModules.findIndex((item) => item.slug === activeModule) + 1).padStart(2, "0")} / {fullMovieModules.length}</span></div>}
          {activeModule === "overview" && overview && <OverviewModule overview={overview} budgetEstimate={budgetEstimate} outputAssetId={outputAssetId} onRefresh={() => api.getMovieOverview(projectId).then(setOverview)} />}
          {activeModule === "production-kit" && <ProductionKitWorkspace projectId={fullProject.id} />}
          {activeModule === "story" && <StoryModule projectId={workspace.id} guideLocked={projectShell?.lockedGuideRevisionNumber != null} />}
          {activeModule === "cast" && <CastModule key={workspace.id} projectId={workspace.id} />}
          {activeModule === "world" && <WorldModule projectId={fullProject.id} />}
          {activeModule === "scenes" && <ScenesModule projectId={fullProject.id} project={fullProject} presets={presets} savingShot={savingShot} onAddShot={addShot} selectedSceneId={selectedSceneId} selectedShotId={selectedShotId} storageKey={movieNavigationKey(user?.id, fullProject)} onSelectScene={selectScenesTarget} onSelectShot={(shotId) => { if (selectedSceneId) selectScenesTarget(selectedSceneId, shotId); }} onGenerate={generateScene} onPlanChange={applyShotPlan} onProjectRefresh={refreshProject}
            director={<details className={layout.drawer}><summary><Sparkles size={16} />{t("movieDeep.directorAssistance")}{selectedShot ? ` · ${movieShotLabel(selectedShot, t("movieBody.shotLabel"))}` : selectedScene ? ` · ${selectedScene.title}` : ""}</summary>
              <MovieDirectorPanel project={fullProject} activeModule={activeModule} selectedScene={selectedScene} selectedShot={selectedShot} onProjectRefresh={refreshProject} />
            </details>} />}
          {activeModule === "storyboard" && storyboard && <OperationalStoryboardModule key={JSON.stringify([user?.id, storyboard.workspaceId, storyboard.id])} accountId={user?.id} onTarget={selectMovieTarget} storyboard={storyboard} onRefresh={refreshStoryboard} onError={setError} />}
          {activeModule === "production" && <MovieProductionWorkspace key={JSON.stringify([user?.id, fullProject.workspaceId, fullProject.id])} accountId={user?.id} project={fullProject} completionPercent={completionPercent} cost={overview?.cost} onTarget={selectMovieTarget} onRefresh={refreshProductionProject} />}
          {activeModule === "selects" && <MovieSelectsWorkspace project={fullProject} />}
          {activeModule === "edit" && <EditModule project={fullProject} onRefresh={refreshProject} />}
          {activeModule === "audio" && <MovieAudioWorkspace project={fullProject} />}
          {activeModule === "qc" && <MovieQualityWorkspace project={fullProject} />}
          {activeModule === "exports" && <MovieExportsWorkspace project={fullProject} />}
          {activeModule === "team" && <MovieTeamWorkspace project={fullProject} />}
          {error && <div className="movie-workspace-error-inline" role="alert"><AlertCircle size={15} aria-hidden="true" /><span>{error}</span><button type="button" onClick={() => void loadProject()}><RefreshCw size={12} /> Retry</button></div>}
        </section>

        {activeModule !== "story" && activeModule !== "scenes" && (project ? <MovieDirectorPanel project={project} activeModule={activeModule} selectedScene={selectedScene} selectedShot={selectedShot} onProjectRefresh={refreshProject} /> : <aside className="movie-director-panel"><div className="movie-director-heading"><span className="movie-workspace-kicker">Director / Inspector</span><SlidersHorizontal size={16} /></div><div className="movie-director-section"><span className="movie-inspector-label">Current module</span><strong>{copy.title}</strong><p>Load the full project room to enable grounded Director proposals.</p></div><div className="movie-director-note"><Sparkles size={14} /><p>Director actions remain scoped to persisted movie project records.</p></div></aside>)}
      </div>
    </div>
  );
}

function OverviewModule({ overview, budgetEstimate, outputAssetId, onRefresh }: { overview: MovieOverview; budgetEstimate: MovieBudgetDirectorEstimate | null; outputAssetId: string | null; onRefresh: () => Promise<void> }) {
  const project = overview.project;
  const [editing, setEditing] = useState(false);
  const copy = inLanguage(useLocale().languagePackId);
  const action = overview.nextActions[0];
  const progressItems = [
    ["Storyboard", overview.progress.storyboard],
    ["Keyframe", overview.progress.keyframe],
    ["Production", overview.progress.production],
    ["Final takes", overview.progress.selectedFinalTakes],
  ] as const;
  const approvalItems = [
    ["Production", overview.approvals.production],
    ["Collaborative reviews", overview.approvals.collaborative],
    ["Screenplay", overview.approvals.screenplay],
    ["Director proposals", overview.approvals.directorProposals],
  ] as const;
  return <div className="movie-overview-command">
    <section>
      <button type="button" className={entry.shortcut} aria-expanded={editing} onClick={()=>setEditing(open=>!open)}>
        {copy("Project settings","إعدادات المشروع","ڕێکخستنەکانی پڕۆژە","项目设置")}
        <span aria-hidden="true">{editing ? "−" : "+"}</span>
      </button>
      {editing && <FullMovieSettingsPanel key={project.id} id={project.id} workspaceId={project.workspaceId}
        onRefresh={onRefresh} close={()=>setEditing(false)}/>}
    </section>
    <section className="movie-command-hero">
      <div className="movie-command-hero-copy"><span className="movie-workspace-kicker">Production command</span><h3>{project.productionStatus === "Draft" ? "The plan is taking shape." : `The film is in ${formatStatus(project.productionStatus)}.`}</h3><p>{project.description || "No project description has been written yet."}</p><div className="movie-command-tags"><span>{formatStatus(project.productionStatus)}</span><span>{project.qualityLevel} quality</span><span>{project.autoDirectorEnabled ? "Auto Director on" : "Auto Director off"}</span></div></div>
      <div className="movie-command-hero-stat"><span>Production</span><strong>{formatPercent(overview.progress.production.percent)}</strong><small>{overview.progress.production.completed} of {overview.progress.production.total || "no"} shots reviewable</small></div>
    </section>

    <section className="movie-command-next"><div><span className="movie-workspace-kicker">Next action</span><h3>{action?.label ?? "No next action"}</h3><p>{action?.reason ?? "There is no deterministic recommendation from the current persisted state."}</p></div>{action && <Link href={`/create/movie/${project.id}/${action.module}`} className="movie-workspace-button is-primary">Open {action.module} <ArrowUpRight size={14} /></Link>}</section>

    <div className="movie-command-metrics">
      <CommandMetric label="Scenes" value={overview.scenes.total} detail={overview.scenes.total ? `${overview.scenes.approved} approved` : "Not started"} icon={<Clapperboard size={17} />} />
      <CommandMetric label="Shots" value={overview.shots.total} detail={overview.shots.total ? `${overview.shots.approved} approved` : "Not planned"} icon={<Target size={17} />} />
      <CommandMetric label="Final takes" value={overview.takes.finalized} detail={`${overview.takes.selected} selected`} icon={<CheckCircle2 size={17} />} />
      <CommandMetric label="Open approvals" value={approvalItems.reduce((sum, [, bucket]) => sum + bucket.pending, 0)} detail={overview.warnings.length ? `${overview.warnings.length} warning${overview.warnings.length === 1 ? "" : "s"}` : "No warnings"} icon={<CircleAlert size={17} />} />
    </div>

    <div className="movie-command-grid">
      <section className="movie-command-section movie-command-progress"><CommandSectionTitle eyebrow="Production path" title="From plan to picture" detail="Real persisted state only" />{progressItems.map(([label, stage]) => <ProgressLine key={label} label={label} stage={stage} />)}</section>
      <section className="movie-command-section"><CommandSectionTitle eyebrow="Project health" title="What is ready" detail="No inferred completion" /><div className="movie-health-list"><HealthLine label="Story" value={overview.story.status === "NotStarted" ? "Not started" : formatStatus(overview.story.status)} tone={overview.story.status === "Approved" ? "ready" : "attention"} /><HealthLine label="Cast" value={overview.cast.total === 0 ? "Not defined" : `${overview.cast.ready ?? 0} / ${overview.cast.total} defined`} tone={overview.cast.total > 0 && overview.cast.ready === overview.cast.total ? "ready" : "attention"} /><HealthLine label="World" value={overview.world.total === 0 ? "Not defined" : `${overview.world.total} records`} tone={overview.world.total > 0 ? "ready" : "attention"} /><HealthLine label="Quality" value={`${project.qualityLevel} · ${project.autoDirectorEnabled ? "Auto Director" : "Manual direction"}`} tone="neutral" /></div></section>
    </div>

    <div className="movie-command-grid movie-command-grid-bottom">
      <section className="movie-command-section"><CommandSectionTitle eyebrow="Approval desk" title="Decisions waiting" detail="Kept separate by source" />{approvalItems.map(([label, bucket]) => <div className="movie-approval-row" key={label}><span>{label}</span><strong className={bucket.pending ? "has-pending" : ""}>{bucket.pending ? `${bucket.pending} pending` : "Clear"}</strong></div>)}</section>
      <section className="movie-command-section"><CommandSectionTitle eyebrow="Production economics" title={overview.cost.isKnown ? "Recorded estimate" : "No estimate recorded yet"} detail="Planning view" /><div className="movie-cost-readout"><div><span>Recorded estimate</span><strong>{formatCost(overview.cost.recordedProviderCostUsd, overview.cost.currency)}</strong></div><div><span>Estimated remaining</span><strong>{formatCost(overview.cost.estimatedRemainingProviderCostUsd, overview.cost.currency)}</strong></div></div><p className="movie-command-note">{overview.cost.note ?? "Estimates are shown for planning only and do not activate charging."}</p></section>
    </div>

    <BudgetDirectorCard estimate={budgetEstimate} />
    {!editing && <MovieProjectDurationEditor key={`${project.id}-${project.durationSeconds}`} projectId={project.id} durationSeconds={project.durationSeconds} canEditDraft={project.status === "Draft" && overview.scenes.total === 0 && overview.shots.total === 0} onUpdated={onRefresh} />}
    <MovieClipSegmentationPanel key={`${project.id}-${project.durationSeconds}`} projectId={project.id} totalDurationSeconds={project.durationSeconds} />

    <div className="movie-command-grid movie-command-grid-bottom"><section className="movie-command-section"><CommandSectionTitle eyebrow="Warnings & blockers" title={overview.warnings.length ? `${overview.warnings.length} signals need attention` : "No active warnings"} detail="Continuity and production" />{overview.warnings.length ? <div className="movie-warning-list">{overview.warnings.map((warning) => <div className={`movie-warning-row is-${warning.severity}`} key={warning.key}><CircleAlert size={14} /><div><strong>{warning.label}</strong><p>{warning.detail}</p></div></div>)}</div> : <HonestEmpty text="No unresolved warnings have been recorded for this project." />}</section><section className="movie-command-section"><CommandSectionTitle eyebrow="Recent activity" title="Meaningful changes" detail="Latest persisted records" />{overview.recentActivity.length ? <div className="movie-activity-list">{overview.recentActivity.map((item) => <div className="movie-activity-row" key={item.key}><Clock3 size={14} /><div><strong>{item.label}</strong><span>{item.detail}</span></div><time dateTime={item.occurredAt}>{formatRelativeDate(item.occurredAt)}</time></div>)}</div> : <HonestEmpty text="Activity will appear after a project record changes." />}</section></div>

    {outputAssetId ? <section className="movie-generated-surface movie-command-output"><div className="movie-surface-heading"><div><span className="movie-workspace-kicker">Latest output</span><h3>Reviewable project output</h3></div><span className="movie-surface-status"><span className="is-ready" /> Ready</span></div><div className="movie-generated-video"><video src={assetFileUrl(outputAssetId, true)} controls preload="metadata" aria-label={project.title} /><div className="movie-generated-video-caption"><Play size={14} /> {project.title}</div></div></section> : <section className="movie-command-empty"><Film size={20} /><div><span className="movie-workspace-kicker">Latest output</span><h3>No output yet</h3><p>No generated footage yet. The plan is visible above; real output will appear here when the persisted production workflow creates one.</p></div></section>}
  </div>;
}

function BudgetDirectorCard({ estimate }: { estimate: MovieBudgetDirectorEstimate | null }) {
  const savings = estimate?.savings ?? null;
  return <section className="movie-command-section movie-budget-director-card"><CommandSectionTitle eyebrow="Budget Director" title="Spend less before you finish" detail="Estimate only" /><p className="movie-command-note">Lock references, review low-cost drafts, salvage usable ranges, and reserve mastering for selected takes.</p>{estimate && savings ? <><div className="movie-budget-compare"><div><span>Naive high-cost path</span><strong>{formatRange(estimate.naivePath.minimumAmountUsd, estimate.naivePath.maximumAmountUsd, estimate.currency)}</strong><small>{estimate.naivePath.generationUnits} generation units</small></div><div><span>Optimized path</span><strong>{formatRange(estimate.optimizedPath.minimumAmountUsd, estimate.optimizedPath.maximumAmountUsd, estimate.currency)}</strong><small>{estimate.optimizedPath.generationUnits} generation units</small></div></div><div className="movie-budget-savings"><span>Estimated avoided cost</span><strong>{savings.maximumAmountUsd === null ? "Unavailable" : formatRange(savings.minimumAmountUsd, savings.maximumAmountUsd, estimate.currency)}</strong><small>{savings.maximumPercent === null ? "Complete pricing is required" : `${savings.minimumPercent}–${savings.maximumPercent}% range · ${savings.basis}`}</small></div><p className="movie-command-note">{savings.actualSavingsAvailable ? `Actual savings: ${formatCost(savings.actualSavingsUsd, estimate.currency)}` : "Actual savings are not claimed. Completed ledger evidence is required."}</p></> : <p className="movie-command-note">Budget preview is loading. No generation or charge starts from this view.</p>}</section>;
}
function CommandSectionTitle({ eyebrow, title, detail }: { eyebrow: string; title: string; detail: string }) { return <div className="movie-command-section-title"><div><span className="movie-workspace-kicker">{eyebrow}</span><h3>{title}</h3></div><small>{detail}</small></div>; }
function CommandMetric({ label, value, detail, icon }: { label: string; value: number; detail: string; icon: ReactNode }) { return <div className="movie-command-metric"><span className="movie-command-metric-icon">{icon}</span><div><span>{label}</span><strong>{value}</strong><small>{detail}</small></div></div>; }
function ProgressLine({ label, stage }: { label: string; stage: MovieOverview["progress"]["storyboard"] }) { return <div className="movie-progress-line"><div><span>{label}</span><strong>{stage.percent === null ? "Not started" : `${stage.percent}%`}</strong></div><div className="movie-progress-track"><span style={{ width: `${stage.percent ?? 0}%` }} /></div><small>{stage.total === 0 ? "No persisted shot plan" : `${stage.completed} of ${stage.total} complete`}</small></div>; }
function HealthLine({ label, value, tone }: { label: string; value: string; tone: "ready" | "attention" | "neutral" }) { return <div className="movie-health-line"><span>{label}</span><strong className={`is-${tone}`}>{value}</strong></div>; }
function HonestEmpty({ text }: { text: string }) { return <div className="movie-honest-empty"><span />{text}</div>; }
function formatStatus(value: string) { return value.replace(/([a-z])([A-Z])/g, "$1 $2"); }
function formatPercent(value: number | null) { return value === null ? "—" : `${value}%`; }
function formatCost(value: number | null, currency: string) { return value === null ? "Not available" : `${currency} ${value.toFixed(2)}`; }
function formatRange(minimum: number | null, maximum: number | null, currency: string) { return minimum === null || maximum === null ? "Not available" : minimum === maximum ? `${currency} ${maximum.toFixed(2)}` : `${currency} ${minimum.toFixed(2)}–${maximum.toFixed(2)}`; }
function formatRelativeDate(value: string) { const date = new Date(value); return Number.isNaN(date.getTime()) ? "Recently" : date.toLocaleDateString(undefined, { month: "short", day: "numeric" }); }


type StorySection = "Premise" | "Logline" | "Synopsis" | "Treatment" | "Screenplay";
const storySections: StorySection[] = ["Premise", "Logline", "Synopsis", "Treatment", "Screenplay"];
const screenplayElementTypes: MovieScreenplayElementType[] = ["Action", "Dialogue", "Parenthetical", "Transition", "Note"];

type StorySectionPresentation = {
  title: string;
  navDetail: string;
  description: string;
};

const storySectionPresentation: Record<StorySection, StorySectionPresentation> = {
  Premise: { title: "Premise", navDetail: "Dramatic engine", description: "The essential human tension that makes this film worth telling." },
  Logline: { title: "Logline", navDetail: "One clear promise", description: "A concise, decision-ready expression of the protagonist, goal, pressure, and stakes." },
  Synopsis: { title: "Synopsis", navDetail: "Complete arc", description: "The story in grounded prose: setup, turns, escalation, and consequence." },
  Treatment: { title: "Treatment", navDetail: "Prose map", description: "A scene-aware narrative pass that prepares the film for structured pages." },
  Screenplay: { title: "Screenplay", navDetail: "Structured pages", description: "Typed story blocks remain usable by the downstream scene and production rooms." },
};

function storyAuthorshipLabel(authorship: MovieStoryRevisionInput["authorship"]) {
  if (authorship === "AiSuggested") return "AI suggested";
  if (authorship === "HumanEdited") return "Human edited";
  return "Human authored";
}

function storyAuthorshipDescription(authorship: MovieStoryRevisionInput["authorship"]) {
  if (authorship === "AiSuggested") return "AI-generated material is visible as a suggestion until a human reviews and revises it.";
  if (authorship === "HumanEdited") return "A human has materially revised an earlier suggestion or prior pass.";
  return "This revision is written or materially authored by a human.";
}

function storyAuthorshipTone(authorship: MovieStoryRevisionInput["authorship"]) {
  if (authorship === "AiSuggested") return "is-ai";
  if (authorship === "HumanEdited") return "is-human-edited";
  return "is-human";
}

function sectionForDirectorApply(proposal: DirectorProposal, requestedAction: DirectorStoryAction): StorySection {
  const changedFields = proposal.storyReview?.changes.map((change) => `${change.field} ${change.target ?? ""}`.toLowerCase()).join(" ") ?? "";
  const directlyChanged = storySections.find((candidate) => changedFields.includes(candidate.toLowerCase()));
  if (directlyChanged) return directlyChanged;
  if (["screenplay", "scene", "dialogue", "passage", "pacing"].some((term) => changedFields.includes(term))) return "Screenplay";

  const sectionByAction: Record<DirectorStoryAction, StorySection> = {
    develop_premise: "Premise",
    improve_logline: "Logline",
    expand_synopsis: "Synopsis",
    create_refine_treatment: "Treatment",
    propose_screenplay_scene: "Screenplay",
    rewrite_selected_passage: "Screenplay",
    improve_dialogue: "Screenplay",
    tighten_pacing: "Screenplay",
    identify_story_inconsistencies: "Screenplay",
  };
  return sectionByAction[requestedAction];
}

function emptyStoryDraft(): MovieStoryRevisionInput {
  return { premise: "", logline: "", synopsis: "", treatment: "", authorship: "Human", changeSummary: "", scenes: [] };
}

function revisionToDraft(revision: MovieStoryRevision): MovieStoryRevisionInput {
  return { premise: revision.premise, logline: revision.logline, synopsis: revision.synopsis, treatment: revision.treatment, authorship: revision.authorship, parentRevisionId: revision.parentRevisionId, changeSummary: revision.changeSummary ?? "", scenes: revision.scenes.map((scene) => ({ sceneIdentifier: scene.sceneIdentifier, actNumber: scene.actNumber, sequenceNumber: scene.sequenceNumber, movieSceneId: scene.movieSceneId, slugline: scene.slugline, synopsis: scene.synopsis, elements: scene.elements.map((element) => ({ elementType: element.elementType, content: element.content, characterName: element.characterName, parenthetical: element.parenthetical })) })) };
}

export function StoryModule({ projectId, guideLocked }: { projectId: string; guideLocked: boolean }) {
  const { t } = useLocale();
  const { revalidatingSession } = useAuth();
  const [story, setStory] = useState<MovieStory | null>(null);
  const [draft, setDraft] = useState<MovieStoryRevisionInput>(emptyStoryDraft);
  const [selectedRevision, setSelectedRevision] = useState<MovieStoryRevision | null>(null);
  const [draftRevisionId, setDraftRevisionId] = useState<string | null>(null);
  const [section, setSection] = useState<StorySection>("Screenplay");
  const [loading, setLoading] = useState(true);
  const [saving, setSaving] = useState(false);
  const [dirty, setDirty] = useState(false);
  const [savedAt, setSavedAt] = useState<Date | null>(null);
  const [error, setError] = useState("");
  const [storyProposal, setStoryProposal] = useState<DirectorProposal | null>(null);
  const [storyAction, setStoryAction] = useState<DirectorStoryAction>("develop_premise");
  const [storySceneId, setStorySceneId] = useState<string | null>(null);
  const [proposalState, setProposalState] = useState<"idle" | "pending" | "retry">("idle");
  const [storyBusy, setStoryBusy] = useState(false);
  const [focusAfterDirectorApply, setFocusAfterDirectorApply] = useState<StorySection | null>(null);
  // Slow networks can leave a save or a revision read in flight while the editor
  // moves on (typing, a newer revision click, or a project switch). The epoch
  // fences those async continuations so a stale response never replays over the
  // live editor, and draftRef lets a save confirm only the snapshot it sent.
  const editorEpoch = useRef(0);
  const draftRef = useRef(draft);
  const failedSaveSnapshot = useRef<MovieStoryRevisionInput | null>(null);
  useEffect(() => { draftRef.current = draft; }, [draft]);
  useEffect(() => { editorEpoch.current += 1; }, [projectId]);

  useEffect(() => {
    let mounted = true;
    void api.getMovieStory(projectId).then((result) => {
      if (!mounted) return;
      setStory(result);
      const current = result.currentRevision;
      setDraft(current ? revisionToDraft(current) : emptyStoryDraft());
      setSelectedRevision(current);
      setDraftRevisionId(current?.status === "Draft" ? current.id : null);
    }).catch((cause) => {
      if (!mounted) return;
      if (typeof cause === "object" && cause !== null && "status" in cause && (cause as { status?: number }).status === 404) {
        setStory({ id: "local-story", movieProjectId: projectId, workspaceId: "", premise: "", logline: "", synopsis: "", treatment: "", approvalState: "Draft", currentRevisionId: null, approvedRevisionId: null, createdAt: new Date().toISOString(), updatedAt: new Date().toISOString(), currentRevision: null, approvedRevision: null, revisions: [], canEdit: true, canApprove: false });
        setDraft(emptyStoryDraft());
        setSelectedRevision(null);
      } else setError(cause instanceof Error ? cause.message : "The story could not be loaded.");
    }).finally(() => { if (mounted) setLoading(false); });
    return () => { mounted = false; };
  }, [projectId]);

  async function saveDraft() {
    if (!story?.canEdit || saving) return false;
    const snapshot = draft;
    const epoch = editorEpoch.current;
    const superseded = () => epoch !== editorEpoch.current;
    setSaving(true);
    setError("");
    try {
      if (draftRevisionId) {
        const saved = await api.updateMovieStoryDraft(projectId, draftRevisionId, snapshot);
        const latest = await api.getMovieStory(projectId);
        if (superseded()) return false;
        setStory(latest);
        setSelectedRevision(saved);
      } else {
        const next = await api.createMovieStoryRevision(projectId, { ...snapshot, parentRevisionId: story.currentRevisionId });
        if (superseded()) return false;
        setStory(next);
        setSelectedRevision(next.currentRevision);
        setDraftRevisionId(next.currentRevisionId);
      }
      // Clear dirty only while the editor still holds the exact snapshot the
      // request sent; edits typed during a slow save keep the flag raised so the
      // debounce effect re-arms and a follow-up save carries them to the server.
      if (draftRef.current === snapshot) setDirty(false);
      failedSaveSnapshot.current = null;
      setSavedAt(new Date());
      return draftRef.current === snapshot;
    } catch (cause) {
      if (superseded()) return false;
      failedSaveSnapshot.current = snapshot;
      setError(`${cause instanceof Error ? cause.message : "The draft could not be saved."} Your edits are still on this page. Select Save draft to retry.`);
      return false;
    } finally {
      setSaving(false);
    }
  }

  useEffect(() => {
    if (failedSaveSnapshot.current === draft || revalidatingSession || !dirty || saving || !story?.canEdit || !draft.premise.trim() || !draft.logline.trim() || !draft.synopsis.trim() || !draft.treatment.trim()) return;
    const timer = window.setTimeout(() => { void saveDraft(); }, 1800);
    return () => window.clearTimeout(timer);
    // The draft object is intentionally observed through the dirty flag to debounce editor input.
    // 'saving' is a dependency so an edit that arrived mid-flight re-arms the timer the moment
    // the in-flight save settles, giving the late keystrokes a follow-up save.
  }, [dirty, saving, draft, revalidatingSession]);

  function updateDraft(patch: Partial<MovieStoryRevisionInput>) {
    setDraft((current) => ({ ...current, ...patch }));
    setDirty(true);
  }

  function updateScene(index: number, patch: Partial<MovieStoryRevisionInput["scenes"][number]>) {
    updateDraft({ scenes: draft.scenes.map((scene, sceneIndex) => sceneIndex === index ? { ...scene, ...patch } : scene) });
  }

  function updateElement(sceneIndex: number, elementIndex: number, patch: Partial<MovieStoryRevisionInput["scenes"][number]["elements"][number]>) {
    updateScene(sceneIndex, { elements: draft.scenes[sceneIndex].elements.map((element, index) => index === elementIndex ? { ...element, ...patch } : element) });
  }

  function addScene() {
    updateDraft({ scenes: [...draft.scenes, { sceneIdentifier: `SCENE-${draft.scenes.length + 1}`, actNumber: 1, sequenceNumber: draft.scenes.length + 1, slugline: "INT./EXT. LOCATION - TIME", synopsis: "", elements: [{ elementType: "Action", content: "", characterName: null, parenthetical: null }] }] });
  }

  function newDraftFromCurrent() {
    if (!story?.currentRevision) return;
    setDraft({ ...revisionToDraft(story.currentRevision), parentRevisionId: story.currentRevision.id, changeSummary: "New story pass" });
    setSelectedRevision(null);
    setDraftRevisionId(null);
    setDirty(true);
  }

  async function submit() {
    try {
      if (dirty && !(await saveDraft())) return;
      const latest = await api.getMovieStory(projectId);
      const revisionId = latest.currentRevisionId ?? draftRevisionId;
      if (!revisionId) return;
      const revision = await api.submitMovieStoryRevision(projectId, revisionId);
      setStory(await api.getMovieStory(projectId));
      setSelectedRevision(revision);
      setDraftRevisionId(revision.id);
      setDirty(false);
    } catch (cause) { setError(cause instanceof Error ? cause.message : "The revision could not be submitted."); }
  }

  async function approve() {
    if (!story?.canApprove) return;
    try {
      if (dirty && !(await saveDraft())) return;
      const latest = await api.getMovieStory(projectId);
      const revisionId = latest.currentRevisionId ?? draftRevisionId;
      if (!revisionId) return;
      await api.approveMovieStoryRevision(projectId, revisionId);
      const refreshed = await api.getMovieStory(projectId);
      setStory(refreshed);
      setSelectedRevision(refreshed.currentRevision);
      setDraftRevisionId(null);
      setDirty(false);
    } catch (cause) { setError(cause instanceof Error ? cause.message : "The revision could not be approved."); }
  }

  async function inspectRevision(revisionId: string) {
    const epoch = editorEpoch.current += 1;
    const superseded = () => epoch !== editorEpoch.current;
    try {
      const revision = await api.getMovieStoryRevision(projectId, revisionId);
      // Only the most recent revision click may take over the editor; a slower
      // response for an earlier click must not replay its content on top.
      if (superseded()) return;
      setSelectedRevision(revision);
      setDraft(revisionToDraft(revision));
      setDraftRevisionId(revision.status === "Draft" ? revision.id : null);
      setDirty(false);
    } catch (cause) {
      if (superseded()) return;
      setError(cause instanceof Error ? cause.message : "That revision could not be opened.");
    }
  }

  async function createStoryProposal() {
    if (storyBusy || !guideLocked) return;
    setProposalState("pending");
    setStoryBusy(true);
    setError("");
    try {
      const result = await api.createMovieDirectorProposal(projectId, { storyAction, targetSceneId: storySceneId });
      setStoryProposal(result.proposal);
      setProposalState("idle");
    } catch (cause) {
      setProposalState("retry");
      setError(cause instanceof Error ? cause.message : "The Director proposal could not be created.");
    } finally { setStoryBusy(false); }
  }

  async function reviewStoryProposal(approve: boolean) {
    if (!storyProposal) return;
    setStoryBusy(true);
    try {
      const result = approve ? await api.approveMovieDirectorProposal(storyProposal.id) : await api.rejectMovieDirectorProposal(storyProposal.id);
      setStoryProposal(result);
    } catch (cause) { setError(cause instanceof Error ? cause.message : "The proposal review could not be saved."); }
    finally { setStoryBusy(false); }
  }

  async function applyStoryProposal() {
    const action = storyProposal?.actions.find((item) => item.actionType === "story_assistance");
    if (!storyProposal || !action || storyProposal.status !== "Approved") return;
    setStoryBusy(true);
    try {
      const result = await api.executeMovieDirectorAction(action.id);
      if (result.action.status !== "Succeeded") throw new Error(result.result.safeMessage);
      const changedSection = sectionForDirectorApply(storyProposal, storyAction);
      const nextStory = await api.getMovieStory(projectId);
      setStory(nextStory);
      setSelectedRevision(nextStory.currentRevision);
      setDraft(nextStory.currentRevision ? revisionToDraft(nextStory.currentRevision) : emptyStoryDraft());
      setDraftRevisionId(nextStory.currentRevision?.status === "Draft" ? nextStory.currentRevision.id : null);
      setDirty(false);
      setSection(changedSection);
      setFocusAfterDirectorApply(changedSection);
      setStoryProposal(null);
    } catch (cause) { setError(cause instanceof Error ? cause.message : "The approved Story proposal could not be applied."); }
    finally { setStoryBusy(false); }
  }

  useEffect(() => {
    if (!focusAfterDirectorApply || focusAfterDirectorApply !== section) return;
    const frame = window.requestAnimationFrame(() => {
      const target = document.getElementById(`story-editor-${focusAfterDirectorApply.toLowerCase()}`);
      if (target instanceof HTMLElement) {
        target.focus({ preventScroll: true });
        target.scrollIntoView({
          block: "start",
          behavior: window.matchMedia("(prefers-reduced-motion: reduce)").matches ? "auto" : "smooth",
        });
      }
      setFocusAfterDirectorApply(null);
    });
    return () => window.cancelAnimationFrame(frame);
  }, [focusAfterDirectorApply, section]);

  if (loading) return <div className="movie-story-loading"><span className="loading-spinner" /><p>{t("movieBody.loading")}</p></div>;
  if (!story) return <div className="movie-module-empty"><BookOpen size={20} /><strong>{t("movieModule.story.label")}</strong><p>{error || t("movieBody.story.briefSource")}</p></div>;

  const current = story.currentRevision;
  const approved = story.approvedRevision;
  const status = selectedRevision?.status ?? "New draft";
  const canEdit = story.canEdit && (!selectedRevision || (selectedRevision.status === "Draft" && selectedRevision.id === story.currentRevisionId));

  const presentation = storySectionPresentation[section];
  const provenanceTone = storyAuthorshipTone(draft.authorship);

  return <div className="movie-story-workspace">
    <section className="movie-story-statusbar">
      <div><span className="movie-workspace-kicker">{t("movieModule.story.eyebrow")}</span><p className="movie-story-statusbar-title">{t("movieModule.story.title")}</p><p>{t("movieModule.story.description")}</p></div>
      <div className="movie-story-actions"><span className={`movie-story-state is-${story.approvalState.toLowerCase()}`}><span />{story.approvalState === "Approved" ? "Approved story" : story.approvalState === "InReview" ? "In review" : "Draft workspace"}</span>{savedAt && <small>Saved {savedAt.toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" })}</small>}{story.canEdit && <button type="button" className="movie-workspace-button is-quiet" onClick={() => void saveDraft()} disabled={saving || !dirty}>{saving ? t("movieBody.loading") : <><Save size={13} /> {t("movieDeep.saveDraft")}</>}</button>}{story.canEdit && current?.status === "Approved" && <button type="button" className="movie-workspace-button is-quiet" onClick={newDraftFromCurrent}><Plus size={13} /> New revision</button>}{story.canEdit && draftRevisionId && current?.status === "Draft" && <button type="button" className="movie-workspace-button is-primary" onClick={() => void submit()} disabled={saving}>{t("movieDeep.sendForReview")}</button>}{story.canApprove && draftRevisionId && <button type="button" className="movie-workspace-button is-approve" onClick={() => void approve()} disabled={saving}>{t("movieDeep.approveRevision")}</button>}</div>
    </section>
    {error && <div className="movie-workspace-error-inline" role="alert"><span>{error}</span><SupportLink topic="Movie Studio" /></div>}
    {approved && <div className="movie-story-approval-banner"><LockKeyhole size={15} /><div><strong>Approved screenplay · Revision {approved.revisionNumber}</strong><span>Downstream Director and scene breakdown should use this revision. Your current draft remains separate.</span></div></div>}
    {!approved && <div className="movie-story-approval-banner is-muted"><BookOpen size={15} /><div><strong>No approved screenplay yet</strong><span>Finish a human review before production decisions treat this story as authoritative.</span></div></div>}
    <section className="movie-workspace-section movie-director-story-assist"><div className="movie-section-head"><div><span className="movie-workspace-kicker">{t("movieDeep.directorAssistance")}</span><h3>Propose, review, then apply</h3></div><Sparkles size={17} /></div><p className="movie-story-safety-note">The Director uses the locked guide, current or approved Story, selected scene, and bounded Cast / World references. It never silently rewrites an approved revision.</p>{!guideLocked && <div className="movie-workspace-error-inline" role="alert"><LockKeyhole size={15} /><span>Lock the Movie Guide before creating a Story Director proposal.</span><Link href={`/create/movie/${projectId}/cast`}>Open Cast to lock it</Link></div>}<div className="movie-story-assist-controls"><label><span>Action</span><select style={{ colorScheme: "dark", backgroundColor: "#152735", color: "#f1f7fa", WebkitTextFillColor: "#f1f7fa", border: "1px solid #587181", borderRadius: 10, minHeight: 44, width: "100%", padding: "8px 12px", fontSize: 16 }} disabled={storyBusy} value={storyAction} onChange={(event) => { setProposalState("idle"); setStoryAction(event.target.value as DirectorStoryAction); }}><option value="develop_premise">Develop my story</option><option value="improve_logline">Improve logline</option><option value="expand_synopsis">Expand synopsis</option><option value="create_refine_treatment">Create / refine treatment</option><option value="propose_screenplay_scene">Propose screenplay scene</option><option value="rewrite_selected_passage">Rewrite selected passage</option><option value="improve_dialogue">Improve dialogue</option><option value="tighten_pacing">Tighten pacing</option><option value="identify_story_inconsistencies">Identify story inconsistencies</option></select></label>{(current?.scenes.length ?? approved?.scenes.length ?? 0) > 0 && <label><span>Target scene</span><select disabled={storyBusy} value={storySceneId ?? ""} onChange={(event) => { setProposalState("idle"); setStorySceneId(event.target.value || null); }}><option value="">Choose a scene</option>{(current?.scenes ?? approved?.scenes ?? []).map((scene) => <option key={scene.id} value={scene.id}>{scene.sceneIdentifier} · {scene.slugline}</option>)}</select></label>}<button className="movie-workspace-button is-primary" type="button" onClick={() => void createStoryProposal()} disabled={storyBusy || !guideLocked}>{proposalState === "pending" ? <DirectorProposalProgress /> : storyBusy ? "Working…" : proposalState === "retry" ? <RetryProposalLabel /> : "Create proposal"}</button></div></section>
    {storyProposal?.storyReview && <StoryProposalReview proposal={storyProposal} busy={storyBusy} onReview={(approveProposal) => void reviewStoryProposal(approveProposal)} onApply={() => void applyStoryProposal()} />}
    <div className="movie-story-editor-layout">
      <nav className="movie-story-sections" aria-label={t("movieDeep.storySections")}>
        <div className="movie-story-section-context"><span className="movie-inspector-label">{t("movieDeep.currentSection")}</span><strong>{section}</strong><small>{presentation.navDetail}</small></div>
        {storySections.map((item) => <button type="button" key={item} className={section === item ? "is-active" : ""} onClick={() => setSection(item)} aria-current={section === item ? "step" : undefined} aria-pressed={section === item} aria-controls={`story-editor-${item.toLowerCase()}`}><span className="movie-story-section-copy"><strong>{item}</strong><small>{storySectionPresentation[item].navDetail}</small></span><ChevronRight size={13} aria-hidden="true" /></button>)}
        <div className="movie-story-provenance"><span className="movie-inspector-label">Revision provenance</span><span className={`movie-story-provenance-badge ${provenanceTone}`}>{draft.authorship === "AiSuggested" ? <Sparkles size={12} /> : <PencilRuler size={12} />}{storyAuthorshipLabel(draft.authorship)}</span><p>{storyAuthorshipDescription(draft.authorship)}</p></div>
      </nav>
      <article className={`movie-story-manuscript is-${section.toLowerCase()}`} aria-labelledby="story-current-section">
        <header className="movie-story-manuscript-head"><div><span className="movie-workspace-kicker">Current manuscript section</span><h4 id="story-current-section">{presentation.title}</h4><p>{presentation.description}</p></div><div className="movie-story-manuscript-meta"><span className={`movie-story-provenance-badge ${provenanceTone}`}>{draft.authorship === "AiSuggested" ? <Sparkles size={12} /> : <PencilRuler size={12} />}{storyAuthorshipLabel(draft.authorship)}</span><span className="movie-story-revision-chip">{status} · Revision {selectedRevision?.revisionNumber ?? "new"}</span></div></header>
        {section === "Screenplay" ? <ScreenplayEditor draft={draft} editable={canEdit} onUpdateDraft={updateDraft} onUpdateScene={updateScene} onUpdateElement={updateElement} onAddScene={addScene} /> : <StoryTextEditor section={section} draft={draft} editable={canEdit} onUpdate={(value) => updateDraft({ [section.toLowerCase()]: value } as Partial<MovieStoryRevisionInput>)} />}
      </article>
      <aside className="movie-story-history" aria-label={t("movieDeep.revisionHistory")}><div className="movie-section-head"><div><span className="movie-workspace-kicker">Version control</span><h4>{t("movieDeep.revisionHistory")}</h4></div><span className="movie-section-count">{story.revisions.length} passes</span></div>{story.revisions.length ? <div className="movie-story-history-list">{story.revisions.map((revision) => <button type="button" className={`movie-story-history-item ${revision.id === story.currentRevisionId ? "is-current" : ""} ${revision.id === story.approvedRevisionId ? "is-approved" : ""}`} key={revision.id} onClick={() => void inspectRevision(revision.id)} aria-current={revision.id === selectedRevision?.id ? "true" : undefined}><span>Revision {revision.revisionNumber}</span><strong>{revision.status}</strong><small>{storyAuthorshipLabel(revision.authorship)} · {revision.changeSummary || "No change note"}</small></button>)}</div> : <p className="movie-story-history-empty">Your first saved pass will appear here.</p>}<div className="movie-story-history-note"><ShieldCheck size={14} /><span>Approved and rejected revisions are immutable.</span></div></aside>
    </div>
  </div>;
}

function StoryProposalReview({ proposal, busy, onReview, onApply }: { proposal: DirectorProposal; busy: boolean; onReview: (approve: boolean) => void; onApply: () => void }) {
  const review = proposal.storyReview!;
  return <section className="movie-workspace-section movie-story-proposal-review"><div className="movie-section-head"><div><span className="movie-workspace-kicker">Proposal review · {proposal.status}</span><h3>{proposal.title}</h3></div><span className="movie-section-count">{review.appliesToStory ? "Revision candidate" : "Review only"}</span></div><p>{proposal.summary}</p>{review.changes.map((change) => <div className="movie-story-diff" key={`${change.field}-${change.target}`}><span className="movie-inspector-label">{change.field}</span><div><article><small>Existing content</small><p>{change.existingContent}</p></article><article className="is-proposed"><small>Proposed content</small><p>{change.proposedContent}</p></article></div></div>)}{review.findings.length > 0 && <div className="movie-story-findings"><strong>Grounded Director findings</strong><ul>{review.findings.map((finding, index) => <li key={`${finding.category}-${finding.affectedTarget.targetId ?? "project"}-${index}`}><div><b>{finding.findingType.replaceAll("_", " ")}</b><span> · {finding.severity} · {finding.category.replaceAll("_", " ")} · {Math.round(finding.confidence * 100)}% confidence</span></div><p>{finding.explanation}</p><small>Suggested correction: {finding.suggestedCorrection}</small>{finding.uncertainty && <small>Uncertainty: {finding.uncertainty}</small>}<details><summary>Evidence</summary><ul>{finding.evidence.map((evidence, evidenceIndex) => <li key={`${evidence.source}-${evidenceIndex}`}><b>{evidence.source}</b>{evidence.revision && ` · ${evidence.revision}`}<br />{evidence.excerpt}</li>)}</ul></details></li>)}</ul></div>}{review.findings.length === 0 && !review.appliesToStory && <div className="movie-story-findings"><strong>No grounded inconsistencies found</strong><p>The bounded Story, locked Guide, and available continuity records did not produce a typed finding. This is not a claim that unstated story meaning is consistent.</p></div>}<div className="movie-story-review-actions">{proposal.status === "PendingApproval" && <><button className="movie-workspace-button is-primary" type="button" onClick={() => onReview(true)} disabled={busy}>Accept proposal</button><button className="movie-workspace-button" type="button" onClick={() => onReview(false)} disabled={busy}>Reject</button></>}{proposal.status === "Approved" && review.appliesToStory && <button className="movie-workspace-button is-primary" type="button" onClick={onApply} disabled={busy}>Apply to editable Story revision</button>}{proposal.status === "Approved" && !review.appliesToStory && <span className="movie-story-approved-note">Findings accepted. No Story text was changed.</span>}</div></section>;
}


function StoryTextEditor({ section, draft, editable, onUpdate }: { section: Exclude<StorySection, "Screenplay">; draft: MovieStoryRevisionInput; editable: boolean; onUpdate: (value: string) => void }) {
  const key = section.toLowerCase() as "premise" | "logline" | "synopsis" | "treatment";
  const textareaRef = useRef<HTMLTextAreaElement>(null);
  const hints: Record<typeof key, string> = { premise: "What is the human truth or dramatic engine?", logline: "Who wants what, what stands in the way, and why now?", synopsis: "The complete story arc in clear, grounded prose.", treatment: "A scene-aware prose map of the story before pages." };

  function resizeTextarea(target: HTMLTextAreaElement) {
    target.style.height = "0px";
    target.style.height = `${target.scrollHeight}px`;
  }

  useEffect(() => {
    if (textareaRef.current) resizeTextarea(textareaRef.current);
  }, [key, draft[key]]);

  return <div className={`movie-story-text-editor is-${key}`}><p className="movie-story-writing-prompt" id={`story-editor-${key}-hint`}>{hints[key]}</p><textarea ref={textareaRef} id={`story-editor-${key}`} aria-label={section} aria-describedby={`story-editor-${key}-hint`} value={draft[key]} onInput={(event) => resizeTextarea(event.currentTarget)} onChange={(event) => onUpdate(event.target.value)} disabled={!editable} placeholder={`Write the ${section.toLowerCase()}…`} /><span className="movie-story-character-count">{draft[key].length.toLocaleString()} characters</span></div>;
}

function ScreenplayEditor({ draft, editable, onUpdateDraft, onUpdateScene, onUpdateElement, onAddScene }: { draft: MovieStoryRevisionInput; editable: boolean; onUpdateDraft: (patch: Partial<MovieStoryRevisionInput>) => void; onUpdateScene: (index: number, patch: Partial<MovieStoryRevisionInput["scenes"][number]>) => void; onUpdateElement: (sceneIndex: number, elementIndex: number, patch: Partial<MovieStoryRevisionInput["scenes"][number]["elements"][number]>) => void; onAddScene: () => void }) {
  return <div className="movie-screenplay-editor" id="story-editor-screenplay" tabIndex={-1} aria-label="Screenplay editor"><div className="movie-screenplay-toolbar"><span>{draft.scenes.length} scenes</span><span>Structured pages</span><label>Authorship<select aria-label="Revision authorship" value={draft.authorship} onChange={(event) => onUpdateDraft({ authorship: event.target.value as MovieStoryRevisionInput["authorship"] })} disabled={!editable}><option value="Human">Human</option><option value="HumanEdited">Human edited</option><option value="AiSuggested">AI suggested</option></select></label></div>{draft.scenes.length ? draft.scenes.map((scene, sceneIndex) => <article className="movie-screenplay-scene" key={`${scene.sceneIdentifier}-${sceneIndex}`}><header><span className="movie-screenplay-scene-number">{String(sceneIndex + 1).padStart(2, "0")}</span><div><input aria-label={`Scene ${sceneIndex + 1} identifier`} value={scene.sceneIdentifier} onChange={(event) => onUpdateScene(sceneIndex, { sceneIdentifier: event.target.value })} disabled={!editable} /><input className="movie-screenplay-slugline" aria-label={`Scene ${sceneIndex + 1} heading`} value={scene.slugline} onChange={(event) => onUpdateScene(sceneIndex, { slugline: event.target.value })} disabled={!editable} /></div><span className="movie-screenplay-scene-meta">Act {scene.actNumber ?? "—"} · Seq {scene.sequenceNumber ?? "—"}</span></header><textarea rows={3} dir="auto" className={`movie-screenplay-scene-note ${screenplay.synopsis}`} aria-label={`Scene ${sceneIndex + 1} synopsis`} value={scene.synopsis ?? ""} onChange={(event) => onUpdateScene(sceneIndex, { synopsis: event.target.value })} disabled={!editable} placeholder="Scene intention / beat" />{scene.elements.map((element, elementIndex) => (
    <div className={`movie-screenplay-element is-${element.elementType.toLowerCase()} ${screenplay.element}`} key={`${scene.sceneIdentifier}-${elementIndex}`}>
      <div className={screenplay.controls}>
        <select aria-label={`Scene ${sceneIndex + 1} element ${elementIndex + 1} type`} value={element.elementType} onChange={(event) => onUpdateElement(sceneIndex, elementIndex, { elementType: event.target.value as MovieScreenplayElementType })} disabled={!editable}>{screenplayElementTypes.map((type) => <option key={type} value={type}>{type}</option>)}</select>
        {editable && <button type="button" aria-label="Remove screenplay element" onClick={() => onUpdateScene(sceneIndex, { elements: scene.elements.filter((_, index) => index !== elementIndex) })}><Trash2 size={13} /></button>}
      </div>
      {element.elementType === "Dialogue" && (
        <div className={screenplay.speaker}>
          <label>Character<input aria-label={`Scene ${sceneIndex + 1} element ${elementIndex + 1} character`} value={element.characterName ?? ""} onChange={(event) => onUpdateElement(sceneIndex, elementIndex, { characterName: event.target.value })} disabled={!editable} placeholder="CHARACTER" /></label>
          <label>Delivery<input aria-label={`Scene ${sceneIndex + 1} element ${elementIndex + 1} parenthetical`} value={element.parenthetical ?? ""} onChange={(event) => onUpdateElement(sceneIndex, elementIndex, { parenthetical: event.target.value })} disabled={!editable} placeholder="(parenthetical)" /></label>
        </div>
      )}
      {element.elementType === "Transition" ? (
        <input dir="auto" aria-label={`Scene ${sceneIndex + 1} transition`} value={element.content} onChange={(event) => onUpdateElement(sceneIndex, elementIndex, { content: event.target.value })} disabled={!editable} placeholder="CUT TO:" />
      ) : (
        <textarea rows={4} dir="auto" aria-label={`Scene ${sceneIndex + 1} element ${elementIndex + 1} content`} value={element.content} onChange={(event) => onUpdateElement(sceneIndex, elementIndex, { content: event.target.value })} disabled={!editable} placeholder={element.elementType === "Action" ? "Describe what we see and hear…" : "Write the page…"} />
      )}
    </div>
  ))}<div className="movie-screenplay-scene-actions">{editable && <button type="button" className="movie-text-action" onClick={() => onUpdateScene(sceneIndex, { elements: [...scene.elements, { elementType: "Action", content: "", characterName: null, parenthetical: null }] })}><Plus size={12} /> Add element</button>}</div></article>) : <div className="movie-screenplay-empty"><BookOpen size={20} /><strong>Your first scene starts the pages.</strong><p>Use typed screenplay blocks instead of flattening the script into a generic document.</p></div>}{editable && <button type="button" className="movie-add-screenplay-scene" onClick={onAddScene}><Plus size={14} /> Add scene</button>}</div>;
}

type CharacterDraft = Omit<MovieCharacter, "id" | "states" | "relationships" | "continuityLocks" | "productionSheet">;
type StateDraft = Omit<MovieCharacterState, "id" | "createdAt" | "updatedAt"> & { key: string };
type ProductionSheetDraft = MovieCharacterProductionSheetInput;
const emptyCharacterDraft: CharacterDraft = { name: "", role: "", description: "", appearance: "", physicalDescription: "", wardrobe: "", voiceReference: "", personalityAndStoryNotes: "", voiceAndPerformance: "", continuityNotes: "", referenceAssetId: null, referenceAssetIds: [] };
const emptyStateDraft: StateDraft = { key: "", label: "", wardrobe: "", ageOrTimeState: "", appearance: "", injuryOrCondition: "", locationOrStoryState: "", continuityNotes: "" };
const emptyProductionSheetDraft: ProductionSheetDraft = { canonicalIdentityFaceAssetId: null, bodyReferenceAssetId: null, frontReferenceAssetId: null, sideReferenceAssetId: null, backReferenceAssetId: null, looks: [], provenanceNote: "" };

export function CastModule({ projectId }: { projectId: string }) {
  const { t, languagePackId } = useLocale();
  const copy = inLanguage(languagePackId);
  const [cast, setCast] = useState<MovieCast | null>(null);
  const [character, setCharacter] = useState<MovieCharacter | null>(null);
  // Keep the original draft for Cancel. A new card has no active identity or update target.
  const [returnDraft, setReturnDraft] = useState<CharacterDraft | null>(null);
  const detail = returnDraft ? null : character;
  const selectedId = detail?.id ?? null;
  const [selecting, setSelecting] = useState(false);
  const editor = useRef<HTMLElement>(null);
  const [assets, setAssets] = useState<Asset[]>([]);
  const [draft, setDraft] = useState<CharacterDraft>(emptyCharacterDraft);
  const [productionSheetDraft, setProductionSheetDraft] = useState<ProductionSheetDraft>(emptyProductionSheetDraft);
  const [stateDraft, setStateDraft] = useState<StateDraft>(emptyStateDraft);
  const [editingStateId, setEditingStateId] = useState<string | null>(null);
  const [relationship, setRelationship] = useState({ relatedCharacterId: "", relationshipType: "", notes: "" });
  const [lock, setLock] = useState({ fieldKey: "appearance", lockedValue: "", characterStateId: "" });
  const [loading, setLoading] = useState(true);
  const [saving, setSaving] = useState(false);
  const [productionSheetSaving, setProductionSheetSaving] = useState(false);
  const [error, setError] = useState("");
  const [cardMessage, setCardMessage] = useState("");

  const busy = selecting || saving || productionSheetSaving;

  function showCharacter(next: MovieCharacter) {
    setCharacter(next);
    setDraft(draftFromCharacter(next));
    setProductionSheetDraft(draftFromProductionSheet(next));
  }

  function resetSecondaryEditors() {
    setStateDraft(emptyStateDraft);
    setEditingStateId(null);
    setRelationship({ relatedCharacterId: "", relationshipType: "", notes: "" });
    setLock({ fieldKey: "appearance", lockedValue: "", characterStateId: "" });
  }

  function toggleNewCharacter() {
    setError("");
    setCardMessage("");
    setReturnDraft(returnDraft ? null : draft);
    setDraft(returnDraft ?? emptyCharacterDraft);
  }

  useEffect(() => {
    if (returnDraft) editor.current?.querySelector<HTMLInputElement>('input[name="name"]')?.focus();
  }, [returnDraft]);

  async function loadCast(id: string) {
    setCast(await api.getMovieCast(projectId));
    showCharacter((await api.getMovieCharacterDetail(id)).character);
  }

  useEffect(() => {
    let mounted = true;
    void api.getMovieCast(projectId).then((result) => {
      if (!mounted) return;
      setCast(result);
      if (result.characters[0]) return api.getMovieCharacterDetail(result.characters[0].id).then((loaded) => {
        if (mounted) showCharacter(loaded.character);
      });
      setProductionSheetDraft(emptyProductionSheetDraft);
      return undefined;
    }).catch((cause) => { if (mounted) setError(cause instanceof Error ? cause.message : "The cast room could not be loaded."); }).finally(() => { if (mounted) setLoading(false); });
    return () => { mounted = false; };
  }, [projectId]);

  useEffect(() => {
    if (!cast) return;
    void api.listAssets(cast.project.workspaceId, { assetType: "image", status: "Active", pageSize: 24 }).then((result) => setAssets(result.items)).catch(() => setAssets([]));
  }, [cast]);
  async function selectCharacter(id: string) {
    setSelecting(true);
    setCardMessage("");
    setError("");
    try {
      showCharacter((await api.getMovieCharacterDetail(id)).character);
      resetSecondaryEditors();
    } catch (cause) {
      setError(cause instanceof Error ? cause.message : "The character could not be loaded.");
    } finally { setSelecting(false); }
  }
  async function saveCharacter() {
    if (busy || !draft.name.trim() || !draft.description.trim()) return;
    setSaving(true); setCardMessage(""); setError("");
    try {
      const payload = { ...draft, name: draft.name.trim(), description: draft.description.trim(), referenceAssetIds: draft.referenceAssetIds };
      const saved = selectedId ? await api.updateMovieCharacter(selectedId, payload) : await api.addMovieCharacter(projectId, payload);
      if (!selectedId) resetSecondaryEditors();
      try {
        await loadCast(saved.id);
        setCardMessage(t("movieCastCard.saved"));
      } catch {
        // The write succeeded. Retain its ID so a retry can never create a duplicate.
        showCharacter(saved);
        setCardMessage(t("movieCastCard.savedRefresh"));
      }
      setReturnDraft(null);
    } catch (cause) {
      setCardMessage(cause instanceof Error ? cause.message : t("movieCastCard.saveError"));
    } finally { setSaving(false); }
  }
  async function saveState() {
    if (!detail || !stateDraft.key.trim()) return;
    setSaving(true); setError("");
    try {
      const saved = editingStateId ? await api.updateMovieCharacterState(editingStateId, stateDraft) : await api.addMovieCharacterState(detail.id, stateDraft);
      const next = { ...detail, states: editingStateId ? detail.states.map((item) => item.id === saved.id ? saved : item) : [...detail.states, saved] };
      setCharacter(next); setStateDraft(emptyStateDraft); setEditingStateId(null); await loadCast(detail.id);
    } catch (cause) { setError(cause instanceof Error ? cause.message : "The character state could not be saved."); } finally { setSaving(false); }
  }
  async function saveRelationship() {
    if (!detail || !relationship.relatedCharacterId || !relationship.relationshipType.trim()) return;
    setSaving(true); setError("");
    try { await api.addMovieCharacterRelationship(detail.id, relationship); setRelationship({ relatedCharacterId: "", relationshipType: "", notes: "" }); const loaded = await api.getMovieCharacterDetail(detail.id); setCharacter(loaded.character); await loadCast(detail.id); } catch (cause) { setError(cause instanceof Error ? cause.message : "The relationship could not be saved."); } finally { setSaving(false); }
  }
  async function saveLock() {
    if (!detail || !lock.lockedValue.trim()) return;
    setSaving(true); setError("");
    try { await api.lockMovieCharacterFact(detail.id, { fieldKey: lock.fieldKey, lockedValue: lock.lockedValue, characterStateId: lock.characterStateId || null }); setLock({ ...lock, lockedValue: "" }); const loaded = await api.getMovieCharacterDetail(detail.id); setCharacter(loaded.character); await loadCast(detail.id); } catch (cause) { setError(cause instanceof Error ? cause.message : "The continuity fact could not be locked."); } finally { setSaving(false); }
  }
  async function saveProductionSheet() {
    if (!detail) return;
    setProductionSheetSaving(true); setError("");
    try { await api.saveMovieCharacterProductionSheet(detail.id, productionSheetDraft); await loadCast(detail.id); } catch (cause) { setError(cause instanceof Error ? cause.message : "The production sheet could not be saved."); } finally { setProductionSheetSaving(false); }
  }
  async function updateProductionSheetStatus(action: "approve" | "lock" | "unlock") {
    const sheetId = detail?.productionSheet?.id;
    if (!sheetId || !detail) return;
    setProductionSheetSaving(true); setError("");
    try { if (action === "approve") await api.approveMovieCharacterProductionSheet(sheetId); else if (action === "lock") await api.lockMovieCharacterProductionSheet(sheetId); else await api.unlockMovieCharacterProductionSheet(sheetId); await loadCast(detail.id); } catch (cause) { setError(cause instanceof Error ? cause.message : "The production sheet status could not be changed."); } finally { setProductionSheetSaving(false); }
  }
  function toggleAsset(assetId: string) { setCardMessage(""); setDraft((current) => { const ids = current.referenceAssetIds.includes(assetId) ? current.referenceAssetIds.filter((id) => id !== assetId) : [...current.referenceAssetIds, assetId]; return { ...current, referenceAssetIds: ids, referenceAssetId: ids[0] ?? null }; }); }
  if (loading) return <div className="movie-workspace-section movie-cast-loading"><span className="loading-spinner" /><span>{t("movieBody.loading")}</span></div>;
  if (!cast) return <EmptyModule title={t("movieDeep.castUnavailable")} text={error || t("movieBody.story.briefSource")} />;
  const lockedCardFields = new Set((detail?.continuityLocks ?? []).filter((item) => !item.characterStateId).map((item) => item.fieldKey));
  const lockedStateFields = new Set((detail?.continuityLocks ?? []).filter((item) => item.characterStateId === (editingStateId ?? lock.characterStateId)).map((item) => item.fieldKey));
  return <div className="movie-module-stack movie-cast-room">
    <section className="movie-cast-hero"><div><span className="movie-workspace-kicker">{t("movieModule.cast.eyebrow")} · {cast.characters.length} records</span><h3>{t("movieModule.cast.title")}</h3><p>{t("movieModule.cast.description")}</p></div><div className="movie-cast-hero-stat"><strong>{cast.characters.filter((item) => item.referenceAssetCount > 0).length}</strong><span>{t("movieDeep.withReferences")}</span></div></section>
    <div className="movie-cast-layout"><section className="movie-cast-index movie-workspace-section"><div className="movie-section-head"><div><span className="movie-workspace-kicker">{t("movieModule.cast.label")}</span><h3>{cast.characters.length ? t("movieBody.kit.chooseRecord") : t("movieBody.noRecords")}</h3></div><span className="movie-section-count">{cast.characters.length} total</span></div>{cast.characters.length ? <div className="movie-cast-card-grid" role="group" aria-label={t("movieModule.cast.label")}>{cast.characters.map((item) => <button key={item.id} type="button" disabled={busy || !!returnDraft} aria-pressed={selectedId === item.id} className={`movie-cast-card ${selectedId === item.id ? "is-selected" : ""}`} onClick={() => void selectCharacter(item.id)}><CharacterAssetPreview assetId={item.referenceAssetId} name={item.name} /><span className="movie-record-index">{item.role || t("movieDeep.roleNotSet")}</span><strong>{item.name}</strong><small>{item.description}</small><div className="movie-cast-card-meta"><span>{item.stateCount} state{item.stateCount === 1 ? "" : "s"}</span><span>{item.lockedFactCount ? <><LockKeyhole size={11} /> {item.lockedFactCount} locked</> : t("movieDeep.noLocks")}</span></div><div className="movie-cast-current-state"><span>{t("movieDeep.currentState")}</span><strong>{item.latestState?.label || item.latestState?.key || t("movieDeep.noStateSet")}</strong></div>{item.relationshipTypes.length > 0 && <em>{item.relationshipTypes.join(" · ")}</em>}</button>)}</div> : <EmptyModule title={t("movieDeep.noCastRecords")} text={t("movieDeep.createCharacter")} />}</section>
      <section className="movie-cast-editor movie-workspace-section" ref={editor}>
        <div className="movie-section-head">
          <div>
            <span className="movie-workspace-kicker">{t("movieDeep.characterCard")}</span>
            <h3>{detail?.name || t("movieDeep.createCharacter")}</h3>
            {detail && <span className="movie-section-count">{detail.continuityLocks.length} locked facts</span>}
          </div>
          {character && <button type="button" className={returnDraft ? "movie-workspace-button" : "movie-workspace-button is-primary"}
            disabled={busy} onClick={toggleNewCharacter}>
            {returnDraft ? t("common.cancel") : <><Plus size={14} aria-hidden="true" />
              {copy("Add character", "إضافة شخصية", "زیادکردنی کارەکتەر", "添加角色")}</>}
          </button>}
        </div>
        <CharacterEditor key={selectedId ?? "new"} movieId={projectId} draft={draft} lockedFields={lockedCardFields} message={cardMessage} onChange={(next) => { setCardMessage(""); setDraft(next); }} onSave={() => void saveCharacter()} saving={busy} assets={assets} onToggleAsset={toggleAsset} />
        {detail && <>
          <ProductionSheetEditor detail={detail} draft={productionSheetDraft} onChange={setProductionSheetDraft} assets={assets} saving={busy} onSave={() => void saveProductionSheet()} onStatusChange={(action) => void updateProductionSheetStatus(action)} />
          <StateEditor detail={detail} draft={stateDraft} lockedFields={lockedStateFields} editingStateId={editingStateId} onChange={setStateDraft} onEdit={(state) => { setEditingStateId(state.id); setStateDraft(state); }} onSave={() => void saveState()} saving={busy} />
          <CastSecondaryEditors detail={detail} cast={cast} relationship={relationship} onRelationshipChange={setRelationship} onSaveRelationship={() => void saveRelationship()} lock={lock} onLockChange={setLock} onSaveLock={() => void saveLock()} saving={busy} />
        </>}
      </section>
    </div>
    {error && <div className="movie-workspace-error-inline" role="alert"><XCircleIcon /> {error} <SupportLink topic="Movie Studio" /></div>}
  </div>;
}

function draftFromCharacter(character: MovieCharacter): CharacterDraft { return { name: character.name, role: character.role, description: character.description, appearance: character.appearance, physicalDescription: character.physicalDescription, wardrobe: character.wardrobe, castVoiceId: character.castVoiceId, speechLanguage: character.speechLanguage, speechDialect: character.speechDialect, voiceReference: character.voiceReference, personalityAndStoryNotes: character.personalityAndStoryNotes, voiceAndPerformance: character.voiceAndPerformance, continuityNotes: character.continuityNotes, referenceAssetId: character.referenceAssetId, referenceAssetIds: character.referenceAssetIds }; }
function draftFromProductionSheet(character: MovieCharacter | null): ProductionSheetDraft { const version = character?.productionSheet?.currentVersion; return version ? { canonicalIdentityFaceAssetId: version.canonicalIdentityFaceAssetId, bodyReferenceAssetId: version.bodyReferenceAssetId, frontReferenceAssetId: version.frontReferenceAssetId, sideReferenceAssetId: version.sideReferenceAssetId, backReferenceAssetId: version.backReferenceAssetId, looks: version.looks.map((look) => ({ key: look.key, name: look.name, wardrobe: look.wardrobe, appearance: look.appearance, referenceNotes: look.referenceNotes, referenceAssetId: look.referenceAssetId })), provenanceNote: "" } : emptyProductionSheetDraft; }
function CharacterAssetPreview({ assetId, name }: { assetId: string | null; name: string }) { return <div className="movie-cast-card-art">{assetId ? <img src={assetFileUrl(assetId, true)} alt={`${name} reference`} loading="lazy" /> : <><ImageIcon size={24} /><span>No reference asset</span></>}</div>; }
function CharacterEditor({ movieId, draft, lockedFields, message, onChange, onSave, saving, assets, onToggleAsset }: { movieId: string; draft: CharacterDraft; lockedFields: Set<string>; message: string; onChange: (draft: CharacterDraft) => void; onSave: () => void; saving: boolean; assets: Asset[]; onToggleAsset: (id: string) => void }) {
  const { t } = useLocale();
  const nameInput = useRef<HTMLInputElement>(null);
  const descriptionInput = useRef<HTMLTextAreaElement>(null);
  const feedbackId = useId();
  const [attempted, setAttempted] = useState(false);
  const needsName = !draft.name.trim();
  const needsDescription = !draft.description.trim();
  const hint = needsName && needsDescription ? t("movieCastCard.missingBoth")
    : needsName ? t("movieCastCard.missingName") : needsDescription ? t("movieCastCard.missingDescription") : "";
  function handleSave() {
    if (hint) {
      setAttempted(true);
      (needsName ? nameInput.current : descriptionInput.current)?.focus();
      return;
    }
    onSave();
  }
  const field = (key: keyof CharacterDraft, label: string, multiline = true) => {
    const required = key === "name" || key === "description";
    const invalid = attempted && ((key === "name" && needsName) || (key === "description" && needsDescription));
    const props = { name: key, value: String(draft[key] ?? ""), disabled: lockedFields.has(key), required,
      "aria-invalid": invalid || undefined, "aria-describedby": invalid ? feedbackId : undefined,
      onChange: (event: React.ChangeEvent<HTMLInputElement | HTMLTextAreaElement>) => onChange({ ...draft, [key]: event.target.value }) };
    return <label className={`movie-cast-field ${multiline ? "is-wide" : ""}`}>
      <span>{label}{required && ` (${t("movieCastCard.required")})`}{lockedFields.has(key) && <LockKeyhole size={11} />}</span>
      {multiline ? <textarea ref={key === "description" ? descriptionInput : undefined} {...props} />
        : <input ref={key === "name" ? nameInput : undefined} {...props} />}
    </label>;
  };
  return <div className="movie-cast-editor-body"><div className="movie-cast-form-grid">{field("name", t("movieDeep.name"), false)}{field("role", "Role / importance", false)}{field("description", t("movieCastCard.description"))}{field("appearance", "Appearance")}{field("physicalDescription", "Physical description")}{field("wardrobe", "Wardrobe / reference direction")}{field("personalityAndStoryNotes", "Personality / story notes")}{field("voiceReference", "Voice reference")}<MovieCastVoicePicker movieId={movieId} value={draft.castVoiceId ?? ""}
      language={draft.speechLanguage ?? ""} dialect={draft.speechDialect ?? ""}
      onSpeech={(speechLanguage, speechDialect) => onChange({ ...draft, speechLanguage, speechDialect })} onChange={(castVoiceId) => onChange({ ...draft, castVoiceId })} />{field("voiceAndPerformance", "Performance notes")}{field("continuityNotes", "Continuity notes")}</div><div className="movie-cast-asset-picker"><div className="movie-section-head"><div><span className="movie-workspace-kicker">Reference assets</span><h3>Shared Asset library</h3></div><span className="movie-section-count">{draft.referenceAssetIds.length} selected</span></div>{assets.length ? <div className="movie-cast-asset-grid">{assets.map((asset) => <button type="button" key={asset.id} className={`movie-cast-asset ${draft.referenceAssetIds.includes(asset.id) ? "is-selected" : ""}`} onClick={() => onToggleAsset(asset.id)}><img src={assetFileUrl(asset.id, true)} alt={asset.name} loading="lazy" /><span>{asset.name}</span></button>)}</div> : <p className="movie-cast-muted">No active image assets are available in this workspace. Add one in Assets, then return here.</p>}</div><div className="movie-cast-save-row">
    <p id={feedbackId} role="status" className="movie-cast-save-feedback">{hint || message}</p>
    <button type="button" className="movie-workspace-button is-primary" aria-describedby={feedbackId} onClick={handleSave} disabled={saving}>
      <Save size={14} /> {saving ? t("common.saving") : t("movieCastCard.save")}
    </button></div></div>;
}

function ProductionSheetEditor({ detail, draft, onChange, assets, saving, onSave, onStatusChange }: { detail: MovieCharacter; draft: ProductionSheetDraft; onChange: (draft: ProductionSheetDraft) => void; assets: Asset[]; saving: boolean; onSave: () => void; onStatusChange: (action: "approve" | "lock" | "unlock") => void }) {
  const sheet = detail.productionSheet;
  const slot = (key: keyof ProductionSheetDraft, label: string) => <label className="movie-cast-field"><span>{label}</span><select value={String(draft[key] ?? "")} disabled={saving || sheet?.status === "Locked"} onChange={(event) => onChange({ ...draft, [key]: event.target.value || null })}><option value="">Not assigned</option>{assets.map((asset) => <option key={asset.id} value={asset.id}>{asset.name}</option>)}</select></label>;
  return <section className="movie-cast-subsection movie-production-sheet"><div className="movie-section-head"><div><span className="movie-workspace-kicker">Identity consistency</span><h3>Character production sheet</h3></div><span className={`movie-production-sheet-status is-${(sheet?.status ?? "draft").toLowerCase()}`}>{sheet?.status ?? "Draft"} {sheet ? `· v${sheet.currentVersionNumber}` : ""}</span></div><p className="movie-cast-muted">One canonical identity face stays separate from distinct body, front, side, and back references. Duplicate slot assets are rejected by the API.</p><div className="movie-cast-form-grid">{slot("canonicalIdentityFaceAssetId", "Canonical identity face")}{slot("bodyReferenceAssetId", "Body reference")}{slot("frontReferenceAssetId", "Front reference")}{slot("sideReferenceAssetId", "Side reference")}{slot("backReferenceAssetId", "Back reference")}</div><div className="movie-production-sheet-looks"><div className="movie-section-head"><div><span className="movie-workspace-kicker">Wardrobe / look variants</span><h4>{draft.looks.length} saved in this version</h4></div><button type="button" className="movie-workspace-button" disabled={saving || sheet?.status === "Locked"} onClick={() => onChange({ ...draft, looks: [...draft.looks, { key: `look-${draft.looks.length + 1}`, name: "", wardrobe: "", appearance: "", referenceNotes: "", referenceAssetId: null }] })}><Plus size={13} /> Add look</button></div>{draft.looks.map((look, index) => <div className="movie-production-sheet-look" key={`${look.key}-${index}`}><input value={look.key} aria-label={`Look ${index + 1} key`} disabled={saving || sheet?.status === "Locked"} onChange={(event) => onChange({ ...draft, looks: draft.looks.map((item, itemIndex) => itemIndex === index ? { ...item, key: event.target.value } : item) })} placeholder="look key" /><input value={look.name} aria-label={`Look ${index + 1} name`} disabled={saving || sheet?.status === "Locked"} onChange={(event) => onChange({ ...draft, looks: draft.looks.map((item, itemIndex) => itemIndex === index ? { ...item, name: event.target.value } : item) })} placeholder="Look name" /><input value={look.wardrobe ?? ""} aria-label={`Look ${index + 1} wardrobe`} disabled={saving || sheet?.status === "Locked"} onChange={(event) => onChange({ ...draft, looks: draft.looks.map((item, itemIndex) => itemIndex === index ? { ...item, wardrobe: event.target.value } : item) })} placeholder="Wardrobe continuity" /><select value={look.referenceAssetId ?? ""} disabled={saving || sheet?.status === "Locked"} onChange={(event) => onChange({ ...draft, looks: draft.looks.map((item, itemIndex) => itemIndex === index ? { ...item, referenceAssetId: event.target.value || null } : item) })}><option value="">No look asset</option>{assets.map((asset) => <option key={asset.id} value={asset.id}>{asset.name}</option>)}</select><button type="button" className="movie-text-action" disabled={saving || sheet?.status === "Locked"} onClick={() => onChange({ ...draft, looks: draft.looks.filter((_, itemIndex) => itemIndex !== index) })}>Remove</button></div>)}</div><div className="movie-cast-save-row"><p>{sheet?.currentVersion ? <>Provenance hash <code>{sheet.currentVersion.provenanceHash.slice(0, 12)}…</code> · {sheet.currentVersion.status}</> : "Save a draft before approval."}</p><div className="movie-production-sheet-actions"><button type="button" className="movie-workspace-button is-primary" disabled={saving || sheet?.status === "Locked"} onClick={onSave}><Save size={13} /> Save version</button>{sheet?.status === "Draft" && <button type="button" className="movie-workspace-button" disabled={saving} onClick={() => onStatusChange("approve")}>Approve</button>}{sheet?.status === "Approved" && <button type="button" className="movie-workspace-button" disabled={saving} onClick={() => onStatusChange("lock")}><LockKeyhole size={13} /> Lock</button>}{sheet?.status === "Locked" && <button type="button" className="movie-workspace-button" disabled={saving} onClick={() => onStatusChange("unlock")}>Unlock for revision</button>}</div></div></section>;
}

function StateEditor({ detail, draft, lockedFields, editingStateId, onChange, onEdit, onSave, saving }: { detail: MovieCharacter | null; draft: StateDraft; lockedFields: Set<string>; editingStateId: string | null; onChange: (draft: StateDraft) => void; onEdit: (state: MovieCharacterState) => void; onSave: () => void; saving: boolean }) {
  const field = (key: keyof StateDraft, label: string) => <label className="movie-cast-field"><span>{label}{lockedFields.has(key) && <LockKeyhole size={11} />}</span><textarea value={String(draft[key] ?? "")} disabled={lockedFields.has(key)} onChange={(event) => onChange({ ...draft, [key]: event.target.value })} /></label>;
  return <section className="movie-cast-subsection"><div className="movie-section-head"><div><span className="movie-workspace-kicker">Story / production context</span><h3>Character states</h3></div><span className="movie-section-count">{detail?.states.length ?? 0} saved</span></div>{detail?.states.length ? <div className="movie-cast-state-list">{detail.states.map((state) => <button type="button" key={state.id} className={`movie-cast-state ${editingStateId === state.id ? "is-selected" : ""}`} onClick={() => onEdit(state)}><span>{state.label || state.key}</span><small>{state.wardrobe || state.injuryOrCondition || state.ageOrTimeState || "No state detail set"}</small><em>{detail.continuityLocks.filter((item) => item.characterStateId === state.id).length ? <><LockKeyhole size={11} /> Locked facts</> : "Editable context"}</em></button>)}</div> : <p className="movie-cast-muted">No wardrobe, injury, age/time, or performance variation has been persisted yet.</p>}<div className="movie-cast-form-grid movie-cast-state-form">{field("key", "State key")}{field("label", "Label")}{field("wardrobe", "Wardrobe")}{field("ageOrTimeState", "Age / time state")}{field("appearance", "Appearance variation")}{field("injuryOrCondition", "Injury / condition")}{field("locationOrStoryState", "Location / story state")}{field("continuityNotes", "State continuity notes")}</div><div className="movie-cast-save-row"><p>{editingStateId ? "Editing a persisted state." : "Add only a state supported by the production context."}</p><button type="button" className="movie-workspace-button" onClick={onSave} disabled={saving || !draft.key.trim()}><Plus size={14} /> {saving ? "Saving…" : editingStateId ? "Update state" : "Add state"}</button></div></section>;
}

function CastSecondaryEditors({ detail, cast, relationship, onRelationshipChange, onSaveRelationship, lock, onLockChange, onSaveLock, saving }: { detail: MovieCharacter | null; cast: MovieCast; relationship: { relatedCharacterId: string; relationshipType: string; notes: string }; onRelationshipChange: (value: { relatedCharacterId: string; relationshipType: string; notes: string }) => void; onSaveRelationship: () => void; lock: { fieldKey: string; lockedValue: string; characterStateId: string }; onLockChange: (value: { fieldKey: string; lockedValue: string; characterStateId: string }) => void; onSaveLock: () => void; saving: boolean }) {
  return <section className="movie-cast-subsection movie-cast-secondary"><div className="movie-section-head"><div><span className="movie-workspace-kicker">Connections & approvals</span><h3>Relationships and locks</h3></div><LockKeyhole size={16} /></div><div className="movie-cast-secondary-grid"><div><span className="movie-inspector-label">Relationships</span>{detail?.relationships.length ? <div className="movie-cast-chip-list">{detail.relationships.map((item) => <span key={item.id}>{item.relationshipType} · {item.relatedCharacterName}</span>)}</div> : <p className="movie-cast-muted">No relationships persisted.</p>}<select value={relationship.relatedCharacterId} onChange={(event) => onRelationshipChange({ ...relationship, relatedCharacterId: event.target.value })}><option value="">Related character</option>{cast.characters.filter((item) => item.id !== detail?.id).map((item) => <option key={item.id} value={item.id}>{item.name}</option>)}</select><input value={relationship.relationshipType} onChange={(event) => onRelationshipChange({ ...relationship, relationshipType: event.target.value })} placeholder="Relationship type" /><textarea value={relationship.notes} onChange={(event) => onRelationshipChange({ ...relationship, notes: event.target.value })} placeholder="Optional relationship note" /><button type="button" className="movie-workspace-button" onClick={onSaveRelationship} disabled={saving || !relationship.relatedCharacterId || !relationship.relationshipType.trim()}><Plus size={14} /> Add relationship</button></div><div><span className="movie-inspector-label">Continuity locks</span>{detail?.continuityLocks.length ? <div className="movie-cast-lock-list">{detail.continuityLocks.map((item) => <div key={item.id}><LockKeyhole size={12} /><strong>{item.fieldKey}</strong><span>{item.lockedValue}</span><small>{item.characterStateId ? "State fact" : "Card fact"} · approved and protected</small></div>)}</div> : <p className="movie-cast-muted">No facts are locked. Locks explain why a field is read-only and prevent silent mutation.</p>}<select value={lock.characterStateId} onChange={(event) => onLockChange({ ...lock, characterStateId: event.target.value })}><option value="">Lock a card fact</option>{detail?.states.map((item) => <option key={item.id} value={item.id}>Lock a state fact · {item.label || item.key}</option>)}</select><select value={lock.fieldKey} onChange={(event) => onLockChange({ ...lock, fieldKey: event.target.value })}>{(lock.characterStateId ? ["label", "wardrobe", "ageOrTimeState", "appearance", "injuryOrCondition", "locationOrStoryState", "continuityNotes"] : ["name", "role", "description", "appearance", "physicalDescription", "wardrobe", "voiceReference", "personalityAndStoryNotes", "voiceAndPerformance", "continuityNotes"]).map((field) => <option key={field} value={field}>{field}</option>)}</select><input value={lock.lockedValue} onChange={(event) => onLockChange({ ...lock, lockedValue: event.target.value })} placeholder="Exact current value to approve" /><button type="button" className="movie-workspace-button" onClick={onSaveLock} disabled={saving || !lock.lockedValue.trim()}><LockKeyhole size={14} /> Approve lock</button></div></div></section>;
}


function WorldModule({ projectId }: { projectId: string }) {
  return <div className="movie-module-stack"><MovieWorldWorkspace projectId={projectId} /></div>;
}

type SceneFilter = "all" | "proposed" | "approved" | "applied" | "manual";

type SceneEditInput = {
  title: string;
  summary: string;
  durationSeconds?: number | null;
  continuityNotes?: string | null;
  narration?: string | null;
  dialogue?: string | null;
};

function sceneProvenance(scene: MovieSceneWorkspace) {
  const normalizedStatus = scene.productionStatus.toLowerCase();
  const normalizedApproval = scene.approvalState.toLowerCase();
  const provenanceText = [scene.screenplaySource, scene.screenplaySynopsis].filter(Boolean).join(" ");
  const isApplied = Boolean(scene.screenplaySceneId);
  const isApproved = normalizedStatus.includes("approved") || normalizedApproval.includes("approved");
  const isProposed = !isApproved && (normalizedStatus.includes("planned") || normalizedStatus.includes("draft") || normalizedStatus.includes("proposed"));
  const isAiSuggested = /\b(?:ai(?:[-\s]suggested)?|director)\b/i.test(provenanceText);
  return { isApplied, isApproved, isProposed, isAiSuggested, isManual: !isApplied };
}

function sceneMatchesFilter(scene: MovieSceneWorkspace, filter: SceneFilter) {
  if (filter === "all") return true;
  const provenance = sceneProvenance(scene);
  return filter === "approved" ? provenance.isApproved : filter === "proposed" ? provenance.isProposed : filter === "applied" ? provenance.isApplied : provenance.isManual;
}

function SceneProvenanceBadges({ scene, compact = false }: { scene: MovieSceneWorkspace; compact?: boolean }) {
  const provenance = sceneProvenance(scene);
  const badges = [
    provenance.isProposed ? { label: "Proposed", tone: "proposed" } : null,
    provenance.isApproved ? { label: "Approved", tone: "approved" } : null,
    provenance.isApplied ? { label: "Applied / current", tone: "applied" } : null,
    provenance.isManual ? { label: "Manually edited", tone: "manual" } : null,
    provenance.isAiSuggested ? { label: "AI-suggested", tone: "ai" } : null,
  ].filter(Boolean) as Array<{ label: string; tone: string }>;
  return <span className={`movie-scene-provenance-badges ${compact ? "is-compact" : ""}`}>{badges.length ? badges.map((badge) => <span key={badge.label} className={`movie-scene-provenance is-${badge.tone}`}>{badge.label}</span>) : <span className="movie-scene-provenance is-neutral">Current plan</span>}</span>;
}

function ScenesModule({ storageKey, projectId, project, presets, savingShot, onAddShot, selectedSceneId, selectedShotId, onSelectScene, onSelectShot, onGenerate, onPlanChange, onProjectRefresh, director }: { storageKey: string | null; onProjectRefresh: () => Promise<void>; director: ReactNode; projectId: string; project: MovieProject; presets: CinematographyPreset[]; savingShot: boolean; onAddShot: (sceneId: string, draft: ShotDesignerDraft) => Promise<boolean>; selectedSceneId: string | null; selectedShotId: string | null; onSelectScene: (sceneId: string, shotId?: string | null) => void; onSelectShot: (shotId: string | null) => void; onGenerate: (sceneId: string, idempotencyKey: string, preview: MovieSceneGenerationPreview) => Promise<void>; onPlanChange: (plan: MovieSceneShotPlan) => void }) {
  const { languagePackId, t } = useLocale();
  const [workspace, setWorkspace] = useState<MovieScenesWorkspace | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState("");
  const [breakdownBusy, setBreakdownBusy] = useState(false);
  const [newScene, setNewScene] = useState({ title: "", summary: "", sequenceId: "" });
  const [addingScene, setAddingScene] = useState(false);
  const [designerRevision, setDesignerRevision] = useState(0);
  const [manualComposerOpen, setManualComposerOpen] = useState(false);
  const [referenceBoard, setReferenceBoard] = useState<MovieStoryboardProject | null>(null);
  const [referenceError, setReferenceError] = useState(false);
  const referenceRead = useRef(0);
  const refreshReferences = useCallback(async () => {
    const request = ++referenceRead.current;
    try {
      const result = await api.getMovieStoryboard(projectId);
      if (request === referenceRead.current) { setReferenceBoard(result); setReferenceError(false); }
    } catch {
      if (request === referenceRead.current) setReferenceError(true);
    }
  }, [projectId]);
  useEffect(() => {
    void Promise.resolve().then(refreshReferences);
    return () => { referenceRead.current++; };
  }, [refreshReferences]);
  const [filter, setFilter] = useState<SceneFilter>("all");
  const [editingSceneId, setEditingSceneId] = useState<string | null>(null);
  const [savingScene, setSavingScene] = useState(false);
  const [previewingSceneId, setPreviewingSceneId] = useState<string | null>(null);
  const [queueingScene, setQueueingScene] = useState(false);
  const [generationReview, setGenerationReview] = useState<{ sceneId: string; preview: MovieSceneGenerationPreview; idempotencyKey: string } | null>(null);
  const previewCost = generationReview?.preview.costGuardrails;
  const quotedMaximum = previewCost?.estimatedProviderCostKnown && previewCost.estimatedProviderCostUsd != null
    ? formatMovieQuoteAmount(previewCost.estimatedProviderCostUsd, previewCost.currency, languagePackTag(languagePackId))
    : null;
  const generationPreviewLock = useRef(false);
  const manualComposerRef = useRef<HTMLFormElement>(null);
  const sequences = workspace?.acts.flatMap((act) => act.sequences) ?? [];
  const allScenes = useMemo(() => workspace?.acts.flatMap((act) => act.sequences.flatMap((sequence) => sequence.scenes)) ?? [], [workspace]);
  const visibleScenes = useMemo(() => allScenes.filter((scene) => sceneMatchesFilter(scene, filter)), [allScenes, filter]);
  const selectedScene = visibleScenes.find((scene) => scene.id === selectedSceneId) ?? visibleScenes[0] ?? null;
  const visibleIds = useMemo(() => new Set(visibleScenes.map(scene => scene.id)), [visibleScenes]);
  const siblings = sequences.find(seq => seq.scenes.some(scene => scene.id === selectedScene?.id))?.scenes ?? [];
  const sceneIndex = siblings.findIndex(scene => scene.id === selectedScene?.id);
  const restoredKey = useRef<string | null>(null);
  const hasScenes = allScenes.length > 0;
  const sceneShotCount = selectedScene?.shotCount ?? 0;

  async function previewSceneGeneration(sceneId: string) {
    if (generationPreviewLock.current || queueingScene) return;
    generationPreviewLock.current = true;
    setPreviewingSceneId(sceneId);
    setGenerationReview(null);
    setError("");
    try {
      const preview = await api.previewMovieSceneGeneration(projectId, sceneId, verifiedMovieClipProfile);
      setGenerationReview({ sceneId, preview, idempotencyKey: window.crypto.randomUUID() });
    } catch (cause) {
      setError(cause instanceof Error ? cause.message : "The provider profile and price could not be checked.");
    } finally {
      generationPreviewLock.current = false;
      setPreviewingSceneId(null);
    }
  }

  async function confirmSceneGeneration() {
    if (!generationReview?.preview.canConfirmCost || queueingScene) return;
    setQueueingScene(true);
    setError("");
    try {
      await onGenerate(
        generationReview.sceneId,
        generationReview.idempotencyKey,
        generationReview.preview,
      );
      setGenerationReview(null);
    } catch (cause) {
      setError(cause instanceof Error ? cause.message : "The clip was not queued. Review the current profile and price before retrying.");
    } finally {
      setQueueingScene(false);
    }
  }

  const refresh = async () => {
    setLoading(true);
    try { setWorkspace(await api.getMovieScenesWorkspace(projectId)); } catch (cause) { setError(cause instanceof Error ? cause.message : "The Scenes room could not be loaded."); } finally { setLoading(false); }
  };
  useEffect(() => { void Promise.resolve().then(() => refresh()); }, [projectId]);
  useEffect(() => {
    if (!workspace) return;
    if (storageKey && restoredKey.current !== storageKey) {
      restoredKey.current = storageKey;
      const saved = readMovieSceneSelection(storageKey, project.scenes);
      if (saved && visibleIds.has(saved.sceneId)) {
        onSelectScene(saved.sceneId, saved.shotId);
        return;
      }
    }
    if (selectedScene && selectedSceneId !== selectedScene.id) onSelectScene(selectedScene.id);
  }, [workspace, storageKey, project.scenes, visibleIds, selectedScene, selectedSceneId, onSelectScene]);
  useEffect(() => { if (manualComposerOpen) window.setTimeout(() => manualComposerRef.current?.querySelector<HTMLInputElement>('input[name="scene-title"]')?.focus(), 0); }, [manualComposerOpen]);

  function openManualComposer() {
    setManualComposerOpen(true);
    window.setTimeout(() => manualComposerRef.current?.scrollIntoView({ behavior: "smooth", block: "center" }), 0);
  }

  async function breakDown() {
    if (!workspace || workspace.screenplayApprovalState !== "Approved") {
      setError("Plan my scenes uses the approved screenplay. Approve a screenplay revision first, or create a scene manually.");
      return;
    }
    setBreakdownBusy(true); setError("");
    try { const result = await api.breakDownMovieScreenplay(projectId); setWorkspace(result.workspace); void onProjectRefresh().catch(() => setError("Scenes saved. Refresh to load them in the Director.")); const first = result.workspace.acts[0]?.sequences[0]?.scenes[0]; if (first) onSelectScene(first.id); }
    catch (cause) { setError(cause instanceof Error ? cause.message : "The approved screenplay could not be broken down."); }
    finally { setBreakdownBusy(false); }
  }

  async function reorderScene(scene: MovieSceneWorkspace, delta: number) {
    setError("");
    try { await api.reorderMovieEntity("scenes", scene.id, scene.sequence + delta); await refresh(); onSelectScene(scene.id); }
    catch (cause) { setError(cause instanceof Error ? cause.message : "The scene order could not be saved."); }
  }

  async function addScene() {
    if (!newScene.title.trim() || !newScene.summary.trim()) return;
    setAddingScene(true); setError("");
    try {
      let sequenceId = newScene.sequenceId || sequences[0]?.id;
      if (!sequenceId) {
        const act = await api.addMovieV2Act(projectId, { title: "Act 1" });
        const sequence = await api.addMovieV2Sequence(act.id, { title: "Sequence 1" });
        sequenceId = sequence.id;
      }
      const scene = await api.addMovieV2Scene(sequenceId, { title: newScene.title.trim(), summary: newScene.summary.trim() });
      await refresh(); onSelectScene(scene.id); void onProjectRefresh().catch(() => setError("Scene saved. Refresh to load it in the Director.")); setNewScene({ title: "", summary: "", sequenceId }); setManualComposerOpen(false); setFilter("all");
    } catch (cause) { setError(cause instanceof Error ? cause.message : "The production scene could not be saved."); }
    finally { setAddingScene(false); }
  }

  async function updateScene(sceneId: string, input: SceneEditInput) {
    setSavingScene(true); setError("");
    try { await api.updateMovieScene(sceneId, input); await refresh(); setEditingSceneId(null); }
    catch (cause) { setError(cause instanceof Error ? cause.message : "Scene editing is not available in the current Scenes API. Your draft was not saved."); }
    finally { setSavingScene(false); }
  }

  if (loading && !workspace) return <section className="movie-workspace-section"><div className="movie-workspace-loading"><span className="loading-spinner" /><p>Loading the scene map…</p></div></section>;
  if (!workspace) return <EmptyModule title="Scenes workspace unavailable" text={error || "The production hierarchy could not be loaded."} />;
  return <div className="movie-module-stack movie-scenes-room">
    <section className={`movie-scene-command-bar ${layout.command} ${hasScenes ? "has-scenes" : "is-empty"}`}>
      <div><h2>{t("movieModule.scenes.title")}</h2><p>{hasScenes ? t("movieModule.scenes.description") : <>{t("movieDeep.sceneReview")} Existing scenes and shots are never silently replaced.</>}</p></div>{hasScenes ? <div className="movie-scene-command-actions"><button type="button" className="movie-workspace-button is-secondary" onClick={openManualComposer}><Plus size={14} /> Create manually</button><button type="button" className="movie-workspace-button is-primary" onClick={() => void breakDown()} disabled={breakdownBusy}>{breakdownBusy ? t("movieBody.loading") : t("movieBody.scenes.planScenes")}</button></div> : <div className="movie-scene-empty-actions"><button type="button" className="movie-workspace-button is-primary" onClick={() => void breakDown()} disabled={breakdownBusy}>{breakdownBusy ? t("movieBody.loading") : <><Sparkles size={14} /> {t("movieBody.scenes.planScenes")}</>}</button><button type="button" className="movie-workspace-button is-secondary" onClick={openManualComposer}><PencilRuler size={14} /> Create manually</button></div>}</section>
    {!hasScenes && <section className="movie-scenes-empty-state" aria-labelledby="scenes-empty-title"><div className="movie-empty-orbit"><Clapperboard size={24} /></div><div><span className="movie-workspace-kicker">A calm first step</span><h3 id="scenes-empty-title">Your scene plan is still open.</h3><p>{workspace.screenplayApprovalState === "Approved" ? "Plan my scenes will map the approved screenplay into editable production records. You can review the result before planning shots." : "An approved screenplay is not available yet. Create a manual scene now, or return to Story to approve the source first."}</p></div><div className="movie-scenes-empty-source"><BookOpen size={14} /><span>{workspace.screenplayApprovalState === "Approved" ? `Approved screenplay${workspace.approvedRevisionNumber ? ` · revision ${workspace.approvedRevisionNumber}` : ""}` : "No approved screenplay linked"}</span></div></section>}
    <details className={layout.drawer}><summary>{t("movieBody.planDetails")}</summary><div className="movie-scenes-summary"><Metric label="Acts" value={workspace.acts.length} /><Metric label="Sequences" value={sequences.length} /><Metric label="Scenes" value={workspace.sceneCount} /><Metric label="Shots planned" value={workspace.shotCount} /></div>
    {workspace.screenplayApprovalState !== "Approved" && <div className="movie-scenes-callout"><BookOpen size={15} /><span>{workspace.screenplayApprovalState === "NotAvailable" ? "No approved screenplay is linked yet. Manual production scene creation remains available." : `Screenplay status: ${workspace.screenplayApprovalState}. Approve a revision before mapping it.`}</span></div>}
    {hasScenes && <section className="movie-scene-legend" aria-label="Scene status legend"><div><span className="movie-workspace-kicker">Read the plan</span><strong>Provenance stays visible</strong></div><p>Badges are derived from persisted screenplay links and scene status. AI-suggested appears only when the API records that provenance.</p><div className="movie-scene-legend-items"><span className="movie-scene-provenance is-proposed">Proposed</span><span className="movie-scene-provenance is-approved">Approved</span><span className="movie-scene-provenance is-applied">Applied / current</span><span className="movie-scene-provenance is-manual">Manually edited</span></div></section>}
    </details>
    {hasScenes && <div className="movie-scene-filter-bar" role="toolbar" aria-label="Filter scenes"><span className="movie-inspector-label">Show</span>{([['all', 'All scenes'], ['proposed', 'Proposed'], ['approved', 'Approved'], ['applied', 'Applied / current'], ['manual', 'Manual']] as Array<[SceneFilter, string]>).map(([value, label]) => <button type="button" key={value} className={filter === value ? "is-active" : ""} aria-pressed={filter === value} onClick={() => setFilter(value)}>{label}<span>{value === "all" ? allScenes.length : allScenes.filter((scene) => sceneMatchesFilter(scene, value)).length}</span></button>)}</div>}
    <div className={`movie-scene-workspace movie-scenes-hierarchy-layout ${layout.sceneColumns}`} data-scene-shot-count={sceneShotCount}><section className="movie-workspace-section movie-scene-list-panel">{hasScenes && <MovieSceneOutline acts={workspace.acts} projectScenes={project.scenes} visibleIds={visibleIds}
      selectedSceneId={selectedScene?.id ?? null} selectedShotId={selectedShotId} onSelect={(sceneId, shotId) => {
        if (!visibleIds.has(sceneId)) setFilter("all");
        onSelectScene(sceneId, shotId);
      }} />}
      {!visibleScenes.length && <EmptyModule title={hasScenes ? "No scenes match this view" : "No production hierarchy yet"} text={hasScenes ? "Try another provenance filter." : "Plan from an approved screenplay or create a scene below."} />}</section><section className="movie-workspace-section movie-scene-inspector">{selectedScene ? <div key={selectedScene.id}><ScenesInspector scene={selectedScene} editing={editingSceneId === selectedScene.id} saving={savingScene} onEdit={() => setEditingSceneId(selectedScene.id)} onCancel={() => setEditingSceneId(null)} onSave={(input) => updateScene(selectedScene.id, input)} />
      <div className={layout.sceneActions}>
        <button type="button" className="movie-text-action" aria-label={`Move ${selectedScene.title} up`} disabled={sceneIndex <= 0} onClick={() => void reorderScene(selectedScene, -1)}><ArrowUp size={13} /> Up</button>
        <button type="button" className="movie-text-action" aria-label={`Move ${selectedScene.title} down`} disabled={sceneIndex < 0 || sceneIndex >= siblings.length - 1} onClick={() => void reorderScene(selectedScene, 1)}><ArrowDown size={13} /> Down</button>
        <button type="button" className="movie-text-action" onClick={() => void previewSceneGeneration(selectedScene.id)}><Sparkles size={13} /> Preview price &amp; generate</button>
      </div>{director}<ShotPlanBoard project={project} designerRevision={designerRevision} referenceBoard={referenceBoard} referenceError={referenceError} refreshReferences={refreshReferences} scene={selectedScene} selectedShotId={selectedShotId} onSelectShot={onSelectShot} onPlanChange={(next) => { onPlanChange(next); void refresh(); }} />{project.scenes.find((item) => item.id === selectedScene.id) && <details className={layout.drawer}><summary>{t("movieBody.shotDesigner")}</summary><SceneShotDesigner scene={project.scenes.find((item) => item.id === selectedScene.id)!} guide={project.guide} presets={presets} saving={savingShot} onAddShot={async (sceneId, draft) => {
        const saved = await onAddShot(sceneId, draft);
        if (saved) { setDesignerRevision((revision) => revision + 1); void refresh(); }
        return saved;
      }} /></details>}</div> : <EmptyModule title="Select a scene" text="The inspector will show screenplay source, continuity, world records, and shot readiness." />}</section></div>
    {previewingSceneId && <p role="status">Checking provider capability and current price for this clip…</p>}
    {generationReview && <section className="movie-command-section movie-clip-cost-review" aria-labelledby="movie-clip-cost-review-title"><div className="movie-section-head"><div><span className="movie-workspace-kicker">Before queueing</span><h3 id="movie-clip-cost-review-title">Review short-form profile and price</h3><p>{allScenes.find(scene => scene.id === generationReview.sceneId)?.title}</p></div><span>{formatDuration(generationReview.preview.durationSeconds)}</span></div><p><strong>Profile:</strong> source {generationReview.preview.sourceResolution} · output {generationReview.preview.targetResolution} · {generationReview.preview.qualityTier} · {generationReview.preview.processingPath}</p>{generationReview.preview.executionProfileVerified ? <><p>The active provider verified this execution profile for the selected aspect ratio. The same settings are queued unchanged; provider, duration, prompt limits and cost guardrails are rechecked before any clip, job or reservation is created.</p>{quotedMaximum !== null && <div className="movie-cost-readout"><div><span>Estimated provider cost (maximum)</span><strong>{quotedMaximum}</strong></div></div>}{!generationReview.preview.canConfirmCost && <p role="alert">{generationReview.preview.rejectionMessage ?? "A safe price is unavailable for this profile; generation remains blocked."}</p>}</> : <p role="alert">{generationReview.preview.rejectionMessage ?? "The active provider has not verified this profile; generation remains blocked."}</p>}<div className="movie-scenes-form-actions">{generationReview.preview.canConfirmCost && <button type="button" className="movie-workspace-button is-primary" onClick={() => void confirmSceneGeneration()} disabled={queueingScene}>{queueingScene ? "Queueing…" : "Confirm estimate and queue"}</button>}<button type="button" className="movie-workspace-button is-quiet" onClick={() => setGenerationReview(null)} disabled={queueingScene}>Cancel</button></div></section>}
    {(!hasScenes || manualComposerOpen) && <form ref={manualComposerRef} className="movie-add-scene-modern movie-scenes-add-form" onSubmit={(event) => { event.preventDefault(); void addScene(); }}><div><span className="movie-workspace-kicker">Manual production scene</span><h3>{hasScenes ? "Add a scene to the current plan" : "Create your first scene"}</h3><p>Manual scenes stay clearly marked and can be edited later when the scene workflow API is connected.</p></div><label><span className="sr-only">Scene title</span><input name="scene-title" value={newScene.title} onChange={(event) => setNewScene({ ...newScene, title: event.target.value })} placeholder="Scene title" /></label><label><span className="sr-only">Scene purpose</span><input value={newScene.summary} onChange={(event) => setNewScene({ ...newScene, summary: event.target.value })} placeholder="One-line scene intent" /></label><label><span className="sr-only">Sequence</span><select value={newScene.sequenceId} onChange={(event) => setNewScene({ ...newScene, sequenceId: event.target.value })}><option value="">First sequence</option>{sequences.map((sequence) => <option key={sequence.id} value={sequence.id}>{sequence.sequence}. {sequence.title}</option>)}</select></label><div className="movie-scenes-form-actions"><button className="movie-workspace-button is-primary" type="submit" disabled={addingScene || !newScene.title.trim() || !newScene.summary.trim()}>{addingScene ? "Saving…" : <><Save size={13} /> Add scene</>}</button>{hasScenes && <button type="button" className="movie-workspace-button is-quiet" onClick={() => setManualComposerOpen(false)}>Close</button>}</div></form>}
    {error && <div className="movie-workspace-error-inline" role="alert"><XCircleIcon /> <span>{error}</span><button type="button" onClick={() => setError("")}><X size={12} /> Dismiss</button></div>}
  </div>;
}
function ScenesInspector({ scene, editing, saving, onEdit, onCancel, onSave }: { scene: MovieSceneWorkspace; editing: boolean; saving: boolean; onEdit: () => void; onCancel: () => void; onSave: (input: SceneEditInput) => Promise<void> }) {
  const [draft, setDraft] = useState<SceneEditInput>({ title: scene.title, summary: scene.description, durationSeconds: scene.durationSeconds, continuityNotes: scene.continuityWarnings.join("\n") });
  const provenance = sceneProvenance(scene);
  const { t } = useLocale();
  return <div className="movie-inspector-content">{editing ? <form className="movie-scene-edit-form" onSubmit={(event) => { event.preventDefault(); void onSave({ ...draft, title: draft.title.trim(), summary: draft.summary.trim() }); }}><label><span>Scene title</span><input value={draft.title} onChange={(event) => setDraft({ ...draft, title: event.target.value })} /></label><label><span>Scene intent / summary</span><textarea value={draft.summary} onChange={(event) => setDraft({ ...draft, summary: event.target.value })} /></label><label><span>Continuity notes</span><textarea value={draft.continuityNotes ?? ""} onChange={(event) => setDraft({ ...draft, continuityNotes: event.target.value })} /></label><div className="movie-scene-edit-actions"><button type="submit" className="movie-workspace-button is-primary" disabled={saving || !draft.title.trim() || !draft.summary.trim()}>{saving ? "Saving…" : <><Save size={13} /> Save edit</>}</button><button type="button" className="movie-workspace-button is-quiet" onClick={onCancel}>Cancel</button></div><p className="movie-scene-edit-note">This saves through the scene update contract when available. No local-only scene record is created.</p></form> : <><div className="movie-scenes-inspector-topline"><SceneProvenanceBadges scene={scene} /><span className="movie-scene-state">{scene.productionStatus}</span></div><div className="movie-scenes-inspector-heading"><div><h3>{scene.title}</h3><p>{scene.description}</p></div><button type="button" className="movie-text-action" onClick={onEdit}><PencilRuler size={12} /> Edit</button></div><details className={layout.drawer}><summary>{t("movieBody.sceneDetails")}{scene.continuityWarnings.length > 0 && <span className={layout.warningCount}><AlertTriangle size={13} /> {scene.continuityWarnings.length}</span>}</summary><div className="movie-inspector-facts"><span><strong>{scene.shotCount ?? 0}</strong> shots</span><span><strong>{scene.storyPosition}</strong> position</span></div><div className="movie-scenes-detail-grid"><RecordLine label="Slug / source" value={scene.slug} /><RecordLine label="Purpose" value={scene.purpose} /><RecordLine label="Characters" value={scene.characters.join(", ") || null} /><RecordLine label="Location" value={scene.locations.map((item) => item.name).join(", ") || null} /><RecordLine label="Set" value={scene.sets.map((item) => item.name).join(", ") || null} /><RecordLine label="Screenplay" value={scene.screenplaySource ? `${scene.screenplaySource}${scene.screenplayRevisionNumber ? ` · revision ${scene.screenplayRevisionNumber}` : ""}` : null} /></div>{scene.screenplaySynopsis && <div className="movie-scenes-source-note"><BookOpen size={14} /><p>{scene.screenplaySynopsis}</p></div>}{scene.continuityWarnings.length ? <div className="movie-scenes-warning-list"><span className="movie-inspector-label">Continuity warnings</span>{scene.continuityWarnings.map((warning) => <p key={warning}>{warning}</p>)}</div> : <div className="movie-scenes-clear-signal"><ShieldCheck size={14} /> No persisted continuity warnings</div>}<div className="movie-scenes-review-boundary"><Sparkles size={14} /><div><strong>{provenance.isApplied ? "Applied to the current production map" : "Scene proposal boundary"}</strong><p>Use the Director panel for a grounded proposal. Review it, approve or reject it, then execute explicitly; this room never silently applies AI changes.</p></div></div></details></>}</div>;
}
type ShotEditorDraft = MovieShotPlanningInput & ShotNotes;
const blankShot: ShotEditorDraft = { title: "", description: "", purpose: "", subjects: "", locationSet: "", durationSeconds: null, continuityReferences: "", cameraAndFraming: "", cameraMotion: "", narration: "", dialogue: "", visualContinuityNotes: "", subjectCharacterIds: [], ...readShotNotes(null) };

function draftFromShot(shot: MovieShot): ShotEditorDraft {
  return { ...blankShot, title: shot.title ?? "", description: shot.description, purpose: shot.purpose, subjects: shot.subjects, locationSet: shot.locationSet, durationSeconds: shot.durationSeconds, continuityReferences: shot.continuityReferences, cameraAndFraming: shot.cameraAndFraming, cameraMotion: shot.cameraMotion, narration: shot.narration, dialogue: shot.dialogue, visualContinuityNotes: shot.visualContinuityNotes, subjectCharacterIds: shot.subjectCharacterIds, ...readShotNotes(shot.productionRequirements) };
}

function ShotPlanBoard({ project, scene, designerRevision, selectedShotId, onSelectShot, onPlanChange, referenceBoard, referenceError, refreshReferences }: {
  project: MovieProject;
  scene: MovieSceneWorkspace;
  designerRevision: number;
  selectedShotId: string | null;
  onSelectShot: (shotId: string | null) => void;
  onPlanChange: (plan: MovieSceneShotPlan) => void;
  referenceBoard: MovieStoryboardProject | null;
  referenceError: boolean;
  refreshReferences: () => Promise<void>;
}) {
  const { t } = useLocale();
  const [editing, setEditing] = useState(false);
  const [photoId, setPhotoId] = useState("");
  const [originalNotes, setOriginalNotes] = useState<string | null>(null);
  const [readAttempt, setReadAttempt] = useState(0);
  const editorField = useRef<HTMLInputElement>(null);
  const addButton = useRef<HTMLButtonElement>(null);
  const mounted = useRef(false);
  const [plan, setPlan] = useState<MovieSceneShotPlan | null>(null);
  const shotMenu = useMovieOptions();
  const [draft, setDraft] = useState<ShotEditorDraft>(blankShot);
  const [editingId, setEditingId] = useState<string | null>(null);
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState("");

  useEffect(() => {
    mounted.current = true;
    return () => { mounted.current = false; };
  }, []);
  useEffect(() => {
    let active = true;
    void api.getMovieSceneShotPlan(scene.id).then((result) => { if (active) setPlan(result); }).catch((cause) => { if (active) setError(cause instanceof Error ? cause.message : "Shot plan could not be loaded."); });
    return () => { active = false; };
  }, [scene.id, readAttempt, designerRevision]);
  useEffect(() => { if (editing) editorField.current?.focus(); }, [editing]);

  const photos = referenceBoard?.propPhotos ?? [];
  const boardScene = referenceBoard?.scenes.find((item) => item.id === scene.id);
  const scenePropIds = new Set(project.world?.usages.filter((use) => use.movieSceneId === scene.id && !use.movieShotId && use.entityType === "prop").map((use) => use.entityId));
  const scenePhotos = photos.filter((photo) => scenePropIds.has(photo.propId));
  const editingUsages = boardScene?.shots.find((item) => item.id === editingId)?.productUsages ?? [];
  const availablePhotos = photos.filter((photo) => !editingUsages.some((usage) => usage.entityId === photo.propId));
  const chosenPhoto = photos.find((photo) => photo.propId === photoId);

  function openEditor(shot?: MovieShot) {
    setEditingId(shot?.id ?? null);
    setDraft(shot ? draftFromShot(shot) : blankShot);
    setOriginalNotes(shot?.productionRequirements ?? null);
    setPhotoId("");
    setError("");
    setEditing(true);
    onSelectShot(shot?.id ?? null);
  }
  function closeEditor() {
    setEditing(false);
    requestAnimationFrame(() => addButton.current?.focus({ preventScroll: true }));
  }
  async function saveShot(event: FormEvent) {
    event.preventDefault();
    if (saving || !draft.description.trim()) return;
    setSaving(true); setError("");
    try {
      const input = { title: draft.title?.trim() ?? "", description: draft.description.trim(), purpose: draft.purpose, subjects: draft.subjects, subjectCharacterIds: draft.subjectCharacterIds, locationSet: draft.locationSet, durationSeconds: draft.durationSeconds ?? null, productionRequirements: writeShotNotes(draft, originalNotes), continuityReferences: draft.continuityReferences, cameraAndFraming: draft.cameraAndFraming, cameraMotion: draft.cameraMotion, narration: draft.narration, dialogue: draft.dialogue, visualContinuityNotes: draft.visualContinuityNotes };
      const saved = editingId
        ? await api.updateMovieShot(editingId, { ...input, preserveAdvancedPlan: true })
        : await api.addMovieShot(scene.id, input);
      // The shot is durable now. A photo or read-back failure must never create it again.
      if (mounted.current) {
        setEditingId(saved.id);
        setOriginalNotes(saved.productionRequirements);
        onSelectShot(saved.id);
      }
      let photoFailed = false;
      if (photoId) {
        try { await api.linkStoryboardProp(scene.id, saved.id, photoId); }
        catch { photoFailed = true; }
      }
      void refreshReferences();
      if (!mounted.current) return;
      if (!photoFailed) { setPhotoId(""); closeEditor(); }
      try {
        const nextPlan = await api.getMovieSceneShotPlan(scene.id);
        if (mounted.current) { setPlan(nextPlan); onPlanChange(nextPlan); }
      } catch {
        if (mounted.current) setError("Shot saved. Refresh the shot list to see the latest plan.");
      }
      if (photoFailed && mounted.current) setError("Shot saved. The photo could not be attached. Save again to retry, or clear the photo selection.");
    } catch (cause) {
      if (mounted.current) setError(cause instanceof Error ? cause.message : "The shot could not be saved.");
    } finally {
      if (mounted.current) setSaving(false);
    }
  }

  async function reorder(shotId: string, sequence: number) {
    setError("");
    try { const result = await api.reorderMovieShot(shotId, sequence); setPlan(result); onPlanChange(result); }
    catch (cause) { setError(cause instanceof Error ? cause.message : "The shot order could not be changed."); }
  }

  async function archive(shotId: string) {
    setError("");
    try { const result = await api.archiveMovieShot(shotId); setPlan(result); onPlanChange(result); }
    catch (cause) { setError(cause instanceof Error ? cause.message : "The shot could not be archived."); }
  }

  const retryPlan = () => { setError(""); setReadAttempt((attempt) => attempt + 1); };
  if (!plan) return error
    ? <p role="alert">{error} <button type="button" onClick={retryPlan}>{t("movieShell.tryAgain")}</button></p>
    : <div className="movie-shot-plan-loading"><span className="loading-spinner" /> Loading shot plan…</div>;
  const showingEditor = editing && editingId === selectedShotId;
  const selectedIndex = plan.shots.findIndex(shot => shot.id === selectedShotId);
  const shot = plan.shots[selectedIndex];
  const frame = shot && boardScene?.shots.find(item => item.id === shot.id);
  const candidate = frame?.candidates.find(item => item.id === frame.approvedCandidateId) ?? frame?.candidates.find(item => item.assetId);
  const photo = frame && photos.find(item => frame.productUsages?.some(usage => usage.entityId === item.propId));
  return <div className="movie-shot-plan">
    {error && <div className="movie-workspace-error-inline" role="alert">{error} <button type="button" onClick={retryPlan}>Refresh shot list</button></div>}
    {referenceError && <p role="status">Reference photos could not be loaded. <button type="button" onClick={() => void refreshReferences()}>{t("movieShell.tryAgain")}</button></p>}
    <div hidden={showingEditor}>
      <div className="movie-section-head"><h3>{t("movieBody.shotList")}</h3><button type="button" ref={addButton} onClick={() => openEditor()} className="movie-workspace-button is-primary"><Plus size={15} />{t("movieBody.addShotHere")}</button></div>
      <div className="movie-shot-plan-summary"><div><strong>{plan.readyShotCount}/{plan.activeShotCount} ready for Storyboard</strong><span>{plan.coveragePercent}% duration coverage</span></div>
        <div className="movie-inspector-meter"><span style={{ width: `${plan.coveragePercent}%` }} /></div>
        <small>{plan.totalDurationSeconds}s of {scene.durationSeconds ?? "unset"}s planned · creating a shot never starts generation</small></div>
      <div className="movie-shot-plan-list">{shot ? <ShotPlanCard key={shot.id} shot={shot} index={selectedIndex} count={plan.shots.length} selected
          thumbnail={candidate?.assetId ?? photo?.assetId} thumbnailLabel={candidate?.assetId ? "Storyboard" : photo?.propName}
          onSelect={() => onSelectShot(null)} onEdit={() => openEditor(shot)}
          onMove={(sequence) => void reorder(shot.id, sequence)} onArchive={() => void archive(shot.id)} /> : plan.shots.length > 0 && <p>{t("sceneOutline.selectShot")}</p>}</div>
    </div>
    {showingEditor && <form className={`movie-shot-editor ${layout.editor}`} onSubmit={(event) => void saveShot(event)}>
      <fieldset disabled={saving}><legend>{editingId ? "Edit this shot" : "Add shot to scene"}</legend><p>{scene.title}</p>
          <div className="movie-shot-core-grid">
            <label className="movie-shot-core-wide"><span>{t("movieBody.shortShotTitle")}</span><input ref={editorField} dir="auto" maxLength={movieShotTitleLimit} value={draft.title ?? ""} onChange={event => setDraft({ ...draft, title: event.target.value })} /></label>
            <label className="movie-shot-core-wide"><span>What happens in this shot?</span><textarea required aria-label="Shot description" placeholder="Describe the visible action in plain language." rows={3} value={draft.description} onChange={(event) => setDraft({ ...draft, description: event.target.value })} /></label>
            <label><span>Duration</span><div className="movie-shot-input-with-suffix"><input aria-label="Expected duration" type="number" min="1" max="3600" placeholder="—" value={draft.durationSeconds ?? ""} onChange={(event) => setDraft({ ...draft, durationSeconds: event.target.value ? Number(event.target.value) : null })} /><em>sec</em></div></label>
            <CameraMovement value={draft.cameraMotion ?? ""} disabled={saving}
              onChange={cameraMotion=>setDraft(old=>({...old,cameraMotion}))}/>
            <div className="movie-shot-core-wide"><DirectorCheck
              menu={shotMenu} output={project.outputSettings??undefined} ratio={project.aspectRatio}
              input={{workspaceId:project.workspaceId,scope:"Shot",language:project.language,prompt:draft.description,
                seconds:draft.durationSeconds??scene.durationSeconds??Math.min(project.durationSeconds,60),
                context:[draft.dialogue,draft.narration,draft.cameraMotion,draft.cameraAndFraming].filter(Boolean).join(" ").slice(0,8000)}}
              disabled={saving} apply={(durationSeconds,description)=>setDraft(old=>({...old,durationSeconds,description}))}/></div>
            <div>{referenceBoard?.canEditProductReferences && availablePhotos.length > 0 && <label><span>Product photo</span>
              <select value={photoId} onChange={(event) => setPhotoId(event.target.value)} aria-label="Product photo">
                <option value="">Choose a prop photo (optional)</option>
                {availablePhotos.map((photo) => <option key={photo.propId} value={photo.propId}>{photo.propName} · {photo.fileName}</option>)}
              </select></label>}
              {chosenPhoto && <img className={layout.thumbnail} src={assetFileUrl(chosenPhoto.assetId, true)} alt={chosenPhoto.propName} />}
            </div>
          </div>
          {scenePhotos.length > 0 && <div className={layout.sceneRefs}><strong>Scene references</strong>{scenePhotos.map((photo) => <span key={photo.propId}><img src={assetFileUrl(photo.assetId, true)} alt="" />{photo.propName}</span>)}</div>}
          {editingId && editingUsages.length > 0 && referenceBoard?.propPhotos && <StoryboardProductReferences projectId={project.id} sceneId={scene.id} shotId={editingId}
            photos={photos} usages={editingUsages}
            canEdit={referenceBoard.canEditProductReferences === true} onRefresh={refreshReferences} showPicker={false} />}
          {!photos.length && referenceBoard?.canEditProductReferences && <Link href={`/create/movie/${project.id}/world`}>Add a photo to a prop in World</Link>}
          <div className="movie-shot-advanced-sections">
            <details><summary>Story and setting</summary><div className="movie-shot-form-grid">
              <label><span>What must this shot communicate?</span><textarea rows={3} aria-label="Shot purpose" placeholder="Purpose or story beat" value={draft.purpose ?? ""} onChange={(event) => setDraft({ ...draft, purpose: event.target.value })} /></label>
              <label><span>Who / what appears</span><textarea rows={3} aria-label="Subjects / characters" placeholder="Characters, props, or subject" value={draft.subjects ?? ""} onChange={(event) => setDraft({ ...draft, subjects: event.target.value })} /></label>
              <label><span>Location / set</span><textarea rows={3} aria-label="Location / set" placeholder="Where the shot takes place" value={draft.locationSet ?? ""} onChange={(event) => setDraft({ ...draft, locationSet: event.target.value })} /></label>
            </div></details>
            <details><summary>Cinematography</summary><div className="movie-shot-form-grid">
              <label><span>Camera intention</span><textarea rows={3} aria-label="Camera / framing" placeholder="For example: medium-wide, eye level" value={draft.cameraAndFraming ?? ""} onChange={(event) => setDraft({ ...draft, cameraAndFraming: event.target.value })} /></label>
              <label><span>Camera movement</span><textarea rows={3} aria-label="Camera movement" placeholder="For example: locked, slow push" value={draft.cameraMotion ?? ""} onChange={(event) => setDraft({ ...draft, cameraMotion: event.target.value })} /></label>
            </div></details>
            <details><summary>Continuity</summary><div className="movie-shot-form-grid">
              <label><span>Continuity references</span><textarea aria-label="Continuity references" rows={2} value={draft.continuityReferences ?? ""} onChange={(event) => setDraft({ ...draft, continuityReferences: event.target.value })} /></label>
              <label><span>Visual continuity notes</span><textarea rows={3} value={draft.visualContinuityNotes ?? ""} onChange={(event) => setDraft({ ...draft, visualContinuityNotes: event.target.value })} /></label>
            </div></details>
            <details><summary>Quality &amp; production</summary><div className="movie-shot-form-grid">
              <label><span>Production requirements</span><textarea aria-label="Production requirements" rows={2} value={draft.productionRequirements ?? ""} onChange={(event) => setDraft({ ...draft, productionRequirements: event.target.value })} /></label>
              <label><span>Quality requirements</span><textarea rows={3} value={draft.qualityRequirements ?? ""} onChange={(event) => setDraft({ ...draft, qualityRequirements: event.target.value })} /></label>
              <label><span>Production complexity</span><textarea rows={3} value={draft.productionComplexity ?? ""} onChange={(event) => setDraft({ ...draft, productionComplexity: event.target.value })} /></label>
              <label><span>VFX requirements</span><textarea rows={3} value={draft.vfxRequirements ?? ""} onChange={(event) => setDraft({ ...draft, vfxRequirements: event.target.value })} /></label>
              <label><span>Production notes</span><textarea rows={3} value={draft.productionNotes ?? ""} onChange={(event) => setDraft({ ...draft, productionNotes: event.target.value })} /></label>
            </div></details>
            <details><summary>Audio &amp; dialogue</summary><div className="movie-shot-form-grid">
              <label><span>Audio / dialogue dependency</span><textarea rows={3} value={draft.audioDependency ?? ""} onChange={(event) => setDraft({ ...draft, audioDependency: event.target.value })} /></label>
              <label><span>Narration</span><textarea rows={3} value={draft.narration ?? ""} onChange={(event) => setDraft({ ...draft, narration: event.target.value })} /></label>
              <label><span>Dialogue</span><textarea rows={3} value={draft.dialogue ?? ""} onChange={(event) => setDraft({ ...draft, dialogue: event.target.value })} /></label>
            </div></details>
          </div>
          <div className="movie-shot-form-actions"><button className="movie-workspace-button is-primary" type="submit" disabled={saving || !draft.description.trim()}><Save size={14} />{saving ? "Saving…" : editingId ? "Save shot changes" : "Add planned shot"}</button>
            <button className="movie-workspace-button" type="button" onClick={closeEditor}>Cancel</button></div>
      </fieldset>
    </form>}
  </div>;
}

function ShotPlanCard({ shot, index, count, selected, thumbnail, thumbnailLabel, onSelect, onEdit, onMove, onArchive }: { shot: MovieShot; index: number; count: number; selected: boolean; thumbnail?: string; thumbnailLabel?: string; onSelect: () => void; onEdit: () => void; onMove: (sequence: number) => void; onArchive: () => void }) {
  const archived = shot.status === "Archived";
  return <article className={`movie-shot-plan-card ${archived ? "is-archived" : ""} ${selected ? "is-selected" : ""}`}><button type="button" className="movie-shot-plan-card-select" onClick={onSelect} aria-pressed={selected}>{thumbnail && <img className={layout.thumbnail} src={assetFileUrl(thumbnail, true)} alt={thumbnailLabel} />}<span className="movie-scene-sequence">{String(shot.sequence).padStart(2, "0")}</span><span className="movie-shot-plan-card-copy"><strong dir="auto">{movieShotName(shot)}</strong><small>{shot.planState} · {shot.durationSeconds ? `${shot.durationSeconds}s` : "duration unset"}</small></span><span className={`movie-shot-readiness ${shot.readiness.ready ? "is-ready" : ""}`}>{shot.readiness.ready ? <><Check size={12} /> Ready</> : "Needs detail"}</span></button><details className={layout.shotFacts}><summary>Shot details</summary><p dir="auto">{shot.description}</p><div className="movie-shot-plan-facts"><span><b>Purpose</b>{shot.purpose || "Not set"}</span><span><b>Who / what</b>{shot.subjects || "Not set"}</span><span><b>Camera</b>{[shot.cameraAndFraming, shot.cameraMotion].filter(Boolean).join(" · ") || "Not set"}</span><span><b>Set</b>{shot.locationSet || "Not set"}</span></div></details>{!shot.readiness.ready && <p className="movie-shot-missing">{shot.readiness.summary}</p>}<div className="movie-shot-card-actions"><button type="button" className="movie-text-action" onClick={onEdit} disabled={archived}><PencilRuler size={12} /> Edit</button><button type="button" className="movie-text-action" onClick={() => onMove(shot.sequence - 1)} disabled={index === 0 || archived}><ArrowUp size={12} /> Up</button><button type="button" className="movie-text-action" onClick={() => onMove(shot.sequence + 1)} disabled={index === count - 1 || archived}><ArrowDown size={12} /> Down</button><button type="button" className="movie-text-action is-danger" onClick={onArchive} disabled={archived}><Archive size={12} /> {archived ? "Archived" : "Archive"}</button></div></article>;
}

function SceneShotDesigner({ scene, guide, presets, saving, onAddShot }: { scene: MovieScene; guide: MovieProject["guide"]; presets: CinematographyPreset[]; saving: boolean; onAddShot: (sceneId: string, draft: ShotDesignerDraft) => Promise<boolean> }) {
  return <ShotDesigner scene={scene} guide={guide} presets={presets} saving={saving} onAddShot={(draft) => onAddShot(scene.id, draft)} />;
}

type StoryboardCardDraft = { working: boolean; reviewing: string | null; reason: string; photo: string; photoSaving: boolean };
const emptyCardDraft: StoryboardCardDraft = { working: false, reviewing: null, reason: "", photo: "", photoSaving: false };

function OperationalStoryboardModule({ storyboard, accountId, onTarget, onRefresh, onError }: { accountId?: string; onTarget: (sceneId: string | null, shotId: string | null) => void; storyboard: MovieStoryboardProject; onRefresh: () => Promise<void>; onError: (message: string) => void }) {
  const { t } = useLocale();
  const [drafts, setDrafts] = useState<Record<string, StoryboardCardDraft>>({});
  function updateDraft(shotId: string, change: Partial<StoryboardCardDraft>) {
    setDrafts(current => ({ ...current, [shotId]: { ...emptyCardDraft, ...current[shotId], ...change } }));
  }
  const shotCount = storyboard.scenes.reduce((count, scene) => count + scene.shots.length, 0);
  return <div className="movie-module-stack movie-storyboard-room">
    <section className="movie-storyboard-summary">
      <div><h2>{t("movieModule.storyboard.label")}</h2></div>
      <div className="movie-storyboard-summary-stats"><span><strong>{storyboard.scenes.length}</strong> scenes</span><span><strong>{shotCount}</strong> shots</span><span><strong>{storyboard.scenes.flatMap((scene) => scene.shots).filter((shot) => shot.approvalStatus === "Approved").length}</strong> approved</span></div>
    </section>
    {!storyboard.scenes.length ? <section className="movie-workspace-section movie-storyboard-empty-state"><div className="movie-empty-orbit"><ListChecks size={23} /></div><h3>Start with the Shot Plan</h3><p>No scenes or shots have been planned yet. The storyboard room will show real candidates once a shot exists.</p><Link href={`/create/movie/${storyboard.id}/scenes`} className="movie-workspace-button is-primary"><Clapperboard size={14} /> Open Scenes</Link></section> : !shotCount ? <section className="movie-workspace-section movie-storyboard-empty-state"><div className="movie-empty-orbit"><ListChecks size={23} /></div><h3>Shot Plans are the next step</h3><p>{storyboard.scenes.length} scene{storyboard.scenes.length === 1 ? " is" : "s are"} saved, but no shots have been added. Add a shot plan before creating storyboard candidates.</p><Link href={`/create/movie/${storyboard.id}/scenes`} className="movie-workspace-button is-primary"><Clapperboard size={14} /> Add Shot Plan</Link></section> : <StoryboardNavigator board={storyboard} onTarget={onTarget}
      storageKey={accountId ? JSON.stringify(["movie-storyboard-last-shot", accountId, storyboard.workspaceId, storyboard.id]) : null}
      renderShot={(sceneId, shot) => <StoryboardShotCard key={shot.id} sceneId={sceneId} storyboard={storyboard}
        shot={shot} providerReady={storyboard.providerReady} draft={drafts[shot.id] ?? emptyCardDraft}
        updateDraft={change => updateDraft(shot.id, change)} onRefresh={onRefresh} onError={onError} />} />}
    <ModuleIntro icon={<Layers3 size={18} />} title="No artwork is invented here" text={storyboard.providerReady ? "Generation remains an explicit, provider-backed action. Only persisted Asset records are previewed in this room." : "Storyboard generation is unavailable because no provider is enabled. Shot plans and persisted candidate records remain reviewable."} />
  </div>;
}

function StoryboardShotCard({ sceneId, storyboard, shot, providerReady, draft, updateDraft, onRefresh, onError }: { sceneId: string; storyboard: MovieStoryboardProject; shot: MovieStoryboardShot; providerReady: boolean; draft: StoryboardCardDraft; updateDraft: (change: Partial<StoryboardCardDraft>) => void; onRefresh: () => Promise<void>; onError: (message: string) => void }) {
  const { working, reviewing, reason } = draft;
  const approvedCandidate = shot.candidates.find((candidate) => candidate.id === shot.approvedCandidateId) ?? null;
  const latestCandidate = shot.candidates[0] ?? null;
  const hasPendingCandidate = shot.candidates.some((candidate) => candidate.status === "PendingApproval");
  const createCandidate = async () => {
    updateDraft({ working: true });
    try {
      await api.createMovieProductionVersion(shot.id, { stage: "StoryboardCandidate", label: `Shot ${String(shot.sequence).padStart(2, "0")} storyboard candidate`, compositionJson: JSON.stringify({ shotPlan: shot.description, cinematography: shot.cinematography }), stageProvenanceJson: JSON.stringify({ source: "shot-plan", workflow: "storyboard" }) });
      await onRefresh();
    } catch (cause) {
      onError(cause instanceof Error ? cause.message : "The storyboard candidate could not be created.");
    } finally {
      updateDraft({ working: false });
    }
  };
  const reviewCandidate = async (candidate: MovieStoryboardCandidate, approve: boolean) => {
    updateDraft({ working: true });
    try {
      await api.reviewMovieProductionVersion(candidate.id, { approve, reason: approve ? "Storyboard composition approved." : reason.trim() || "Revision requested." });
      updateDraft({ reviewing: null, reason: "" });
      await onRefresh();
    } catch (cause) {
      onError(cause instanceof Error ? cause.message : "The storyboard review could not be saved.");
    } finally {
      updateDraft({ working: false });
    }
  };
  return <article className="movie-storyboard-shot-card"><div className="movie-storyboard-shot-heading"><div><span className="movie-storyboard-shot-number">Shot {String(shot.sequence).padStart(2, "0")}</span><h4 dir="auto">{movieShotName(shot)}</h4><MovieShotDirections description={shot.description} /></div><span className={`movie-storyboard-approval is-${shot.approvalStatus.toLowerCase()}`}>{shot.approvalStatus === "Approved" ? <CheckCircle2 size={12} /> : shot.approvalStatus === "Rejected" ? <X size={12} /> : null}{shot.approvalStatus === "NotStarted" ? "Not started" : shot.approvalStatus}</span></div>
    <div className="movie-storyboard-shot-grid"><div><span className="movie-inspector-label">Shot Plan</span><strong>{shot.shotPlanStatus}</strong><small>{formatDuration(shot.durationSeconds)} · Current stage: {shot.currentStage}</small></div><div><span className="movie-inspector-label">Cinematography</span><p>{cinematographyText(shot)}</p></div><div><span className="movie-inspector-label">Continuity warnings</span>{shot.continuityWarnings.length ? <ul className="movie-storyboard-warnings">{shot.continuityWarnings.map((warning) => <li key={warning}><AlertTriangle size={12} />{warning}</li>)}</ul> : <p className="movie-storyboard-clear"><Check size={12} /> No recorded warnings</p>}</div></div>
    {storyboard.propPhotos && <StoryboardProductReferences projectId={storyboard.id} sceneId={sceneId} shotId={shot.id} picker={{ selected: draft.photo, saving: draft.photoSaving, onSelect: photo => updateDraft({ photo }), onSaving: photoSaving => updateDraft({ photoSaving }) }} photos={storyboard.propPhotos} usages={shot.productUsages ?? []} canEdit={storyboard.canEditProductReferences === true} onRefresh={onRefresh} />}
    <div className="movie-storyboard-candidates"><div className="movie-storyboard-candidates-heading"><span className="movie-inspector-label">Storyboard candidates</span><span>{shot.candidates.length} version{shot.candidates.length === 1 ? "" : "s"}</span></div>{shot.candidates.length ? shot.candidates.map((candidate) => <StoryboardCandidateCard key={candidate.id} candidate={candidate} approved={candidate.id === approvedCandidate?.id} reviewing={reviewing === candidate.id} reason={reason} working={working} onReviewStart={() => updateDraft({ reviewing: candidate.id })} onReasonChange={value => updateDraft({ reason: value })} onReviewCancel={() => updateDraft({ reviewing: null, reason: "" })} onReview={(approve) => void reviewCandidate(candidate, approve)} />) : <div className="movie-storyboard-no-candidates"><ImageOff size={16} /><span>No storyboard has been generated for this shot.</span><small>Create a persisted candidate record from the Shot Plan; no artwork is fabricated.</small></div>}</div>
    <div className="movie-storyboard-shot-actions"><button type="button" className="movie-workspace-button is-primary" onClick={() => void createCandidate()} disabled={working || hasPendingCandidate}>{working ? "Saving…" : latestCandidate?.status === "Rejected" ? "Create revision candidate" : "Create candidate from Shot Plan"}</button>{!providerReady && <span className="movie-storyboard-provider-note"><span className="movie-live-dot" /> Generation provider disabled; no paid workflow will run.</span>}</div>
  </article>;
}

function StoryboardCandidateCard({ candidate, approved, reviewing, reason, working, onReviewStart, onReasonChange, onReviewCancel, onReview }: { candidate: MovieStoryboardCandidate; approved: boolean; reviewing: boolean; reason: string; working: boolean; onReviewStart: () => void; onReasonChange: (value: string) => void; onReviewCancel: () => void; onReview: (approve: boolean) => void }) {
  const label = inLanguage(useLocale().languagePackId);
  const status = approved ? label("Approved storyboard","لوحة معتمدة","ستۆریبۆردی پەسەندکراو","已批准的分镜")
    : candidate.status === "PendingApproval" ? label("Pending approval","بانتظار الموافقة","چاوەڕێی پەسەندکردن","等待审批")
    : candidate.status === "Rejected" ? label("Rejected","مرفوض","ڕەتکراوە","已拒绝")
    : candidate.status.replace(/([a-z])([A-Z])/g,"$1 $2");
  const assetId = candidate.assetId ?? candidate.firstFrameAssetId;
  return <div className={`movie-storyboard-candidate ${approved ? "is-approved" : ""} ${candidate.status === "Rejected" ? "is-rejected" : ""}`}><div className="movie-storyboard-candidate-preview">{assetId ? <img src={assetFileUrl(assetId, true)} alt={`Storyboard candidate ${candidate.versionNumber}`} /> : <div><ImageOff size={19} /><span>No storyboard artwork attached</span></div>}</div><div className="movie-storyboard-candidate-copy"><div className="movie-storyboard-candidate-topline"><strong>V{candidate.versionNumber} · {candidate.label || "Untitled candidate"}</strong><span>{status}</span></div>{candidate.rejectionReason && <p className="movie-storyboard-rejection"><X size={12} /> {candidate.rejectionReason}</p>}<div className="movie-storyboard-candidate-meta"><span>Recorded {new Date(candidate.createdAt).toLocaleDateString()}</span>{candidate.reviewedAt && <span>Reviewed {new Date(candidate.reviewedAt).toLocaleDateString()}</span>}</div>{reviewing ? <div className="movie-storyboard-review-form"><label><span>Revision reason</span><textarea value={reason} onChange={(event) => onReasonChange(event.target.value)} maxLength={2000} rows={2} placeholder="What needs another pass?" /></label><div><button type="button" className="movie-text-action" onClick={() => onReview(false)} disabled={working}>Request revision</button><button type="button" className="movie-text-action is-muted" onClick={onReviewCancel} disabled={working}>Cancel</button></div></div> : candidate.status === "PendingApproval" ? <div className="movie-storyboard-review-actions"><button type="button" className="movie-text-action" onClick={() => onReview(true)} disabled={working}><Check size={12} /> Approve</button><button type="button" className="movie-text-action is-reject" onClick={onReviewStart} disabled={working}><X size={12} /> Request revision</button></div> : null}</div></div>;
}

function cinematographyText(shot: MovieStoryboardShot) {
  const values = [shot.cinematography.cameraAndFraming, shot.cinematography.cameraMotion, shot.cinematography.intent, shot.cinematography.shotSize, shot.cinematography.focalLength, shot.cinematography.cameraAngle, shot.cinematography.lighting, shot.cinematography.paletteLook, shot.cinematography.compositionNotes].filter(Boolean);
  return values.length ? values.join(" · ") : "No cinematography intent recorded.";
}


type ProductionActionHandler = <Result>(key: string, work: () => Promise<Result>, afterRefresh?: (result: Result, refreshed: MovieProject | void) => void) => Promise<void>;

export function ProductionModule({ project, completionPercent, onRefresh }: { project: MovieProject; completionPercent: number; onRefresh: () => Promise<MovieProject | void> }) {
  const { locale, t } = useLocale();
  const { user } = useAuth();
  const submitRender = useMovieRenderOperation(user?.id, project);
  const [busyKey, setBusyKey] = useState("");
  const [actionError, setActionError] = useState("");
  const [checkpoint, setCheckpoint] = useState<MovieProductionCheckpoint | null>(null);
  const [checkpointError, setCheckpointError] = useState("");
  const [recoveringJobId, setRecoveringJobId] = useState<string | null>(null);
  const shots = project.scenes.flatMap((scene) => scene.shots.map((shot) => ({ scene, shot }))).sort((a, b) => a.scene.sequence - b.scene.sequence || a.shot.sequence - b.shot.sequence);
  const versions = shots.flatMap(({ shot }) => shot.productionVersions ?? []);
  const takes = shots.flatMap(({ shot }) => shot.takes ?? []);
  const selectedTake = takes.find((take) => Boolean(take.selectedAt)) ?? null;
  const ready = takes.filter((take) => Boolean(take.assetId) && ["Ready", "Approved"].includes(take.status)).length;
  const inFlight = versions.filter((version) => ["Pending", "Queued", "Running"].includes(version.execution?.status ?? "")).length;
  const failed = versions.filter((version) => version.execution?.status === "Failed").length;
  const [selectedTier, setSelectedTier] = useState<MovieResolutionTier>(failed > 0 ? "Draft" : selectedTake ? "Master" : ready > 0 ? "Upgrade" : "Draft");
  const loadCheckpoint = useCallback(() => api.getMovieProductionCheckpoint(project.id).then((result) => {
    setCheckpointError("");
    setCheckpoint(result);
  }).catch((cause) => {
    setCheckpointError(cause instanceof Error ? cause.message : "The production checkpoint could not be loaded.");
  }), [project.id]);

  useEffect(() => { void loadCheckpoint(); }, [loadCheckpoint]);

  async function action<Result>(key: string, work: () => Promise<Result>, afterRefresh?: (result: Result, refreshed: MovieProject | void) => void) {
    setBusyKey(key);
    setActionError("");
    try {
      const result = await work();
      const refreshed = await onRefresh();
      afterRefresh?.(result, refreshed);
      await loadCheckpoint();
    } catch (cause) {
      setActionError(cause instanceof Error ? cause.message : "The production action could not be completed.");
    } finally {
      setBusyKey("");
    }
  }

  async function recover(jobId: string) {
    setRecoveringJobId(jobId);
    setActionError("");
    try {
      const result = await api.recoverMovieProduction(project.id, jobId);
      setCheckpoint(result.checkpoint);
      await onRefresh();
      await loadCheckpoint();
    } catch (cause) {
      setActionError(cause instanceof Error ? cause.message : "The interrupted production pass could not be recovered.");
      await loadCheckpoint();
    } finally {
      setRecoveringJobId(null);
    }
  }

  const progressPercent = checkpoint?.progressPercent ?? completionPercent;

  return <div className="movie-module-stack">
    <section className="movie-production-hero">
      <div><span className="movie-workspace-kicker">{t("movieBody.production.productionDesk")}</span><h3>{progressPercent}% · {t("movieModule.production.title")}</h3><p>{t("movieDeep.sceneReview")}</p></div>
      <div className="movie-production-ring"><strong>{progressPercent}%</strong><span>ready</span></div>
    </section>
    {checkpoint ? <ProductionCheckpointSummary checkpoint={checkpoint} recoveringJobId={recoveringJobId} onRecover={(jobId) => void recover(jobId)} /> : <section className="movie-production-recovery"><span className="movie-workspace-kicker">Durable checkpoint</span><p>{checkpointError || "Reading the latest persisted production state…"}</p></section>}
    <MovieProductionResolutionPanel project={project} shotCount={shots.length} reviewableTakeCount={ready} selectedTake={selectedTake} failedPassCount={failed} selectedTier={selectedTier} onTierChange={setSelectedTier} />
    <div className="movie-metric-row"><Metric label="Scenes" value={project.scenes.length} /><Metric label="Available takes" value={takes.length} /><Metric label="Ready to review" value={ready} /><Metric label="Needs attention" value={failed} /></div>
    {actionError && <div className="movie-workspace-error-inline" role="alert"><XCircleIcon /> {actionError}</div>}
    <section className="movie-production-board">
      <div className="movie-section-head"><div><span className="movie-workspace-kicker">Scene / shot rail</span><h3>Review the work, then choose a take</h3></div><span className="movie-section-count">{versions.length} work passes · {inFlight} active</span></div>
      {shots.length ? <div className="movie-production-groups">{shots.map(({ scene, shot }) => <ProductionShotGroup key={shot.id} submitRender={submitRender} sceneTitle={scene.title} sceneSequence={scene.sequence} shot={shot} busyKey={busyKey} selectedTier={selectedTier} locale={locale} t={t} onAction={action} />)}</div> : <EmptyModule title={t("movieBody.scenes.noShots")} text={t("movieDeep.addShotBeforeProduction")} />}
    </section>
    <ModuleIntro icon={<ShieldCheck size={18} />} title={t("movieDeep.noFootage")} text={t("movieDeep.finishSaved")} />
  </div>;
}

function ProductionCheckpointSummary({ checkpoint, recoveringJobId, onRecover }: { checkpoint: MovieProductionCheckpoint; recoveringJobId: string | null; onRecover: (jobId: string) => void }) {
  const blockedItems = checkpoint.items.filter((item) => item.state === "Blocked").slice(0, 6);
  return <section className="movie-production-recovery" aria-label="Production checkpoint">
    <div className="movie-production-recovery-heading"><div><span className="movie-workspace-kicker">Durable checkpoint · v{checkpoint.version}</span><h3>{checkpoint.state === "Recoverable" ? "Production can resume safely" : checkpoint.state === "Blocked" ? "Production is waiting on dependencies" : checkpoint.state === "Complete" ? "All planned shots are complete" : "Production state is saved"}</h3><p>Progress is derived from persisted shot, version, take, and job states. Retrying the same interruption reuses the existing recovery operation.</p></div><span className={`movie-stage-pill is-${checkpoint.state.toLowerCase()}`}>{checkpoint.state}</span></div>
    <div className="movie-production-recovery-metrics"><span><strong>{checkpoint.completedShots}</strong> complete</span><span><strong>{checkpoint.runningShots}</strong> running</span><span><strong>{checkpoint.blockedShots}</strong> blocked</span><span><strong>{checkpoint.recoverableShots}</strong> recoverable</span></div>
    {checkpoint.recoveryActions.length > 0 && <div className="movie-production-recovery-actions"><div><span className="movie-production-subhead">Interrupted passes</span><small>Only failed or cancelled passes without a published output are offered.</small></div>{checkpoint.recoveryActions.map((action) => <div className="movie-production-recovery-action" key={action.actionId}><div><strong>{action.label}</strong><p>{action.reason}</p></div><button type="button" className="movie-workspace-button is-secondary" disabled={Boolean(recoveringJobId)} onClick={() => onRecover(action.actionId)}>{recoveringJobId === action.actionId ? "Resuming…" : "Resume safely"}</button></div>)}</div>}
    {blockedItems.length > 0 && <div className="movie-production-blocked-list"><span className="movie-production-subhead">Blocked dependencies</span>{blockedItems.map((item) => <div key={item.shotId}><strong>{item.label}</strong><span>{item.blockedReason}</span><em>{item.nextAction}</em></div>)}</div>}
  </section>;
}

function ProductionShotGroup({ submitRender, sceneTitle, sceneSequence, shot, busyKey, selectedTier, locale, t, onAction }: { submitRender: ReturnType<typeof useMovieRenderOperation>; sceneTitle: string; sceneSequence: number; shot: MovieShot; busyKey: string; selectedTier: MovieResolutionTier; locale: string; t: (key: string, variables?: Record<string, string>) => string; onAction: ProductionActionHandler }) {
  const versions = [...(shot.productionVersions ?? [])].sort((a, b) => b.versionNumber - a.versionNumber);
  const keyframe = versions.find((version) => version.stage === "ProductionKeyframe" && version.status === "PendingApproval");
  const approvedKeyframe = versions.find((version) => version.stage === "ApprovedKeyframe" && version.status === "Approved");
  const motionPreview = versions.find((version) => version.stage === "MotionPreview" && ["Approved", "PendingApproval"].includes(version.status));
  const render = versions.find((version) => version.stage === "ProductionRender");
  const renderFailed = render?.execution?.status === "Failed";
  const renderCancelled = render?.execution?.status === "Cancelled";
  const takes = [...(shot.takes ?? [])].sort((a, b) => b.versionNumber - a.versionNumber);
  const intent = productionIntentForTier(selectedTier);
  const target = { shotId: shot.id, sourceVersionId: motionPreview?.id ?? "", previousRenderId: render?.id ?? null, ...intent };
  const saved = useSyncExternalStore(submitRender.subscribe, () => submitRender.status(target), () => "none");
  const isBusy = (action: string) => busyKey === `${shot.id}:${action}`;
  const dispatch = (operation: { input: Parameters<typeof api.queueMovieProductionRender>[1]; idempotencyKey: string }) =>
    queueMovieRenderWithReceipt(shot.id, operation.input, operation.idempotencyKey);

  async function queueConfirmedRender() {
    const preflight = await api.getMovieProductionPreflight(shot.id, {
      sourceVersionId: motionPreview!.id,
      targetResolution: intent.targetResolution,
      qualityTier: intent.qualityTier,
    });
    const quote = readMovieProductionRenderQuote(preflight);
    const amount = formatMovieProductionRenderQuote(quote, locale);
    const retry = Boolean(render);
    const prompt = `${t(retry ? "movieBody.production.confirmRetry" : "movieBody.production.confirmPass")}\n${t("movieBody.production.maximumEstimatedPrice")}: ${amount}\n${t("movieBody.production.renderQuoteDetail", { resolution: intent.targetResolution, quality: intent.qualityTier })}`;
    const scene = preflight.checks?.find(c => c.key === "scene_route")?.detail;
    if (!window.confirm(scene ? prompt + "\n" + scene : prompt)) return;
    return submitRender.submit(target, quote, dispatch, true);
  }

  return <article className="movie-production-group">
    <div className="movie-production-shot-heading"><div><span className="movie-production-scene-label">Scene {String(sceneSequence).padStart(2, "0")} · {sceneTitle}</span><h4>{movieShotLabel(shot, "Shot")}</h4><MovieShotDirections description={shot.description} /></div><span className="movie-stage-pill">{displayProductionStage(shot.productionStage)}</span></div>
    <div className="movie-production-lifecycle">
      <ProductionCheckpoint label="Source frame" state={approvedKeyframe ? "Approved" : keyframe ? "Needs review" : "Not started"} tone={approvedKeyframe ? "ready" : keyframe ? "pending" : "quiet"} />
      <ProductionCheckpoint label="Motion check" state={motionPreview ? displayProductionStatus(motionPreview.status) : "Not started"} tone={motionPreview ? motionPreview.status === "Approved" ? "ready" : "pending" : "quiet"} />
      <ProductionCheckpoint label="Master pass" state={render?.execution?.status === "Succeeded" ? "Ready" : renderFailed ? "Needs attention" : renderCancelled ? "Cancelled" : render ? "In progress" : "Not started"} tone={render?.execution?.status === "Succeeded" ? "ready" : renderFailed || renderCancelled ? "failed" : render ? "pending" : "quiet"} />
      <ProductionCheckpoint label="Selected take" state={takes.some((take) => Boolean(take.selectedAt)) ? "Selected" : takes.length ? `${takes.length} available` : "Not selected"} tone={takes.some((take) => Boolean(take.selectedAt)) ? "ready" : "quiet"} />
    </div>
    <div className="movie-production-action-row">
      {keyframe && <button type="button" className="movie-workspace-button is-primary" disabled={Boolean(busyKey)} onClick={() => void onAction(`${shot.id}:approve-keyframe`, () => api.reviewMovieProductionVersion(keyframe.id, { approve: true, reason: "Source frame approved in Production." }))}>{isBusy("approve-keyframe") ? "Approving…" : "Approve source frame"}</button>}
      {approvedKeyframe && !motionPreview && <button type="button" className="movie-workspace-button is-secondary" disabled={Boolean(busyKey)} onClick={() => void onAction(`${shot.id}:motion-preview`, () => api.createMovieMotionPreview(shot.id, { sourceVersionId: approvedKeyframe.id, label: "Motion check" }))}>{isBusy("motion-preview") ? "Preparing…" : "Create motion check"}</button>}
      {motionPreview?.status === "PendingApproval" && <button type="button" className="movie-workspace-button is-primary" disabled={Boolean(busyKey)} onClick={() => void onAction(`${shot.id}:approve-motion`, () => api.reviewMovieProductionVersion(motionPreview.id, { approve: true, reason: "Motion check approved in Production." }))}>{isBusy("approve-motion") ? "Approving…" : "Approve motion check"}</button>}
      {motionPreview?.status === "Approved" && (!render || renderFailed || renderCancelled) && <>
        {saved === "unowned" && <span role="status">{t("movieBody.production.unownedRender")}</span>}
        {(saved === "pending" || saved === "unavailable") && <button type="button" className="movie-workspace-button is-secondary" disabled={Boolean(busyKey)} onClick={() => void onAction(`${shot.id}:render`, () => submitRender.retry(target, dispatch), (receipt, refreshed) => { submitRender.reconcile(target, receipt, refreshed); })}>Retry master pass</button>}
        {saved !== "pending" && saved !== "unavailable" && <button type="button" className="movie-workspace-button is-secondary" disabled={Boolean(busyKey)} onClick={() => void onAction(`${shot.id}:render`, queueConfirmedRender, (receipt, refreshed) => { submitRender.reconcile(target, receipt, refreshed); })}>{isBusy("render") ? t("movieBody.production.checkingQuote") : saved === "unowned" ? t("movieBody.production.reviewCurrentQuote") : render ? "Retry master pass" : "Create master pass"}</button>}
      </>}
      {render?.execution?.status === "Succeeded" && !takes.some((take) => take.generationJobId === render.generationJobId) && <button type="button" className="movie-workspace-button is-primary" disabled={Boolean(busyKey)} onClick={() => void onAction(`${shot.id}:take`, () => api.createMovieTakeFromProduction(render.id, { label: "Master take" }))}>{isBusy("take") ? "Saving…" : "Save as take"}</button>}
    </div>
    {versions.length ? <div className="movie-production-version-list"><span className="movie-production-subhead">Work history</span>{versions.map((version) => <ProductionVersionCard key={version.id} version={version} shot={shot} busyKey={busyKey} onAction={onAction} />)}</div> : <div className="movie-production-empty-line">No work passes yet. Start from an approved visual plan.</div>}
    <div className="movie-production-takes" id="movie-takes"><div className="movie-production-subhead-row"><span className="movie-production-subhead">Take review</span><span className="movie-take-definition">Choose one take, then carry it into the master.</span></div>{takes.length ? takes.map((take) => <MovieTakeCard key={take.id} take={take} shot={shot} busyKey={busyKey} onAction={onAction} />) : <div className="movie-production-empty-line">A take appears only after a real pass has produced a private output.</div>}</div>
  </article>;
}

function ProductionCheckpoint({ label, state, tone }: { label: string; state: string; tone: "ready" | "pending" | "failed" | "quiet" }) {
  return <div className={`movie-production-checkpoint is-${tone}`}><span>{label}</span><strong>{state}</strong></div>;
}

function ProductionVersionCard({ version, shot, busyKey, onAction }: { version: MovieProductionVersion; shot: MovieShot; busyKey: string; onAction: (key: string, work: () => Promise<unknown>) => Promise<void> }) {
  const execution = version.execution;
  const outputAssetId = version.assetId ?? execution?.assetId ?? null;
  const outputIsVideo = version.stage === "ProductionRender" || execution?.assetType?.toLowerCase() === "video";
  const isBusy = (action: string) => busyKey === `${shot.id}:${action}`;
  return <div className="movie-production-version-card"><div className="movie-production-version-top"><div><span className="movie-production-version-number">Pass {version.versionNumber} · {displayProductionStage(version.stage)}</span><strong>{version.label || "Untitled pass"}</strong></div><span className={`movie-stage-pill is-${version.status.toLowerCase()}`}>{displayProductionStatus(version.status)}</span></div>{outputAssetId ? outputIsVideo ? <video className="movie-production-output" src={assetFileUrl(outputAssetId, true)} controls preload="metadata" aria-label={`${displayProductionStage(version.stage)} output`} /> : <img className="movie-production-output" src={assetFileUrl(outputAssetId, true)} alt={`${displayProductionStage(version.stage)} output`} /> : <div className="movie-production-preview-empty"><Film size={15} /><span>{execution ? `${execution.progressPercent}% complete` : "No output yet"}</span></div>}{execution && <ProductionExecutionSummary execution={execution} />}{version.rejectionReason && <div className="movie-production-failure"><XCircleIcon /> {version.rejectionReason}</div>}{version.stage === "ProductionKeyframe" && version.status === "PendingApproval" && <button type="button" className="movie-text-action" disabled={Boolean(busyKey)} onClick={() => void onAction(`${shot.id}:approve-keyframe`, () => api.reviewMovieProductionVersion(version.id, { approve: true, reason: "Source frame approved in Production." }))}>{isBusy("approve-keyframe") ? "Approving…" : "Approve source frame"}</button>}</div>;
}

function ProductionExecutionSummary({ execution }: { execution: NonNullable<MovieProductionVersion["execution"]> }) {
  const failures = execution.attempts.filter((attempt) => attempt.failureCode || attempt.qualityControlRejected);
  return <div className="movie-production-execution"><div><span>Progress</span><strong>{execution.status === "Succeeded" ? "Ready" : execution.status === "Failed" ? "Needs attention" : execution.status === "Cancelled" ? "Cancelled" : `${execution.progressPercent}%`}</strong></div><div><span>Quality check</span><strong>{execution.qualityControlStatus || "Pending"}</strong></div><div><span>Pass history</span><strong>{execution.attemptCount} recorded</strong></div>{(execution.errorCode || failures.length > 0 || execution.status === "Cancelled") && <div className="movie-production-failure-detail"><span>Escalation</span><strong>{execution.status === "Cancelled" ? "This pass ended; review before retrying" : "Review this pass before continuing"}</strong>{execution.errorMessage && <small>Additional details are available in the production record.</small>}</div>}</div>;
}

function MovieTakeCard({ take, shot, busyKey, onAction }: { take: MovieTake; shot: MovieShot; busyKey: string; onAction: (key: string, work: () => Promise<unknown>) => Promise<void> }) {
  const isBusy = (action: string) => busyKey === `${shot.id}:${action}`;
  const selected = Boolean(take.selectedAt);
  const finalized = Boolean(take.finalizedAt);
  return <div className={`movie-take-card ${selected ? "is-selected" : ""} ${finalized ? "is-final" : ""}`}><div className="movie-take-copy"><span>Take v{take.versionNumber}</span><strong>{take.label}</strong><small>{displayProductionStatus(take.status)} · {take.qualityLevel}{selected ? " · Selected" : ""}{finalized ? " · Mastered" : ""}</small></div>{take.assetId ? <video className="movie-take-video" src={assetFileUrl(take.assetId, true)} controls preload="metadata" aria-label={take.label} /> : <div className="movie-production-preview-empty"><Film size={15} /><span>Private output pending</span></div>}<div className="movie-take-actions">{take.status !== "Approved" && take.status !== "Rejected" && <button type="button" className="movie-text-action" disabled={Boolean(busyKey)} onClick={() => void onAction(`${shot.id}:approve-take`, () => api.approveMovieTake(take.id, { decision: "Approved", comment: "Take approved in Production." }))}>{isBusy("approve-take") ? "Approving…" : "Approve take"}</button>}{!selected && <button type="button" className="movie-text-action" disabled={Boolean(busyKey) || take.status === "Rejected"} onClick={() => void onAction(`${shot.id}:select-take`, () => api.selectMovieTake(take.id))}>{isBusy("select-take") ? "Selecting…" : "Choose take"}</button>}{!finalized && <button type="button" className="movie-workspace-button is-primary" disabled={Boolean(busyKey) || take.status !== "Approved"} onClick={() => void onAction(`${shot.id}:finalize-take`, () => api.finalizeMovieTake(take.id))}>{isBusy("finalize-take") ? "Finishing…" : "Carry into master"}</button>}</div></div>;
}

function formatEditTime(seconds: number) {
  return formatMovieTimecode(Math.max(0, Math.floor(seconds * 1000)), { showMilliseconds: false });
}

function EditModule({ project, onRefresh }: { project: MovieProject; onRefresh: () => Promise<void> }) {
  const { t } = useLocale();
  const model = useMemo(() => buildMovieEditModel(project), [project]);
  const [selectedSceneId, setSelectedSceneId] = useState<string | null>(model.scenes[0]?.id ?? null);
  const [playheadSeconds, setPlayheadSeconds] = useState(0);
  const [refreshing, setRefreshing] = useState(false);
  const [refreshError, setRefreshError] = useState("");
  const selectedScene = model.scenes.find((scene) => scene.id === selectedSceneId) ?? model.scenes[0] ?? null;
  const blockers = model.scenes.flatMap((scene) => scene.blockers.map((blocker) => `${scene.title}: ${blocker}`));
  const timelineWidth = Math.max(model.durationSeconds, 1);
  const boundedPlayheadSeconds = clampMovieEditPlayhead(playheadSeconds, model.durationSeconds);

  function selectScene(sceneId: string) {
    const scene = model.scenes.find((item) => item.id === sceneId);
    if (!scene) return;
    setSelectedSceneId(scene.id);
    setPlayheadSeconds(scene.startSeconds);
  }

  function handleSceneKeyDown(event: KeyboardEvent<HTMLButtonElement>, sceneId: string) {
    const nextSceneId = moveMovieEditSelection(model, sceneId, event.key);
    if (!nextSceneId) return;
    event.preventDefault();
    selectScene(nextSceneId);
    document.getElementById(`movie-edit-scene-${nextSceneId}`)?.focus();
  }

  async function refreshTimeline() {
    setRefreshing(true);
    setRefreshError("");
    try {
      await onRefresh();
    } catch (cause) {
      setRefreshError(cause instanceof Error ? cause.message : "The timeline could not be refreshed.");
    } finally {
      setRefreshing(false);
    }
  }

  return <div className="movie-module-stack movie-edit-module">
    <section className="movie-workspace-section movie-edit-overview" aria-labelledby="movie-edit-title">
      <div className="movie-section-head">
        <div><span className="movie-workspace-kicker">{t("movieBody.edit.timeline")}</span><h3 id="movie-edit-title">{model.timelineReady ? "Timeline is ready for review" : "Build the edit from persisted scene state"}</h3><p>{model.scenes.length ? "Select a scene to inspect its duration, output status, and edit blockers. The timeline never implies readiness that the project has not recorded." : t("movieDeep.timelineNeedsFootage")}</p></div>
        <div className="movie-edit-toolbar"><span className="movie-section-count">{model.readySceneCount}/{model.scenes.length} scenes reviewable</span><button type="button" className="movie-workspace-button is-quiet" onClick={() => void refreshTimeline()} disabled={refreshing}><RefreshCw size={13} className={refreshing ? "movie-director-spin" : undefined} /> {refreshing ? "Refreshing…" : "Refresh timeline"}</button></div>
      </div>
      <div className={`movie-edit-validation ${model.timelineReady ? "is-ready" : "is-blocked"}`} role={model.timelineReady ? "status" : "alert"} aria-live="polite">
        <div><strong>{model.timelineReady ? "All scene outputs are reviewable." : `${model.blockedSceneCount + model.reviewSceneCount} scene${model.blockedSceneCount + model.reviewSceneCount === 1 ? " needs" : "s need"} attention.`}</strong><span>{model.timelineReady ? "The edit room is grounded in the current persisted project." : "Resolve the scene-level blockers before handing this sequence to an editor."}</span></div>
        <span>{formatEditTime(model.durationSeconds)} total</span>
      </div>
      {refreshError && <div className="movie-edit-error" role="alert"><AlertCircle size={14} /><span>{refreshError}</span><button type="button" className="movie-text-action" onClick={() => void refreshTimeline()}>Retry</button></div>}
    </section>

    <section className="movie-workspace-section movie-edit-timeline-section" aria-labelledby="movie-edit-timeline-title">
      <div className="movie-section-head"><div><span className="movie-workspace-kicker">Sequence editor</span><h3 id="movie-edit-timeline-title">{model.scenes.length ? "Scene timeline" : t("movieBody.edit.waiting")}</h3></div><span className="movie-section-count">{model.scenes.length ? `${model.scenes.length} scene blocks` : t("movieDeep.noSceneBlocks")}</span></div>
      {model.scenes.length ? <><div className="movie-edit-ruler" aria-hidden="true"><span>00:00</span><span>{formatEditTime(model.durationSeconds / 2)}</span><span>{formatEditTime(model.durationSeconds)}</span></div><div className="movie-edit-track" role="listbox" aria-label="Movie scene timeline" aria-activedescendant={selectedScene ? `movie-edit-scene-${selectedScene.id}` : undefined}>{model.scenes.map((scene) => { const selected = scene.id === selectedScene?.id; return <button key={scene.id} id={`movie-edit-scene-${scene.id}`} type="button" role="option" aria-selected={selected} aria-label={`Scene ${scene.sequence}, ${scene.title}, ${scene.readiness === "ready" ? "reviewable" : scene.readiness === "needs-review" ? "needs review" : "blocked"}`} tabIndex={selected ? 0 : -1} className={`movie-edit-scene is-${scene.readiness} ${selected ? "is-selected" : ""}`} style={{ width: `${Math.max(9, (scene.durationSeconds / timelineWidth) * 100)}%` }} onClick={() => selectScene(scene.id)} onKeyDown={(event) => handleSceneKeyDown(event, scene.id)}><span>{String(scene.sequence).padStart(2, "0")}</span><strong>{scene.title}</strong><small>{formatEditTime(scene.durationSeconds)} · {scene.readiness === "ready" ? "Reviewable" : scene.readiness === "needs-review" ? "Needs review" : "Blocked"}</small></button>; })}</div><div className="movie-edit-playhead"><label htmlFor="movie-edit-playhead-range"><span>Playhead</span><strong>{formatEditTime(boundedPlayheadSeconds)}</strong></label><input id="movie-edit-playhead-range" type="range" min={0} max={model.durationSeconds} step={0.1} value={boundedPlayheadSeconds} onChange={(event) => setPlayheadSeconds(clampMovieEditPlayhead(Number(event.target.value), model.durationSeconds))} aria-valuetext={formatEditTime(boundedPlayheadSeconds)} disabled={model.durationSeconds === 0} /></div></> : <EmptyGeneratedStage title={t("movieBody.edit.waiting")} text={t("movieDeep.timelineNeedsFootage")} />}
    </section>

    {selectedScene && <section className="movie-edit-inspector" aria-labelledby="movie-edit-inspector-title"><div><span className="movie-workspace-kicker">Selected scene · {String(selectedScene.sequence).padStart(2, "0")}</span><h3 id="movie-edit-inspector-title">{selectedScene.title}</h3><p>{selectedScene.readiness === "ready" ? "This scene has a reviewable output and can be inspected in sequence." : "This scene remains visible in the edit map, but its persisted state is not ready for hand-off."}</p></div><div className={`movie-edit-status is-${selectedScene.readiness}`}><strong>{selectedScene.readiness === "ready" ? "Reviewable" : selectedScene.readiness === "needs-review" ? "Needs review" : "Blocked"}</strong><span>{formatEditTime(selectedScene.startSeconds)}–{formatEditTime(selectedScene.endSeconds)} · {selectedScene.clipStatus || "No output recorded"}</span></div><section className="movie-edit-output-preview" aria-labelledby="movie-edit-output-title"><div className="movie-section-head"><div><span className="movie-workspace-kicker">Persisted scene output</span><h4 id="movie-edit-output-title">Review the actual footage</h4></div>{selectedScene.clipAssetId && <a className="movie-workspace-button is-quiet" href={assetFileUrl(selectedScene.clipAssetId)} download>Download scene output</a>}</div>{selectedScene.clipAssetId ? <video className="movie-production-output" src={assetFileUrl(selectedScene.clipAssetId, true)} controls preload="metadata" aria-label={`${selectedScene.title} scene output`} /> : <div className="movie-production-preview-empty"><Film size={17} /><span>No private scene output recorded yet.</span></div>}</section>{selectedScene.blockers.length > 0 && <div className="movie-edit-blockers"><span className="movie-inspector-label">Validation blockers</span><ul>{selectedScene.blockers.map((blocker) => <li key={blocker}>{blocker}</li>)}</ul></div>}{!selectedScene.blockers.length && <div className="movie-edit-clear"><CheckCircle2 size={15} /><span>No scene-level blockers are recorded. Continue review from this selected block.</span></div>}</section>}

    {blockers.length > 0 && <p className="movie-edit-footnote"><ShieldCheck size={13} /> {blockers.length} validation signal{blockers.length === 1 ? "" : "s"} remain visible in the edit map; no provider call or media mutation is performed here.</p>}
  </div>;
}
function RecordLine({ label, value }: { label: string; value: string | null | undefined }) {
  return <div className="movie-record-line"><span>{label}</span><p>{value || "Not set yet"}</p></div>;
}

function ModuleIntro({ icon, title, text }: { icon: ReactNode; title: string; text: string }) {
  return <section className="movie-future-module movie-future-module-inline"><div className="movie-future-icon">{icon}</div><div><h3>{title}</h3><p>{text}</p></div></section>;
}

function EmptyGeneratedStage({ title = "No generated footage yet", text = "The plan is saved. Real scene output will appear here when it exists." }: { title?: string; text?: string }) {
  return <div className="movie-generated-empty"><div className="movie-empty-orbit"><Film size={25} /></div><h4>{title}</h4><p>{text}</p></div>;
}

function WorkspaceSkeleton() { const { t } = useLocale(); return <div className="movie-studio-page movie-full-workspace" aria-busy="true" aria-label={t("movieShell.loading")}><div className="movie-workspace-skeleton-header"><span className="movie-skeleton-line is-short" /><span className="movie-skeleton-line is-title" /><span className="movie-skeleton-line is-copy" /></div><div className="movie-workspace-skeleton-layout"><div className="movie-workspace-skeleton-nav">{Array.from({ length: 8 }, (_, index) => <span className="movie-skeleton-line" key={index} />)}</div><div className="movie-workspace-skeleton-main"><span className="movie-skeleton-line is-kicker" /><span className="movie-skeleton-line is-heading" /><span className="movie-skeleton-line is-copy" /><div className="movie-skeleton-stage" /><div className="movie-skeleton-rows"><span /><span /><span /></div></div><div className="movie-workspace-skeleton-inspector"><span className="movie-skeleton-line is-short" /><span className="movie-skeleton-line" /><span className="movie-skeleton-line is-copy" /><span className="movie-skeleton-line" /></div></div></div>; }

function EmptyModule({ title = "Nothing here yet", text }: { title?: string; text: string }) {
  return <div className="movie-module-empty"><Film size={17} /><strong>{title}</strong><p>{text}</p></div>;
}

function Metric({ label, value }: { label: string; value: number }) {
  return <div className="movie-metric"><span>{label}</span><strong>{value}</strong></div>;
}

function XCircleIcon() {
  return <span className="movie-error-icon" aria-hidden="true">!</span>;
}
