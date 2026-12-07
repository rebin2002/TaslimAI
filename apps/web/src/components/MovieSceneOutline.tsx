import { useMemo, useState, type ReactNode } from "react";
import { ChevronDown, ChevronLeft, ChevronRight, Search } from "lucide-react";
import type { MovieScene, MovieScenesAct, MovieSceneWorkspace, MovieShot } from "@/lib/api";
import { useLocale } from "./LocaleProvider";
import styles from "./MovieScenesWorkspace.module.css";

const pageSize = 8;
const pad = (n: number) => String(n).padStart(2, "0");
type SceneEntry = { number: number; actId: string; sequenceId: string; scene: MovieSceneWorkspace; shots: MovieShot[] };
type Match = { entry: SceneEntry; shot?: MovieShot };
type Branch = { actId?: string; sequenceId?: string; sceneId?: string };

function searchOutline(entries: SceneEntry[], query: string): Match[] {
  const normalized = query.trim().toLowerCase()
    .replace(/[٠-٩]/g, digit => String(digit.charCodeAt(0) - 1632))
    .replace(/[۰-۹]/g, digit => String(digit.charCodeAt(0) - 1776));
  const address = /^(?:s(?:cene)?\s*)?(\d+)\s*(?:[./-]|\s+shot\s+)\s*(\d+)$/.exec(normalized);
  const terms = normalized.split(/\s+/);
  const matches = (fields: (string | null)[]) => {
    const text = fields.join(" ").toLowerCase();
    return terms.every(term => text.includes(term));
  };
  const results: Match[] = [];
  for (const entry of entries) {
    const { scene, shots } = entry;
    if (address) {
      if (entry.number === Number(address[1])) {
        const shot = shots.find(item => item.sequence === Number(address[2]));
        if (shot) results.push({ entry, shot });
      }
      continue;
    }
    const sceneLabel = "scene " + pad(entry.number) + " scene " + entry.number;
    if (matches([sceneLabel, scene.title, scene.description, scene.slug, scene.purpose])) results.push({ entry });
    for (const shot of shots) {
      if (matches([sceneLabel, scene.title, "shot " + pad(shot.sequence), "shot " + shot.sequence,
        shot.description, shot.purpose, shot.subjects, shot.locationSet, shot.cameraAndFraming, shot.cameraMotion])) {
        results.push({ entry, shot });
      }
    }
  }
  return results;
}

function OutlinePage<T>({ items, selectedIndex = -1, children }: {
  items: T[]; selectedIndex?: number; children: (item: T) => ReactNode;
}) {
  const { t } = useLocale();
  const [requested, setPage] = useState<number | null>(null);
  const last = Math.max(0, Math.ceil(items.length / pageSize) - 1);
  const page = Math.min(last, requested ?? Math.max(0, Math.floor(selectedIndex / pageSize)));
  return <>{items.slice(page * pageSize, (page + 1) * pageSize).map(children)}
    {last > 0 && <div className={styles.outlinePager}>
      <button type="button" aria-label={t("sceneOutline.previous")} disabled={!page} onClick={() => setPage(page - 1)}><ChevronLeft size={16} /></button>
      <span>{page + 1} / {last + 1}</span>
      <button type="button" aria-label={t("sceneOutline.next")} disabled={page === last} onClick={() => setPage(page + 1)}><ChevronRight size={16} /></button>
    </div>}
  </>;
}

function BranchRow({ label, meta, open, onClick, scene = false }: {
  label: string; meta?: string; open: boolean; onClick: () => void; scene?: boolean;
}) {
  const Icon = open ? ChevronDown : ChevronRight;
  return <button type="button" aria-expanded={open} onClick={onClick}
    className={styles.outlineRow + (scene ? " movie-scene-list-main" : "")}>
    <Icon aria-hidden="true" size={15} /><span title={label}>{label}</span>{meta && <small>{meta}</small>}
  </button>;
}

