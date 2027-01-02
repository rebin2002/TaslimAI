"use client";

import { soundSummary } from "./movieSoundLabels";
import { fullSound } from "./MovieSoundLayers";
import { DirectorCheck, MovieSettings, useMovieOptions } from "./MovieOutput";
import { defaults, eligible, type Menu, type Output } from "@/lib/movieOutput";
import { MovieShotDirections } from "./MovieShotDirections";
import { movieShotLabel } from "@/lib/movieShotTitle";
import { MovieShotDialogue } from "./MovieShotDialogue";
import { useEffect, useMemo, useRef, useState, useSyncExternalStore } from "react";
import {
  AlertTriangle,
  Check,
  CheckCircle2,
  ChevronRight,
  CircleAlert,
  Clapperboard,
  Film,
  Flag,
  LoaderCircle,
  LockKeyhole,
  Play,
  RefreshCw,
  ShieldCheck,
  TimerReset,
  WandSparkles,
  X,
} from "lucide-react";
import { receiptVersionId, confirmedMovieRenderInput, queueMovieRenderWithReceipt, useMovieRenderOperation } from "@/lib/useMovieRenderOperation";
import { useLocale } from "@/components/LocaleProvider";
import { api, type MovieOverviewCost, type MovieProductionPriceIntent, type MovieProductionVersion, type MovieProject, type MovieSelectiveRegenerationResponse, type MovieTake } from "@/lib/api";
import { assetFileUrl } from "@/lib/apiBase";
import { enumerateMovieScenes, movieNavigationKey } from "@/lib/movieSceneSelection";
import { MovieProductionNavigator } from "./MovieProductionNavigator";
import styles from "./MovieProductionNavigator.module.css";
import { MovieSourceFrameControls } from "@/components/MovieSourceFrameControls";
import { MovieBudgetReadinessPanel } from "@/components/MovieBudgetReadinessPanel";
import {
  activeRenderPhase,
  buildMovieProductionWorkspaceModel,
  movieProductionExecutionState,
  movieProductionProgressPercent,
  type MovieProductionWorkspaceAdapter,
  type ProductionReadiness,
  type ProductionWorkspaceFilter,
  type ProductionWorkspaceShot,
  type ProductionWorkspaceStage,
} from "@/lib/movieProductionWorkspace";
import { hasActiveMovieProductionExecution, nextMovieProductionPollDelay } from "@/lib/movieProductionPolling";
import { productionIntentForTier, type MovieResolutionTier } from "@/lib/movieProductionResolution";
import { formatMovieProductionRenderQuote, readEconomyRenderOffer, readMovieProductionRenderQuote, type MovieProductionRenderQuote } from "@/lib/movieProductionQuote";
import { buildMovieRegenerationConfirmation, confirmMovieRegenerationIfAllowed, formatMovieRegenerationCost, isDefinitiveMovieRegenerationRefusal, movieRegenerationAttemptIsCurrent, newMovieRegenerationKeys, retireMovieRegenerationAttempt, type MovieRegenerationAttempt, type MovieRegenerationConfirmationState } from "@/lib/movieRegenerationConfirmation";

const stageRail: Array<{ id: ProductionWorkspaceStage; label: string; detail: string }> = [
  { id: "shot-plan", label: "Shot plan", detail: "Approved intent" },
  { id: "keyframe", label: "Keyframe", detail: "Source frame" },
  { id: "candidates", label: "Candidates", detail: "Working passes" },
  { id: "review", label: "Review", detail: "Human decision" },
  { id: "select", label: "Select", detail: "Canonical take" },
  { id: "finish", label: "Finish", detail: "Draft · Upgrade · Master" },
  { id: "timeline", label: "Timeline", detail: "Ready to edit" },
];

const stageOrder = stageRail.map((item) => item.id);

function createApiAdapter(): MovieProductionWorkspaceAdapter {
  return {
    createKeyframe: (shotId, sourceVersionId, compositionJson, operationKey, referenceFrameVersionId) =>
      api.generateMovieKeyframe(shotId, { sourceStoryboardVersionId: sourceVersionId, compositionJson, label: "Source frame",
        ...(referenceFrameVersionId ? { referenceFrameVersionId } : {}) }, operationKey),
    reviewVersion: (versionId, input) => api.reviewMovieProductionVersion(versionId, input),
    createMotionPreview: (shotId, sourceVersionId) => api.createMovieMotionPreview(shotId, { sourceVersionId, label: "Motion check" }),
    queueRender: (shotId, sourceVersionId, retry, intent, priceIntent, idempotencyKey) => {
      const input = confirmedMovieRenderInput({ sourceVersionId, ...intent }, retry, priceIntent);
      return queueMovieRenderWithReceipt(shotId, input, idempotencyKey);
    },
    recoverOutput: (versionId) => api.recoverMovieProductionOutput(versionId),
    createTake: (versionId) => api.createMovieTakeFromProduction(versionId, { label: "Master take" }),
    approveTake: (takeId) => api.approveMovieTake(takeId, { decision: "Approved", comment: "Take approved in Production." }),
    selectTake: (takeId) => api.selectMovieTake(takeId),
    finalizeTake: (takeId) => api.finalizeMovieTake(takeId),
    requestMaster: (takeId) => api.requestMovieFinalMaster(takeId, { targetProfile: "Uhd4K" }),
  };
}

type PendingProductionConfirmation = { renderOptions?: { regular: MovieProductionRenderQuote; economy: MovieProductionRenderQuote | null; choose: (quote: MovieProductionRenderQuote) => void }; key: string; confirm: () => Promise<unknown>; title: string; detail: string; preview?: MovieRegenerationConfirmationState; renderQuote?: MovieProductionRenderQuote; priceIntent?: MovieProductionPriceIntent; attempt?: MovieRegenerationAttempt; afterRefresh?: (result: unknown, refreshed: MovieProject | void) => void };

function isExpensiveProductionAction(key: string) {
  return /:(keyframe|motion|render|retry|master|regenerate)(?:$|-)/.test(key);
}

