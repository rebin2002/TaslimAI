import { movieShotName } from "@/lib/movieShotTitle";
import { useEffect, useMemo, useState, type ReactNode } from "react";
import { AlertTriangle, ChevronDown, ChevronRight, Film, Search } from "lucide-react";
import { useLocale } from "./LocaleProvider";
import { assetFileUrl } from "@/lib/apiBase";
import type { MovieStoryboardProject, MovieStoryboardScene, MovieStoryboardShot } from "@/lib/api";
import styles from "./StoryboardNavigator.module.css";

type Selection = { sceneId: string | null; shotId: string | null };
const closed: Selection = { sceneId: null, shotId: null };
const sceneLimit = 8;
const shotLimit = 8;
const pad = (n: number) => String(n).padStart(2, "0");
const normalize = (value: string) => value.normalize("NFKC").toLowerCase()
  .replace(/[٠-٩]/g, c => String(c.charCodeAt(0) - 1632))
  .replace(/[۰-۹]/g, c => String(c.charCodeAt(0) - 1776));

function makeIndex(board: MovieStoryboardProject) {
  const props = new Map(board.propPhotos?.map(photo => [photo.propId, photo]));
  return board.scenes.map(scene => ({
    scene,
    text: normalize([scene.title, scene.summary, scene.continuityNotes].join(" ")),
    approved: scene.shots.filter(shot => shot.approvalStatus === "Approved").length,
    items: scene.shots.map(shot => {
      const photos = (shot.productUsages ?? []).map(usage => props.get(usage.entityId));
      const candidates = shot.candidates;
      const frame = candidates.find(c => c.id === shot.approvedCandidateId) ?? candidates[0];
      const asset = frame?.assetId ?? frame?.firstFrameAssetId;
      const text = [shot.title ?? "", shot.description, ...shot.continuityWarnings, ...Object.values(shot.cinematography).filter(v => typeof v === "string"),
        ...photos.flatMap(photo => [photo?.propName, photo?.fileName]), ...candidates.map(c => c.label)];
      return { shot, asset, text: normalize(text.join(" ")) };
    }),
  }));
}

function findScenes(groups: ReturnType<typeof makeIndex>, value: string) {
  let query = normalize(value).trim();
  if (!query) return groups;
  let sceneNumber: number | undefined, shotNumber: number | undefined;
  query = query.replace(/(?:^|\s)s(\d+)\.(\d+)(?=\s|$)/u, (_, scene, shot) => {
    sceneNumber = Number(scene); shotNumber = Number(shot); return " ";
  }).replace(/(?:^|\s)(?:scene|sc|s|مشهد|المشهد|دیمەن|صحنه|场景)\s*#?\s*(\d+)(?=\s|$)/u, (_, n) => {
    sceneNumber = Number(n); return " ";
  }).replace(/(?:^|\s)(?:shot|sh|لقطة|اللقطة|شۆت|镜头)\s*#?\s*(\d+)(?=\s|$)/u, (_, n) => {
    shotNumber = Number(n); return " ";
  });
  const terms = query.trim().split(/\s+/u).filter(Boolean);
  return groups.flatMap(group => {
    if (sceneNumber !== undefined && sceneNumber !== group.scene.sequence) return [];
    const shotTerms = terms.filter(term => !group.text.includes(term));
    const items = group.items.filter(({ shot, text }) =>
      (shotNumber === undefined || shot.sequence === shotNumber) && shotTerms.every(term => text.includes(term)));
    return items.length || (!group.items.length && !shotTerms.length && shotNumber === undefined) ? [{ ...group, items }] : [];
  });
}

function restore(key: string | null, scenes: MovieStoryboardScene[]): Selection {
  if (key) {
    try {
      const saved = window.localStorage.getItem(key);
      if (saved) {
        const scene = scenes.find(s => s.shots.some(shot => shot.id === saved));
        if (scene) return { sceneId: scene.id, shotId: saved };
      }
    } catch { /* Browsing still works with storage disabled. */ }
  }
  return closed;
}

function Pager({ page, limit, count, label, onPage }: { page: number; limit: number; count: number; label: string; onPage: (n: number) => void }) {
  const { t } = useLocale();
  if (count <= limit) return null;
  return <nav className={styles.pager} aria-label={label}>
    <span>{label} · {page * limit + 1}–{Math.min(count, (page + 1) * limit)} / {count}</span>
    <button type="button" disabled={!page} onClick={() => onPage(page - 1)}>{t("boardNav.previous")}</button>
    <button type="button" disabled={(page + 1) * limit >= count} onClick={() => onPage(page + 1)}>{t("boardNav.next")}</button>
  </nav>;
}

type Props = {
  board: MovieStoryboardProject;
  storageKey: string | null;
  onTarget: (scene: string | null, shot: string | null) => void;
  renderShot: (sceneId: string, shot: MovieStoryboardShot) => ReactNode;
};

