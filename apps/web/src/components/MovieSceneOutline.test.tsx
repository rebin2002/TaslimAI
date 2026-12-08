// @vitest-environment jsdom
import { act, useState } from "react";
import { createRoot } from "react-dom/client";
import { afterEach, expect, it, vi } from "vitest";
import { translate } from "@/lib/i18n";
import type { MovieScene, MovieScenesAct } from "@/lib/api";
import { movieNavigationKey, readMovieSceneSelection, saveMovieSceneSelection } from "@/lib/movieSceneSelection";
import { MovieSceneOutline } from "./MovieSceneOutline";

vi.mock("./LocaleProvider", () => ({ useLocale: () => ({ t: (key: string, values?: Record<string, string>) => translate("en", key, values) }) }));
vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);

const scenes = Array.from({ length: 96 }, (_, i) => ({
  id: "s" + (i + 1), sequence: i % 32 + 1, title: "Scene " + (i + 1), slug: "", description: "",
  shotCount: 12, shots: Array.from({ length: 12 }, (_, j) => ({
    id: (i + 1) + "." + (j + 1), sequence: j + 1, description: i === 41 && j === 10 ? "GREEN refrigerator" : "Wide shot",
  })),
}));
const acts = [0, 1, 2].map(i => ({
  id: "a" + i, title: "Act " + (i + 1), status: "Planned", sequences: [
    { id: "q" + i, title: "Sequence " + (i + 1), scenes: scenes.slice(i * 32, (i + 1) * 32) },
  ],
})) as unknown as MovieScenesAct[];
const projectScenes = scenes as unknown as MovieScene[];
const visible = new Set(scenes.map(s => s.id));
const container = document.createElement("div");
let root: ReturnType<typeof createRoot> | null = null;
function Harness() {
  const [sceneId, selectScene] = useState("s1");
  const [shotId, selectShot] = useState<string | null>(null);
  return <MovieSceneOutline acts={acts} projectScenes={projectScenes} visibleIds={visible}
    selectedSceneId={sceneId} selectedShotId={shotId} onSelect={(scene, shot) => { selectScene(scene); selectShot(shot); }} />;
}
function click(label: string) {
  const button = Array.from(container.querySelectorAll("button")).find(b => b.textContent?.includes(label));
  expect(button).toBeDefined();
  act(() => button!.click());
}
function search(input: HTMLInputElement, value: string) {
  act(() => {
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value")!.set!.call(input, value);
    input.dispatchEvent(new Event("input", { bubbles: true }));
  });
}
afterEach(() => { if (root) act(() => root!.unmount()); root = null; localStorage.clear(); });

it("opens the correct pages of a collapsed film for text and numeric addresses", () => {
  root = createRoot(container);
  act(() => root!.render(<Harness />));
  expect(container.querySelectorAll(".movie-scene-list-main")).toHaveLength(8);
  click("Collapse all");
  expect(container.querySelectorAll(".movie-scene-list-main")).toHaveLength(0);
  const input = container.querySelector("input")!;
  for (const query of ["refrigerator", "42.11", "S٤٢.١١", "scene 42 shot 11"]) {
    search(input, query);
    expect(container.textContent).toContain("Results · 1");
    click("GREEN refrigerator");
    expect(input.value).toBe("");
    expect(container.querySelector('[aria-pressed="true"]')?.textContent).toContain("GREEN refrigerator");
    expect(container.querySelector('.movie-scene-list-main[aria-expanded="true"]')?.textContent).toContain("Scene 42");
    expect(container.querySelectorAll("[aria-pressed]")).toHaveLength(4);
    click("Collapse all");
  }
  search(input, "unmatched phrase");
  expect(container.textContent).toContain("No matching scenes or shots");
});

it("restores a valid shot only for its account, workspace and film", () => {
  const key = movieNavigationKey("owner", { id: "film", workspaceId: "studio" })!;
  saveMovieSceneSelection(key, "s42", "42.11");
  expect(readMovieSceneSelection(key, projectScenes)).toEqual({ sceneId: "s42", shotId: "42.11" });
  expect(readMovieSceneSelection(movieNavigationKey("viewer", { id: "film", workspaceId: "studio" })!, projectScenes)).toBeNull();
  saveMovieSceneSelection(key, "s42", "1.2");
  expect(readMovieSceneSelection(key, projectScenes)).toEqual({ sceneId: "s42", shotId: null });
  expect(readMovieSceneSelection(key, [])).toBeNull();
});