function confirmationCopy(key: string, t: (key: string) => string) {
  if (key.includes(":master")) return { title: t("movieBody.production.confirmMaster"), detail: t("movieBody.production.confirmMasterDetail") };
  if (key.includes(":render") || key.includes(":retry")) return { title: t("movieBody.production.confirmPass"), detail: t("movieBody.production.confirmPassDetail") };
  if (key.includes(":regenerate")) return { title: t("movieBody.production.confirmRegeneration"), detail: t("movieBody.production.confirmRegenerationDetail") };
  if (key.includes(":keyframe")) return { title: t("movieBody.production.confirmKeyframe"), detail: t("movieBody.production.confirmKeyframeDetail") };
  return { title: t("movieBody.production.confirmMotion"), detail: t("movieBody.production.confirmMotionDetail") };
}

export function MovieProductionWorkspace({ project, accountId, completionPercent, onRefresh, onTarget, cost = null, adapter = createApiAdapter() }: { onTarget?: (sceneId: string | null, shotId: string | null) => void; accountId?: string; project: MovieProject; completionPercent: number; onRefresh: () => Promise<MovieProject | void>; cost?: MovieOverviewCost | null; adapter?: MovieProductionWorkspaceAdapter }) {
  const { locale, t, languagePackId } = useLocale();
  const menu = useMovieOptions();
  const [overrides, setOverrides] = useState<Record<string,Output>>({});
  const submitRender = useMovieRenderOperation(accountId, project);
  const [outlineNumbers, setOutlineNumbers] = useState<ReadonlyMap<string, number> | null>(null);
  const hasLocalNumbers = project.scenes.some((scene, index) => scene.sequence !== index + 1);
  const orderingKey = hasLocalNumbers ? JSON.stringify(project.scenes.map(scene => [scene.id, scene.sequence])) : "";
  useEffect(() => {
    if (!orderingKey) return;
    let active = true;
    void api.getMovieScenesWorkspace(project.id).then(workspace => {
      const numbers = new Map(enumerateMovieScenes(workspace.acts).map(entry => [entry.scene.id, entry.number]));
      if (active) setOutlineNumbers(numbers);
    }).catch(() => { /* The production list is also usable with its persisted scene order. */ });
    return () => { active = false; };
  }, [project.id, orderingKey]);
  const model = useMemo(() => buildMovieProductionWorkspaceModel(project, t, hasLocalNumbers ? outlineNumbers : null),
    [project, t, hasLocalNumbers, outlineNumbers]);
  const displayProgress = movieProductionProgressPercent(model.shots.length ? model.progressPercent : completionPercent);
  const [acceptedVersions, setAcceptedVersions] = useState<Record<string, string>>({});
  const awaitingStatus = (item: ProductionWorkspaceShot) => Boolean(acceptedVersions[item.shot.id]
    && !item.versions.some(version => version.id === acceptedVersions[item.shot.id]));
  const hasActiveExecution = hasActiveMovieProductionExecution(project) || model.shots.some(awaitingStatus);
  const [filter, setFilter] = useState<ProductionWorkspaceFilter>("all");
  const [selectedTier, setSelectedTier] = useState<MovieResolutionTier>(model.counts.selectedTakes > 0 ? "Master" : model.counts.candidates > 0 ? "Upgrade" : "Draft");
  const [busyKey, setBusyKey] = useState("");
  const [error, setError] = useState("");
  const [refreshError, setRefreshError] = useState("");
  const [lastAction, setLastAction] = useState<(() => Promise<void>) | null>(null);
  const [confirmation, setConfirmation] = useState<PendingProductionConfirmation | null>(null);
  const regenerationAttemptsRef = useRef(new Map<string, MovieRegenerationAttempt>());
  const regenerationGenerationRef = useRef(0);
  const regenerationActionTokenRef = useRef(0);
  const interactionLocked = Boolean(busyKey) || Boolean(confirmation);
  const actionBusyKey = interactionLocked ? "__movie_production_interaction_locked__" : busyKey;
  const refreshRef = useRef(onRefresh);
  const confirmationHeading = useRef<HTMLHeadingElement>(null);
  useEffect(() => { if (confirmation) confirmationHeading.current?.focus(); }, [confirmation]);

  useEffect(() => { refreshRef.current = onRefresh; }, [onRefresh]);
  useEffect(() => {
    if (!hasActiveExecution) return;
    let active = true;
    let retry = 0;
    let timer: number;
    async function poll() {
      try {
        await refreshRef.current();
        if (!active) return;
        retry = 0;
        setRefreshError("");
      } catch {
        if (!active) return;
        retry++;
        setRefreshError("Production status could not be refreshed. Retrying automatically.");
      }
      if (active) timer = window.setTimeout(poll, nextMovieProductionPollDelay(true, retry) ?? 1_000);
    }
    timer = window.setTimeout(poll, 1_000);
    return () => { active = false; window.clearTimeout(timer); };
  }, [hasActiveExecution]);

  function regenerationAttempt(key: string) {
    const existing = regenerationAttemptsRef.current.get(key);
    if (existing) return existing;
    const attempt: MovieRegenerationAttempt = { key, generation: ++regenerationGenerationRef.current, keys: newMovieRegenerationKeys() };
    regenerationAttemptsRef.current.set(key, attempt);
    return attempt;
  }

  function retireRegenerationAttempt(attempt: MovieRegenerationAttempt) {
    const current = regenerationAttemptsRef.current.get(attempt.key);
    if (!retireMovieRegenerationAttempt(current, attempt)) regenerationAttemptsRef.current.delete(attempt.key);
  }

  function cancelRegenerationConfirmation(pending: PendingProductionConfirmation) {
    setConfirmation(null);
    if (pending.attempt) {
      retireRegenerationAttempt(pending.attempt);
      regenerationActionTokenRef.current += 1;
      setLastAction(null);
    }
  }

  const regenerateShot = (item: ProductionWorkspaceShot) => async (): Promise<MovieSelectiveRegenerationResponse> => {
    const key = `${item.shot.id}:regenerate`;
    const sourceVersion = item.motion ?? item.keyframe ?? item.render;
    return api.createMovieRegenerationRequest(item.shot.id, {
      actionType: "production_render", requestedStage: "ProductionRender",
      reason: "Recover the failed production render from the latest approved source.",
      sourceVersionId: sourceVersion?.id ?? null, changedInputsJson: JSON.stringify({ recovery: "production_render", sourceVersionId: sourceVersion?.id ?? null }),
      compositionJson: sourceVersion?.compositionJson ?? "{}",
    }, regenerationAttempt(key).keys.create);
  };

  async function executeAction(key: string, work: () => Promise<unknown>, priceIntent?: MovieProductionPriceIntent, pending?: PendingProductionConfirmation, afterRefresh?: PendingProductionConfirmation["afterRefresh"], retryAction?: () => Promise<void>) {
    const submittingShot = key.endsWith(":submit-render") ? key.slice(0, -":submit-render".length) : null;
    if (submittingShot) setFilter("all");
    setBusyKey(key);
    setError("");
    setLastAction(() => async () => {
      if (pending?.renderQuote) setConfirmation(pending);
      else if (retryAction) await retryAction();
      else await runAction(key, work, priceIntent);
    });
    let result: unknown;
    try {
      result = await work();
      const versionId = submittingShot && receiptVersionId(result);
      if (submittingShot && versionId) setAcceptedVersions(previous => ({ ...previous, [submittingShot]: versionId }));
    } catch (cause) {
      setError(cause instanceof Error ? cause.message : "That production decision could not be saved.");
      setBusyKey("");
      return;
    }
    try {
      const refreshed = await onRefresh();
      afterRefresh?.(result, refreshed);
      setRefreshError("");
      setLastAction(null);
    } catch {
      setRefreshError("Production status could not be refreshed. Reload the workspace to see the latest state.");
      setLastAction(() => async () => {
        await onRefresh();
        setRefreshError("");
        setLastAction(null);
      });
    } finally {
      setBusyKey("");
    }
  }

  async function runAction(key: string, work: () => Promise<unknown>, priceIntent?: MovieProductionPriceIntent, afterRefresh?: PendingProductionConfirmation["afterRefresh"]) {
    if (busyKey || confirmation) return;
    if (isExpensiveProductionAction(key)) {
      if (key.includes(":regenerate")) {
        await prepareRegeneration(key, work);
        return;
      }
      const copy = confirmationCopy(key, t);
      setConfirmation({ key, confirm: work, priceIntent, afterRefresh, ...copy });
      return;
    }
    await executeAction(key, work);
  }

  async function prepareRender(shotId: string, sourceVersionId: string, previousRenderId: string | null, intent: ReturnType<typeof productionIntentForTier>) {
    if (busyKey || confirmation) return;
    const key = `${shotId}:render`;
    setBusyKey(key);
    setError("");
    try {
      const preview = await api.getMovieProductionPreflight(shotId, { sourceVersionId, targetResolution: intent.targetResolution, qualityTier: intent.qualityTier, ...(intent.generateAudio ? { generateAudio: true } : {}) });
      const approvedAudio = preview.checks?.some(c => c.key === "dialogue_approval" && c.satisfied && c.detail?.includes("recordings"));
      const regular = readMovieProductionRenderQuote(preview);
      const economy = readEconomyRenderOffer(preview, intent.generateAudio);
      const retry = previousRenderId !== null;
      const target = { shotId, sourceVersionId, previousRenderId, ...intent };
      const legacyNotice = submitRender.status(target) === "unowned" ? " " + t("movieBody.production.unownedRender") : "";
      const choose = (renderQuote: MovieProductionRenderQuote) => {
        const work = () => submitRender.submit(target, renderQuote,
          (operation) => adapter.queueRender(shotId, sourceVersionId, retry, intent, renderQuote, operation.idempotencyKey), Boolean(accountId));
        setConfirmation({
          renderOptions: preview.economyOffer ? { regular, economy, choose } : undefined,
          key: `${shotId}:submit-render`, confirm: work, priceIntent: renderQuote, renderQuote,
          afterRefresh: (receipt, refreshed) => { submitRender.reconcile(target, receipt, refreshed); },
          title: t(retry ? "movieBody.production.confirmRetry" : "movieBody.production.confirmPass"),
          detail: t("movieBody.production.renderQuoteDetail", { resolution: intent.targetResolution, quality: menu?.managed ? (intent.qualityTier==="Fast"?"Preview":intent.qualityTier==="Cinematic"?"Pro":"Standard") : intent.qualityTier })
            + (project.outputSettings?.independentSound ? " · " + soundSummary(languagePackId, {...project.outputSettings,voiceover:!!approvedAudio}) : approvedAudio ? " · Silent picture with approved voices in preview and export" : menu?.managed ? (intent.generateAudio ? " · With audio" : " · Silent") : "") + (!renderQuote.economyRender && preview.checks?.find(c => c.key === "scene_route")?.detail
              ? " · " + preview.checks.find(c => c.key === "scene_route")?.detail : "") + legacyNotice,
        });
      };
      choose(regular);
    } catch (cause) { setError(cause instanceof Error ? cause.message : "The production quote could not be checked."); }
    finally { setBusyKey(""); }
  }
  async function retryPendingRender(shotId: string, target: Parameters<typeof submitRender.retry>[0]) {
    const key = `${shotId}:submit-render`;
    const work = () => submitRender.retry(target, operation => queueMovieRenderWithReceipt(shotId, operation.input, operation.idempotencyKey));
    const afterRefresh = (receipt: unknown, refreshed: MovieProject | void) => { submitRender.reconcile(target, receipt, refreshed); };
    async function replay() {
      await executeAction(key, work, undefined, undefined, afterRefresh, replay);
    }
    await replay();
  }
  async function prepareRegeneration(key: string, work: () => Promise<unknown>) {
    const attempt = regenerationAttempt(key);
    const actionToken = ++regenerationActionTokenRef.current;
    setBusyKey(key);
    setError("");
    setLastAction(() => async () => { await runAction(key, work); });
    try {
      const response = await work() as MovieSelectiveRegenerationResponse;
      if (actionToken !== regenerationActionTokenRef.current || !movieRegenerationAttemptIsCurrent(regenerationAttemptsRef.current.get(key), attempt)) return;
      const preview = buildMovieRegenerationConfirmation(response);
      if (preview.blockedReason === "already-confirmed") {
        retireRegenerationAttempt(attempt);
        setConfirmation(null);
        setLastAction(null);
        try {
          await onRefresh();
          setRefreshError("");
        } catch {
          setRefreshError("Production status could not be refreshed. Reload the workspace to see the latest state.");
        }
        return;
      }
      const copy = confirmationCopy(key, t);
      setConfirmation({
        key,
        ...copy,
        preview,
        attempt,
        confirm: async () => {
          try {
            const confirmed = await confirmMovieRegenerationIfAllowed(preview, (requestId) => api.confirmMovieRegeneration(requestId, true, attempt.keys.confirm));
            if (confirmed) retireRegenerationAttempt(attempt);
            return confirmed;
          } catch (cause) {
            if (isDefinitiveMovieRegenerationRefusal(cause) && movieRegenerationAttemptIsCurrent(regenerationAttemptsRef.current.get(key), attempt)) {
              retireRegenerationAttempt(attempt);
              setLastAction(null);
            }
            throw cause;
          }
        },
      });
    } catch (cause) {
      if (actionToken === regenerationActionTokenRef.current && movieRegenerationAttemptIsCurrent(regenerationAttemptsRef.current.get(key), attempt)) {
        if (isDefinitiveMovieRegenerationRefusal(cause)) {
          retireRegenerationAttempt(attempt);
          setLastAction(null);
        }
        setError(cause instanceof Error ? cause.message : t("movieBody.production.regenerationPrepareError"));
      }
    } finally {
      if (actionToken === regenerationActionTokenRef.current) setBusyKey("");
    }
  }

  return <div className="movie-production-workspace" data-testid="movie-production-workspace">
    {confirmation && <section className="movie-production-confirmation" role="dialog" aria-modal="false" aria-labelledby="movie-production-confirmation-title"><div className="movie-budget-readiness-icon"><AlertTriangle size={16} /></div><div><span className="movie-workspace-kicker">{t("movieBody.production.reviewBeforeContinuing")}</span><h3 ref={confirmationHeading} tabIndex={-1} id="movie-production-confirmation-title">{confirmation.title}</h3><p>{confirmation.detail} {confirmation.key.endsWith(":keyframe") ? null : t("movieBody.production.nothingCharged")}</p>
      {confirmation.renderOptions && (confirmation.renderOptions.economy
        ? <div className="movie-production-confirmation-actions">
          {[confirmation.renderOptions.regular, confirmation.renderOptions.economy].map(option =>
            <button type="button" key={option.quoteFingerprint} disabled={Boolean(busyKey)}
              className={option === confirmation.renderQuote ? "movie-workspace-button is-primary" : "movie-workspace-button is-secondary"}
              aria-pressed={option === confirmation.renderQuote}
              onClick={() => confirmation.renderOptions?.choose(option)}>
              {t(option.economyRender ? "movieBody.production.economyRender" : "movieBody.production.realTimeRender")}
              {" · "}{formatMovieProductionRenderQuote(option, locale)}
            </button>)}
        </div>
        : <p>{t("movieBody.production.realTimeOnly")}</p>)}
      {confirmation.renderQuote && <div className="movie-production-confirmation-preview" aria-live="polite"><span>{t("movieBody.production.maximumEstimatedPrice")}</span><strong>{formatMovieProductionRenderQuote(confirmation.renderQuote, locale)}</strong><small>{t("movieBody.production.costEstimate")}</small></div>}{confirmation.preview && <div className="movie-production-confirmation-preview" aria-live="polite"><span>{t("movieBody.production.serverCostPreview")}</span><strong>{formatMovieRegenerationCost(confirmation.preview.preview, locale) ?? t("movieBody.production.costUnknown")}</strong><small>{formatMovieRegenerationCost(confirmation.preview.preview, locale) ? t("movieBody.production.costEstimate") : t("movieBody.production.costEstimateUnknown")}</small>{confirmation.preview.preview.guardrails?.warnings.map((warning) => <small key={warning.code}>{warning.message}</small>)}</div>}{confirmation.preview?.blockedReason && <p className="movie-production-confirmation-blocked" role="alert">{confirmation.preview.blockedReason === "server-blocked" ? t("movieBody.production.serverReadinessBlocked") : confirmation.preview.blockedReason === "readiness-unavailable" ? t("movieBody.production.readinessUnavailable") : t("movieBody.production.confirmationRequired")}</p>}<div className="movie-production-confirmation-actions"><button type="button" className="movie-workspace-button is-primary" disabled={Boolean(busyKey) || Boolean(confirmation.preview && !confirmation.preview.canConfirm)} onClick={() => { const pending = confirmation; setConfirmation(null); void executeAction(pending.key, pending.confirm, pending.priceIntent, pending, pending.afterRefresh); }}>{confirmation.renderQuote?.economyRender ? t("movieBody.production.confirmEconomy") : confirmation.renderQuote ? t("movieBody.production.confirmAndQueue") : t("movieBody.production.continue")}</button><button type="button" className="movie-workspace-button is-secondary" disabled={Boolean(busyKey)} onClick={() => cancelRegenerationConfirmation(confirmation)}>{t("movieBody.production.notNow")}</button></div></div></section>}

    {error && <div className="movie-production-recovery" role="alert"><CircleAlert size={16} /><div><strong>We kept your plan safe.</strong><span>{error}</span></div><div className="movie-production-recovery-actions">{lastAction && <button type="button" onClick={() => void lastAction()} disabled={Boolean(busyKey)}><RefreshCw size={13} /> Retry last action</button>}<button type="button" onClick={() => void onRefresh()} disabled={Boolean(busyKey)}><RefreshCw size={13} /> Reload workspace</button></div></div>}
    {refreshError && <div className="movie-production-recovery" role="status"><RefreshCw size={16} /><div><strong>Live status is temporarily unavailable.</strong><span>{refreshError}</span></div><div className="movie-production-recovery-actions"><button type="button" onClick={() => void onRefresh()} disabled={Boolean(busyKey)}><RefreshCw size={13} /> Reload workspace</button></div></div>}

    <MovieProductionNavigator model={model} locked={interactionLocked} filter={filter} onFilter={setFilter} onTarget={onTarget}
      storageKey={movieNavigationKey(accountId, project)}
      empty={<ProductionEmptyState filter={filter} hasShots={model.counts.shots > 0} />}
      budget={<details className={styles.disclosure} data-production-budget>
        <summary>{t("movieNav.budget")} <small>· {selectedTier === "Draft" ? "480p Draft" : selectedTier}</small></summary>
        {menu?.managed && <p>Use this panel for planning. The settings on each shot determine the render and its final quote.</p>}
        <MovieBudgetReadinessPanel project={project} workspace={model} cost={cost} selectedTier={selectedTier} interactionLocked={interactionLocked} onTierChange={(tier) => { if (!interactionLocked) setSelectedTier(tier); }} />
      </details>}
      renderShot={item => <ProductionShotCard menu={menu} settings={overrides[item.shot.id]??project.outputSettings??{...defaults,audio:false}}
        change={next=>setOverrides(old=>({...old,[item.shot.id]:next}))} key={item.shot.id} movie={project} item={item} busyKey={actionBusyKey} submitting={busyKey === `${item.shot.id}:submit-render`} awaitingStatus={awaitingStatus(item)} checkingQuote={busyKey === `${item.shot.id}:render`} selectedTier={selectedTier} adapter={adapter} submitRender={submitRender} onAction={runAction} onPrepareRender={prepareRender} onRetryRender={retryPendingRender} checkingQuoteLabel={t("movieBody.production.checkingQuote")} onRegenerate={regenerateShot(item)} />}
    />

    <details className={styles.disclosure}>
      <summary>{t("movieNav.overview")} <small>· {displayProgress}%</small></summary>
      <div className={styles.overview}>
        <section className="movie-production-command" aria-labelledby="production-command-title">
          <div className="movie-production-command-copy">
            <div className="movie-production-command-eyebrow"><span className="movie-workspace-kicker">{t("movieModule.production.eyebrow")}</span><span className="movie-production-private"><LockKeyhole size={12} /> Private plan</span></div>
            <h3 id="production-command-title">From approved shot plan to a timeline-ready cut.</h3>
            <p>Work one shot at a time. Source frames, candidate takes, review decisions, and finish intent stay connected to the approved plan.</p>
          </div>
          <div className="movie-production-command-progress" role="status" aria-label={`${displayProgress}% production progress`}><span>{displayProgress}%</span><small>workflow progress</small><div className="movie-production-progress-track"><span style={{ width: `${displayProgress}%` }} /></div></div>
        </section>

        <ProductionStageRail currentStage={model.currentStage} counts={model.counts} />
        <div className="movie-production-summary-grid" aria-label="Production summary">
          <SummaryMetric label="Shot plan" value={`${model.counts.shotPlanReady}/${model.counts.shots}`} detail="approved intent" />
          <SummaryMetric label="Keyframes" value={`${model.counts.keyframesReady}/${model.counts.shots}`} detail="source frames" />
          <SummaryMetric label="Candidate takes" value={String(model.counts.takes)} detail="reviewable history" />
          <SummaryMetric label="Timeline ready" value={`${model.counts.readyForTimeline}/${model.counts.shots}`} detail="selected takes" />
        </div>
      </div>
    </details>
    <details className={styles.disclosure}>
      <summary>{t("movieNav.timeline")} <small>· {model.counts.readyForTimeline}/{model.counts.shots}</small></summary>
      <TimelineReadiness model={model} />
    </details>
    <div className="movie-production-safety-note"><ShieldCheck size={17} /><div><strong>Only persisted work appears here.</strong><span>A failed or unavailable pass stays visible as a review state. No placeholder footage, provider names, or billing details are shown.</span></div></div>
  </div>;
}