export function StoryboardNavigator({ board, storageKey, onTarget, renderShot }: Props) {
  const { t } = useLocale();
  // The room mounts after the storyboard request, on the client. The parent keys it by project and account.
  const [selection, setSelection] = useState(() => restore(storageKey, board.scenes));
  const [query, setQuery] = useState("");
  const [sceneHint, setSceneHint] = useState(0);
  const [shotHint, setShotHint] = useState(0);
  const index = useMemo(() => makeIndex(board), [board]);
  const results = useMemo(() => findScenes(index, query), [index, query]);
  const ordered = useMemo(() => results.flatMap(({ scene, items }) => items.map(({ shot }) => ({ sceneId: scene.id, shotId: shot.id }))), [results]);
  const sceneIndex = results.findIndex(x => x.scene.id === selection.sceneId);
  const current = results[sceneIndex];
  const shotIndex = current?.items.findIndex(x => x.shot.id === selection.shotId) ?? -1;
  const selected = current?.items[shotIndex]?.shot;
  const scenePage = sceneIndex >= 0 ? Math.floor(sceneIndex / sceneLimit) : Math.min(sceneHint, Math.max(0, Math.ceil(results.length / sceneLimit) - 1));
  const shotPage = shotIndex >= 0 ? Math.floor(shotIndex / shotLimit) : Math.min(shotHint, Math.max(0, Math.ceil((current?.items.length ?? 0) / shotLimit) - 1));
  const position = selected ? ordered.findIndex(x => x.shotId === selected.id) : -1;
  const sceneId = current?.scene.id ?? null, shotId = selected?.id ?? null;
  useEffect(() => { onTarget(sceneId, shotId); }, [onTarget, sceneId, shotId]);

  function openShot(next: Selection) {
    setSelection(next);
    if (storageKey && next.shotId) {
      try { window.localStorage.setItem(storageKey, next.shotId); } catch { /* Optional browser preference. */ }
    }
  }
  function search(value: string) {
    setQuery(value); setSceneHint(0); setShotHint(0);
    const matches = findScenes(index, value);
    setSelection(value.trim() && matches.length === 1 ? { sceneId: matches[0].scene.id, shotId: null } : closed);
  }
  return <section className={styles.navigator} aria-label={t("movieModule.storyboard.label")}>
    <label className={styles.search}><Search size={17} aria-hidden="true" /><span className="sr-only">{t("boardNav.search")}</span>
      <input type="search" value={query} placeholder={t("boardNav.search")} onChange={e => search(e.target.value)} /></label>
    {query.trim() && <p className={styles.meta} role="status">{results.length ? t("boardNav.matches", { scenes: String(results.length), shots: String(ordered.length) }) : t("boardNav.noResults")}</p>}
    {results.slice(scenePage * sceneLimit, (scenePage + 1) * sceneLimit).map(({ scene, items, approved }) => {
      const expanded = scene.id === sceneId;
      const Chevron = expanded ? ChevronDown : ChevronRight;
      return <section key={scene.id} className={styles.scene}>
        <button type="button" className={styles.sceneRow} aria-expanded={expanded} aria-controls={"board-scene-" + scene.id}
          onClick={() => { setSceneHint(scenePage); setShotHint(0); setSelection({ sceneId: expanded ? null : scene.id, shotId: null }); }}>
          <Chevron size={17} aria-hidden="true" /><span className={styles.name}><small>{t("boardNav.scene")} {pad(scene.sequence)}</small><strong>{scene.title}</strong></span>
          <span className={styles.meta}>{t("boardNav.progress", { total: String(scene.shots.length), approved: String(approved) })}</span>
        </button>
        <div id={"board-scene-" + scene.id} hidden={!expanded}>{expanded && <div className={styles.inside}>
          {scene.summary && <p>{scene.summary}</p>}
          {scene.continuityNotes && <p className="movie-storyboard-scene-continuity"><AlertTriangle size={14} /> {scene.continuityNotes}</p>}
          {!items.length && <p>{t("movieBody.scenes.noShots")}</p>}
          <div className={styles.strip}>{items.slice(shotPage * shotLimit, (shotPage + 1) * shotLimit).map(({ shot, asset }) => {
            const open = shot.id === shotId;
            return <button key={shot.id} className={styles.tile} type="button" aria-expanded={open} aria-controls={"board-detail-" + scene.id}
              onClick={() => { setShotHint(shotPage); openShot({ sceneId: scene.id, shotId: open ? null : shot.id }); }}>
              <span className={styles.frame}>{asset
                // eslint-disable-next-line @next/next/no-img-element -- private preview URLs use the existing Asset endpoint.
                ? <img src={assetFileUrl(asset, true)} loading="lazy" alt="" /> : <Film size={19} aria-hidden="true" />}</span>
              <strong>{t("movieBody.shotLabel")} {pad(shot.sequence)}</strong>
              <span className={styles.description}>{movieShotName(shot)}</span>
              <small>{shot.durationSeconds != null && <>{shot.durationSeconds}s · </>}{t("boardNav." + shot.approvalStatus)}</small>
            </button>;
          })}</div>
          <Pager page={shotPage} count={items.length} limit={shotLimit} label={t("movieBody.shotList")}
            onPage={n => { setShotHint(n); setSelection({ sceneId: scene.id, shotId: null }); }} />
          <div id={"board-detail-" + scene.id}>{selected && <>
            <nav className={styles.pager} aria-label={t("movieBody.shotList")}>
              <strong><bdi>S{pad(scene.sequence)}.{pad(selected.sequence)}</bdi></strong>
              <button type="button" disabled={position <= 0} onClick={() => openShot(ordered[position - 1])}>{t("boardNav.prevShot")}</button>
              <button type="button" disabled={position + 1 >= ordered.length} onClick={() => openShot(ordered[position + 1])}>{t("boardNav.nextShot")}</button>
            </nav>
            {renderShot(scene.id, selected)}
          </>}</div>
        </div>}</div>
      </section>;
    })}
    <Pager page={scenePage} count={results.length} limit={sceneLimit} label={t("movieModule.scenes.label")}
      onPage={n => { setSceneHint(n); setShotHint(0); setSelection(closed); }} />
  </section>;
}
