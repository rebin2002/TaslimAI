import type { MovieProject, MovieScenesAct } from "./api";

export function movieNavigationKey(accountId: string | undefined, project: Pick<MovieProject, "workspaceId" | "id">) {
  return accountId ? "taslim:movie:production:navigation:" + JSON.stringify([accountId, project.workspaceId, project.id]) : null;
}

export function readMovieSceneSelection(key: string, scenes: MovieProject["scenes"]) {
  try {
    const saved = JSON.parse(window.localStorage.getItem(key) ?? "null");
    const scene = scenes.find(item => item.id === saved?.sceneId);
    if (scene) return { sceneId: scene.id, shotId: scene.shots.find(shot => shot.id === saved.shotId)?.id ?? null };
  } catch { /* Navigation still works when browser storage is unavailable. */ }
  return null;
}

export function saveMovieSceneSelection(key: string | null, sceneId: string, shotId: string | null) {
  if (!key) return;
  try { window.localStorage.setItem(key, JSON.stringify({ sceneId, shotId })); } catch { /* Optional preference. */ }
}

// Persisted scene ordering restarts within each screenplay sequence.
export function enumerateMovieScenes(acts: MovieScenesAct[]) {
  const entries = acts.flatMap(act => act.sequences.flatMap(sequence =>
    sequence.scenes.map(scene => ({ actId: act.id, sequenceId: sequence.id, scene }))));
  return entries.map((entry, index) => ({ ...entry, number: index + 1 }));
}

export function normalizeMovieSearch(query: string) {
  return query.trim().toLowerCase()
    .replace(/[٠-٩]/g, digit => String(digit.charCodeAt(0) - 1632))
    .replace(/[۰-۹]/g, digit => String(digit.charCodeAt(0) - 1776));
}

export function movieShotAddress(normalized: string) {
  return /^(?:s(?:cene)?\s*)?(\d+)\s*(?:[./-]|\s+shot\s+)\s*(\d+)$/.exec(normalized);
}