function ProductionStageRail({ currentStage, counts }: { currentStage: ProductionWorkspaceStage; counts: ReturnType<typeof buildMovieProductionWorkspaceModel>["counts"] }) {
  const activeIndex = stageOrder.indexOf(currentStage);
  return <nav className="movie-production-stage-rail" aria-label="Production stages">{stageRail.map((stage, index) => { const complete = index < activeIndex || (stage.id === "timeline" && counts.readyForTimeline > 0 && counts.readyForTimeline === counts.shots); const active = index === activeIndex; return <div className={`movie-production-stage-step ${complete ? "is-complete" : ""} ${active ? "is-active" : ""}`} key={stage.id} aria-current={active ? "step" : undefined}><span className="movie-production-stage-index">{complete ? <Check size={13} /> : String(index + 1).padStart(2, "0")}</span><div><strong>{stage.label}</strong><small>{stage.detail}</small></div>{index < stageRail.length - 1 && <ChevronRight size={13} className="movie-production-stage-arrow" aria-hidden="true" />}</div>; })}</nav>;
}

function ProductionShotCard({ menu, settings, change, movie, item, busyKey, submitting, awaitingStatus, checkingQuote, selectedTier, adapter, submitRender, onAction, onPrepareRender, onRetryRender, checkingQuoteLabel, onRegenerate }: { menu:Menu|null; settings:Output; change:(next:Output)=>void; movie: MovieProject; item: ProductionWorkspaceShot; busyKey: string; submitting: boolean; awaitingStatus: boolean; checkingQuote: boolean; selectedTier: MovieResolutionTier; adapter: MovieProductionWorkspaceAdapter; submitRender: ReturnType<typeof useMovieRenderOperation>; onAction: (key: string, work: () => Promise<unknown>) => Promise<void>; onPrepareRender: (shotId: string, sourceVersionId: string, previousRenderId: string | null, intent: ReturnType<typeof productionIntentForTier>) => Promise<void>; onRetryRender: (shotId: string, target: Parameters<ReturnType<typeof useMovieRenderOperation>["retry"]>[0]) => Promise<void>; checkingQuoteLabel: string; onRegenerate: () => Promise<MovieSelectiveRegenerationResponse> }) {
  const { shot } = item;
  const phase = activeRenderPhase(item.render?.execution);
  const pendingSubmission = submitting || awaitingStatus;
  const output = item.render?.execution?.assetId ?? item.render?.assetId;
  const sourceStoryboard = item.storyboard;
  const isBusy = (action: string) => busyKey === `${shot.id}:${action}`;
  const recoveredTake = item.render?.execution?.status === "Failed" && item.takes.some(take => take.assetId && take.generationJobId && take.generationJobId === item.render?.generationJobId);
  const renderFailed = item.render?.execution?.status === "Failed" && !recoveredTake;
  const renderCancelled = item.render?.execution?.status === "Cancelled";
  const renderReady = item.render?.execution?.status === "Succeeded";
  const canCreateTake = Boolean(item.render && renderReady && !item.takes.some((take) => take.generationJobId === item.render?.generationJobId));
  const approvedTake = item.takes.find((take) => take.status === "Approved" || take.status === "Selected") ?? null;
  const sourceImageFailed = item.pendingKeyframe?.execution?.status === "Failed";
  const masterAllowed = Boolean(item.selectedTake && (approvedTake || item.finalTake));
  const { t } = useLocale();
  const useProfiles = Boolean(menu?.managed || movie.outputSettings);
  const seconds = shot.durationSeconds ?? movie.scenes.find(scene=>scene.id===item.sceneId)?.durationSeconds ?? Math.min(movie.durationSeconds,60);
  const timingInput = {workspaceId:movie.workspaceId,scope:"Shot" as const,seconds,prompt:shot.description,language:movie.language,
    context:[shot.dialogue,shot.narration,shot.cameraMotion,shot.cameraAndFraming].filter(Boolean).join(" ").slice(0,8000)};
  const checkKey = JSON.stringify(timingInput);
  const [checked,setChecked] = useState("");
  const ready = !useProfiles || (menu?.managed && eligible(menu,settings,seconds,movie.aspectRatio).length>0 && checked===checkKey);
  const renderIntent = useProfiles
    ? {targetResolution:settings.resolution, qualityTier:settings.quality, generateAudio:false}
    : productionIntentForTier(selectedTier);
  const renderTarget = { shotId: shot.id, sourceVersionId: item.motion?.id ?? "", previousRenderId: item.render?.id ?? null, ...renderIntent };
  const savedRender = useSyncExternalStore(submitRender.subscribe, () => submitRender.status(renderTarget), () => "none");
  return <article className={`movie-production-shot-card is-${item.readiness}`} aria-labelledby={`production-shot-${shot.id}`}>
    <header className="movie-production-shot-card-header"><div className="movie-production-shot-title"><span className="movie-production-shot-kicker">Scene {String(item.sceneSequence).padStart(2, "0")} · {item.sceneTitle}</span><h4 id={`production-shot-${shot.id}`}>{movieShotLabel(shot, t("movieBody.shotLabel"))}</h4><MovieShotDirections description={shot.description} /></div><ReadinessBadge readiness={item.readiness} label={pendingSubmission && !phase ? t(awaitingStatus ? "movieRender.checking" : "movieRender.sending") : sourceImageFailed ? t("movieFrame.failed") : item.readinessLabel} /></header>
    <div className="movie-production-shot-context"><div><span>Approved shot plan</span><strong>{shot.planState === "Draft" ? "Draft" : "Ready"}</strong><small>{shot.durationSeconds ? `${shot.durationSeconds}s` : "Duration not set"}{shot.cameraAndFraming ? ` · ${shot.cameraAndFraming}` : ""}</small></div><div><span>Next step</span><strong>{pendingSubmission ? t("movieRender.autoUpdate") : sourceImageFailed ? t("movieFrame.retryOrChoose") : item.nextAction}</strong><small>{shot.readiness.summary}</small></div>{item.selectedTake && <div className="is-selected-context"><span>Selected take</span><strong>{item.selectedTake.label}</strong><small>{item.finalTake ? "Final take recorded" : "Ready for finish review"}</small></div>}</div>
    <div className="movie-production-shot-stages">
      <StageCard label="Source frame" state={sourceImageFailed ? t("movieFrame.failed") : item.pendingKeyframe ? "Awaiting source image review" : item.keyframe ? "Approved" : sourceStoryboard ? "Ready to prepare" : "Waiting for visual plan"} tone={item.pendingKeyframe ? "review" : item.keyframe ? "ready" : sourceStoryboard ? "next" : "blocked"} />
      <StageCard label="Candidate takes" state={item.takes.length ? `${item.takes.length} saved` : "None yet"} tone={item.takes.length ? "ready" : "blocked"} />
      <StageCard label="Review & select" state={item.selectedTake ? "Selected" : item.takes.length ? "Decision needed" : "Waiting"} tone={item.selectedTake ? "ready" : item.takes.length ? "review" : "blocked"} />
      <StageCard label="Timeline" state={item.readiness === "ready" ? "Ready" : "Not ready"} tone={item.readiness === "ready" ? "ready" : "blocked"} />
    </div>
    {(phase || pendingSubmission) && <RenderProgress key={item.render?.id ?? shot.id}
      phase={phase ?? (awaitingStatus ? "checking" : "sending")}
      version={phase ? item.render : null} />}
    {canCreateTake && output && !pendingSubmission && <video className="movie-production-output" controls preload="metadata"
      aria-label={t("movieRender.preview")} src={assetFileUrl(output, true)} />}
    {sourceStoryboard && <MovieSourceFrameControls movie={movie} item={item} disabled={Boolean(busyKey)}
      onAction={onAction} adapter={adapter} />}
    {useProfiles && !pendingSubmission && (!item.render || renderFailed || recoveredTake || renderCancelled) && <>
      <MovieSettings menu={menu} value={fullSound(settings)} onChange={change} seconds={seconds} ratio={movie.aspectRatio} locked={Boolean(busyKey)}/>
      <DirectorCheck input={timingInput} menu={menu} output={settings} ratio={movie.aspectRatio}
        disabled={Boolean(busyKey)} accept={()=>setChecked(checkKey)}/>
    </>}
    <div className="movie-production-shot-actions" aria-label={`Actions for shot ${shot.sequence}`}>
      {!item.pendingKeyframe && item.keyframe && !item.motion && <button type="button" className="movie-workspace-button is-secondary" disabled={Boolean(busyKey)} onClick={() => void onAction(`${shot.id}:motion`, () => adapter.createMotionPreview(shot.id, item.keyframe!.id))}><Play size={14} /> Create motion check</button>}
      {!item.pendingKeyframe && item.motion?.status === "PendingApproval" && <button type="button" className="movie-workspace-button is-primary" disabled={Boolean(busyKey)} onClick={() => void onAction(`${shot.id}:approve-motion`, () => adapter.reviewVersion(item.motion!.id, { approve: true, reason: "Motion check approved in Production." }))}>{isBusy("approve-motion") ? "Saving…" : "Approve motion check"}</button>}
      {!submitting && (!awaitingStatus || savedRender === "pending") && !item.pendingKeyframe && item.motion?.status === "Approved" && (!item.render || renderFailed || recoveredTake || renderCancelled) && <>{savedRender === "unowned" && <span className="movie-production-inline-recovery" role="status">{t("movieBody.production.unownedRender")}</span>}<button type="button" className="movie-workspace-button is-secondary" disabled={Boolean(busyKey) || (!ready && savedRender!=="pending" && savedRender!=="unavailable")} onClick={() => savedRender === "pending" || savedRender === "unavailable" ? void onRetryRender(shot.id, renderTarget) : void onPrepareRender(shot.id, item.motion!.id, item.render?.id ?? null, renderIntent)}><WandSparkles size={14} /> {checkingQuote ? checkingQuoteLabel : savedRender === "pending" || savedRender === "unavailable" || renderFailed || renderCancelled ? "Retry master pass" : savedRender === "unowned" ? t("movieBody.production.reviewCurrentQuote") : "Create master pass"}</button></>}
      {canCreateTake && <button type="button" className="movie-workspace-button is-primary" disabled={Boolean(busyKey)} onClick={() => void onAction(`${shot.id}:take`, () => adapter.createTake(item.render!.id))}><CheckCircle2 size={14} /> Save as take</button>}
      {selectedTier === "Master" && item.selectedTake && <button type="button" className="movie-workspace-button is-finish" disabled={Boolean(busyKey) || !masterAllowed} onClick={() => void onAction(`${shot.id}:master`, () => adapter.requestMaster(item.selectedTake!.id))}><Flag size={14} /> Record master hand-off</button>}
      {renderFailed && (item.render?.execution?.errorCode === "MOVIE_OUTPUT_INVALID" || item.render?.execution?.errorCode === "MOVIE_GENERATION_FAILED") &&
        <button type="button" className="movie-workspace-button is-secondary" disabled={Boolean(busyKey)} onClick={() => void onAction(`${shot.id}:recover-output`, () => adapter.recoverOutput(item.render!.id))}>{t("movieBody.production.recoverClip")}</button>}
      {renderFailed && <><button type="button" className="movie-workspace-button is-secondary" disabled={Boolean(busyKey)} onClick={() => void onAction(`${shot.id}:regenerate`, onRegenerate)}><RefreshCw size={14} /> Regenerate failed pass</button><span className="movie-production-inline-recovery"><AlertTriangle size={13} /> Review the pass note before retrying.</span></>}
    </div>
    <MovieShotDialogue shot={shot} movie={movie} picture={item.selectedTake?.assetId ?? output} />
    {item.versions.length > 0 && <details className="movie-production-history"><summary><TimerReset size={14} /> Show saved pass history <span>{item.versions.length}</span></summary><div>{item.versions.map((version) => <ProductionHistoryRow key={version.id} version={version} />)}</div></details>}
    <div className="movie-production-take-review"><div className="movie-production-take-heading"><div><span className="movie-workspace-kicker">Candidate takes</span><h5>Review, approve, then select one</h5></div><span>{item.takes.length} saved</span></div>{item.takes.length ? item.takes.map((take) => <CandidateTakeRow key={take.id} take={take} busyKey={busyKey} adapter={adapter} onAction={onAction} shotId={shot.id} />) : <div className="movie-production-subtle-empty"><Film size={15} /><span>A candidate take appears only after a real pass is saved. Nothing is simulated.</span></div>}</div>
  </article>;
}

