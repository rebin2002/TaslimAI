import { movieShotName } from "@/lib/movieShotTitle";
import { useEffect, useMemo, useState, type ReactNode } from "react";
import { ChevronDown, ChevronRight, Search } from "lucide-react";
import { movieShotAddress, normalizeMovieSearch } from "@/lib/movieSceneSelection";
import { useLocale } from "./LocaleProvider";
import { activeRenderPhase, matchesProductionFilter, type ProductionTimelineRow, type ProductionWorkspaceFilter, type ProductionWorkspaceModel, type ProductionWorkspaceShot } from "@/lib/movieProductionWorkspace";
import styles from "./MovieProductionNavigator.module.css";

const pageSize = 5;
const pad = (value: number) => String(value).padStart(2, "0");
const filters: ProductionWorkspaceFilter[] = ["all", "needs-review", "rendering", "ready", "blocked"];
type Selection = { sceneId: string | null; shotId: string | null };
const closed: Selection = { sceneId: null, shotId: null };
type SceneGroup = { scene: ProductionTimelineRow; shots: ProductionWorkspaceShot[]; active: number };

function searchGroups(groups: SceneGroup[], value: string, filter: ProductionWorkspaceFilter) {
  const query = normalizeMovieSearch(value);
  const address = movieShotAddress(query);
  return groups.flatMap(group => {
    const { scene } = group;
    if (address && scene.sequence !== Number(address[1])) return [];
    const sceneMatch = !address && (!query || [scene.title, "scene " + scene.sequence, "scene " + pad(scene.sequence), "s" + pad(scene.sequence)].some(text => text.toLowerCase().includes(query)));
    const shots = group.shots.filter(item => {
      if (!matchesProductionFilter(item, filter)) return false;
      if (address) return item.shot.sequence === Number(address[2]);
      const shot = item.shot;
      return sceneMatch || [shot.title, shot.description, shot.purpose, shot.cameraAndFraming, shot.cameraMotion, "shot " + shot.sequence, "shot " + pad(shot.sequence)].some(text => text?.toLowerCase().includes(query));
    });
    return shots.length || (!group.shots.length && sceneMatch && filter === "all") ? [{ ...group, shots }] : [];
  });
}

function pageFor(index: number, fallback: number, count: number) {
  return Math.min(index < 0 ? fallback : Math.floor(index / pageSize), Math.max(0, Math.ceil(count / pageSize) - 1));
}

function Pager({ page, count, label, change }: { page: number; count: number; label: string; change: (page: number) => void }) {
  const { t } = useLocale();
  if (count <= pageSize) return null;
  return <nav className={styles.pager} aria-label={label}>
    <span>{label} · {page * pageSize + 1}–{Math.min(count, (page + 1) * pageSize)} / {count}</span>
    <button type="button" disabled={!page} onClick={() => change(page - 1)}>{t("movieNav.previous")}</button>
    <button type="button" disabled={(page + 1) * pageSize >= count} onClick={() => change(page + 1)}>{t("movieNav.next")}</button>
  </nav>;
}

type Props = {
  model: ProductionWorkspaceModel;
  locked: boolean;
  storageKey: string | null;
  filter: ProductionWorkspaceFilter;
  onFilter: (filter: ProductionWorkspaceFilter) => void;
  onTarget?: (sceneId: string | null, shotId: string | null) => void;
  renderShot: (item: ProductionWorkspaceShot) => ReactNode;
  empty: ReactNode;
  budget: ReactNode;
};

