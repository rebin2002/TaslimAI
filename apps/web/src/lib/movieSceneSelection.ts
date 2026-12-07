import type { MovieProject } from "./api";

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