export function MovieSceneOutline({ acts, projectScenes, visibleIds, selectedSceneId, selectedShotId, onSelect }: {
  acts: MovieScenesAct[]; projectScenes: MovieScene[]; visibleIds: Set<string>;
  selectedSceneId: string | null; selectedShotId: string | null;
  onSelect: (sceneId: string, shotId: string | null) => void;
}) {
  const { t } = useLocale();
  const [query, setQuery] = useState("");
  const [override, setOverride] = useState<{ forScene: string | null; branch: Branch } | null>(null);
  const entries = useMemo(() => {
    const byId = new Map(projectScenes.map(scene => [scene.id, scene.shots]));
    // Scene.sequence is scoped to its screenplay sequence. Number the full outline before filtering.
    let number = 0;
    return acts.flatMap(act => act.sequences.flatMap(seq => seq.scenes.map(scene => ({
      number: ++number, actId: act.id, sequenceId: seq.id, scene, shots: byId.get(scene.id) ?? [],
    }))));
  }, [acts, projectScenes]);
  const byScene = useMemo(() => new Map(entries.map(entry => [entry.scene.id, entry])), [entries]);
  const selection = selectedSceneId ? byScene.get(selectedSceneId) : undefined;
  const branch = override && override.forScene === selectedSceneId ? override.branch
    : { actId: selection?.actId, sequenceId: selection?.sequenceId, sceneId: selectedSceneId };
  const searching = !!query.trim();
  const hits = useMemo(() => searching ? searchOutline(entries, query) : [], [entries, query, searching]);
  function toggle(next: Branch) { setOverride({ forScene: selectedSceneId, branch: next }); }
  function choose(entry: SceneEntry, shotId: string | null) {
    setOverride(null);
    setQuery("");
    onSelect(entry.scene.id, shotId);
  }

  return <nav aria-label={t("sceneOutline.title")} className={styles.outline}>
    <label className={styles.outlineSearch}><Search size={16} aria-hidden="true" />
      <input type="search" value={query} aria-label={t("sceneOutline.search")} placeholder={t("sceneOutline.search")}
        onChange={event => setQuery(event.target.value)} /></label>
    <div className={styles.outlineHead}><strong>{searching ? t("sceneOutline.results", { count: String(hits.length) }) : t("sceneOutline.title")}</strong>
      {searching ? <button type="button" onClick={() => setQuery("")}>{t("sceneOutline.clear")}</button>
        : <button type="button" onClick={() => toggle({})}>{t("sceneOutline.collapse")}</button>}
    </div>
    {searching ? <div className={styles.outlineScroll}>
      <OutlinePage key={query} items={hits}>{({ entry, shot }) => <button type="button" className={styles.result}
        key={shot?.id ?? entry.scene.id} onClick={() => choose(entry, shot?.id ?? null)}>
        <small><bdi>S{pad(entry.number)}{shot && "." + pad(shot.sequence)}</bdi> · {entry.scene.title}</small>
        <span>{shot ? shot.description : entry.scene.slug || entry.scene.title}</span>
      </button>}</OutlinePage>{hits.length === 0 && <p role="status">{t("sceneOutline.noResults")}</p>}
    </div> : <div className={styles.outlineScroll}>
      {acts.map(act => {
        const sequences = act.sequences.filter(seq => seq.scenes.some(scene => visibleIds.has(scene.id)));
        if (!sequences.length) return null;
        const actOpen = branch.actId === act.id;
        return <div key={act.id}>
          <BranchRow label={act.title} meta={act.status} open={actOpen} onClick={() => toggle(actOpen ? {} : { actId: act.id })} />
          {actOpen && <div className={styles.outlineBranch}>{sequences.map(seq => {
            const scenes = seq.scenes.filter(scene => visibleIds.has(scene.id));
            const seqOpen = branch.sequenceId === seq.id;
            return <div key={seq.id}>
              <BranchRow label={seq.title} meta={String(scenes.length)} open={seqOpen}
                onClick={() => toggle({ actId: act.id, sequenceId: seqOpen ? undefined : seq.id })} />
              {seqOpen && <div className={styles.outlineBranch}>
                <OutlinePage key={selectedSceneId} items={scenes} selectedIndex={scenes.findIndex(s => s.id === selectedSceneId)}>{scene => {
                  const entry = byScene.get(scene.id)!;
                  const open = branch.sceneId === scene.id;
                  return <div key={scene.id}>
                    <BranchRow scene label={pad(entry.number) + "  " + scene.title} meta={t("sceneOutline.shots", { count: String(scene.shotCount) })}
                      open={open} onClick={() => open ? toggle({ actId: act.id, sequenceId: seq.id }) : choose(entry, null)} />
                    {open && <div className={styles.outlineBranch}>
                      <OutlinePage key={selectedShotId} items={entry.shots} selectedIndex={entry.shots.findIndex(s => s.id === selectedShotId)}>{shot =>
                        <button type="button" className={styles.outlineShot} key={shot.id} aria-pressed={shot.id === selectedShotId}
                          onClick={() => choose(entry, shot.id === selectedShotId ? null : shot.id)}>
                          <bdi>{pad(shot.sequence)}</bdi><span title={shot.description}>{shot.description}</span>
                        </button>}</OutlinePage>
                    </div>}
                  </div>;
                }}</OutlinePage>
              </div>}
            </div>;
          })}</div>}
        </div>;
      })}
    </div>}
  </nav>;
}