function RenderProgress({ phase, version }: { phase: "sending" | "checking" | "queued" | "rendering"; version: MovieProductionVersion | null }) {
  const { t } = useLocale();
  const [now, setNow] = useState<number | null>(null);
  useEffect(() => {
    if (!version?.createdAt) return;
    const timer = window.setInterval(() => setNow(Date.now()), 1000);
    return () => window.clearInterval(timer);
  }, [version?.createdAt]);
  const elapsed = now !== null && version ? Math.max(0, Math.floor((now - Date.parse(version.createdAt)) / 1000)) : NaN;
  const percent = movieProductionProgressPercent(version?.execution?.progressPercent);
  const measured = phase === "rendering" && percent > 0 && percent < 100;
  const label = t(`movieRender.${phase}`);
  return <section className="movie-render-status" aria-label={t("movieRender.progress")}>
    <div className="movie-render-status-heading"><strong role="status">{label}</strong>
      {Number.isFinite(elapsed) && <span role="timer">{t("movieRender.elapsed", { time: `${Math.floor(elapsed / 60)}:${String(elapsed % 60).padStart(2, "0")}` })}</span>}
    </div>
    <div className="movie-render-status-meter"><progress aria-label={label} max={100} value={measured ? percent : undefined} />
      {measured && <span>{percent}%</span>}
    </div>
  </section>;
}