export function MovieProductionNavigator({ model, locked, storageKey, filter, onFilter, onTarget, renderShot, empty, budget }: Props) {
  const { t } = useLocale();
  const groups = useMemo(() => {
    const grouped = new Map<string, SceneGroup>(model.timeline.map(scene => [scene.sceneId, { scene, shots: [], active: 0 }]));
    for (const item of model.shots) {
      const group = grouped.get(item.sceneId)!;
      group.shots.push(item);
      if (activeRenderPhase(item.render?.execution)) group.active++;
    }
    return [...grouped.values()].sort((a, b) => a.scene.sequence - b.scene.sequence);
  }, [model]);

  const onlyShot = model.shots.length === 1 && groups.length === 1 ? model.shots[0] : null;
  const [selection, setSelection] = useState<Selection>(onlyShot ? { sceneId: onlyShot.sceneId, shotId: onlyShot.shot.id } : closed);
  const [query, setQuery] = useState("");
  const [scenePageHint, setScenePage] = useState(0);
  const [shotPageHint, setShotPage] = useState(0);
  const results = useMemo(() => searchGroups(groups, query, filter), [groups, query, filter]);
  const sceneIndex = results.findIndex(g => g.scene.sceneId === selection.sceneId);
  const current = results[sceneIndex];
  const shotIndex = current?.shots.findIndex(s => s.shot.id === selection.shotId) ?? -1;
  const scenePage = pageFor(sceneIndex, scenePageHint, results.length);
  const shotPage = pageFor(shotIndex, shotPageHint, current?.shots.length ?? 0);
  const sceneId = current?.scene.sceneId ?? null;
  const shotId = current?.shots[shotIndex]?.shot.id ?? null;

  useEffect(() => {
    if (!storageKey) return;
    try {
      const saved = JSON.parse(window.localStorage.getItem(storageKey) ?? "null") as Selection | null;
      if (saved && (saved.sceneId === null || typeof saved.sceneId === "string") && (saved.shotId === null || typeof saved.shotId === "string")) {
        // eslint-disable-next-line react-hooks/set-state-in-effect -- restore browser-only navigation after hydration.
        setSelection(saved);
      }
    } catch { /* A blocked store or discarded preference still allows in-memory navigation. */ }
  }, [storageKey]);

  useEffect(() => { onTarget?.(sceneId, shotId); }, [onTarget, sceneId, shotId]);

  function select(sceneId: string | null, shotId: string | null) {
    const next = { sceneId, shotId };
    setSelection(next);
    if (storageKey) {
      try { window.localStorage.setItem(storageKey, JSON.stringify(next)); } catch { /* Storage is optional. */ }
    }
  }

  function search(value: string) {
    setQuery(value);
    setScenePage(0);
    setShotPage(0);
    if (!value.trim()) return;
    const matching = searchGroups(groups, value, filter);
    if (matching.length === 1) {
      const { scene, shots } = matching[0];
      select(scene.sceneId, shots.length === 1 ? shots[0].shot.id : null);
    }
  }

  const matchCount = results.reduce((count, group) => count + group.shots.length, 0);
  return <section className={styles.navigator} aria-labelledby="production-shot-list-title">
    <header className={styles.heading}><h2 id="production-shot-list-title">{t("movieBody.group.scenes")}</h2>
      <span role="status">{t("movieNav.shotCount", { matched: String(matchCount), total: String(model.counts.shots) })}</span>
    </header>
    <div className={styles.budget}>{budget}</div>
    <fieldset className={styles.controls} disabled={locked} aria-labelledby="production-shot-list-title">
    <div className={styles.tools}>
      <label><span>{t("movieNav.search")}</span><span className={styles.search}><Search aria-hidden="true" size={16} /><input type="search" value={query} placeholder={t("movieNav.hint")} onChange={event => search(event.target.value)} /></span></label>
      <label><span>{t("movieNav.status")}</span><select value={filter} onChange={event => { onFilter(event.target.value as ProductionWorkspaceFilter); setScenePage(0); setShotPage(0); }}>
        {filters.map(id => <option key={id} value={id}>{t("movieNav." + id)}{id === "needs-review" ? " (" + model.counts.needsReview + ")" : id === "ready" ? " (" + model.counts.readyForTimeline + ")" : ""}</option>)}
      </select></label>
    </div>
    {results.slice(scenePage * pageSize, (scenePage + 1) * pageSize).map(({ scene, shots, active }) => {
      const expanded = scene.sceneId === sceneId;
      const SceneChevron = expanded ? ChevronDown : ChevronRight;
      return <div className={styles.scene} key={scene.sceneId}>
        <button className={styles.row} type="button" aria-expanded={expanded} aria-controls={"production-scene-" + scene.sceneId} onClick={() => { setScenePage(scenePage); setShotPage(0); select(expanded ? null : scene.sceneId, null); }}>
          <SceneChevron size={16} aria-hidden="true" />
          <span className={styles.name}><small>{t("movieNav.scene")} {pad(scene.sequence)}</small><strong>{scene.title}</strong></span>
          <span className={styles.status}>{t("movieNav.readyCount", { ready: String(scene.readyShotCount), total: String(scene.shotCount) })}{active > 0 && <em>{t("movieNav.activeCount", { count: String(active) })}</em>}</span>
        </button>
        <div id={"production-scene-" + scene.sceneId} hidden={!expanded}>
          {expanded && <div className={styles.shots}>{shots.slice(shotPage * pageSize, (shotPage + 1) * pageSize).map(item => {
            const { shot } = item;
            const open = shotId === shot.id;
            const ShotChevron = open ? ChevronDown : ChevronRight;
            const phase = activeRenderPhase(item.render?.execution);
            const label = phase ? t("movieRender." + phase) : item.pendingKeyframe?.execution?.status === "Failed" ? t("movieFrame.failed") : item.readinessLabel;
            return <div key={shot.id} className={styles.shot}>
              <button className={styles.row} type="button" aria-expanded={open} aria-controls={"production-detail-" + shot.id} onClick={() => { setShotPage(shotPage); select(scene.sceneId, open ? null : shot.id); }}>
                <ShotChevron size={15} aria-hidden="true" /><span className={styles.name}><small><bdi>S{pad(scene.sequence)}.{pad(shot.sequence)}</bdi> · {t("movieBody.shotLabel")} {pad(shot.sequence)}</small><span dir="auto">{movieShotName(shot)}</span></span><span className={styles.status}>{label}</span>
              </button>
              <div id={"production-detail-" + shot.id} hidden={!open}>{open && renderShot(item)}</div>
            </div>;
          })}
          {!shots.length && <p className={styles.empty}>{t("movieNav.emptyScene")}</p>}
          <Pager page={shotPage} count={shots.length} label={t("movieBody.shotList")} change={page => { setShotPage(page); select(scene.sceneId, null); }} />
          </div>}
        </div>
      </div>;
    })}
    {!results.length && (query.trim() || filter === "rendering" ? <p className={styles.empty}>{t("movieNav.noResults")}</p> : empty)}
    <Pager page={scenePage} count={results.length} label={t("movieModule.scenes.label")} change={page => { setScenePage(page); setShotPage(0); select(null, null); }} />
    </fieldset>
  </section>;
}