function CandidateTakeRow({ take, busyKey, adapter, onAction, shotId }: { take: MovieTake; busyKey: string; adapter: MovieProductionWorkspaceAdapter; onAction: (key: string, work: () => Promise<unknown>) => Promise<void>; shotId: string }) {
  const selected = Boolean(take.selectedAt);
  const final = Boolean(take.finalizedAt);
  const readyForReview = ["Succeeded", "Ready", "ReviewRequired", "Approved", "Selected"].includes(take.status);
  const isBusy = (action: string) => busyKey === `${shotId}:${action}`;
  return <div className={`movie-production-candidate-row ${selected ? "is-selected" : ""} ${final ? "is-final" : ""}`}><div className="movie-production-candidate-preview">{take.assetId ? <video src={assetFileUrl(take.assetId, true)} controls preload="metadata" aria-label={`${take.label} preview`} /> : <Film size={17} />}</div><div className="movie-production-candidate-copy"><span>Take v{take.versionNumber}</span><strong>{take.label}</strong><small>{take.status}{selected ? " · Selected" : ""}{final ? " · Final" : ""}</small></div><div className="movie-production-candidate-actions">{!selected && take.status !== "Rejected" && <button type="button" className="movie-text-action" disabled={Boolean(busyKey) || !readyForReview} onClick={() => void onAction(`${shotId}:select-${take.id}`, () => adapter.selectTake(take.id))}>{isBusy(`select-${take.id}`) ? "Selecting…" : "Select"}</button>}{take.status !== "Approved" && take.status !== "Rejected" && <button type="button" className="movie-text-action" disabled={Boolean(busyKey) || !readyForReview} onClick={() => void onAction(`${shotId}:approve-${take.id}`, () => adapter.approveTake(take.id))}>{isBusy(`approve-${take.id}`) ? "Saving…" : "Approve"}</button>}{selected && !final && <button type="button" className="movie-text-action is-finish" disabled={Boolean(busyKey) || take.status !== "Approved"} onClick={() => void onAction(`${shotId}:finalize-${take.id}`, () => adapter.finalizeTake(take.id))}>{isBusy(`finalize-${take.id}`) ? "Saving…" : "Carry to finish"}</button>}</div></div>;
}

function ProductionHistoryRow({ version }: { version: MovieProductionVersion }) {
  const execution = version.execution;
  const executionState = movieProductionExecutionState(execution?.status);
  const { t } = useLocale();
  const active = activeRenderPhase(execution);
  const state = executionState ?? (active && version.stage === "ProductionRender" ? t(`movieRender.${active}`) : null) ?? (version.status === "Rejected" ? "Revision needed" : version.status);
  return <div className="movie-production-history-row"><span>{version.label || "Saved pass"}</span><strong>{state}</strong><small>{version.stage.replace(/([a-z])([A-Z])/g, "$1 $2")}</small></div>;
}

function TimelineReadiness({ model }: { model: ReturnType<typeof buildMovieProductionWorkspaceModel> }) {
  return <section className={`movie-production-timeline-readiness ${model.timelineReady ? "is-ready" : ""}`} aria-labelledby="timeline-readiness-title"><div className="movie-production-section-heading"><div><span className="movie-workspace-kicker">Editorial hand-off</span><h3 id="timeline-readiness-title">Timeline readiness</h3><p>{model.timelineSummary} A timeline is only ready when each shot points to a selected take.</p></div><span className="movie-production-timeline-status">{model.timelineReady ? <><CheckCircle2 size={14} /> Ready to edit</> : <><TimerReset size={14} /> Still in production</>}</span></div>{model.timeline.length ? <div className="movie-production-timeline-rows">{model.timeline.map((row) => <div className={`movie-production-timeline-row is-${row.readiness}`} key={row.sceneId}><span className="movie-production-timeline-sequence">{String(row.sequence).padStart(2, "0")}</span><div><strong>{row.title}</strong><small>{row.detail} · {row.durationSeconds ? `${row.durationSeconds}s planned` : "Duration not set"}</small></div><ReadinessBadge readiness={row.readiness} label={row.readiness === "ready" ? "Ready" : row.readiness === "needs-review" ? "Needs review" : row.readiness === "blocked" ? "Blocked" : "In progress"} /></div>)}</div> : <ProductionEmptyState filter="all" hasShots={false} />}</section>;
}

function ProductionEmptyState({ filter, hasShots }: { filter: ProductionWorkspaceFilter; hasShots: boolean }) {
  const message = !hasShots ? "Start in Scenes with an approved shot plan. This room will follow it automatically." : filter === "needs-review" ? "No shots are waiting for review." : filter === "ready" ? "No shot is timeline-ready yet. Select a take to unlock the hand-off." : "No blocked shots in this view.";
  return <div className="movie-production-empty-state"><Clapperboard size={21} /><strong>{!hasShots ? "No approved shot plan yet" : "Nothing needs attention here"}</strong><p>{message}</p></div>;
}

function ReadinessBadge({ readiness, label }: { readiness: ProductionReadiness; label: string }) { return <span className={`movie-production-readiness-badge is-${readiness}`}>{readiness === "ready" ? <Check size={12} /> : readiness === "needs-review" ? <CircleAlert size={12} /> : readiness === "blocked" ? <X size={12} /> : <LoaderCircle size={12} />} {label}</span>; }
function StageCard({ label, state, tone }: { label: string; state: string; tone: "ready" | "review" | "next" | "blocked" }) { return <div className={`movie-production-stage-card is-${tone}`}><span>{label}</span><strong>{state}</strong></div>; }
function SummaryMetric({ label, value, detail }: { label: string; value: string; detail: string }) { return <div className="movie-production-summary-metric"><span>{label}</span><strong>{value}</strong><small>{detail}</small></div>; }
